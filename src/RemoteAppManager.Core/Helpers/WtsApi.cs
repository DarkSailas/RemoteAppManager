using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Helpers;

/// <summary>Сеанс, прочитанный напрямую с сервера RDSH через WTS API.</summary>
public sealed record WtsSessionInfo(
    int SessionId,
    byte State,
    string UserName,
    string Domain,
    string ClientName,
    string ClientIp,
    DateTime? LogonTimeUtc,
    DateTime? DisconnectTimeUtc);

/// <summary>
/// Чтение и завершение сеансов на удалённом сервере через wtsapi32 (RPC к службе TermService).
/// Вызывающий код сам выполняет вызовы под нужной учётной записью, см. <see cref="RemoteCredentials"/>.
/// </summary>
public static partial class WtsApi
{
    // WTS_CONNECTSTATE_CLASS
    public const byte StateActive = 0;
    public const byte StateDisconnected = 4;
    private const byte StateListen = 6;

    // WTS_INFO_CLASS
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;
    private const int WtsClientName = 10;
    private const int WtsClientAddress = 14;
    private const int WtsSessionInfo = 24;

    // WTSINFOW: 8 DWORD, WinStationName[32], Domain[17], UserName[21], затем LARGE_INTEGER с выравниванием до 8.
    private const int WtsInfoDomainOffset = 96;
    private const int WtsInfoDomainCapacity = 17;
    private const int WtsInfoUserOffset = 130;
    private const int WtsInfoUserCapacity = 21;
    private const int WtsInfoConnectTimeOffset = 176;
    private const int WtsInfoDisconnectTimeOffset = 184;
    private const int WtsInfoLogonTimeOffset = 200;
    private const int WtsInfoSize = 216;

    private const int AfInet = 2;
    private const int ErrorFileNotFound = 2;
    private const int ErrorCtxWinstationNotFound = 7022;

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSOpenServerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr WTSOpenServer(string serverName);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSCloseServer(IntPtr server);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSLogoffSession(IntPtr server, int sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);

    /// <summary>Пользовательские сеансы сервера (без служебного сеанса 0, прослушивателей и сеансов без пользователя).</summary>
    public static List<WtsSessionInfo> EnumerateSessions(string host)
    {
        IntPtr server = OpenServer(host);
        try
        {
            if (!WTSEnumerateSessions(server, 0, 1, out IntPtr buffer, out int count))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"WTSEnumerateSessions на {host}");
            }

            var raw = new List<(int Id, byte State)>(count);
            try
            {
                int size = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                    raw.Add((info.SessionId, (byte)info.State));
                }
            }
            finally
            {
                WTSFreeMemory(buffer);
            }

            var sessions = new List<WtsSessionInfo>();
            foreach (var (id, state) in raw)
            {
                if (id == 0 || state == StateListen) continue;

                var (userName, domain, logon, disconnect) = QueryInfo(server, id);
                // A session can end after enumeration. Some servers also omit the name from WTSINFOW.
                bool missingUser = string.IsNullOrWhiteSpace(userName);
                string user = missingUser ? QueryString(server, id, WtsUserName) : userName!;
                if (string.IsNullOrWhiteSpace(user)) continue;
                sessions.Add(new WtsSessionInfo(
                    id,
                    state,
                    user,
                    domain is null || (missingUser && domain.Length == 0) ? QueryString(server, id, WtsDomainName) : domain,
                    QueryString(server, id, WtsClientName),
                    QueryClientIp(server, id),
                    logon,
                    state == StateDisconnected ? disconnect : null));
            }

            return sessions;
        }
        finally
        {
            WTSCloseServer(server);
        }
    }

    /// <summary>Отправляет сеансу команду выхода. Не ждёт закрытия программ пользователя.</summary>
    /// <returns>false, если сеанса на сервере уже нет.</returns>
    public static bool LogoffSession(string host, int sessionId)
    {
        IntPtr server = OpenServer(host);
        try
        {
            if (WTSLogoffSession(server, sessionId, false))
            {
                return true;
            }

            int error = Marshal.GetLastPInvokeError();
            if (error is ErrorCtxWinstationNotFound or ErrorFileNotFound)
            {
                return false;
            }

            throw new Win32Exception(error, $"WTSLogoffSession {sessionId} на {host}");
        }
        finally
        {
            WTSCloseServer(server);
        }
    }

    private static IntPtr OpenServer(string host)
    {
        IntPtr server = WTSOpenServer(host);
        if (server == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"WTSOpenServer {host}");
        }
        return server;
    }

    private static string QueryString(IntPtr server, int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(server, sessionId, infoClass, out IntPtr buffer, out _))
        {
            return "";
        }

        try
        {
            return buffer == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(buffer) ?? "").Trim();
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static (string? User, string? Domain, DateTime? Logon, DateTime? Disconnect) QueryInfo(IntPtr server, int sessionId)
    {
        if (!WTSQuerySessionInformation(server, sessionId, WtsSessionInfo, out IntPtr buffer, out int bytes))
            return default;

        try
        {
            return ReadSessionInfo(buffer, bytes);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    internal static (string? User, string? Domain, DateTime? Logon, DateTime? Disconnect) ReadSessionInfo(IntPtr buffer, int bytes)
    {
        if (buffer == IntPtr.Zero || bytes < WtsInfoSize) return default;

        string? user = ReadIdentityField(buffer + WtsInfoUserOffset, WtsInfoUserCapacity);
        string? domain = ReadIdentityField(buffer + WtsInfoDomainOffset, WtsInfoDomainCapacity);
        DateTime? logon = FromFileTime(Marshal.ReadInt64(buffer, WtsInfoLogonTimeOffset))
                          ?? FromFileTime(Marshal.ReadInt64(buffer, WtsInfoConnectTimeOffset));
        DateTime? disconnect = FromFileTime(Marshal.ReadInt64(buffer, WtsInfoDisconnectTimeOffset));
        return (user, domain, logon, disconnect);
    }

    private static string? ReadIdentityField(IntPtr buffer, int capacity)
    {
        string value = Marshal.PtrToStringUni(buffer, capacity);
        int terminator = value.IndexOf('\0');
        // A field filled to its limit may contain a truncated name. Read that field separately.
        return terminator is < 0 || terminator >= capacity - 1 ? null : value[..terminator].Trim();
    }

    private static string QueryClientIp(IntPtr server, int sessionId)
    {
        if (!WTSQuerySessionInformation(server, sessionId, WtsClientAddress, out IntPtr buffer, out int bytes))
        {
            return "";
        }

        try
        {
            // WTS_CLIENT_ADDRESS: DWORD AddressFamily; BYTE Address[20]; IPv4 lies in Address[2..5]
            if (buffer == IntPtr.Zero || bytes < 24 || Marshal.ReadInt32(buffer) != AfInet) return "";

            return $"{Marshal.ReadByte(buffer, 6)}.{Marshal.ReadByte(buffer, 7)}.{Marshal.ReadByte(buffer, 8)}.{Marshal.ReadByte(buffer, 9)}";
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    internal static DateTime? FromFileTime(long fileTime)
    {
        if (fileTime <= 0) return null;
        try
        {
            return DateTime.FromFileTimeUtc(fileTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>
/// Выполняет код с сетевыми учётными данными служебной записи из конфигурации
/// (LOGON32_LOGON_NEW_CREDENTIALS: локально остаётся учётка службы, наружу уходит указанная).
/// </summary>
public static partial class RemoteCredentials
{
    private const int Logon32LogonNewCredentials = 9;
    private const int Logon32ProviderWinnt50 = 3;

    [LibraryImport("advapi32.dll", EntryPoint = "LogonUserW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LogonUser(string userName, string? domain, string password, int logonType, int logonProvider, out IntPtr token);

    public static T Run<T>(RdsBrokerConfig config, Func<T> action)
    {
        if (string.IsNullOrEmpty(config.Username) || string.IsNullOrEmpty(config.Password))
        {
            return action();
        }

        string qualified = config.QualifiedUsername;
        int slash = qualified.IndexOf('\\');
        string? domain = slash > 0 ? qualified[..slash] : null;
        string user = slash > 0 ? qualified[(slash + 1)..] : qualified;

        if (!LogonUser(user, domain, config.Password, Logon32LogonNewCredentials, Logon32ProviderWinnt50, out IntPtr raw))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "LogonUser для служебной учётной записи");
        }

        using var token = new SafeAccessTokenHandle(raw);
        return WindowsIdentity.RunImpersonated(token, action);
    }
}
