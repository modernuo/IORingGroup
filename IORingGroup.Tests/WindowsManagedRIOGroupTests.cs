// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Network;
using System.Network.Windows;

namespace IORingGroup.Tests;

/// <summary>
/// Thin safe wrappers around RIOInterop's unsafe P/Invoke methods for test convenience.
/// </summary>
internal static unsafe class RIOTestHelpers
{
    [DllImport("ws2_32.dll")]
    private static extern int connect(nint s, RIOInterop.sockaddr_in* name, int namelen);

    [DllImport("ws2_32.dll")]
    private static extern int getsockname(nint s, RIOInterop.sockaddr_in* name, int* namelen);

    public static nint CreateRIOClientSocket(string ip, int port, out RIOInterop.sockaddr_in addr)
    {
        var socket = RIOInterop.WSASocketW(
            RIOInterop.AF_INET, RIOInterop.SOCK_STREAM, RIOInterop.IPPROTO_TCP,
            null, 0, RIOInterop.WSA_FLAG_REGISTERED_IO);

        uint addrBytes;
        RIOInterop.inet_pton(RIOInterop.AF_INET, ip, &addrBytes);
        addr = new RIOInterop.sockaddr_in
        {
            sin_family = RIOInterop.AF_INET,
            sin_port = RIOInterop.htons((ushort)port),
            sin_addr = addrBytes,
            sin_zero = 0
        };

        return socket;
    }

    public static int Connect(nint socket, ref RIOInterop.sockaddr_in addr)
    {
        fixed (RIOInterop.sockaddr_in* pAddr = &addr)
            return connect(socket, pAddr, sizeof(RIOInterop.sockaddr_in));
    }

    public static int GetPort(nint socket)
    {
        var addr = new RIOInterop.sockaddr_in();
        var addrLen = sizeof(RIOInterop.sockaddr_in);
        if (getsockname(socket, &addr, &addrLen) == 0)
        {
            var portBytes = (byte*)&addr.sin_port;
            return (portBytes[0] << 8) | portBytes[1];
        }
        return -1;
    }
}

/// <summary>
/// Tests for the pure C# WindowsManagedRIOGroup implementation.
/// </summary>
public class WindowsManagedRIOGroupTests
{
    private const int BufferSize = 4096;
    private const int MaxConnections = 128;

    [SkippableFact]
    public void Create_RejectsARegistrationTablePastTheUshortBufferId()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        // A posted operation carries its buffer id in a ushort, so id 65536 would narrow to 0 and
        // read another socket's buffer
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => System.Network.IORingGroup.Create(maxConnections: MaxConnections, maxRegisteredBuffers: 65536)
        );

        Assert.Equal("maxRegisteredBuffers", ex.ParamName);
        Assert.Contains("65535", ex.Message);

        // The largest table that still fits
        using var ring = System.Network.IORingGroup.Create(
            maxConnections: MaxConnections, maxRegisteredBuffers: ushort.MaxValue
        );

        Assert.Equal(ushort.MaxValue, ring.MaxRegisteredBuffers);
    }

    [SkippableFact]
    public void Dispose_WithPendingAccepts_DoesNotTouchFreedMemory()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        // A pre-posted AcceptEx that never completes forces Dispose down its CancelIoEx path,
        // which must wait for the kernel's final OVERLAPPED write before freeing the pool.
        var ring = new WindowsManagedRIOGroup(MaxConnections);
        var listener = ring.CreateListener("127.0.0.1", 0, 128);
        Skip.If(listener == -1, "CreateListener failed");

        ring.PrepareAccept(listener, 0, 0, 100);
        ring.Submit();

        ring.Dispose();
    }

    [SkippableFact]
    public void Create_ReturnsValidInstance()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            Assert.NotNull(ring);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void Dispose_MultipleTimes_DoesNotThrow()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            var ring = new WindowsManagedRIOGroup(MaxConnections);
            ring.Dispose();
            ring.Dispose(); // Should not throw
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void SubmissionQueueSpace_InitiallyFull()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            Assert.True(ring.SubmissionQueueSpace >= MaxConnections * 2);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void CompletionQueueCount_InitiallyZero()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            Assert.Equal(0, ring.CompletionQueueCount);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void SubmissionQueueSpace_DecreasesAfterPrepare()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            var initialSpace = ring.SubmissionQueueSpace;
            ring.PreparePollAdd(listener.Handle, PollMask.In, 1);

            Assert.Equal(initialSpace - 1, ring.SubmissionQueueSpace);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void RegisterSocket_WithValidSocket_ReturnsPositiveConnId()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            // Create connected socket pair using RIO-compatible sockets
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var endpoint = (IPEndPoint)listener.LocalEndPoint!;

            // Create a client socket with WSA_FLAG_REGISTERED_IO
            var clientSocket = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", endpoint.Port, out var addr);
            Skip.If(clientSocket == -1, "WSASocketW failed");

            var connectResult = RIOTestHelpers.Connect(clientSocket, ref addr);
            if (connectResult != 0)
            {
                RIOInterop.closesocket(clientSocket);
                Skip.If(true, $"Connect failed: WSA error {RIOInterop.WSAGetLastError()}");
            }

            using var serverSide = listener.Accept();

            var connId = ring.RegisterSocket(clientSocket);
            Assert.True(connId >= 0, $"RegisterSocket failed with connId={connId}");

            ring.UnregisterSocket(connId);
            RIOInterop.closesocket(clientSocket);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void RegisterSocket_MultipleConnections_Works()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(10);
            var endpoint = (IPEndPoint)listener.LocalEndPoint!;

            var clientSockets = new List<nint>();
            var serverSockets = new List<Socket>();
            var connIds = new List<int>();

            try
            {
                for (var i = 0; i < 5; i++)
                {
                    var clientSocket = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", endpoint.Port, out var addr);
                    Skip.If(clientSocket == -1, "WSASocketW failed");

                    RIOTestHelpers.Connect(clientSocket, ref addr);
                    clientSockets.Add(clientSocket);

                    var server = listener.Accept();
                    serverSockets.Add(server);

                    var connId = ring.RegisterSocket(clientSocket);
                    Assert.True(connId >= 0, $"Failed to register connection {i}");
                    connIds.Add(connId);
                }

                // All IDs should be unique
                Assert.Equal(connIds.Count, connIds.Distinct().Count());

                foreach (var connId in connIds)
                {
                    ring.UnregisterSocket(connId);
                }
            }
            finally
            {
                foreach (var s in clientSockets) RIOInterop.closesocket(s);
                foreach (var s in serverSockets) s.Dispose();
            }
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void RegisterBuffer_WithIORingBuffer_ReturnsValidId()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            using var buffer = IORingBuffer.Create(64 * 1024);

            var bufferId = ring.RegisterBuffer(buffer);
            Assert.True(bufferId >= 0, $"RegisterBuffer returned {bufferId}");

            ring.UnregisterBuffer(bufferId);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void RegisterBuffer_MultipleBuffers_TracksCount()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            using var buffer1 = IORingBuffer.Create(64 * 1024);
            using var buffer2 = IORingBuffer.Create(64 * 1024);
            using var buffer3 = IORingBuffer.Create(64 * 1024);

            var id1 = ring.RegisterBuffer(buffer1);
            var id2 = ring.RegisterBuffer(buffer2);
            var id3 = ring.RegisterBuffer(buffer3);

            Assert.True(id1 >= 0);
            Assert.True(id2 >= 0);
            Assert.True(id3 >= 0);

            // IDs should be unique
            Assert.NotEqual(id1, id2);
            Assert.NotEqual(id2, id3);
            Assert.NotEqual(id1, id3);

            ring.UnregisterBuffer(id2);
            ring.UnregisterBuffer(id1);
            ring.UnregisterBuffer(id3);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void UnregisterBuffer_InvalidId_DoesNotThrow()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            // Should not throw for invalid IDs
            ring.UnregisterBuffer(-1);
            ring.UnregisterBuffer(100);
            ring.UnregisterBuffer(0);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void ClientSocket_RecvSend_EchoWorks()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            // Create a simple server using regular .NET sockets
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var endpoint = (IPEndPoint)listener.LocalEndPoint!;

            // Create RIO client socket
            var clientSocket = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", endpoint.Port, out var addr);
            Skip.If(clientSocket == -1, "WSASocketW failed");

            var connectResult = RIOTestHelpers.Connect(clientSocket, ref addr);
            if (connectResult != 0)
            {
                RIOInterop.closesocket(clientSocket);
                Skip.If(true, $"Connect failed: WSA error {RIOInterop.WSAGetLastError()}");
            }

            using var serverSide = listener.Accept();

            // Register client socket
            var connId = ring.RegisterSocket(clientSocket);
            if (connId < 0)
            {
                RIOInterop.closesocket(clientSocket);
                Skip.If(true, "RegisterSocket failed");
            }

            // Register recv and send buffers
            using var recvBuffer = IORingBuffer.Create(64 * 1024);
            using var sendBuffer = IORingBuffer.Create(64 * 1024);

            var recvBufId = ring.RegisterBuffer(recvBuffer);
            var sendBufId = ring.RegisterBuffer(sendBuffer);
            Skip.If(recvBufId < 0 || sendBufId < 0, "RegisterBuffer failed");

            // Post recv FIRST
            ring.PrepareRecvBuffer(connId, recvBufId, recvBuffer.WriteOffset, BufferSize, 1);
            ring.Submit();

            // Send data from server to our RIO client
            var testData = "Hello Managed RIO!"u8.ToArray();
            serverSide.Send(testData);

            // Wait for recv completion
            Span<Completion> completions = stackalloc Completion[16];
            var count = TestHelpers.WaitForCompletions(ring, completions, 1, 2000);

            Assert.True(count > 0, "No recv completion received");
            Assert.Equal(testData.Length, completions[0].Result);
            ring.AdvanceCompletionQueue(count);
            recvBuffer.CommitWrite(testData.Length);

            // Verify received data
            var receivedData = recvBuffer.GetReadSpan();
            Assert.True(receivedData.Slice(0, testData.Length).SequenceEqual(testData), "Received data mismatch");

            // Echo back: copy to send buffer and send
            var writeSpan = sendBuffer.GetWriteSpan();
            receivedData.Slice(0, testData.Length).CopyTo(writeSpan);
            sendBuffer.CommitWrite(testData.Length);
            recvBuffer.CommitRead(testData.Length);

            ring.PrepareSendBuffer(connId, sendBufId, sendBuffer.ReadOffset, testData.Length, 2);
            ring.Submit();

            count = TestHelpers.WaitForCompletions(ring, completions, 1, 2000);
            Assert.True(count > 0, "No send completion received");
            Assert.Equal(testData.Length, completions[0].Result);
            ring.AdvanceCompletionQueue(count);
            sendBuffer.CommitRead(testData.Length);

            // Verify echo on server side
            var echoBuffer = new byte[testData.Length];
            var received = serverSide.Receive(echoBuffer);
            Assert.Equal(testData.Length, received);
            Assert.Equal(testData, echoBuffer);

            // Cleanup
            ring.UnregisterSocket(connId);
            ring.UnregisterBuffer(recvBufId);
            ring.UnregisterBuffer(sendBufId);
            RIOInterop.closesocket(clientSocket);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void CreateListener_AcceptEx_EndToEnd()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            // Create listener using managed ring's CreateListener
            var listener = ring.CreateListener("127.0.0.1", 0, 128);
            Assert.NotEqual(-1, listener);

            // Get the assigned port
            var port = RIOTestHelpers.GetPort(listener);
            Skip.If(port < 0, "getsockname failed");

            // Queue accept
            const ulong acceptUserData = 100;
            ring.PrepareAccept(listener, 0, 0, acceptUserData);
            ring.Submit();

            // Connect a client
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));

            // Wait for accept completion
            Span<Completion> completions = stackalloc Completion[16];
            var count = TestHelpers.WaitForCompletions(ring, completions, 1, 5000);

            Assert.True(count > 0, "No accept completion received");
            Assert.Equal(acceptUserData, completions[0].UserData);

            var acceptedSocket = (nint)completions[0].Result;
            Assert.True(acceptedSocket > 0, $"Accept returned invalid socket: {acceptedSocket}");
            ring.AdvanceCompletionQueue(count);

            // Configure and register the accepted socket
            ring.ConfigureSocket(acceptedSocket);
            var connId = ring.RegisterSocket(acceptedSocket);
            Assert.True(connId >= 0, $"RegisterSocket failed for accepted socket");

            // Register buffers and do echo
            using var recvBuffer = IORingBuffer.Create(64 * 1024);
            using var sendBuffer = IORingBuffer.Create(64 * 1024);
            var recvBufId = ring.RegisterBuffer(recvBuffer);
            var sendBufId = ring.RegisterBuffer(sendBuffer);

            // Post recv
            ring.PrepareRecvBuffer(connId, recvBufId, recvBuffer.WriteOffset, BufferSize, 1);
            ring.Submit();

            Thread.Sleep(10);

            // Client sends data
            var testData = "Hello via managed AcceptEx!"u8.ToArray();
            client.Send(testData);

            // Wait for recv
            count = TestHelpers.WaitForCompletions(ring, completions, 1, 2000);
            Assert.True(count > 0, "No recv completion");
            Assert.Equal(testData.Length, completions[0].Result);
            ring.AdvanceCompletionQueue(count);
            recvBuffer.CommitWrite(testData.Length);

            // Verify received data
            var recvSpan = recvBuffer.GetReadSpan();
            Assert.True(recvSpan.Slice(0, testData.Length).SequenceEqual(testData));

            // Echo back
            var writeSpan = sendBuffer.GetWriteSpan();
            recvSpan.Slice(0, testData.Length).CopyTo(writeSpan);
            sendBuffer.CommitWrite(testData.Length);
            recvBuffer.CommitRead(testData.Length);

            ring.PrepareSendBuffer(connId, sendBufId, sendBuffer.ReadOffset, testData.Length, 2);
            ring.Submit();

            count = TestHelpers.WaitForCompletions(ring, completions, 1, 2000);
            Assert.True(count > 0, "No send completion");
            ring.AdvanceCompletionQueue(count);

            // Verify echo
            var echoBuf = new byte[testData.Length];
            var received = client.Receive(echoBuf);
            Assert.Equal(testData.Length, received);
            Assert.Equal(testData, echoBuf);

            // Cleanup
            ring.UnregisterSocket(connId);
            ring.UnregisterBuffer(recvBufId);
            ring.UnregisterBuffer(sendBufId);
            ring.CloseSocket(acceptedSocket);
            ring.CloseListener(listener);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void RapidReconnect_WorksCorrectly()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);

            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(10);
            var endpoint = (IPEndPoint)listener.LocalEndPoint!;

            for (var cycle = 0; cycle < 10; cycle++)
            {
                var clientSocket = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", endpoint.Port, out var addr);
                Skip.If(clientSocket == -1, "WSASocketW failed");

                RIOTestHelpers.Connect(clientSocket, ref addr);
                using var serverSide = listener.Accept();

                var connId = ring.RegisterSocket(clientSocket);
                Assert.True(connId >= 0, $"RegisterSocket failed on cycle {cycle}");

                ring.UnregisterSocket(connId);
                RIOInterop.closesocket(clientSocket);
            }
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void PeekCompletions_WithNoCompletions_ReturnsZero()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            Span<Completion> completions = stackalloc Completion[16];

            var count = ring.PeekCompletions(completions);
            Assert.Equal(0, count);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void Submit_WithNoOperations_ReturnsZero()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            var submitted = ring.Submit();
            Assert.Equal(0, submitted);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void AdvanceCompletionQueue_DoesNotThrow()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        try
        {
            using var ring = new WindowsManagedRIOGroup(MaxConnections);
            ring.AdvanceCompletionQueue(0); // Should not throw
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, $"Managed RIO not available: {ex.Message}");
        }
    }

    [SkippableFact]
    public void PeekCompletions_ReturnsEveryReadyCompletion_PastOneDequeueBatch()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        // Completions left behind queue ahead of later receives, so a busy ring that returns fewer than
        // are ready adds latency every pass.
        const int socketCount = 10;
        const int sendsPerSocket = WindowsManagedRIOGroup.MaxConfigurableOutstandingSends;
        const int total = socketCount * sendsPerSocket;

        using var ring = new WindowsManagedRIOGroup(1024, sendsPerSocket);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(socketCount);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var sendBuffer = IORingBuffer.Create(64 * 1024);
        var bufferId = ring.RegisterBuffer(sendBuffer);
        Assert.True(bufferId >= 0);

        var handles = new List<nint>();
        var peers = new List<Socket>();
        var connIds = new List<int>();

        try
        {
            for (var i = 0; i < socketCount; i++)
            {
                var handle = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", port, out var addr);
                Assert.NotEqual(-1, handle);
                handles.Add(handle);
                Assert.Equal(0, RIOTestHelpers.Connect(handle, ref addr));
                peers.Add(listener.Accept());

                var connId = ring.RegisterSocket(handle);
                Assert.True(connId >= 0);
                connIds.Add(connId);
            }

            for (var i = 0; i < total; i++)
            {
                ring.PrepareSendBuffer(connIds[i % socketCount], bufferId, 0, 1, (ulong)i);
            }

            Assert.Equal(total, ring.Submit());

            // Every byte arriving means every send has been carried out
            var received = new byte[sendsPerSocket];
            foreach (var peer in peers)
            {
                peer.ReceiveTimeout = 5000;
                for (var read = 0; read < sendsPerSocket;)
                {
                    read += peer.Receive(received);
                }
            }

            Thread.Sleep(100);

            var completions = new Completion[1024];
            var count = ring.PeekCompletions(completions);
            Assert.Equal(total, count);

            // Batches keep completion order: each socket's sends come back oldest first
            var next = new int[socketCount];
            for (var i = 0; i < count; i++)
            {
                var id = (int)completions[i].UserData;
                Assert.Equal(1, completions[i].Result);
                Assert.Equal(next[id % socketCount]++, id / socketCount);
            }

            ring.AdvanceCompletionQueue(count);
        }
        finally
        {
            foreach (var connId in connIds)
            {
                ring.UnregisterSocket(connId);
            }

            foreach (var handle in handles)
            {
                RIOInterop.closesocket(handle);
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            ring.UnregisterBuffer(bufferId);
        }
    }

    [SkippableFact]
    public void FailedSubmits_BeyondTheQueueSize_AreAllReported()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        using var ring = new WindowsManagedRIOGroup(1);
        const int total = 100;

        for (var i = 0; i < total; i++)
        {
            ring.PrepareSendBuffer(0, 0, 0, 1, (ulong)i); // no such connection
            ring.Submit();
        }

        var completions = new Completion[total + 1];
        Assert.Equal(total, ring.PeekCompletions(completions));
        for (var i = 0; i < total; i++)
        {
            Assert.Equal((ulong)i, completions[i].UserData);
        }
    }

    [SkippableFact]
    public void FailedSubmit_WithABacklogReady_DoesNotOverwriteUnreadCompletions()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

        // More completions are ready than the user-space queue holds; a failure reported while they wait
        // to be read must not land on top of one.
        const int socketCount = 10;
        const int sendsPerSocket = WindowsManagedRIOGroup.MaxConfigurableOutstandingSends;
        const int total = socketCount * sendsPerSocket;

        using var ring = new WindowsManagedRIOGroup(MaxConnections, sendsPerSocket);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(socketCount);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var sendBuffer = IORingBuffer.Create(64 * 1024);
        var bufferId = ring.RegisterBuffer(sendBuffer);
        Assert.True(bufferId >= 0);

        var handles = new List<nint>();
        var peers = new List<Socket>();
        var connIds = new List<int>();

        try
        {
            for (var i = 0; i < socketCount; i++)
            {
                var handle = RIOTestHelpers.CreateRIOClientSocket("127.0.0.1", port, out var addr);
                Assert.NotEqual(-1, handle);
                handles.Add(handle);
                Assert.Equal(0, RIOTestHelpers.Connect(handle, ref addr));
                peers.Add(listener.Accept());

                var connId = ring.RegisterSocket(handle);
                Assert.True(connId >= 0);
                connIds.Add(connId);
            }

            for (var i = 0; i < total; i++)
            {
                ring.PrepareSendBuffer(connIds[i % socketCount], bufferId, 0, 1, (ulong)i);
                ring.Submit();
            }

            // Every byte arriving means every send has been carried out
            var received = new byte[sendsPerSocket];
            foreach (var peer in peers)
            {
                peer.ReceiveTimeout = 5000;
                for (var read = 0; read < sendsPerSocket;)
                {
                    read += peer.Receive(received);
                }
            }

            Thread.Sleep(100);

            const ulong failedId = 1_000_000;
            var completions = new Completion[1024];
            Assert.True(ring.PeekCompletions(completions) > 0);

            // Reported synchronously, while everything peeked above is still unread
            ring.PrepareSendBuffer(MaxConnections - 1, bufferId, 0, 1, failedId);
            ring.Submit();

            var seen = new HashSet<ulong>();
            for (var pass = 0; pass < 100 && seen.Count <= total; pass++)
            {
                var count = ring.PeekCompletions(completions);
                for (var i = 0; i < count; i++)
                {
                    Assert.True(seen.Add(completions[i].UserData), $"duplicate {completions[i].UserData}");
                }

                ring.AdvanceCompletionQueue(count);
            }

            Assert.Equal(total + 1, seen.Count);
            Assert.Contains(failedId, seen);

            // More than the queue holds, in one wait
            for (var i = 0; i < total; i++)
            {
                ring.PrepareSendBuffer(connIds[i % socketCount], bufferId, 0, 1, (ulong)i);
                ring.Submit();
            }

            ring.SubmitAndWait(total);
            Assert.True(ring.CompletionQueueCount >= total);
        }
        finally
        {
            foreach (var connId in connIds)
            {
                ring.UnregisterSocket(connId);
            }

            foreach (var handle in handles)
            {
                RIOInterop.closesocket(handle);
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            ring.UnregisterBuffer(bufferId);
        }
    }
}
