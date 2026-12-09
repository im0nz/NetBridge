using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NetBridge.Services;

public sealed record ReleaseInfo(Version Version, string Tag, string DownloadUrl, string? Sha256, string Notes, long Size);

/// <summary>Checks GitHub Releases, downloads the new single-file exe and swaps it in via a tiny batch script.</summary>
public sealed class GitHubUpdaterService
{
    private const string Api = "https://api.github.com/repos/imonz/NetBridge/releases/latest";

    public static Version Current
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0, 0);
            return Normalize(v);
        }
    }

    private static Version Normalize(Version v) => new(Math.Max(v.Major, 0), Math.Max(v.Minor, 0), Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    private static HttpClient NewClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("NetBridge-Updater/" + Current);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>Returns the release if it is newer than the running version, otherwise null.</summary>
    public async Task<ReleaseInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var http = NewClient();
        using var resp = await http.GetAsync(Api, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed)) return null;
        var ver = Normalize(parsed);
        if (ver <= Current) return null;

        string? url = null, sha = null; long size = 0;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            url = a.GetProperty("browser_download_url").GetString();
            size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
            {
                var ds = d.GetString() ?? "";
                if (ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = ds[7..];
            }
            if (name.Equals("NetBridge.exe", StringComparison.OrdinalIgnoreCase)) break;
        }
        if (url == null) return null;
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        return new ReleaseInfo(ver, tag, url, sha, notes, size);
    }

    public async Task<string> DownloadAsync(ReleaseInfo rel, IProgress<double>? progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "NetBridge_imonz", "update");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "NetBridge.new.exe");
        if (File.Exists(file)) File.Delete(file);

        using var http = NewClient();
        http.Timeout = TimeSpan.FromMinutes(10);
        using var resp = await http.GetAsync(rel.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? rel.Size;

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(file))
        {
            var buf = new byte[81920];
            long read = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                read += n;
                if (total > 0) progress?.Report((double)read / total);
            }
        }

        if (!string.IsNullOrEmpty(rel.Sha256))
        {
            await using var fs = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!hash.Equals(rel.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                throw new InvalidOperationException("Checksum mismatch — download discarded.");
            }
        }
        return file;
    }

    /// <summary>Starts a hidden batch script that waits for this process to exit, swaps the exe and relaunches it.</summary>
    public void ApplyAndRestart(string newExe)
    {
        var target = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown process path");
        var bat = Path.Combine(Path.GetDirectoryName(newExe)!, "apply_update.bat");
        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("chcp 65001 >nul");
        script.AppendLine($"set \"PID={Environment.ProcessId}\"");
        script.AppendLine($"set \"TARGET={target}\"");
        script.AppendLine($"set \"NEWFILE={newExe}\"");
        script.AppendLine("set /a TRIES=0");
        script.AppendLine(":wait");
        script.AppendLine("tasklist /FI \"PID eq %PID%\" /FO CSV /NH 2>nul | find \"\"\"%PID%\"\"\" >nul");
        script.AppendLine("if not errorlevel 1 ( timeout /t 1 /nobreak >nul & goto wait )");
        script.AppendLine(":copy");
        script.AppendLine("copy /y \"%NEWFILE%\" \"%TARGET%\" >nul 2>&1");
        script.AppendLine("if errorlevel 1 (");
        script.AppendLine("  set /a TRIES+=1");
        script.AppendLine("  if %TRIES% GEQ 40 goto done");
        script.AppendLine("  timeout /t 1 /nobreak >nul");
        script.AppendLine("  goto copy");
        script.AppendLine(")");
        script.AppendLine("del \"%NEWFILE%\" >nul 2>&1");
        script.AppendLine(":done");
        script.AppendLine("start \"\" \"%TARGET%\"");
        script.AppendLine("(goto) 2>nul & del \"%~f0\"");
        File.WriteAllText(bat, script.ToString(), new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{bat}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }
}
