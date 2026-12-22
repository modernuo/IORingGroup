// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2025, ModernUO

using System.Runtime.InteropServices;

namespace System.Network;

/// <summary>
/// Factory for creating platform-appropriate IIORingGroup implementations.
/// </summary>
public static class IORingGroup
{
    /// <summary>
    /// Default size for the submission and completion queues.
    /// </summary>
    public const int DefaultQueueSize = 4096;

    /// <summary>
    /// Default maximum connections for Windows RIO mode.
    /// </summary>
    public const int DefaultMaxConnections = 1024;

    /// <summary>
    /// Creates an IIORingGroup instance appropriate for the current platform.
    /// </summary>
    /// <param name="queueSize">Size of the submission and completion queues. Must be power of 2.</param>
    /// <param name="maxConnections">
    /// Maximum concurrent connections; also sizes the default registration table when
    /// <paramref name="maxRegisteredBuffers"/> is 0.
    /// </param>
    /// <param name="maxRegisteredBuffers">
    /// Size of the buffer registration table. 0 (default) means
    /// <see cref="RingSocketManager.RequiredRegisteredBuffers(int, int)"/> for
    /// <paramref name="maxConnections"/>: both of a manager's base pools at the default
    /// <c>maxBufferSlabs</c>. A manager configured for send buffer growth, or for a different
    /// <c>maxBufferSlabs</c>, needs the value from
    /// <see cref="RingSocketManager.RequiredRegisteredBuffers(int, int, int, long, int, int, int)"/> instead.
    /// A manager configured with initial pools needs the same overload, with the initial sizes
    /// passed, since this default covers only the base pools.
    /// </param>
    /// <param name="sendWorkers">
    /// Threads that hand queued sends to the network stack, for loops that spend most of their time
    /// sending. 0 (default) starts none. Windows only; other backends ignore it and report 0 via
    /// <see cref="IIORingGroup.SendWorkers"/>.
    /// </param>
    /// <param name="directSendBudgetUs">
    /// With <paramref name="sendWorkers"/>, about how many microseconds each submit may spend sending on the
    /// calling thread, which always takes at least four connections. The workers get the rest, and
    /// <paramref name="sendWorkers"/> is then a maximum: only as many get work as it takes for each to stay
    /// within about the same time, while the others sleep. 0 (default) leaves every send to the workers. Sends
    /// that a close or shutdown in the same submit has to follow always go out on the calling thread, outside
    /// the budget.
    /// </param>
    /// <returns>Platform-specific IIORingGroup implementation.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown if the current platform is not supported.</exception>
    public static IIORingGroup Create(
        int queueSize = DefaultQueueSize,
        int maxConnections = DefaultMaxConnections,
        int maxOutstandingSends = 1,
        int maxRegisteredBuffers = 0,
        int sendWorkers = 0,
        int directSendBudgetUs = 0
    )
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return CreateWindowsRing(maxConnections, maxOutstandingSends, maxRegisteredBuffers, sendWorkers, directSendBudgetUs);
        }

        // Other backends ignore maxOutstandingSends and report 1 via MaxOutstandingSendsPerSocket:
        // they complete sends on copy, so extra sends in flight gain nothing and cost ordering
        // guarantees (io_uring) or correctness (epoll/kqueue hold one pending send per connection).

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return CreateLinuxRing(queueSize, maxConnections, maxRegisteredBuffers);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
            RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD))
        {
            return CreateDarwinRing(queueSize, maxConnections, maxRegisteredBuffers);
        }

        throw new PlatformNotSupportedException(
            $"IORingGroup is not supported on platform: {RuntimeInformation.OSDescription}");
    }

    private static IIORingGroup CreateWindowsRing(int maxConnections, int maxOutstandingSends, int maxRegisteredBuffers, int sendWorkers, int directSendBudgetUs) =>
        new Windows.WindowsManagedRIOGroup(maxConnections, maxOutstandingSends, maxRegisteredBuffers, sendWorkers, directSendBudgetUs);

    private static IIORingGroup CreateLinuxRing(int queueSize, int maxConnections, int maxRegisteredBuffers)
    {
        if (IORing.LinuxIORingGroup.IsAvailable())
        {
            return new IORing.LinuxIORingGroup(queueSize, maxConnections, maxRegisteredBuffers);
        }

        // Fallback to epoll when io_uring is unavailable
        return new EPoll.LinuxEpollGroup(queueSize, maxConnections, maxRegisteredBuffers);
    }

    /// <summary>
    /// Creates an epoll-based IIORingGroup for Linux explicitly.
    /// Useful for testing or when io_uring should be bypassed.
    /// </summary>
    /// <param name="queueSize">Size of the submission and completion queues. Must be power of 2.</param>
    /// <param name="maxConnections">Maximum concurrent connections.</param>
    /// <param name="maxRegisteredBuffers">
    /// Size of the buffer registration table. 0 (default) means
    /// <see cref="RingSocketManager.RequiredRegisteredBuffers(int, int)"/> for <paramref name="maxConnections"/>.
    /// </param>
    /// <returns>Epoll-based IIORingGroup implementation.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown if not running on Linux.</exception>
    public static IIORingGroup CreateLinuxEpoll(
        int queueSize = DefaultQueueSize,
        int maxConnections = DefaultMaxConnections,
        int maxRegisteredBuffers = 0
    )
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            throw new PlatformNotSupportedException("epoll requires Linux");
        }

        return new EPoll.LinuxEpollGroup(queueSize, maxConnections, maxRegisteredBuffers);
    }

    private static Darwin.DarwinIORingGroup CreateDarwinRing(int queueSize, int maxConnections, int maxRegisteredBuffers) =>
        new Darwin.DarwinIORingGroup(queueSize, maxConnections, maxRegisteredBuffers);

    /// <summary>
    /// Returns true if this is a power of 2 (used to validate queue size).
    /// </summary>
    internal static bool IsPowerOfTwo(int x) => x > 0 && (x & (x - 1)) == 0;
}
