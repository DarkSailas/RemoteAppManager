using System.Collections.Concurrent;
using System.DirectoryServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

public sealed partial class ActiveDirectoryAuthService : IActiveDirectoryAuthService
{
    private readonly ILogger<ActiveDirectoryAuthService> _logger;
    private readonly ActiveDirectoryConfig _config;
    private readonly ConcurrentDictionary<string, string> _sidNameCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"S-1-5-[0-9-]+", RegexOptions.Compiled)]
    private static partial Regex SidRegex();

    public ActiveDirectoryAuthService(
        IOptions<ActiveDirectoryConfig> config,
        ILogger<ActiveDirectoryAuthService> logger)
    {
        _logger = logger;
        _config = config.Value;

        // Seed well-known SIDs
        _sidNameCache["S-1-5-32-544"] = "BUILTIN\\Administrators";
        _sidNameCache["S-1-5-32-545"] = "BUILTIN\\Users";
        _sidNameCache["S-1-1-0"] = "Everyone";
        _sidNameCache["S-1-5-11"] = "Authenticated Users";
    }

    public async Task<AuthUserDto?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        string cleanUser = username.Trim();
        string cleanDomain = _config.Domain;

        if (cleanUser.Contains('\\'))
        {
            var parts = cleanUser.Split('\\', 2);
            cleanDomain = parts[0];
            cleanUser = parts[1];
        }
        else if (cleanUser.Contains('@'))
        {
            var parts = cleanUser.Split('@', 2);
            cleanUser = parts[0];
            cleanDomain = parts[1];
        }

        // The bind target must never come from the login form: a foreign domain would let
        // an attacker-controlled directory vouch for the account
        if (!InputValidation.IsValidUserName(cleanUser) || !InputValidation.IsTrustedDomain(cleanDomain, _config.Domain))
        {
            _logger.LogWarning("Login rejected: account name or domain is not acceptable");
            return null;
        }

        return await Task.Run(() =>
        {
            try
            {
                string ldapPath = !string.IsNullOrEmpty(_config.LdapServer)
                    ? $"LDAP://{_config.LdapServer}"
                    : (!string.IsNullOrEmpty(_config.Domain) ? $"LDAP://{_config.Domain}" : "");

                string authUser = $"{cleanDomain}\\{cleanUser}";

                using var entry = new DirectoryEntry(
                    ldapPath,
                    authUser,
                    password,
                    AuthenticationTypes.Secure);

                // Force bind
                _ = entry.NativeObject;

                using var searcher = new DirectorySearcher(entry)
                {
                    Filter = $"(&(objectClass=user)(sAMAccountName={InputValidation.EscapeLdapFilterValue(cleanUser)}))"
                };
                searcher.PropertiesToLoad.Add("displayName");
                searcher.PropertiesToLoad.Add("memberOf");
                searcher.PropertiesToLoad.Add("distinguishedName");
                searcher.PropertiesToLoad.Add("mail");

                var result = searcher.FindOne();
                string displayName = cleanUser;
                var userGroups = new List<string>();

                if (result != null)
                {
                    if (result.Properties.Contains("displayName") && result.Properties["displayName"].Count > 0)
                    {
                        displayName = result.Properties["displayName"][0]?.ToString() ?? cleanUser;
                    }

                    if (result.Properties.Contains("memberOf"))
                    {
                        foreach (var groupDn in result.Properties["memberOf"])
                        {
                            string dnStr = groupDn?.ToString() ?? "";
                            string groupName = ExtractCn(dnStr);
                            if (!string.IsNullOrEmpty(groupName))
                            {
                                userGroups.Add(groupName);
                            }
                        }
                    }

                    // memberOf lists direct membership only; groups nested into an allowed group are resolved here
                    string userDn = result.Properties.Contains("distinguishedName") && result.Properties["distinguishedName"].Count > 0
                        ? result.Properties["distinguishedName"][0]?.ToString() ?? ""
                        : "";
                    if (!string.IsNullOrEmpty(userDn))
                    {
                        try
                        {
                            AddNestedGroups(entry, userDn, userGroups);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Nested group lookup failed for user {User}; only direct membership is checked", cleanUser);
                        }
                    }
                }

                // Check AD group authorization
                bool isAdmin = false;
                var effectiveGroups = _config.EffectiveAllowedGroups;
                if (effectiveGroups.Count == 0)
                {
                    isAdmin = true; // No restrictions configured
                }
                else
                {
                    foreach (var allowed in effectiveGroups)
                    {
                        string normAllowed = allowed.Contains('\\') ? allowed.Split('\\', 2)[1].Trim() : allowed.Trim();
                        if (userGroups.Any(g =>
                                string.Equals(g, normAllowed, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(g, allowed, StringComparison.OrdinalIgnoreCase) ||
                                g.EndsWith($"\\{normAllowed}", StringComparison.OrdinalIgnoreCase)))
                        {
                            isAdmin = true;
                            break;
                        }
                    }
                }

                _logger.LogInformation("AD User {User} authenticated. DisplayName: {Name}, IsAdmin: {IsAdmin}, Groups: {Count}",
                    authUser, displayName, isAdmin, userGroups.Count);

                return new AuthUserDto
                {
                    Username = authUser,
                    DisplayName = displayName,
                    IsAdmin = isAdmin,
                    Roles = userGroups,
                    Token = Guid.NewGuid().ToString("N")
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AD Authentication failed for user {User}", cleanUser);

                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ResolveSddlToGroupNamesAsync(string sddl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            return [];
        }

        var matches = SidRegex().Matches(sddl);
        if (matches.Count == 0)
        {
            return [];
        }

        var distinctSids = matches.Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var resolvedNames = new List<string>();

        await Task.Run(() =>
        {
            foreach (var sid in distinctSids)
            {
                if (_sidNameCache.TryGetValue(sid, out var cachedName))
                {
                    resolvedNames.Add(cachedName);
                    continue;
                }

                try
                {
                    var securityId = new SecurityIdentifier(sid);
                    var account = (NTAccount)securityId.Translate(typeof(NTAccount));
                    string name = account.Value;
                    _sidNameCache[sid] = name;
                    resolvedNames.Add(name);
                }
                catch
                {
                    // If translation fails (e.g. cross-forest or deleted), try LDAP search or keep SID
                    string fallback = LookupSidViaLdap(sid);
                    _sidNameCache[sid] = fallback;
                    resolvedNames.Add(fallback);
                }
            }
        }, ct).ConfigureAwait(false);

        return resolvedNames;
    }

    private string LookupSidViaLdap(string sidStr)
    {
        try
        {
            string ldapPath = !string.IsNullOrEmpty(_config.LdapServer)
                ? $"LDAP://{_config.LdapServer}"
                : (!string.IsNullOrEmpty(_config.Domain) ? $"LDAP://{_config.Domain}" : "");

            using var root = new DirectoryEntry(ldapPath, _config.QualifiedUsername, _config.ServicePassword);
            using var searcher = new DirectorySearcher(root)
            {
                Filter = $"(objectsid={InputValidation.EscapeLdapFilterValue(sidStr)})"
            };
            searcher.PropertiesToLoad.Add("sAMAccountName");
            var res = searcher.FindOne();
            if (res != null && res.Properties.Contains("sAMAccountName") && res.Properties["sAMAccountName"].Count > 0)
            {
                string sam = res.Properties["sAMAccountName"][0]?.ToString() ?? sidStr;
                return $"{_config.Domain}\\{sam}";
            }
        }
        catch
        {
            // Ignore LDAP lookup errors
        }

        return sidStr;
    }

    // LDAP_MATCHING_RULE_IN_CHAIN: the domain controller walks the membership chain itself
    private static void AddNestedGroups(DirectoryEntry root, string userDn, List<string> groups)
    {
        using var searcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectCategory=group)(member:1.2.840.113556.1.4.1941:={InputValidation.EscapeLdapFilterValue(userDn)}))",
            PageSize = 500
        };
        searcher.PropertiesToLoad.Add("cn");

        using var found = searcher.FindAll();
        foreach (SearchResult group in found)
        {
            if (!group.Properties.Contains("cn") || group.Properties["cn"].Count == 0)
            {
                continue;
            }

            string name = group.Properties["cn"][0]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(name) && !groups.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                groups.Add(name);
            }
        }
    }

    private static string ExtractCn(string dn)
    {
        var match = Regex.Match(dn, @"CN=([^,]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : dn;
    }
}
