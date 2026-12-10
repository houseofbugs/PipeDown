using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PipeDownUninstall
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();

            DialogResult res = MessageBox.Show(
                "Are you sure you want to uninstall PipeDown from this PC?",
                "Uninstall PipeDown",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (res != DialogResult.Yes)
                return;

            DialogResult wipeProfiles = MessageBox.Show(
                "Do you also want to delete saved voice profiles and settings in %LOCALAPPDATA%\\PipeDown?",
                "Uninstall PipeDown",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            try
            {
                // Allow running PipeDown instance to exit cleanly so it restores the Windows physical microphone!
                foreach (Process p in Process.GetProcessesByName("PipeDown"))
                {
                    try
                    {
                        if (p.CloseMainWindow())
                            p.WaitForExit(2500);
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                        }
                    }
                    catch { }
                }

                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PipeDown.lnk");
                if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

                string startMenuLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PipeDown.lnk");
                if (File.Exists(startMenuLnk)) File.Delete(startMenuLnk);

                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown", false);
                using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (runKey != null)
                        runKey.DeleteValue("PipeDown", false);
                }

                if (wipeProfiles == DialogResult.Yes)
                {
                    string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(localApp))
                    {
                        string dataDir = Path.Combine(localApp, "PipeDown");
                        if (Directory.Exists(dataDir))
                        {
                            try { Directory.Delete(dataDir, true); } catch { }
                        }
                    }
                }

                string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
                if (!string.IsNullOrWhiteSpace(appDir) &&
                    appDir.Length > 10 &&
                    appDir.IndexOf("PipeDown", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string cmdArgs = string.Format("/C timeout /t 2 /nobreak > NUL & rmdir /s /q \"{0}\"", appDir);
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = cmdArgs,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }

                MessageBox.Show("PipeDown has been uninstalled.", "PipeDown", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "PipeDown Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
