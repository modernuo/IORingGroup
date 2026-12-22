// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using static System.Network.Windows.RIOInterop;

namespace System.Network.Windows;

/// <summary>
/// Optional send workers. The owning thread queues a send with <c>RIO_MSG_DEFER</c>, which costs almost
/// nothing, and a worker commits it, which is where TCP does its work.
/// </summary>
/// <remarks>
/// A request queue is not thread safe, so it always has one owner. <see cref="Submit"/> hands each
/// connection it queued a send for to a worker, which commits and hands it back. Until then the owning
/// thread leaves the queue alone: a receive or a close it needs meanwhile is left as a request in the
/// connection's state, and the worker carries it out before handing back. <see cref="RingSocketManager"/>
/// sends no more to a connection until then; a caller that does so directly waits for the hand-back.
/// Windows may start a deferred send early, so an uncommitted send can already have arrived.
/// With a direct send budget the workers only get what the owning thread has no time for: the front of the
/// queue, so they start on it while the owning thread sends the rest. Only as many workers get a share as it
/// takes to finish in about the same time; the others stay asleep. Any worker may take any connection, since
/// it is back with the owning thread before its next send.
/// Without workers none of this is allocated.
/// </remarks>
public sealed unsafe partial class WindowsManagedRIOGroup
{
    public const int MaxSendWorkers = 16;

    private const uint RIO_MSG_DEFER = 0x02;
    private const uint RIO_MSG_COMMIT_ONLY = 0x08;
    private const int SD_SEND = 1;

    // Connection state; 0 means the owning thread has the request queue
    private const int WithWorker = 1;
    private const int ReceiveWanted = 2;
    private const int CloseWanted = 4;

    // Copied at hand-off, so the owning thread can release the slot's own record meanwhile
    private struct Handoff
    {
        public int Slot;
        public int Registration;
        public nint RequestQueue;
        public nint Socket;
    }

    private struct ReceiveRequest
    {
        public RIO_BUF Buffer;
        public ulong UserData;
    }

    private readonly SendWorker[]? _sendWorkers;

    // Per connection slot; null without workers
    private readonly int[]? _states;
    private readonly bool[]? _staged;
    private readonly ReceiveRequest[]? _receiveRequests;
    private readonly int[]? _registrations; // counts the sockets a slot has had

    // The last split submit in which a slot had a send among those left to the owning thread
    private readonly int[]? _directIn;
    private int _submitNumber;

    // Slots sent to since the last hand-off
    private readonly List<int>? _stagedSlots;

    // Close is by handle
    private readonly Dictionary<nint, int>? _slotsBySocket;

    // What a worker has to report; only failures, so normally empty
    private readonly ConcurrentQueue<Completion>? _workerFailures;
    private readonly ConcurrentQueue<Handoff>? _failedCommits;

    // A first guess, replaced by measurements
    private const double InitialDirectSendCostUs = 16;

    // Keeps the measurement alive when sends turn expensive
    private const int MinDirectSends = 4;

    // In Stopwatch ticks. A budget of 0 leaves every send to the workers.
    private readonly double _directSendBudget;
    private double _directSendCost;

    // Of the submit under way
    private int _sendsForWorkers;
    private int _directSends;
    private long _directSendTicks;

    // For tests: the next commit fails
    internal int FailNextCommit;

    /// <inheritdoc/>
    public int SendWorkers => _sendWorkers?.Length ?? 0;

    /// <inheritdoc/>
    public bool IsSendUncommitted(int connId) =>
        _states != null && (uint)connId < (uint)_states.Length && Volatile.Read(ref _states[connId]) != 0;

    /// <inheritdoc/>
    public bool SendWorkersIdle
    {
        get
        {
            if (_sendWorkers != null)
            {
                foreach (var worker in _sendWorkers)
                {
                    if (!worker.IsIdle)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public bool TryTakeFailedSend(out int connId, out nint socket)
    {
        if (HasFailedCommit())
        {
            _failedCommits!.TryDequeue(out var failed);
            connId = failed.Slot;
            socket = failed.Socket;
            return true;
        }

        connId = -1;
        socket = INVALID_SOCKET;
        return false;
    }

    // Drops those of sockets closed since, whose handle and slot may belong to another by now
    private bool HasFailedCommit()
    {
        while (_failedCommits != null && _failedCommits.TryPeek(out var failed))
        {
            if (_slotsBySocket!.TryGetValue(failed.Socket, out var slot) && slot == failed.Slot &&
                _registrations![slot] == failed.Registration)
            {
                return true;
            }

            _failedCommits.TryDequeue(out _);
        }

        return false;
    }

    // For tests
    internal int UsedSendWorkers
    {
        get
        {
            var used = 0;
            foreach (var worker in _sendWorkers ?? [])
            {
                used += worker.Used ? 1 : 0;
            }

            return used;
        }
    }

    // For tests: holds connections with their workers
    internal void PauseSendWorkers()
    {
        if (_sendWorkers == null)
        {
            return;
        }

        foreach (var worker in _sendWorkers)
        {
            worker.RequestPause();
        }

        foreach (var worker in _sendWorkers)
        {
            worker.WaitUntilParked();
        }
    }

    internal void ResumeSendWorkers()
    {
        if (_sendWorkers == null)
        {
            return;
        }

        foreach (var worker in _sendWorkers)
        {
            worker.Resume();
        }
    }

    // Decides how many of the sends about to be submitted the workers get
    private void PlanSends(uint count)
    {
        if (_directSendBudget <= 0)
        {
            _sendsForWorkers = int.MaxValue;
            return;
        }

        var sends = 0;
        for (uint i = 0; i < count; i++)
        {
            if (_sq[(_sqHead + i) & _sqMask].Opcode == (byte)IORingOp.Send)
            {
                sends++;
            }
        }

        var direct = Math.Min(sends, Math.Max(MinDirectSends, (int)(_directSendBudget / _directSendCost)));
        _sendsForWorkers = sends - direct;

        if (_sendsForWorkers == 0)
        {
            return;
        }

        _submitNumber++;
        for (var i = count; direct > 0; i--)
        {
            var sqe = &_sq[(_sqHead + i - 1) & _sqMask];
            if (sqe->Opcode == (byte)IORingOp.Send)
            {
                direct--;
                if ((uint)sqe->Fd < (uint)_directIn!.Length)
                {
                    _directIn[sqe->Fd] = _submitNumber;
                }
            }
        }
    }

    // Counted whether or not the send succeeded, to keep in step with the plan
    private void WorkerSendQueued()
    {
        if (--_sendsForWorkers == 0)
        {
            HandStagedToWorkers(atSplit: true);
        }
    }

    private void MeasureDirectSends()
    {
        // Too few say little about the cost
        if (_directSends >= MinDirectSends)
        {
            // Limited, since one preempted send can take a thousand times as long
            var cost = Math.Clamp((double)_directSendTicks / _directSends, 1, _directSendCost * 4);
            _directSendCost += (cost - _directSendCost) / 16;
        }

        _directSends = 0;
        _directSendTicks = 0;
    }

    private void StageForWorker(int slot)
    {
        if (!_staged![slot])
        {
            _staged[slot] = true;
            _stagedSlots!.Add(slot);
        }
    }

    // Everything queued per connection goes out in one commit, so a connection counts once however many sends
    // it has. At the split, those that also send directly stay staged: that send starts the rest.
    private void HandStagedToWorkers(bool atSplit)
    {
        var staged = 0;
        foreach (var slot in _stagedSlots!)
        {
            staged += IsForWorker(slot, atSplit) ? 1 : 0;
        }

        if (staged == 0 && (atSplit || _stagedSlots.Count == 0))
        {
            return;
        }

        var workers = _sendWorkers!.Length;
        Span<uint> load = stackalloc uint[MaxSendWorkers];
        if (_directSendBudget > 0)
        {
            var waiting = (uint)staged;
            for (var i = 0; i < workers; i++)
            {
                waiting += load[i] = _sendWorkers[i].Backlog;
            }

            workers = (int)Math.Clamp(Math.Ceiling(waiting * _directSendCost / _directSendBudget), 1, workers);
        }

        var kept = 0;
        for (var i = 0; i < _stagedSlots.Count; i++)
        {
            var slot = _stagedSlots[i];
            if (!IsForWorker(slot, atSplit))
            {
                if (_staged![slot])
                {
                    _stagedSlots[kept++] = slot;
                }

                continue;
            }

            _staged![slot] = false;
            _states![slot] = WithWorker; // published with the worker's tail

            var worker = _directSendBudget > 0 ? LeastLoaded(load[..workers]) : slot % workers;
            load[worker]++;
            _sendWorkers[worker].Add(HandoffFor(slot));
        }

        _stagedSlots.RemoveRange(kept, _stagedSlots.Count - kept);

        foreach (var worker in _sendWorkers)
        {
            worker.Publish();
        }
    }

    // Not staged any more once committed for a close or shutdown
    private bool IsForWorker(int slot, bool atSplit) =>
        _staged![slot] && !(atSplit && _directIn![slot] == _submitNumber);

    private static int LeastLoaded(ReadOnlySpan<uint> load)
    {
        var least = 0;
        for (var i = 1; i < load.Length; i++)
        {
            if (load[i] < load[least])
            {
                least = i;
            }
        }

        return least;
    }

    private Handoff HandoffFor(int slot) => new()
    {
        Slot = slot,
        Registration = _registrations![slot],
        RequestQueue = _connections[slot].RequestQueue,
        Socket = _connections[slot].Socket
    };

    // Asks the worker holding the slot to do something first. False: it has been handed back.
    private bool TryRequest(int slot, int request)
    {
        var state = Volatile.Read(ref _states![slot]);
        while (state != 0)
        {
            var seen = Interlocked.CompareExchange(ref _states[slot], state | request, state);
            if (seen == state)
            {
                return true;
            }

            state = seen;
        }

        return false;
    }

    private bool TryLeaveReceive(int slot, in RIO_BUF buffer, ulong userData)
    {
        if (_states == null)
        {
            return false;
        }

        var state = Volatile.Read(ref _states[slot]);
        if (state == 0)
        {
            return false;
        }

        // One receive may be outstanding, as on the request queue itself
        if ((state & ReceiveWanted) != 0)
        {
            CompleteOp(userData, -WSAENOBUFS);
            return true;
        }

        _receiveRequests![slot] = new ReceiveRequest { Buffer = buffer, UserData = userData };
        return TryRequest(slot, ReceiveWanted);
    }

    // RingSocketManager never sends to a connection a worker holds; this covers direct users of the ring
    private void WaitForHandBack(int slot)
    {
        var spinner = new SpinWait();
        while (_states != null && Volatile.Read(ref _states[slot]) != 0)
        {
            spinner.SpinOnce();
        }
    }

    // True when a worker holds the connection and will close the socket itself
    private bool TryLeaveClose(nint socket)
    {
        if (_slotsBySocket == null || !_slotsBySocket.Remove(socket, out var slot))
        {
            return false;
        }

        // Polled on this thread, which must not overlap the worker's close
        for (uint i = 0; i < _pendingCount;)
        {
            if (_pendingOps[i].Fd == socket)
            {
                CompleteOp(_pendingOps[i].UserData, -ENOTCONN);
                _pendingOps[i] = _pendingOps[--_pendingCount];
            }
            else
            {
                i++;
            }
        }

        if (TryRequest(slot, CloseWanted))
        {
            return true;
        }

        CommitStaged(slot);
        _connections[slot].RequestQueue = RIO_INVALID_RQ;
        return false;
    }

    // For a close, shutdown or unregister that must not overtake sends queued before it
    private void Reclaim(nint socket)
    {
        if (_slotsBySocket != null && _slotsBySocket.TryGetValue(socket, out var slot))
        {
            WaitForHandBack(slot);
            CommitStaged(slot);
        }
    }

    private void CommitStaged(int slot)
    {
        if (_staged![slot])
        {
            _staged[slot] = false;
            Commit(HandoffFor(slot));
        }
    }

    // Called by whoever owns the request queue
    private void Commit(in Handoff handoff)
    {
        if (Volatile.Read(ref FailNextCommit) != 0 && Interlocked.Exchange(ref FailNextCommit, 0) != 0 ||
            _rio.RIOSend(handoff.RequestQueue, null, 0, RIO_MSG_COMMIT_ONLY, null) == 0)
        {
            // The queued sends may never start, unless the owner sends again instead of closing the socket
            _failedCommits!.Enqueue(handoff);
            Wake();
        }
    }

    private void DrainWorkerFailures()
    {
        while (_workerFailures != null && _workerFailures.TryDequeue(out var failure))
        {
            CompleteOp(failure.UserData, failure.Result);
        }
    }

    // Worker thread, which owns the request queue until it writes the state back to 0
    private void CommitAndHandBack(in Handoff handoff)
    {
        Commit(in handoff);

        ref var state = ref _states![handoff.Slot];
        while (Interlocked.CompareExchange(ref state, 0, WithWorker) != WithWorker)
        {
            var requests = Volatile.Read(ref state);
            if ((requests & ReceiveWanted) != 0)
            {
                var request = _receiveRequests![handoff.Slot];
                Interlocked.And(ref state, ~ReceiveWanted);

                var buffer = request.Buffer;
                WSASetLastError(0);
                if (_rio.RIOReceive(handoff.RequestQueue, &buffer, 1, 0, (void*)request.UserData) == 0)
                {
                    _workerFailures!.Enqueue(new Completion(request.UserData, -WSAGetLastError(), CompletionFlags.None));
                    Wake();
                }
            }
            else if ((requests & CloseWanted) != 0)
            {
                closesocket(handoff.Socket);
                Volatile.Write(ref state, 0);
                return;
            }
        }
    }

    private void StopSendWorkers()
    {
        if (_sendWorkers == null)
        {
            return;
        }

        foreach (var worker in _sendWorkers)
        {
            worker?.Stop(); // null when the constructor failed half way
        }
    }

    // Single producer (the owning thread), single consumer
    private sealed class SendWorker
    {
        private readonly WindowsManagedRIOGroup _ring;
        private readonly Thread _thread;
        private readonly AutoResetEvent _signal = new(false);
        private readonly ManualResetEvent _resume = new(true);

        private readonly Handoff[] _handoffs;
        private readonly uint _mask;
        private uint _added; // owner only
        private uint _tail;   // written by the owner
        private uint _head;   // written by the worker, after the hand-back

        private int _waiting;
        private int _busy;
        private int _pause;
        private volatile bool _stop;

        public SendWorker(WindowsManagedRIOGroup ring, int index, int maxConnections)
        {
            _ring = ring;

            // A connection is with its worker at most once
            _handoffs = new Handoff[BitOperations.RoundUpToPowerOf2((uint)maxConnections + 1)];
            _mask = (uint)_handoffs.Length - 1;
            _thread = new Thread(Run) { IsBackground = true, Name = $"RIO Send Worker {index}" };
            _thread.Start();
        }

        public bool Used => _added != 0;

        // What it was given and has not finished. Owner only.
        public uint Backlog => _added - Volatile.Read(ref _head);

        public bool IsIdle => Volatile.Read(ref _head) == _tail;

        public void Add(in Handoff handoff) => _handoffs[_added++ & _mask] = handoff;

        public void Publish()
        {
            if (_added == _tail)
            {
                return;
            }

            Volatile.Write(ref _tail, _added);

            // Pairs with the worker's: one of the two always sees the other's write
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _waiting) != 0)
            {
                _signal.Set();
            }
        }

        public void RequestPause()
        {
            _resume.Reset();
            Interlocked.Exchange(ref _pause, 1);
        }

        public void WaitUntilParked()
        {
            var spinner = new SpinWait();
            while (Volatile.Read(ref _busy) != 0)
            {
                spinner.SpinOnce(-1);
            }
        }

        public void Resume()
        {
            Volatile.Write(ref _pause, 0);
            _resume.Set();
        }

        public void Stop()
        {
            _stop = true;
            Resume();
            _signal.Set();
            _thread.Join();
            _signal.Dispose();
            _resume.Dispose();
        }

        private void Run()
        {
            while (true)
            {
                if (_head == Volatile.Read(ref _tail))
                {
                    // Only once empty: closes left with this worker still have to happen
                    if (_stop)
                    {
                        if (_head == Volatile.Read(ref _tail))
                        {
                            return;
                        }

                        continue; // handed over just before the stop
                    }

                    Interlocked.Exchange(ref _waiting, 1);
                    if (_head == Volatile.Read(ref _tail) && !_stop)
                    {
                        _signal.WaitOne();
                    }

                    Volatile.Write(ref _waiting, 0);
                    continue;
                }

                Interlocked.Exchange(ref _busy, 1);
                if (Volatile.Read(ref _pause) != 0)
                {
                    Volatile.Write(ref _busy, 0);
                    _resume.WaitOne();
                    continue;
                }

                _ring.CommitAndHandBack(in _handoffs[_head & _mask]);
                Volatile.Write(ref _head, _head + 1);
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}
