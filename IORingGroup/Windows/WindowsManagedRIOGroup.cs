// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static System.Network.Windows.RIOInterop;

namespace System.Network.Windows;

/// <summary>
/// Pure C# Windows RIO (Registered I/O) implementation.
/// Eliminates the native ioring.dll dependency by calling RIO function pointers directly.
/// </summary>
public sealed unsafe partial class WindowsManagedRIOGroup : IIORingGroup
{
    // =========================================================================
    // Internal State Structs (NativeMemory-allocated, zero GC pressure)
    // =========================================================================

    private struct RioConnection
    {
        public nint Socket;
        public nint RequestQueue;
        public bool Active;
        public bool Reserved;
    }

    // AcceptEx address buffer size: (sizeof(SOCKADDR_STORAGE) + 16) * 2 = 288
    private const int AcceptExAddrSize = 128 + 16; // sizeof(SOCKADDR_STORAGE) = 128 on x64
    private const int AcceptExBufferSize = AcceptExAddrSize * 2;

    private struct AcceptExContext
    {
        public nint AcceptSocket;
        public nint ListenSocket;
        public fixed byte Buffer[AcceptExBufferSize];
        public OVERLAPPED Overlapped;
        public ulong UserData;
        public bool Pending;
        public int ConnSlot;
    }

    private struct ManagedSqe
    {
        public byte Opcode;
        public byte Flags;
        public int Fd;
        public uint Offset;
        public uint Len;
        public uint PollEvents;
        public ushort BufIndex;
        public ulong UserData;
        public ulong Addr; // For poll_remove target, connect addr, etc.
        public int AddrLen;
    }

    private struct PendingOp
    {
        public ulong UserData;
        public byte Opcode;
        public nint Fd;
        public uint Flags;
    }

    // RIO: outstanding recv ops per socket. One is enough - a new recv is posted on completion.
    private const uint RIO_OUTSTANDING_RECV_PER_SOCKET = 1;

    // Ceiling on configured sends-in-flight. RIO reserves per-request-queue resources from
    // non-paged pool at creation, so an unbounded value fails socket creation under load rather
    // than at startup.
    public const int MaxConfigurableOutstandingSends = 64;

    /// <summary>
    /// Largest registration table this backend supports: a posted operation carries its buffer id in
    /// a 16-bit index, so roughly 32k sockets at one recv and one send buffer each.
    /// </summary>
    public const int MaxRegisteredBufferCeiling = ushort.MaxValue;

    private readonly uint _outstandingSendsPerSocket;

    /// <inheritdoc/>
    public int MaxOutstandingSendsPerSocket => (int)_outstandingSendsPerSocket;

    /// <inheritdoc/>
    public bool CloseCancelsPendingIo => true;

    // =========================================================================
    // Fields
    // =========================================================================

    private readonly RIOFunctions _rio;
    private delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, uint, uint*, OVERLAPPED*, int> _fnAcceptEx;

    // Queue configuration
    private readonly uint _sqEntries;
    private uint _cqEntries;
    private readonly uint _sqMask;
    private uint _cqMask;

    // Submission queue (user-space)
    private readonly ManagedSqe* _sq;
    private uint _sqHead;
    private uint _sqTail;

    // Completion queue (user-space, stores Completion directly)
    private Completion* _cq;
    private uint _cqHead;
    private uint _cqTail;

    // RIO state
    private readonly nint _rioCq;
    private readonly uint _rioMaxConnections;
    private readonly RioConnection* _connections;

    private struct OwnedListener
    {
        public nint Socket;
        public int Family; // AcceptEx's accept socket must match it
    }

    // Owned listeners
    private OwnedListener* _ownedListeners;
    private uint _ownedListenerCount;
    private uint _ownedListenerCapacity;

    // AcceptEx pool
    private readonly AcceptExContext* _acceptPool;
    private readonly uint _acceptPoolSize;
    private uint _pendingAcceptCount;

    // Pending operations (for poll, legacy accept)
    private readonly PendingOp* _pendingOps;
    private uint _pendingCount;
    private readonly uint _pendingCapacity;

    // External buffer tracking
    private readonly uint _maxExternalBuffers;
    private readonly nint* _externalBufferIds;
    private readonly byte** _externalBufferPtrs;
    private readonly uint* _externalBufferLens;
    private uint _externalBufferCount;

    private readonly nint _completionEvent;

    // Auto-reset, so a SetEvent landing before the wait latches instead of being lost.
    private readonly nint _wakeEvent;

    // High-resolution waitable timer; the plain wait timeout quantises to the system timer
    // resolution (15.625ms default).
    private readonly nint _idleTimer;

    // One shared manual-reset event signalled when any pending AcceptEx completes.
    private readonly nint _acceptEvent;

    // High-res timer unavailable but timeBeginPeriod(1) succeeded; Dispose owes timeEndPeriod.
    private readonly bool _timerPeriodRaised;

    // Wake() calls in flight past the _disposed check; Dispose drains to zero before closing handles.
    private int _wakeGuard;

    private bool _loggedWaitFailure;
    private volatile bool _disposed;

    // =========================================================================
    // Constructor
    // =========================================================================

    public WindowsManagedRIOGroup(int maxConnections, int maxOutstandingSends = 1, int maxRegisteredBuffers = 0, int sendWorkers = 0, int directSendBudgetUs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sendWorkers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sendWorkers, MaxSendWorkers);
        ArgumentOutOfRangeException.ThrowIfNegative(directSendBudgetUs);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutstandingSends, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxOutstandingSends, MaxConfigurableOutstandingSends);

        // A posted operation carries its buffer id in a ushort, so an id past that would narrow into
        // another socket's buffer. Checked here, before anything native is allocated.
        var registeredBuffers = maxRegisteredBuffers > 0
            ? maxRegisteredBuffers
            : RingSocketManager.RequiredRegisteredBuffers(maxConnections);

        if (registeredBuffers > MaxRegisteredBufferCeiling)
        {
            throw new ArgumentOutOfRangeException(
                maxRegisteredBuffers > 0 ? nameof(maxRegisteredBuffers) : nameof(maxConnections),
                $"RIO registers at most {MaxRegisteredBufferCeiling} buffers and this needs {registeredBuffers}, " +
                "since a posted operation identifies its buffer with a 16-bit index"
            );
        }

        _outstandingSendsPerSocket = (uint)maxOutstandingSends;

        // Step 1: Initialize WinSock and load RIO function table
        _rio = LoadRIOFunctions();
        if (!_rio.IsValid)
        {
            throw new InvalidOperationException("Failed to load RIO function pointers");
        }

        // Step 2: Compute queue sizes.
        // Not scaled by the outstanding-send limit: these are user-space staging rings drained each
        // loop iteration, and DequeueRioCompletions back-pressures on them. Only the RIO completion
        // queue below must hold everything outstanding, since it corrupts rather than back-pressures.
        var mc = (uint)maxConnections;
        var queueSize = BitOperations.RoundUpToPowerOf2(mc * 2);

        _sqEntries = queueSize;
        _cqEntries = queueSize;
        _sqMask = queueSize - 1;
        _cqMask = queueSize - 1;
        _rioMaxConnections = mc;

        // Step 3: Allocate all NativeMemory blocks
        _sq = (ManagedSqe*)NativeMemory.AllocZeroed(queueSize, (nuint)sizeof(ManagedSqe));
        _cq = (Completion*)NativeMemory.AllocZeroed(queueSize, (nuint)sizeof(Completion));
        _pendingOps = (PendingOp*)NativeMemory.AllocZeroed(queueSize, (nuint)sizeof(PendingOp));
        _pendingCapacity = queueSize;

        _connections = (RioConnection*)NativeMemory.AllocZeroed(mc, (nuint)sizeof(RioConnection));

        _maxExternalBuffers = (uint)registeredBuffers;
        _externalBufferIds = (nint*)NativeMemory.AllocZeroed(_maxExternalBuffers, (nuint)sizeof(nint));
        _externalBufferPtrs = (byte**)NativeMemory.AllocZeroed(_maxExternalBuffers, (nuint)sizeof(byte*));
        _externalBufferLens = (uint*)NativeMemory.AllocZeroed(_maxExternalBuffers, sizeof(uint));

        // Step 4: Initialize connections
        for (uint i = 0; i < mc; i++)
        {
            _connections[i].Socket = INVALID_SOCKET;
            _connections[i].RequestQueue = RIO_INVALID_RQ;
        }

        // Step 5: Initialize buffer IDs to invalid
        for (uint i = 0; i < _maxExternalBuffers; i++)
        {
            _externalBufferIds[i] = RIO_INVALID_BUFFERID;
        }

        // Step 6: Create completion notification event and RIO completion queue
        _completionEvent = CreateEventW(null, 1, 0, null); // Manual reset event
        if (_completionEvent == 0)
        {
            FreeAllMemory();
            throw new InvalidOperationException("Failed to create completion notification event");
        }

        _wakeEvent = CreateEventW(null, 0, 0, null); // Auto reset event
        if (_wakeEvent == 0)
        {
            CloseHandle(_completionEvent);
            FreeAllMemory();
            throw new InvalidOperationException("Failed to create wake event");
        }

        // High-res timer requires Windows 10 1803 / Server 2019; preferred because it does not
        // touch the system timer resolution. Older hosts fall back to timeBeginPeriod(1), which
        // makes the plain wait timeout ~1ms accurate at the cost of a raised interrupt rate.
        _idleTimer = CreateWaitableTimerExW(null, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (_idleTimer == 0)
        {
            _timerPeriodRaised = timeBeginPeriod(1) == 0;
        }

        // Must cover every socket holding its full complement of recv + send ops: RIO corrupts a
        // full completion queue (RIO_CORRUPT_CQ) rather than back-pressuring.
        var rioCqSize = mc * (RIO_OUTSTANDING_RECV_PER_SOCKET + _outstandingSendsPerSocket);
        if (rioCqSize < queueSize)
        {
            rioCqSize = queueSize;
        }
        if (rioCqSize > 2_000_000)
        {
            rioCqSize = 2_000_000;
        }

        var notificationCompletion = new RIO_NOTIFICATION_COMPLETION
        {
            Type = 1, // RIO_EVENT_COMPLETION
            EventHandle = _completionEvent,
            NotifyReset = 1 // Auto-reset event on RIONotify
        };
        _rioCq = _rio.RIOCreateCompletionQueue(rioCqSize, &notificationCompletion);
        if (_rioCq == RIO_INVALID_CQ)
        {
            CloseCtorHandles();
            FreeAllMemory();
            throw new InvalidOperationException("Failed to create RIO completion queue");
        }

        // Step 7: Initialize AcceptEx pool
        var acceptPoolSize = mc < 256 ? mc : 256;
        _acceptPoolSize = acceptPoolSize;
        _acceptPool = (AcceptExContext*)NativeMemory.AllocZeroed(acceptPoolSize, (nuint)sizeof(AcceptExContext));

        for (uint i = 0; i < acceptPoolSize; i++)
        {
            _acceptPool[i].AcceptSocket = INVALID_SOCKET;
            _acceptPool[i].ConnSlot = -1;
        }

        // Shared by every pending AcceptEx: it only wakes a blocked WaitForCompletion; completion
        // itself is detected by reading OVERLAPPED.Internal, so one signal is enough.
        _acceptEvent = CreateEventW(null, 1, 0, null); // Manual reset
        if (_acceptEvent == 0)
        {
            _rio.RIOCloseCompletionQueue(_rioCq);
            NativeMemory.Free(_acceptPool);
            CloseCtorHandles();
            FreeAllMemory();
            throw new InvalidOperationException("Failed to create AcceptEx completion event");
        }

        // Step 8: Initialize owned listeners array
        _ownedListenerCapacity = 16;
        _ownedListeners = (OwnedListener*)NativeMemory.AllocZeroed(16, (nuint)sizeof(OwnedListener));

        // Last: a throw above must not leave threads behind
        if (sendWorkers > 0)
        {
            try
            {
                _directSendBudget = directSendBudgetUs * (Stopwatch.Frequency / 1_000_000.0);
                _directSendCost = InitialDirectSendCostUs * (Stopwatch.Frequency / 1_000_000.0);
                _states = new int[maxConnections];
                _staged = new bool[maxConnections];
                _directIn = new int[maxConnections];
                _receiveRequests = new ReceiveRequest[maxConnections];
                _stagedSlots = new List<int>(maxConnections);
                _workerFailures = new ConcurrentQueue<Completion>();
                _failedCommits = new ConcurrentQueue<Handoff>();
                _slotsBySocket = new Dictionary<nint, int>(maxConnections);
                _registrations = new int[maxConnections];
                _sendWorkers = new SendWorker[sendWorkers];

                for (var i = 0; i < sendWorkers; i++)
                {
                    _sendWorkers[i] = new SendWorker(this, i, maxConnections);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }
    }

    // Releases ctor-acquired kernel resources on a failed construction step.
    private void CloseCtorHandles()
    {
        if (_completionEvent != 0)
        {
            CloseHandle(_completionEvent);
        }

        if (_wakeEvent != 0)
        {
            CloseHandle(_wakeEvent);
        }

        if (_idleTimer != 0)
        {
            CloseHandle(_idleTimer);
        }

        if (_timerPeriodRaised)
        {
            timeEndPeriod(1);
        }
    }

    // =========================================================================
    // Properties
    // =========================================================================

    /// <inheritdoc/>
    public int SubmissionQueueSpace
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(_sqEntries - (_sqTail - _sqHead));
    }

    /// <inheritdoc/>
    public int CompletionQueueCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(_cqTail - _cqHead);
    }

    /// <summary>
    /// Gets the number of registered external buffers.
    /// </summary>
    public int ExternalBufferCount => (int)_externalBufferCount;

    /// <summary>
    /// Gets the maximum number of external buffers.
    /// </summary>
    public int MaxExternalBuffers => (int)_maxExternalBuffers;

    /// <inheritdoc />
    public int MaxRegisteredBuffers => (int)_maxExternalBuffers;

    // =========================================================================
    // GetSqe & CompleteOp (private hot-path helpers)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ManagedSqe* GetSqe()
    {
        if (_sqTail - _sqHead >= _sqEntries)
        {
            throw new InvalidOperationException("Submission queue is full");
        }

        var sqe = &_sq[_sqTail & _sqMask];
        Unsafe.InitBlock(sqe, 0, (uint)sizeof(ManagedSqe));
        _sqTail++;
        return sqe;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteOp(ulong userData, int result, CompletionFlags flags = CompletionFlags.None)
    {
        if (_cqTail - _cqHead >= _cqEntries)
        {
            GrowCompletionQueue();
        }

        _cq[_cqTail & _cqMask] = new Completion(userData, result, flags);
        _cqTail++;
    }

    // RIO completions wait in RIO's own queue when this one is full. Accepts, polls and failed submissions
    // have nowhere else to go, and overwriting an unread completion would lose that operation for good.
    private void GrowCompletionQueue()
    {
        var entries = _cqEntries * 2;
        var queue = (Completion*)NativeMemory.Alloc(entries, (nuint)sizeof(Completion));

        for (var i = _cqHead; i != _cqTail; i++)
        {
            queue[i & (entries - 1)] = _cq[i & _cqMask];
        }

        NativeMemory.Free(_cq);
        _cq = queue;
        _cqEntries = entries;
        _cqMask = entries - 1;
    }

    // =========================================================================
    // Prepare Methods (write directly into ManagedSqe, fully inlinable)
    // =========================================================================

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PreparePollAdd(nint fd, PollMask mask, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.PollAdd;
        sqe->Fd = (int)fd;
        sqe->PollEvents = (uint)mask;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PreparePollRemove(ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.PollRemove;
        sqe->Addr = userData;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareAccept(nint listenFd, nint addr, nint addrLen, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Accept;
        sqe->Fd = (int)listenFd;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareConnect(nint fd, nint addr, int addrLen, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Connect;
        sqe->Fd = (int)fd;
        sqe->Addr = (ulong)addr;
        sqe->AddrLen = addrLen;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareClose(nint fd, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Close;
        sqe->Fd = (int)fd;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareCancel(ulong targetUserData, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Cancel;
        sqe->Addr = targetUserData;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareShutdown(nint fd, int how, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Shutdown;
        sqe->Fd = (int)fd;
        sqe->Len = (uint)how;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareSendBuffer(int connId, int bufferId, int offset, int length, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Send;
        sqe->Flags = 0x81; // 0x80 = registered buffer, 0x01 = external buffer
        sqe->Fd = connId;
        sqe->BufIndex = (ushort)bufferId;
        sqe->Offset = (uint)offset;
        sqe->Len = (uint)length;
        sqe->UserData = userData;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrepareRecvBuffer(int connId, int bufferId, int offset, int length, ulong userData)
    {
        var sqe = GetSqe();
        sqe->Opcode = (byte)IORingOp.Recv;
        sqe->Flags = 0x81; // 0x80 = registered buffer, 0x01 = external buffer
        sqe->Fd = connId;
        sqe->BufIndex = (ushort)bufferId;
        sqe->Offset = (uint)offset;
        sqe->Len = (uint)length;
        sqe->UserData = userData;
    }

    // =========================================================================
    // Submit
    // =========================================================================

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Submit()
    {
        var submitted = 0;
        var toSubmit = _sqTail - _sqHead;

        if (_sendWorkers != null)
        {
            PlanSends(toSubmit);
        }

        for (uint i = 0; i < toSubmit; i++)
        {
            var sqe = &_sq[_sqHead & _sqMask];
            ExecuteOp(sqe);

            if (_sendsForWorkers > 0 && sqe->Opcode == (byte)IORingOp.Send)
            {
                WorkerSendQueued();
            }

            _sqHead++;
            submitted++;
        }

        if (_sendWorkers != null)
        {
            HandStagedToWorkers(atSplit: false);
            MeasureDirectSends();
        }

        return submitted;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SubmitAndWait(int waitNr)
    {
        var submitted = Submit();

        // RIO completions are only taken while there is room
        while (_cqEntries < waitNr)
        {
            GrowCompletionQueue();
        }

        while (CompletionQueueCount < waitNr)
        {
            DequeueRioCompletions();
            DrainWorkerFailures();
            ProcessPendingPolls();

            // Its sends may only complete once the caller has closed the socket
            if (HasFailedCommit())
            {
                break;
            }

            if (CompletionQueueCount >= waitNr)
            {
                break;
            }

            Thread.SpinWait(1);
        }

        return submitted;
    }

    // =========================================================================
    // Completion Notification
    // =========================================================================

    /// <inheritdoc/>
    public void WaitForCompletion(int timeoutMs)
    {
        if (_disposed)
        {
            return;
        }

        // Arm notification: resets event (NotifyReset=1) and arms CQ
        _rio.RIONotify(_rioCq);

        var handles = stackalloc nint[4];
        handles[0] = _completionEvent;
        handles[1] = _wakeEvent;
        handles[2] = _acceptEvent;
        var count = 3u;

        var waitMs = (uint)timeoutMs;

        // Prefer the high-resolution timer; the wait's own timeout quantises to the system timer
        // resolution.
        if (_idleTimer != 0 && timeoutMs > 0)
        {
            // Negative means relative, in 100ns units.
            var dueTime = -(long)timeoutMs * 10_000L;
            if (SetWaitableTimer(_idleTimer, &dueTime, 0, null, null, 0) != 0)
            {
                handles[count++] = _idleTimer;
                waitMs = INFINITE;
            }
        }

        var result = WaitForMultipleObjects(count, handles, 0, waitMs);

        if (result == WAIT_OBJECT_0 + 2 && _pendingAcceptCount == 0)
        {
            // Stale accept signal: the kernel's SetEvent landed after the scan consumed the
            // completion via the Internal read. The scan's reset is gated on the count, so
            // without this every subsequent wait would return immediately.
            ResetEvent(_acceptEvent);
        }
        else if (result == WAIT_FAILED && !_loggedWaitFailure)
        {
            // Degrades to spinning; logged once so it is not silent and cannot flood.
            _loggedWaitFailure = true;
            Console.Error.WriteLine(
                $"IORingGroup: WaitForMultipleObjects failed (error {Marshal.GetLastPInvokeError()}); the event loop will spin instead of sleeping."
            );
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// True with the high-resolution waitable timer (Windows 10 1803 / Server 2019) or the
    /// timeBeginPeriod(1) fallback; false only when both are unavailable.
    /// </remarks>
    public bool SupportsHighResolutionWait => _idleTimer != 0 || _timerPeriodRaised;

    /// <inheritdoc/>
    public void Wake()
    {
        // Guarded so Dispose can drain in-flight calls before closing the handle.
        Interlocked.Increment(ref _wakeGuard);
        try
        {
            if (_disposed || _wakeEvent == 0)
            {
                return;
            }

            SetEvent(_wakeEvent);
        }
        finally
        {
            Interlocked.Decrement(ref _wakeGuard);
        }
    }

    // =========================================================================
    // Execute Operation (dispatch SQE)
    // =========================================================================

    private void ExecuteOp(ManagedSqe* sqe)
    {
        // Handle ACCEPT via AcceptEx
        if (sqe->Opcode == (byte)IORingOp.Accept)
        {
            var listenSocket = (nint)sqe->Fd;
            if (PostAcceptEx(listenSocket, sqe->UserData))
            {
                return; // Pending
            }
            CompleteOp(sqe->UserData, -WSAGetLastError());
            return;
        }

        // External buffer operations (flags = 0x81)
        if ((sqe->Flags & 0x81) == 0x81)
        {
            ExecuteExternalBufferOp(sqe);
            return;
        }

        // RIO mode requires external buffers for RECV/SEND
        if (sqe->Opcode == (byte)IORingOp.Send || sqe->Opcode == (byte)IORingOp.Recv)
        {
            CompleteOp(sqe->UserData, -EINVAL);
            return;
        }

        // Synchronous operations
        ExecuteLegacyOp(sqe);
    }

    private void ExecuteExternalBufferOp(ManagedSqe* sqe)
    {
        var connId = sqe->Fd;
        if (connId < 0 || (uint)connId >= _rioMaxConnections)
        {
            CompleteOp(sqe->UserData, -EINVAL);
            return;
        }

        var conn = &_connections[connId];
        if (!conn->Active || conn->RequestQueue == RIO_INVALID_RQ)
        {
            CompleteOp(sqe->UserData, -ENOTCONN);
            return;
        }

        var extBufId = sqe->BufIndex;
        if (extBufId >= _maxExternalBuffers || _externalBufferIds[extBufId] == RIO_INVALID_BUFFERID)
        {
            CompleteOp(sqe->UserData, -EINVAL);
            return;
        }

        // Validate offset + length
        var offset = sqe->Offset;
        if (offset + sqe->Len > _externalBufferLens[extBufId])
        {
            CompleteOp(sqe->UserData, -EINVAL);
            return;
        }

        var buf = new RIO_BUF
        {
            BufferId = _externalBufferIds[extBufId],
            Offset = offset,
            Length = sqe->Len
        };

        var success = 0;
        var retries = 0;
        const int maxRetries = 3;

        var forWorker = _sendsForWorkers > 0 && sqe->Opcode == (byte)IORingOp.Send;
        var sendFlags = forWorker ? RIO_MSG_DEFER : 0u;
        var timed = !forWorker && _directSendBudget > 0;

        if (sqe->Opcode == (byte)IORingOp.Send)
        {
            WaitForHandBack(connId);
        }
        else if (TryLeaveReceive(connId, in buf, sqe->UserData))
        {
            return;
        }

        if (sqe->Opcode == (byte)IORingOp.Recv)
        {
            while (success == 0 && retries < maxRetries)
            {
                WSASetLastError(0);
                success = _rio.RIOReceive(conn->RequestQueue, &buf, 1, 0, (void*)sqe->UserData);
                if (success == 0)
                {
                    var err = WSAGetLastError();
                    if (err == WSAENOBUFS && retries < maxRetries - 1)
                    {
                        DequeueRioCompletions();
                        retries++;
                    }
                    else
                    {
                        CompleteOp(sqe->UserData, -err);
                        return;
                    }
                }
            }
        }
        else if (sqe->Opcode == (byte)IORingOp.Send)
        {
            while (success == 0 && retries < maxRetries)
            {
                WSASetLastError(0);
                var start = timed ? Stopwatch.GetTimestamp() : 0;
                success = _rio.RIOSend(conn->RequestQueue, &buf, 1, sendFlags, (void*)sqe->UserData);
                if (timed && success != 0)
                {
                    _directSendTicks += Stopwatch.GetTimestamp() - start;
                    _directSends++;
                }

                if (success == 0)
                {
                    var err = WSAGetLastError();
                    if (err == WSAENOBUFS && retries < maxRetries - 1)
                    {
                        DequeueRioCompletions();
                        retries++;
                    }
                    else
                    {
                        CompleteOp(sqe->UserData, -err);
                        return;
                    }
                }
            }
        }

        if (forWorker)
        {
            StageForWorker(connId);
        }
        else if (_staged != null && sqe->Opcode == (byte)IORingOp.Send)
        {
            _staged[connId] = false; // a send without DEFER starts those before it
        }

        // Operation pending, completion will come from RIO CQ
    }

    private void ExecuteLegacyOp(ManagedSqe* sqe)
    {
        var fd = (nint)sqe->Fd;

        switch (sqe->Opcode)
        {
            case (byte)IORingOp.PollAdd:
                if (_pendingCount < _pendingCapacity)
                {
                    _pendingOps[_pendingCount++] = new PendingOp
                    {
                        UserData = sqe->UserData,
                        Opcode = sqe->Opcode,
                        Fd = fd,
                        Flags = sqe->PollEvents
                    };
                }
                break;

            case (byte)IORingOp.Close:
                Reclaim(fd);
                var closeRes = closesocket(fd) == 0 ? 0 : -WSAGetLastError();
                if (closeRes == 0)
                {
                    TryLeaveClose(fd); // only drops the registration: no worker has it
                }

                CompleteOp(sqe->UserData, closeRes);
                break;

            case (byte)IORingOp.Shutdown:
                Reclaim(fd);
                var shutdownRes = shutdown(fd, (int)sqe->Len);
                CompleteOp(sqe->UserData, shutdownRes == 0 ? 0 : -WSAGetLastError());
                break;

            case (byte)IORingOp.Cancel:
                // Cancel not directly supported; complete as no-op
                CompleteOp(sqe->UserData, 0);
                break;

            default:
                CompleteOp(sqe->UserData, -ENOSYS);
                break;
        }
    }

    // =========================================================================
    // RIO Completion Dequeuing
    // =========================================================================

    private void DequeueRioCompletions()
    {
        // Unthrottled: the scan is a plain memory read per pending slot, and a skipped scan
        // leaves the accept event signaled, turning every wait into an immediate return.
        CheckAcceptExCompletions();

        if (_rioCq == RIO_INVALID_CQ)
        {
            return;
        }

        const int batchSize = 256;
        var results = stackalloc RIORESULT[batchSize];

        // Every socket's receives and sends share this queue in order, so completions left behind delay
        // the receives queued after them. Bounded: a pass posts nothing new, and each socket has at most
        // its reserved operations outstanding.
        while (true)
        {
            // Check user-space CQ space (back-pressure)
            var cqSpace = _cqEntries - (_cqTail - _cqHead);
            if (cqSpace == 0)
            {
                return;
            }

            var maxDequeue = cqSpace < batchSize ? cqSpace : batchSize;
            var count = _rio.RIODequeueCompletion(_rioCq, results, maxDequeue);

            if (count == RIO_CORRUPT_CQ)
            {
                return;
            }

            for (uint i = 0; i < count; i++)
            {
                var userData = (ulong)results[i].RequestContext;
                var res = results[i].Status == 0
                    ? (int)results[i].BytesTransferred
                    : -results[i].Status;
                CompleteOp(userData, res);
            }

            if (count < maxDequeue)
            {
                return;
            }
        }
    }

    private void ProcessPendingPolls()
    {
        for (uint i = 0; i < _pendingCount;)
        {
            var op = &_pendingOps[i];
            var completed = false;

            if (op->Opcode == (byte)IORingOp.PollAdd)
            {
                var pfd = new WSAPOLLFD
                {
                    fd = op->Fd,
                    events = LinuxToWindowsPoll(op->Flags),
                    revents = 0
                };

                var result = WSAPoll(&pfd, 1, 0);
                if (result > 0)
                {
                    CompleteOp(op->UserData, (int)WindowsToLinuxPoll(pfd.revents));
                    completed = true;
                }
                else if (result < 0)
                {
                    CompleteOp(op->UserData, -WSAGetLastError());
                    completed = true;
                }
            }

            if (completed)
            {
                _pendingOps[i] = _pendingOps[--_pendingCount];
            }
            else
            {
                i++;
            }
        }
    }

    // =========================================================================
    // PeekCompletions & AdvanceCompletionQueue
    // =========================================================================

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PeekCompletions(Span<Completion> completions)
    {
        // Drain RIO completions + check AcceptEx + process polls
        DequeueRioCompletions();
        DrainWorkerFailures();
        ProcessPendingPolls();

        var available = _cqTail - _cqHead;
        var count = Math.Min((int)available, completions.Length);

        for (var i = 0; i < count; i++)
        {
            completions[i] = _cq[(_cqHead + (uint)i) & _cqMask];
        }

        return count;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AdvanceCompletionQueue(int count)
    {
        _cqHead += (uint)count;
    }

    // =========================================================================
    // Socket Registration
    // =========================================================================

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RegisterSocket(nint socket)
    {
        if (socket == INVALID_SOCKET)
        {
            return -1;
        }

        // Check if already registered
        for (uint i = 0; i < _rioMaxConnections; i++)
        {
            if (_connections[i].Active && _connections[i].Socket == socket)
            {
                return (int)i;
            }
        }

        // Find free slot
        var slot = -1;
        for (uint i = 0; i < _rioMaxConnections; i++)
        {
            if (!_connections[i].Active && !IsSendUncommitted((int)i))
            {
                slot = (int)i;
                break;
            }
        }

        if (slot < 0)
        {
            return -1;
        }

        var conn = &_connections[slot];

        WSASetLastError(0);
        conn->RequestQueue = _rio.RIOCreateRequestQueue(
            socket,
            RIO_OUTSTANDING_RECV_PER_SOCKET, 1,  // maxRecv, maxRecvBuf
            _outstandingSendsPerSocket, 1,       // maxSend, maxSendBuf
            _rioCq, _rioCq,                 // recvCq, sendCq
            (void*)slot               // context
        );

        if (conn->RequestQueue == RIO_INVALID_RQ)
        {
            return -1;
        }

        conn->Socket = socket;
        conn->Active = true;
        if (_slotsBySocket != null)
        {
            _slotsBySocket[socket] = slot;
            _registrations![slot]++;
        }

        return slot;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UnregisterSocket(int connId)
    {
        if (connId < 0 || (uint)connId >= _rioMaxConnections)
        {
            return;
        }

        var conn = &_connections[connId];
        if (!conn->Active)
        {
            return;
        }

        // The caller may close the socket by other means next. One closed first is already with its worker.
        Reclaim(conn->Socket);
        _slotsBySocket?.Remove(conn->Socket);

        // RQ is automatically cleaned up when socket closes
        conn->Socket = INVALID_SOCKET;
        conn->RequestQueue = RIO_INVALID_RQ;
        conn->Active = false;
    }

    // =========================================================================
    // Buffer Registration
    // =========================================================================

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RegisterBuffer(IORingBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        // Find free slot
        var slot = -1;
        for (uint i = 0; i < _maxExternalBuffers; i++)
        {
            if (_externalBufferIds[i] == RIO_INVALID_BUFFERID)
            {
                slot = (int)i;
                break;
            }
        }

        // Belt to the constructor's braces: never hand out an id the posting sites would narrow
        if (slot < 0 || slot > MaxRegisteredBufferCeiling)
        {
            return -1;
        }

        var bufId = _rio.RIORegisterBuffer((byte*)buffer.Pointer, (uint)buffer.VirtualSize);
        if (bufId == RIO_INVALID_BUFFERID)
        {
            return -1;
        }

        _externalBufferIds[slot] = bufId;
        _externalBufferPtrs[slot] = (byte*)buffer.Pointer;
        _externalBufferLens[slot] = (uint)buffer.VirtualSize;
        _externalBufferCount++;

        return slot;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UnregisterBuffer(int bufferId)
    {
        if (bufferId < 0 || (uint)bufferId >= _maxExternalBuffers)
        {
            return;
        }

        if (_externalBufferIds[bufferId] != RIO_INVALID_BUFFERID)
        {
            _rio.RIODeregisterBuffer(_externalBufferIds[bufferId]);
            _externalBufferIds[bufferId] = RIO_INVALID_BUFFERID;
            _externalBufferPtrs[bufferId] = null;
            _externalBufferLens[bufferId] = 0;
            if (_externalBufferCount > 0)
            {
                _externalBufferCount--;
            }
        }
    }

    // =========================================================================
    // Listener Management
    // =========================================================================

    /// <inheritdoc/>
    public nint CreateListener(string bindAddress, ushort port, int backlog) =>
        CreateListener(bindAddress, port, backlog, dualMode: false);

    /// <inheritdoc/>
    public nint CreateListener(string bindAddress, ushort port, int backlog, bool dualMode)
    {
        if (!NativeSocketAddress.TryCreate(bindAddress, port, SocketAddressLayout.Windows, out var addr))
        {
            return -1;
        }

        EnsureWinsockInitialized();

        // Listener MUST have WSA_FLAG_REGISTERED_IO for AcceptEx sockets to work with RIO
        var listener = WSASocketW(addr.Family, SOCK_STREAM, IPPROTO_TCP, null, 0, WSA_FLAG_REGISTERED_IO);
        if (listener == INVALID_SOCKET)
        {
            return -1;
        }

        // SO_REUSEADDR
        var opt = 1;
        setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &opt, sizeof(int));

        // Non-blocking
        var mode = 1u;
        ioctlsocket(listener, FIONBIO, &mode);

        // Explicit either way: the OS default differs (Linux usually 0, Windows and BSD 1).
        if (addr.IsIPv6)
        {
            var v6Only = dualMode ? 0 : 1;
            if (setsockopt(listener, SocketAddressLayout.IPPROTO_IPV6, SocketAddressLayout.Windows.Ipv6V6Only, &v6Only, sizeof(int)) < 0)
            {
                closesocket(listener);
                return -1;
            }
        }

        fixed (byte* sa = addr.Bytes)
        {
            if (bind(listener, sa, addr.Bytes.Length) == SOCKET_ERROR)
            {
                closesocket(listener);
                return -1;
            }
        }

        if (listen(listener, backlog) == SOCKET_ERROR)
        {
            closesocket(listener);
            return -1;
        }

        // Track listener
        if (_ownedListenerCount >= _ownedListenerCapacity)
        {
            var newCapacity = _ownedListenerCapacity * 2;
            var newArray = (OwnedListener*)NativeMemory.Realloc(_ownedListeners, newCapacity * (nuint)sizeof(OwnedListener));
            _ownedListeners = newArray;
            _ownedListenerCapacity = newCapacity;
        }
        _ownedListeners[_ownedListenerCount++] = new OwnedListener { Socket = listener, Family = addr.Family };

        // Cache AcceptEx function pointer
        if (_fnAcceptEx == null)
        {
            _fnAcceptEx = LoadAcceptEx(listener);
        }

        return listener;
    }

    /// <inheritdoc/>
    public void CloseListener(nint listener)
    {
        if (listener == INVALID_SOCKET)
        {
            return;
        }

        // Cancel pending AcceptEx operations for this listener
        for (uint i = 0; i < _acceptPoolSize; i++)
        {
            var ctx = &_acceptPool[i];
            if (ctx->Pending && ctx->ListenSocket == listener)
            {
                CancelIoEx(listener, &ctx->Overlapped);

                if (ctx->AcceptSocket != INVALID_SOCKET)
                {
                    closesocket(ctx->AcceptSocket);
                    ctx->AcceptSocket = INVALID_SOCKET;
                }

                if (ctx->ConnSlot >= 0 && (uint)ctx->ConnSlot < _rioMaxConnections)
                {
                    _connections[ctx->ConnSlot].Reserved = false;
                }

                ctx->Pending = false;
                _pendingAcceptCount--;
                ctx->ConnSlot = -1;
            }
        }

        // Remove from owned listeners
        for (uint i = 0; i < _ownedListenerCount; i++)
        {
            if (_ownedListeners[i].Socket == listener)
            {
                for (var j = i; j < _ownedListenerCount - 1; j++)
                {
                    _ownedListeners[j] = _ownedListeners[j + 1];
                }
                _ownedListenerCount--;
                break;
            }
        }

        closesocket(listener);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ConfigureSocket(nint socket)
    {
        if (socket == INVALID_SOCKET)
        {
            return;
        }

        // Non-blocking
        var mode = 1u;
        ioctlsocket(socket, FIONBIO, &mode);

        // TCP_NODELAY
        var opt = 1;
        setsockopt(socket, IPPROTO_TCP_LEVEL, TCP_NODELAY, &opt, sizeof(int));

        // Disable linger
        var lin = new LINGER { l_onoff = 0, l_linger = 0 };
        setsockopt(socket, SOL_SOCKET, SO_LINGER, &lin, sizeof(LINGER));
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CloseSocket(nint socket)
    {
        if (socket != INVALID_SOCKET)
        {
            if (!TryLeaveClose(socket))
            {
                closesocket(socket);
            }
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shutdown(nint socket, int how)
    {
        if (socket != INVALID_SOCKET)
        {
            // A full shutdown is how a connection is aborted, which must not wait for a worker
            if (how == SD_SEND)
            {
                Reclaim(socket);
            }

            shutdown(socket, how);
        }
    }

    // =========================================================================
    // AcceptEx Support
    // =========================================================================

    /// <summary>
    /// Address family of <paramref name="listenSocket"/>: recorded for listeners this ring created,
    /// read back from the socket for one created elsewhere.
    /// </summary>
    private int GetListenerFamily(nint listenSocket)
    {
        for (uint i = 0; i < _ownedListenerCount; i++)
        {
            if (_ownedListeners[i].Socket == listenSocket)
            {
                return _ownedListeners[i].Family;
            }
        }

        // SOCKADDR_STORAGE; the family is its leading host-order ushort.
        var storage = stackalloc byte[128];
        var len = 128;
        return getsockname(listenSocket, storage, &len) == 0 ? *(ushort*)storage : AF_INET;
    }

    private bool PostAcceptEx(nint listenSocket, ulong userData)
    {
        // Load AcceptEx if not already done
        if (_fnAcceptEx == null)
        {
            _fnAcceptEx = LoadAcceptEx(listenSocket);
            if (_fnAcceptEx == null)
            {
                return false;
            }
        }

        // Find free slot in accept pool
        var slot = -1;
        for (uint i = 0; i < _acceptPoolSize; i++)
        {
            if (!_acceptPool[i].Pending)
            {
                slot = (int)i;
                break;
            }
        }

        if (slot < 0)
        {
            return false;
        }

        var ctx = &_acceptPool[slot];

        // Must match the listener's family: a mismatched socket still accepts, but getpeername fails.
        ctx->AcceptSocket = WSASocketW(GetListenerFamily(listenSocket), SOCK_STREAM, IPPROTO_TCP, null, 0,
            WSA_FLAG_OVERLAPPED | WSA_FLAG_REGISTERED_IO);
        if (ctx->AcceptSocket == INVALID_SOCKET)
        {
            return false;
        }

        // Reserve connection slot (must check both Active AND Reserved)
        var connSlot = -1;
        for (uint i = 0; i < _rioMaxConnections; i++)
        {
            if (!_connections[i].Active && !_connections[i].Reserved)
            {
                connSlot = (int)i;
                break;
            }
        }

        if (connSlot < 0)
        {
            closesocket(ctx->AcceptSocket);
            ctx->AcceptSocket = INVALID_SOCKET;
            return false;
        }

        // Mark slot as reserved immediately to prevent collision
        _connections[connSlot].Reserved = true;

        ctx->ConnSlot = connSlot;
        ctx->ListenSocket = listenSocket;
        ctx->UserData = userData;
        ctx->Pending = true;
        _pendingAcceptCount++;

        // Zeroing leaves Internal at 0, which the completion scan would read as "finished".
        Unsafe.InitBlock(&ctx->Overlapped, 0, (uint)sizeof(OVERLAPPED));
        ctx->Overlapped.Internal = STATUS_PENDING;
        ctx->Overlapped.hEvent = _acceptEvent;

        // Post AcceptEx
        uint bytesReceived = 0;
        var result = _fnAcceptEx(
            listenSocket,
            ctx->AcceptSocket,
            ctx->Buffer,
            0, // Don't receive data with accept
            AcceptExAddrSize,
            AcceptExAddrSize,
            &bytesReceived,
            &ctx->Overlapped
        );

        if (result == 0) // FALSE = potentially pending
        {
            var err = WSAGetLastError();
            if (err != ERROR_IO_PENDING)
            {
                // Real error
                _connections[connSlot].Reserved = false;
                closesocket(ctx->AcceptSocket);
                ctx->AcceptSocket = INVALID_SOCKET;
                ctx->Pending = false;
                _pendingAcceptCount--;
                ctx->ConnSlot = -1;
                return false;
            }
        }

        return true;
    }

    private void CheckAcceptExCompletions()
    {
        if (_pendingAcceptCount == 0)
        {
            return;
        }

        // Reset before scanning: a completion landing mid-scan re-signals and forces a rescan;
        // resetting afterwards would swallow it.
        ResetEvent(_acceptEvent);

        uint found = 0;
        for (uint i = 0; i < _acceptPoolSize; i++)
        {
            var ctx = &_acceptPool[i];
            if (!ctx->Pending)
            {
                continue;
            }

            // Plain memory read of the kernel-written status -- what HasOverlappedIoCompleted
            // expands to. Replaces a WaitForSingleObject syscall per pending slot.
            if (ctx->Overlapped.Internal == STATUS_PENDING)
            {
                // Early exit: if we've checked all pending slots, stop scanning
                if (++found >= _pendingAcceptCount)
                {
                    return;
                }

                continue;
            }

            ctx->Pending = false;
            _pendingAcceptCount--;

            // Get result
            uint bytesTransferred = 0;
            var result = GetOverlappedResult(ctx->ListenSocket, &ctx->Overlapped, &bytesTransferred, 0);

            if (result != 0) // TRUE = success
            {
                // Update socket context so getpeername works
                var listenSocketCopy = ctx->ListenSocket;
                setsockopt(ctx->AcceptSocket, SOL_SOCKET, SO_UPDATE_ACCEPT_CONTEXT,
                    &listenSocketCopy, sizeof(nint));

                // Clear reservation (RQ will be created via RegisterSocket)
                var connSlot = ctx->ConnSlot;
                if (connSlot >= 0 && (uint)connSlot < _rioMaxConnections)
                {
                    _connections[connSlot].Reserved = false;
                }

                // Return socket handle as result
                CompleteOp(ctx->UserData, (int)ctx->AcceptSocket);

                // Reset context for reuse
                ctx->AcceptSocket = INVALID_SOCKET;
            }
            else
            {
                // AcceptEx failed
                var err = Marshal.GetLastPInvokeError();
                CompleteOp(ctx->UserData, -err);

                if (ctx->AcceptSocket != INVALID_SOCKET)
                {
                    closesocket(ctx->AcceptSocket);
                    ctx->AcceptSocket = INVALID_SOCKET;
                }

                var connSlot = ctx->ConnSlot;
                if (connSlot >= 0 && (uint)connSlot < _rioMaxConnections)
                {
                    _connections[connSlot].Reserved = false;
                }
            }

            ctx->ConnSlot = -1;
        }
    }

    // =========================================================================
    // Dispose
    // =========================================================================

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Drain in-flight Wake() calls before closing any handle they may touch.
        var spinner = new SpinWait();
        while (Volatile.Read(ref _wakeGuard) != 0)
        {
            spinner.SpinOnce();
        }

        // Before anything they could touch is closed or freed
        StopSendWorkers();

        // Cancel pending AcceptEx and cleanup pool
        if (_acceptPool != null)
        {
            var pendingCancels = false;
            for (uint i = 0; i < _acceptPoolSize; i++)
            {
                var ctx = &_acceptPool[i];
                if (ctx->Pending && ctx->ListenSocket != INVALID_SOCKET)
                {
                    CancelIoEx(ctx->ListenSocket, &ctx->Overlapped);
                    pendingCancels = true;
                }
            }

            // CancelIoEx is asynchronous: the kernel writes the final status into each OVERLAPPED
            // (inside _acceptPool) when the cancel completes, so the pool cannot be freed until
            // every pending slot reaches a final state.
            var safeToFree = true;
            if (pendingCancels)
            {
                var deadline = Environment.TickCount64 + 2000;
                for (uint i = 0; i < _acceptPoolSize && safeToFree; i++)
                {
                    var ctx = &_acceptPool[i];
                    while (ctx->Pending && ctx->Overlapped.Internal == STATUS_PENDING)
                    {
                        if (Environment.TickCount64 >= deadline)
                        {
                            safeToFree = false;
                            break;
                        }

                        Thread.Yield();
                    }
                }
            }

            for (uint i = 0; i < _acceptPoolSize; i++)
            {
                var ctx = &_acceptPool[i];
                if (ctx->AcceptSocket != INVALID_SOCKET)
                {
                    closesocket(ctx->AcceptSocket);
                }
            }

            if (safeToFree)
            {
                NativeMemory.Free(_acceptPool);
            }
            else
            {
                // Leak rather than free memory the kernel may still write to.
                Console.Error.WriteLine(
                    "IORingGroup: a cancelled AcceptEx did not complete in time; leaking the accept pool instead of freeing it."
                );
            }
        }

        // Cleanup owned listeners
        if (_ownedListeners != null)
        {
            for (uint i = 0; i < _ownedListenerCount; i++)
            {
                if (_ownedListeners[i].Socket != INVALID_SOCKET)
                {
                    closesocket(_ownedListeners[i].Socket);
                }
            }
            NativeMemory.Free(_ownedListeners);
            _ownedListeners = null;
        }

        // Cleanup connections
        if (_connections != null)
        {
            for (uint i = 0; i < _rioMaxConnections; i++)
            {
                var conn = &_connections[i];
                if ((conn->Active || conn->Reserved) && conn->Socket != INVALID_SOCKET)
                {
                    closesocket(conn->Socket);
                }
            }
        }

        // Close RIO CQ
        if (_rioCq != RIO_INVALID_CQ)
        {
            _rio.RIOCloseCompletionQueue(_rioCq);
        }

        if (_completionEvent != 0)
        {
            CloseHandle(_completionEvent);
        }

        if (_wakeEvent != 0)
        {
            CloseHandle(_wakeEvent);
        }

        if (_idleTimer != 0)
        {
            CloseHandle(_idleTimer);
        }

        if (_timerPeriodRaised)
        {
            timeEndPeriod(1);
        }

        if (_acceptEvent != 0)
        {
            CloseHandle(_acceptEvent);
        }

        // Deregister external buffers
        for (uint i = 0; i < _maxExternalBuffers; i++)
        {
            if (_externalBufferIds[i] != RIO_INVALID_BUFFERID)
            {
                _rio.RIODeregisterBuffer(_externalBufferIds[i]);
            }
        }

        FreeAllMemory();
    }

    private void FreeAllMemory()
    {
        if (_sq != null) NativeMemory.Free(_sq);
        if (_cq != null) NativeMemory.Free(_cq);
        if (_connections != null) NativeMemory.Free(_connections);
        if (_pendingOps != null) NativeMemory.Free(_pendingOps);
        if (_externalBufferIds != null) NativeMemory.Free(_externalBufferIds);
        if (_externalBufferPtrs != null) NativeMemory.Free(_externalBufferPtrs);
        if (_externalBufferLens != null) NativeMemory.Free(_externalBufferLens);
    }
}
