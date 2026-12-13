using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;
using Xunit;

namespace RemoteAppManager.Tests;

public class InputValidationTests
{
    [Theory]
    [InlineData("lab-s-ts-01")]
    [InlineData("lab-s-ts-01.example.int")]
    [InlineData("192.0.2.54")]
    [InlineData("a")]
    public void IsValidHostName_AcceptsHostNamesAndAddresses(string host)
    {
        Assert.True(InputValidation.IsValidHostName(host));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host name")]
    [InlineData("host\\C$")]
    [InlineData("host/share")]
    [InlineData("host..evil")]
    [InlineData("-host")]
    [InlineData("host;calc")]
    [InlineData("host'")]
    [InlineData("host\n")]
    public void IsValidHostName_RejectsPathAndCommandCharacters(string? host)
    {
        Assert.False(InputValidation.IsValidHostName(host));
    }

    [Theory]
    [InlineData("ivanov")]
    [InlineData("EXAMPLE\\ivanov")]
    [InlineData("i.ivanov_2")]
    [InlineData("svc-1c$")]
    [InlineData("Иванов")]
    public void IsValidUserName_AcceptsAccountNames(string userName)
    {
        Assert.True(InputValidation.IsValidUserName(userName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("EXAMPLE\\..")]
    [InlineData("..\\Administrator")]
    [InlineData("user/../admin")]
    [InlineData("a\\b\\c")]
    [InlineData("user name")]
    [InlineData("user';--")]
    [InlineData("user)(cn=*")]
    [InlineData("ivanov\n")]
    public void IsValidUserName_RejectsTraversalAndInjection(string? userName)
    {
        Assert.False(InputValidation.IsValidUserName(userName));
    }

    [Theory]
    [InlineData("corp.local", true)]
    [InlineData("CORP.LOCAL", true)]
    [InlineData("corp", true)]
    [InlineData("evil.example", false)]
    [InlineData("corp.local.evil.example", false)]
    [InlineData("10.0.0.66", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTrustedDomain_AcceptsOnlyConfiguredDomain(string? domain, bool expected)
    {
        Assert.Equal(expected, InputValidation.IsTrustedDomain(domain, "corp.local"));
    }

    [Fact]
    public void EscapeLdapFilterValue_EscapesRfc4515Characters()
    {
        Assert.Equal(@"a\2a\28b\29\5cc\00", InputValidation.EscapeLdapFilterValue("a*(b)\\c\0"));
        Assert.Equal("ivanov", InputValidation.EscapeLdapFilterValue("ivanov"));
    }

    [Fact]
    public void BuildKnownHosts_CollectsBrokerFarmAndSessionHosts()
    {
        var config = new RdsBrokerConfig
        {
            BrokerHost = "10.0.0.1",
            BrokerFqdn = "broker.corp.local",
            StandaloneHosts = ["standalone01.corp.local"]
        };
        var collections = new[]
        {
            new RdsCollectionDto
            {
                Hosts = [new SessionHostDto { Name = "TS01", Fqdn = "ts01.corp.local", Netbios = "TS01" }]
            }
        };
        var sessions = new[] { new RdsSessionDto { HostFqdn = "ts02.corp.local" } };

        var known = InputValidation.BuildKnownHosts(config, collections, sessions);

        Assert.Contains("10.0.0.1", known);
        Assert.Contains("BROKER.corp.local", known);
        Assert.Contains("broker", known);
        Assert.Contains("standalone01", known);
        Assert.Contains("ts01.corp.local", known);
        Assert.Contains("ts02", known);
        Assert.DoesNotContain("10", known);
        Assert.DoesNotContain("evil.corp.local", known);
    }
}
