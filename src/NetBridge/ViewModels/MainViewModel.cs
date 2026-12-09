using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetBridge.Models;
using NetBridge.Services;
using QRCoder;

namespace NetBridge.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly SettingsService _settings = new();
    private readonly VpnDetectorService _detector = new();
    private readonly TunBridgeService _tun = new();
    private readonly HotspotAndIcsService _net = new();
    private readonly ClientMonitorService _clients = new();
    private readonly KillSwitchService _kill = new();
    private readonly GitHubUpdaterService _updater = new();

    private SessionState? _state;
    private Process? _watchdog;
    private ReleaseInfo? _release;
    private VpnSource? _activeSource;
    private string? _privateId;
    private bool _initializing = true;
    private string _statusKey = "Idle";
    private string _statusExtra = "";

    private static readonly Brush BrushIdle = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0x9E)));
    private static readonly Brush BrushActive = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)));
    private static readonly Brush BrushBusy = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xA6, 0x23)));
    private static readonly Brush BrushBad = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x52, 0x52)));
    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public Localizer L => Localizer.Instance;
    public ObservableCollection<VpnSource> Sources { get; } = new();
    public ObservableCollection<ClientInfo> Clients { get; } = new();
    public ObservableCollection<NicChoice> LanAdapters { get; } = new();
    public ObservableCollection<string> PresetNames { get; } = new();
    public IReadOnlyList<DnsPreset> DnsOptions => DnsPresets.All;
    public IReadOnlyList<string> BandOptions { get; } = new[] { "Auto", "2.4 GHz", "5 GHz" };

    public event Action<bool, string>? SharingChanged;
    public event Action<string, string>? Notice;

    // ------------------------------------------------------------- state
    [ObservableProperty] private VpnSource? selectedSource;
    [ObservableProperty] private NicChoice? selectedLan;
    [ObservableProperty] private DnsPreset? selectedDns = DnsPresets.Default;
    [ObservableProperty] private string customDns1 = "";
    [ObservableProperty] private string customDns2 = "";
    [ObservableProperty] private int selectedBandIndex;
    [ObservableProperty] private string ssid = "NetBridge";
    [ObservableProperty] private string password = "";
    [ObservableProperty] private ImageSource? qrImage;
    [ObservableProperty] private string presetName = "";
    [ObservableProperty] private string? selectedPresetName;
    [ObservableProperty] private string error = "";
    [ObservableProperty] private string totalDownText = "0 B/s";
    [ObservableProperty] private string totalUpText = "0 B/s";
    [ObservableProperty] private bool updateAvailable;
    [ObservableProperty] private bool startWithWindows;
    [ObservableProperty] private bool minimizeToTray = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLanMode))]
    private bool isHotspotMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool isSharing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool isBusy;

    [ObservableProperty] private bool consoleMode;
    [ObservableProperty] private bool killSwitch = true;
    [ObservableProperty] private string statusKind = "idle";

    public bool IsLanMode { get => !IsHotspotMode; set { if (value) IsHotspotMode = false; } }
    public bool CanEdit => !IsSharing && !IsBusy;
    public bool CanToggle => !IsBusy;
    public bool IsCustomDns => SelectedDns?.Key == "custom";
    public bool HasNoSources => Sources.Count == 0;
    public bool HasNoClients => Clients.Count == 0;
    public bool HasNoLan => LanAdapters.Count == 0;
    public string ActionText => IsSharing ? L["Stop"] : L["Start"];
    public string StatusText => L[_statusKey] + _statusExtra;
    public string ClientsHeader => $"{L["Devices"]} ({Clients.Count})";
    public string UpdateText => _release != null ? $"{L["Update"]}  v{_release.Version.ToString(3)}" : L["Update"];
    public FlowDirection FlowDir => L.IsFa ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    public Brush StatusBrush => StatusKind switch { "active" => BrushActive, "busy" => BrushBusy, "dropped" or "error" => BrushBad, _ => BrushIdle };

    public MainViewModel()
    {
        Sources.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoSources));
        Clients.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(HasNoClients)); OnPropertyChanged(nameof(ClientsHeader)); };
        LanAdapters.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoLan));
        _clients.Updated += OnClientsUpdated;
        _kill.TrippedChanged += OnKillTripped;
        _tun.Faulted += msg => Dispatch(() => { if (IsSharing) { Error = msg; } });

        _settings.Load();
        var s = _settings.Current;
        L.Language = s.Language;
        ConsoleMode = s.ConsoleMode;
        KillSwitch = s.KillSwitch;
        MinimizeToTray = s.MinimizeToTray;
        Ssid = string.IsNullOrWhiteSpace(s.Ssid) ? "NetBridge" : s.Ssid;
        Password = SettingsService.Unprotect(s.PasswordProtected);
        if (Password.Length < 8) Password = RandomPassword();
        IsHotspotMode = s.IsHotspot;
        SelectedDns = DnsPresets.ByKey(s.DnsKey);
        CustomDns1 = s.CustomDns1; CustomDns2 = s.CustomDns2;
        SelectedBandIndex = s.BandIndex;
        RefreshPresetNames();
        UpdateQr();
        _initializing = false;
    }

    public async Task InitializeAsync()
    {
        LoadLanAdapters();
        var keep = _settings.Current.LanAdapterId;
        SelectedLan = LanAdapters.FirstOrDefault(a => a.Id == keep) ?? LanAdapters.FirstOrDefault();
        _ = Task.Run(() =>
        {
            bool on = SettingsService.IsStartupEnabled();
            Dispatch(() => { _initializing = true; StartWithWindows = on; _initializing = false; });
        });
        await RefreshAsync();
        _ = CheckUpdateAsync(true);
    }

    // ------------------------------------------------------------- helpers
    private static void Dispatch(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    private static string RandomPassword()
    {
        const string chars = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var bytes = RandomNumberGenerator.GetBytes(10);
        return new string(bytes.Select(b => chars[b % chars.Length]).ToArray());
    }

    private void SetStatus(string key, string extra = "", string kind = "busy")
    {
        _statusKey = key; _statusExtra = extra; StatusKind = kind;
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnStatusKindChanged(string value) => OnPropertyChanged(nameof(StatusBrush));
    partial void OnSelectedDnsChanged(DnsPreset? value) { OnPropertyChanged(nameof(IsCustomDns)); Persist(); }
    partial void OnCustomDns1Changed(string value) => Persist();
    partial void OnCustomDns2Changed(string value) => Persist();
    partial void OnSelectedBandIndexChanged(int value) => Persist();
    partial void OnConsoleModeChanged(bool value) => Persist();
    partial void OnKillSwitchChanged(bool value) => Persist();
    partial void OnMinimizeToTrayChanged(bool value) => Persist();
    partial void OnSsidChanged(string value) { UpdateQr(); Persist(); }
    partial void OnPasswordChanged(string value) { UpdateQr(); Persist(); }
    partial void OnSelectedLanChanged(NicChoice? value) => Persist();
    partial void OnIsHotspotModeChanged(bool value) { if (!value) LoadLanAdapters(); Persist(); }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_initializing) return;
        Task.Run(() => SettingsService.SetStartup(value));
    }

    partial void OnSelectedSourceChanged(VpnSource? value)
    {
        if (value != null && value.State == VerifyState.Unknown && !IsSharing) _ = VerifyOneAsync(value);
    }

    partial void OnSelectedPresetNameChanged(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        PresetName = value;
        ApplyPreset(value);
    }

    private void Persist()
    {
        if (_initializing) return;
        var s = _settings.Current;
        s.Language = L.Language;
        s.ConsoleMode = ConsoleMode;
        s.KillSwitch = KillSwitch;
        s.MinimizeToTray = MinimizeToTray;
        s.Ssid = Ssid;
        s.PasswordProtected = SettingsService.Protect(Password);
        s.IsHotspot = IsHotspotMode;
        s.DnsKey = SelectedDns?.Key ?? "default";
        s.CustomDns1 = CustomDns1; s.CustomDns2 = CustomDns2;
        s.BandIndex = SelectedBandIndex;
        s.LanAdapterId = SelectedLan?.Id ?? s.LanAdapterId;
        _settings.Save();
    }

    private void UpdateQr()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Ssid) || Password.Length < 8) { QrImage = null; return; }
            var payload = new PayloadGenerator.WiFi(Ssid, Password, PayloadGenerator.WiFi.Authentication.WPA).ToString();
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(12);
            var bi = new BitmapImage();
            using var ms = new MemoryStream(png);
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            QrImage = bi;
        }
        catch { QrImage = null; }
    }

    private void LoadLanAdapters()
    {
        try
        {
            var def = NetUtil.GetPhysicalGatewayInterface(out _);
            var keep = SelectedLan?.Id ?? _settings.Current.LanAdapterId;
            LanAdapters.Clear();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!NetUtil.IsLanCandidate(ni)) continue;
                if (def != null && ni.Id == def.Id) continue;                    // never touch the PC's own internet link
                if (SelectedSource?.AdapterId == ni.Id) continue;
                LanAdapters.Add(new NicChoice { Id = ni.Id, Name = ni.Name, Display = $"{ni.Name} — {ni.Description} ({ni.OperationalStatus})" });
            }
            SelectedLan = LanAdapters.FirstOrDefault(a => a.Id == keep) ?? LanAdapters.FirstOrDefault();
        }
        catch (Exception ex) { Log.Info("LoadLan: " + ex.Message); }
    }

    // ------------------------------------------------------------- scan / verify
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsSharing || IsBusy) return;
        Error = "";
        try
        {
            var keep = SelectedSource?.Id;
            var list = await _detector.ScanAsync(CancellationToken.None);
            Sources.Clear();
            foreach (var s in list) { s.State = VerifyState.Checking; Sources.Add(s); }
            SelectedSource = Sources.FirstOrDefault(s => s.Id == keep) ?? Sources.FirstOrDefault();
            await Task.WhenAll(Sources.ToList().Select(VerifyOneAsync));
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    private async Task VerifyOneAsync(VpnSource s)
    {
        s.State = VerifyState.Checking;
        var r = await _detector.VerifyAsync(s);
        ApplyVerify(s, r);
    }

    private static void ApplyVerify(VpnSource s, VerifyResult r)
    {
        s.State = r.Ok ? VerifyState.Ok : VerifyState.Failed;
        s.ExitInfo = r.Ok
            ? string.Join(" · ", new[] { r.ExitIp, r.Country, r.LatencyMs + " ms" }.Where(x => !string.IsNullOrEmpty(x)))
            : r.Error;
    }

    // ------------------------------------------------------------- start / stop
    [RelayCommand]
    private async Task ToggleShareAsync()
    {
        if (IsSharing) await StopAsync(); else await StartAsync();
    }

    private (string? D1, string? D2, bool Direct) ResolveDns(VpnSource src)
    {
        var p = SelectedDns ?? DnsPresets.Default;
        if (p.Key == "custom")
        {
            if (!IPAddress.TryParse(CustomDns1, out _)) throw new UserException(L["ErrDns"]);
            if (!string.IsNullOrWhiteSpace(CustomDns2) && !IPAddress.TryParse(CustomDns2, out _)) throw new UserException(L["ErrDns"]);
            return (CustomDns1.Trim(), string.IsNullOrWhiteSpace(CustomDns2) ? null : CustomDns2.Trim(), false);
        }
        if (p.Key == "default")
            return src.Kind == SourceKind.Proxy ? ("1.1.1.1", "1.0.0.1", false) : (null, null, false);
        return (p.Primary, p.Secondary, p.DirectRoute);
    }

    private async Task StartAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        Error = "";
        try
        {
            var src = SelectedSource ?? throw new UserException(L["ErrNoSource"]);
            if (IsHotspotMode)
            {
                if (string.IsNullOrWhiteSpace(Ssid) || Ssid.Length > 32) throw new UserException(L["ErrSsid"]);
                if (Password.Length < 8 || Password.Length > 63) throw new UserException(L["ErrPass"]);
            }
            else if (SelectedLan == null) throw new UserException(L["ErrLan"]);
            var dns = ResolveDns(src);

            SetStatus("Verifying");
            src.State = VerifyState.Checking;
            var vr = await _detector.VerifyAsync(src);
            ApplyVerify(src, vr);
            if (!vr.Ok) throw new UserException(L["ErrVerify"]);

            _state = new SessionState { Active = true, OwnerPid = Environment.ProcessId, Mode = IsHotspotMode ? "hotspot" : "lan" };
            StateStore.Save(_state);
            StartWatchdog();

            NetworkInterface pub;
            if (src.Kind == SourceKind.Proxy)
            {
                SetStatus("StartingTun");
                pub = await _tun.StartAsync(src, _state);
            }
            else pub = NetUtil.FindById(src.AdapterId) ?? NetUtil.FindByName(src.AdapterName)
                       ?? throw new UserException("VPN adapter not found.");

            SetStatus("ConfiguringNet");
            if (dns.D1 != null) await _net.ApplyDnsAsync(pub, dns.D1, dns.D2, dns.Direct, _state);
            int mtu = _settings.Current.Mtu;
            if (ConsoleMode)
            {
                await _net.EnableConsoleModeAsync(_state);
                await _net.ApplyMtuAsync(pub, mtu, _state);
            }

            NetworkInterface priv;
            if (IsHotspotMode)
            {
                SetStatus("StartingHotspot");
                await _net.StartTetheringAsync(Ssid, Password, SelectedBandIndex, _state);
                priv = await _net.WaitHotspotInterfaceAsync();
            }
            else
            {
                priv = NetUtil.FindById(SelectedLan!.Id) ?? throw new UserException(L["ErrLan"]);
                _net.BackupIp(priv, _state);
            }
            if (ConsoleMode) await _net.ApplyMtuAsync(priv, mtu, _state);

            SetStatus("EnablingIcs");
            await _net.EnableIcsAsync(pub, priv, _state);

            _activeSource = src;
            _privateId = priv.Id;
            NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED);

            _clients.Start(IsHotspotMode, priv.Id, _net);
            var dnsCopy = dns;
            _kill.Start(_detector, src,
                () => src.Kind == SourceKind.Adapter || _tun.IsRunning,
                () => KillSwitch,
                () => Task.Run(() => _net.PauseIcs()),
                async () =>
                {
                    var p = src.Kind == SourceKind.Proxy
                        ? NetUtil.FindByName(TunBridgeService.TunName)
                        : NetUtil.FindById(src.AdapterId) ?? NetUtil.FindByName(src.AdapterName);
                    var v = NetUtil.FindById(_privateId);
                    if (p == null || v == null || _state == null) throw new InvalidOperationException("interfaces not ready");
                    if (dnsCopy.D1 != null) await _net.ApplyDnsAsync(p, dnsCopy.D1, dnsCopy.D2, dnsCopy.Direct, _state);
                    await _net.EnableIcsAsync(p, v, _state);
                });

            IsSharing = true;
            SetStatus("Sharing", IsHotspotMode ? $" — {Ssid}" : "", "active");
            SharingChanged?.Invoke(true, $"NetBridge — {src.DisplayName}");
        }
        catch (Exception ex)
        {
            Log.Info("Start failed: " + ex);
            Error = ex.Message;
            SetStatus("Idle", "", "error");
            await TeardownAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task StopAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { SetStatus("Stopping"); await TeardownAsync(); SetStatus("Idle", "", "idle"); }
        finally { IsBusy = false; }
    }

    private async Task TeardownAsync()
    {
        _kill.Stop();
        _clients.Stop();
        await _tun.StopAsync();
        await Task.Run(() => SafeCleanup.RunFromState(false, Environment.ProcessId));
        StopWatchdog();
        NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS);
        _state = null;
        _activeSource = null;
        IsSharing = false;
        Clients.Clear();
        TotalDownText = TotalUpText = "0 B/s";
        if (StatusKind != "error") SetStatus("Idle", "", "idle");
        SharingChanged?.Invoke(false, "NetBridge — idle");
    }

    /// <summary>Called when the app exits: always leaves the system clean.</summary>
    public async Task ShutdownAsync()
    {
        if (IsSharing || _state != null) await TeardownAsync();
        else await Task.Run(() => SafeCleanup.RunFromState(false, Environment.ProcessId));
    }

    // external watchdog: a second copy of this exe that waits for us to die and then cleans up
    private void StartWatchdog()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            _watchdog = Process.Start(new ProcessStartInfo(exe, $"--watchdog {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (Exception ex) { Log.Info("watchdog: " + ex.Message); }
    }

    private void StopWatchdog()
    {
        try { if (_watchdog is { HasExited: false }) _watchdog.Kill(true); } catch { }
        _watchdog = null;
    }

    // ------------------------------------------------------------- events from services
    private void OnClientsUpdated(IReadOnlyList<ClientInfo> list, double down, double up)
    {
        Dispatch(() =>
        {
            if (!IsSharing) return;
            Clients.Clear();
            foreach (var c in list) Clients.Add(c);
            TotalDownText = NetUtil.FormatRate(down);
            TotalUpText = NetUtil.FormatRate(up);
        });
    }

    private void OnKillTripped(bool tripped)
    {
        Dispatch(() =>
        {
            if (!IsSharing) return;
            if (tripped) { SetStatus("Dropped", "", "dropped"); Notice?.Invoke("NetBridge", L["TrayDropped"]); }
            else { SetStatus("Sharing", IsHotspotMode ? $" — {Ssid}" : "", "active"); Notice?.Invoke("NetBridge", L["TrayResumed"]); }
        });
    }

    // ------------------------------------------------------------- presets
    private void RefreshPresetNames()
    {
        PresetNames.Clear();
        foreach (var p in _settings.Current.Presets) PresetNames.Add(p.Name);
    }

    [RelayCommand]
    private void SavePreset()
    {
        var name = PresetName.Trim();
        if (name.Length == 0) return;
        var s = _settings.Current;
        s.Presets.RemoveAll(p => p.Name == name);
        s.Presets.Add(new Preset
        {
            Name = name, Ssid = Ssid, PasswordProtected = SettingsService.Protect(Password),
            SourceId = SelectedSource?.Id ?? "", IsHotspot = IsHotspotMode, DnsKey = SelectedDns?.Key ?? "default",
            CustomDns1 = CustomDns1, CustomDns2 = CustomDns2, BandIndex = SelectedBandIndex,
        });
        _settings.Save();
        RefreshPresetNames();
        SelectedPresetName = name;
    }

    [RelayCommand]
    private void DeletePreset()
    {
        var name = PresetName.Trim();
        _settings.Current.Presets.RemoveAll(p => p.Name == name);
        _settings.Save();
        RefreshPresetNames();
        SelectedPresetName = null;
        PresetName = "";
    }

    private void ApplyPreset(string name)
    {
        if (IsSharing) return;
        var p = _settings.Current.Presets.FirstOrDefault(x => x.Name == name);
        if (p == null) return;
        Ssid = p.Ssid;
        var pw = SettingsService.Unprotect(p.PasswordProtected);
        if (pw.Length >= 8) Password = pw;
        IsHotspotMode = p.IsHotspot;
        SelectedDns = DnsPresets.ByKey(p.DnsKey);
        CustomDns1 = p.CustomDns1; CustomDns2 = p.CustomDns2;
        SelectedBandIndex = p.BandIndex;
        var src = Sources.FirstOrDefault(s => s.Id == p.SourceId);
        if (src != null) SelectedSource = src;
    }

    // ------------------------------------------------------------- language / update
    [RelayCommand]
    private void ToggleLanguage()
    {
        L.Language = L.IsFa ? "en" : "fa";
        foreach (var s in Sources) s.Touch();
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ClientsHeader));
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(FlowDir));
        Persist();
    }

    public async Task CheckUpdateAsync(bool silent)
    {
        try
        {
            _release = await _updater.CheckAsync();
            UpdateAvailable = _release != null;
            OnPropertyChanged(nameof(UpdateText));
            if (!silent && _release == null) { SetStatus("UpToDate", "", IsSharing ? "active" : "idle"); }
        }
        catch (Exception ex) { Log.Info("update check: " + ex.Message); }
    }

    [RelayCommand]
    private async Task UpdateAsync()
    {
        try
        {
            if (_release == null) await CheckUpdateAsync(false);
            if (_release == null) return;
            var ask = MessageBox.Show(L.Fmt("UpdateConfirm", _release.Version.ToString(3)), "NetBridge",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) return;

            var progress = new Progress<double>(p => SetStatus("UpdateDownloading", $" {p:P0}"));
            var file = await _updater.DownloadAsync(_release, progress);
            await ShutdownAsync();
            _updater.ApplyAndRestart(file);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Info("update: " + ex);
            Error = L["UpdateFailed"] + ": " + ex.Message;
        }
    }
}
