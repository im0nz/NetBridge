using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using NetBridge.Models;

namespace NetBridge.Services;

public sealed record VerifyResult(bool Ok, long LatencyMs, string ExitIp, string Country, string Error);

/// <summary>Detects VPN adapters and adapter-less local proxies, and verifies they really have internet.</summary>
public sealed class VpnDetectorService
{
    private sealed record KnownApp(string Name, string[] Processes, string[] AdapterHints);
    private sealed record ProxyApp(string Name, string[] Gui, string[] Cores);

    private static readonly KnownApp[] VpnApps =
    {
        new("OpenVPN", new[] { "openvpn", "openvpn-gui", "openvpnserv", "openvpnserv2", "openvpnconnect" }, new[] { "tap-windows", "tap0901", "openvpn", "ovpn-dco" }),
        new("WireGuard", new[] { "wireguard", "wg" }, new[] { "wireguard" }),
        new("Cisco AnyConnect", new[] { "vpnagent", "vpnui", "csc_ui", "csc_vpnagent" }, new[] { "anyconnect", "cisco secure client", "cisco anyconnect" }),
        new("ProtonVPN", new[] { "protonvpn", "protonvpn.client", "protonvpnservice", "protonvpn.wireguardservice" }, new[] { "protonvpn", "proton" }),
        new("Windscribe", new[] { "windscribe", "windscribeservice" }, new[] { "windscribe" }),
        new("NordVPN", new[] { "nordvpn", "nordvpn-service" }, new[] { "nordlynx", "nordvpn" }),
        new("Surfshark", new[] { "surfshark", "surfsharkservice" }, new[] { "surfshark" }),
        new("ExpressVPN", new[] { "expressvpn", "expressvpn.appservice", "expressvpnd" }, new[] { "expressvpn", "lightway" }),
        new("Mullvad VPN", new[] { "mullvad-daemon", "mullvad vpn" }, new[] { "mullvad" }),
        new("Cloudflare WARP", new[] { "warp-svc", "cloudflare warp" }, new[] { "cloudflare warp", "warp" }),
        new("Psiphon", new[] { "psiphon3" }, new[] { "psiphon" }),
        new("FortiClient", new[] { "forticlient", "fortitray", "fortisslvpndaemon" }, new[] { "fortinet", "forticlient" }),
        new("GlobalProtect", new[] { "pangpa", "pangps" }, new[] { "pangp", "globalprotect" }),
        new("Tailscale", new[] { "tailscale-ipn", "tailscaled" }, new[] { "tailscale" }),
        new("ZeroTier", new[] { "zerotier-one_x64" }, new[] { "zerotier" }),
        new("SoftEther VPN", new[] { "vpnclient_x64", "vpncmgr_x64" }, new[] { "vpn client adapter", "softether" }),
        new("Outline", new[] { "outline" }, new[] { "outline" }),
        new("Hiddify", new[] { "hiddify", "hiddifycli" }, new[] { "hiddify" }),
        new("v2rayN", new[] { "v2rayn" }, new[] { "singbox_tun", "v2rayn" }),
        new("NekoRay", new[] { "nekoray", "nekobox" }, new[] { "nekoray", "nekobox" }),
        new("Clash Verge", new[] { "clash-verge", "verge-mihomo" }, new[] { "clash", "mihomo" }),
    };

    private static readonly ProxyApp[] ProxyApps =
    {
        new("v2rayN", new[] { "v2rayn" }, new[] { "xray", "v2ray", "sing-box", "singbox", "mihomo" }),
        new("NekoRay / NekoBox", new[] { "nekoray", "nekobox" }, new[] { "nekoray_core", "nekobox_core", "sing-box", "xray" }),
        new("Hiddify", new[] { "hiddify" }, new[] { "hiddifycli", "hiddify-core", "sing-box" }),
        new("Clash Verge", new[] { "clash-verge", "clash verge" }, new[] { "verge-mihomo", "mihomo", "clash-meta" }),
        new("Clash for Windows", new[] { "clash for windows" }, new[] { "clash-win64", "clash" }),
        new("Qv2ray", new[] { "qv2ray" }, new[] { "v2ray", "xray" }),
        new("Psiphon", new[] { "psiphon3" }, new[] { "psiphon3" }),
    };

    private static readonly HashSet<string> CoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "xray", "v2ray", "sing-box", "singbox", "nekoray_core", "nekobox_core", "mihomo", "verge-mihomo", "clash-meta",
        "clash", "clash-win64", "hiddifycli", "hiddify-core", "hiddify", "hysteria", "hysteria2", "tuic", "naive",
        "trojan", "shadowsocks", "sslocal", "ssr-local", "psiphon3", "v2rayn", "nekoray", "nekobox", "qv2ray", "lantern"
    };

    private static readonly Dictionary<string, string> CoreFriendly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["xray"] = "Xray", ["v2ray"] = "V2Ray", ["sing-box"] = "sing-box", ["singbox"] = "sing-box",
        ["mihomo"] = "Mihomo (Clash)", ["verge-mihomo"] = "Clash Verge", ["clash"] = "Clash", ["clash-meta"] = "Clash Meta",
        ["hysteria"] = "Hysteria", ["hysteria2"] = "Hysteria2", ["tuic"] = "TUIC", ["naive"] = "NaiveProxy",
    };

    // ------------------------------------------------------------------ scan

    public Task<List<VpnSource>> ScanAsync(CancellationToken ct) => Task.Run(async () =>
    {
        var result = new List<VpnSource>();
        var pidInfo = new Dictionary<int, (string Name, string? Path)>();
        var byName = new Dictionary<string, (int Pid, string? Path)>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var name = p.ProcessName.ToLowerInvariant();
                var path = NetUtil.GetProcessPath(p.Id);
                pidInfo[p.Id] = (name, path);
                if (!byName.ContainsKey(name)) byName[name] = (p.Id, path);
            }
            catch { }
            finally { p.Dispose(); }
        }

        // 1) VPN adapters ------------------------------------------------
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.Name == TunBridgeService.TunName || NetUtil.IsIgnored(ni) || !NetUtil.IsTunnelLike(ni)) continue;
                var ip = NetUtil.GetIPv4(ni);
                if (ip == null) continue;

                var hay = (ni.Description + " " + ni.Name).ToLowerInvariant();
                var app = VpnApps.FirstOrDefault(a => a.AdapterHints.Any(hay.Contains));
                string display = app?.Name ?? ni.Name;
                string? procPath = null;
                string procName = "";

                if (app != null)
                {
                    foreach (var pn in app.Processes)
                        if (byName.TryGetValue(pn, out var hit)) { procPath = hit.Path; procName = pn; break; }
                }
                else
                {
                    // generic Wintun/TUN adapter: guess the running client that owns it
                    var guess = VpnApps.FirstOrDefault(a => a.Processes.Any(byName.ContainsKey) &&
                        (a.Name is "v2rayN" or "NekoRay" or "Hiddify" or "Clash Verge" or "Outline" or "Psiphon"));
                    if (guess != null)
                    {
                        display = $"{guess.Name} (TUN)";
                        var pn = guess.Processes.First(byName.ContainsKey);
                        procPath = byName[pn].Path; procName = pn;
                    }
                }

                result.Add(new VpnSource
                {
                    Id = "ad:" + ni.Id,
                    Kind = SourceKind.Adapter,
                    DisplayName = display,
                    Details = $"{ni.Description} · {ip}",
                    ProcessName = procName,
                    Icon = GetIcon(procPath),
                    AdapterId = ni.Id,
                    AdapterName = ni.Name,
                    AdapterIndex = NetUtil.GetIfIndex(ni),
                    LocalIp = ip,
                });
            }
            catch (Exception ex) { Log.Info("scan adapter: " + ex.Message); }
        }

        // 2) Adapter-less local proxies ---------------------------------
        try
        {
            var listening = NetUtil.GetTcpRows()
                .Where(r => r.State == 2 && (IPAddress.IsLoopback(r.Local) || r.Local.Equals(IPAddress.Any)))
                .ToList();

            foreach (var grp in listening.GroupBy(r => r.Pid))
            {
                if (!pidInfo.TryGetValue(grp.Key, out var info) || !CoreNames.Contains(info.Name)) continue;
                var ports = grp.Select(r => r.LocalPort).Distinct().OrderBy(x => x).Take(8).ToList();

                int socksPort = 0;
                foreach (var port in ports)
                    if (await IsSocks5Async(port, ct)) { socksPort = port; break; }

                int httpPort = 0;
                if (socksPort == 0)
                    foreach (var port in ports)
                        if (await IsHttpProxyAsync(port, ct)) { httpPort = port; break; }

                if (socksPort == 0 && httpPort == 0) continue;

                var (appName, guiProc) = ResolveProxyName(info.Name, byName.Keys);
                string? iconPath = guiProc != null && byName.TryGetValue(guiProc, out var g) ? g.Path : info.Path;
                int usePort = socksPort != 0 ? socksPort : httpPort;
                var scheme = socksPort != 0 ? ProxyScheme.Socks5 : ProxyScheme.Http;

                result.Add(new VpnSource
                {
                    Id = $"px:{usePort}",
                    Kind = SourceKind.Proxy,
                    DisplayName = appName,
                    Details = $"{(scheme == ProxyScheme.Socks5 ? "SOCKS5" : "HTTP")} 127.0.0.1:{usePort} · {info.Name}.exe",
                    ProcessName = info.Name,
                    Icon = GetIcon(iconPath),
                    ProxyPort = usePort,
                    Scheme = scheme,
                    OwnerPid = grp.Key,
                });
            }

            // 3) Windows system proxy pointing to localhost (fallback) ---
            var sys = ReadSystemProxy();
            if (sys != null && result.All(r => r.ProxyPort != sys.Value.Port))
            {
                bool socks = sys.Value.IsSocks || await IsSocks5Async(sys.Value.Port, ct);
                bool http = !socks && await IsHttpProxyAsync(sys.Value.Port, ct);
                if (socks || http)
                {
                    var pid = listening.FirstOrDefault(r => r.LocalPort == sys.Value.Port)?.Pid ?? 0;
                    pidInfo.TryGetValue(pid, out var pi);
                    result.Add(new VpnSource
                    {
                        Id = $"px:{sys.Value.Port}",
                        Kind = SourceKind.Proxy,
                        DisplayName = pi.Name != null ? ProperName(pi.Name) : "System Proxy",
                        Details = $"{(socks ? "SOCKS5" : "HTTP")} 127.0.0.1:{sys.Value.Port} · System proxy",
                        ProcessName = pi.Name ?? "",
                        Icon = GetIcon(pi.Path),
                        ProxyPort = sys.Value.Port,
                        Scheme = socks ? ProxyScheme.Socks5 : ProxyScheme.Http,
                        OwnerPid = pid,
                    });
                }
            }
        }
        catch (Exception ex) { Log.Info("scan proxy: " + ex.Message); }

        return result;
    }, ct);

    private static string ProperName(string procName)
        => CoreFriendly.TryGetValue(procName, out var f) ? f : (procName.Length > 0 ? char.ToUpperInvariant(procName[0]) + procName[1..] : procName);

    private static (string Name, string? Gui) ResolveProxyName(string coreProc, IEnumerable<string> running)
    {
        var runningSet = new HashSet<string>(running, StringComparer.OrdinalIgnoreCase);
        foreach (var pa in ProxyApps)
        {
            var gui = pa.Gui.FirstOrDefault(runningSet.Contains);
            if (gui != null && (pa.Cores.Contains(coreProc, StringComparer.OrdinalIgnoreCase) || pa.Gui.Contains(coreProc, StringComparer.OrdinalIgnoreCase)))
                return (pa.Name, gui);
        }
        return (ProperName(coreProc), null);
    }

    private static (int Port, bool IsSocks)? ReadSystemProxy()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (k == null || !(k.GetValue("ProxyEnable") is int en && en == 1)) return null;
            var server = k.GetValue("ProxyServer") as string;
            if (string.IsNullOrWhiteSpace(server)) return null;

            string? pick = null; bool socks = false;
            foreach (var part in server.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = part.Trim();
                if (p.StartsWith("socks=", StringComparison.OrdinalIgnoreCase)) { pick = p[6..]; socks = true; break; }
                pick ??= p.Contains('=') ? p[(p.IndexOf('=') + 1)..] : p;
            }
            if (pick == null) return null;
            pick = pick.Replace("http://", "").Replace("https://", "");
            var idx = pick.LastIndexOf(':');
            if (idx < 0) return null;
            var host = pick[..idx];
            if (host != "127.0.0.1" && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return null;
            return int.TryParse(pick[(idx + 1)..], out var port) ? (port, socks) : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ probes

    private static async Task<bool> IsSocks5Async(int port, CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(800);
            await c.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 }, cts.Token);
            var buf = new byte[2];
            await s.ReadExactlyAsync(buf, cts.Token);
            return buf[0] == 5 && buf[1] == 0;
        }
        catch { return false; }
    }

    private static async Task<bool> IsHttpProxyAsync(int port, CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(1500);
            await c.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var s = c.GetStream();
            var req = Encoding.ASCII.GetBytes("CONNECT 1.1.1.1:80 HTTP/1.1\r\nHost: 1.1.1.1:80\r\n\r\n");
            await s.WriteAsync(req, cts.Token);
            var buf = new byte[64];
            int n = await s.ReadAsync(buf, cts.Token);
            if (n < 12) return false;
            var line = Encoding.ASCII.GetString(buf, 0, n);
            if (!line.StartsWith("HTTP/1.")) return false;
            var code = line.Substring(9, 3);
            return code is "200" or "403" or "407" or "502" or "503" or "504";
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ verify

    private static HttpClient CreateClient(VpnSource s)
    {
        var h = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromSeconds(10),
        };

        if (s.Kind == SourceKind.Proxy)
        {
            h.UseProxy = true;
            h.Proxy = new WebProxy(new Uri($"{(s.Scheme == ProxyScheme.Socks5 ? "socks5" : "http")}://127.0.0.1:{s.ProxyPort}"));
        }
        else
        {
            h.UseProxy = false;
            var ni = NetUtil.FindById(s.AdapterId) ?? NetUtil.FindByName(s.AdapterName);
            var localIp = ni != null ? NetUtil.GetIPv4(ni) ?? s.LocalIp : s.LocalIp;
            int idx = ni != null ? NetUtil.GetIfIndex(ni) : s.AdapterIndex;

            h.ConnectCallback = async (ctx, token) =>
            {
                IPAddress addr;
                if (!IPAddress.TryParse(ctx.DnsEndPoint.Host, out addr!))
                {
                    var all = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, token);
                    addr = all.First(a => a.AddressFamily == AddressFamily.InterNetwork);
                }
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (idx > 0) sock.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(idx)); // IP_UNICAST_IF
                    if (IPAddress.TryParse(localIp, out var lip)) sock.Bind(new IPEndPoint(lip, 0));
                    await sock.ConnectAsync(new IPEndPoint(addr, ctx.DnsEndPoint.Port), token);
                    return (Stream)new NetworkStream(sock, true);
                }
                catch { sock.Dispose(); throw; }
            };
        }
        return new HttpClient(h, true) { Timeout = TimeSpan.FromSeconds(9) };
    }

    /// <summary>Real HTTP probe through the VPN interface (bound) or through the proxy.</summary>
    public async Task<VerifyResult> VerifyAsync(VpnSource s, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string err = "";
        try
        {
            using var http = CreateClient(s);
            try
            {
                using var resp = await http.GetAsync("http://1.1.1.1/cdn-cgi/trace", ct);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    string ip = "", loc = "";
                    foreach (var line in body.Split('\n'))
                    {
                        if (line.StartsWith("ip=")) ip = line[3..].Trim();
                        else if (line.StartsWith("loc=")) loc = line[4..].Trim();
                    }
                    if (ip.Length > 0) { sw.Stop(); return new VerifyResult(true, sw.ElapsedMilliseconds, ip, loc, ""); }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { err = ex.Message; }

            using var resp2 = await http.GetAsync("http://www.gstatic.com/generate_204", ct);
            sw.Stop();
            if ((int)resp2.StatusCode is 204 or 200)
                return new VerifyResult(true, sw.ElapsedMilliseconds, "", "", "");
            err = "HTTP " + (int)resp2.StatusCode;
        }
        catch (Exception ex) { err = string.IsNullOrEmpty(err) ? ex.Message : err; }
        return new VerifyResult(false, 0, "", "", err);
    }

    /// <summary>Cheap liveness check used by the kill-switch (no internet round-trip).</summary>
    public bool IsAlive(VpnSource s)
    {
        try
        {
            if (s.Kind == SourceKind.Adapter)
            {
                var ni = NetUtil.FindById(s.AdapterId) ?? NetUtil.FindByName(s.AdapterName);
                return ni != null && ni.OperationalStatus == OperationalStatus.Up && NetUtil.GetIPv4(ni) != null;
            }
            return NetUtil.GetTcpRows().Any(r => r.State == 2 && r.LocalPort == s.ProxyPort);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ icons

    private static readonly Dictionary<string, ImageSource> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static ImageSource? _defaultIcon;

    private static ImageSource GetIcon(string? path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path))
            {
                lock (IconCache) { if (IconCache.TryGetValue(path, out var cached)) return cached; }
                using var ic = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (ic != null)
                {
                    var bs = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    lock (IconCache) { IconCache[path] = bs; }
                    return bs;
                }
            }
        }
        catch { }
        return DefaultIcon();
    }

    private static ImageSource DefaultIcon()
    {
        if (_defaultIcon != null) return _defaultIcon;
        var bs = Imaging.CreateBitmapSourceFromHIcon(System.Drawing.SystemIcons.Shield.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        bs.Freeze();
        _defaultIcon = bs;
        return bs;
    }
}
