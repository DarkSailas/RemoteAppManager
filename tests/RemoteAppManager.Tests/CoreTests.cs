using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Models;
using RemoteAppManager.Core.Services;
using Xunit;

namespace RemoteAppManager.Tests;

public class CoreTests
{
    [Fact]
    public void CacheCleaner_GuidRegex_MatchesValid1CGuidFolder()
    {
        string pattern = @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$";
        var regex = new Regex(pattern);

        Assert.Matches(pattern, "a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d");
        Assert.Matches(pattern, "00000000-0000-0000-0000-000000000000");
        Assert.DoesNotMatch(pattern, "1cv8.pfl");
        Assert.DoesNotMatch(pattern, "ibases.v8i");
        Assert.DoesNotMatch(pattern, "some_other_folder");
    }

    [Fact]
    public async Task ActiveDirectoryService_ResolvesWellKnownSids()
    {
        var config = Options.Create(new ActiveDirectoryConfig());
        var service = new ActiveDirectoryAuthService(config, NullLogger<ActiveDirectoryAuthService>.Instance);

        string sddl = "O:WDG:WDD:ARP(A;CIOI;CCLCSWLORCGR;;;S-1-5-32-544)(A;CIOI;CCLCSWLORCGR;;;S-1-5-32-545)";
        var names = await service.ResolveSddlToGroupNamesAsync(sddl);

        Assert.Contains("BUILTIN\\Administrators", names);
        Assert.Contains("BUILTIN\\Users", names);
    }

    [Fact]
    public void ActiveDirectoryConfig_EffectiveAllowedGroups_ResolvesCorrectly()
    {
        var configWithBoth = new ActiveDirectoryConfig
        {
            AllowedAdminGroups = ["Domain Admins"],
            AllowedGroups = ["it_infra", "rdp_access_to_terminal_ferm"]
        };
        // AllowedGroups takes precedence if defined
        Assert.Equal(2, configWithBoth.EffectiveAllowedGroups.Count);
        Assert.Contains("it_infra", configWithBoth.EffectiveAllowedGroups);

        var configAdminOnly = new ActiveDirectoryConfig
        {
            AllowedAdminGroups = ["Domain Admins", "Enterprise Admins"]
        };
        Assert.Equal(2, configAdminOnly.EffectiveAllowedGroups.Count);
        Assert.Contains("Domain Admins", configAdminOnly.EffectiveAllowedGroups);
    }

    [Fact]
    public async Task AuditLogService_WritesAndReadsEntries()
    {
        string testLogPath = Path.Combine(Path.GetTempPath(), $"audit_test_{Guid.NewGuid():N}.jsonl");
        var config = Options.Create(new AuditLogConfig { LogFilePath = testLogPath });
        var audit = new AuditLogService(config, NullLogger<AuditLogService>.Instance);

        try
        {
            await audit.LogActionAsync("TestLogoff", "lab-s-ts01", "admin", true, "Test ok");
            var logs = await audit.GetRecentLogsAsync(10);

            Assert.Single(logs);
            Assert.Equal("TestLogoff", logs[0].Action);
            Assert.Equal("lab-s-ts01", logs[0].Target);
            Assert.True(logs[0].Success);
        }
        finally
        {
            if (File.Exists(testLogPath))
            {
                File.Delete(testLogPath);
            }
        }
    }

    [Fact]
    public void RemoteAppSearch_FiltersByCommandLineArguments()
    {
        var sampleApps = new List<RemoteAppDto>
        {
            new()
            {
                DisplayName = "1C:demopay (Банк)",
                Alias = "1c_demopay",
                ReqdCmdLine = @"ENTERPRISE /RunShortcut \\example.int\CommonBases\demopay.v8i /IBName ""demopay""",
                PoolAlias = "1c PROD",
                PoolDisplayName = "1C Бухгалтерия Продакшн"
            },
            new()
            {
                DisplayName = "1C:ЗУП (Зарплата и кадры)",
                Alias = "1c_zup",
                ReqdCmdLine = @"ENTERPRISE /RunShortcut \\example.int\CommonBases\ZUP_PROD.v8i /IBName ""ZUP""",
                PoolAlias = "ЗУП/УПП",
                PoolDisplayName = "Зарплата и кадры"
            },
            new()
            {
                DisplayName = "Total Commander",
                Alias = "totalcmd",
                ReqdCmdLine = "",
                PoolAlias = "DEV/Test",
                PoolDisplayName = "Разработка и Тест"
            }
        };

        // Query by substring in command line: demopay
        string query1 = "demopay";
        var results1 = sampleApps.Where(a =>
            a.DisplayName.Contains(query1, StringComparison.OrdinalIgnoreCase) ||
            a.ReqdCmdLine.Contains(query1, StringComparison.OrdinalIgnoreCase)
        ).ToList();

        Assert.Single(results1);
        Assert.Equal("1c_demopay", results1[0].Alias);

        // Query by UNC path in command line: CommonBases
        string query2 = "CommonBases";
        var results2 = sampleApps.Where(a =>
            a.DisplayName.Contains(query2, StringComparison.OrdinalIgnoreCase) ||
            a.ReqdCmdLine.Contains(query2, StringComparison.OrdinalIgnoreCase)
        ).ToList();

        Assert.Equal(2, results2.Count);

        // Query by 1C switch: /IBName "demopay"
        string query3 = "/IBName \"demopay\"";
        var results3 = sampleApps.Where(a =>
            a.DisplayName.Contains(query3, StringComparison.OrdinalIgnoreCase) ||
            a.ReqdCmdLine.Contains(query3, StringComparison.OrdinalIgnoreCase)
        ).ToList();

        Assert.Single(results3);
        Assert.Equal("1c_demopay", results3[0].Alias);
    }

    [Fact]
    public void RdsBrokerConfig_DiscoveryMode_DefaultsToBroker()
    {
        var config = new RdsBrokerConfig();
        Assert.Equal(RdsDiscoveryMode.Broker, config.DiscoveryMode);
        Assert.Equal("lab-s-ts-habroker.example.int", config.BrokerFqdn);
        Assert.Equal("lab-s-ts-habroker.example.int", config.BrokerHost);
        Assert.Equal(0, config.StructureRefreshSeconds);
        Assert.Equal("lab-s-ts-habroker.example.int • example.int", config.GetDisplayTarget());
        Assert.Equal("example.int", config.Domain);
        Assert.Empty(config.StandaloneHosts);
    }

    [Fact]
    public void RdsBrokerConfig_GetDisplayTarget_FormatsCorrectlyForModes()
    {
        var brokerCfg = new RdsBrokerConfig
        {
            DiscoveryMode = RdsDiscoveryMode.Broker,
            BrokerFqdn = "lab-s-ts-brok01.example.int",
            BrokerHost = "192.0.2.54",
            Domain = "example.int"
        };
        Assert.Equal("lab-s-ts-brok01.example.int (192.0.2.54) • example.int", brokerCfg.GetDisplayTarget());

        var domainCfg = new RdsBrokerConfig
        {
            DiscoveryMode = RdsDiscoveryMode.Domain,
            Domain = "example.int"
        };
        Assert.Equal("Домен example.int (AD Discovery)", domainCfg.GetDisplayTarget());

        var standaloneCfg = new RdsBrokerConfig
        {
            DiscoveryMode = RdsDiscoveryMode.Standalone,
            Domain = "example.int",
            StandaloneHosts = ["ts01.example.int", "ts02.example.int"]
        };
        Assert.Equal("Отдельные серверы (2) • example.int", standaloneCfg.GetDisplayTarget());
    }

    [Fact]
    public void RdsBrokerConfig_GetEffectiveTargetHosts_ResolvesCorrectly()
    {
        var brokerCfg = new RdsBrokerConfig
        {
            DiscoveryMode = RdsDiscoveryMode.Broker,
            BrokerFqdn = "lab-s-ts-brok01.example.int",
            StandaloneHosts = ["ts01.example.int"]
        };
        var brokerTargets = brokerCfg.GetEffectiveTargetHosts();
        Assert.Single(brokerTargets);
        Assert.Equal("lab-s-ts-brok01.example.int", brokerTargets[0]);

        var standaloneCfg = new RdsBrokerConfig
        {
            DiscoveryMode = RdsDiscoveryMode.Standalone,
            StandaloneHosts = ["ts01.example.int", "ts02.example.int"]
        };
        var standaloneTargets = standaloneCfg.GetEffectiveTargetHosts();
        Assert.Equal(2, standaloneTargets.Count);
        Assert.Contains("ts01.example.int", standaloneTargets);
        Assert.Contains("ts02.example.int", standaloneTargets);
    }

    [Fact]
    public void RestartHostRequest_InitializesProperties()
    {
        var req = new RestartHostRequest
        {
            TargetHost = "lab-s-ts25.example.int",
            Password = "secretPassword123!",
            Reason = "Planned maintenance"
        };

        Assert.Equal("lab-s-ts25.example.int", req.TargetHost);
        Assert.Equal("secretPassword123!", req.Password);
        Assert.Equal("Planned maintenance", req.Reason);
    }

    [Fact]
    public async Task SessionManagerService_RestartHost_RejectsInvalidHost()
    {
        string testLogPath = Path.Combine(Path.GetTempPath(), $"audit_restart_test_{Guid.NewGuid():N}.jsonl");
        var auditConfig = Options.Create(new AuditLogConfig { LogFilePath = testLogPath });
        var audit = new AuditLogService(auditConfig, NullLogger<AuditLogService>.Instance);
        var brokerConfig = Options.Create(new RdsBrokerConfig());
        var adService = new ActiveDirectoryAuthService(Options.Create(new ActiveDirectoryConfig()), NullLogger<ActiveDirectoryAuthService>.Instance);
        var broker = new RdsBrokerService(brokerConfig, adService, NullLogger<RdsBrokerService>.Instance);
        var service = new SessionManagerService(brokerConfig, audit, broker, NullLogger<SessionManagerService>.Instance);

        try
        {
            var result = await service.RestartHostAsync("", "test-admin");
            Assert.False(result.Success);
            Assert.Contains("Некорректное имя хоста", result.Message);
        }
        finally
        {
            if (File.Exists(testLogPath))
            {
                File.Delete(testLogPath);
            }
        }
    }
}

