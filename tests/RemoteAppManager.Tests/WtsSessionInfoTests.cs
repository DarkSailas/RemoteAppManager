using System.Runtime.InteropServices;
using System.Text;
using RemoteAppManager.Core.Helpers;
using Xunit;

namespace RemoteAppManager.Tests;

public class WtsSessionInfoTests
{
    [Fact]
    public void ReadSessionInfo_ReadsIdentityAndTimesWithConnectTimeFallback()
    {
        const int size = 216;
        var connectTime = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var disconnectTime = connectTime.AddHours(1);
        byte[] bytes = new byte[size];
        Encoding.Unicode.GetBytes("DOMAIN").CopyTo(bytes, 96);
        Encoding.Unicode.GetBytes("Сотрудник").CopyTo(bytes, 130);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(bytes, 0, buffer, size);
            Marshal.WriteInt64(buffer, 176, connectTime.ToFileTimeUtc());
            Marshal.WriteInt64(buffer, 184, disconnectTime.ToFileTimeUtc());
            var info = WtsApi.ReadSessionInfo(buffer, size);
            Assert.Equal("Сотрудник", info.User);
            Assert.Equal("DOMAIN", info.Domain);
            Assert.Equal(connectTime, info.Logon);
            Assert.Equal(disconnectTime, info.Disconnect);

            Marshal.Copy(Encoding.Unicode.GetBytes(new string('x', 20)), 0, buffer + 130, 40);
            Assert.Null(WtsApi.ReadSessionInfo(buffer, size).User);
            Assert.Null(WtsApi.ReadSessionInfo(buffer, size - 1).User);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
