// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Net;
using System.Net.Sockets;
using System.Network;

namespace IORingGroup.Tests;

/// <summary>Workers that only get the sends the loop has no time for.</summary>
public class RingSocketManagerSendOverflowTests : SendWorkerTestBase
{
    // What the budget allows at the cost assumed before anything was measured
    private const int DirectSends = 4;
    private const int BudgetUs = 64;

    public RingSocketManagerSendOverflowTests() : base(BudgetUs)
    {
    }

    [SkippableFact]
    public void SendsWithinTheBudget_StartNoWorker()
    {
        RequireWorkers(_ring);
        var socket = AcceptManaged(out var client);

        Write(socket, "direct"u8);
        Pass();

        Assert.False(_ring.IsSendUncommitted(socket.ConnectionId));
        Assert.Equal("direct"u8.ToArray(), Receive(client, 6));
        Assert.Equal(0, Rio.StartedSendWorkers);

        client.Close();
        ProcessUntilAllDisconnected();
    }

    [SkippableTheory]
    [InlineData(3, 1)]
    [InlineData(6, 2)]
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

        Assert.Equal(workers, Rio.StartedSendWorkers);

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
}
