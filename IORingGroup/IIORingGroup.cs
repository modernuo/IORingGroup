// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

namespace System.Network;

/// <summary>
/// High-performance asynchronous I/O interface modeled after Linux io_uring.
/// Provides submission queue/completion queue semantics for batched async I/O operations.
/// </summary>
public interface IIORingGroup : IDisposable
{
    /// <summary>
    /// Gets the number of entries available in the submission queue.
    /// </summary>
    int SubmissionQueueSpace { get; }

    /// <summary>
    /// Gets the number of pending completions in the completion queue.
    /// </summary>
    int CompletionQueueCount { get; }

    /// <summary>
    /// Maximum sends in flight per socket. Only RIO exceeds 1.
    /// </summary>
    /// <remarks>
    /// RIO completes sends on acknowledgement, so one at a time caps a connection at one send per
    /// round trip; its request queue is FIFO, making concurrent sends safe. Other backends complete
    /// on copy, so they gain nothing: io_uring would need IOSQE_IO_LINK to preserve ordering, and
    /// epoll/kqueue hold a single pending send per connection.
    /// </remarks>
    int MaxOutstandingSendsPerSocket => 1;

    /// <summary>
    /// Size of the buffer registration table; two slots per connection cover one recv and one send
    /// buffer, more for consumers that swap in larger send buffers.
    /// </summary>
    /// <remarks>
    /// Implementations in this package default it to
    /// <see cref="RingSocketManager.RequiredRegisteredBuffers(int, int)"/> for their connection count,
    /// which covers a manager's two base pools at the default <c>maxBufferSlabs</c>; slabs round each
    /// pool up, so it is not always exactly twice the connection count.
    /// 0 means unknown, the default for implementations outside this package.
    /// <see cref="RingSocketManager"/> then skips its cross-check against
    /// <see cref="RingSocketManager.RequiredRegisteredBuffers(int, int, int, long, int, int, int)"/>, failing at
    /// first registration instead. A manager configured with initial pools needs that overload's
    /// table computed with the initial sizes passed, since this default covers only the base pools.
    /// </remarks>
    int MaxRegisteredBuffers => 0;

    /// <summary>
    /// Whether outstanding recv/send operations retire only once the socket is closed. RIO cancels
    /// them on close; the other backends retire them after a shutdown of both directions, so the
    /// handle can stay open until they have completed.
    /// </summary>
    bool CloseCancelsPendingIo => false;

    /// <summary>
    /// Threads that hand queued sends to the network stack. 0 means the thread calling
    /// <see cref="Submit"/> does it.
    /// </summary>
    int SendWorkers => 0;

    /// <summary>
    /// Whether a worker still has to start this connection's last send. Data written meanwhile is better
    /// left in the buffer, where it joins one larger send.
    /// </summary>
    bool IsSendUncommitted(int connId) => false;

    /// <summary>
    /// Whether the workers have dealt with every send handed to them. One they could not start is then waiting
    /// in <see cref="TryTakeFailedSend"/>.
    /// </summary>
    bool SendWorkersIdle => true;

    /// <summary>
    /// Takes a connection whose sends a worker could not start. Some may already have completed; the rest
    /// only do once the caller has closed the socket, or if it sends on the connection again, which may start
    /// them after all. <see cref="SubmitAndWait"/> returns early while there is one to take.
    /// </summary>
    bool TryTakeFailedSend(out int connId, out nint socket)
    {
        connId = -1;
        socket = -1;
        return false;
    }

    /// <summary>
    /// Queues a poll operation to monitor a file descriptor for events.
    /// </summary>
    /// <param name="fd">File descriptor or socket handle to poll.</param>
    /// <param name="mask">Events to monitor (In, Out, etc.).</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PreparePollAdd(nint fd, PollMask mask, ulong userData);

    /// <summary>
    /// Queues removal of a previously submitted poll operation.
    /// </summary>
    /// <param name="userData">User data of the poll operation to cancel.</param>
    void PreparePollRemove(ulong userData);

    /// <summary>
    /// Queues an accept operation on a listening socket.
    /// </summary>
    /// <param name="listenFd">Listening socket file descriptor.</param>
    /// <param name="addr">Pointer to sockaddr buffer to receive client address (can be null).</param>
    /// <param name="addrLen">Pointer to address length (in/out parameter, can be null).</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PrepareAccept(nint listenFd, nint addr, nint addrLen, ulong userData);

    /// <summary>
    /// Queues a connect operation to establish a connection.
    /// </summary>
    /// <param name="fd">Socket file descriptor.</param>
    /// <param name="addr">Pointer to sockaddr containing target address.</param>
    /// <param name="addrLen">Length of the address structure.</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PrepareConnect(nint fd, nint addr, int addrLen, ulong userData);

    /// <summary>
    /// Queues a close operation on a file descriptor.
    /// </summary>
    /// <param name="fd">File descriptor to close.</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PrepareClose(nint fd, ulong userData);

    /// <summary>
    /// Queues cancellation of a pending operation.
    /// </summary>
    /// <param name="targetUserData">User data of the operation to cancel.</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PrepareCancel(ulong targetUserData, ulong userData);

    /// <summary>
    /// Queues a socket shutdown operation.
    /// </summary>
    /// <param name="fd">Socket file descriptor.</param>
    /// <param name="how">Shutdown mode: 0=SHUT_RD, 1=SHUT_WR, 2=SHUT_RDWR.</param>
    /// <param name="userData">User data returned with the completion.</param>
    void PrepareShutdown(nint fd, int how, ulong userData);

    /// <summary>
    /// Submits all queued operations to the kernel for processing.
    /// </summary>
    /// <returns>Number of operations successfully submitted.</returns>
    int Submit();

    /// <summary>
    /// Submits queued operations and waits for at least the specified number of completions.
    /// </summary>
    /// <remarks>
    /// With <see cref="SendWorkers"/> it returns early, with fewer completions, while a failed send waits in
    /// <see cref="TryTakeFailedSend"/>.
    /// </remarks>
    /// <param name="waitNr">Minimum number of completions to wait for.</param>
    /// <returns>Number of operations successfully submitted.</returns>
    int SubmitAndWait(int waitNr);

    /// <summary>
    /// Retrieves completed operations without blocking.
    /// </summary>
    /// <param name="completions">Buffer to receive completions.</param>
    /// <returns>Number of completions retrieved.</returns>
    int PeekCompletions(Span<Completion> completions);

    /// <summary>
    /// Advances the completion queue head, marking completions as consumed.
    /// Call this after processing completions from PeekCompletions.
    /// </summary>
    /// <param name="count">Number of completions to mark as consumed.</param>
    void AdvanceCompletionQueue(int count);

    // =============================================================================
    // Listener and Socket Management
    // =============================================================================

    /// <summary>
    /// Creates a listening socket bound to the specified address and port.
    /// </summary>
    /// <param name="bindAddress">
    /// IP address to bind to: a dotted-quad IPv4 address ("0.0.0.0", null or empty for all IPv4
    /// interfaces) or an IPv6 address, optionally bracketed ("::", "[::1]", "fe80::1%3").
    /// Host names, ports and shorthand forms such as "127.1" are rejected.
    /// </param>
    /// <param name="port">Port number to listen on.</param>
    /// <param name="backlog">Maximum pending connections queue length.</param>
    /// <returns>Listener socket handle on success, -1 on failure or an unparseable address.</returns>
    /// <remarks>
    /// The socket is created with platform-optimal flags:
    /// - Non-blocking mode
    /// - TCP_NODELAY (Nagle disabled)
    /// - SO_REUSEADDR enabled (allows bind over TIME_WAIT sockets)
    /// - SO_LINGER disabled
    /// - IPV6_V6ONLY enabled for IPv6 addresses, so "0.0.0.0" and "::" on one port can coexist
    ///   on every platform; use <see cref="CreateListener(string, ushort, int, bool)"/> for one
    ///   socket that accepts both
    /// On Windows RIO, the socket includes WSA_FLAG_REGISTERED_IO for AcceptEx compatibility.
    /// </remarks>
    nint CreateListener(string bindAddress, ushort port, int backlog);

    /// <summary>
    /// Creates a listening socket, optionally accepting IPv4 clients on an IPv6 address.
    /// </summary>
    /// <param name="bindAddress">As for <see cref="CreateListener(string, ushort, int)"/>.</param>
    /// <param name="port">Port number to listen on.</param>
    /// <param name="backlog">Maximum pending connections queue length.</param>
    /// <param name="dualMode">
    /// For an IPv6 address, clears IPV6_V6ONLY so "::" also accepts IPv4 clients, which then
    /// appear as IPv4-mapped addresses (::ffff:a.b.c.d). Ignored for IPv4 addresses.
    /// </param>
    /// <returns>Listener socket handle on success, -1 on failure or an unparseable address.</returns>
    /// <remarks>
    /// The default serves implementations outside this package, which can only refuse dual mode.
    /// </remarks>
    nint CreateListener(string bindAddress, ushort port, int backlog, bool dualMode) =>
        dualMode ? -1 : CreateListener(bindAddress, port, backlog);

    /// <summary>
    /// Closes a listener socket created by <see cref="CreateListener"/>.
    /// </summary>
    /// <param name="listener">The listener socket handle.</param>
    void CloseListener(nint listener);

    /// <summary>
    /// Configures an accepted socket with optimal settings.
    /// </summary>
    /// <param name="socket">The accepted socket handle.</param>
    /// <remarks>
    /// Sets:
    /// - Non-blocking mode
    /// - TCP_NODELAY (Nagle disabled)
    /// - SO_LINGER disabled
    /// Call this on sockets returned from accept completions.
    /// </remarks>
    void ConfigureSocket(nint socket);

    /// <summary>
    /// Registers a socket for I/O operations and returns a connection ID.
    /// </summary>
    /// <param name="socket">The socket handle to register.</param>
    /// <returns>Connection ID on success (>= 0), -1 on failure.</returns>
    /// <remarks>
    /// On Windows RIO, this creates a Request Queue for the socket.
    /// On Linux/Darwin, the socket handle is used directly as the connection ID.
    /// The returned connection ID is used with <see cref="PrepareSendBuffer"/> and <see cref="PrepareRecvBuffer"/>.
    /// </remarks>
    int RegisterSocket(nint socket);

    /// <summary>
    /// Unregisters a previously registered socket.
    /// </summary>
    /// <param name="connId">The connection ID returned by <see cref="RegisterSocket"/>.</param>
    /// <remarks>
    /// Call this before closing the socket, which is what frees the request queue on Windows RIO.
    /// epoll and kqueue forget operations still pending on it, so wait for those first. On RIO they complete
    /// once the socket is closed; close it right after this, as a send a worker could not start is no longer
    /// reported.
    /// </remarks>
    void UnregisterSocket(int connId);

    /// <summary>
    /// Closes a socket.
    /// </summary>
    /// <param name="socket">The socket handle to close.</param>
    /// <remarks>
    /// Outstanding recv/send operations still produce a completion (RIO and the readiness backends
    /// fail them; on io_uring close alone does not cancel, so call <see cref="Shutdown"/> with
    /// both directions first and the recv completes with 0 or an error). The buffers those
    /// operations reference must stay valid until their completions are consumed.
    /// </remarks>
    void CloseSocket(nint socket);

    /// <summary>
    /// Shuts down a socket synchronously (sends FIN without waiting for completion).
    /// </summary>
    /// <param name="socket">The socket handle.</param>
    /// <param name="how">Shutdown mode: 0=SHUT_RD, 1=SHUT_WR, 2=SHUT_RDWR.</param>
    /// <remarks>
    /// This is a synchronous call that initiates the TCP shutdown handshake.
    /// Use SHUT_WR (1) to send FIN while still being able to receive data.
    /// Unlike <see cref="PrepareShutdown"/>, this does not go through the ring queue.
    /// With <see cref="SendWorkers"/>, sends not yet started go out before a write shutdown (1), but a full
    /// shutdown (2) is an abort and may discard them.
    /// </remarks>
    void Shutdown(nint socket, int how);

    // =============================================================================
    // Registered Buffer Operations (Zero-Copy I/O)
    // =============================================================================

    /// <summary>
    /// Registers a buffer for zero-copy I/O operations.
    /// </summary>
    /// <param name="buffer">The buffer to register.</param>
    /// <returns>Buffer ID for use with buffer-based I/O operations.</returns>
    /// <remarks>
    /// On Windows RIO, this calls RIORegisterBuffer.
    /// On Linux io_uring, this registers with io_uring_register_buffers.
    /// The buffer's entire virtual size (2x physical for double-mapped) is registered.
    /// </remarks>
    int RegisterBuffer(IORingBuffer buffer);

    /// <summary>
    /// Unregisters a previously registered buffer.
    /// </summary>
    /// <param name="bufferId">The buffer ID returned from <see cref="RegisterBuffer"/>.</param>
    void UnregisterBuffer(int bufferId);

    /// <summary>
    /// Queues a send operation using a registered buffer (zero-copy).
    /// </summary>
    /// <param name="connId">Connection ID (from socket registration if applicable).</param>
    /// <param name="bufferId">Registered buffer ID.</param>
    /// <param name="offset">Offset within the buffer.</param>
    /// <param name="length">Number of bytes to send.</param>
    /// <param name="userData">User data returned with the completion.</param>
    /// <remarks>
    /// This enables true zero-copy sends directly from a registered buffer.
    /// The offset can extend into the double-mapped region (0 to 2x physical size).
    /// </remarks>
    void PrepareSendBuffer(int connId, int bufferId, int offset, int length, ulong userData);

    /// <summary>
    /// Queues a receive operation using a registered buffer (zero-copy).
    /// </summary>
    /// <param name="connId">Connection ID (from socket registration if applicable).</param>
    /// <param name="bufferId">Registered buffer ID.</param>
    /// <param name="offset">Offset within the buffer.</param>
    /// <param name="length">Maximum bytes to receive.</param>
    /// <param name="userData">User data returned with the completion.</param>
    /// <remarks>
    /// This enables true zero-copy receives directly into a registered buffer.
    /// The offset can extend into the double-mapped region (0 to 2x physical size).
    /// </remarks>
    void PrepareRecvBuffer(int connId, int bufferId, int offset, int length, ulong userData);

    // =============================================================================
    // Completion Notification
    // =============================================================================

    /// <summary>
    /// Waits for I/O completions or until the specified timeout expires.
    /// Used to sleep efficiently while remaining responsive to network events.
    /// </summary>
    /// <param name="timeoutMs">Maximum time to wait in milliseconds.</param>
    /// <remarks>
    /// Platform implementations:
    /// <list type="bullet">
    /// <item>Windows RIO: Arms RIONotify then WaitForSingleObject on completion event</item>
    /// <item>Linux io_uring: Polls eventfd registered with the ring</item>
    /// <item>macOS kqueue: kevent() with timeout</item>
    /// </list>
    /// This method has zero overhead when not called (under load, the caller skips it).
    /// </remarks>
    void WaitForCompletion(int timeoutMs);

    /// <summary>
    /// Wakes a thread blocked in <see cref="WaitForCompletion"/>.
    /// </summary>
    /// <remarks>
    /// Thread-safe and sticky: a call landing between an idle check and the subsequent
    /// <see cref="WaitForCompletion"/> makes that wait return immediately instead of being lost.
    /// <para>
    /// Platform implementations:
    /// <list type="bullet">
    /// <item>Windows RIO: SetEvent on an auto-reset wake event in the wait set</item>
    /// <item>Linux io_uring: writes a dedicated wake eventfd in the poll set</item>
    /// <item>Linux epoll: writes a dedicated eventfd registered in the epoll set</item>
    /// <item>macOS kqueue: triggers an EVFILT_USER event</item>
    /// </list>
    /// </para>
    /// Safe to call after <see cref="IDisposable.Dispose"/>, where it is a no-op.
    /// </remarks>
    void Wake();

    /// <summary>
    /// Whether <see cref="WaitForCompletion"/> can honour a timeout of a few milliseconds.
    /// </summary>
    /// <remarks>
    /// False means short waits quantise to the system timer resolution (15.625ms Windows
    /// default). Callers that need sub-frame timing should not sleep on such a host.
    /// </remarks>
    bool SupportsHighResolutionWait { get; }
}
