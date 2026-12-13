using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;
using RemoteAppManager.Core.Services;
using Xunit;

namespace RemoteAppManager.Tests;

public class BrokerStructureTests
{
    private const string NormalStructureJson = """
        {
          "Broker": "broker01.corp.local",
          "Pools": [
            {
              "Name": "Zulu Collection",
              "Alias": "ZULU",
              "Description": "Zulu pool",
              "Type": 2
            },
            {
              "Name": "Alpha Collection",
              "Alias": "",
              "Description": "Alpha pool",
              "Type": 1
            }
          ],
          "Hosts": [
            { "Collection": "Zulu Collection", "SessionHost": "zulu01.corp.local" },
            { "Collection": "Alpha Collection", "SessionHost": "alpha02.corp.local" },
            { "Collection": "Alpha Collection", "SessionHost": "alpha01.corp.local" }
          ],
          "Apps": [
            {
              "Collection": "Zulu Collection",
              "Alias": "zulu-app",
              "DisplayName": "Zulu App",
              "FilePath": "C:\\Apps\\Zulu.exe",
              "FileVirtualPath": "Zulu.exe",
              "RequiredCommandLine": "--zulu",
              "ShowInWebAccess": false,
              "FolderName": "Utilities",
              "UserGroups": ["Zulu Users"]
            },
            {
              "Collection": "Alpha Collection",
              "Alias": "alpha-app",
              "DisplayName": "Alpha App",
              "FilePath": "C:\\Apps\\Alpha.exe",
              "FileVirtualPath": "Alpha.exe",
              "RequiredCommandLine": "--alpha",
              "ShowInWebAccess": true,
              "FolderName": "Business",
              "UserGroups": ["Alpha Users", "Alpha Admins"]
            }
          ]
        }
        """;

    [Fact]
    public void ParseBrokerStructure_NormalJson_MapsSortsAndAttributesCollections()
    {
        var (snapshot, brokerName) = RdsBrokerService.ParseBrokerStructure(NormalStructureJson);

        Assert.Equal("broker01.corp.local", brokerName);
        Assert.Equal(["Alpha Collection", "Zulu Collection"], snapshot.Collections.Select(c => c.DisplayName));

        var alpha = snapshot.Collections[0];
        Assert.Equal("Alpha Collection", alpha.Alias);
        Assert.Equal("Alpha pool", alpha.Description);
        Assert.Equal((byte)1, alpha.Type);
        Assert.Equal(2, alpha.Hosts.Count);
        Assert.Contains(alpha.Hosts, h => h.Fqdn == "alpha01.corp.local");
        Assert.Contains(alpha.Hosts, h => h.Fqdn == "alpha02.corp.local");
        Assert.All(alpha.Hosts, host =>
        {
            Assert.Equal(alpha.Id, host.PoolId);
            Assert.Equal(alpha.Alias, host.PoolAlias);
            Assert.Equal(host.Fqdn.Split('.')[0].ToUpperInvariant(), host.Netbios);
        });

        var alphaApp = Assert.Single(alpha.Apps);
        Assert.Equal("alpha-app", alphaApp.Alias);
        Assert.Equal("Alpha App", alphaApp.DisplayName);
        Assert.Equal(@"C:\Apps\Alpha.exe", alphaApp.ApplicationPath);
        Assert.Equal("Alpha.exe", alphaApp.VirtualPath);
        Assert.Equal("--alpha", alphaApp.ReqdCmdLine);
        Assert.Equal("Business", alphaApp.Folder);
        Assert.True(alphaApp.IsVisibleInWebAccess);
        Assert.Equal(["Alpha Users", "Alpha Admins"], alphaApp.AllowedGroups);

        var zulu = snapshot.Collections[1];
        Assert.Equal("ZULU", zulu.Alias);
        Assert.Equal("zulu01.corp.local", Assert.Single(zulu.Hosts).Fqdn);
        var zuluApp = Assert.Single(zulu.Apps);
        Assert.Equal("zulu-app", zuluApp.Alias);
        Assert.False(zuluApp.IsVisibleInWebAccess);
        Assert.Equal(["Zulu Users"], zuluApp.AllowedGroups);
    }

    [Fact]
    public void ParseBrokerStructure_PowerShellSingleElementShape_ParsesObjectsAndStringGroup()
    {
        const string json = """
            {
              "Broker": "broker02",
              "Pools": {
                "Name": "Single Pool",
                "Alias": "SINGLE",
                "Description": "One item",
                "Type": "1"
              },
              "Hosts": {
                "Collection": "Single Pool",
                "SessionHost": "single01.corp.local"
              },
              "Apps": {
                "Collection": "Single Pool",
                "Alias": "single-app",
                "DisplayName": "Single App",
                "ShowInWebAccess": "True",
                "UserGroups": "Single Users"
              }
            }
            """;

        var (snapshot, brokerName) = RdsBrokerService.ParseBrokerStructure(json);

        Assert.Equal("broker02", brokerName);
        var collection = Assert.Single(snapshot.Collections);
        Assert.Equal("SINGLE", collection.Alias);
        Assert.Equal("single01.corp.local", Assert.Single(collection.Hosts).Fqdn);
        var app = Assert.Single(collection.Apps);
        Assert.True(app.IsVisibleInWebAccess);
        Assert.Equal(["Single Users"], app.AllowedGroups);
    }

    [Fact]
    public void ParseBrokerStructure_SameJson_ProducesStableIds()
    {
        var first = RdsBrokerService.ParseBrokerStructure(NormalStructureJson).Snapshot;
        var second = RdsBrokerService.ParseBrokerStructure(NormalStructureJson).Snapshot;

        Assert.Equal(first.Collections.Select(c => c.Id), second.Collections.Select(c => c.Id));
        Assert.Equal(
            first.Collections.SelectMany(c => c.Hosts).Select(h => h.Id),
            second.Collections.SelectMany(c => c.Hosts).Select(h => h.Id));
        Assert.Equal(
            first.Collections.SelectMany(c => c.Apps).Select(a => a.Id),
            second.Collections.SelectMany(c => c.Apps).Select(a => a.Id));
        Assert.All(first.Collections, collection => Assert.NotEqual(0, collection.Id));
        Assert.All(first.Collections.SelectMany(c => c.Hosts), host => Assert.NotEqual(Guid.Empty, host.Id));
        Assert.All(first.Collections.SelectMany(c => c.Apps), app => Assert.NotEqual(Guid.Empty, app.Id));
        Assert.Equal(
            first.Collections.SelectMany(c => c.Hosts).Count(),
            first.Collections.SelectMany(c => c.Hosts).Select(h => h.Id).Distinct().Count());
        Assert.Equal(
            first.Collections.SelectMany(c => c.Apps).Count(),
            first.Collections.SelectMany(c => c.Apps).Select(a => a.Id).Distinct().Count());
    }

    [Fact]
    public void BuildHostListSnapshot_TrimsDeduplicatesAndCreatesStableApps()
    {
        string[] hosts = ["  srv02.corp.local  ", "SRV02.CORP.LOCAL", "", "   ", "srv01.corp.local"];

        var first = RdsBrokerService.BuildHostListSnapshot(hosts, "DIRECT", "Direct hosts");
        var second = RdsBrokerService.BuildHostListSnapshot(hosts, "DIRECT", "Direct hosts");

        var collection = Assert.Single(first.Collections);
        Assert.Equal("DIRECT", collection.Alias);
        Assert.Equal("Direct hosts", collection.DisplayName);
        Assert.Equal(2, collection.Hosts.Count);
        Assert.Contains(collection.Hosts, h => h.Fqdn.Equals("srv01.corp.local", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(collection.Hosts, h => h.Fqdn.Equals("srv02.corp.local", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, collection.Hosts.Select(h => h.Fqdn).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(["1cv8", "mstsc"], collection.Apps.Select(a => a.Alias).OrderBy(a => a, StringComparer.Ordinal));
        Assert.All(collection.Apps, app =>
        {
            Assert.True(app.IsVisibleInWebAccess);
            Assert.Equal(["Domain Users"], app.AllowedGroups);
        });
        Assert.Equal(collection.Hosts.Select(h => h.Id), Assert.Single(second.Collections).Hosts.Select(h => h.Id));
        Assert.Equal(collection.Apps.Select(a => a.Id), Assert.Single(second.Collections).Apps.Select(a => a.Id));
        Assert.All(collection.Hosts, host => Assert.NotEqual(Guid.Empty, host.Id));
        Assert.All(collection.Apps, app => Assert.NotEqual(Guid.Empty, app.Id));
        Assert.Equal(collection.Hosts.Count, collection.Hosts.Select(h => h.Id).Distinct().Count());
        Assert.Equal(collection.Apps.Count, collection.Apps.Select(a => a.Id).Distinct().Count());
    }

    [Fact]
    public void BuildHostListSnapshot_EmptyInput_ReturnsNoCollections()
    {
        var snapshot = RdsBrokerService.BuildHostListSnapshot([], "EMPTY", "Empty");

        Assert.Empty(snapshot.Collections);
    }

    [Fact]
    public void ComposeSnapshot_MapsAvailabilityAndRecomputesCounts()
    {
        var onlineHost = Host("online01.corp.local", "ONLINE01");
        var offlineHost = Host("offline01.corp.local", "OFFLINE01");
        var structure = Snapshot(
            Collection("POOL", "Pool", onlineHost, offlineHost) with
            {
                ActiveSessionsCount = 99,
                DisconnectedSessionsCount = 99
            });
        var logonUtc = new DateTime(2026, 10, 25, 5, 0, 0, DateTimeKind.Utc);
        var results = Results(
            (onlineHost.Fqdn, true,
            [
                Session(10, WtsApi.StateActive, "active-user", "", logonUtc),
                Session(11, WtsApi.StateDisconnected, "disconnected-user", "CORP", logonUtc.AddMinutes(1))
            ]),
            (offlineHost.Fqdn, false, []));

        var snapshot = RdsBrokerService.ComposeSnapshot(structure, results, "DEFAULT");

        var collection = Assert.Single(snapshot.Collections);
        Assert.Equal((byte)3, collection.Hosts[0].State);
        Assert.Equal((byte)0, collection.Hosts[1].State);
        Assert.Equal(1, collection.ActiveSessionsCount);
        Assert.Equal(1, collection.DisconnectedSessionsCount);
        Assert.Equal(2, collection.TotalSessionsCount);
        Assert.Equal(1, collection.Hosts[0].ActiveSessionsCount);
        Assert.Equal(1, collection.Hosts[0].DisconnectedSessionsCount);
        Assert.Equal(0, collection.Hosts[1].TotalSessionsCount);

        Assert.Equal(2, snapshot.Sessions.Count);
        var active = Assert.Single(snapshot.Sessions, s => s.SessionId == 10);
        Assert.Equal("DEFAULT", active.UserDomain);
        Assert.Equal(onlineHost.Id, active.TargetId);
        Assert.Equal(onlineHost.Fqdn, active.HostFqdn);
        Assert.Equal(logonUtc.ToLocalTime(), active.CreateTime);
    }

    [Fact]
    public void ApplyHostSessions_ReplacesOnlyObservedHostAndPreservesOtherSessions()
    {
        var host = Host("rds01.corp.local", "RDS01");
        var other = Host("rds02.corp.local", "RDS02");
        var structure = Snapshot(Collection("POOL", "Pool", host, other));
        var now = DateTime.UtcNow;
        var ended = Session(11, WtsApi.StateActive, "ended", "CORP", now);
        var kept = Session(12, WtsApi.StateDisconnected, "kept", "CORP", now);
        var unaffected = Session(13, WtsApi.StateActive, "unaffected", "CORP", now);
        var existing = RdsBrokerService.ComposeSnapshot(structure, Results(
            (host.Fqdn, false, [ended, kept]), (other.Fqdn, true, [unaffected])), "CORP");
        int index = existing.Sessions.FindIndex(s => s.SessionId == kept.SessionId);
        existing.Sessions[index] = existing.Sessions[index] with { DatabaseName = "itilium.v8i" };

        var updated = RdsBrokerService.ApplyHostSessions(existing, host.Fqdn, [kept], "CORP");

        Assert.Equal(3, existing.Sessions.Count);
        Assert.Equal(2, updated.Sessions.Count);
        Assert.Equal("itilium.v8i", Assert.Single(updated.Sessions, s => s.SessionId == 12).DatabaseName);
        var collection = Assert.Single(updated.Collections);
        Assert.True(collection.Hosts[0].IsOnline);
        Assert.Equal(0, collection.Hosts[0].ActiveSessionsCount);
        Assert.Equal(1, collection.ActiveSessionsCount);
        Assert.Equal(1, collection.DisconnectedSessionsCount);
    }

    [Theory]
    [InlineData("""1cestart.exe "C:\Shared Catalog\itilium.v8i" """, "itilium.v8i")]
    [InlineData("1cestart.exe itilium.v8i", "itilium.v8i")]
    [InlineData("""1cv8c.exe ENTERPRISE /S"srv:1541\Sales Base" """, "Sales Base")]
    [InlineData("""1cv8c.exe ENTERPRISE /F "\\nas\catalog\Finance 2026" """, "Finance 2026")]
    [InlineData("""1cv8c.exe ENTERPRISE /IBName "Finance 2026" """, "Finance 2026")]
    [InlineData("""1cv8c.exe ENTERPRISE "/Ssrv:1541\Sales Base" """, "Sales Base")]
    [InlineData("""1cv8c.exe ENTERPRISE /IBConnectionString "Srvr=""server"";Ref=""Finance 2026"";" """, "Finance 2026")]
    [InlineData("""1cv8c.exe ENTERPRISE /WS "https://example.invalid/finance%20base?test=hidden" """, "finance base")]
    [InlineData("""1cv8c.exe ENTERPRISE /IBName="Named Base" """, "Named Base")]
    [InlineData("1cv8c.exe ENTERPRISE /DisableStartupMessages", "")]
    public void Extract1CDatabaseOrV8i_RecognizesLaunchArguments(string command, string expected) =>
        Assert.Equal(expected, RdsBrokerService.Extract1CDatabaseOrV8i(command));

    [Fact]
    public void ComposeSnapshot_BrokerSessionsBackfillOnlyFailedWtsAndRequireFreshExport()
    {
        const string hostName = "host.example.invalid";
        var host = Host(hostName, "HOST");
        var structure = Snapshot(Collection("POOL", "Pool", host));
        structure = new RdsBrokerService.RdsSnapshot
        {
            Collections = structure.Collections,
            BrokerSessions = new[]
            {
                new RdsBrokerService.BrokerSession(hostName.ToUpperInvariant(), "broker-user", "CORP", 5, "STATE_ACTIVE")
            }.ToLookup(session => session.Host, StringComparer.OrdinalIgnoreCase)
        };
        var failed = Results((hostName, false, []));
        var fallback = RdsBrokerService.ComposeSnapshot(structure, failed, "CORP", useBrokerSessions: true);
        var fallbackHost = Assert.Single(Assert.Single(fallback.Collections).Hosts);
        Assert.False(fallbackHost.IsOnline);
        Assert.Equal("broker", fallbackHost.SessionSource);
        Assert.Equal("broker", Assert.Single(fallback.Sessions).SessionSource);
        Assert.Equal(1, fallbackHost.ActiveSessionsCount);
        Assert.Empty(RdsBrokerService.ComposeSnapshot(structure, failed, "CORP").Sessions);

        var live = RdsBrokerService.ComposeSnapshot(structure, Results(
            (hostName, true, [Session(6, WtsApi.StateDisconnected, "live-user", "CORP", DateTime.UtcNow)])),
            "CORP", useBrokerSessions: true);
        Assert.Equal("live-user", Assert.Single(live.Sessions).UserName);
        Assert.Equal("wts", Assert.Single(live.Sessions).SessionSource);
    }

    [Fact]
    public void RetainProcessMetadata_KeepsOnlyRecentDatabaseForSameSessionAndUser()
    {
        var now = DateTime.UtcNow;
        var session = new RdsSessionDto { Id = Guid.NewGuid(), UserName = "user", CreateTime = now.AddHours(-1) };
        var known = session with { DatabaseName = "Revision.v8i", DatabaseObservedUtc = now.AddMinutes(-5) };

        var partial = RdsBrokerService.RetainProcessMetadata(
            [session, session with { UserName = "other-user" }, session with { Id = Guid.NewGuid() }],
            [known], now);

        Assert.Equal("Revision.v8i", partial[0].DatabaseName);
        Assert.Empty(partial[1].DatabaseName);
        Assert.Empty(partial[2].DatabaseName);
        Assert.Empty(Assert.Single(RdsBrokerService.RetainProcessMetadata([session], [known], now.AddMinutes(11))).DatabaseName);
    }

    // A short host outage keeps the last good session list (the caller limits it to HostSessionsCarryOver),
    // but the host itself is shown as unavailable
    [Fact]
    public void ComposeSnapshot_OfflineResult_KeepsCarriedOverSessionsAndMarksHostOffline()
    {
        var host = Host("offline01.corp.local", "OFFLINE01");
        var structure = Snapshot(Collection("POOL", "Pool", host));
        var results = Results(
            (host.Fqdn, false,
            [
                Session(20, WtsApi.StateActive, "stale-user", "CORP", new DateTime(2026, 10, 25, 5, 0, 0, DateTimeKind.Utc))
            ]));

        var snapshot = RdsBrokerService.ComposeSnapshot(structure, results, "CORP");

        Assert.Equal("stale-user", Assert.Single(snapshot.Sessions).UserName);
        var resultHost = Assert.Single(Assert.Single(snapshot.Collections).Hosts);
        Assert.Equal(0, resultHost.State);
        Assert.Equal(1, resultHost.ActiveSessionsCount);
    }

    [Fact]
    public void ComposeSnapshot_HostInTwoCollections_AssignsSessionsOnlyToFirst()
    {
        var firstHost = Host("shared01.corp.local", "SHARED01");
        var secondHost = Host("SHARED01.CORP.LOCAL", "SHARED01");
        var structure = Snapshot(
            Collection("FIRST", "First", firstHost),
            Collection("SECOND", "Second", secondHost));
        var results = Results(
            (firstHost.Fqdn, true,
            [
                Session(30, WtsApi.StateActive, "shared-user", "CORP", new DateTime(2026, 10, 25, 5, 0, 0, DateTimeKind.Utc))
            ]));

        var snapshot = RdsBrokerService.ComposeSnapshot(structure, results, "CORP");

        var session = Assert.Single(snapshot.Sessions);
        Assert.Equal("FIRST", session.PoolAlias);
        Assert.Equal(firstHost.Id, session.TargetId);
        Assert.Equal(1, snapshot.Collections[0].ActiveSessionsCount);
        Assert.Equal(0, snapshot.Collections[1].TotalSessionsCount);
        Assert.Equal((byte)3, snapshot.Collections[0].Hosts[0].State);
        Assert.Equal((byte)3, snapshot.Collections[1].Hosts[0].State);
    }

    [Fact]
    public void ComposeSnapshot_SameInputs_ProduceStableSessionIds()
    {
        var host = Host("stable01.corp.local", "STABLE01");
        var structure = Snapshot(Collection("POOL", "Pool", host));
        var results = Results(
            (host.Fqdn, true,
            [
                Session(40, WtsApi.StateActive, "stable-user", "CORP", new DateTime(2026, 10, 25, 5, 0, 0, DateTimeKind.Utc))
            ]));

        var first = RdsBrokerService.ComposeSnapshot(structure, results, "CORP");
        var second = RdsBrokerService.ComposeSnapshot(structure, results, "CORP");

        Assert.Equal(Assert.Single(first.Sessions).Id, Assert.Single(second.Sessions).Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public void FromFileTime_InvalidValue_ReturnsNull(long fileTime)
    {
        Assert.Null(WtsApi.FromFileTime(fileTime));
    }

    [Fact]
    public void FromFileTime_ValidValue_ReturnsUtcDateTime()
    {
        var expected = new DateTime(2026, 10, 25, 5, 30, 0, DateTimeKind.Utc);

        var actual = WtsApi.FromFileTime(expected.ToFileTimeUtc());

        Assert.Equal(expected, actual);
        Assert.Equal(DateTimeKind.Utc, actual?.Kind);
    }

    [Fact]
    public void StableGuidAndStableId_AreDeterministicCaseInsensitiveAndKeySpecific()
    {
        Guid guid = RdsBrokerService.StableGuid("host|srv01.corp.local");
        int id = RdsBrokerService.StableId("pool|alpha");

        Assert.NotEqual(Guid.Empty, guid);
        Assert.NotEqual(0, id);
        Assert.Equal(guid, RdsBrokerService.StableGuid("HOST|SRV01.CORP.LOCAL"));
        Assert.Equal(guid, RdsBrokerService.StableGuid("host|srv01.corp.local"));
        Assert.NotEqual(guid, RdsBrokerService.StableGuid("host|srv02.corp.local"));
        Assert.Equal(id, RdsBrokerService.StableId("POOL|ALPHA"));
        Assert.Equal(id, RdsBrokerService.StableId("pool|alpha"));
        Assert.NotEqual(id, RdsBrokerService.StableId("pool|beta"));
    }

    private static SessionHostDto Host(string fqdn, string name) => new()
    {
        Id = RdsBrokerService.StableGuid($"host|{fqdn}"),
        Fqdn = fqdn,
        Name = name,
        Netbios = name,
        ActiveSessionsCount = 50,
        DisconnectedSessionsCount = 50
    };

    private static RdsCollectionDto Collection(string alias, string displayName, params SessionHostDto[] hosts) => new()
    {
        Id = RdsBrokerService.StableId($"pool|{alias}"),
        Alias = alias,
        DisplayName = displayName,
        Hosts = [.. hosts]
    };

    private static RdsBrokerService.RdsSnapshot Snapshot(params RdsCollectionDto[] collections) => new()
    {
        Collections = [.. collections]
    };

    private static WtsSessionInfo Session(
        int sessionId,
        byte state,
        string userName,
        string domain,
        DateTime logonUtc) => new(
            sessionId,
            state,
            userName,
            domain,
            "CLIENT01",
            "10.0.0.10",
            logonUtc,
            state == WtsApi.StateDisconnected ? logonUtc.AddMinutes(5) : null);

    private static Dictionary<string, RdsBrokerService.HostSessionsResult> Results(
        params (string Host, bool Online, WtsSessionInfo[] Sessions)[] items) =>
        items.ToDictionary(
            item => item.Host,
            item => new RdsBrokerService.HostSessionsResult(item.Online, item.Sessions),
            StringComparer.OrdinalIgnoreCase);
}
