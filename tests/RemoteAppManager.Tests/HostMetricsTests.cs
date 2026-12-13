using RemoteAppManager.Core.Models;
using RemoteAppManager.Core.Services;
using Xunit;

namespace RemoteAppManager.Tests;

public class HostMetricsTests
{
    private static readonly DateTime Now = new(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);

    private static RdsBrokerService.RdsSnapshot SnapshotWith(params string[] fqdns) => new()
    {
        Collections =
        [
            new RdsCollectionDto
            {
                Alias = "POOL",
                Hosts = fqdns.Select(f => new SessionHostDto { Fqdn = f, Name = f.Split('.')[0], State = 3 }).ToList()
            }
        ]
    };

    [Fact]
    public void HostDisk_UsedPercent_IsRoundedShareOfSize()
    {
        var disk = new HostDiskDto { Name = "C:", SizeBytes = 200, FreeBytes = 45 };

        Assert.Equal(155, disk.UsedBytes);
        Assert.Equal(77.5, disk.UsedPercent);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 150)]
    [InlineData(100, -5)]
    public void HostDisk_UsedPercent_StaysInRangeOnBrokenInput(long size, long free)
    {
        var disk = new HostDiskDto { Name = "C:", SizeBytes = size, FreeBytes = free };

        Assert.InRange(disk.UsedPercent, 0, 100);
        Assert.InRange(disk.UsedBytes, 0, Math.Max(0, size));
    }

    [Fact]
    public void ApplyHostMetrics_FillsBootTimeAndDisks_CaseInsensitive()
    {
        var snapshot = SnapshotWith("LAB-S-TS01.example.int", "lab-s-ts02.example.int");
        var boot = Now.AddDays(-12);
        var metrics = new Dictionary<string, RdsBrokerService.HostMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            ["lab-s-ts01.example.int"] = new(boot, [new HostDiskDto { Name = "C:", SizeBytes = 100, FreeBytes = 40 }], Now, Now)
        };

        RdsBrokerService.ApplyHostMetrics(snapshot, metrics, Now, TimeSpan.FromMinutes(5));

        var first = snapshot.Collections[0].Hosts[0];
        Assert.Equal(boot, first.LastBootUtc);
        Assert.Equal("C:", Assert.Single(first.Disks).Name);

        var second = snapshot.Collections[0].Hosts[1];
        Assert.Null(second.LastBootUtc);
        Assert.Empty(second.Disks);
    }

    [Fact]
    public void ApplyHostMetrics_DropsDataOlderThanRetention()
    {
        var snapshot = SnapshotWith("lab-s-ts01.example.int");
        var collected = Now.AddMinutes(-6);
        var metrics = new Dictionary<string, RdsBrokerService.HostMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            ["lab-s-ts01.example.int"] = new(Now.AddDays(-1), [new HostDiskDto { Name = "C:", SizeBytes = 100, FreeBytes = 40 }], collected, Now)
        };

        RdsBrokerService.ApplyHostMetrics(snapshot, metrics, Now, TimeSpan.FromMinutes(5));

        var host = snapshot.Collections[0].Hosts[0];
        Assert.Null(host.LastBootUtc);
        Assert.Empty(host.Disks);
    }

    [Fact]
    public void SelectHostsDueForMetrics_SkipsFreshAndInvalidNames()
    {
        var snapshot = SnapshotWith("lab-s-ts01.example.int", "lab-s-ts02.example.int", "bad host;name", "LAB-S-TS02.example.int");
        var metrics = new Dictionary<string, RdsBrokerService.HostMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            ["lab-s-ts01.example.int"] = new(null, [], Now.AddSeconds(-30), Now.AddSeconds(-30)),
            ["lab-s-ts02.example.int"] = new(null, [], Now.AddSeconds(-300), Now.AddSeconds(-300))
        };

        var due = RdsBrokerService.SelectHostsDueForMetrics(snapshot, metrics, Now, TimeSpan.FromSeconds(120));

        Assert.Equal(["lab-s-ts02.example.int"], due);
    }
}
