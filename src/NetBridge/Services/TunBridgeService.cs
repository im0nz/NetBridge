using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using NetBridge.Models;

namespace NetBridge.Services;

/// <summary>
/// Bridges an adapter-less SOCKS5/HTTP proxy to a real virtual interface:
/// wintun.dll + tun2socks.exe are extracted to %TEMP%\NetBridge_imonz, tun2socks creates the
/// "NetBridge-TUN" adapter, and split default routes send traffic into it. Traffic of the proxy
/// process itself is pinned to the physical gateway with /32 routes (loop prevention).
/// </summary>
public sealed class TunBridgeService : IDisposable
{
    public const string TunName = "NetBridge-TUN";
    public const string TunIp = "10.255.77.1";
    public static string WorkDir => Path.Combine(Path.GetTempPath(), "NetBridge_imonz");

    private Process? _proc;
    private NativeMethods.KillOnCloseJob? _job;
    private CancellationTokenSource? _cts;
    private SessionState? _state;
    private VpnSource? _src;
    private string? _gateway;
    private int _gatewayIf;
    private readonly HashSet<string> _bypassed = new();
    private readonly Queue<string> _log = new();

    public event Action<string>? Faulted;
    public bool IsRunning => _proc is { HasExited: false };
    public string LastLog { get { lock (_log) return string.Join(" | ", _log); } }

    public async Task<NetworkInterface> StartAsync(VpnSource proxy, SessionState state, CancellationToken ct = default)
    {
        _state = state;
        _src = proxy;
        _bypassed.Clear();

        KillOrphans();
        Directory.CreateDirectory(WorkDir);
        var exe = Path.Combine(WorkDir, "tun2socks.exe");
        Extract("wintun.dll", Path.Combine(WorkDir, "wintun.dll"));
        Extract("tun2socks.exe", exe);

        var phys = NetUtil.GetPhysicalGatewayInterface(out _gateway);
        if (phys == null || _gateway == null)
            throw new UserException("No physical network with a default gateway was found.");
        _gatewayIf = NetUtil.GetIfIndex(phys);

        var scheme = proxy.Scheme == ProxyScheme.Socks5 ? "socks5" : "http";
        var psi = new ProcessStartInfo(exe, $"-device tun://{TunName} -proxy {scheme}://127.0.0.1:{proxy.ProxyPort} -loglevel warn")
        {
            WorkingDirectory = WorkDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("tun2socks failed to start");
        _proc.OutputDataReceived += (_, e) => Push(e.Data);
        _proc.ErrorDataReceived += (_, e) => Push(e.Data);
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
        _job = new NativeMethods.KillOnCloseJob();
        _job.Add(_proc);
        state.Mutate(s => s.TunPid = _proc.Id);

        // wait for the Wintun adapter to appear
        NetworkInterface? tun = null;
        for (int i = 0; i < 80; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_proc.HasExited) throw new InvalidOperationException("tun2socks exited: " + LastLog);
            tun = NetUtil.FindByName(TunName);
            if (tun != null && NetUtil.GetIfIndex(tun) > 0) break;
            tun = null;
            await Task.Delay(250, ct);
        }
        if (tun == null) throw new InvalidOperationException("TUN adapter did not appear. " + LastLog);
        int idx = NetUtil.GetIfIndex(tun);

        var (c1, o1) = await Cmd.RunAsync("netsh", $"interface ip set address name=\"{TunName}\" source=static addr={TunIp} mask=255.255.255.0 gateway=none");
        if (c1 != 0) throw new InvalidOperationException("Could not configure TUN address: " + o1.Trim());
        await Cmd.RunAsync("netsh", $"interface ipv4 set interface name=\"{TunName}\" metric=1");

        for (int i = 0; i < 40; i++)
        {
            var cur = NetUtil.FindByName(TunName);
            if (cur != null && NetUtil.GetIPv4(cur) == TunIp) { tun = cur; break; }
            await Task.Delay(250, ct);
        }

        // 1) pin the proxy's own upstream connections to the physical gateway (prevents routing loops)
        await Task.Run(AddBypassRoutes, ct);

        // 2) split-default routes into the TUN
        bool r1 = await Task.Run(() => RouteManager.Add(state, "0.0.0.0", "128.0.0.0", TunIp, idx), ct);
        bool r2 = await Task.Run(() => RouteManager.Add(state, "128.0.0.0", "128.0.0.0", TunIp, idx), ct);
        if (!r1 || !r2) throw new InvalidOperationException("Could not add routes to the TUN adapter.");

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => MonitorAsync(_cts.Token));
        return NetUtil.FindByName(TunName) ?? tun;
    }

    private void AddBypassRoutes()
    {
        if (_state == null || _src == null || _gateway == null) return;
        try
        {
            var rows = NetUtil.GetTcpRows();
            var pids = new HashSet<int>(rows.Where(r => r.State == 2 && r.LocalPort == _src.ProxyPort).Select(r => r.Pid));
            if (_src.OwnerPid != 0) pids.Add(_src.OwnerPid);

            foreach (var r in rows.Where(r => r.State == 5 && pids.Contains(r.Pid) && NetUtil.IsRoutableRemote(r.Remote)))
            {
                var ip = r.Remote.ToString();
                if (!_bypassed.Add(ip)) continue;
                if (!RouteManager.Add(_state, ip, "255.255.255.255", _gateway, _gatewayIf))
                    _bypassed.Remove(ip);
            }
        }
        catch (Exception ex) { Log.Info("bypass: " + ex.Message); }
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct);
                if (_proc == null || _proc.HasExited)
                {
                    Faulted?.Invoke("tun2socks stopped: " + LastLog);
                    return;
                }
                AddBypassRoutes();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Info("tun monitor: " + ex.Message); }
        }
    }

    public Task StopAsync() => Task.Run(() =>
    {
        try { _cts?.Cancel(); } catch { }
        try
        {
            if (_proc != null && !_proc.HasExited) { _proc.Kill(true); _proc.WaitForExit(3000); }
        }
        catch { }
        _proc = null;
        _job?.Dispose();
        _job = null;
        if (_state != null) RouteManager.RemoveAll(_state);
        _bypassed.Clear();
    });

    private void Push(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_log) { _log.Enqueue(line.Trim()); while (_log.Count > 6) _log.Dequeue(); }
        Log.Info("tun2socks: " + line);
    }

    private static void Extract(string resource, string dest)
    {
        var asm = typeof(TunBridgeService).Assembly;
        using var s = asm.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"'{resource}' is not embedded in this build. Run tools/fetch-native.ps1 and rebuild.");
        if (File.Exists(dest) && new FileInfo(dest).Length == s.Length) return;
        using var f = File.Create(dest);
        s.CopyTo(f);
    }

    public static void KillOrphans()
    {
        foreach (var p in Process.GetProcessesByName("tun2socks"))
        {
            try
            {
                var path = NetUtil.GetProcessPath(p.Id);
                if (path != null && path.StartsWith(WorkDir, StringComparison.OrdinalIgnoreCase))
                {
                    p.Kill(true);
                    p.WaitForExit(3000);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    public static void TryDeleteWorkDir()
    {
        try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); } catch { }
    }

    public void Dispose()
    {
        try { StopAsync().Wait(5000); } catch { }
    }
}
