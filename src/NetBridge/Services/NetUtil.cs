using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace NetBridge.Services;

internal static class Log
{
    private static readonly object L = new();
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetBridge_imonz");

    public static void Info(string message)
    {
        try
        {
            lock (L)
            {
                Directory.CreateDirectory(Dir);
                var f = Path.Combine(Dir, "netbridge.log");
                if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

internal static class Cmd
{
    public static (int Code, string Output) Run(string file, string args, int timeoutMs = 25000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "failed to start");
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                Log.Info($"> {file} {args} => TIMEOUT");
                return (-2, "timeout");
            }
            var output = so.Result + se.Result;
            Log.Info($"> {file} {args} => {p.ExitCode}");
            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            Log.Info($"> {file} {args} => EX {ex.Message}");
            return (-1, ex.Message);
        }
    }

    public static Task<(int Code, string Output)> RunAsync(string file, string args, int timeoutMs = 25000)
        => Task.Run(() => Run(file, args, timeoutMs));
}

internal sealed record TcpRow(int State, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, int Pid);
internal sealed record ArpRow(int IfIndex, string Mac, IPAddress Ip, int Type);

internal static class NetUtil
{
    private static readonly string[] IgnoreHints =
    {
        "loopback", "hyper-v", "vmware", "virtualbox", "vethernet", "bluetooth", "wi-fi direct", "isatap",
        "teredo", "6to4", "ip-https", "npcap", "pppoe", "kernel debug", "wan miniport (ip)", "wan miniport (ipv6)",
        "wan miniport (network monitor)"
    };

    private static readonly string[] TunnelHints =
    {
        "tun", "tap-", "tap0", "wintun", "wireguard", "openvpn", "vpn", "anyconnect", "cisco secure", "nordlynx",
        "fortinet", "zerotier", "tailscale", "mullvad", "warp", "proton", "windscribe", "surfshark", "expressvpn",
        "lightway", "sing-tun", "clash", "hiddify", "nekoray", "outline", "psiphon", "ovpn", "pangp", "globalprotect"
    };

    public static bool IsIgnored(NetworkInterface ni)
    {
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) return true;
        var hay = (ni.Description + " " + ni.Name).ToLowerInvariant();
        return IgnoreHints.Any(hay.Contains);
    }

    public static bool IsTunnelLike(NetworkInterface ni)
    {
        var hay = (ni.Description + " " + ni.Name).ToLowerInvariant();
        if (IgnoreHints.Any(hay.Contains)) return false;
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) return true;
        return TunnelHints.Any(hay.Contains);
    }

    public static bool IsLanCandidate(NetworkInterface ni)
    {
        if (IsIgnored(ni) || IsTunnelLike(ni)) return false;
        return ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx;
    }

    public static string? GetIPv4(NetworkInterface ni)
    {
        try
        {
            return ni.GetIPProperties().UnicastAddresses
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
                ?.ToString();
        }
        catch { return null; }
    }

    public static string? GetGateway(NetworkInterface ni)
    {
        try
        {
            return ni.GetIPProperties().GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
                ?.ToString();
        }
        catch { return null; }
    }

    public static int GetIfIndex(NetworkInterface ni)
    {
        try { return ni.GetIPProperties().GetIPv4Properties().Index; } catch { return -1; }
    }

    public static NetworkInterface? FindById(string? id)
        => string.IsNullOrEmpty(id) ? null : NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    public static NetworkInterface? FindByName(string? name)
        => string.IsNullOrEmpty(name) ? null : NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The physical interface (and gateway) used for normal internet access.</summary>
    public static NetworkInterface? GetPhysicalGatewayInterface(out string? gateway)
    {
        gateway = null;
        var all = NetworkInterface.GetAllNetworkInterfaces();
        uint best = 0;
        try { NativeMethods.GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse("8.8.8.8").GetAddressBytes(), 0), out best); } catch { }

        var bestNi = all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && GetIfIndex(n) == (int)best);
        if (bestNi != null && !IsTunnelLike(bestNi) && !IsIgnored(bestNi) && GetGateway(bestNi) != null)
        {
            gateway = GetGateway(bestNi);
            return bestNi;
        }

        var fallback = all.FirstOrDefault(n =>
            n.OperationalStatus == OperationalStatus.Up && !IsIgnored(n) && !IsTunnelLike(n) &&
            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet &&
            GetGateway(n) != null);
        if (fallback != null) gateway = GetGateway(fallback);
        return fallback;
    }

    public static List<TcpRow> GetTcpRows()
    {
        var res = new List<TcpRow>();
        int size = 0;
        NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, true, 2, 5, 0);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            size += 8192;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                uint r = NativeMethods.GetExtendedTcpTable(buf, ref size, true, 2, 5, 0);
                if (r == 122) continue; // ERROR_INSUFFICIENT_BUFFER
                if (r != 0) return res;
                int n = Marshal.ReadInt32(buf);
                IntPtr row = buf + 4;
                for (int i = 0; i < n; i++)
                {
                    int state = Marshal.ReadInt32(row, 0);
                    var local = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(row, 4)));
                    int lp = Marshal.ReadInt32(row, 8) & 0xFFFF;
                    var remote = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(row, 12)));
                    int rp = Marshal.ReadInt32(row, 16) & 0xFFFF;
                    int pid = Marshal.ReadInt32(row, 20);
                    res.Add(new TcpRow(state, local, ((lp & 0xFF) << 8) | (lp >> 8), remote, ((rp & 0xFF) << 8) | (rp >> 8), pid));
                    row += 24;
                }
                return res;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return res;
    }

    public static List<ArpRow> GetArp()
    {
        var res = new List<ArpRow>();
        int size = 0;
        NativeMethods.GetIpNetTable(IntPtr.Zero, ref size, true);
        if (size <= 0) return res;
        IntPtr buf = Marshal.AllocHGlobal(size + 4096);
        try
        {
            size += 4096;
            if (NativeMethods.GetIpNetTable(buf, ref size, true) != 0) return res;
            int n = Marshal.ReadInt32(buf);
            IntPtr row = buf + 4;
            for (int i = 0; i < n; i++)
            {
                int idx = Marshal.ReadInt32(row, 0);
                int len = Marshal.ReadInt32(row, 4);
                var mac = new byte[Math.Min(Math.Max(len, 0), 8)];
                Marshal.Copy(row + 8, mac, 0, mac.Length);
                var ip = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(row, 16)));
                int type = Marshal.ReadInt32(row, 20);
                res.Add(new ArpRow(idx, string.Join(":", mac.Select(b => b.ToString("X2"))), ip, type));
                row += 24;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }

    public static string? GetProcessPath(int pid)
    {
        IntPtr h = NativeMethods.OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    public static string FormatRate(double bytesPerSec)
    {
        string[] u = { "B/s", "KB/s", "MB/s", "GB/s" };
        int i = 0;
        while (bytesPerSec >= 1024 && i < u.Length - 1) { bytesPerSec /= 1024; i++; }
        return bytesPerSec.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + u[i];
    }

    public static bool IsRoutableRemote(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast)) return false;
        var b = ip.GetAddressBytes();
        if (b[0] == 169 && b[1] == 254) return false;
        if (b[0] >= 224) return false;
        return true;
    }
}

internal static class RouteManager
{
    public static bool Add(SessionState st, string dest, string mask, string gateway, int ifIndex, int metric = 1)
    {
        var (code, _) = Cmd.Run("route", $"add {dest} mask {mask} {gateway} metric {metric} if {ifIndex}");
        if (code != 0) return false;
        st.Mutate(s => s.Routes.Add(new RouteRec { Dest = dest, Mask = mask, Gateway = gateway, IfIndex = ifIndex }));
        return true;
    }

    public static void RemoveAll(SessionState st)
    {
        List<RouteRec> copy;
        lock (st) { copy = st.Routes.ToList(); }
        foreach (var r in copy)
            Cmd.Run("route", $"delete {r.Dest} mask {r.Mask} {r.Gateway} if {r.IfIndex}");
        st.Mutate(s => s.Routes.Clear());
    }
}
