// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Net;
using System.Net.Sockets;
using System.Network;

namespace IORingGroup.Tests;

/// <summary>Runs every manager test again with send workers, plus the hand-off itself.</summary>
public class RingSocketManagerSendWorkerTests : RingSocketManagerTests
{
    public RingSocketManagerSendWorkerTests() : base(2)
    {
    }

    private System.Network.Windows.WindowsManagedRIOGroup Rio => (System.Network.Windows.WindowsManagedRIOGroup)_ring;

    // The manager waits for its workers, which a failed test may have left paused
    public override void Dispose()
    {
        (_ring as System.Network.Windows.WindowsManagedRIOGroup)?.ResumeSendWorkers();
        base.Dispose();
    }

    private static void RequireWorkers(IIORingGroup ring) => Skip.If(ring.SendWorkers == 0, "Send workers are Windows only");

    private readonly Queue<nint> _accepted = new();

    private void Pass()
    {
        var count = _manager.ProcessCompletions(_events);
        for (var i = 0; i < count; i++)
        {
            if (_events[i].Type == RingSocketEventType.Accept)
            {
                _accepted.Enqueue(_events[i].AcceptedSocketHandle);
            }
        }

        _manager.ProcessSendQueue();
        _manager.Submit();
    }

    // Unlike AcceptManaged, leaves the completions of other connections to the manager
    private RingSocket AcceptAmongOthers(out Socket client)
    {
        client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);
        _ring.PrepareAccept(_listener, 0, 0, IORingUserData.EncodeAccept());
        PassUntil(() => _accepted.Count > 0, "an accept");

        var handle = _accepted.Dequeue();
        Assert.True(handle > 0);
        _ring.ConfigureSocket(handle);
        var socket = _manager.CreateSocket(handle);
        Assert.NotNull(socket);
        return socket;
    }

    private void PassUntil(Func<bool> done, string what)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (done())
            {
                return;
            }

            Pass();
            Thread.Sleep(1);
        }

        Assert.Fail($"Timed out waiting for {what}");
    }

    private static byte[] Receive(Socket client, int length)
    {
        client.ReceiveTimeout = 5000;
        var data = new byte[length];
        for (var read = 0; read < length;)
        {
            var count = client.Receive(data, read, length - read, SocketFlags.None);
            Assert.True(count > 0, "the connection closed early");
            read += count;
        }

        return data;
    }

    [SkippableFact]
    public void WritesBehindAnUnstartedSend_GoOutAsOne()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        Rio.PauseSendWorkers();
        for (byte i = 0; i < 10; i++)
        {
            Write(socket, [i]);
            Pass();
        }

        Assert.True(_ring.IsSendUncommitted(socket.ConnectionId));
        Assert.Equal(9, socket.SendBuffer.SendableBytes);

        Rio.ResumeSendWorkers();
        PassUntil(() => socket.SendDrained, "the backlog to drain");
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, Receive(client, 10));

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [SkippableFact]
    public void ReceiveWantedWhileAWorkerHoldsTheConnection_IsPostedOnHandBack()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);
        client.NoDelay = true;

        Rio.PauseSendWorkers();
        Write(socket, "x"u8);
        Pass();
        Assert.True(_ring.IsSendUncommitted(socket.ConnectionId));

        // Completes the receive armed before the hand-off; its replacement is left with the worker
        client.Send("one"u8);
        PassUntil(() => socket.RecvBuffer.ReadableBytes == 3, "the first receive");
        client.Send("two"u8);
        Pass();
        Assert.Equal(3, socket.RecvBuffer.ReadableBytes);

        Rio.ResumeSendWorkers();
        PassUntil(() => socket.RecvBuffer.ReadableBytes == 6, "the second receive");
        Assert.Equal("onetwo"u8.ToArray(), socket.RecvBuffer.GetReadSpan()[..6].ToArray());

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [SkippableFact]
    public void ForceCloseWhileAWorkerHoldsTheConnection_ReleasesIt()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        Rio.PauseSendWorkers();
        Write(socket, "x"u8);
        Pass();
        Assert.True(_ring.IsSendUncommitted(socket.ConnectionId));
        _manager.DisconnectImmediate(socket);

        // Its operations have not retired, so the buffers must not go anywhere yet
        Pass();
        Assert.Equal(1, _manager.ConnectedCount);

        Rio.ResumeSendWorkers();
        PassUntil(() => _manager.ConnectedCount == 0, "the socket to be released");
        Assert.True(client.Poll(2_000_000, SelectMode.SelectRead), "the peer never saw the close");
        client.Close();
    }

    [SkippableFact]
    public void DrainSendQueue_StartsDataWaitingBehindAnUnstartedSend()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        Rio.PauseSendWorkers();
        Write(socket, "a"u8);
        Pass();
        Write(socket, "b"u8);
        _manager.DrainSendQueue(20);
        Assert.True(_ring.IsSendUncommitted(socket.ConnectionId));

        Rio.ResumeSendWorkers();
        _manager.DrainSendQueue(5000);
        Assert.True(_ring.SendWorkersIdle);

        // No further pass runs, as during a freeze
        Assert.Equal("ab"u8.ToArray(), Receive(client, 2));

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedCommit_DisconnectsTheSocket(bool receiveBufferFull)
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        if (receiveBufferFull)
        {
            client.Send(new byte[socket.RecvBuffer.PhysicalSize]);
            PassUntil(() => socket.RecvBuffer.WritableBytes == 0, "a full receive buffer");
            Assert.False(socket.RecvPending);
        }

        Rio.FailNextCommit = 1;
        Write(socket, "x"u8);
        PassUntil(() => _manager.ConnectedCount == 0, "the disconnect");
        client.Close();
    }

    [SkippableFact]
    public void CloseAfterUnregister_LeavesTheSlotsNewOwnerAlone()
    {
        RequireWorkers(_ring);
        var first = AcceptRaw(out var firstClient);
        var second = AcceptRaw(out var secondClient);

        var slot = _ring.RegisterSocket(first);
        _ring.UnregisterSocket(slot);
        Assert.Equal(slot, _ring.RegisterSocket(second));

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);
        Rio.PauseSendWorkers();
        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        _ring.Submit();
        _ring.CloseSocket(first);
        Rio.ResumeSendWorkers();

        Assert.True(firstClient.Poll(2_000_000, SelectMode.SelectRead), "the first socket was not closed");
        Assert.Single(Receive(secondClient, 1));
        Assert.False(secondClient.Poll(50_000, SelectMode.SelectRead), "the second socket was closed");

        _ring.CloseSocket(second);
        _ring.UnregisterSocket(slot);
        _ring.SubmitAndWait(1);
        _ring.AdvanceCompletionQueue(1);
        _ring.UnregisterBuffer(bufferId);
        firstClient.Close();
        secondClient.Close();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteShutdown_BehindASend_SendsFirst(bool queued)
    {
        RequireWorkers(_ring);
        var handle = AcceptRaw(out var client);
        var slot = _ring.RegisterSocket(handle);

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);

        for (var i = 0; i < 200; i++)
        {
            _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
            _ring.SubmitAndWait(1);
            _ring.AdvanceCompletionQueue(1);
        }

        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        if (queued)
        {
            _ring.PrepareShutdown(handle, 1, 2);
            _ring.Submit();
        }
        else
        {
            _ring.Submit();
            _ring.Shutdown(handle, 1);
        }

        Assert.Equal(201, Receive(client, 201).Length);
        Assert.Equal(0, client.Receive(new byte[1]));

        _ring.SubmitAndWait(queued ? 2 : 1);
        _ring.AdvanceCompletionQueue(queued ? 2 : 1);
        _ring.UnregisterSocket(slot);
        _ring.CloseSocket(handle);
        _ring.UnregisterBuffer(bufferId);
        client.Close();
    }

    [SkippableFact]
    public void SubmitAndWait_ReturnsWhenACommitFails()
    {
        RequireWorkers(_ring);
        var handle = AcceptRaw(out var client);
        var slot = _ring.RegisterSocket(handle);

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);
        Rio.FailNextCommit = 1;
        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        _ring.SubmitAndWait(1);
        Assert.True(SpinWait.SpinUntil(() => _ring.SendWorkersIdle, 5000));

        Assert.True(_ring.TryTakeFailedSend(out var connId, out var failed));
        Assert.Equal((slot, handle), (connId, failed));

        // Closing retires the send
        _ring.CloseSocket(handle);
        _ring.UnregisterSocket(slot);
        _ring.SubmitAndWait(1);
        _ring.AdvanceCompletionQueue(1);
        _ring.UnregisterBuffer(bufferId);
        client.Close();
    }

    [SkippableFact]
    public void FailedCommit_OfASocketClosedSince_IsNotReported()
    {
        RequireWorkers(_ring);
        var handle = AcceptRaw(out var client);
        var slot = _ring.RegisterSocket(handle);

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);
        Rio.FailNextCommit = 1;
        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        _ring.Submit();
        Assert.True(SpinWait.SpinUntil(() => _ring.SendWorkersIdle, 5000));

        _ring.PrepareClose(handle, 2);
        _ring.SubmitAndWait(2);
        Assert.False(_ring.TryTakeFailedSend(out _, out _));

        _ring.AdvanceCompletionQueue(2);
        _ring.UnregisterSocket(slot);
        _ring.UnregisterBuffer(bufferId);
        client.Close();
    }

    [SkippableFact]
    public void CloseLeftWithAWorker_CompletesPendingPolls()
    {
        RequireWorkers(_ring);
        var handle = AcceptRaw(out var client);
        var slot = _ring.RegisterSocket(handle);

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);
        Rio.PauseSendWorkers();
        _ring.PreparePollAdd(handle, PollMask.In, 7);
        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        _ring.Submit();
        _ring.CloseSocket(handle);

        // The worker has not closed it yet
        var completions = new Completion[4];
        var count = _ring.PeekCompletions(completions);
        Assert.Contains(completions[..count], c => c.UserData == 7 && c.Result < 0);

        Rio.ResumeSendWorkers();
        _ring.SubmitAndWait(2);
        _ring.AdvanceCompletionQueue(2);
        _ring.UnregisterSocket(slot);
        _ring.UnregisterBuffer(bufferId);
        client.Close();
    }

    [SkippableFact]
    public void QueuedClose_BehindASend_SendsFirst()
    {
        RequireWorkers(_ring);
        var handle = AcceptRaw(out var client);
        var slot = _ring.RegisterSocket(handle);

        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);
        _ring.PrepareSendBuffer(slot, bufferId, 0, 1, 1);
        _ring.PrepareClose(handle, 2);
        Assert.Equal(2, _ring.SubmitAndWait(2));

        Assert.Single(Receive(client, 1));
        Assert.True(client.Poll(2_000_000, SelectMode.SelectRead), "the peer never saw the close");

        _ring.AdvanceCompletionQueue(2);
        _ring.UnregisterSocket(slot);
        _ring.UnregisterBuffer(bufferId);
        client.Close();
    }

    [SkippableFact]
    public void Dispose_WhileWorkersAreBusy_ClosesEverySocket()
    {
        RequireWorkers(_ring);
        var clients = new List<Socket>();
        for (var i = 0; i < 20; i++)
        {
            var socket = AcceptAmongOthers(out var client);
            clients.Add(client);
            Write(socket, new byte[1000]);
        }

        _manager.ProcessSendQueue();
        _manager.Submit();
        _manager.Dispose();

        foreach (var client in clients)
        {
            client.ReceiveTimeout = 2000;
            try
            {
                while (client.Receive(new byte[2000]) > 0)
                {
                }
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
            }

            client.Close();
        }
    }

    private nint AcceptRaw(out Socket client)
    {
        client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(IPAddress.Loopback, _listenerPort);
        var handle = AcceptConnection();
        Assert.True(handle > 0);
        return handle;
    }

    [SkippableFact]
    public void Stress_KeepsEveryStreamIntact_ThroughPausesAndAborts()
    {
        RequireWorkers(_ring);
        var random = new Random(1234);
        var buffer = new byte[64 * 1024];
        var live = new List<(RingSocket Socket, Socket Client, int Sent, int Received)>();
        var opened = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.ElapsedMilliseconds < 5000)
        {
            if (live.Count < 24 && random.Next(4) == 0)
            {
                var socket = AcceptAmongOthers(out var client);
                client.Blocking = false;
                live.Add((socket, client, 0, 0));
                opened++;
            }

            if (random.Next(50) == 0)
            {
                Rio.PauseSendWorkers();
            }

            for (var i = live.Count - 1; i >= 0; i--)
            {
                var (socket, client, sent, received) = live[i];

                var length = Math.Min(random.Next(1, 400), socket.SendBuffer.WritableBytes);
                var span = socket.SendBuffer.GetWriteSpan();
                for (var b = 0; b < length; b++)
                {
                    span[b] = (byte)((sent + b) * 31 >> 3);
                }

                socket.SendBuffer.CommitWrite(length);
                socket.QueueSend();
                sent += length;

                if (random.Next(3) == 0)
                {
                    client.Send(buffer, 0, random.Next(1, 64), SocketFlags.None, out _);
                }

                // Nobody parses what the peer sends
                socket.RecvBuffer.CommitRead(socket.RecvBuffer.ReadableBytes);

                var read = client.Receive(buffer, 0, buffer.Length, SocketFlags.None, out var error);
                for (var b = 0; b < read; b++)
                {
                    if (buffer[b] != (byte)((received + b) * 31 >> 3))
                    {
                        Assert.Fail($"Stream corrupted at byte {received + b}");
                    }
                }

                Assert.True(read > 0 || error == SocketError.WouldBlock, $"connection lost: {error}");
                Assert.True(socket.Connected);
                live[i] = (socket, client, sent, received + read);

                if (random.Next(150) == 0)
                {
                    if (random.Next(2) == 0)
                    {
                        _manager.DisconnectImmediate(socket);
                        client.Close();
                    }
                    else
                    {
                        client.LingerState = new LingerOption(true, 0);
                        client.Close();
                    }

                    live.RemoveAt(i);
                }
            }

            Pass();
            Rio.ResumeSendWorkers();
        }

        // Every byte written to a surviving connection has to arrive
        foreach (var (socket, client, sent, start) in live)
        {
            var received = start;
            var ended = false;
            socket.Disconnect();
            PassUntil(
                () =>
                {
                    var read = client.Receive(buffer, 0, buffer.Length, SocketFlags.None, out var error);
                    Assert.True(error is SocketError.Success or SocketError.WouldBlock, $"connection lost: {error}");
                    ended = read == 0 && error == SocketError.Success;
                    for (var b = 0; b < read; b++)
                    {
                        Assert.Equal((byte)((received + b) * 31 >> 3), buffer[b]);
                    }

                    received += read;
                    return ended;
                },
                "the end of a stream"
            );
            Assert.Equal(sent, received);
        }

        foreach (var (_, client, _, _) in live)
        {
            client.Close();
        }

        PassUntil(() => _manager.ConnectedCount == 0, "every socket to be released");
        Assert.True(opened > 50, $"only {opened} connections were exercised");
    }
}
