using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NetBridge.Models;
using WinNet = Windows.Networking.Connectivity;
using WinOps = Windows.Networking.NetworkOperators;

namespace NetBridge.Services;

/// <summary>Hotspot (WinRT tethering) + ICS (HNetCfg) + DNS + MTU + console-mode tweaks.</summary>
public sealed class HotspotAndIcsService
{
    private WinOps.NetworkOperatorTetheringManager? _tether;

    // ------------------------------------------------------------ hotspot

    public async Task StartTetheringAsync(string ssid, string pass, int bandIndex, SessionState st)
    {
        var profiles = WinNet.NetworkInformation.GetConnectionProfiles();
        var candidates = profiles
            .Where(p => SafeCap(p) == WinOps.TetheringCapability.Enabled)
            .OrderBy(Score)
            .ToList();
        if (candidates.Count == 0)
            throw new InvalidOperationException("Mobile Hotspot is not available (no connection can be shared, or Wi‑Fi is off).");

        _tether = WinOps.NetworkOperatorTetheringManager.CreateFromConnectionProfile(candidates[0]);
        if (_tether.TetheringOperationalState == WinOps.TetheringOperationalState.On)
            await _tether.StopTetheringAsync();

        var cfg = new WinOps.NetworkOperatorTetheringAccessPointConfiguration { Ssid = ssid, Passphrase = pass };
        try
        {
            var band = bandIndex == 1 ? WinOps.TetheringWiFiBand.TwoPointFourGigahertz
                     : bandIndex == 2 ? WinOps.TetheringWiFiBand.FiveGigahertz
                     : WinOps.TetheringWiFiBand.Auto;
            if (cfg.IsBandSupported(band)) cfg.Band = band;
        }
        catch { }

        await _tether.ConfigureAccessPointAsync(cfg);
        var res = await _tether.StartTetheringAsync();
        if (res.Status != WinOps.TetheringOperationStatus.Success)
            throw new InvalidOperationException($"Hotspot failed: {res.Status} {res.AdditionalErrorMessage}");
        st.Mutate(s => s.TetheringStartedByUs = true);
    }

    private static WinOps.TetheringCapability SafeCap(WinNet.ConnectionProfile p)
    {
        try { return WinOps.NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(p); }
        catch { return WinOps.TetheringCapability.DisabledByHardwareLimitation; }
    }

    private static int Score(WinNet.ConnectionProfile p)
    {
        int t = (int)(p.NetworkAdapter?.IanaInterfaceType ?? 0);
        bool phys = t == 6 || t == 71;
        bool inet = false;
        try { inet = p.GetNetworkConnectivityLevel() == WinNet.NetworkConnectivityLevel.InternetAccess; } catch { }
        return (phys ? 0 : 10) + (inet ? 0 : 5);
    }

    public async Task StopTetheringAsync()
    {
        try
        {
            if (_tether != null && _tether.TetheringOperationalState == WinOps.TetheringOperationalState.On)
                await _tether.StopTetheringAsync();
        }
        catch (Exception ex) { Log.Info("StopTethering: " + ex.Message); }
    }

    public IReadOnlyList<(string Mac, string Host)> GetTetherClients()
    {
        var list = new List<(string, string)>();
        try
        {
            if (_tether == null) return list;
            foreach (var c in _tether.GetTetheringClients())
            {
                string host = "";
                try
                {
                    var names = c.HostNames;
                    host = names.FirstOrDefault(h => h.Type == Windows.Networking.HostNameType.DomainName)?.DisplayName
                           ?? names.FirstOrDefault()?.DisplayName ?? "";
                }
                catch { }
                list.Add((FormatMac(c.MacAddress), host));
            }
        }
        catch { }
        return list;
    }

    public static string FormatMac(string raw)
    {
        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12) return raw;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    public async Task<NetworkInterface> WaitHotspotInterfaceAsync(CancellationToken ct = default)
    {
        for (int i = 0; i < 60; i++)
        {
            ct.ThrowIfCancellationRequested();
            var cand = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.Description.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == OperationalStatus.Up)
                .ToList();
            var best = cand.FirstOrDefault(n => NetUtil.GetIPv4(n)?.StartsWith("192.168.137.") == true) ?? cand.FirstOrDefault();
            if (best != null) return best;
            await Task.Delay(500, ct);
        }
        throw new InvalidOperationException("The hotspot adapter did not come up.");
    }

    // ------------------------------------------------------------ ICS

    public async Task EnableIcsAsync(NetworkInterface pub, NetworkInterface priv, SessionState st)
    {
        await Task.Run(() => EnsureService("SharedAccess", st));
        string pubId = pub.Id, privId = priv.Id;
        await Task.Run(() =>
        {
            try { IcsCom.DisableAll(); IcsCom.Enable(pubId, privId); }
            catch (Exception ex)
            {
                Log.Info("ICS COM failed, using PowerShell fallback: " + ex.Message);
                IcsPowerShell.Enable(pubId, privId);
            }
        });
        st.Mutate(s => s.IcsEnabled = true);
    }

    /// <summary>Kill-switch: stop forwarding immediately (clients stay connected to the hotspot but get no internet).</summary>
    public void PauseIcs() => IcsCom.DisableAllSafe();

    // ------------------------------------------------------------ DNS / MTU / IP

    public async Task ApplyDnsAsync(NetworkInterface ni, string? d1, string? d2, bool directRoute, SessionState st)
    {
        if (string.IsNullOrEmpty(d1)) return;
        var name = ni.Name;
        if (st.Dns.All(b => b.Adapter != name))
        {
            var (dhcp, servers) = ReadDns(ni);
            st.Mutate(s => s.Dns.Add(new DnsBackup { Adapter = name, Dhcp = dhcp, Servers = servers }));
        }
        await Cmd.RunAsync("netsh", $"interface ipv4 set dnsservers name=\"{name}\" static {d1} primary validate=no");
        if (!string.IsNullOrEmpty(d2))
            await Cmd.RunAsync("netsh", $"interface ipv4 add dnsservers name=\"{name}\" address={d2} index=2 validate=no");
        await Cmd.RunAsync("ipconfig", "/flushdns");

        if (directRoute)
        {
            var phys = await Task.Run(() => { var p = NetUtil.GetPhysicalGatewayInterface(out var gw); return (p, gw); });
            if (phys.p != null && phys.gw != null)
            {
                int idx = NetUtil.GetIfIndex(phys.p);
                foreach (var d in new[] { d1, d2 }.Where(x => !string.IsNullOrEmpty(x)))
                    RouteManager.Add(st, d!, "255.255.255.255", phys.gw, idx);
            }
        }
    }

    private static (bool Dhcp, List<string> Servers) ReadDns(NetworkInterface ni)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{ni.Id}");
            var ns = k?.GetValue("NameServer") as string;
            if (!string.IsNullOrWhiteSpace(ns))
                return (false, ns.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList());
        }
        catch { }
        return (true, new List<string>());
    }

    public async Task ApplyMtuAsync(NetworkInterface ni, int mtu, SessionState st)
    {
        int orig = -1;
        try { orig = ni.GetIPProperties().GetIPv4Properties().Mtu; } catch { }
        if (orig > 0 && st.Mtu.All(m => m.Adapter != ni.Name))
            st.Mutate(s => s.Mtu.Add(new MtuBackup { Adapter = ni.Name, Mtu = orig }));
        await Cmd.RunAsync("netsh", $"interface ipv4 set subinterface \"{ni.Name}\" mtu={mtu} store=active");
    }

    /// <summary>LAN mode: remember the adapter's IP settings so they can be restored after ICS.</summary>
    public void BackupIp(NetworkInterface ni, SessionState st)
    {
        if (st.Ip.Any(b => b.Adapter == ni.Name)) return;
        bool dhcp = true;
        try { dhcp = ni.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled ?? true; } catch { }
        var ua = ni.GetIPProperties().UnicastAddresses
            .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."));
        st.Mutate(s => s.Ip.Add(new IpBackup
        {
            Adapter = ni.Name,
            Dhcp = dhcp,
            Ip = ua?.Address.ToString(),
            Mask = ua?.IPv4Mask?.ToString(),
            Gateway = NetUtil.GetGateway(ni),
        }));
    }

    // ------------------------------------------------------------ console mode

    public Task EnableConsoleModeAsync(SessionState st) => Task.Run(() =>
    {
        EnsureService("SSDPSRV", st);   // UPnP discovery
        EnsureService("upnphost", st);  // UPnP device host
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\icssvc\Settings", true);
            if (k != null)
            {
                if (st.Reg == null)
                {
                    var v = k.GetValue("PeerlessTimeoutEnabled");
                    st.Mutate(s => s.Reg = new RegBackup { HadPeerless = v is int, Peerless = v is int i ? i : 0 });
                }
                k.SetValue("PeerlessTimeoutEnabled", 0, RegistryValueKind.DWord); // keep hotspot alive with no clients
            }
        }
        catch (Exception ex) { Log.Info("keepalive: " + ex.Message); }
    });

    public static void EnsureService(string name, SessionState st)
    {
        try
        {
            using var sc = new ServiceController(name);
            bool disabled = sc.StartType == ServiceStartMode.Disabled;
            bool running = sc.Status == ServiceControllerStatus.Running;
            if (st.Services.All(s => s.Name != name))
                st.Mutate(s => s.Services.Add(new ServiceBackup { Name = name, WasDisabled = disabled, WasRunning = running }));
            if (disabled) Cmd.Run("sc.exe", $"config {name} start= demand");
            if (!running)
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
            }
        }
        catch (Exception ex) { Log.Info($"EnsureService {name}: {ex.Message}"); }
    }
}

/// <summary>Direct HNetCfg.HNetShare COM automation (late-bound, no interop assembly needed).</summary>
internal static class IcsCom
{
    private static object? Prop(object o, string name, params object?[] args)
        => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, args);

    private static object? Call(object o, string name, params object?[] args)
        => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);

    private static void RunSta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException : ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw error;
    }

    private static object NewManager()
        => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.HNetShare") ?? throw new InvalidOperationException("HNetCfg.HNetShare is not registered"))!;

    public static void DisableAll() => RunSta(() =>
    {
        var mgr = NewManager();
        foreach (var c in (IEnumerable)Prop(mgr, "EnumEveryConnection")!)
        {
            try
            {
                var cfg = Prop(mgr, "INetSharingConfigurationForINetConnection", c)!;
                if (Prop(cfg, "SharingEnabled") is bool on && on) Call(cfg, "DisableSharing");
            }
            catch { /* not every connection is shareable */ }
        }
    });

    public static void DisableAllSafe()
    {
        try { DisableAll(); }
        catch (Exception ex)
        {
            Log.Info("DisableAll COM failed: " + ex.Message);
            try { IcsPowerShell.Disable(); } catch (Exception e2) { Log.Info("DisableAll PS failed: " + e2.Message); }
        }
    }

    public static void Enable(string publicGuid, string privateGuid) => RunSta(() =>
    {
        var mgr = NewManager();
        object? pub = null, prv = null;
        foreach (var c in (IEnumerable)Prop(mgr, "EnumEveryConnection")!)
        {
            try
            {
                var props = Prop(mgr, "NetConnectionProps", c)!;
                var guid = Prop(props, "Guid") as string;
                if (string.Equals(guid, publicGuid, StringComparison.OrdinalIgnoreCase)) pub = c;
                if (string.Equals(guid, privateGuid, StringComparison.OrdinalIgnoreCase)) prv = c;
            }
            catch { }
        }
        if (pub == null) throw new InvalidOperationException("Public connection not found by ICS.");
        if (prv == null) throw new InvalidOperationException("Private connection not found by ICS.");
        Call(Prop(mgr, "INetSharingConfigurationForINetConnection", pub)!, "EnableSharing", 0); // ICSSHARINGTYPE_PUBLIC
        Call(Prop(mgr, "INetSharingConfigurationForINetConnection", prv)!, "EnableSharing", 1); // ICSSHARINGTYPE_PRIVATE
    });
}

/// <summary>Fallback that drives the same COM object through Windows PowerShell.</summary>
internal static class IcsPowerShell
{
    private const string Common = @"
$ErrorActionPreference='Stop'
$m = New-Object -ComObject HNetCfg.HNetShare
function Find-Conn($g){ foreach($c in $m.EnumEveryConnection){ if($m.NetConnectionProps.Invoke($c).Guid -eq $g){ return $c } } return $null }
foreach($c in $m.EnumEveryConnection){ try { $cfg=$m.INetSharingConfigurationForINetConnection.Invoke($c); if($cfg.SharingEnabled){ $cfg.DisableSharing() } } catch {} }
";

    public static void Disable() => Run(Common);

    public static void Enable(string pub, string prv)
    {
        var guid = new Regex(@"^\{[0-9A-Fa-f\-]{36}\}$");
        if (!guid.IsMatch(pub) || !guid.IsMatch(prv)) throw new ArgumentException("bad adapter id");
        Run(Common + $@"
$p = Find-Conn '{pub}'; $v = Find-Conn '{prv}'
if(-not $p){{ throw 'public connection not found' }}
if(-not $v){{ throw 'private connection not found' }}
$m.INetSharingConfigurationForINetConnection.Invoke($p).EnableSharing(0)
$m.INetSharingConfigurationForINetConnection.Invoke($v).EnableSharing(1)
");
    }

    private static void Run(string script)
    {
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var (code, output) = Cmd.Run("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {enc}", 40000);
        if (code != 0) throw new InvalidOperationException("ICS (PowerShell) failed: " + output.Trim());
    }
}

/// <summary>
/// Crash-proof cleanup. Reverts everything recorded in the persisted SessionState.
/// Called on stop, ProcessExit, session end, unhandled exceptions, by the external watchdog
/// process and at the next startup.
/// </summary>
public static class SafeCleanup
{
    public static void RunFromState(bool startupRecovery = false, int ownerPidFilter = 0)
    {
        Mutex? m = null;
        bool got = false;
        try
        {
            m = new Mutex(false, @"Global\NetBridge_imonz_Cleanup");
            try { got = m.WaitOne(25000); } catch (AbandonedMutexException) { got = true; }
            if (!got) return;

            var st = StateStore.Load();
            if (st == null || !st.Active) return;
            if (ownerPidFilter != 0 && st.OwnerPid != ownerPidFilter) return;
            if (startupRecovery && st.OwnerPid != 0 && st.OwnerPid != Environment.ProcessId && IsNetBridgeAlive(st.OwnerPid)) return;

            Log.Info("Cleanup: start");
            Step("tun2socks", TunBridgeService.KillOrphans);
            Step("routes", () => RouteManager.RemoveAll(st));
            if (st.IcsEnabled || st.TetheringStartedByUs) Step("ics", IcsCom.DisableAllSafe);
            if (st.TetheringStartedByUs) Step("tethering", StopTetheringBlocking);

            foreach (var b in st.Dns) Step("dns " + b.Adapter, () => RestoreDns(b));
            foreach (var b in st.Mtu) Step("mtu " + b.Adapter, () => Cmd.Run("netsh", $"interface ipv4 set subinterface \"{b.Adapter}\" mtu={b.Mtu} store=active"));
            foreach (var b in st.Ip) Step("ip " + b.Adapter, () => RestoreIp(b));

            if (st.Reg != null)
                Step("registry", () =>
                {
                    using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\icssvc\Settings", true);
                    if (k == null) return;
                    if (st.Reg.HadPeerless) k.SetValue("PeerlessTimeoutEnabled", st.Reg.Peerless, RegistryValueKind.DWord);
                    else k.DeleteValue("PeerlessTimeoutEnabled", false);
                });

            foreach (var s in Enumerable.Reverse(st.Services))
                Step("service " + s.Name, () => RestoreService(s));

            Step("workdir", TunBridgeService.TryDeleteWorkDir);
            StateStore.Clear();
            Log.Info("Cleanup: done");
        }
        catch (Exception ex) { Log.Info("Cleanup failed: " + ex); }
        finally
        {
            if (got) { try { m?.ReleaseMutex(); } catch { } }
            m?.Dispose();
        }
    }

    private static void Step(string name, Action a)
    {
        try { a(); }
        catch (Exception ex) { Log.Info($"Cleanup step '{name}' failed: {ex.Message}"); }
    }

    private static bool IsNetBridgeAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            using var me = Process.GetCurrentProcess();
            return !p.HasExited && string.Equals(p.ProcessName, me.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void StopTetheringBlocking()
    {
        var t = Task.Run(async () =>
        {
            var profile = WinNet.NetworkInformation.GetInternetConnectionProfile()
                          ?? WinNet.NetworkInformation.GetConnectionProfiles().FirstOrDefault();
            if (profile == null) return;
            var mgr = WinOps.NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            if (mgr.TetheringOperationalState == WinOps.TetheringOperationalState.On)
                await mgr.StopTetheringAsync();
        });
        t.Wait(15000);
    }

    private static void RestoreDns(DnsBackup b)
    {
        if (NetUtil.FindByName(b.Adapter) == null) return;
        if (b.Dhcp || b.Servers.Count == 0)
        {
            Cmd.Run("netsh", b.Dhcp
                ? $"interface ipv4 set dnsservers name=\"{b.Adapter}\" source=dhcp"
                : $"interface ipv4 delete dnsservers name=\"{b.Adapter}\" all");
            return;
        }
        Cmd.Run("netsh", $"interface ipv4 set dnsservers name=\"{b.Adapter}\" static {b.Servers[0]} primary validate=no");
        for (int i = 1; i < b.Servers.Count; i++)
            Cmd.Run("netsh", $"interface ipv4 add dnsservers name=\"{b.Adapter}\" address={b.Servers[i]} index={i + 1} validate=no");
    }

    private static void RestoreIp(IpBackup b)
    {
        if (NetUtil.FindByName(b.Adapter) == null) return;
        if (b.Dhcp || string.IsNullOrEmpty(b.Ip))
            Cmd.Run("netsh", $"interface ip set address name=\"{b.Adapter}\" source=dhcp");
        else
            Cmd.Run("netsh", $"interface ip set address name=\"{b.Adapter}\" static {b.Ip} {b.Mask ?? "255.255.255.0"} {(string.IsNullOrEmpty(b.Gateway) ? "" : b.Gateway)}".TrimEnd());
    }

    private static void RestoreService(ServiceBackup b)
    {
        using var sc = new ServiceController(b.Name);
        if (!b.WasRunning && sc.Status == ServiceControllerStatus.Running)
        {
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
        }
        if (b.WasDisabled) Cmd.Run("sc.exe", $"config {b.Name} start= disabled");
    }
}
