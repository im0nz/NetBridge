using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NetBridge.Models;

public enum SourceKind { Adapter, Proxy }
public enum VerifyState { Unknown, Checking, Ok, Failed }
public enum ProxyScheme { Socks5, Http }

public sealed class UserException : Exception
{
    public UserException(string message) : base(message) { }
}

/// <summary>A detected internet source: a VPN adapter or an adapter-less local proxy.</summary>
public sealed partial class VpnSource : ObservableObject
{
    public string Id { get; set; } = "";
    public SourceKind Kind { get; set; }
    public string DisplayName { get; set; } = "";
    public string Details { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public ImageSource? Icon { get; set; }

    // Adapter sources
    public string AdapterId { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public int AdapterIndex { get; set; }
    public string LocalIp { get; set; } = "";

    // Proxy sources
    public int ProxyPort { get; set; }
    public ProxyScheme Scheme { get; set; }
    public int OwnerPid { get; set; }

    [ObservableProperty] private VerifyState state = VerifyState.Unknown;
    [ObservableProperty] private string exitInfo = "";

    public void Touch() => OnPropertyChanged(nameof(State));
}

public sealed class ClientInfo
{
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Host { get; set; } = "";
    public string UpText { get; set; } = "—";
    public string DownText { get; set; } = "—";
    public string Display => string.IsNullOrWhiteSpace(Host) ? (string.IsNullOrEmpty(Ip) ? Mac : Ip) : $"{Host}  ({Ip})";
    public string Sub => string.IsNullOrEmpty(Ip) ? Mac : $"{Ip} · {Mac}";
}

public sealed class NicChoice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Display { get; set; } = "";
}

public sealed record DnsPreset(string Key, string Name, string? Primary, string? Secondary, bool DirectRoute = false);

public static class DnsPresets
{
    public static readonly DnsPreset Default = new("default", "Default / پیش‌فرض (no change)", null, null);

    public static readonly IReadOnlyList<DnsPreset> All = new List<DnsPreset>
    {
        Default,
        new("radar", "Radar Game", "10.202.10.10", "10.202.10.11", true),
        new("electro", "Electro", "78.157.42.100", "78.157.42.101"),
        new("shecan", "Shecan", "178.22.122.100", "185.51.200.2"),
        new("403", "403.online", "10.202.10.202", "10.202.10.102", true),
        new("begzar", "Begzar", "185.55.226.26", "185.55.225.25"),
        new("cloudflare", "Cloudflare (1.1.1.1)", "1.1.1.1", "1.0.0.1"),
        new("google", "Google (8.8.8.8)", "8.8.8.8", "8.8.4.4"),
        new("custom", "Custom / دلخواه", null, null),
    };

    public static DnsPreset ByKey(string? key) => All.FirstOrDefault(p => p.Key == key) ?? Default;
}

public sealed class Preset
{
    public string Name { get; set; } = "";
    public string Ssid { get; set; } = "";
    public string PasswordProtected { get; set; } = "";
    public string SourceId { get; set; } = "";
    public bool IsHotspot { get; set; } = true;
    public string DnsKey { get; set; } = "default";
    public string CustomDns1 { get; set; } = "";
    public string CustomDns2 { get; set; } = "";
    public int BandIndex { get; set; }
}

public sealed class AppSettings
{
    public string Language { get; set; } = "fa";
    public bool ConsoleMode { get; set; }
    public bool KillSwitch { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public string Ssid { get; set; } = "NetBridge";
    public string PasswordProtected { get; set; } = "";
    public bool IsHotspot { get; set; } = true;
    public string DnsKey { get; set; } = "default";
    public string CustomDns1 { get; set; } = "";
    public string CustomDns2 { get; set; } = "";
    public int BandIndex { get; set; }
    public string LanAdapterId { get; set; } = "";
    public int Mtu { get; set; } = 1450;
    public List<Preset> Presets { get; set; } = new();
}
