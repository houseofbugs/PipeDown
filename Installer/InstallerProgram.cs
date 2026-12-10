using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("PipeDown Setup")]
[assembly: AssemblyProduct("PipeDown")]
[assembly: AssemblyDescription("PipeDown Offline Self-Contained Windows x64 Installer")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace PipeDownSetup
{
    internal static class Program
    {
        public const string AppVersion = "1.1.0";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static void ApplyDarkTitleBar(IntPtr handle)
        {
            try
            {
                int useDark = 1;
                DwmSetWindowAttribute(handle, 20, ref useDark, sizeof(int));
                DwmSetWindowAttribute(handle, 19, ref useDark, sizeof(int));
            }
            catch { }
        }

        public static Icon LoadEmbeddedIcon()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("PipeDownSetup.PipeDown.ico"))
                {
                    if (s != null) return new Icon(s, 48, 48);
                }
            }
            catch { }
            return null;
        }

        public static bool DetectExistingInstallation(out string existingDir)
        {
            existingDir = null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown"))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(loc) && File.Exists(Path.Combine(loc, "PipeDown.exe")))
                        {
                            existingDir = loc;
                            return true;
                        }
                    }
                }

                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localApp))
                {
                    string defDir = Path.Combine(localApp, "Programs", "PipeDown");
                    if (File.Exists(Path.Combine(defDir, "PipeDown.exe")))
                    {
                        existingDir = defDir;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static void ExtractPayloadToDirectory(string targetDir, Action<string, int> progressCallback)
        {
            Directory.CreateDirectory(targetDir);
            string normalizedTarget = Path.GetFullPath(targetDir);

            using (Stream resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PipeDownSetup.payload.zip"))
            {
                if (resStream == null)
                    throw new Exception("Embedded application archive is missing.");

                using (ZipArchive archive = new ZipArchive(resStream, ZipArchiveMode.Read))
                {
                    int total = Math.Max(1, archive.Entries.Count);
                    int idx = 0;

                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        idx++;
                        string fullPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                        if (!fullPath.StartsWith(normalizedTarget, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(fullPath);
                            continue;
                        }

                        string parent = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);

                        Exception lastErr = null;
                        for (int attempt = 0; attempt < 15; attempt++)
                        {
                            try
                            {
                                entry.ExtractToFile(fullPath, overwrite: true);
                                lastErr = null;
                                break;
                            }
                            catch (Exception ex)
                            {
                                lastErr = ex;
                                System.Threading.Thread.Sleep(200);
                            }
                        }
                        if (lastErr != null)
                            throw lastErr;

                        if (progressCallback != null)
                        {
                            int pct = 10 + (idx * 85 / total);
                            progressCallback(entry.Name, pct);
                        }
                    }
                }
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Any(a => string.Equals(a, "--verify", StringComparison.OrdinalIgnoreCase)))
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("PipeDownSetup.payload.zip"))
                {
                    if (s == null || s.Length < 10000000)
                    {
                        Console.Error.WriteLine("ERROR: Embedded self-contained payload.zip missing or truncated!");
                        return 2;
                    }
                    Console.WriteLine(string.Format("[PipeDown Setup Verify] OK! Version={0} | Self-Contained Payload={1:F2} MB | OfflineZeroNetwork=True",
                        AppVersion, s.Length / 1048576.0));
                }
                return 0;
            }

            if (args != null && args.Any(a => string.Equals(a, "--silent-update", StringComparison.OrdinalIgnoreCase)))
            {
                return RunSilentUpdate(args);
            }

            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string existingDir;
            bool isUpdate = DetectExistingInstallation(out existingDir);
            Application.Run(new SetupForm(isUpdate, existingDir));
            return 0;
        }

        private static string GetArgValue(string[] args, string flagName)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private static int RunSilentUpdate(string[] args)
        {
            try
            {
                bool noLaunch = args.Any(a => string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase));
                string targetDir = GetArgValue(args, "--target");
                if (string.IsNullOrWhiteSpace(targetDir))
                {
                    string existingDir;
                    if (DetectExistingInstallation(out existingDir) && !string.IsNullOrWhiteSpace(existingDir))
                        targetDir = existingDir;
                    else
                        targetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PipeDown");
                }

                string pidStr = GetArgValue(args, "--pid");
                int parentPid;
                if (!string.IsNullOrWhiteSpace(pidStr) && int.TryParse(pidStr, out parentPid) && parentPid > 0)
                {
                    try
                    {
                        using (Process parentProc = Process.GetProcessById(parentPid))
                        {
                            parentProc.WaitForExit(8000);
                        }
                    }
                    catch { }
                }

                if (!noLaunch)
                {
                    foreach (Process p in Process.GetProcessesByName("PipeDown"))
                    {
                        try
                        {
                            if (p.CloseMainWindow())
                                p.WaitForExit(2000);
                            if (!p.HasExited)
                            {
                                p.Kill();
                                p.WaitForExit(1500);
                            }
                        }
                        catch { }
                    }
                }

                ExtractPayloadToDirectory(targetDir, null);

                string exePath = Path.Combine(targetDir, "PipeDown.exe");
                string iconPath = Path.Combine(targetDir, "PipeDown.ico");

                if (!noLaunch)
                {
                    string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PipeDown.lnk");
                    string startMenuLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PipeDown.lnk");
                    if (File.Exists(desktopLnk))
                        SetupForm.CreateShortcut(desktopLnk, exePath, targetDir, iconPath, "PipeDown");
                    if (File.Exists(startMenuLnk))
                        SetupForm.CreateShortcut(startMenuLnk, exePath, targetDir, iconPath, "PipeDown");

                    SetupForm.RegisterUninstaller(targetDir, iconPath);

                    if (File.Exists(exePath))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = exePath,
                            WorkingDirectory = targetDir,
                            UseShellExecute = true
                        });
                    }
                }

                Console.WriteLine(string.Format("[PipeDown Silent Update] OK! Version={0} | Target={1}", AppVersion, targetDir));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[PipeDown Silent Update] ERROR: " + ex.Message);
                return 3;
            }
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly Color BgCanvas = Color.FromArgb(17, 17, 19);
        private readonly Color BgCard = Color.FromArgb(28, 28, 30);
        private readonly Color BgInput = Color.FromArgb(36, 36, 38);
        private readonly Color BorderSubtle = Color.FromArgb(50, 50, 54);
        private readonly Color AccentBlue = Color.FromArgb(10, 132, 255);
        private readonly Color AccentGreen = Color.FromArgb(48, 209, 88);

        private readonly bool _isUpdateMode;
        private readonly string _existingDir;

        private TextBox _txtPath;
        private Button _btnBrowse;
        private CheckBox _chkDesktopShortcut;
        private CheckBox _chkStartMenuShortcut;
        private CheckBox _chkAutostart;
        private CheckBox _chkLaunchAfter;
        private ProgressBar _progressBar;
        private Label _lblProgress;
        private Button _btnInstall;
        private Button _btnCancel;

        private bool _installFinished;
        private string _installedExePath;

        public SetupForm(bool isUpdateMode, string existingInstallDir)
        {
            _isUpdateMode = isUpdateMode;
            _existingDir = existingInstallDir;

            Text = _isUpdateMode ? "Update PipeDown" : "PipeDown Setup";
            ClientSize = new Size(580, _isUpdateMode ? 326 : 450);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgCanvas;
            ForeColor = Color.FromArgb(245, 245, 247);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            HandleCreated += (s, e) => Program.ApplyDarkTitleBar(Handle);

            Icon ico = Program.LoadEmbeddedIcon();
            if (ico != null) Icon = ico;

            BuildUi(ico);
        }

        private void BuildUi(Icon brandIcon)
        {
            Bitmap logoBmp = brandIcon != null ? brandIcon.ToBitmap() : null;

            Panel headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 82,
                BackColor = Color.FromArgb(22, 22, 24)
            };
            headerPanel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.HighQuality;
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                if (logoBmp != null)
                {
                    e.Graphics.DrawImage(logoBmp, new Rectangle(22, 16, 50, 50));
                }
                using (Pen pen = new Pen(BorderSubtle, 1f))
                    e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
            };

            Label lblTitle = new Label
            {
                Text = (_isUpdateMode ? "Update PipeDown" : "PipeDown Setup") + " (v" + Program.AppVersion + ")",
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = Color.FromArgb(245, 245, 247),
                Location = new Point(86, 16),
                Size = new Size(470, 28),
                BackColor = Color.Transparent
            };

            Label lblSub = new Label
            {
                Text = _isUpdateMode
                    ? "Existing installation found — updating binaries while preserving voice profiles & calibration."
                    : "Self-contained offline install (includes .NET 9 runtime, VoxLock v2 FP16 & WeSpeaker CAM++).",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = Color.FromArgb(174, 174, 178),
                Location = new Point(88, 46),
                Size = new Size(470, 30),
                BackColor = Color.Transparent
            };

            headerPanel.Controls.Add(lblTitle);
            headerPanel.Controls.Add(lblSub);
            Controls.Add(headerPanel);

            int curY = 100;

            Panel pathCard = CreateCard(22, curY, 536, 96);
            Label lblPathHeader = new Label
            {
                Text = _isUpdateMode ? "Installed application folder:" : "Installation folder (per-user, no admin required):",
                Font = new Font("Segoe UI", 9.8f, FontStyle.Bold),
                ForeColor = Color.FromArgb(245, 245, 247),
                AutoSize = true,
                Location = new Point(16, 12)
            };

            string defaultDir = (_isUpdateMode && !string.IsNullOrWhiteSpace(_existingDir))
                ? _existingDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PipeDown");

            _txtPath = new TextBox
            {
                Text = defaultDir,
                Location = new Point(16, 40),
                Size = new Size(_isUpdateMode ? 504 : 396, 28),
                ReadOnly = _isUpdateMode,
                BackColor = BgInput,
                ForeColor = Color.FromArgb(245, 245, 247),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.8f)
            };

            _btnBrowse = new Button
            {
                Text = "Browse...",
                Location = new Point(420, 38),
                Size = new Size(100, 30),
                Visible = !_isUpdateMode,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(44, 44, 46),
                ForeColor = Color.FromArgb(245, 245, 247),
                Cursor = Cursors.Hand
            };
            _btnBrowse.FlatAppearance.BorderColor = BorderSubtle;
            _btnBrowse.Click += BtnBrowse_Click;

            Label lblSpace = new Label
            {
                Text = "Offline self-contained package (~260 MB installed, zero prerequisites required).",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(142, 142, 147),
                AutoSize = true,
                Location = new Point(16, 72)
            };

            pathCard.Controls.Add(lblPathHeader);
            pathCard.Controls.Add(_txtPath);
            pathCard.Controls.Add(_btnBrowse);
            pathCard.Controls.Add(lblSpace);
            Controls.Add(pathCard);

            curY += 110;

            if (!_isUpdateMode)
            {
                Panel optCard = CreateCard(22, curY, 536, 114);
                _chkDesktopShortcut = new CheckBox
                {
                    Text = "Create a Desktop shortcut",
                    Checked = true,
                    AutoSize = true,
                    Location = new Point(18, 16),
                    ForeColor = Color.FromArgb(245, 245, 247),
                    Cursor = Cursors.Hand
                };
                _chkStartMenuShortcut = new CheckBox
                {
                    Text = "Create a Start Menu shortcut",
                    Checked = true,
                    AutoSize = true,
                    Location = new Point(18, 46),
                    ForeColor = Color.FromArgb(245, 245, 247),
                    Cursor = Cursors.Hand
                };
                _chkAutostart = new CheckBox
                {
                    Text = "Start PipeDown automatically when Windows starts (minimized to tray)",
                    Checked = false,
                    AutoSize = true,
                    Location = new Point(18, 76),
                    ForeColor = Color.FromArgb(245, 245, 247),
                    Cursor = Cursors.Hand
                };

                optCard.Controls.Add(_chkDesktopShortcut);
                optCard.Controls.Add(_chkStartMenuShortcut);
                optCard.Controls.Add(_chkAutostart);
                Controls.Add(optCard);
                curY += 126;
            }

            _lblProgress = new Label
            {
                Text = _isUpdateMode ? "Click 'Update' to begin." : "Click 'Install' to begin.",
                Font = new Font("Segoe UI", 9f),
                ForeColor = Color.FromArgb(174, 174, 178),
                Location = new Point(24, curY),
                Size = new Size(532, 20)
            };

            _progressBar = new ProgressBar
            {
                Location = new Point(22, curY + 22),
                Size = new Size(536, 10),
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Style = ProgressBarStyle.Continuous
            };

            _chkLaunchAfter = new CheckBox
            {
                Text = "Launch PipeDown when finished",
                Checked = true,
                AutoSize = true,
                Location = new Point(22, curY + 50),
                ForeColor = Color.FromArgb(245, 245, 247),
                Font = new Font("Segoe UI", 9.2f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };

            _btnInstall = new Button
            {
                Text = _isUpdateMode ? "Update" : "Install",
                Location = new Point(316, curY + 44),
                Size = new Size(138, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = AccentBlue,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnInstall.FlatAppearance.BorderColor = AccentBlue;
            _btnInstall.Click += BtnInstall_Click;

            _btnCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(462, curY + 44),
                Size = new Size(96, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(44, 44, 46),
                ForeColor = Color.FromArgb(245, 245, 247),
                Cursor = Cursors.Hand
            };
            _btnCancel.FlatAppearance.BorderColor = BorderSubtle;
            _btnCancel.Click += (s, e) => Close();

            Controls.Add(_lblProgress);
            Controls.Add(_progressBar);
            Controls.Add(_chkLaunchAfter);
            Controls.Add(_btnInstall);
            Controls.Add(_btnCancel);
        }

        private Panel CreateCard(int x, int y, int w, int h)
        {
            Panel panel = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(w, h),
                BackColor = BgCard
            };
            panel.Paint += (s, e) =>
            {
                using (Pen pen = new Pen(BorderSubtle, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
            };
            return panel;
        }

        private void BtnBrowse_Click(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select destination folder for PipeDown:";
                dlg.ShowNewFolderButton = true;
                if (Directory.Exists(_txtPath.Text))
                    dlg.SelectedPath = _txtPath.Text;

                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    string picked = dlg.SelectedPath.TrimEnd('\\', '/');
                    if (!picked.EndsWith("PipeDown", StringComparison.OrdinalIgnoreCase))
                        picked = Path.Combine(picked, "PipeDown");
                    _txtPath.Text = picked;
                }
            }
        }

        private async void BtnInstall_Click(object sender, EventArgs e)
        {
            if (_installFinished)
            {
                if (_chkLaunchAfter.Checked && !string.IsNullOrEmpty(_installedExePath) && File.Exists(_installedExePath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = _installedExePath,
                            WorkingDirectory = Path.GetDirectoryName(_installedExePath),
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                Close();
                return;
            }

            string targetDir = (_txtPath.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                MessageBox.Show(this, "Please specify a valid installation folder.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool createDesktop = !_isUpdateMode && _chkDesktopShortcut != null && _chkDesktopShortcut.Checked;
            bool createStartMenu = !_isUpdateMode && _chkStartMenuShortcut != null && _chkStartMenuShortcut.Checked;
            bool enableAutostart = !_isUpdateMode && _chkAutostart != null && _chkAutostart.Checked;

            SetControlsEnabled(false);

            try
            {
                SetStatus("Closing any running PipeDown instance...", 5);
                await Task.Run(() =>
                {
                    foreach (Process p in Process.GetProcessesByName("PipeDown"))
                    {
                        try
                        {
                            if (p.CloseMainWindow())
                                p.WaitForExit(2000);
                            if (!p.HasExited)
                            {
                                p.Kill();
                                p.WaitForExit(1500);
                            }
                        }
                        catch { }
                    }
                });

                SetStatus("Extracting self-contained PipeDown files...", 10);
                await Task.Run(() =>
                {
                    Program.ExtractPayloadToDirectory(targetDir, (name, pct) =>
                    {
                        SetStatus("Installing: " + name, pct);
                    });
                });

                _installedExePath = Path.Combine(targetDir, "PipeDown.exe");
                string iconPath = Path.Combine(targetDir, "PipeDown.ico");

                if (!_isUpdateMode)
                {
                    ConfigureAutostart(enableAutostart, _installedExePath);
                }

                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PipeDown.lnk");
                string startMenuLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PipeDown.lnk");

                if (_isUpdateMode)
                {
                    if (File.Exists(desktopLnk))
                        CreateShortcut(desktopLnk, _installedExePath, targetDir, iconPath, "PipeDown");
                    if (File.Exists(startMenuLnk))
                        CreateShortcut(startMenuLnk, _installedExePath, targetDir, iconPath, "PipeDown");
                }
                else
                {
                    if (createDesktop)
                        CreateShortcut(desktopLnk, _installedExePath, targetDir, iconPath, "PipeDown");
                    if (createStartMenu)
                        CreateShortcut(startMenuLnk, _installedExePath, targetDir, iconPath, "PipeDown");
                }

                RegisterUninstaller(targetDir, iconPath);

                SetStatus(_isUpdateMode ? "Update completed successfully!" : "Installation completed successfully!", 100);
                _lblProgress.ForeColor = AccentGreen;
                _lblProgress.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);

                _installFinished = true;
                _btnInstall.Text = "Finish";
                _btnInstall.BackColor = AccentGreen;
                _btnInstall.FlatAppearance.BorderColor = AccentGreen;
                _btnInstall.Enabled = true;
                _btnCancel.Visible = false;
                _btnInstall.Location = new Point(420, _btnInstall.Location.Y);
                _chkLaunchAfter.Enabled = true;
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, 0);
                _lblProgress.ForeColor = Color.FromArgb(255, 69, 58);
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetControlsEnabled(true);
            }
        }

        private static void ConfigureAutostart(bool enableAutostart, string exePath)
        {
            try
            {
                using (RegistryKey runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (runKey != null)
                    {
                        if (enableAutostart && File.Exists(exePath))
                            runKey.SetValue("PipeDown", "\"" + exePath + "\" --autostart");
                        else
                            runKey.DeleteValue("PipeDown", false);
                    }
                }
            }
            catch { }
        }

        private void SetControlsEnabled(bool enabled)
        {
            _txtPath.Enabled = enabled;
            if (_btnBrowse != null) _btnBrowse.Enabled = enabled;
            if (_chkDesktopShortcut != null) _chkDesktopShortcut.Enabled = enabled;
            if (_chkStartMenuShortcut != null) _chkStartMenuShortcut.Enabled = enabled;
            if (_chkAutostart != null) _chkAutostart.Enabled = enabled;
            _btnInstall.Enabled = enabled;
            _btnCancel.Enabled = enabled;
        }

        private void SetStatus(string text, int progress)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => SetStatus(text, progress)));
                return;
            }
            _lblProgress.Text = text;
            _progressBar.Value = Math.Max(0, Math.Min(100, progress));
        }

        internal static void CreateShortcut(string lnkPath, string targetExe, string workingDir, string iconPath, string description)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;

            object shell = Activator.CreateInstance(shellType);
            try
            {
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconPath + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                Marshal.FinalReleaseComObject(shortcut);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        internal static void RegisterUninstaller(string installDir, string iconPath)
        {
            try
            {
                string uninstallExe = Path.Combine(installDir, "Uninstall.exe");
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown"))
                {
                    if (key == null) return;
                    key.SetValue("DisplayName", "PipeDown");
                    key.SetValue("DisplayVersion", Program.AppVersion);
                    key.SetValue("Publisher", "PipeDown");
                    key.SetValue("InstallLocation", installDir);
                    key.SetValue("DisplayIcon", iconPath);
                    key.SetValue("UninstallString", "\"" + uninstallExe + "\"");
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key.SetValue("EstimatedSize", 260000, RegistryValueKind.DWord);
                }
            }
            catch { }
        }
    }
}
