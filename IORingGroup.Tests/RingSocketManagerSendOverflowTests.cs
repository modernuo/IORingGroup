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
    public void ConnectionWithSendsOnBothSidesOfTheSplit_DoesNotWaitForAWorker()
    {
        RequireWorkers(_ring);
        using var buffer = IORingBuffer.Create(64 * 1024);
        buffer.GetWriteSpan()[0] = 1;
        buffer.GetWriteSpan()[1] = 2;
        var bufferId = _ring.RegisterBuffer(buffer);

        var handles = new nint[DirectSends];
        var clients = new Socket[DirectSends];
        var slots = new int[DirectSends];
        for (var i = 0; i < DirectSends; i++)
        {
            handles[i] = AcceptRaw(out clients[i]);
            slots[i] = _ring.RegisterSocket(handles[i]);
        }

        // One over the direct share, which the first connection's second send is part of
        _ring.PrepareSendBuffer(slots[0], bufferId, 0, 1, 1);
        for (var i = 0; i < DirectSends; i++)
        {
            _ring.PrepareSendBuffer(slots[i], bufferId, 1, 1, 2);
        }

        Rio.PauseSendWorkers();
        Assert.True(Task.Run(_ring.Submit).Wait(5000), "the submit waited for a worker");
        Assert.Equal([1, 2], Receive(clients[0], 2));
        Assert.Equal(0, Rio.UsedSendWorkers);

        _ring.SubmitAndWait(DirectSends + 1);
        _ring.AdvanceCompletionQueue(DirectSends + 1);
        for (var i = 0; i < DirectSends; i++)
        {
            _ring.UnregisterSocket(slots[i]);
            _ring.CloseSocket(handles[i]);
            clients[i].Close();
        }

        _ring.UnregisterBuffer(bufferId);
    }
}
