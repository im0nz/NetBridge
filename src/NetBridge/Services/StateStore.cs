using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace NetBridge.Services;

public sealed class RouteRec { public string Dest { get; set; } = ""; public string Mask { get; set; } = ""; public string Gateway { get; set; } = ""; public int IfIndex { get; set; } }
public sealed class DnsBackup { public string Adapter { get; set; } = ""; public bool Dhcp { get; set; } = true; public List<string> Servers { get; set; } = new(); }
public sealed class MtuBackup { public string Adapter { get; set; } = ""; public int Mtu { get; set; } }
public sealed class IpBackup { public string Adapter { get; set; } = ""; public bool Dhcp { get; set; } = true; public string? Ip { get; set; } public string? Mask { get; set; } public string? Gateway { get; set; } }
public sealed class ServiceBackup { public string Name { get; set; } = ""; public bool WasDisabled { get; set; } public bool WasRunning { get; set; } }
public sealed class RegBackup { public bool HadPeerless { get; set; } public int Peerless { get; set; } }

/// <summary>
/// Everything NetBridge changed on the system. It is persisted after every change so a crash,
/// kill, reboot or the external watchdog can always revert the machine to its original state.
/// </summary>
public sealed class SessionState
{
    public bool Active { get; set; }
    public int OwnerPid { get; set; }
    public string Mode { get; set; } = "";
    public int TunPid { get; set; }
    public bool IcsEnabled { get; set; }
    public bool TetheringStartedByUs { get; set; }
    public List<RouteRec> Routes { get; set; } = new();
    public List<DnsBackup> Dns { get; set; } = new();
    public List<MtuBackup> Mtu { get; set; } = new();
    public List<IpBackup> Ip { get; set; } = new();
    public List<ServiceBackup> Services { get; set; } = new();
    public RegBackup? Reg { get; set; }

    /// <summary>Thread-safe mutate + persist.</summary>
    public void Mutate(Action<SessionState> change)
    {
        lock (this) { change(this); }
        StateStore.Save(this);
    }
}

public static class StateStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
    private static string Dir => Log.Dir;
    private static string FilePath => Path.Combine(Dir, "state.json");

    public static void Save(SessionState st)
    {
        try
        {
            string json;
            lock (st) { json = JsonSerializer.Serialize(st, Opt); }
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, true);
            }
        }
        catch (Exception ex) { Log.Info("StateStore.Save: " + ex.Message); }
    }

    public static SessionState? Load()
    {
        try
        {
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return null;
                return JsonSerializer.Deserialize<SessionState>(File.ReadAllText(FilePath));
            }
        }
        catch (Exception ex) { Log.Info("StateStore.Load: " + ex.Message); return null; }
    }

    public static void Clear()
    {
        try { lock (Gate) { if (File.Exists(FilePath)) File.Delete(FilePath); } } catch { }
    }
}
