using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AIQuotaSetup
{
    static class AppInfo
    {
        public const string Version = "1.0.11";
        public const string Repo = "EczaciBey/ai-quota-tray";
        public const string DefaultNotes =
            "• Gemini/Antigravity oturum algılama tüm kimlik kaynaklarını (antigravity-oauth-token-unified, antigravity-oauth-token, gemini:antigravity, CredEnumerate ve ~/.gemini/oauth_creds.json) destekleyecek şekilde genişletildi.\n" +
            "• Görev çubuğundaki alt tempo çubuğu kaldırıldı; haftalık yüzdenin sağına vektörel yukarı/aşağı tempo oku (▲/▼) eklendi.\n" +
            "• Kullanılmayan kodlar (DrawCard, Regex) ve SetupForm ikon kaynağı temizlendi; arka planda sıfır CLI/CMD süreci garanti edildi.";

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIQuota"); }
        }
    }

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

    static class CoreInstaller
    {
        public static void CopyBinaries()
        {
            foreach (var p in Process.GetProcessesByName("AIQuotaTray"))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }

            Directory.CreateDirectory(AppInfo.InstallDir);
            string targetExe = Path.Combine(AppInfo.InstallDir, "AIQuotaTray.exe");
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("AIQuotaTray.exe"))
            using (var fs = File.Create(targetExe))
            {
                res.CopyTo(fs);
            }

            string uninstExe = Path.Combine(AppInfo.InstallDir, "Uninstall.exe");
            string selfExe = Assembly.GetExecutingAssembly().Location;
            if (!selfExe.Equals(uninstExe, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Copy(selfExe, uninstExe, true); } catch { }
            }

            using (var unKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\AIQuota"))
            {
                if (unKey != null)
                {
                    unKey.SetValue("DisplayName", "AI Quota");
                    unKey.SetValue("DisplayVersion", AppInfo.Version);
                    unKey.SetValue("Publisher", "AI Quota");
                    unKey.SetValue("InstallLocation", AppInfo.InstallDir);
                    unKey.SetValue("DisplayIcon", targetExe);
                    unKey.SetValue("UninstallString", "\"" + uninstExe + "\" --uninstall");
                    unKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    unKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
        }

        public static string FetchReleaseNotes()
        {
            try
            {
                try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
                catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }

                var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + AppInfo.Repo + "/releases/latest");
                req.UserAgent = "AIQuotaSetup/" + AppInfo.Version;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 6000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var ser = new JavaScriptSerializer();
                    var root = ser.DeserializeObject(sr.ReadToEnd()) as Dictionary<string, object>;
                    if (root != null)
                    {
                        object body;
                        if (root.TryGetValue("body", out body) && body != null && !string.IsNullOrWhiteSpace(body.ToString()))
                            return body.ToString().Trim();
                    }
                }
            }
            catch { }
            return AppInfo.DefaultNotes;
        }
    }

    class UpdatedForm : Form
    {
        public UpdatedForm()
        {
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Text = "AI Quota Güncellendi";
            Size = new Size(440, 310);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 23, 31);
            ForeColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9.5f);
            TopMost = true;

            var title = new Label
            {
                Text = "✓  AI Quota v" + AppInfo.Version + " Güncellendi",
                Font = new Font("Segoe UI Semibold", 12.5f),
                ForeColor = Color.FromArgb(34, 197, 94),
                Location = new Point(20, 18),
                AutoSize = true
            };
            var sub = new Label
            {
                Text = "Yenilikler:",
                Font = new Font("Segoe UI Semibold", 9.5f),
                ForeColor = Color.FromArgb(203, 213, 225),
                Location = new Point(22, 52),
                AutoSize = true
            };
            var notesBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Location = new Point(22, 76),
                Size = new Size(384, 138),
                BackColor = Color.FromArgb(27, 31, 43),
                ForeColor = Color.FromArgb(226, 232, 240),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9f),
                Text = AppInfo.DefaultNotes.Replace("\n", "\r\n")
            };
            var statusLbl = new Label
            {
                Text = "Güncelleniyor...",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(22, 228),
                AutoSize = true
            };
            var btnOk = new Button
            {
                Text = "Tamam",
                Location = new Point(316, 222),
                Size = new Size(90, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Cursor = Cursors.Hand,
                Enabled = false
            };
            btnOk.FlatAppearance.BorderSize = 0;
            bool installOk = false;
            bool installing = false;
            btnOk.Click += (s, e) => Close();
            FormClosing += (s, e) => { if (installing) e.Cancel = true; };
            FormClosed += (s, e) =>
            {
                if (installOk)
                {
                    try
                    {
                        string targetExe = Path.Combine(AppInfo.InstallDir, "AIQuotaTray.exe");
                        if (File.Exists(targetExe))
                            Process.Start(new ProcessStartInfo { FileName = targetExe, WorkingDirectory = AppInfo.InstallDir, UseShellExecute = true });
                    }
                    catch { }
                }
            };

            Controls.AddRange(new Control[] { title, sub, notesBox, statusLbl, btnOk });

            Shown += (s, e) =>
            {
                installing = true;
                Task.Run(() =>
                {
                    try
                    {
                        CoreInstaller.CopyBinaries();
                        installOk = true;
                        installing = false;
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try
                            {
                                BeginInvoke((Action)(() =>
                                {
                                    if (IsDisposed) return;
                                    statusLbl.Text = "Ayarlarınız korundu. Başlatmak için Tamam'a basın.";
                                    statusLbl.ForeColor = Color.FromArgb(34, 197, 94);
                                    btnOk.Enabled = true;
                                }));
                            }
                            catch { }
                        }
                        string notes = CoreInstaller.FetchReleaseNotes().Replace("\r\n", "\n").Replace("\n", "\r\n");
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try
                            {
                                BeginInvoke((Action)(() =>
                                {
                                    if (!IsDisposed) notesBox.Text = notes;
                                }));
                            }
                            catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        installing = false;
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try
                            {
                                BeginInvoke((Action)(() =>
                                {
                                    if (IsDisposed) return;
                                    statusLbl.Text = "Hata: " + ex.Message;
                                    statusLbl.ForeColor = Color.FromArgb(248, 113, 113);
                                    btnOk.Enabled = true;
                                }));
                            }
                            catch { }
                        }
                    }
                });
            };
        }
    }

    class InstallerForm : Form
    {
        CheckBox _chkDesktop, _chkStartMenu, _chkStartup;
        Button _btnInstall, _btnCancel;
        Label _lblStatus;

        public InstallerForm()
        {
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Text = "AI Quota Kurulum Sihirbazı (v" + AppInfo.Version + ")";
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
                Text = "Kurulum Konumu: " + AppInfo.InstallDir,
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
                CoreInstaller.CopyBinaries();
                string targetExe = Path.Combine(AppInfo.InstallDir, "AIQuotaTray.exe");
                string uninstExe = Path.Combine(AppInfo.InstallDir, "Uninstall.exe");

                if (_chkDesktop.Checked)
                {
                    string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AI Quota.lnk");
                    ShortcutHelper.Create(desk, targetExe, AppInfo.InstallDir, null);
                }

                if (_chkStartMenu.Checked)
                {
                    string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AI Quota");
                    Directory.CreateDirectory(smDir);
                    ShortcutHelper.Create(Path.Combine(smDir, "AI Quota.lnk"), targetExe, AppInfo.InstallDir, null);
                    ShortcutHelper.Create(Path.Combine(smDir, "AI Quota Kaldır.lnk"), uninstExe, AppInfo.InstallDir, "--uninstall");
                }

                using (var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (runKey != null)
                    {
                        if (_chkStartup.Checked) runKey.SetValue("AIQuotaTray", "\"" + targetExe + "\"");
                        else runKey.DeleteValue("AIQuotaTray", false);
                    }
                }

                Hide();
                Process.Start(new ProcessStartInfo { FileName = targetExe, Arguments = "--setup", WorkingDirectory = AppInfo.InstallDir, UseShellExecute = true });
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
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\AIQuotaTray", false);

                string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AI Quota.lnk");
                if (File.Exists(desk)) File.Delete(desk);

                string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AI Quota");
                if (Directory.Exists(smDir)) Directory.Delete(smDir, true);

                string exe = Path.Combine(AppInfo.InstallDir, "AIQuotaTray.exe");
                if (File.Exists(exe)) File.Delete(exe);

                string cache = Path.Combine(AppInfo.InstallDir, "cache.json");
                if (File.Exists(cache)) File.Delete(cache);

                MessageBox.Show("AI Quota başarıyla kaldırıldı.", "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Information);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + AppInfo.InstallDir + "\"",
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                });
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
            bool isUpdate = (args.Length > 0 && args[0].Equals("--update", StringComparison.OrdinalIgnoreCase))
                            || File.Exists(Path.Combine(AppInfo.InstallDir, "AIQuotaTray.exe"));
            if (isUpdate)
            {
                Application.Run(new UpdatedForm());
                return;
            }
            Application.Run(new InstallerForm());
        }
    }
}
