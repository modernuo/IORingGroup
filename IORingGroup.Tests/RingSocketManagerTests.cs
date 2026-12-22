// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Net;
using System.Net.Sockets;
using System.Network;
using System.Text;

namespace IORingGroup.Tests;

public class RingSocketManagerTests : IDisposable
{
    protected readonly IIORingGroup _ring;
    protected readonly RingSocketManager _manager;
    protected readonly nint _listener;
    protected readonly int _listenerPort;
    protected readonly RingSocketEvent[] _events;

    public RingSocketManagerTests() : this(0)
    {
    }

    protected RingSocketManagerTests(int sendWorkers, int directSendBudgetUs = 0)
    {
        // Sized via RequiredRegisteredBuffers since the manager cross-checks it at construction;
        // +1 for the stand-in buffer PostSend_DrainsRetiringBufferBeforeCurrent registers on this ring.
        var registered = RingSocketManager.RequiredRegisteredBuffers(64, 64 * 1024, 64 * 1024, 0) + 1;
        _ring = System.Network.IORingGroup.Create(
            queueSize: 256, maxOutstandingSends: sendWorkers > 0 ? 4 : 1, maxRegisteredBuffers: registered, sendWorkers: sendWorkers,
            directSendBudgetUs: directSendBudgetUs
        );
        _manager = new RingSocketManager(_ring, maxSockets: 64, recvBufferSize: 64 * 1024, sendBufferSize: 64 * 1024);
        _events = new RingSocketEvent[64];

        _listener = _ring.CreateListener("127.0.0.1", 0, 16);
        Assert.NotEqual(-1, _listener);
        _listenerPort = ListenerAddressTests.GetLocalEndPoint(_listener).Port;
    }

    public virtual void Dispose()
    {
        _ring.CloseListener(_listener);
        _manager.Dispose();
        _ring.Dispose();
    }

    [Fact]
    public void CreateSocket_WithValidHandle_ReturnsSocket()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        Assert.True(acceptedHandle > 0);

        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle);

        Assert.NotNull(socket);
        Assert.True(socket.Connected);
        Assert.False(socket.DisconnectPending);
        Assert.NotNull(socket.RecvBuffer);
        Assert.NotNull(socket.SendBuffer);
        Assert.True(socket.Id >= 0);
        Assert.Equal(1, _manager.ConnectedCount);

        socket.Disconnect();
        _manager.Submit();
        client.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void CreateSocket_AssignsSequentialIds()
    {
        var clients = new Socket[3];
        var sockets = new RingSocket[3];

        for (var i = 0; i < 3; i++)
        {
            clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            clients[i].Connect(IPAddress.Loopback, _listenerPort);

            var acceptedHandle = AcceptConnection();
            _ring.ConfigureSocket(acceptedHandle);
            sockets[i] = _manager.CreateSocket(acceptedHandle)!;
        }

        Assert.NotNull(sockets[0]);
        Assert.NotNull(sockets[1]);
        Assert.NotNull(sockets[2]);
        Assert.NotEqual(sockets[0].Id, sockets[1].Id);
        Assert.NotEqual(sockets[1].Id, sockets[2].Id);
        Assert.Equal(3, _manager.ConnectedCount);

        foreach (var socket in sockets)
        {
            socket.Disconnect();
        }
        foreach (var client in clients)
        {
            client.Dispose();
        }
        ProcessUntilAllDisconnected();
    }

    [Fact]
    public void ProcessCompletions_ReceivesData()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;
        _manager.Submit();

        var testData = "Hello, RingSocket!"u8.ToArray();
        client.Send(testData);

        Thread.Sleep(50);
        var eventCount = _manager.ProcessCompletions(_events);
        _manager.Submit();

        Assert.True(eventCount > 0);
        var recvEvent = _events.Take(eventCount).FirstOrDefault(e => e.Type == RingSocketEventType.DataReceived);
        Assert.Equal(RingSocketEventType.DataReceived, recvEvent.Type);
        Assert.Equal(socket, recvEvent.Socket);
        Assert.Equal(testData.Length, recvEvent.BytesTransferred);

        var recvSpan = socket.RecvBuffer.GetReadSpan();
        Assert.Equal(testData, recvSpan.Slice(0, testData.Length).ToArray());

        socket.Disconnect();
        _manager.Submit();
        client.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void ProcessCompletions_SendsData()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;
        _manager.Submit();

        var testData = "Hello from server!"u8.ToArray();
        var writeSpan = socket.SendBuffer.GetWriteSpan();
        testData.CopyTo(writeSpan);
        socket.SendBuffer.CommitWrite(testData.Length);
        socket.QueueSend();

        var sendEventReceived = false;
        for (var i = 0; i < 10 && !sendEventReceived; i++)
        {
            var eventCount = _manager.ProcessCompletions(_events);
            _manager.Submit();

            for (var j = 0; j < eventCount; j++)
            {
                if (_events[j].Type == RingSocketEventType.DataSent)
                {
                    sendEventReceived = true;
                    Assert.Equal(socket, _events[j].Socket);
                    Assert.Equal(testData.Length, _events[j].BytesTransferred);
                }
            }

            if (!sendEventReceived)
            {
                Thread.Sleep(10);
            }
        }

        Assert.True(sendEventReceived, "Send completion event not received");

        var recvBuffer = new byte[1024];
        client.ReceiveTimeout = 1000;
        var bytesReceived = client.Receive(recvBuffer);
        Assert.Equal(testData.Length, bytesReceived);
        Assert.Equal(testData, recvBuffer.Take(bytesReceived).ToArray());

        socket.Disconnect();
        _manager.Submit();
        client.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void Disconnect_GracefullyClosesSocket()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;
        _manager.Submit();

        var socketId = socket.Id;

        socket.Disconnect();
        _manager.Submit();

        client.Close();

        var disconnectEventReceived = ProcessUntilDisconnect();

        Assert.True(disconnectEventReceived);
        Assert.Equal(0, _manager.ConnectedCount);

        // Slot and buffers are released on the pass after the Disconnected event
        Assert.NotNull(_manager.GetSocket(socketId, socket.Generation));
        _manager.ProcessCompletions(_events);
        Assert.Null(_manager.GetSocket(socketId, socket.Generation));
    }

    [Fact]
    public void Disconnect_WaitsForPendingIO()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;
        _manager.Submit();

        var socketId = socket.Id;

        var testData = "Data before disconnect"u8.ToArray();
        var writeSpan = socket.SendBuffer.GetWriteSpan();
        testData.CopyTo(writeSpan);
        socket.SendBuffer.CommitWrite(testData.Length);
        socket.QueueSend();

        socket.Disconnect();

        Assert.True(socket.DisconnectPending);

        _manager.Submit();

        var sendCompleted = false;
        for (var i = 0; i < 50 && !sendCompleted; i++)
        {
            var eventCount = _manager.ProcessCompletions(_events);
            _manager.Submit();

            for (var j = 0; j < eventCount; j++)
            {
                if (_events[j].Type == RingSocketEventType.DataSent)
                {
                    sendCompleted = true;
                    break;
                }
            }

            if (!sendCompleted)
            {
                Thread.Sleep(10);
            }
        }

        Assert.True(sendCompleted, "Send should complete before disconnect");

        client.Close();

        ProcessUntilDisconnect();

        // Slot and buffers are released on the pass after the Disconnected event
        Assert.Equal(0, _manager.ConnectedCount);
        _manager.ProcessCompletions(_events);
        Assert.Null(_manager.GetSocket(socketId, socket.Generation));
    }

    [Fact]
    public void GetSocket_WithValidGeneration_ReturnsSocket()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;

        var retrieved = _manager.GetSocket(socket.Id, socket.Generation);

        Assert.Same(socket, retrieved);

        socket.Disconnect();
        _manager.Submit();
        client.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void GetSocket_WithStaleGeneration_ReturnsNull()
    {
        using var client1 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client1.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle1 = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle1);
        var socket1 = _manager.CreateSocket(acceptedHandle1)!;
        var oldId = socket1.Id;
        var oldGeneration = socket1.Generation;

        socket1.Disconnect();
        _manager.Submit();
        client1.Close();
        ProcessUntilDisconnect();

        using var client2 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client2.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle2 = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle2);
        var socket2 = _manager.CreateSocket(acceptedHandle2)!;

        var retrieved = _manager.GetSocket(oldId, oldGeneration);

        if (socket2.Id == oldId)
        {
            Assert.Null(retrieved);
            Assert.NotEqual(oldGeneration, socket2.Generation);
        }

        socket2.Disconnect();
        _manager.Submit();
        client2.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void QueueSend_MultipleCallsOnlyQueuesOnce()
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle)!;

        var testData = "Test data"u8.ToArray();
        var writeSpan = socket.SendBuffer.GetWriteSpan();
        testData.CopyTo(writeSpan);
        socket.SendBuffer.CommitWrite(testData.Length);

        socket.QueueSend();
        socket.QueueSend();
        socket.QueueSend();

        Assert.True(socket.SendQueued);

        var sendEvents = 0;
        for (var i = 0; i < 5; i++)
        {
            var eventCount = _manager.ProcessCompletions(_events);
            _manager.Submit();

            for (var j = 0; j < eventCount; j++)
            {
                if (_events[j].Type == RingSocketEventType.DataSent)
                {
                    sendEvents++;
                }
            }

            Thread.Sleep(10);
        }

        Assert.Equal(1, sendEvents);

        socket.Disconnect();
        _manager.Submit();
        client.Close();
        ProcessUntilDisconnect();
    }

    [Fact]
    public void RapidReconnect_GenerationPreventsStaleCompletions()
    {
        for (var iteration = 0; iteration < 5; iteration++)
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(IPAddress.Loopback, _listenerPort);

            var acceptedHandle = AcceptConnection();
            _ring.ConfigureSocket(acceptedHandle);
            var socket = _manager.CreateSocket(acceptedHandle)!;
            _manager.Submit();

            var id = socket.Id;
            var generation = socket.Generation;

            socket.Disconnect();
            _manager.Submit();

            client.Close();

            ProcessUntilDisconnect();
        }

        Assert.Equal(0, _manager.ConnectedCount);
    }

    /// <summary>
    /// Accept, write, force-close, repeat: what ModernUO's packet tests do.
    /// </summary>
    [Fact]
    public void RapidCreateWriteDisconnect_MimicsModernUOTestHarness()
    {
        var clients = new List<Socket>();

        for (var iteration = 0; iteration < 100; iteration++)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(IPAddress.Loopback, _listenerPort);
            clients.Add(client);

            var acceptedHandle = AcceptConnection();
            Assert.True(acceptedHandle > 0, $"Failed to accept connection on iteration {iteration}");

            _ring.ConfigureSocket(acceptedHandle);
            var socket = _manager.CreateSocket(acceptedHandle);
            Assert.NotNull(socket);
            _manager.Submit();

            var testData = Encoding.UTF8.GetBytes($"Test data for iteration {iteration}");
            var writeSpan = socket.SendBuffer.GetWriteSpan();
            testData.CopyTo(writeSpan);
            socket.SendBuffer.CommitWrite(testData.Length);
            socket.QueueSend();

            _manager.DisconnectImmediate(socket);
        }

        _manager.ProcessCompletions(_events);
        _manager.Submit();

        foreach (var client in clients)
        {
            try { client.Close(); } catch { }
            try { client.Dispose(); } catch { }
        }

        ProcessUntilAllDisconnected();

        Assert.Equal(0, _manager.ConnectedCount);
    }

    /// <summary>
    /// The same without sleeping.
    /// </summary>
    [Fact]
    public void StressTest_RapidCreateDispose_NoSleep()
    {
        var clients = new List<Socket>();

        for (var iteration = 0; iteration < 50; iteration++)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(IPAddress.Loopback, _listenerPort);
            clients.Add(client);

            var acceptedHandle = AcceptConnection();
            if (acceptedHandle <= 0)
            {
                _manager.ProcessCompletions(_events);
                _manager.Submit();
                acceptedHandle = AcceptConnection();
            }
            Assert.True(acceptedHandle > 0, $"Failed on iteration {iteration}");

            _ring.ConfigureSocket(acceptedHandle);
            var socket = _manager.CreateSocket(acceptedHandle);
            Assert.NotNull(socket);

            var data = "PING"u8.ToArray();
            var span = socket.SendBuffer.GetWriteSpan();
            data.CopyTo(span);
            socket.SendBuffer.CommitWrite(data.Length);
            socket.QueueSend();

            _manager.DisconnectImmediate(socket);

            _manager.ProcessCompletions(_events);
            _manager.Submit();
        }

        foreach (var client in clients)
        {
            try { client.Dispose(); } catch { }
        }

        ProcessUntilAllDisconnected();
        Assert.Equal(0, _manager.ConnectedCount);
    }

    protected RingSocket AcceptManaged(out Socket client)
    {
        client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);

        var acceptedHandle = AcceptConnection();
        Assert.True(acceptedHandle > 0);

        _ring.ConfigureSocket(acceptedHandle);
        var socket = _manager.CreateSocket(acceptedHandle);
        Assert.NotNull(socket);
        _manager.Submit(); // post the initial recv
        return socket;
    }

    protected static void Write(RingSocket socket, ReadOnlySpan<byte> data)
    {
        data.CopyTo(socket.SendBuffer.GetWriteSpan());
        socket.SendBuffer.CommitWrite(data.Length);
        socket.QueueSend();
    }

    /// <summary>
    /// A send that fails (peer reset) must abort the socket, not park it in a drain that can never
    /// finish because the failed bytes are still counted as readable. The recv buffer is filled
    /// first so no recv is in flight and only the send can report the reset.
    /// </summary>
    [Fact]
    public void FailedSend_AbortsInsteadOfStranding()
    {
        var socket = AcceptManaged(out var client);

        client.Send(new byte[socket.RecvBuffer.PhysicalSize]);

        for (var i = 0; i < 100 && (socket.RecvPending || socket.RecvBuffer.WritableBytes > 0); i++)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();
            Thread.Sleep(10);
        }

        Assert.False(socket.RecvPending);

        client.LingerState = new LingerOption(true, 0); // RST on close
        client.Close();
        Thread.Sleep(50);

        Write(socket, new byte[4096]);
        _manager.ProcessSendQueue();
        _manager.Submit();

        Assert.True(ProcessUntilDisconnect(), "socket stranded after a failed send");
        Assert.Equal(0, _manager.ConnectedCount);
    }

    /// <summary>
    /// A force-close with a recv in flight must keep the slot and buffers until that recv has
    /// retired through a completion; the peer never speaks, so nothing completes it but the abort.
    /// </summary>
    [Fact]
    public void DisconnectImmediate_WithRecvInFlight_RetiresBeforeRelease()
    {
        var socket = AcceptManaged(out var client);
        Assert.True(socket.RecvPending);

        _manager.DisconnectImmediate(socket);

        Assert.True(ProcessUntilDisconnect(), "abort never completed");
        Assert.False(socket.RecvPending);
        Assert.Equal(0, socket.SendsInFlight);
        Assert.Equal(0, _manager.ConnectedCount);

        client.Close();
    }

    /// <summary>
    /// Data that arrives while a graceful disconnect is pending is delivered as a DataReceived
    /// event, possibly in the same pass as Disconnected. The buffers must not be handed to a new
    /// connection until the consumer has had that pass to read them.
    /// </summary>
    [Fact]
    public void PendingDisconnect_DataReceived_BuffersOutliveThePass()
    {
        var socket = AcceptManaged(out var client);

        socket.Disconnect(); // recv in flight: pending, write side shut
        _manager.Submit();

        var payload = "late data"u8.ToArray();
        client.Send(payload);

        var sawReceived = false;

        for (var i = 0; i < 100 && !sawReceived; i++)
        {
            var count = _manager.ProcessCompletions(_events);
            _manager.Submit();

            for (var j = 0; j < count; j++)
            {
                if (_events[j].Socket == socket && _events[j].Type == RingSocketEventType.DataReceived)
                {
                    sawReceived = true;
                }
            }

            Thread.Sleep(10);
        }

        Assert.True(sawReceived);
        Assert.Equal(payload, socket.RecvBuffer.GetReadSpan().ToArray());

        // A connection accepted before the next pass must not receive the departing socket's buffers
        var next = AcceptManaged(out var nextClient);
        Assert.NotSame(socket.RecvBuffer, next.RecvBuffer);
        Assert.NotSame(socket.SendBuffer, next.SendBuffer);
        Assert.Equal(payload, socket.RecvBuffer.GetReadSpan().ToArray());

        client.Close();
        nextClient.Close();
        ProcessUntilAllDisconnected();
    }

    protected nint AcceptConnection()
    {
        _ring.PrepareAccept(_listener, 0, 0, IORingUserData.EncodeAccept());
        _ring.Submit();

        var completions = new Completion[1];
        for (var i = 0; i < 100; i++)
        {
            var count = _ring.PeekCompletions(completions);
            if (count > 0)
            {
                _ring.AdvanceCompletionQueue(count);
                if (completions[0].Result > 0)
                {
                    return completions[0].Result;
                }
            }
            Thread.Sleep(10);
        }

        return -1;
    }

    private bool ProcessUntilDisconnect()
    {
        for (var i = 0; i < 100; i++)
        {
            var eventCount = _manager.ProcessCompletions(_events);
            _manager.Submit();

            for (var j = 0; j < eventCount; j++)
            {
                if (_events[j].Type == RingSocketEventType.Disconnected)
                {
                    return true;
                }
            }

            Thread.Sleep(10);
        }

        return false;
    }

    protected void ProcessUntilAllDisconnected()
    {
        while (_manager.ConnectedCount > 0)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// The retiring buffer drains before the current one posts, keeping order across the swap.
    /// </summary>
    [Fact]
    public void PostSend_DrainsRetiringBufferBeforeCurrent()
    {
        var socket = AcceptManaged(out var client);

        var first = "first"u8.ToArray();
        Write(socket, first);
        _manager.ProcessSendQueue();
        _manager.Submit(); // "first" in flight from the original buffer

        // Zero-copy sends read from registered memory, so the stand-in buffer is registered like the pool's own.
        var replacement = IORingBuffer.Create(65536);
        replacement.BufferId = _ring.RegisterBuffer(replacement);

        // A full table would hand back -1 here, and sends from this buffer would quietly go
        // nowhere - a garbled payload, not a visible table-too-small error.
        Assert.True(replacement.BufferId >= 0);

        var second = "second"u8.ToArray();
        second.CopyTo(replacement.GetWriteSpan());
        replacement.CommitWrite(second.Length);

        socket.RetiringSendBuffer = socket.SendBuffer;
        socket.SendBuffer = replacement;
        socket.QueueSend();
        _manager.ProcessSendQueue();
        _manager.Submit();

        var received = new byte[first.Length + second.Length];
        var total = 0;
        for (var i = 0; i < 100 && total < received.Length; i++)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();
            if (client.Poll(1000, System.Net.Sockets.SelectMode.SelectRead))
            {
                total += client.Receive(received, total, received.Length - total, System.Net.Sockets.SocketFlags.None);
            }
        }

        Assert.Equal("firstsecond"u8.ToArray(), received);
        Assert.Null(socket.RetiringSendBuffer);

        client.Close();
        ProcessUntilAllDisconnected();

        // Buffers of a finalized socket are released at the top of the next pass
        _manager.ProcessCompletions(_events);
    }

    [Fact]
    public void SendCompletion_LeavesUnflushedDataForTheFlush()
    {
        var socket = AcceptManaged(out var client);
        client.ReceiveTimeout = 2000;
        var received = new byte[16];

        Write(socket, "first"u8);
        _manager.ProcessSendQueue();
        _manager.Submit();
        _ring.PeekCompletions(default); // epoll and kqueue send when polled
        Assert.Equal(5, client.Receive(received));

        // Written after the flush, not queued yet: the consumer may still be adding to it this pass
        "sec"u8.CopyTo(socket.SendBuffer.GetWriteSpan());
        socket.SendBuffer.CommitWrite(3);

        for (var i = 0; i < 100 && socket.SendBuffer.ReadableBytes > 3; i++)
        {
            _manager.ProcessCompletions(_events);
            Thread.Sleep(1);
        }

        Assert.Equal(0, socket.SendsInFlight);
        Assert.Equal(3, socket.SendBuffer.SendableBytes);

        // The send can complete before a worker hands the connection back
        Assert.True(SpinWait.SpinUntil(() => !_ring.IsSendUncommitted(socket.ConnectionId), 5000));

        Write(socket, "ond"u8);
        _manager.ProcessSendQueue();
        Assert.Equal(1, socket.SendsInFlight);
        _manager.Submit();
        _ring.PeekCompletions(default);
        Assert.Equal(6, client.Receive(received));
        Assert.Equal("second"u8.ToArray(), received[..6]);

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [Fact]
    public void Disconnect_SendsDataThatWasNeverFlushed()
    {
        var socket = AcceptManaged(out var client);
        client.ReceiveTimeout = 2000;

        "bye"u8.CopyTo(socket.SendBuffer.GetWriteSpan());
        socket.SendBuffer.CommitWrite(3);
        socket.Disconnect();

        for (var i = 0; i < 200 && client.Available < 3; i++)
        {
            _manager.ProcessCompletions(_events);
            _manager.ProcessSendQueue();
            _manager.Submit();
            Thread.Sleep(1);
        }

        Assert.Equal(3, client.Available);

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [Fact]
    public void Disconnect_WithASendOutstanding_LeavesTheRestToItsCompletion()
    {
        var socket = AcceptManaged(out var client);

        Write(socket, "a"u8);
        _manager.ProcessSendQueue();
        "b"u8.CopyTo(socket.SendBuffer.GetWriteSpan());
        socket.SendBuffer.CommitWrite(1);
        socket.Disconnect();

        // Queued as well, the completion would leave it to a flush that a blocking caller never reaches
        Assert.False(socket.SendQueued);

        for (var i = 0; i < 200 && client.Available < 2; i++)
        {
            _manager.Submit();
            _manager.ProcessCompletions(_events);
            Thread.Sleep(1);
        }

        Assert.Equal(2, client.Available);
        client.Close();
        ProcessUntilAllDisconnected();
    }

    [Fact]
    public void SendCompletion_ContinuesAFlushThatHitTheOutstandingLimit()
    {
        var socket = AcceptManaged(out var client);
        client.ReceiveTimeout = 2000;
        var limit = _manager.MaxOutstandingSendsPerSocket;

        for (var i = 0; i < limit; i++)
        {
            Write(socket, "a"u8);
            _manager.ProcessSendQueue();
        }

        Write(socket, "b"u8);
        _manager.ProcessSendQueue();
        Assert.Equal(limit, socket.SendsInFlight);
        Assert.Equal(1, socket.SendBuffer.SendableBytes);
        _manager.Submit();

        // No further QueueSend: the completion has to pick up what the flush could not post
        for (var i = 0; i < 200 && !socket.SendDrained; i++)
        {
            _manager.ProcessCompletions(_events);
            _manager.Submit();
            Thread.Sleep(1);
        }

        Assert.True(socket.SendDrained);

        var received = new byte[limit + 1];
        for (var read = 0; read < received.Length;)
        {
            read += client.Receive(received, read, received.Length - read, SocketFlags.None);
        }

        Assert.Equal((byte)'b', received[limit]);

        client.Close();
        ProcessUntilAllDisconnected();
    }
}
