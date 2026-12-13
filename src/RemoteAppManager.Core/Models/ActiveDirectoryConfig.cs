namespace RemoteAppManager.Core.Models;

public sealed class ActiveDirectoryConfig
{
    public string Domain { get; set; } = "example.int";
    public string LdapServer { get; set; } = "";
    public string ServiceUsername { get; set; } = "";
    public string ServicePassword { get; set; } = "";
    public List<string> AllowedAdminGroups { get; set; } = [];
    public List<string> AllowedGroups { get; set; } = [];

    public IReadOnlyList<string> EffectiveAllowedGroups =>
        AllowedGroups.Count > 0 ? AllowedGroups : AllowedAdminGroups;

    public string QualifiedUsername =>
        !string.IsNullOrEmpty(ServiceUsername) && !ServiceUsername.Contains('\\') && !string.IsNullOrEmpty(Domain)
            ? $"{Domain}\\{ServiceUsername}"
            : ServiceUsername;
}
