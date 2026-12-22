// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Net;
using System.Net.Sockets;
using System.Network;

namespace IORingGroup.Tests;

/// <summary>Workers that only get the sends the loop has no time for.</summary>
public class RingSocketManagerSendOverflowTests : SendWorkerTestBase
{
    // The minimum. At the 16 us assumed before anything is measured, the budget covers one send and a half.
    private const int DirectSends = 4;
    private const int BudgetUs = 24;

    public RingSocketManagerSendOverflowTests() : base(3, BudgetUs)
    {
    }

    [SkippableFact]
    public void SendsWithinTheBudget_UseNoWorker()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        Write(socket, "direct"u8);
        Pass();

        Assert.False(_ring.IsSendUncommitted(socket.ConnectionId));
        Assert.Equal("direct"u8.ToArray(), Receive(client, 6));
        Assert.Equal(0, Rio.UsedSendWorkers);

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [SkippableTheory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    public void SendsBeyondTheBudget_GoToAsManyWorkersAsNeeded_FrontOfTheQueueFirst(int overflow, int workers)
    {
        RequireWorkers(_ring);
        var count = overflow + DirectSends;
        var sockets = new RingSocket[count];
        var clients = new Socket[count];
        for (var i = 0; i < count; i++)
        {
            sockets[i] = AcceptAmongOthers(out clients[i]);
        }

        Rio.PauseSendWorkers();
        for (var i = 0; i < count; i++)
        {
            Write(sockets[i], [(byte)i]);
        }

        Pass();

        for (var i = 0; i < count; i++)
        {
            Assert.Equal(i < overflow, _ring.IsSendUncommitted(sockets[i].ConnectionId));
        }

        // The loop's own share does not wait for the workers
        for (var i = overflow; i < count; i++)
        {
            Assert.Equal([(byte)i], Receive(clients[i], 1));
        }

        Assert.Equal(workers, Rio.UsedSendWorkers);

        Rio.ResumeSendWorkers();
        for (var i = 0; i < overflow; i++)
        {
            Assert.Equal([(byte)i], Receive(clients[i], 1));
        }

        foreach (var client in clients)
        {
            client.Close();
        }

        ProcessUntilAllDisconnected();
    }

    [SkippableFact]
    public void SendsStillWaiting_BringInAnotherWorker()
    {
        RequireWorkers(_ring);
        const int perPass = DirectSends + 1;
        var sockets = new RingSocket[perPass * 2];
        var clients = new Socket[perPass * 2];
        for (var i = 0; i < sockets.Length; i++)
        {
            sockets[i] = AcceptAmongOthers(out clients[i]);
        }

        Rio.PauseSendWorkers();
        for (var i = 0; i < sockets.Length; i++)
        {
            Write(sockets[i], [(byte)i]);
            if (i % perPass == perPass - 1)
            {
                Pass();
                Assert.Equal((i + 1) / perPass, Rio.UsedSendWorkers);
            }
        }

        Rio.ResumeSendWorkers();
        for (var i = 0; i < sockets.Length; i++)
        {
            Assert.Equal([(byte)i], Receive(clients[i], 1));
            clients[i].Close();
        }

        ProcessUntilAllDisconnected();
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData(SocketShutdown.Receive)]
    [InlineData(SocketShutdown.Send)]
    public void SubmitWithMoreForTheSameConnection_DoesNotWaitForAWorker(SocketShutdown? shutdown)
    {
        RequireWorkers(_ring);
        using var buffer = IORingBuffer.Create(64 * 1024);
        buffer.GetWriteSpan()[0] = 1;
        buffer.GetWriteSpan()[1] = 2;
        var bufferId = _ring.RegisterBuffer(buffer);

        // The first is either sent to twice or done before the end, so the direct share covers the rest
        var sendsTwice = shutdown != SocketShutdown.Send;
        var count = sendsTwice ? DirectSends : DirectSends + 1;
        var handles = new nint[count];
        var clients = new Socket[count];
        var slots = new int[count];
        for (var i = 0; i < count; i++)
        {
            handles[i] = AcceptRaw(out clients[i]);
            slots[i] = _ring.RegisterSocket(handles[i]);
        }

        var completions = DirectSends + 1;
        _ring.PrepareSendBuffer(slots[0], bufferId, 0, 1, 1);
        if (shutdown != null)
        {
            _ring.PrepareShutdown(handles[0], (int)shutdown, 2);
            completions++;
        }

        for (var i = sendsTwice ? 0 : 1; i < count; i++)
        {
            _ring.PrepareSendBuffer(slots[i], bufferId, 1, 1, 3);
        }

        Rio.PauseSendWorkers();
        var submit = Task.Run(_ring.Submit);
        var finished = submit.Wait(5000);
        Rio.ResumeSendWorkers();
        submit.Wait();

        Assert.True(finished, "the submit waited for a worker");
        Assert.Equal(0, Rio.UsedSendWorkers);
        Assert.Equal(sendsTwice ? [1, 2] : new byte[] { 1 }, Receive(clients[0], sendsTwice ? 2 : 1));

        _ring.SubmitAndWait(completions);
        Assert.False(_ring.TryTakeFailedSend(out _, out _));
        _ring.AdvanceCompletionQueue(completions);
        for (var i = 0; i < count; i++)
        {
            _ring.UnregisterSocket(slots[i]);
            _ring.CloseSocket(handles[i]);
            clients[i].Close();
        }

        _ring.UnregisterBuffer(bufferId);
    }

    [SkippableFact]
    public void SendAfterAReceiveShutdown_TakesItsNewPlaceInTheQueue()
    {
        RequireWorkers(_ring);
        using var buffer = IORingBuffer.Create(64 * 1024);
        var bufferId = _ring.RegisterBuffer(buffer);

        const int count = DirectSends + 1;
        var handles = new nint[count];
        var clients = new Socket[count];
        var slots = new int[count];
        for (var i = 0; i < count; i++)
        {
            handles[i] = AcceptRaw(out clients[i]);
            slots[i] = _ring.RegisterSocket(handles[i]);
        }

        Rio.PauseSendWorkers();
        _ring.PrepareSendBuffer(slots[0], bufferId, 0, 1, 1);
        _ring.PrepareShutdown(handles[0], (int)SocketShutdown.Receive, 2);
        for (var i = 1; i <= count; i++)
        {
            _ring.PrepareSendBuffer(slots[i % count], bufferId, 0, 1, 1);
        }

        _ring.Submit();
        var withWorker = Array.FindAll(slots, _ring.IsSendUncommitted);
        Rio.ResumeSendWorkers();
        Assert.Equal([slots[1]], withWorker);

        _ring.SubmitAndWait(count + 2);
        Assert.False(_ring.TryTakeFailedSend(out _, out _));
        _ring.AdvanceCompletionQueue(count + 2);
        for (var i = 0; i < count; i++)
        {
            _ring.UnregisterSocket(slots[i]);
            _ring.CloseSocket(handles[i]);
            clients[i].Close();
        }

        _ring.UnregisterBuffer(bufferId);
    }
}
