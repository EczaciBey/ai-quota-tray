using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AIQuotaSetup
{
    static class ShortcutHelper
    {
        public static void Create(string linkPath, string targetPath, string workDir, string args)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            dynamic sc = shell.CreateShortcut(linkPath);
            sc.TargetPath = targetPath;
            sc.WorkingDirectory = workDir;
            if (!string.IsNullOrEmpty(args)) sc.Arguments = args;
            sc.Save();
            Marshal.FinalReleaseComObject(sc);
            Marshal.FinalReleaseComObject(shell);
        }
    }

    class InstallerForm : Form
    {
        CheckBox _chkDesktop, _chkStartMenu, _chkStartup;
        Button _btnInstall, _btnCancel;
        Label _lblStatus;

        static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIQuota"); }
        }

        public InstallerForm()
        {
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Text = "AI Quota Kurulum Sihirbazı";
            Size = new Size(440, 315);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 23, 31);
            ForeColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9.5f);

            var title = new Label
            {
                Text = "AI Quota Kurulumu",
                Font = new Font("Segoe UI Semibold", 13f),
                ForeColor = Color.White,
                Location = new Point(22, 18),
                AutoSize = true
            };
            var desc = new Label
            {
                Text = "Claude, Gemini (Antigravity) ve Codex CLI kullanımlarınızı\ngörev çubuğundan canlı takip edin.",
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(22, 48),
                AutoSize = true
            };
            var pathLbl = new Label
            {
                Text = "Kurulum Konumu: " + InstallDir,
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(22, 92),
                Size = new Size(390, 20)
            };

            _chkDesktop = new CheckBox
            {
                Text = "Masaüstü kısayolu oluştur (AI Quota)",
                Checked = true,
                Location = new Point(24, 122),
                AutoSize = true
            };
            _chkStartMenu = new CheckBox
            {
                Text = "Başlat menüsüne ekle",
                Checked = true,
                Location = new Point(24, 150),
                AutoSize = true
            };
            _chkStartup = new CheckBox
            {
                Text = "Windows açılışında otomatik başlat",
                Checked = true,
                Location = new Point(24, 178),
                AutoSize = true
            };

            _lblStatus = new Label
            {
                Text = "",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(56, 189, 248),
                Location = new Point(22, 208),
                Size = new Size(390, 20)
            };

            _btnInstall = new Button
            {
                Text = "Kur ve Başlat",
                Location = new Point(206, 234),
                Size = new Size(118, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            _btnInstall.FlatAppearance.BorderSize = 0;
            _btnInstall.Click += (s, e) => RunInstall();

            _btnCancel = new Button
            {
                Text = "İptal",
                Location = new Point(332, 234),
                Size = new Size(80, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 46, 61),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            _btnCancel.FlatAppearance.BorderSize = 0;
            _btnCancel.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { title, desc, pathLbl, _chkDesktop, _chkStartMenu, _chkStartup, _lblStatus, _btnInstall, _btnCancel });
        }

        void RunInstall()
        {
            _btnInstall.Enabled = false;
            _lblStatus.Text = "Kuruluyor...";
            Application.DoEvents();
            try
            {
                foreach (var p in Process.GetProcessesByName("AIQuotaTray"))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                }

                Directory.CreateDirectory(InstallDir);
                string targetExe = Path.Combine(InstallDir, "AIQuotaTray.exe");
                using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("AIQuotaTray.exe"))
                using (var fs = File.Create(targetExe))
                {
                    res.CopyTo(fs);
                }

                // Copy self as uninstaller
                string uninstExe = Path.Combine(InstallDir, "Uninstall.exe");
                string selfExe = Assembly.GetExecutingAssembly().Location;
                if (!selfExe.Equals(uninstExe, StringComparison.OrdinalIgnoreCase))
                    File.Copy(selfExe, uninstExe, true);

                if (_chkDesktop.Checked)
                {
                    string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AI Quota.lnk");
                    ShortcutHelper.Create(desk, targetExe, InstallDir, null);
                }

                if (_chkStartMenu.Checked)
                {
                    string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AI Quota");
                    Directory.CreateDirectory(smDir);
                    ShortcutHelper.Create(Path.Combine(smDir, "AI Quota.lnk"), targetExe, InstallDir, null);
                    ShortcutHelper.Create(Path.Combine(smDir, "AI Quota Kaldır.lnk"), uninstExe, InstallDir, "--uninstall");
                }

                using (var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (runKey != null)
                    {
                        if (_chkStartup.Checked) runKey.SetValue("AIQuotaTray", "\"" + targetExe + "\"");
                        else runKey.DeleteValue("AIQuotaTray", false);
                    }
                }

                using (var unKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\AIQuota"))
                {
                    if (unKey != null)
                    {
                        unKey.SetValue("DisplayName", "AI Quota");
                        unKey.SetValue("DisplayVersion", "1.0.0");
                        unKey.SetValue("Publisher", "AI Quota");
                        unKey.SetValue("InstallLocation", InstallDir);
                        unKey.SetValue("DisplayIcon", targetExe);
                        unKey.SetValue("UninstallString", "\"" + uninstExe + "\" --uninstall");
                        unKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
                        unKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    }
                }

                Process.Start(new ProcessStartInfo { FileName = targetExe, Arguments = "--setup", WorkingDirectory = InstallDir, UseShellExecute = true });
                _lblStatus.Text = "Kurulum tamamlandı!";
                MessageBox.Show(
                    "AI Quota kuruldu!\n\nAçılan Ayarlar penceresinden takip etmek istediğiniz AI firmalarını seçip giriş yapabilirsiniz.",
                    "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                _btnInstall.Enabled = true;
                _lblStatus.Text = "Hata: " + ex.Message;
            }
        }

        public static void RunUninstall()
        {
            var r = MessageBox.Show("AI Quota kaldırılsın mı?", "AI Quota Kaldır", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            foreach (var p in Process.GetProcessesByName("AIQuotaTray"))
            {
                try { p.Kill(); p.WaitForExit(2000); } catch { }
            }

            try
            {
                using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (runKey != null) runKey.DeleteValue("AIQuotaTray", false);
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\AIQuota", false);

                string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AI Quota.lnk");
                if (File.Exists(desk)) File.Delete(desk);

                string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AI Quota");
                if (Directory.Exists(smDir)) Directory.Delete(smDir, true);

                string exe = Path.Combine(InstallDir, "AIQuotaTray.exe");
                if (File.Exists(exe)) File.Delete(exe);

                string cache = Path.Combine(InstallDir, "cache.json");
                if (File.Exists(cache)) File.Delete(cache);

                // Schedule self-delete of InstallDir after exit
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + InstallDir + "\"",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                });

                MessageBox.Show("AI Quota başarıyla kaldırıldı.", "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Kaldırma hatası: " + ex.Message, "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length > 0 && args[0].Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
            {
                InstallerForm.RunUninstall();
                return;
            }
            Application.Run(new InstallerForm());
        }
    }
}
