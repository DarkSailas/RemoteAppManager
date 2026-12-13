using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteAppManager.Core.Helpers;

public static class NetworkShareHelper
{
    private static readonly ConcurrentDictionary<string, bool> ConnectedShares = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    private const int RESOURCETYPE_DISK = 0x00000001;
    private const int CONNECT_TEMPORARY = 0x00000004;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetAddConnection2(
        ref NETRESOURCE lpNetResource,
        string? lpPassword,
        string? lpUsername,
        int dwFlags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetCancelConnection2(
        string lpName,
        int dwFlags,
        bool fForce);

    public static void EnsureShareConnected(string uncRoot, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(uncRoot) || ConnectedShares.ContainsKey(uncRoot))
        {
            return;
        }

        string cleanRoot = uncRoot.TrimEnd('\\');

        var nr = new NETRESOURCE
        {
            dwType = RESOURCETYPE_DISK,
            lpRemoteName = cleanRoot
        };

        int ret = WNetAddConnection2(ref nr, password, username, CONNECT_TEMPORARY);
        if (ret == 0)
        {
            ConnectedShares[cleanRoot] = true;
            return;
        }

        // If credential conflict (1219), disconnect existing unauthenticated session and retry
        if (ret == 1219)
        {
            DisconnectShare(cleanRoot);
            ret = WNetAddConnection2(ref nr, password, username, CONNECT_TEMPORARY);
            if (ret == 0)
            {
                ConnectedShares[cleanRoot] = true;
                return;
            }
        }

        // No "net use" fallback: it would put the password on a command line visible in the process list.
        // The following file operation fails with an access error that names the share.
    }

    private static void DisconnectShare(string path)
    {
        try
        {
            WNetCancelConnection2(path, 0, true);
        }
        catch { }

        RunNetUseCommand($"/c net use \"{path}\" /delete /y");
    }

    private static int RunNetUseCommand(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = args,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
            return proc?.ExitCode ?? -1;
        }
        catch
        {
            return -1;
        }
    }
}
