using System.Collections.Generic;
using System.ComponentModel;

namespace NetBridge.Services;

/// <summary>Tiny Persian/English localizer. Bind with {Binding L[Key]}.</summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public static Localizer Instance { get; } = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _lang = "fa";
    public string Language
    {
        get => _lang;
        set
        {
            if (_lang == value) return;
            _lang = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        }
    }

    public bool IsFa => _lang == "fa";
    public string this[string key] => D.TryGetValue(key, out var v) ? (IsFa ? v.Fa : v.En) : key;
    public string Fmt(string key, params object[] args) => string.Format(this[key], args);

    private static readonly Dictionary<string, (string Fa, string En)> D = new()
    {
        ["ConsoleMode"] = ("حالت کنسول", "Console Mode"),
        ["KillSwitch"] = ("کیل‌سوییچ", "Kill-Switch"),
        ["Update"] = ("به‌روزرسانی", "Update"),
        ["UpToDate"] = ("نسخه شما به‌روز است", "You are up to date"),
        ["UpdateConfirm"] = ("نسخه {0} آماده است. دانلود و راه‌اندازی مجدد؟", "Version {0} is available. Download and restart?"),
        ["UpdateDownloading"] = ("در حال دانلود به‌روزرسانی…", "Downloading update…"),
        ["UpdateFailed"] = ("به‌روزرسانی ناموفق بود", "Update failed"),
        ["SourceTitle"] = ("منبع اینترنت (VPN / پروکسی)", "Internet source (VPN / Proxy)"),
        ["Refresh"] = ("بازخوانی", "Refresh"),
        ["NoSources"] = ("هیچ VPN یا پروکسی فعالی پیدا نشد. یکی را روشن کنید و «بازخوانی» بزنید.", "No active VPN or proxy found. Turn one on, then press Refresh."),
        ["Verified"] = ("تأیید شد", "Verified"),
        ["Checking"] = ("در حال بررسی", "Checking"),
        ["Failed"] = ("ناموفق", "Failed"),
        ["Unverified"] = ("بررسی نشده", "Not checked"),
        ["DestTitle"] = ("مقصد اشتراک‌گذاری", "Share to"),
        ["Hotspot"] = ("هات‌اسپات Wi‑Fi", "Wi‑Fi Hotspot"),
        ["Lan"] = ("کابل LAN", "LAN Cable"),
        ["Ssid"] = ("نام شبکه (SSID)", "Network name (SSID)"),
        ["Password"] = ("رمز عبور (۸ تا ۶۳ کاراکتر)", "Password (8–63 chars)"),
        ["Band"] = ("باند", "Band"),
        ["LanAdapter"] = ("کارت شبکه LAN", "LAN adapter"),
        ["NoLan"] = ("کارت شبکه LAN مناسبی پیدا نشد", "No suitable LAN adapter found"),
        ["Dns"] = ("DNS هوشمند (ضد تحریم / گیمینگ)", "Smart DNS (anti-sanction / gaming)"),
        ["DnsPrimary"] = ("DNS اول", "Primary DNS"),
        ["DnsSecondary"] = ("DNS دوم", "Secondary DNS"),
        ["Presets"] = ("پریست‌ها", "Quick presets"),
        ["PresetHint"] = ("نام پریست…", "Preset name…"),
        ["Save"] = ("ذخیره", "Save"),
        ["Delete"] = ("حذف", "Delete"),
        ["Start"] = ("شروع اشتراک‌گذاری", "START SHARING"),
        ["Stop"] = ("توقف اشتراک‌گذاری", "STOP SHARING"),
        ["Idle"] = ("آماده", "Idle"),
        ["Verifying"] = ("در حال بررسی اتصال منبع…", "Verifying the source connection…"),
        ["StartingTun"] = ("راه‌اندازی پل TUN برای پروکسی…", "Starting TUN bridge for the proxy…"),
        ["ConfiguringNet"] = ("تنظیم DNS و شبکه…", "Configuring DNS & network…"),
        ["StartingHotspot"] = ("روشن کردن هات‌اسپات…", "Starting hotspot…"),
        ["EnablingIcs"] = ("فعال‌سازی اشتراک‌گذاری (ICS)…", "Enabling sharing (ICS)…"),
        ["Sharing"] = ("اشتراک‌گذاری فعال است", "Sharing is active"),
        ["Dropped"] = ("منبع قطع شد — اشتراک متوقف شد تا IP واقعی لو نرود", "Source dropped — sharing paused so your real IP never leaks"),
        ["Stopping"] = ("در حال پاک‌سازی و بازگردانی تنظیمات…", "Cleaning up and restoring settings…"),
        ["Devices"] = ("دستگاه‌های متصل", "Connected devices"),
        ["NoDevices"] = ("دستگاهی متصل نیست", "No devices connected"),
        ["Down"] = ("دانلود", "Down"),
        ["Up"] = ("آپلود", "Up"),
        ["StartWithWindows"] = ("اجرا همراه ویندوز", "Start with Windows"),
        ["MinimizeToTray"] = ("کوچک شدن به سینی", "Minimize to tray"),
        ["LangButton"] = ("English", "فارسی"),
        ["DevelopedBy"] = ("توسعه‌دهنده:", "Developed by"),
        ["ErrNoSource"] = ("ابتدا یک منبع (VPN یا پروکسی) انتخاب کنید.", "Select a source (VPN or proxy) first."),
        ["ErrSsid"] = ("نام شبکه باید ۱ تا ۳۲ کاراکتر باشد.", "SSID must be 1–32 characters."),
        ["ErrPass"] = ("رمز عبور باید ۸ تا ۶۳ کاراکتر باشد.", "Password must be 8–63 characters."),
        ["ErrLan"] = ("یک کارت شبکه LAN انتخاب کنید.", "Select a LAN adapter."),
        ["ErrVerify"] = ("این منبع اینترنت کار نمی‌کند. VPN/پروکسی را بررسی کنید.", "This source has no working internet. Check the VPN/proxy."),
        ["ErrDns"] = ("آدرس DNS نامعتبر است.", "Invalid DNS address."),
        ["TrayShow"] = ("نمایش NetBridge", "Show NetBridge"),
        ["TrayExit"] = ("خروج", "Exit"),
        ["TrayHint"] = ("NetBridge در سینی سیستم در حال اجراست.", "NetBridge is still running in the tray."),
        ["TrayDropped"] = ("منبع قطع شد؛ اشتراک متوقف شد.", "Source dropped; sharing paused."),
        ["TrayResumed"] = ("منبع برگشت؛ اشتراک ادامه یافت.", "Source is back; sharing resumed."),
    };
}
