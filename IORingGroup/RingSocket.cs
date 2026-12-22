// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

namespace System.Network;

/// <summary>
/// A managed socket for zero-copy I/O operations with automatic buffer lifecycle management.
/// </summary>
/// <remarks>
/// <para>
/// RingSocket wraps an OS socket handle with pre-registered buffers for zero-copy I/O.
/// It tracks in-flight operations and handles graceful disconnect to ensure buffers
/// are not released while the kernel is still reading from or writing to them.
/// </para>
/// <para>
/// The socket supports "flush-and-forget" semantics: write data to SendBuffer,
/// call <see cref="QueueSend"/>, and the manager handles the rest. You don't need
/// to track whether sends complete - the manager ensures safe buffer lifecycle.
/// </para>
/// </remarks>
public sealed class RingSocket
{
    private readonly RingSocketManager _manager;

    /// <summary>
    /// Gets the unique identifier for this socket within the manager.
    /// Use this ID to associate application state (e.g., NetState) with this socket.
    /// </summary>
    public int Id { get; }

    /// <summary>
    /// Gets the underlying OS socket handle.
    /// </summary>
    public nint Handle { get; }

    /// <summary>
    /// Gets the generation counter for this socket.
    /// Used to detect stale completions after socket ID reuse.
    /// </summary>
    public ushort Generation { get; }

    /// <summary>
    /// Gets the connection ID for ring I/O operations.
    /// </summary>
    internal int ConnectionId { get; }

    /// <summary>
    /// Gets the receive buffer for incoming data.
    /// Data arrives here after recv completions.
    /// Replaced by the manager when the socket is promoted from its initial buffer; read it per event.
    /// </summary>
    public IORingBuffer RecvBuffer { get; internal set; }

    /// <summary>
    /// Gets the send buffer for outgoing data.
    /// Write data here and call <see cref="QueueSend"/> to transmit.
    /// Replaced by the manager when the buffer grows or shrinks.
    /// </summary>
    public IORingBuffer SendBuffer { get; internal set; }

    /// <summary>
    /// Previous send buffer draining in-flight sends. Nothing posts from <see cref="SendBuffer"/> until this drains, keeping the stream in order.
    /// </summary>
    internal IORingBuffer? RetiringSendBuffer { get; set; }

    /// <summary>The buffer sends are posted from.</summary>
    internal IORingBuffer SendSource => RetiringSendBuffer ?? SendBuffer;

    /// <summary>Nothing left to send in either buffer.</summary>
    internal bool SendDrained => SendBuffer.ReadableBytes == 0 && RetiringSendBuffer == null;

    /// <summary>
    /// Gets whether the socket is connected and operational.
    /// </summary>
    public bool Connected { get; internal set; }

    /// <summary>
    /// Gets whether a recv operation is currently in-flight.
    /// </summary>
    internal bool RecvPending { get; set; }

    /// <summary>
    /// A recv promotion was requested while a recv was armed; the manager applies it at the next completion.
    /// </summary>
    internal bool RecvPromotionPending { get; set; }

    /// <summary>
    /// Gets whether any send operation is currently in-flight.
    /// </summary>
    internal bool SendPending => SendsInFlight > 0;

    /// <summary>
    /// Number of sends handed to the transport but not yet completed.
    /// </summary>
    /// <remarks>
    /// Capped by <see cref="RingSocketManager.MaxOutstandingSendsPerSocket"/>. Exceeding 1 matters
    /// on RIO only, where completions are ACK-bound and gating on them would cap a connection at
    /// one send per round trip.
    /// </remarks>
    internal int SendsInFlight { get; private set; }

    // (length, buffer) oldest first; completions arrive in order. A send can outlive the swap of its buffer
    private readonly int[] _inFlightLengths;
    private readonly IORingBuffer[] _inFlightBuffers;
    private int _inFlightHead;

    /// <summary>Records a posted send of <paramref name="length"/> bytes from <paramref name="buffer"/>.</summary>
    internal void PushInFlight(int length, IORingBuffer buffer)
    {
        var index = (_inFlightHead + SendsInFlight) % _inFlightLengths.Length;
        _inFlightLengths[index] = length;
        _inFlightBuffers[index] = buffer;
        SendsInFlight++;
    }

    /// <summary>Removes and returns the oldest posted send length and the buffer it came from.</summary>
    internal (int Length, IORingBuffer Buffer) PopInFlight()
    {
        var length = _inFlightLengths[_inFlightHead];
        var buffer = _inFlightBuffers[_inFlightHead];
        _inFlightBuffers[_inFlightHead] = null!;
        _inFlightHead = (_inFlightHead + 1) % _inFlightLengths.Length;
        SendsInFlight--;
        return (length, buffer);
    }


    /// <summary>
    /// Gets whether a disconnect has been requested.
    /// The socket will close after all in-flight I/O completes.
    /// </summary>
    public bool DisconnectPending { get; internal set; }

    /// <summary>
    /// Gets whether this socket has been queued for sending.
    /// Used to prevent duplicate queueing.
    /// </summary>
    internal bool SendQueued { get; set; }

    /// <summary>
    /// Gets whether a flush left data behind because the outstanding limit was reached or a retiring
    /// buffer had to drain first. Only then does a send completion post more.
    /// </summary>
    internal bool SendBlocked { get; set; }

    /// <summary>
    /// Gets whether the socket handle has been closed.
    /// Used to prevent double-close.
    /// </summary>
    internal bool HandleClosed { get; set; }

    /// <summary>
    /// Gets whether the write side has been shut down (FIN queued) for a graceful disconnect.
    /// </summary>
    internal bool ShutdownSent { get; set; }

    /// <summary>
    /// Gets whether a force-close is in progress: the socket is shut down (closed at once only where
    /// close is what cancels its requests) and waiting for its outstanding operations to retire
    /// before release.
    /// </summary>
    internal bool Aborting { get; set; }

    /// <summary>
    /// Gets whether no operation is outstanding, so the buffers may be released.
    /// </summary>
    internal bool IoRetired => !RecvPending && SendsInFlight == 0;

    /// <summary>
    /// Gets whether the socket has been unregistered from RIO.
    /// Used to prevent double-unregistration.
    /// </summary>
    internal bool RioUnregistered { get; set; }

    /// <summary>
    /// Gets whether the socket has been queued for disconnection.
    /// Used to prevent double-queueing which would cause double buffer release.
    /// </summary>
    internal bool DisconnectQueued { get; set; }

    /// <summary>
    /// Creates a new RingSocket.
    /// </summary>
    internal RingSocket(
        RingSocketManager manager,
        int id,
        nint handle,
        int connectionId,
        ushort generation,
        IORingBuffer recvBuffer,
        IORingBuffer sendBuffer)
    {
        _manager = manager;
        Id = id;
        Handle = handle;
        ConnectionId = connectionId;
        Generation = generation;
        RecvBuffer = recvBuffer;
        SendBuffer = sendBuffer;
        Connected = true;
        _inFlightLengths = new int[manager.MaxOutstandingSendsPerSocket];
        _inFlightBuffers = new IORingBuffer[manager.MaxOutstandingSendsPerSocket];
    }

    /// <summary>
    /// Queues this socket for sending any data in the send buffer.
    /// Safe to call multiple times - the socket is only queued once.
    /// Must be called from the ring's processing thread.
    /// </summary>
    /// <remarks>
    /// This is a "flush-and-forget" operation. Write data to <see cref="SendBuffer"/>,
    /// call this method, and the manager handles the rest. You don't need to wait
    /// for send completion - the manager ensures safe buffer lifecycle.
    /// </remarks>
    public void QueueSend()
    {
        if (!Connected || SendQueued)
        {
            return;
        }

        _manager.QueueSend(this);
    }

    /// <summary>
    /// Arms a receive if none is armed and the buffer has free space. A completion that fills the
    /// buffer arms nothing, so a consumer that then reads from <see cref="RecvBuffer"/> calls this
    /// once it has freed space; a no-op while a receive is armed, the buffer is full, or the socket
    /// is closing. Must be called from the ring's processing thread.
    /// </summary>
    public void ResumeReceive() => _manager.ResumeReceive(this);

    /// <summary>
    /// Requests a graceful disconnect. The socket will be closed after all
    /// in-flight I/O operations complete, ensuring buffer safety.
    /// Must be called from the ring's processing thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Safe to call multiple times. If called while sends are pending (either
    /// in-flight or buffered), the disconnect is deferred until all data is sent.
    /// </para>
    /// <para>
    /// This is critical for zero-copy I/O: if we released buffers while the kernel
    /// was still reading from them, we'd corrupt data or crash. This method ensures
    /// we wait for all I/O to complete before releasing resources.
    /// </para>
    /// </remarks>
    public void Disconnect()
    {
        if (!Connected || DisconnectPending)
        {
            return;
        }

        // If we have pending sends or unsent data, wait for them to complete first
        if (SendPending || !SendDrained)
        {
            // An outstanding send continues the drain when it completes. Without one, nothing would.
            if (!SendPending)
            {
                QueueSend();
            }

            DisconnectPending = true;
            return;
        }

        // If recv is pending, send FIN to notify client and wait for their FIN
        if (RecvPending)
        {
            DisconnectPending = true;
            _manager.CloseSocketHandle(this);
            return;
        }

        // No pending I/O and no unsent data - disconnect immediately
        _manager.DisconnectImmediate(this);
    }

    /// <summary>
    /// Checks if disconnect can proceed after I/O completion.
    /// Called internally by the manager after recv/send completions.
    /// </summary>
    /// <returns>True if disconnect should proceed now.</returns>
    internal bool CheckDisconnect()
    {
        // Critical for zero-copy I/O safety
        return DisconnectPending && !RecvPending && !SendPending && SendDrained;
    }

    /// <summary>
    /// Returns a string representation of this socket.
    /// </summary>
    public override string ToString() =>
        $"RingSocket[{Id}] Handle={Handle} Gen={Generation} Connected={Connected} DisconnectPending={DisconnectPending}";
}
