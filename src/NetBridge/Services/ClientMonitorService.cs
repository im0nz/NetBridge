using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NetBridge.Models;

namespace NetBridge.Services;

/// <summary>
/// Lists connected Hotspot/LAN clients (IP, MAC, hostname) and live speeds.
/// Total speed comes from the adapter counters; per-client speed from a raw-socket packet counter.
/// </summary>
public sealed class ClientMonitorService
{
    private CancellationTokenSource? _cts;
    private Socket? _raw;
    private readonly object _lock = new();
    private readonly Dictionary<uint, (long Up, long Down)> _acc = new();
    private readonly ConcurrentDictionary<string, string> _hosts = new();
    private uint _hostIp, _mask;
    private bool _sniffing;

    public event Action<IReadOnlyList<ClientInfo>, double, double>? Updated; // clients, down B/s, up B/s

    public void Start(bool hotspot, string privateAdapterId, HotspotAndIcsService hotspotSvc)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(hotspot, privateAdapterId, hotspotSvc, ct));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _raw?.Close(); } catch { }
        _raw = null;
        _sniffing = false;
        lock (_lock) _acc.Clear();
    }

    private static uint U(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    private static uint U(byte[] b, int o) => (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);

    private void StartSniffer(string ip, CancellationToken ct)
    {
        try
        {
            _raw = new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.IP);
            _raw.Bind(new IPEndPoint(IPAddress.Parse(ip), 0));
            _raw.IOControl(IOControlCode.ReceiveAll, new byte[] { 1, 0, 0, 0 }, null);
            _raw.ReceiveTimeout = 1000;
            var sock = _raw;
            _sniffing = true;
            new Thread(() =>
            {
                var buf = new byte[65536];
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        int n = sock.Receive(buf);
                        if (n < 20 || (buf[0] >> 4) != 4) continue;
                        int total = (buf[2] << 8) | buf[3];
                        uint src = U(buf, 12), dst = U(buf, 16);
                        lock (_lock)
                        {
                            if ((src & _mask) == (_hostIp & _mask) && src != _hostIp)
                            { _acc.TryGetValue(src, out var v); _acc[src] = (v.Up + total, v.Down); }
                            if ((dst & _mask) == (_hostIp & _mask) && dst != _hostIp)
                            { _acc.TryGetValue(dst, out var v); _acc[dst] = (v.Up, v.Down + total); }
                        }
                    }
                    catch (SocketException se) when (se.SocketErrorCode == SocketError.TimedOut) { }
                    catch { break; }
                }
            }) { IsBackground = true, Name = "NetBridge-sniffer" }.Start();
        }
        catch (Exception ex) { Log.Info("sniffer unavailable: " + ex.Message); _sniffing = false; }
    }

    private async Task LoopAsync(bool hotspot, string privateId, HotspotAndIcsService svc, CancellationToken ct)
    {
        long lastRx = -1, lastTx = -1;
        var lastTick = DateTime.UtcNow;
        bool sniffStarted = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct);
                var ni = NetUtil.FindById(privateId);
                if (ni == null) { Updated?.Invoke(new List<ClientInfo>(), 0, 0); continue; }

                var uni = ni.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null);
                if (uni == null) continue;
                _hostIp = U(uni.Address); _mask = U(uni.IPv4Mask);
                if (!sniffStarted) { sniffStarted = true; StartSniffer(uni.Address.ToString(), ct); }

                // ---- totals from interface counters (rx = clients' upload, tx = clients' download)
                var stats = ni.GetIPv4Statistics();
                long rx = stats.BytesReceived, tx = stats.BytesSent;
                var now = DateTime.UtcNow;
                double dt = Math.Max(0.5, (now - lastTick).TotalSeconds);
                double up = lastRx < 0 ? 0 : Math.Max(0, rx - lastRx) / dt;
                double down = lastTx < 0 ? 0 : Math.Max(0, tx - lastTx) / dt;
                lastRx = rx; lastTx = tx; lastTick = now;

                Dictionary<uint, (long Up, long Down)> snap;
                lock (_lock) { snap = new Dictionary<uint, (long, long)>(_acc); _acc.Clear(); }

                // ---- client list
                int ifIndex = NetUtil.GetIfIndex(ni);
                var arp = NetUtil.GetArp().Where(a => a.IfIndex == ifIndex && (a.Type == 3 || a.Type == 4) &&
                          (U(a.Ip) & _mask) == (_hostIp & _mask) && U(a.Ip) != _hostIp && !a.Ip.ToString().EndsWith(".255")).ToList();

                var clients = new List<ClientInfo>();
                if (hotspot)
                {
                    foreach (var (mac, host) in svc.GetTetherClients())
                    {
                        var ip = arp.FirstOrDefault(a => string.Equals(a.Mac, mac, StringComparison.OrdinalIgnoreCase))?.Ip.ToString() ?? "";
                        clients.Add(new ClientInfo { Mac = mac, Ip = ip, Host = host });
                    }
                }
               else
                {
                    var alive = await Task.WhenAll(arp.Select(async a =>
                    {
                        try { using var p = new Ping(); var r = await p.SendPingAsync(a.Ip, 600); return (a, ok: r.Status == IPStatus.Success); }
                        catch { return (a, ok: false); }
                    }));
                    foreach (var (a, ok) in alive.Where(x => x.ok))
                        clients.Add(new ClientInfo { Mac = a.Mac, Ip = a.Ip.ToString() });
                }

                foreach (var c in clients)
                {
                    if (string.IsNullOrEmpty(c.Host) && c.Ip.Length > 0)
                    {
                        if (_hosts.TryGetValue(c.Ip, out var h)) c.Host = h;
                        else { _hosts[c.Ip] = ""; var ipCopy = c.Ip; _ = Task.Run(() => ResolveHost(ipCopy)); }
                    }

                    if (c.Ip.Length > 0 && IPAddress.TryParse(c.Ip, out var addr) && _sniffing && snap.TryGetValue(U(addr), out var v))
                    {
                        c.UpText = NetUtil.FormatRate(v.Up / dt);
                        c.DownText = NetUtil.FormatRate(v.Down / dt);
                    }
                    else if (clients.Count == 1)
                    {
                        c.UpText = NetUtil.FormatRate(up);
                        c.DownText = NetUtil.FormatRate(down);
                    }
                    else if (_sniffing && c.Ip.Length > 0)
                    {
                        c.UpText = NetUtil.FormatRate(0);
                        c.DownText = NetUtil.FormatRate(0);
                    }
                }

                Updated?.Invoke(clients, down, up);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Info("clients: " + ex.Message); }
        }
    }

    private async Task ResolveHost(string ip)
    {
        try
        {
            using var cts = new CancellationTokenSource(1500);
            var e = await Dns.GetHostEntryAsync(ip, cts.Token);
            var name = e.HostName;
            if (!string.IsNullOrWhiteSpace(name) && name != ip) _hosts[ip] = name.Split('.')[0];
        }
        catch { }
    }
}
