using System.Diagnostics;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// The registry drops a record when the process is gone or the pid was reused. On Linux
/// <c>Process.StartTime</c> is computed from jiffies and boot time, so two reads from different
/// processes can differ by a few milliseconds. An exact tick comparison dropped live instances:
/// <c>ensure</c> started a second backend and <c>status</c> answered with an empty list.
/// </summary>
public sealed class InstanceStoreTests
{
    [Fact]
    public void IsLive_ToleratesStartTimeRounding()
    {
        using var self = Process.GetCurrentProcess();
        long recorded = self.StartTime.ToUniversalTime().Ticks;

        Thread.Sleep(50);

        var record = new InstanceStore.Record("/tmp/root", 0, Environment.ProcessId, recorded);

        Assert.True(InstanceStore.IsLive(record));
    }

    [Fact]
    public void IsLive_RejectsAStaleStartTime()
    {
        long recorded = DateTime.UtcNow.AddMinutes(-5).Ticks;
        var record = new InstanceStore.Record("/tmp/root", 0, Environment.ProcessId, recorded);

        Assert.False(InstanceStore.IsLive(record));
    }
}
