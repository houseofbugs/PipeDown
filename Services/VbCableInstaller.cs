using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using PipeDown.Audio;

namespace PipeDown.Services;

/// <summary>
/// Non-intrusive, strictly user-confirmed VB-Cable helper:
/// - Never runs automatically in the background.
/// - Enforces strict HTTPS domain pinning to download.vb-audio.com.
/// - Verifies Authenticode signature via WinVerifyTrust + VB-Audio / Vincent Burel publisher check before UAC elevation.
/// </summary>
public static class VbCableInstaller
{
    private const string AllowedDownloadHost = "download.vb-audio.com";

    private static readonly string[] CandidateUrls =
    [
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip",
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack47.zip",
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip",
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack43.zip"
    ];

    public const string OfficialWebsiteUrl = "https://vb-audio.com/Cable/";
    public static string BundledDriverZipPath => Path.Combine(AppContext.BaseDirectory, "Drivers", "VBCABLE_Driver_Pack.zip");
    public static bool HasBundledDriverZip => File.Exists(BundledDriverZipPath);

    public static void OpenOfficialWebsite()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = OfficialWebsiteUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenWindowsSoundSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:sound",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenWindowsMicPrivacySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:privacy-microphone",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static bool IsPinnedOfficialDownloadUrl(string? candidateUrl)
    {
        if (string.IsNullOrWhiteSpace(candidateUrl))
            return false;

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out Uri? uri))
            return false;

        return uri.Scheme == Uri.UriSchemeHttps &&
               string.Equals(uri.Host, AllowedDownloadHost, StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<(bool Success, string Message)> DownloadAndInstallConfirmedAsync(IProgress<string>? status)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "PipeDown_VBCable_" + Guid.NewGuid().ToString("N")[..8]);
        string zipPath = Path.Combine(tempDir, "VBCABLE_Driver_Pack.zip");

        try
        {
            Directory.CreateDirectory(tempDir);

            var preRenders = AudioDeviceManager.GetRenderDevices();
            var realHeadphones = AudioDeviceManager.GetDefaultHeadphones(preRenders);
            string? origConsoleRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eConsole);
            string? origMultiRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eMultimedia);
            string? origCommRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eCommunications);

            byte[]? bytes = null;

            string localZip = BundledDriverZipPath;
            if (File.Exists(localZip))
            {
                status?.Report("Preparing included virtual microphone installer...");
                bytes = await File.ReadAllBytesAsync(localZip);
            }

            if (bytes == null || bytes.Length < 100_000)
            {
                status?.Report("Downloading virtual microphone from vb-audio.com...");

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PipeDown/1.0 (Windows NT 10.0; Win64; x64)");

                var urlsToTry = new List<string>(CandidateUrls);

                try
                {
                    string html = await http.GetStringAsync(OfficialWebsiteUrl);
                    var match = Regex.Match(html, @"https://download\.vb-audio\.com/[^""'\s>]*VBCABLE_Driver_Pack\d*\.zip", RegexOptions.IgnoreCase);
                    if (match.Success && IsPinnedOfficialDownloadUrl(match.Value))
                    {
                        urlsToTry.Insert(0, match.Value);
                    }
                }
                catch { }

                foreach (string url in urlsToTry.Where(IsPinnedOfficialDownloadUrl).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var resp = await http.GetAsync(url);
                        if (resp.IsSuccessStatusCode)
                        {
                            byte[] candidate = await resp.Content.ReadAsByteArrayAsync();
                            if (candidate.Length > 100_000 && candidate[0] == 'P' && candidate[1] == 'K')
                            {
                                bytes = candidate;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }

            if (bytes == null || bytes.Length < 100_000)
            {
                return (false, "Couldn't download the virtual microphone from vb-audio.com. Click 'Visit vb-audio.com' to install it directly.");
            }

            await File.WriteAllBytesAsync(zipPath, bytes);
            status?.Report("Checking publisher safety signature...");
            ZipFile.ExtractToDirectory(zipPath, tempDir, overwriteFiles: true);

            string setupExe = Path.Combine(tempDir, "VBCABLE_Setup_x64.exe");
            if (!File.Exists(setupExe))
            {
                string? found = Directory.GetFiles(tempDir, "VBCABLE_Setup_x64.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found == null)
                    return (false, "The downloaded virtual microphone package was incomplete. Please try again.");
                setupExe = found;
            }

            if (!VerifyVbAudioAuthenticodeSignature(setupExe, out string sigError))
            {
                return (false, $"Windows couldn't verify the installer's publisher signature ({sigError})");
            }

            status?.Report("Installing PipeDown Microphone (click Yes if Windows asks)...");
            string? selfExe = Environment.ProcessPath;
            bool canUseElevatedHelper = !string.IsNullOrWhiteSpace(selfExe) &&
                                        File.Exists(selfExe) &&
                                        !selfExe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase);

            if (canUseElevatedHelper)
            {
                string hpArg = realHeadphones?.Id ?? "";
                await RunElevatedInstallerAsync(
                    selfExe!,
                    $"--setup-virtual-cable \"{setupExe}\" \"{hpArg}\"",
                    tempDir);
            }
            else
            {
                await RunElevatedInstallerAsync(setupExe, "-i -h", Path.GetDirectoryName(setupExe)!);
                await Task.Delay(2000);
                AudioDeviceManager.RenameVbCableEndpointsToPipeDownNames();
                CoreAudioCrashJournal.RestorePlaybackRolesIfHijackedByVirtual(origConsoleRender, origMultiRender, origCommRender, realHeadphones?.Id);
            }

            await Task.Delay(900);

            bool installed = AudioDeviceManager.GetRenderDevices().Any(d => d.IsVirtualCable);
            if (installed)
            {
                CoreAudioCrashJournal.RestorePlaybackRolesIfHijackedByVirtual(origConsoleRender, origMultiRender, origCommRender, realHeadphones?.Id);
                bool clearlyNamed = AudioDeviceManager.AreVbCableEndpointsNamedClearly();
                return (true, clearlyNamed
                    ? $"All set! '{AudioDeviceManager.PipeDownMicName}' is ready and your headphones were kept as default."
                    : "Virtual microphone installed! Your normal headphones were kept as default.");
            }

            return (true, "Finished installing! Click Refresh (or restart your PC if Windows asks) so the new microphone shows up.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "Windows permission prompt was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, $"Virtual microphone setup couldn't finish: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static bool VerifyVbAudioAuthenticodeSignature(string filePath, out string errorReason)
    {
        errorReason = "";
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO(filePath);
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            try
            {
                Marshal.StructureToPtr(fileInfo, pFile, fDeleteOld: false);
                var data = new WINTRUST_DATA(pFile);
                Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
                IntPtr invalidHandle = new(-1); // INVALID_HANDLE_VALUE required for non-interactive WTD_UI_NONE
                int status = WinVerifyTrust(invalidHandle, ref action, ref data);
                try
                {
                    if (status != 0)
                    {
                        errorReason = $"Authenticode WinVerifyTrust failed (0x{status:X8}).";
                        return false;
                    }
                }
                finally
                {
                    data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                    WinVerifyTrust(invalidHandle, ref action, ref data);
                }
            }
            finally
            {
                fileInfo.Dispose();
                Marshal.FreeHGlobal(pFile);
            }

            if (!TryGetAuthenticodeSignerSubject(filePath, out string subject))
            {
                errorReason = "Could not inspect Authenticode signer certificate.";
                return false;
            }

            bool isVbAudioSigner =
                subject.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                (subject.Contains("BUREL", StringComparison.OrdinalIgnoreCase) &&
                 subject.Contains("VINCENT", StringComparison.OrdinalIgnoreCase));

            if (!isVbAudioSigner)
            {
                errorReason = $"Unexpected signer certificate subject: '{subject}'.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorReason = $"Certificate verification exception: {ex.Message}";
            return false;
        }
    }

    private static bool TryGetAuthenticodeSignerSubject(string filePath, out string subject)
    {
        subject = "";
        const int CERT_QUERY_OBJECT_FILE = 1;
        const int CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED = 1 << 10;
        const int CERT_QUERY_FORMAT_FLAG_BINARY = 1 << 1;

        if (!CryptQueryObject(
                CERT_QUERY_OBJECT_FILE,
                filePath,
                CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
                CERT_QUERY_FORMAT_FLAG_BINARY,
                0,
                out _,
                out _,
                out _,
                out IntPtr hStore,
                out IntPtr hMsg,
                IntPtr.Zero))
        {
            return false;
        }

        try
        {
            using var store = new X509Store(hStore);
            foreach (X509Certificate2 cert in store.Certificates)
            {
                string s = cert.Subject ?? "";
                if (s.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                    (s.Contains("BUREL", StringComparison.OrdinalIgnoreCase) &&
                     s.Contains("VINCENT", StringComparison.OrdinalIgnoreCase)))
                {
                    subject = s;
                    return true;
                }
                if (string.IsNullOrEmpty(subject))
                    subject = s;
            }
            return !string.IsNullOrEmpty(subject);
        }
        finally
        {
            if (hMsg != IntPtr.Zero) CryptMsgClose(hMsg);
            if (hStore != IntPtr.Zero) CertCloseStore(hStore, 0);
        }
    }

    public static async Task<(bool Success, string Message)> RenameExistingVirtualDevicesElevatedAsync()
    {
        if (AudioDeviceManager.AreVbCableEndpointsNamedClearly())
            return (true, $"Virtual audio devices already named '{AudioDeviceManager.PipeDownMicName}'.");

        string? selfExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe) || selfExe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var res = AudioDeviceManager.RenameVbCableEndpointsToPipeDownNames();
            return (res.CaptureRenamed || res.RenderRenamed, res.Summary);
        }

        try
        {
            await RunElevatedInstallerAsync(selfExe, "--rename-virtual-devices", Path.GetDirectoryName(selfExe)!);
            await Task.Delay(400);
            bool named = AudioDeviceManager.AreVbCableEndpointsNamedClearly();
            return (named, named
                ? $"Virtual devices renamed to '{AudioDeviceManager.PipeDownMicName}'."
                : "Virtual device rename completed (check Windows Sound settings to confirm).");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "Administrator permission prompt was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not rename virtual devices: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs inside the elevated (--setup-virtual-cable) PipeDown helper process under a single UAC prompt:
    /// 1) Re-verifies Authenticode signature of VBCABLE_Setup_x64.exe
    /// 2) Installs silently via `-i -h` (falling back to interactive if silent mode doesn't register endpoints)
    /// 3) Renames endpoints to "PipeDown Microphone" and "PipeDown Internal Audio (Do Not Select)"
    /// 4) Restores original physical headphones as default playback device
    /// </summary>
    public static int RunElevatedVirtualCableInstallAndRename(string setupExePath, string? restoreHeadphonesId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(setupExePath) || !File.Exists(setupExePath))
                return 2;

            if (!VerifyVbAudioAuthenticodeSignature(setupExePath, out _))
                return 3;

            string? origConsoleRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eConsole);
            string? origMultiRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eMultimedia);
            string? origCommRender = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eCommunications);

            string workDir = Path.GetDirectoryName(setupExePath)!;
            using (var silentProc = Process.Start(new ProcessStartInfo
            {
                FileName = setupExePath,
                Arguments = "-i -h",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                silentProc?.WaitForExit(25_000);
            }

            bool found = false;
            for (int i = 0; i < 20; i++)
            {
                if (AudioDeviceManager.GetRenderDevices().Any(d => d.IsVirtualCable) &&
                    AudioDeviceManager.GetCaptureDevices().Any(d => d.IsVirtualCable))
                {
                    found = true;
                    break;
                }
                Thread.Sleep(300);
            }

            if (!found)
            {
                using var uiProc = Process.Start(new ProcessStartInfo
                {
                    FileName = setupExePath,
                    WorkingDirectory = workDir,
                    UseShellExecute = true
                });
                uiProc?.WaitForExit();
                Thread.Sleep(1200);
                found = AudioDeviceManager.GetRenderDevices().Any(d => d.IsVirtualCable);
            }

            if (found)
            {
                AudioDeviceManager.RenameVbCableEndpointsToPipeDownNames();
                CoreAudioCrashJournal.RestorePlaybackRolesIfHijackedByVirtual(origConsoleRender, origMultiRender, origCommRender, restoreHeadphonesId);
            }

            return found ? 0 : 4;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task RunElevatedInstallerAsync(string exePath, string arguments, string? workingDir = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? Path.GetDirectoryName(exePath)! : workingDir,
            UseShellExecute = true,
            Verb = "runas"
        };

        using var proc = Process.Start(psi);
        if (proc != null)
        {
            await proc.WaitForExitAsync();
        }
    }

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptQueryObject(
        int dwObjectType,
        [MarshalAs(UnmanagedType.LPWStr)] string pvObject,
        int dwExpectedContentTypeFlags,
        int dwExpectedFormatTypeFlags,
        int dwFlags,
        out int pdwMsgAndCertEncodingType,
        out int pdwContentType,
        out int pdwFormatType,
        out IntPtr phCertStore,
        out IntPtr phMsg,
        IntPtr ppvContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CertCloseStore(IntPtr hCertStore, int dwFlags);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptMsgClose(IntPtr hCryptMsg);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO : IDisposable
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;

        public WINTRUST_FILE_INFO(string filePath)
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>();
            pcwszFilePath = Marshal.StringToCoTaskMemAuto(filePath);
            hFile = IntPtr.Zero;
            pgKnownSubject = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (pcwszFilePath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pcwszFilePath);
                pcwszFilePath = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;

        public WINTRUST_DATA(IntPtr fileInfoPtr)
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>();
            pPolicyCallbackData = IntPtr.Zero;
            pSIPClientData = IntPtr.Zero;
            dwUIChoice = 2;          // WTD_UI_NONE
            fdwRevocationChecks = 0; // WTD_REVOKE_NONE
            dwUnionChoice = 1;       // WTD_CHOICE_FILE
            pFile = fileInfoPtr;
            dwStateAction = 1;       // WTD_STATEACTION_VERIFY
            hWVTStateData = IntPtr.Zero;
            pwszURLReference = IntPtr.Zero;
            dwProvFlags = 0x00000010 | 0x00000080; // WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
            dwUIContext = 0;
            pSignatureSettings = IntPtr.Zero;
        }
    }
}
