using System.Text;
using System.Text.RegularExpressions;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Helpers;

public static partial class InputValidation
{
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9\-\.]{0,251}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostNameRegex();

    // Optional DOMAIN\ prefix, then a sAMAccountName without path, quote or LDAP special characters
    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9\-\.]{0,62}\\)?[\p{L}\p{N}_\-\.\$]{1,104}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserNameRegex();

    public static bool IsValidHostName(string? host) =>
        !string.IsNullOrWhiteSpace(host) && !host.Contains("..", StringComparison.Ordinal) && HostNameRegex().IsMatch(host);

    // Accepts only the configured domain, written as FQDN or as its NetBIOS-style first label
    public static bool IsTrustedDomain(string? domain, string? configuredDomain)
    {
        if (string.IsNullOrWhiteSpace(configuredDomain))
        {
            return string.IsNullOrWhiteSpace(domain);
        }

        if (string.IsNullOrWhiteSpace(domain))
        {
            return false;
        }

        string candidate = domain.Trim();
        return candidate.Equals(configuredDomain, StringComparison.OrdinalIgnoreCase) ||
               candidate.Equals(configuredDomain.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidUserName(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || !UserNameRegex().IsMatch(userName))
        {
            return false;
        }

        string account = userName[(userName.IndexOf('\\') + 1)..];
        return account.Trim('.').Length > 0;
    }

    /// <summary>
    /// Собирает имена хостов, к которым сервису разрешено подключаться под служебной учётной записью:
    /// брокер, StandaloneHosts и хосты из актуального снимка фермы.
    /// </summary>
    public static HashSet<string> BuildKnownHosts(
        RdsBrokerConfig config,
        IEnumerable<RdsCollectionDto> collections,
        IEnumerable<RdsSessionDto> sessions)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string trimmed = value.Trim();
            known.Add(trimmed);

            // Short NetBIOS form of an FQDN (not for IP addresses)
            int dot = trimmed.IndexOf('.');
            if (dot > 0 && !System.Net.IPAddress.TryParse(trimmed, out _))
            {
                known.Add(trimmed[..dot]);
            }
        }

        Add(config.BrokerHost);
        Add(config.BrokerFqdn);
        foreach (var host in config.StandaloneHosts) Add(host);

        foreach (var collection in collections)
        {
            foreach (var host in collection.Hosts)
            {
                Add(host.Name);
                Add(host.Fqdn);
                Add(host.Netbios);
            }
        }

        foreach (var session in sessions) Add(session.HostFqdn);

        return known;
    }

    /// <summary>Экранирует значение для LDAP-фильтра по RFC 4515.</summary>
    public static string EscapeLdapFilterValue(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\5c"); break;
                case '*': sb.Append(@"\2a"); break;
                case '(': sb.Append(@"\28"); break;
                case ')': sb.Append(@"\29"); break;
                case '\0': sb.Append(@"\00"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
