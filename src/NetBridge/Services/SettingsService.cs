using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetBridge.Models;

namespace NetBridge.Services;

public sealed class SettingsService
{
    private const string TaskName = "NetBridge_imonz";
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetBridge_imonz");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    public AppSettings Current { get; private set; } = new();

    public void Load()
    {
        try { if (File.Exists(FilePath)) Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings(); }
        catch (Exception ex) { Log.Info("settings load: " + ex.Message); Current = new AppSettings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, Opt));
        }
        catch (Exception ex) { Log.Info("settings save: " + ex.Message); }
    }

    // passwords are stored encrypted with DPAPI (current user)
    public static string Protect(string plain)
    {
        try { return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    public static string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    // "Start with Windows": an elevated app cannot use the HKCU Run key (UAC would block it), so use a
    // scheduled task that runs at logon with the highest privileges.
    public static bool IsStartupEnabled() => Cmd.Run("schtasks", $"/Query /TN \"{TaskName}\"").Code == 0;

    public static void SetStartup(bool enable)
    {
        if (enable)
        {
            var exe = Environment.ProcessPath ?? "";
            Cmd.Run("schtasks", $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F");
        }
        else Cmd.Run("schtasks", $"/Delete /TN \"{TaskName}\" /F");
    }
}
