using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PipeDown.Services;

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public Version CurrentVersion { get; init; } = new(1, 2, 4);
    public Version? LatestVersion { get; init; }
    public string LatestTag { get; init; } = "";
    public string ReleaseUrl { get; init; } = GitHubUpdater.ReleasesPageUrl;
    public string ReleaseNotes { get; init; } = "";
    public string? SetupExeUrl { get; init; }
    public string? PortableZipUrl { get; init; }
    public string? Sha256SumsUrl { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Strictly pinned, SHA-256-verified auto-updater targeting https://api.github.com/repos/houseofbugs/PipeDown/releases/latest.
/// </summary>
public static class GitHubUpdater
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/houseofbugs/PipeDown/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/houseofbugs/PipeDown/releases/latest";

    private static readonly Regex ShaLineRegex = new(@"^([0-9a-fA-F]{64})\s+[* ]?(.+)$", RegexOptions.Compiled);

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 2, 4);
        return Normalize3Part(v);
    }

    public static Version Normalize3Part(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        string cleaned = tag.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
            cleaned = cleaned[..dashIdx];

        if (!Version.TryParse(cleaned, out var parsed) || parsed == null)
            return false;

        version = Normalize3Part(parsed);
        return true;
    }

    public static bool IsAllowedGitHubDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;

        string host = uri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/houseofbugs/PipeDown/", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/repos/houseofbugs/PipeDown/", StringComparison.OrdinalIgnoreCase);

        return string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractExpectedSha256(string sha256SumsContent, string fileName, out string expectedHex)
    {
        expectedHex = "";
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(fileName))
            return false;

        using var reader = new StringReader(sha256SumsContent);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = ShaLineRegex.Match(line.Trim());
            if (!m.Success)
                continue;

            string name = Path.GetFileName(m.Groups[2].Value.Trim());
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                expectedHex = m.Groups[1].Value.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    public static bool VerifySha256Hex(string expectedHex, ReadOnlySpan<byte> bytes)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || expectedHex.Length != 64)
            return false;
        byte[] hash = SHA256.HashData(bytes);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    public static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedHex) || expectedHex.Length != 64)
            return false;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    public static bool IsInstalledBuild(out string installDir)
    {
        installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] uninstallKeys =
        [
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown_is1",
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown"
        ];
        foreach (string subKey in uninstallKeys)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(subKey);
                if (key?.GetValue("InstallLocation") is string regLoc && !string.IsNullOrWhiteSpace(regLoc))
                {
                    string normReg = Path.GetFullPath(regLoc).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string normBase = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(normReg, normBase, StringComparison.OrdinalIgnoreCase))
                    {
                        installDir = normBase;
                        return true;
                    }
                }
            }
            catch { }
        }

        return File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")) ||
               File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"));
    }

    public static void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ReleasesPageUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        Version current = GetCurrentVersion();
        try
        {
            using var http = CreateGitHubClient(TimeSpan.FromSeconds(12));
            using var resp = await http.GetAsync(LatestReleaseApiUrl, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ErrorMessage = $"Couldn't reach the update server right now ({(int)resp.StatusCode})."
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
            string body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";

            if (!TryParseTagVersion(tag, out Version latest))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ErrorMessage = "Couldn't read the latest version info right now."
                };
            }

            string? setupUrl = null;
            string? portableUrl = null;
            string? shaUrl = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    string dlUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() ?? "" : "";
                    if (!IsAllowedGitHubDownloadUrl(dlUrl))
                        continue;

                    if (string.Equals(name, "PipeDown_Setup.exe", StringComparison.OrdinalIgnoreCase))
                        setupUrl = dlUrl;
                    else if (string.Equals(name, "PipeDown-Portable-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                        portableUrl = dlUrl;
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        shaUrl = dlUrl;
                }
            }

            return new UpdateCheckResult
            {
                Success = true,
                IsUpdateAvailable = latest > current,
                CurrentVersion = current,
                LatestVersion = latest,
                LatestTag = string.IsNullOrWhiteSpace(tag) ? $"v{latest.Major}.{latest.Minor}.{latest.Build}" : tag,
                ReleaseUrl = IsAllowedGitHubDownloadUrl(htmlUrl) ? htmlUrl : ReleasesPageUrl,
                ReleaseNotes = body,
                SetupExeUrl = setupUrl,
                PortableZipUrl = portableUrl,
                Sha256SumsUrl = shaUrl
            };
        }
        catch
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                ErrorMessage = "Couldn't check for updates — please check your internet connection."
            };
        }
    }

    public static async Task<(bool Success, string Message)> DownloadVerifyAndLaunchUpdateAsync(
        UpdateCheckResult update,
        IProgress<string>? status,
        Action beforeExitRestoreMic,
        CancellationToken ct = default)
    {
        bool installed = IsInstalledBuild(out string installDir);
        string assetName = installed ? "PipeDown_Setup.exe" : "PipeDown-Portable-win-x64.zip";
        string? assetUrl = installed ? update.SetupExeUrl : update.PortableZipUrl;

        if (!IsAllowedGitHubDownloadUrl(assetUrl) || !IsAllowedGitHubDownloadUrl(update.Sha256SumsUrl))
            return (false, $"Update {update.LatestTag} isn't ready for automatic download yet. Try again in a few minutes.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"PipeDown_Update_{update.LatestTag.TrimStart('v')}_{Guid.NewGuid().ToString("N")[..8]}");
        string assetPath = Path.Combine(tempDir, assetName);

        try
        {
            Directory.CreateDirectory(tempDir);
            using var http = CreateGitHubClient(TimeSpan.FromMinutes(4));

            status?.Report("Preparing download...");
            string shaText = await http.GetStringAsync(update.Sha256SumsUrl!, ct);
            if (!TryExtractExpectedSha256(shaText, assetName, out string expectedHex))
                return (false, $"Update {update.LatestTag} verification info isn't available yet.");

            status?.Report($"Downloading update {update.LatestTag} (0%)...");
            using (var resp = await http.GetAsync(assetUrl!, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                if (resp.RequestMessage?.RequestUri is { } finalUri && !IsAllowedGitHubDownloadUrl(finalUri.ToString()))
                    return (false, $"Blocked redirect to unverified host '{finalUri.Host}'.");

                long totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(assetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

                byte[] buf = new byte[65536];
                long readTotal = 0;
                int lastPct = -1;
                int read;
                while ((read = await netStream.ReadAsync(buf, ct)) > 0)
                {
                    await fileStream.WriteAsync(buf.AsMemory(0, read), ct);
                    readTotal += read;
                    if (totalBytes > 0)
                    {
                        int pct = (int)(readTotal * 100 / totalBytes);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            status?.Report($"Downloading update {update.LatestTag} ({pct}%)...");
                        }
                    }
                }
            }

            status?.Report("Checking downloaded file...");
            if (!VerifyFileSha256(assetPath, expectedHex))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                return (false, "The download appeared corrupted, so the update was cancelled safely. Please try again.");
            }

            status?.Report("Restarting PipeDown to finish updating...");
            beforeExitRestoreMic();

            if (installed)
            {
                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PipeDown.lnk");
                string taskArg = File.Exists(desktopLnk) ? "" : " /MERGETASKS=\"!desktopicon\"";
                string args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /DIR=\"{installDir}\" /PIPEDOWN_PID={Environment.ProcessId} /PIPEDOWN_LAUNCH=1{taskArg}";
                Process.Start(new ProcessStartInfo
                {
                    FileName = assetPath,
                    Arguments = args,
                    UseShellExecute = false,
                    WorkingDirectory = tempDir
                });
                return (true, $"Installing {update.LatestTag}...");
            }
            else
            {
                string stageDir = Path.Combine(tempDir, "stage");
                Directory.CreateDirectory(stageDir);
                ZipFile.ExtractToDirectory(assetPath, stageDir, overwriteFiles: true);

                string psPath = Path.Combine(tempDir, "apply_portable_update.ps1");
                string targetBase = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
                string script = $@"
$ErrorActionPreference = 'SilentlyContinue'
$procId = {Environment.ProcessId}
for ($i = 0; $i -lt 30; $i++) {{
    if (-not (Get-Process -Id $procId -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 500
}}
Get-ChildItem -LiteralPath '{stageDir.Replace("'", "''")}' -Recurse -File | ForEach-Object {{
    $rel = $_.FullName.Substring('{stageDir.Replace("'", "''")}'.Length).TrimStart('\')
    if ($rel -match '^AppData(\\|$)') {{ return }}
    $dest = Join-Path '{targetBase.Replace("'", "''")}' $rel
    $destDir = Split-Path -Parent $dest
    if ($destDir) {{ [System.IO.Directory]::CreateDirectory($destDir) | Out-Null }}
    Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
}}
$exe = Join-Path '{targetBase.Replace("'", "''")}' 'PipeDown.exe'
if (Test-Path -LiteralPath $exe) {{ Start-Process -FilePath $exe -WorkingDirectory '{targetBase.Replace("'", "''")}' }}
Remove-Item -LiteralPath '{tempDir.Replace("'", "''")}' -Recurse -Force
";
                File.WriteAllText(psPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{psPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                return (true, $"Applying portable update {update.LatestTag}...");
            }
        }
        catch (Exception ex)
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
            return (false, $"Update failed: {ex.Message}");
        }
    }

    private static HttpClient CreateGitHubClient(TimeSpan timeout)
    {
        var ver = GetCurrentVersion();
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"PipeDown/{ver.Major}.{ver.Minor}.{ver.Build}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
