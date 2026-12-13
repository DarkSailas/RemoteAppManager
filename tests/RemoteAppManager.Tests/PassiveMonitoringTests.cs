using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;
using RemoteAppManager.Core.Services;
using Xunit;

namespace RemoteAppManager.Tests;

public class PassiveMonitoringTests
{
    // Deliberately invalid host names and an empty standalone target list make this fixture
    // unable to contact a machine even if a passive-mode guard regresses.
    private const string SavedSnapshot = """
        {
          "StructureUtc": "2025-01-01T00:00:00Z",
          "StructureSource": "offline-test-fixture",
          "Collections": [{
            "Id": 1,
            "Alias": "OFFLINE",
            "DisplayName": "Saved collection",
            "Hosts": [{ "Name": "invalid host", "Fqdn": "invalid host", "PoolAlias": "OFFLINE", "State": 3 }],
            "Apps": [{ "Alias": "saved-app", "PoolAlias": "OFFLINE", "DisplayName": "Saved app" }]
          }],
          "Sessions": [
            { "SessionId": 10, "UserName": "alice", "UserDomain": "OFFLINE", "HostFqdn": "invalid host", "PoolAlias": "OFFLINE", "State": 0 },
            { "SessionId": 11, "UserName": "bob", "UserDomain": "OFFLINE", "HostFqdn": "invalid host", "PoolAlias": "OFFLINE", "State": 4 }
          ]
        }
        """;

    [Fact]
    public async Task PassiveMode_ForcedRefreshAndAllGettersKeepOldSnapshotAndCacheUntouched()
    {
        using var cache = new TestCacheDirectory();
        await File.WriteAllTextAsync(cache.FilePath, SavedSnapshot);
        File.SetLastWriteTimeUtc(cache.FilePath, new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var originalTimestamp = File.GetLastWriteTimeUtc(cache.FilePath);
        var ad = new UnexpectedActiveDirectory();
        using var broker = CreateBroker(cache.DirectoryPath, ad);
        var originalRefresh = broker.LastRefreshUtc;

        Assert.Equal(originalTimestamp, originalRefresh);
        Assert.False(broker.RequestStructureRefresh());
        await broker.InvalidateCacheAsync();
        await broker.RefreshSessionsAsync();

        var collection = Assert.Single(await broker.GetCollectionsAsync(forceRefresh: true));
        Assert.Equal("OFFLINE", collection.Alias);
        Assert.Equal("Saved collection", collection.DisplayName);
        Assert.Equal(2, (await broker.GetSessionsAsync()).Count);
        var alice = Assert.Single(await broker.GetSessionsAsync(filterUser: "ALICE", filterCollection: "OFFLINE", filterHost: "invalid"));
        Assert.Equal(10, alice.SessionId);
        Assert.Empty(await broker.GetSessionsAsync(filterUser: "missing"));
        Assert.Equal("saved-app", Assert.Single(await broker.GetRemoteAppsAsync("OFFLINE")).Alias);
        Assert.Equal("invalid host", Assert.Single(await broker.GetSessionHostsAsync("OFFLINE")).Fqdn);
        Assert.False(broker.RequestStructureRefresh());

        var status = broker.GetStatus();
        Assert.False(status.RemoteMonitoringEnabled);
        Assert.False(status.StructureRefreshing);
        Assert.Equal("offline-test-fixture", status.StructureSource);
        Assert.Equal(originalRefresh, broker.LastRefreshUtc);
        Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(cache.FilePath));
        Assert.Equal(SavedSnapshot, await File.ReadAllTextAsync(cache.FilePath));
        Assert.Equal(0, ad.Calls);
    }

    [Fact]
    public async Task PassiveMode_EmptyCacheDoesNotStartDiscoveryOrCreateSnapshot()
    {
        using var cache = new TestCacheDirectory();
        var ad = new UnexpectedActiveDirectory();
        using var broker = CreateBroker(cache.DirectoryPath, ad);

        Assert.False(broker.RequestStructureRefresh());
        await broker.RefreshSessionsAsync();
        await broker.InvalidateCacheAsync();
        Assert.Empty(await broker.GetCollectionsAsync(forceRefresh: true));
        Assert.Empty(await broker.GetCollectionsAsync());
        Assert.Empty(await broker.GetSessionsAsync());
        Assert.Empty(await broker.GetRemoteAppsAsync());
        Assert.Empty(await broker.GetSessionHostsAsync());
        Assert.False(broker.RequestStructureRefresh());

        var status = broker.GetStatus();
        Assert.False(status.RemoteMonitoringEnabled);
        Assert.False(status.StructureRefreshing);
        Assert.Equal(0, status.HostsTotal);
        Assert.Null(broker.LastRefreshUtc);
        Assert.False(File.Exists(cache.FilePath));
        Assert.Empty(Directory.EnumerateFiles(cache.DirectoryPath));
        Assert.Equal(0, ad.Calls);
    }

    [Fact]
    public async Task ActiveMode_RepeatedManualRefreshCannotBypassMinimumInterval()
    {
        using var cache = new TestCacheDirectory();
        var ad = new UnexpectedActiveDirectory();
        using var broker = new RdsBrokerService(Options.Create(new RdsBrokerConfig
        {
            EnableRemoteMonitoring = true,
            DiscoveryMode = RdsDiscoveryMode.Standalone,
            StandaloneHosts = [], // Exercise real refresh lifecycle with no remote targets.
            MinSessionRefreshSeconds = 3600
        }), ad, NullLogger<RdsBrokerService>.Instance, cache.DirectoryPath);

        await broker.RefreshSessionsAsync();
        var firstCollections = await broker.GetCollectionsAsync();
        var firstRefresh = broker.LastRefreshUtc;
        Assert.NotNull(firstRefresh);
        var firstCache = await File.ReadAllTextAsync(cache.FilePath);

        await broker.InvalidateCacheAsync();
        await broker.RefreshSessionsAsync();
        Assert.Same(firstCollections, await broker.GetCollectionsAsync(forceRefresh: true));
        Assert.Equal(firstRefresh, broker.LastRefreshUtc);
        Assert.Equal(firstCache, await File.ReadAllTextAsync(cache.FilePath));
        Assert.Equal(0, ad.Calls);
    }

    [Fact]
    public async Task ManualRefreshOnly_StatusReflectsFlagAndGetSessionsReturnsCachedSnapshotWithoutQuerying()
    {
        using var cache = new TestCacheDirectory();
        await File.WriteAllTextAsync(cache.FilePath, SavedSnapshot);
        var ad = new UnexpectedActiveDirectory();
        using var broker = new RdsBrokerService(
            Options.Create(new RdsBrokerConfig
            {
                EnableRemoteMonitoring = true,
                ManualRefreshOnly = true,
                DiscoveryMode = RdsDiscoveryMode.Standalone,
                StandaloneHosts = [],
                BrokerHost = "",
                CacheTtlSeconds = 1
            }), ad, NullLogger<RdsBrokerService>.Instance, cache.DirectoryPath);

        var status = broker.GetStatus();
        Assert.True(status.RemoteMonitoringEnabled);
        Assert.True(status.ManualRefreshOnly);

        var sessions = await broker.GetSessionsAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(0, ad.Calls);
    }

    [Fact]
    public async Task Dashboard_ReturnsPersistedSessionsWhileStructureRefreshIsBlocked()
    {
        using var cache = new TestCacheDirectory();
        await File.WriteAllTextAsync(cache.FilePath, SavedSnapshot);
        File.SetLastWriteTimeUtc(cache.FilePath, new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var ad = new UnexpectedActiveDirectory();
        using var broker = new RdsBrokerService(Options.Create(new RdsBrokerConfig
        {
            EnableRemoteMonitoring = true,
            DiscoveryMode = RdsDiscoveryMode.Standalone,
            StandaloneHosts = []
        }), ad, NullLogger<RdsBrokerService>.Instance, cache.DirectoryPath);
        var pendingStructure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(RdsBrokerService).GetField("_structureTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(broker, pendingStructure.Task);

        try
        {
            var dashboard = await Task.Run(broker.GetDashboardSnapshot).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, dashboard.Sessions.Count);
            Assert.Equal("OFFLINE", Assert.Single(dashboard.Collections).Alias);
            Assert.Equal(File.GetLastWriteTimeUtc(cache.FilePath), dashboard.Status.SessionsUtc);
            Assert.True(dashboard.Status.SessionsFromDisk);
            Assert.True(dashboard.Status.StructureLoading);
            Assert.False(dashboard.Status.SessionsRefreshing);
        }
        finally
        {
            pendingStructure.TrySetResult();
            await broker.RefreshSessionsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LoginRefresh_WithRecentDiskCache_StillStartsAndCoalescesRequests()
    {
        using var cache = new TestCacheDirectory();
        await File.WriteAllTextAsync(cache.FilePath, SavedSnapshot);
        var ad = new UnexpectedActiveDirectory();
        using var broker = new RdsBrokerService(
            Options.Create(new RdsBrokerConfig
            {
                EnableRemoteMonitoring = true,
                ManualRefreshOnly = true,
                DiscoveryMode = RdsDiscoveryMode.Standalone,
                StandaloneHosts = [],
                BrokerHost = ""
            }), ad, NullLogger<RdsBrokerService>.Instance, cache.DirectoryPath);

        Assert.True(broker.TryRequestLoginRefresh(out _));
        Assert.False(broker.TryRequestLoginRefresh(out _));
        await broker.RefreshSessionsAsync();
        Assert.NotNull(broker.GetStatus().StructureError);
        Assert.Equal(2, (await broker.GetSessionsAsync()).Count);
    }

    private static RdsBrokerService CreateBroker(string cacheDirectory, IActiveDirectoryAuthService ad) => new(
        Options.Create(new RdsBrokerConfig
        {
            EnableRemoteMonitoring = false,
            DiscoveryMode = RdsDiscoveryMode.Standalone,
            StandaloneHosts = [],
            BrokerHost = "",
            BrokerFqdn = "",
            HaBrokerFqdn = "",
            CacheTtlSeconds = 5
        }), ad, NullLogger<RdsBrokerService>.Instance, cacheDirectory);

    private sealed class UnexpectedActiveDirectory : IActiveDirectoryAuthService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<AuthUserDto?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("Passive monitoring must not authenticate against AD");
        }

        public Task<IReadOnlyList<string>> ResolveSddlToGroupNamesAsync(string sddl, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("Passive monitoring must not resolve AD groups");
        }
    }

    private sealed class TestCacheDirectory : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "RemoteAppManager_PassiveTests_" + Guid.NewGuid().ToString("N"));
        public string FilePath => Path.Combine(DirectoryPath, "rds_snapshot_cache.json");

        public TestCacheDirectory() => Directory.CreateDirectory(DirectoryPath);

        public void Dispose()
        {
            var fullPath = Path.GetFullPath(DirectoryPath);
            var allowedRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Unexpected test cache location");
            }
            Directory.Delete(fullPath, recursive: true);
        }
    }
}
