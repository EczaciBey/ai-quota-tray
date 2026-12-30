using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AIQuotaTray
{
    static class WinCred
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredEnumerate(string filter, uint flags, out int count, out IntPtr credentialsPtr);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern void CredFree(IntPtr cred);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out int pquns);

        // 1: user not present, 2: busy/fullscreen, 3: D3D fullscreen (games), 4: presentation,
        // 5: accepts notifications, 6: quiet time (Focus Assist), 7: windows store app
        static int UserNotificationState()
        {
            try
            {
                int st;
                if (SHQueryUserNotificationState(out st) == 0) return st;
            }
            catch { }
            return 5;
        }

        public static bool IsForegroundFullscreen()
        {
            int st = UserNotificationState();
            if (st == 2 || st == 3 || st == 4) return true;

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var sb = new StringBuilder(64);
            GetClassName(fg, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls == "Shell_TrayWnd" || cls == "Progman" || cls == "WorkerW") return false;
            RECT r;
            if (!GetWindowRect(fg, out r)) return false;
            Rectangle scr;
            try { scr = Screen.FromHandle(fg).Bounds; }
            catch { scr = Screen.PrimaryScreen.Bounds; }
            return r.Left <= scr.Left && r.Top <= scr.Top && r.Right >= scr.Right && r.Bottom >= scr.Bottom;
        }

        // Never pop windows, toasts or spawn helper processes while gaming, presenting,
        // in Focus Assist, or when the user is away.
        public static bool ShouldSuppressPopups()
        {
            int st = UserNotificationState();
            if (st == 1 || st == 6) return true;
            return IsForegroundFullscreen();
        }

        public static byte[] Read(string target)
        {
            IntPtr ptr;
            if (!CredRead(target, 1, 0, out ptr)) return null;
            try
            {
                var c = (CREDENTIAL)Marshal.PtrToStructure(ptr, typeof(CREDENTIAL));
                if (c.CredentialBlob == IntPtr.Zero || c.CredentialBlobSize == 0) return null;
                byte[] b = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, b, 0, (int)c.CredentialBlobSize);
                return b;
            }
            finally
            {
                CredFree(ptr);
            }
        }

        public static List<byte[]> ReadAllMatching(Func<string, bool> predicate)
        {
            var found = new List<Tuple<long, byte[]>>();
            IntPtr pCreds;
            int count;
            if (!CredEnumerate(null, 0, out count, out pCreds)) return new List<byte[]>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr p = Marshal.ReadIntPtr(pCreds, i * IntPtr.Size);
                    var c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                    if (c.Type != 1 || string.IsNullOrEmpty(c.TargetName)) continue;
                    if (c.CredentialBlob == IntPtr.Zero || c.CredentialBlobSize == 0) continue;
                    if (!predicate(c.TargetName)) continue;
                    byte[] b = new byte[c.CredentialBlobSize];
                    Marshal.Copy(c.CredentialBlob, b, 0, (int)c.CredentialBlobSize);
                    long ts = ((long)c.LastWritten.dwHighDateTime << 32) | (uint)c.LastWritten.dwLowDateTime;
                    found.Add(Tuple.Create(ts, b));
                }
            }
            finally
            {
                CredFree(pCreds);
            }
            found.Sort((a, b) => b.Item1.CompareTo(a.Item1));
            var list = new List<byte[]>(found.Count);
            foreach (var item in found) list.Add(item.Item2);
            return list;
        }
    }

    class QuotaResult
    {
        public bool ClaudeOk;
        public string ClaudePlan = "Claude Pro";
        public string ClaudeError = "";
        public int? ClaudeSessionLeft;
        public string ClaudeSessionReset = "—";
        public string ClaudeSessionResetAt = "";
        public int? ClaudeWeeklyLeft;
        public string ClaudeWeeklyReset = "—";
        public string ClaudeWeeklyResetAt = "";
        public int? ClaudeResetCredits;
        public string ClaudeResetExpiry = "—";

        public bool GeminiOk;
        public string GeminiPlan = "Gemini Pro";
        public string GeminiError = "";
        public int? GeminiSessionLeft;
        public string GeminiSessionReset = "—";
        public int? GeminiWeeklyLeft;
        public string GeminiWeeklyReset = "—";
        public string GeminiWeeklyResetAt = "";
        public int? AgSessionLeft;
        public string AgSessionReset = "—";
        public int? AgWeeklyLeft;
        public string AgWeeklyReset = "—";

        public bool CodexOk;
        public string CodexPlan = "Codex";
        public string CodexError = "";
        public int? CodexPrimaryLeft;
        public string CodexPrimaryReset = "—";
        public string CodexPrimaryLabel = "Oturum (5s)";
        public int? CodexSecondaryLeft;
        public string CodexSecondaryReset = "—";
        public string CodexSecondaryResetAt = "";
        public string CodexSecondaryLabel = "Haftalık (7g)";
        public int? CodexResetCredits;
        public string CodexResetExpiry = "—";

        public DateTime UpdatedAt = DateTime.Now;
    }

    static class ProviderPrefs
    {
        const string KeyPath = @"Software\AIQuotaTray";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppName = "AIQuotaTray";

        public static bool EnableClaude = Load("EnableClaude", true);
        public static bool EnableGemini = Load("EnableGemini", true);
        public static bool EnableCodex  = Load("EnableCodex", true);
        public static bool ShowPill     = Load("ShowPill", true);
        public static bool LowQuotaAlerts = Load("LowQuotaAlerts", true);
        public static int RefreshMinutes = LoadInt("RefreshMinutes", 2, 1, 60);
        public static int PillMode       = LoadInt("PillMode", 0, 0, 2); // 0: 5s/7g, 1: 5s, 2: 7g
        public static int PillOpacity    = LoadInt("PillOpacity", 100, 60, 100);
        public static int PillScreenIndex = LoadInt("PillScreenIndex", 0, 0, 10);
        public static int PillFontSize   = LoadInt("PillFontSize", 10, 7, 24);
        public static bool MobileWebEnabled = Load("MobileWebEnabled", true);
        public static bool MobileWebLan     = Load("MobileWebLan", true);
        public static int MobileWebPort     = LoadInt("MobileWebPort", 19876, 1024, 65535);

        public static Screen GetTargetScreen()
        {
            var screens = Screen.AllScreens;
            if (screens != null && PillScreenIndex >= 0 && PillScreenIndex < screens.Length)
                return screens[PillScreenIndex];
            return Screen.PrimaryScreen;
        }

        static bool Load(string name, bool def)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue(name);
                        if (v != null) return Convert.ToInt32(v) != 0;
                    }
                }
            }
            catch { }
            return def;
        }

        static int LoadInt(string name, int def, int minVal, int maxVal)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue(name);
                        if (v != null)
                        {
                            int val = Convert.ToInt32(v);
                            if (val >= minVal && val <= maxVal) return val;
                        }
                    }
                }
            }
            catch { }
            return def;
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, false))
                    return key != null && key.GetValue(AppName) != null;
            }
            catch { return false; }
        }

        public static void SetStartup(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (key == null) return;
                    if (enable) key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                    else key.DeleteValue(AppName, false);
                }
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (k != null)
                    {
                        k.SetValue("EnableClaude", EnableClaude ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("EnableGemini", EnableGemini ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("EnableCodex",  EnableCodex  ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("ShowPill",       ShowPill       ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("LowQuotaAlerts", LowQuotaAlerts ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("RefreshMinutes", RefreshMinutes, RegistryValueKind.DWord);
                        k.SetValue("PillMode",       PillMode, RegistryValueKind.DWord);
                        k.SetValue("PillOpacity",    PillOpacity, RegistryValueKind.DWord);
                        k.SetValue("PillScreenIndex", PillScreenIndex, RegistryValueKind.DWord);
                        k.SetValue("PillFontSize",   PillFontSize, RegistryValueKind.DWord);
                        k.SetValue("MobileWebEnabled", MobileWebEnabled ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("MobileWebLan",   MobileWebLan ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("MobileWebPort",  MobileWebPort, RegistryValueKind.DWord);
                    }
                }
            }
            catch { }
        }

        public static int EnabledCount()
        {
            return (EnableClaude ? 1 : 0) + (EnableGemini ? 1 : 0) + (EnableCodex ? 1 : 0);
        }
    }

    static class QuotaFetcher
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        static string _cachedGeminiToken;
        static DateTime _cachedGeminiExpiry = DateTime.MinValue;
        static DateTime _claudeBackoffUntil = DateTime.MinValue;
        public static bool LastGeminiOk = false;
        static QuotaResult _lastGood = LoadCache();

        static string CachePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache.json"); }
        }

        static QuotaResult LoadCache()
        {
            try
            {
                if (!File.Exists(CachePath)) return new QuotaResult();
                var d = Dict(Json.DeserializeObject(File.ReadAllText(CachePath, Encoding.UTF8)));
                if (d == null) return new QuotaResult();
                var r = new QuotaResult();
                var cs = GetDouble(d, "ClaudeSessionLeft"); if (cs.HasValue) r.ClaudeSessionLeft = (int)cs.Value;
                var cw = GetDouble(d, "ClaudeWeeklyLeft"); if (cw.HasValue) r.ClaudeWeeklyLeft = (int)cw.Value;
                r.ClaudeSessionReset = (GetVal(d, "ClaudeSessionReset") as string) ?? "—";
                r.ClaudeSessionResetAt = (GetVal(d, "ClaudeSessionResetAt") as string) ?? "";
                r.ClaudeWeeklyReset = (GetVal(d, "ClaudeWeeklyReset") as string) ?? "—";
                r.ClaudeWeeklyResetAt = (GetVal(d, "ClaudeWeeklyResetAt") as string) ?? "";
                var crc = GetDouble(d, "ClaudeResetCredits"); if (crc.HasValue) r.ClaudeResetCredits = (int)crc.Value;
                r.ClaudeResetExpiry = (GetVal(d, "ClaudeResetExpiry") as string) ?? "—";
                r.ClaudePlan = (GetVal(d, "ClaudePlan") as string) ?? "Claude Pro";
                var gs = GetDouble(d, "GeminiSessionLeft"); if (gs.HasValue) r.GeminiSessionLeft = (int)gs.Value;
                var gw = GetDouble(d, "GeminiWeeklyLeft"); if (gw.HasValue) r.GeminiWeeklyLeft = (int)gw.Value;
                r.GeminiSessionReset = (GetVal(d, "GeminiSessionReset") as string) ?? "—";
                r.GeminiWeeklyReset = (GetVal(d, "GeminiWeeklyReset") as string) ?? "—";
                r.GeminiWeeklyResetAt = (GetVal(d, "GeminiWeeklyResetAt") as string) ?? "";
                r.GeminiPlan = (GetVal(d, "GeminiPlan") as string) ?? "Gemini Pro";
                var as5 = GetDouble(d, "AgSessionLeft"); if (as5.HasValue) r.AgSessionLeft = (int)as5.Value;
                var aw7 = GetDouble(d, "AgWeeklyLeft"); if (aw7.HasValue) r.AgWeeklyLeft = (int)aw7.Value;
                r.AgSessionReset = (GetVal(d, "AgSessionReset") as string) ?? "—";
                r.AgWeeklyReset = (GetVal(d, "AgWeeklyReset") as string) ?? "—";
                var cx1 = GetDouble(d, "CodexPrimaryLeft"); if (cx1.HasValue) r.CodexPrimaryLeft = (int)cx1.Value;
                var cx2 = GetDouble(d, "CodexSecondaryLeft"); if (cx2.HasValue) r.CodexSecondaryLeft = (int)cx2.Value;
                r.CodexPrimaryReset = (GetVal(d, "CodexPrimaryReset") as string) ?? "—";
                r.CodexSecondaryReset = (GetVal(d, "CodexSecondaryReset") as string) ?? "—";
                r.CodexSecondaryResetAt = (GetVal(d, "CodexSecondaryResetAt") as string) ?? "";
                r.CodexPrimaryLabel = (GetVal(d, "CodexPrimaryLabel") as string) ?? "Oturum (5s)";
                r.CodexSecondaryLabel = (GetVal(d, "CodexSecondaryLabel") as string) ?? "Haftalık (7g)";
                var cxrc = GetDouble(d, "CodexResetCredits"); if (cxrc.HasValue) r.CodexResetCredits = (int)cxrc.Value;
                r.CodexResetExpiry = (GetVal(d, "CodexResetExpiry") as string) ?? "—";
                r.CodexPlan = (GetVal(d, "CodexPlan") as string) ?? "Codex";
                return r;
            }
            catch { return new QuotaResult(); }
        }

        static void SaveCache(QuotaResult r)
        {
            try
            {
                var d = new Dictionary<string, object>
                {
                    { "ClaudePlan", r.ClaudePlan },
                    { "ClaudeSessionLeft", r.ClaudeSessionLeft },
                    { "ClaudeSessionReset", r.ClaudeSessionReset },
                    { "ClaudeSessionResetAt", r.ClaudeSessionResetAt },
                    { "ClaudeWeeklyLeft", r.ClaudeWeeklyLeft },
                    { "ClaudeWeeklyReset", r.ClaudeWeeklyReset },
                    { "ClaudeWeeklyResetAt", r.ClaudeWeeklyResetAt },
                    { "ClaudeResetCredits", r.ClaudeResetCredits },
                    { "ClaudeResetExpiry", r.ClaudeResetExpiry },
                    { "GeminiPlan", r.GeminiPlan },
                    { "GeminiSessionLeft", r.GeminiSessionLeft },
                    { "GeminiSessionReset", r.GeminiSessionReset },
                    { "GeminiWeeklyLeft", r.GeminiWeeklyLeft },
                    { "GeminiWeeklyReset", r.GeminiWeeklyReset },
                    { "GeminiWeeklyResetAt", r.GeminiWeeklyResetAt },
                    { "AgSessionLeft", r.AgSessionLeft },
                    { "AgSessionReset", r.AgSessionReset },
                    { "AgWeeklyLeft", r.AgWeeklyLeft },
                    { "AgWeeklyReset", r.AgWeeklyReset },
                    { "CodexPlan", r.CodexPlan },
                    { "CodexPrimaryLeft", r.CodexPrimaryLeft },
                    { "CodexPrimaryReset", r.CodexPrimaryReset },
                    { "CodexPrimaryLabel", r.CodexPrimaryLabel },
                    { "CodexSecondaryLeft", r.CodexSecondaryLeft },
                    { "CodexSecondaryReset", r.CodexSecondaryReset },
                    { "CodexSecondaryResetAt", r.CodexSecondaryResetAt },
                    { "CodexSecondaryLabel", r.CodexSecondaryLabel },
                    { "CodexResetCredits", r.CodexResetCredits },
                    { "CodexResetExpiry", r.CodexResetExpiry }
                };
                string tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, Json.Serialize(d), new UTF8Encoding(false));
                File.Copy(tmp, CachePath, true);
                File.Delete(tmp);
            }
            catch { }
        }

        static void ApplyClaudeCache(QuotaResult res)
        {
            if (_lastGood == null) return;
            if (!string.IsNullOrEmpty(_lastGood.ClaudePlan)) res.ClaudePlan = _lastGood.ClaudePlan;
            if (!res.ClaudeSessionLeft.HasValue && _lastGood.ClaudeSessionLeft.HasValue)
            {
                res.ClaudeSessionLeft = _lastGood.ClaudeSessionLeft;
                if (!string.IsNullOrWhiteSpace(_lastGood.ClaudeSessionResetAt))
                {
                    DateTimeOffset sDt;
                    if (DateTimeOffset.TryParse(_lastGood.ClaudeSessionResetAt, out sDt) && sDt > DateTimeOffset.UtcNow.AddMinutes(-2))
                    {
                        res.ClaudeSessionResetAt = _lastGood.ClaudeSessionResetAt;
                        res.ClaudeSessionReset = FormatReset(_lastGood.ClaudeSessionResetAt);
                    }
                    else
                    {
                        res.ClaudeSessionResetAt = "";
                        res.ClaudeSessionReset = "—";
                    }
                }
                else
                {
                    res.ClaudeSessionReset = _lastGood.ClaudeSessionReset;
                }
            }
            if (!res.ClaudeWeeklyLeft.HasValue && _lastGood.ClaudeWeeklyLeft.HasValue)
            {
                res.ClaudeWeeklyLeft = _lastGood.ClaudeWeeklyLeft;
                res.ClaudeWeeklyResetAt = _lastGood.ClaudeWeeklyResetAt;
                res.ClaudeWeeklyReset = !string.IsNullOrWhiteSpace(_lastGood.ClaudeWeeklyResetAt)
                    ? FormatReset(_lastGood.ClaudeWeeklyResetAt) : _lastGood.ClaudeWeeklyReset;
            }
            if (!res.ClaudeResetCredits.HasValue && _lastGood.ClaudeResetCredits.HasValue)
            {
                res.ClaudeResetCredits = _lastGood.ClaudeResetCredits;
                res.ClaudeResetExpiry = _lastGood.ClaudeResetExpiry;
            }
        }

        static void ApplyGeminiCache(QuotaResult res)
        {
            if (_lastGood == null) return;
            if (!string.IsNullOrEmpty(_lastGood.GeminiPlan)) res.GeminiPlan = _lastGood.GeminiPlan;
            if (!res.GeminiSessionLeft.HasValue && _lastGood.GeminiSessionLeft.HasValue)
            {
                res.GeminiSessionLeft = _lastGood.GeminiSessionLeft;
                res.GeminiSessionReset = _lastGood.GeminiSessionReset;
            }
            if (!res.GeminiWeeklyLeft.HasValue && _lastGood.GeminiWeeklyLeft.HasValue)
            {
                res.GeminiWeeklyLeft = _lastGood.GeminiWeeklyLeft;
                res.GeminiWeeklyResetAt = _lastGood.GeminiWeeklyResetAt;
                res.GeminiWeeklyReset = !string.IsNullOrWhiteSpace(_lastGood.GeminiWeeklyResetAt)
                    ? FormatReset(_lastGood.GeminiWeeklyResetAt) : _lastGood.GeminiWeeklyReset;
            }
            if (!res.AgSessionLeft.HasValue && _lastGood.AgSessionLeft.HasValue)
            {
                res.AgSessionLeft = _lastGood.AgSessionLeft;
                res.AgSessionReset = _lastGood.AgSessionReset;
            }
            if (!res.AgWeeklyLeft.HasValue && _lastGood.AgWeeklyLeft.HasValue)
            {
                res.AgWeeklyLeft = _lastGood.AgWeeklyLeft;
                res.AgWeeklyReset = _lastGood.AgWeeklyReset;
            }
        }

        static void ApplyCodexCache(QuotaResult res)
        {
            if (_lastGood == null) return;
            if (!string.IsNullOrEmpty(_lastGood.CodexPlan)) res.CodexPlan = _lastGood.CodexPlan;
            if (!res.CodexPrimaryLeft.HasValue && _lastGood.CodexPrimaryLeft.HasValue)
            {
                res.CodexPrimaryLeft = _lastGood.CodexPrimaryLeft;
                res.CodexPrimaryReset = _lastGood.CodexPrimaryReset;
                res.CodexPrimaryLabel = _lastGood.CodexPrimaryLabel;
            }
            if (!res.CodexSecondaryLeft.HasValue && _lastGood.CodexSecondaryLeft.HasValue)
            {
                res.CodexSecondaryLeft = _lastGood.CodexSecondaryLeft;
                res.CodexSecondaryResetAt = _lastGood.CodexSecondaryResetAt;
                res.CodexSecondaryReset = !string.IsNullOrWhiteSpace(_lastGood.CodexSecondaryResetAt)
                    ? FormatReset(_lastGood.CodexSecondaryResetAt) : _lastGood.CodexSecondaryReset;
                res.CodexSecondaryLabel = _lastGood.CodexSecondaryLabel;
            }
            if (!res.CodexResetCredits.HasValue && _lastGood.CodexResetCredits.HasValue)
            {
                res.CodexResetCredits = _lastGood.CodexResetCredits;
                res.CodexResetExpiry = _lastGood.CodexResetExpiry;
            }
        }

        const string ClaudeRefreshUrlPrimary = "https://platform.claude.com/v1/oauth/token";
        const string ClaudeRefreshUrlFallback = "https://console.anthropic.com/v1/oauth/token";
        const string ClaudeClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        const string GoogleTokenUrl = "https://oauth2.googleapis.com/token";
        static readonly string[,] GoogleOAuthClients = new[,]
        {
            { "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com", "GOCSPX-" + "K58FWR486LdLJ1mLB8sXC4z6qDAf" },
            { "30060185654-mu1nfoqpkum2s5a2vuqm7b1l4pbpcomv.apps.googleusercontent.com",   "GOCSPX-" + "WRmA83KV1Ml6gTMW5mHzKRr0ZXSc" },
            { "884354919052-36trc1jjb3tguiac32ov6cod268c5blh.apps.googleusercontent.com",  "GOCSPX-" + "9YQWpF7RWDC0QTdj-YxKMwR0ZtsX" },
            { "914179992604-d1l7bnlhr5lbbhtbflmb5og94esm9cqp.apps.googleusercontent.com",  "GOCSPX-" + "E4aenoVaiK6k2_-uLB6eq7swltcD" }
        };
        static int _lastGoogleClientIdx = 0;

        static string FormatReset(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return "—";
            DateTimeOffset dt;
            if (!DateTimeOffset.TryParse(iso, out dt)) return "—";
            return FormatDiff(dt.ToLocalTime() - DateTimeOffset.Now);
        }

        static string FormatUnixReset(long unixSeconds)
        {
            if (unixSeconds <= 0) return "—";
            var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
            return FormatDiff(dt - DateTimeOffset.Now);
        }

        static string FormatDiff(TimeSpan diff)
        {
            if (diff.TotalSeconds <= 0) return "Sıfırlanıyor";
            int d = (int)Math.Floor(diff.TotalDays);
            int h = diff.Hours;
            int m = diff.Minutes;
            if (d > 0) return d + "g " + h + "s";
            if (h > 0) return h + "s " + m + "dk";
            return m + "dk";
        }

        static Dictionary<string, object> Dict(object o)
        {
            return o as Dictionary<string, object>;
        }

        static object GetVal(Dictionary<string, object> d, string k)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        static double? GetDouble(Dictionary<string, object> d, string k)
        {
            object v = GetVal(d, k);
            if (v == null) return null;
            try
            {
                if (v is string)
                {
                    double r;
                    if (double.TryParse((string)v, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out r))
                        return r;
                    return null;
                }
                return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        static string HttpRequest(string url, string method, Dictionary<string, string> headers, string body)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = 12000;
            req.ReadWriteTimeout = 12000;
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = kv.Value;
                else if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = kv.Value;
                else if (kv.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = kv.Value;
                else req.Headers[kv.Key] = kv.Value;
            }
            if (body != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        public static QuotaResult GetLastGoodSnapshot()
        {
            if (_lastGood == null) return new QuotaResult();
            return new QuotaResult
            {
                ClaudeWeeklyLeft = _lastGood.ClaudeWeeklyLeft,
                ClaudeWeeklyResetAt = _lastGood.ClaudeWeeklyResetAt,
                ClaudeResetCredits = _lastGood.ClaudeResetCredits,
                GeminiWeeklyLeft = _lastGood.GeminiWeeklyLeft,
                GeminiWeeklyResetAt = _lastGood.GeminiWeeklyResetAt,
                CodexSecondaryLeft = _lastGood.CodexSecondaryLeft,
                CodexSecondaryResetAt = _lastGood.CodexSecondaryResetAt,
                CodexResetCredits = _lastGood.CodexResetCredits
            };
        }

        public static QuotaResult FetchAll(bool useClaude, bool useGemini, bool useCodex)
        {
            var res = new QuotaResult();
            if (useClaude) FetchClaude(res);
            if (useGemini) FetchGemini(res);
            if (useCodex) FetchCodex(res);
            res.UpdatedAt = DateTime.Now;
            if (useClaude && !res.ClaudeOk) ApplyClaudeCache(res);
            if (useGemini && !res.GeminiOk) ApplyGeminiCache(res);
            if (useCodex && !res.CodexOk) ApplyCodexCache(res);
            if (res.ClaudeOk || res.GeminiOk || res.CodexOk)
            {
                if (res.ClaudeOk)
                {
                    _lastGood.ClaudePlan = res.ClaudePlan;
                    _lastGood.ClaudeSessionLeft = res.ClaudeSessionLeft;
                    _lastGood.ClaudeSessionReset = res.ClaudeSessionReset;
                    _lastGood.ClaudeSessionResetAt = res.ClaudeSessionResetAt;
                    _lastGood.ClaudeWeeklyLeft = res.ClaudeWeeklyLeft;
                    _lastGood.ClaudeWeeklyReset = res.ClaudeWeeklyReset;
                    _lastGood.ClaudeWeeklyResetAt = res.ClaudeWeeklyResetAt;
                    _lastGood.ClaudeResetCredits = res.ClaudeResetCredits;
                    _lastGood.ClaudeResetExpiry = res.ClaudeResetExpiry;
                }
                if (res.GeminiOk)
                {
                    _lastGood.GeminiPlan = res.GeminiPlan;
                    _lastGood.GeminiSessionLeft = res.GeminiSessionLeft;
                    _lastGood.GeminiSessionReset = res.GeminiSessionReset;
                    _lastGood.GeminiWeeklyLeft = res.GeminiWeeklyLeft;
                    _lastGood.GeminiWeeklyReset = res.GeminiWeeklyReset;
                    _lastGood.GeminiWeeklyResetAt = res.GeminiWeeklyResetAt;
                    _lastGood.AgSessionLeft = res.AgSessionLeft;
                    _lastGood.AgSessionReset = res.AgSessionReset;
                    _lastGood.AgWeeklyLeft = res.AgWeeklyLeft;
                    _lastGood.AgWeeklyReset = res.AgWeeklyReset;
                }
                if (res.CodexOk)
                {
                    _lastGood.CodexPlan = res.CodexPlan;
                    _lastGood.CodexPrimaryLeft = res.CodexPrimaryLeft;
                    _lastGood.CodexPrimaryReset = res.CodexPrimaryReset;
                    _lastGood.CodexPrimaryLabel = res.CodexPrimaryLabel;
                    _lastGood.CodexSecondaryLeft = res.CodexSecondaryLeft;
                    _lastGood.CodexSecondaryReset = res.CodexSecondaryReset;
                    _lastGood.CodexSecondaryResetAt = res.CodexSecondaryResetAt;
                    _lastGood.CodexSecondaryLabel = res.CodexSecondaryLabel;
                    _lastGood.CodexResetCredits = res.CodexResetCredits;
                    _lastGood.CodexResetExpiry = res.CodexResetExpiry;
                }
                SaveCache(_lastGood);
            }
            return res;
        }

        public static QuotaResult FetchAll()
        {
            return FetchAll(true, true, true);
        }

        const string CodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
        const string CodexRefreshUrl = "https://auth.openai.com/oauth/token";

        static string RefreshCodexToken(string authPath, Dictionary<string, object> root, Dictionary<string, object> tokens)
        {
            string refreshTok = GetVal(tokens, "refresh_token") as string;
            if (string.IsNullOrEmpty(refreshTok)) return null;
            try
            {
                string form = "grant_type=refresh_token"
                    + "&refresh_token=" + Uri.EscapeDataString(refreshTok)
                    + "&client_id=" + Uri.EscapeDataString(CodexClientId);
                var headers = new Dictionary<string, string>
                {
                    { "Content-Type", "application/x-www-form-urlencoded" },
                    { "Accept", "application/json" }
                };
                string raw = HttpRequest(CodexRefreshUrl, "POST", headers, form);
                var resp = Dict(Json.DeserializeObject(raw));
                string newAccess = GetVal(resp, "access_token") as string;
                if (string.IsNullOrEmpty(newAccess)) return null;

                tokens["access_token"] = newAccess;
                string newRefresh = GetVal(resp, "refresh_token") as string;
                if (!string.IsNullOrEmpty(newRefresh)) tokens["refresh_token"] = newRefresh;
                string newId = GetVal(resp, "id_token") as string;
                if (!string.IsNullOrEmpty(newId)) tokens["id_token"] = newId;
                root["tokens"] = tokens;
                root["last_refresh"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

                try
                {
                    string tmp = authPath + ".tmp";
                    File.WriteAllText(tmp, Json.Serialize(root), new UTF8Encoding(false));
                    File.Copy(tmp, authPath, true);
                    File.Delete(tmp);
                }
                catch { }
                return newAccess;
            }
            catch
            {
                return null;
            }
        }

        static string CodexWindowLabel(double? sec, string fallback)
        {
            if (!sec.HasValue || sec.Value <= 0) return fallback;
            if (sec.Value >= 86400 * 14) return "Aylık (30g)";
            if (sec.Value >= 86400 * 2) return "Haftalık (7g)";
            if (sec.Value >= 3600) return "Oturum (" + (int)Math.Round(sec.Value / 3600.0) + "s)";
            return fallback;
        }

        static void FetchCodex(QuotaResult res)
        {
            try
            {
                string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                string path = !string.IsNullOrWhiteSpace(codexHome)
                    ? Path.Combine(codexHome, "auth.json")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
                if (!File.Exists(path)) { res.CodexError = "Oturum yok"; return; }

                var root = Dict(Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)));
                var tokens = Dict(GetVal(root, "tokens"));
                string token = GetVal(tokens, "access_token") as string;
                string accountId = GetVal(tokens, "account_id") as string;
                if (string.IsNullOrEmpty(token)) { res.CodexError = "Token eksik"; return; }

                string raw = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var headers = new Dictionary<string, string>
                    {
                        { "Authorization", "Bearer " + token },
                        { "Accept", "application/json" }
                    };
                    if (!string.IsNullOrEmpty(accountId))
                        headers["ChatGPT-Account-Id"] = accountId;
                    try
                    {
                        raw = HttpRequest("https://chatgpt.com/backend-api/wham/usage", "GET", headers, null);
                        break;
                    }
                    catch (WebException wex)
                    {
                        using (var hr = wex.Response as HttpWebResponse)
                        {
                            if (attempt == 0 && hr != null && (hr.StatusCode == HttpStatusCode.Unauthorized || hr.StatusCode == HttpStatusCode.Forbidden))
                            {
                                string fresh = RefreshCodexToken(path, root, tokens);
                                if (!string.IsNullOrEmpty(fresh)) { token = fresh; continue; }
                            }
                        }
                        throw;
                    }
                }
                if (string.IsNullOrEmpty(raw)) { res.CodexError = "Yanıt alınamadı"; return; }
                var data = Dict(Json.DeserializeObject(raw));
                string planType = GetVal(data, "plan_type") as string;
                if (!string.IsNullOrEmpty(planType))
                    res.CodexPlan = "Codex " + char.ToUpper(planType[0]) + planType.Substring(1);

                var rl = Dict(GetVal(data, "rate_limit"));
                var pw = Dict(GetVal(rl, "primary_window"));
                var pwUsed = GetDouble(pw, "used_percent");
                if (pwUsed.HasValue)
                {
                    res.CodexPrimaryLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - pwUsed.Value)));
                    res.CodexPrimaryLabel = CodexWindowLabel(GetDouble(pw, "limit_window_seconds"), "Oturum (5s)");
                    var pwReset = GetDouble(pw, "reset_at");
                    if (pwReset.HasValue) res.CodexPrimaryReset = FormatUnixReset((long)pwReset.Value);
                }

                var sw = Dict(GetVal(rl, "secondary_window"));
                var swUsed = GetDouble(sw, "used_percent");
                if (swUsed.HasValue)
                {
                    res.CodexSecondaryLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - swUsed.Value)));
                    res.CodexSecondaryLabel = CodexWindowLabel(GetDouble(sw, "limit_window_seconds"), "Haftalık (7g)");
                    var swReset = GetDouble(sw, "reset_at");
                    if (swReset.HasValue)
                    {
                        res.CodexSecondaryReset = FormatUnixReset((long)swReset.Value);
                        res.CodexSecondaryResetAt = DateTimeOffset.FromUnixTimeSeconds((long)swReset.Value).UtcDateTime.ToString("o");
                    }
                }

                // Fallback banked reset count from /wham/usage
                var rlcUsage = Dict(GetVal(data, "rate_limit_reset_credits"));
                var usageCount = GetDouble(rlcUsage, "available_count");
                if (usageCount.HasValue && usageCount.Value >= 0)
                    res.CodexResetCredits = (int)Math.Floor(usageCount.Value);

                // Detailed banked reset credits + earliest expiry
                try
                {
                    var rHeaders = new Dictionary<string, string>
                    {
                        { "Authorization", "Bearer " + token },
                        { "Accept", "application/json" },
                        { "OpenAI-Beta", "codex-1" },
                        { "originator", "Codex Desktop" }
                    };
                    if (!string.IsNullOrEmpty(accountId))
                        rHeaders["ChatGPT-Account-Id"] = accountId;
                    string rcRaw = HttpRequest("https://chatgpt.com/backend-api/wham/rate-limit-reset-credits", "GET", rHeaders, null);
                    var rcData = Dict(Json.DeserializeObject(rcRaw));
                    var rcCount = GetDouble(rcData, "available_count");
                    if (rcCount.HasValue && rcCount.Value >= 0)
                        res.CodexResetCredits = (int)Math.Floor(rcCount.Value);

                    var credits = GetVal(rcData, "credits") as IEnumerable;
                    if (credits != null)
                    {
                        DateTimeOffset? earliest = null;
                        foreach (var cObj in credits)
                        {
                            var c = Dict(cObj);
                            string status = (GetVal(c, "status") as string ?? "available").ToLowerInvariant();
                            if (status != "available") continue;
                            string expStr = GetVal(c, "expires_at") as string;
                            DateTimeOffset expDt;
                            if (!string.IsNullOrEmpty(expStr) && DateTimeOffset.TryParse(expStr, out expDt))
                            {
                                if (!earliest.HasValue || expDt < earliest.Value) earliest = expDt;
                            }
                        }
                        if (earliest.HasValue)
                            res.CodexResetExpiry = FormatDiff(earliest.Value.ToLocalTime() - DateTimeOffset.Now);
                    }
                }
                catch { }

                res.CodexOk = res.CodexPrimaryLeft.HasValue || res.CodexSecondaryLeft.HasValue;
                if (!res.CodexOk) res.CodexError = "Kota verisi yok";
            }
            catch
            {
                res.CodexError = "Bağlantı / oturum hatası";
            }
        }

        public static void ClearBackoff()
        {
            _claudeBackoffUntil = DateTime.MinValue;
            _claude429Streak = 0;
            _claudeRefreshExpired = false;
            _lastClaudePollUtc = DateTime.MinValue;
            _lastAgyRun = DateTime.MinValue;
            _cachedGeminiToken = null;
            _cachedGeminiExpiry = DateTime.MinValue;
            _cachedGeminiRefreshKey = null;
        }

        const string ClaudeUserAgent = "claude-cli/2.1.354 (external, cli)";
        static int _claude429Streak = 0;
        static DateTime _lastClaudePollUtc = DateTime.MinValue;
        static DateTime _lastClaudeApiDataUtc = DateTime.MinValue;
        static DateTime _lastClaudeCredWriteUtc = DateTime.MinValue;
        static bool _claudeBackoffFromRefresh = false;
        static bool _claudeRefreshExpired = false;
        static DateTime _lastAgyRun = DateTime.MinValue;
        static string _cachedGeminiRefreshKey;

        static void ApplyClaude429Backoff(HttpWebResponse hr, bool fromRefresh)
        {
            _claude429Streak = Math.Min(6, _claude429Streak + 1);
            int waitSec = 0;
            if (hr != null)
            {
                string ra = hr.Headers["Retry-After"];
                int parsed;
                if (!string.IsNullOrEmpty(ra) && int.TryParse(ra, out parsed) && parsed > 0)
                    waitSec = Math.Max(60, Math.Min(3600, parsed + 5));
            }
            if (waitSec == 0)
            {
                // Exponential backoff: 5m -> 10m -> 20m -> 30m
                int[] steps = new[] { 300, 600, 1200, 1800 };
                waitSec = steps[Math.Min(_claude429Streak - 1, steps.Length - 1)];
            }
            _claudeBackoffUntil = DateTime.UtcNow.AddSeconds(waitSec);
            _claudeBackoffFromRefresh = fromRefresh;
        }

        static string FormatClaudeBackoffError()
        {
            int remMin = Math.Max(1, (int)Math.Ceiling((_claudeBackoffUntil - DateTime.UtcNow).TotalMinutes));
            return "Hız sınırı (" + remMin + " dk)";
        }

        static string RefreshClaudeToken(string credPath, Dictionary<string, object> root, Dictionary<string, object> oauth)
        {
            string refreshToken = GetVal(oauth, "refreshToken") as string;
            if (string.IsNullOrEmpty(refreshToken)) return null;

            var payload = new Dictionary<string, object>
            {
                { "grant_type", "refresh_token" },
                { "refresh_token", refreshToken },
                { "client_id", ClaudeClientId }
            };
            string body = Json.Serialize(payload);
            var headers = new Dictionary<string, string>
            {
                { "Content-Type", "application/json" },
                { "Accept", "application/json" },
                { "User-Agent", ClaudeUserAgent }
            };

            foreach (string url in new[] { ClaudeRefreshUrlPrimary, ClaudeRefreshUrlFallback })
            {
                try
                {
                    string raw = HttpRequest(url, "POST", headers, body);
                    var resp = Dict(Json.DeserializeObject(raw));
                    string newAccess = GetVal(resp, "access_token") as string;
                    if (string.IsNullOrEmpty(newAccess)) continue;

                    oauth["accessToken"] = newAccess;
                    string newRefresh = GetVal(resp, "refresh_token") as string;
                    if (!string.IsNullOrEmpty(newRefresh))
                        oauth["refreshToken"] = newRefresh;

                    var expiresIn = GetDouble(resp, "expires_in");
                    double lifeSec = (expiresIn.HasValue && expiresIn.Value > 0) ? expiresIn.Value : 28800.0;
                    long newExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(lifeSec * 1000.0);
                    oauth["expiresAt"] = newExpiresAt;
                    root["claudeAiOauth"] = oauth;

                    try
                    {
                        string tmp = credPath + ".tmp";
                        File.WriteAllText(tmp, Json.Serialize(root), new UTF8Encoding(false));
                        File.Copy(tmp, credPath, true);
                        File.Delete(tmp);
                        _lastClaudeCredWriteUtc = File.GetLastWriteTimeUtc(credPath);
                    }
                    catch { }
                    _claudeBackoffUntil = DateTime.MinValue;
                    _claude429Streak = 0;
                    _claudeBackoffFromRefresh = false;
                    _claudeRefreshExpired = false;
                    return newAccess;
                }
                catch (WebException wex)
                {
                    using (var hr = wex.Response as HttpWebResponse)
                    {
                        if (hr != null && (int)hr.StatusCode == 400)
                        {
                            _claudeRefreshExpired = true;
                            return null;
                        }
                        if (hr != null && (int)hr.StatusCode == 429)
                        {
                            // Both endpoints share Anthropic's OAuth rate-limit bucket; stop immediately on 429.
                            ApplyClaude429Backoff(hr, true);
                            return null;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        static bool TryFetchClaudeViaMessageHeaders(string token, QuotaResult res)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("https://api.anthropic.com/v1/messages");
                req.Method = "POST";
                req.Timeout = 12000;
                req.ContentType = "application/json";
                req.Accept = "application/json";
                req.UserAgent = ClaudeUserAgent;
                req.Headers["Authorization"] = "Bearer " + token;
                req.Headers["anthropic-version"] = "2023-06-01";
                req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                byte[] bytes = Encoding.UTF8.GetBytes("{\"model\":\"claude-haiku-4-5-20251001\",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\".\"}]}");
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);

                WebHeaderCollection hdrs = null;
                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                        hdrs = resp.Headers;
                }
                catch (WebException wex)
                {
                    using (var hr = wex.Response as HttpWebResponse)
                    {
                        if (hr != null && (int)hr.StatusCode == 429)
                            hdrs = hr.Headers;
                        else
                            return false;
                    }
                }
                if (hdrs == null) return false;

                string h5 = hdrs["anthropic-ratelimit-unified-5h-utilization"];
                string r5 = hdrs["anthropic-ratelimit-unified-5h-reset"];
                string h7 = hdrs["anthropic-ratelimit-unified-7d-utilization"];
                string r7 = hdrs["anthropic-ratelimit-unified-7d-reset"];

                double v;
                long unixSec;
                if (!string.IsNullOrEmpty(h5) && double.TryParse(h5, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out v))
                {
                    double pctUsed = v <= 1.0 ? v * 100.0 : v;
                    res.ClaudeSessionLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - pctUsed)));
                    if (!string.IsNullOrEmpty(r5) && long.TryParse(r5, out unixSec))
                    {
                        res.ClaudeSessionReset = FormatUnixReset(unixSec);
                        res.ClaudeSessionResetAt = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
                    }
                }
                if (!string.IsNullOrEmpty(h7) && double.TryParse(h7, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out v))
                {
                    double pctUsed = v <= 1.0 ? v * 100.0 : v;
                    res.ClaudeWeeklyLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - pctUsed)));
                    if (!string.IsNullOrEmpty(r7) && long.TryParse(r7, out unixSec))
                    {
                        res.ClaudeWeeklyReset = FormatUnixReset(unixSec);
                        res.ClaudeWeeklyResetAt = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
                    }
                }
                if (res.ClaudeSessionLeft.HasValue || res.ClaudeWeeklyLeft.HasValue)
                {
                    if (_lastGood != null && _lastGood.ClaudeResetCredits.HasValue)
                    {
                        res.ClaudeResetCredits = _lastGood.ClaudeResetCredits;
                        res.ClaudeResetExpiry = _lastGood.ClaudeResetExpiry;
                    }
                    res.ClaudeOk = true;
                    _lastClaudePollUtc = DateTime.UtcNow;
                    _lastClaudeApiDataUtc = _lastClaudePollUtc;
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        static string RefreshGoogleToken(string refreshToken, string clientId, string clientSecret)
        {
            if (string.IsNullOrEmpty(refreshToken)) return null;
            var attempts = new List<Tuple<string, string, int>>();
            if (!string.IsNullOrEmpty(clientId))
                attempts.Add(Tuple.Create(clientId, clientSecret ?? "", -1));
            int n = GoogleOAuthClients.GetLength(0);
            for (int k = 0; k < n; k++)
            {
                int idx = (_lastGoogleClientIdx + k) % n;
                attempts.Add(Tuple.Create(GoogleOAuthClients[idx, 0], GoogleOAuthClients[idx, 1], idx));
            }
            var headers = new Dictionary<string, string>
            {
                { "Content-Type", "application/x-www-form-urlencoded" },
                { "Accept", "application/json" }
            };
            foreach (var pair in attempts)
            {
                try
                {
                    string form = "grant_type=refresh_token"
                        + "&refresh_token=" + Uri.EscapeDataString(refreshToken)
                        + "&client_id=" + Uri.EscapeDataString(pair.Item1)
                        + (string.IsNullOrEmpty(pair.Item2) ? "" : "&client_secret=" + Uri.EscapeDataString(pair.Item2));
                    string raw = HttpRequest(GoogleTokenUrl, "POST", headers, form);
                    var resp = Dict(Json.DeserializeObject(raw));
                    string newAccess = GetVal(resp, "access_token") as string;
                    if (string.IsNullOrEmpty(newAccess)) continue;
                    var expiresIn = GetDouble(resp, "expires_in");
                    double lifeSec = (expiresIn.HasValue && expiresIn.Value > 0) ? expiresIn.Value : 3600.0;
                    _cachedGeminiToken = newAccess;
                    _cachedGeminiExpiry = DateTime.UtcNow.AddSeconds(Math.Max(60, lifeSec - 60));
                    if (pair.Item3 >= 0) _lastGoogleClientIdx = pair.Item3;
                    return newAccess;
                }
                catch (WebException wex)
                {
                    if (wex.Response != null) { try { wex.Response.Close(); } catch { } }
                }
                catch { }
            }
            return null;
        }

        static string FindClaudeDesktopHistoryPath()
        {
            string best = null;
            DateTime bestWrite = DateTime.MinValue;
            Action<string> check = p =>
            {
                try
                {
                    if (!File.Exists(p)) return;
                    DateTime wt = File.GetLastWriteTimeUtc(p);
                    if (wt > bestWrite) { bestWrite = wt; best = p; }
                }
                catch { }
            };
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string cdRoot = Path.Combine(localApp, "Claude-Data");
            if (Directory.Exists(cdRoot))
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(cdRoot))
                        check(Path.Combine(dir, "plan-usage-history.json"));
                }
                catch { }
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            check(Path.Combine(appData, "Claude", "plan-usage-history.json"));
            return best;
        }

        static bool TryFetchClaudeFromDesktopHistory(QuotaResult res)
        {
            try
            {
                string histPath = FindClaudeDesktopHistoryPath();
                if (string.IsNullOrEmpty(histPath)) return false;
                string raw = File.ReadAllText(histPath, Encoding.UTF8);
                var root = Dict(Json.DeserializeObject(raw));
                var samples = GetVal(root, "samples") as IEnumerable;
                if (samples == null) return false;

                Dictionary<string, object> last = null;
                foreach (var sObj in samples)
                {
                    var d = Dict(sObj);
                    if (d != null) last = d;
                }
                if (last == null) return false;

                var tMs = GetDouble(last, "t");
                if (!tMs.HasValue) return false;
                var sampleUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(tMs.Value);
                if ((DateTime.UtcNow - sampleUtc).TotalMinutes > 15) return false;
                if (_lastClaudeApiDataUtc != DateTime.MinValue && sampleUtc <= _lastClaudeApiDataUtc) return false;
                if (_lastGood != null)
                {
                    DateTimeOffset rDt;
                    if (!string.IsNullOrWhiteSpace(_lastGood.ClaudeSessionResetAt) &&
                        DateTimeOffset.TryParse(_lastGood.ClaudeSessionResetAt, out rDt) &&
                        sampleUtc < rDt.UtcDateTime && DateTime.UtcNow >= rDt.UtcDateTime)
                        return false;
                    if (!string.IsNullOrWhiteSpace(_lastGood.ClaudeWeeklyResetAt) &&
                        DateTimeOffset.TryParse(_lastGood.ClaudeWeeklyResetAt, out rDt) &&
                        sampleUtc < rDt.UtcDateTime && DateTime.UtcNow >= rDt.UtcDateTime)
                        return false;
                }

                var u = Dict(GetVal(last, "u"));
                if (u == null) return false;
                var fh = GetDouble(u, "fh");
                var sd = GetDouble(u, "sd");
                if (!fh.HasValue && !sd.HasValue) return false;

                if (fh.HasValue)
                    res.ClaudeSessionLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - fh.Value)));
                if (sd.HasValue)
                    res.ClaudeWeeklyLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - sd.Value)));

                // Keep last known plan name, session/weekly reset times, and banked reset credits from cache
                if (_lastGood != null)
                {
                    if (!string.IsNullOrEmpty(_lastGood.ClaudePlan)) res.ClaudePlan = _lastGood.ClaudePlan;
                    if (!string.IsNullOrWhiteSpace(_lastGood.ClaudeSessionResetAt))
                    {
                        DateTimeOffset sDt;
                        if (DateTimeOffset.TryParse(_lastGood.ClaudeSessionResetAt, out sDt) && sDt > DateTimeOffset.UtcNow.AddMinutes(-2))
                        {
                            res.ClaudeSessionResetAt = _lastGood.ClaudeSessionResetAt;
                            res.ClaudeSessionReset = FormatReset(_lastGood.ClaudeSessionResetAt);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(_lastGood.ClaudeWeeklyResetAt))
                    {
                        res.ClaudeWeeklyResetAt = _lastGood.ClaudeWeeklyResetAt;
                        res.ClaudeWeeklyReset = FormatReset(_lastGood.ClaudeWeeklyResetAt);
                    }
                    if (_lastGood.ClaudeResetCredits.HasValue)
                    {
                        res.ClaudeResetCredits = _lastGood.ClaudeResetCredits;
                        res.ClaudeResetExpiry = _lastGood.ClaudeResetExpiry;
                    }
                }
                res.ClaudeOk = true;
                return true;
            }
            catch { return false; }
        }

        static void FetchClaude(QuotaResult res)
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
                if (!File.Exists(path))
                {
                    if (TryFetchClaudeFromDesktopHistory(res)) return;
                    res.ClaudeError = "Oturum yok";
                    return;
                }

                // If Claude CLI/Desktop refreshed .credentials.json externally, clear refresh-induced 429/expired state
                DateTime credWrite = File.GetLastWriteTimeUtc(path);
                if (credWrite > _lastClaudeCredWriteUtc)
                {
                    _claudeRefreshExpired = false;
                    if (_claudeBackoffFromRefresh)
                    {
                        _claudeBackoffUntil = DateTime.MinValue;
                        _claude429Streak = 0;
                        _claudeBackoffFromRefresh = false;
                    }
                }
                _lastClaudeCredWriteUtc = credWrite;

                if (_claudeRefreshExpired)
                {
                    if (TryFetchClaudeFromDesktopHistory(res)) return;
                    res.ClaudeError = "Oturum süresi doldu (tekrar giriş)";
                    return;
                }

                // Respect Anthropic's /api/oauth/usage rate limit (~3.5m min interval),
                // but immediately refresh if a known 5-hour session reset just passed.
                bool sessionResetPassed = false;
                if (_lastGood != null && !string.IsNullOrWhiteSpace(_lastGood.ClaudeSessionResetAt))
                {
                    DateTimeOffset sDt;
                    if (DateTimeOffset.TryParse(_lastGood.ClaudeSessionResetAt, out sDt) &&
                        DateTime.UtcNow >= sDt.UtcDateTime &&
                        _lastClaudeApiDataUtc < sDt.UtcDateTime &&
                        DateTime.UtcNow >= _claudeBackoffUntil &&
                        (DateTime.UtcNow - _lastClaudePollUtc).TotalSeconds >= 30)
                        sessionResetPassed = true;
                }

                if (!sessionResetPassed && (DateTime.UtcNow - _lastClaudePollUtc).TotalSeconds < 210 && _lastGood != null &&
                    (_lastGood.ClaudeSessionLeft.HasValue || _lastGood.ClaudeWeeklyLeft.HasValue))
                {
                    if (TryFetchClaudeFromDesktopHistory(res))
                    {
                        bool needSessionReset = res.ClaudeSessionLeft.HasValue && res.ClaudeSessionLeft.Value < 100
                            && string.IsNullOrWhiteSpace(res.ClaudeSessionResetAt)
                            && DateTime.UtcNow >= _claudeBackoffUntil
                            && (DateTime.UtcNow - _lastClaudePollUtc).TotalMinutes >= 1;
                        if (!needSessionReset) return;
                    }
                    else
                    {
                        ApplyClaudeCache(res);
                        res.ClaudeOk = true;
                        return;
                    }
                }

                var root = Dict(Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)));
                var oauth = Dict(GetVal(root, "claudeAiOauth"));
                string token = GetVal(oauth, "accessToken") as string;
                if (string.IsNullOrEmpty(token))
                {
                    if (TryFetchClaudeFromDesktopHistory(res)) return;
                    res.ClaudeError = "Token eksik";
                    return;
                }

                string sub = GetVal(oauth, "subscriptionType") as string;
                if (!string.IsNullOrEmpty(sub))
                    res.ClaudePlan = "Claude " + char.ToUpper(sub[0]) + sub.Substring(1);

                // Proactive refresh if expired or expiring within 5 minutes
                var expMs = GetDouble(oauth, "expiresAt");
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (expMs.HasValue && expMs.Value - nowMs <= 300000)
                {
                    string fresh = RefreshClaudeToken(path, root, oauth);
                    if (!string.IsNullOrEmpty(fresh))
                    {
                        token = fresh;
                    }
                    else if (_claudeRefreshExpired)
                    {
                        if (TryFetchClaudeFromDesktopHistory(res)) return;
                        res.ClaudeError = "Oturum süresi doldu (tekrar giriş)";
                        return;
                    }
                    else if (DateTime.UtcNow < _claudeBackoffUntil)
                    {
                        if (TryFetchClaudeFromDesktopHistory(res)) return;
                        res.ClaudeError = FormatClaudeBackoffError();
                        return;
                    }
                }

                // If /api/oauth/usage is in 429 cooldown, try Desktop history first, then /v1/messages headers
                if (DateTime.UtcNow < _claudeBackoffUntil)
                {
                    if (TryFetchClaudeFromDesktopHistory(res)) return;
                    if (!_claudeBackoffFromRefresh && TryFetchClaudeViaMessageHeaders(token, res))
                        return;
                    res.ClaudeError = FormatClaudeBackoffError();
                    return;
                }

                string raw = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var headers = new Dictionary<string, string>
                        {
                            { "Authorization", "Bearer " + token },
                            { "anthropic-beta", "oauth-2025-04-20" },
                            { "User-Agent", ClaudeUserAgent }
                        };
                        raw = HttpRequest("https://api.anthropic.com/api/oauth/usage?cedar_ember=1&skip_spend=1", "GET", headers, null);
                        break;
                    }
                    catch (WebException wex)
                    {
                        using (var hr = wex.Response as HttpWebResponse)
                        {
                            if (hr != null && (int)hr.StatusCode == 429)
                            {
                                ApplyClaude429Backoff(hr, false);
                                if (TryFetchClaudeFromDesktopHistory(res)) return;
                                if (TryFetchClaudeViaMessageHeaders(token, res)) return;
                                res.ClaudeError = FormatClaudeBackoffError();
                                return;
                            }
                            if (attempt == 0 && hr != null && (hr.StatusCode == HttpStatusCode.Unauthorized || hr.StatusCode == HttpStatusCode.Forbidden))
                            {
                                string fresh = RefreshClaudeToken(path, root, oauth);
                                if (!string.IsNullOrEmpty(fresh)) { token = fresh; continue; }
                                if (TryFetchClaudeFromDesktopHistory(res)) return;
                                if (_claudeRefreshExpired)
                                {
                                    res.ClaudeError = "Oturum süresi doldu (tekrar giriş)";
                                    return;
                                }
                                if (DateTime.UtcNow < _claudeBackoffUntil)
                                {
                                    res.ClaudeError = FormatClaudeBackoffError();
                                    return;
                                }
                            }
                        }
                        throw;
                    }
                }
                if (string.IsNullOrEmpty(raw)) { res.ClaudeError = "Yanıt alınamadı"; return; }
                var data = Dict(Json.DeserializeObject(raw));
                _claude429Streak = 0;
                _claudeBackoffFromRefresh = false;
                _lastClaudePollUtc = DateTime.UtcNow;
                _lastClaudeApiDataUtc = _lastClaudePollUtc;

                var fh = Dict(GetVal(data, "five_hour"));
                var fhUtil = GetDouble(fh, "utilization");
                if (fhUtil.HasValue)
                {
                    res.ClaudeSessionLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - fhUtil.Value)));
                    string fhRstIso = GetVal(fh, "resets_at") as string;
                    res.ClaudeSessionReset = FormatReset(fhRstIso);
                    res.ClaudeSessionResetAt = fhRstIso ?? "";
                }

                var sd = Dict(GetVal(data, "seven_day"));
                var sdUtil = GetDouble(sd, "utilization");
                if (sdUtil.HasValue)
                {
                    res.ClaudeWeeklyLeft = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - sdUtil.Value)));
                    string rstIso = GetVal(sd, "resets_at") as string;
                    res.ClaudeWeeklyReset = FormatReset(rstIso);
                    res.ClaudeWeeklyResetAt = rstIso ?? "";
                }

                // Claude banked reset credits (cedar_ember.grants)
                var ce = Dict(GetVal(data, "cedar_ember"));
                if (ce != null)
                {
                    var grants = GetVal(ce, "grants") as IEnumerable;
                    int count = 0;
                    DateTimeOffset? earliest = null;
                    if (grants != null)
                    {
                        foreach (var gObj in grants)
                        {
                            var g = Dict(gObj);
                            if (g == null) continue;
                            string status = (GetVal(g, "status") as string ?? "available").ToLowerInvariant();
                            if (status == "consumed" || status == "used" || status == "expired") continue;
                            var rem = GetDouble(g, "resets_left") ?? GetDouble(g, "remaining");
                            if (rem.HasValue && rem.Value <= 0) continue;
                            string expStr = (GetVal(g, "ends_at") as string) ?? (GetVal(g, "expires_at") as string);
                            DateTimeOffset expDt;
                            if (!string.IsNullOrEmpty(expStr) && DateTimeOffset.TryParse(expStr, out expDt))
                            {
                                if (expDt <= DateTimeOffset.UtcNow) continue;
                                if (!earliest.HasValue || expDt < earliest.Value) earliest = expDt;
                            }
                            count += rem.HasValue ? (int)Math.Floor(rem.Value) : 1;
                        }
                    }
                    res.ClaudeResetCredits = count;
                    if (earliest.HasValue)
                        res.ClaudeResetExpiry = FormatDiff(earliest.Value.ToLocalTime() - DateTimeOffset.Now);
                }
                else
                {
                    res.ClaudeResetCredits = 0;
                }

                res.ClaudeOk = res.ClaudeSessionLeft.HasValue || res.ClaudeWeeklyLeft.HasValue;
                if (!res.ClaudeOk) res.ClaudeError = "Veri alınamadı";
            }
            catch
            {
                if (!TryFetchClaudeFromDesktopHistory(res))
                    res.ClaudeError = "Bağlantı / oturum hatası";
            }
        }

        class GeminiCred
        {
            public string AccessToken;
            public string RefreshToken;
            public DateTime? ExpiryUtc;
            public string ClientId;
            public string ClientSecret;
            public bool IsUnified;
        }

        static GeminiCred ParseGeminiBlob(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                string raw = Encoding.UTF8.GetString(bytes).Trim('\0').Trim();
                if (!raw.StartsWith("go-keyring") && !raw.StartsWith("{"))
                    raw = Encoding.Unicode.GetString(bytes).Trim('\0').Trim();
                if (raw.StartsWith("go-keyring-base64:"))
                    raw = Encoding.UTF8.GetString(Convert.FromBase64String(raw.Substring(18))).Trim();
                return ParseGeminiJson(raw);
            }
            catch { return null; }
        }

        static GeminiCred ParseGeminiJson(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith("{")) return null;
            try
            {
                var obj = Dict(Json.DeserializeObject(raw));
                if (obj == null) return null;
                var tokObj = Dict(GetVal(obj, "token")) ?? Dict(GetVal(obj, "oauth2_token")) ?? Dict(GetVal(obj, "oauth_token"));
                string access = (GetVal(tokObj, "access_token") as string) ?? (GetVal(tokObj, "accessToken") as string)
                    ?? (GetVal(obj, "access_token") as string) ?? (GetVal(obj, "accessToken") as string);
                string refresh = (GetVal(tokObj, "refresh_token") as string) ?? (GetVal(tokObj, "refreshToken") as string)
                    ?? (GetVal(obj, "refresh_token") as string) ?? (GetVal(obj, "refreshToken") as string);
                if (string.IsNullOrEmpty(access) && string.IsNullOrEmpty(refresh)) return null;

                DateTime? expiryUtc = null;
                string expStr = (GetVal(tokObj, "expiry") as string) ?? (GetVal(obj, "expiry") as string)
                    ?? (GetVal(tokObj, "expires_at") as string) ?? (GetVal(obj, "expires_at") as string);
                DateTimeOffset expDt;
                if (!string.IsNullOrEmpty(expStr) && DateTimeOffset.TryParse(expStr, out expDt))
                {
                    expiryUtc = expDt.UtcDateTime;
                }
                else
                {
                    var expMs = GetDouble(tokObj, "expiry_date") ?? GetDouble(obj, "expiry_date") ?? GetDouble(obj, "expiresAt");
                    if (expMs.HasValue && expMs.Value > 1000000000000.0)
                        expiryUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(expMs.Value);
                }

                bool isUnified = false;
                object uniObj = GetVal(obj, "unified");
                if (uniObj is bool) isUnified = (bool)uniObj;

                return new GeminiCred
                {
                    AccessToken = access,
                    RefreshToken = refresh,
                    ExpiryUtc = expiryUtc,
                    ClientId = (GetVal(tokObj, "client_id") as string) ?? (GetVal(tokObj, "clientId") as string)
                        ?? (GetVal(obj, "client_id") as string) ?? (GetVal(obj, "clientId") as string),
                    ClientSecret = (GetVal(tokObj, "client_secret") as string) ?? (GetVal(tokObj, "clientSecret") as string)
                        ?? (GetVal(obj, "client_secret") as string) ?? (GetVal(obj, "clientSecret") as string),
                    IsUnified = isUnified
                };
            }
            catch { return null; }
        }

        static List<GeminiCred> LoadGeminiCredentials()
        {
            var creds = new List<GeminiCred>();
            var seen = new HashSet<string>();
            Action<GeminiCred> add = c =>
            {
                if (c == null) return;
                string key = (c.RefreshToken ?? "") + "|" + (c.AccessToken ?? "");
                if (seen.Add(key)) creds.Add(c);
            };

            // 1. Known Windows Credential Manager targets (Antigravity Desktop + agy CLI unified)
            foreach (string target in new[] { "gemini:antigravity", "gemini:antigravity-unified", "antigravity-oauth-token-unified", "antigravity-oauth-token" })
                add(ParseGeminiBlob(WinCred.Read(target)));

            // 2. Enumerate any other Antigravity/Gemini OAuth credentials (e.g. go-keyring service:user targets)
            foreach (byte[] blob in WinCred.ReadAllMatching(t =>
            {
                string low = t.ToLowerInvariant();
                if (!low.Contains("antigravity") && !low.Contains("gemini")) return false;
                if (low.Contains("remote-control") || low.Contains("mesh-client") || low.Contains("csrf") || low.Contains("browser-profile")) return false;
                return true;
            }))
            {
                add(ParseGeminiBlob(blob));
            }

            // 3. File fallbacks (~/.gemini/oauth_creds.json, antigravity/oauth_creds.json)
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string rel in new[]
            {
                Path.Combine(".gemini", "oauth_creds.json"),
                Path.Combine(".gemini", "antigravity", "oauth_creds.json"),
                Path.Combine(".gemini", "antigravity-cli", "oauth_creds.json")
            })
            {
                try
                {
                    string p = Path.Combine(home, rel);
                    if (File.Exists(p)) add(ParseGeminiJson(File.ReadAllText(p, Encoding.UTF8)));
                }
                catch { }
            }

            return creds;
        }

        public static bool HasGeminiCredentials()
        {
            return LastGeminiOk || LoadGeminiCredentials().Count > 0;
        }

        static void ParseQuotaSummaryGroups(IEnumerable groups, QuotaResult res)
        {
            if (groups == null) return;
            foreach (var g in groups)
            {
                var buckets = GetVal(Dict(g), "buckets") as IEnumerable;
                if (buckets == null) continue;
                foreach (var bObj in buckets)
                {
                    var b = Dict(bObj);
                    string bid = GetVal(b, "bucketId") as string;
                    var rem = GetDouble(b, "remainingFraction");
                    if (!rem.HasValue) continue;
                    int pct = Math.Max(0, Math.Min(100, (int)Math.Round(rem.Value * 100.0)));
                    string rst = FormatReset(GetVal(b, "resetTime") as string);
                    if (bid == "gemini-5h") { res.GeminiSessionLeft = pct; res.GeminiSessionReset = rst; }
                    else if (bid == "gemini-weekly") { res.GeminiWeeklyLeft = pct; res.GeminiWeeklyReset = rst; res.GeminiWeeklyResetAt = (GetVal(b, "resetTime") as string) ?? ""; }
                    else if (bid == "3p-5h") { res.AgSessionLeft = pct; res.AgSessionReset = rst; }
                    else if (bid == "3p-weekly") { res.AgWeeklyLeft = pct; res.AgWeeklyReset = rst; }
                }
            }
        }

        static string FindAgyExe()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetLink = Path.Combine(localApp, "Microsoft", "WinGet", "Links", "agy.exe");
            if (File.Exists(wingetLink)) return wingetLink;
            string wgPkgs = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wgPkgs))
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(wgPkgs, "Google.AntigravityCLI*"))
                    {
                        string p = Path.Combine(dir, "agy.exe");
                        if (File.Exists(p)) return p;
                    }
                }
                catch { }
            }
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string p = Path.Combine(dir.Trim(), "agy.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        static bool TryFetchGeminiViaAgy(QuotaResult res)
        {
            try
            {
                // Never spawn agy during fullscreen games / presentation / Focus Assist.
                if (WinCred.ShouldSuppressPopups() || (DateTime.UtcNow - _lastAgyRun).TotalMinutes < 3)
                {
                    if (_lastGood != null && (_lastGood.GeminiSessionLeft.HasValue || _lastGood.GeminiWeeklyLeft.HasValue))
                    {
                        ApplyGeminiCache(res);
                        res.GeminiOk = true;
                        return true;
                    }
                    return false;
                }
                string agy = FindAgyExe();
                if (string.IsNullOrEmpty(agy)) return false;
                var psi = new ProcessStartInfo
                {
                    FileName = agy,
                    Arguments = "usage",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                // Critical: prevents agy.exe from spawning a detached --bg-updater child process that flashes a CMD window!
                psi.EnvironmentVariables["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
                using (var proc = Process.Start(psi))
                {
                    var stdout = new StringBuilder();
                    proc.OutputDataReceived += (s, ev) => { if (ev.Data != null) stdout.AppendLine(ev.Data); };
                    proc.ErrorDataReceived += (s, ev) => { };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    bool exited = proc.WaitForExit(10000);
                    _lastAgyRun = DateTime.UtcNow;
                    if (!exited) { try { proc.Kill(); } catch { } return false; }
                    proc.WaitForExit();
                    string outText = stdout.ToString();
                    if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(outText)) return false;
                    foreach (string line in outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pctMatch = Regex.Match(line, @"(\d{1,3})\s*%");
                        if (!pctMatch.Success) continue;
                        int pct;
                        if (!int.TryParse(pctMatch.Groups[1].Value, out pct)) continue;
                        pct = Math.Max(0, Math.Min(100, pct));

                        string rst = "—";
                        var dtMatch = Regex.Match(line, @"\d{4}-\d{2}-\d{2}(?:T\d{2}:\d{2}:\d{2}Z|\s+\d{2}:\d{2}\s*[+-]\d{2}(?::?\d{2})?)");
                        if (dtMatch.Success) rst = FormatReset(dtMatch.Value);

                        bool isGemini = line.IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool isClaude = line.IndexOf("Claude", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool is5h = line.IndexOf("Five Hour", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool is7d = line.IndexOf("Weekly", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (isGemini)
                        {
                            if (is5h) { res.GeminiSessionLeft = pct; res.GeminiSessionReset = rst; }
                            else if (is7d) { res.GeminiWeeklyLeft = pct; res.GeminiWeeklyReset = rst; if (dtMatch.Success) res.GeminiWeeklyResetAt = dtMatch.Value; }
                        }
                        else if (isClaude)
                        {
                            if (is5h) { res.AgSessionLeft = pct; res.AgSessionReset = rst; }
                            else if (is7d) { res.AgWeeklyLeft = pct; res.AgWeeklyReset = rst; }
                        }
                    }
                    res.GeminiOk = res.GeminiSessionLeft.HasValue || res.GeminiWeeklyLeft.HasValue;
                    if (res.GeminiOk) LastGeminiOk = true;
                    return res.GeminiOk;
                }
            }
            catch { return false; }
        }

        static bool TryFetchGeminiWithCred(GeminiCred cred, QuotaResult res)
        {
            string token = cred.AccessToken;
            string refreshTok = cred.RefreshToken;

            // Use cached refreshed token only if refresh token matches this credential
            if (!string.IsNullOrEmpty(refreshTok) && _cachedGeminiRefreshKey == refreshTok && !string.IsNullOrEmpty(_cachedGeminiToken) && DateTime.UtcNow < _cachedGeminiExpiry)
            {
                token = _cachedGeminiToken;
            }
            else if (cred.ExpiryUtc.HasValue && cred.ExpiryUtc.Value <= DateTime.UtcNow.AddMinutes(1))
            {
                string fresh = RefreshGoogleToken(refreshTok, cred.ClientId, cred.ClientSecret);
                if (!string.IsNullOrEmpty(fresh))
                {
                    _cachedGeminiRefreshKey = refreshTok;
                    token = fresh;
                }
            }

            if (string.IsNullOrEmpty(token))
            {
                token = RefreshGoogleToken(refreshTok, cred.ClientId, cred.ClientSecret);
                if (!string.IsNullOrEmpty(token)) _cachedGeminiRefreshKey = refreshTok;
                if (string.IsNullOrEmpty(token)) return false;
            }

            string[] baseHosts = new[] { "https://daily-cloudcode-pa.googleapis.com", "https://cloudcode-pa.googleapis.com" };
            string baseHost = baseHosts[0];
            Dictionary<string, string> headers = null;
            string loadRaw = null;
            foreach (string host in baseHosts)
            {
                baseHost = host;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    headers = new Dictionary<string, string>
                    {
                        { "Authorization", "Bearer " + token },
                        { "Content-Type", "application/json" },
                        { "User-Agent", "antigravity/acp/2.0.0" }
                    };
                    try
                    {
                        loadRaw = HttpRequest(
                            baseHost + "/v1internal:loadCodeAssist",
                            "POST",
                            headers,
                            "{\"metadata\":{\"ideType\":\"ANTIGRAVITY\",\"platform\":\"WINDOWS_AMD64\",\"pluginType\":\"GEMINI\"}}"
                        );
                        break;
                    }
                    catch (WebException wex)
                    {
                        using (var hr = wex.Response as HttpWebResponse)
                        {
                            if (attempt == 0 && hr != null && (hr.StatusCode == HttpStatusCode.Unauthorized || hr.StatusCode == HttpStatusCode.Forbidden))
                            {
                                _cachedGeminiToken = null;
                                _cachedGeminiExpiry = DateTime.MinValue;
                                string fresh = RefreshGoogleToken(refreshTok, cred.ClientId, cred.ClientSecret);
                                if (!string.IsNullOrEmpty(fresh))
                                {
                                    _cachedGeminiRefreshKey = refreshTok;
                                    token = fresh;
                                    continue;
                                }
                            }
                        }
                        break;
                    }
                    catch { break; }
                }
                if (!string.IsNullOrEmpty(loadRaw)) break;
            }
            if (!string.IsNullOrEmpty(loadRaw))
            {
                var load = Dict(Json.DeserializeObject(loadRaw));
                string proj = GetVal(load, "cloudaicompanionProject") as string;
                var paid = Dict(GetVal(load, "paidTier"));
                string tierName = GetVal(paid, "name") as string;
                if (!string.IsNullOrEmpty(tierName))
                    res.GeminiPlan = tierName.Replace("Google AI ", "Gemini ");

                string reqBody = string.IsNullOrEmpty(proj) ? "{}" : "{\"project\":\"" + proj + "\"}";

                // 1. Quota summary (buckets: gemini-5h, 3p-weekly, etc.)
                try
                {
                    string sumRaw = HttpRequest(baseHost + "/v1internal:retrieveUserQuotaSummary", "POST", headers, reqBody);
                    var sum = Dict(Json.DeserializeObject(sumRaw));
                    ParseQuotaSummaryGroups(GetVal(sum, "groups") as IEnumerable, res);
                }
                catch { }

                // 2. Live model-level Gemini quota from retrieveUserQuota
                if (!res.GeminiSessionLeft.HasValue)
                {
                    try
                    {
                        string qRaw = HttpRequest(baseHost + "/v1internal:retrieveUserQuota", "POST", headers, reqBody);
                        var qRoot = Dict(Json.DeserializeObject(qRaw));
                        var buckets = GetVal(qRoot, "buckets") as IEnumerable;
                        if (buckets != null)
                        {
                            double? minRem = null;
                            string minReset = null;
                            foreach (var bObj in buckets)
                            {
                                var b = Dict(bObj);
                                string mid = (GetVal(b, "modelId") as string ?? "").ToLowerInvariant();
                                if (!mid.Contains("gemini")) continue;
                                var rem = GetDouble(b, "remainingFraction");
                                if (!rem.HasValue) continue;
                                if (!minRem.HasValue || rem.Value < minRem.Value)
                                {
                                    minRem = rem.Value;
                                    minReset = GetVal(b, "resetTime") as string;
                                }
                            }
                            if (minRem.HasValue)
                            {
                                res.GeminiSessionLeft = Math.Max(0, Math.Min(100, (int)Math.Round(minRem.Value * 100.0)));
                                res.GeminiSessionReset = FormatReset(minReset);
                            }
                        }
                    }
                    catch { }
                }

                res.GeminiOk = res.GeminiSessionLeft.HasValue || res.GeminiWeeklyLeft.HasValue || res.AgSessionLeft.HasValue || res.AgWeeklyLeft.HasValue;
                if (res.GeminiOk) { LastGeminiOk = true; return true; }
            }

            return false;
        }

        static void FetchGemini(QuotaResult res)
        {
            try
            {
                var creds = LoadGeminiCredentials();
                foreach (var cred in creds)
                {
                    if (TryFetchGeminiWithCred(cred, res)) return;
                }
                // Silent agy fallback (AGY_CLI_DISABLE_AUTO_UPDATE=1 prevents --bg-updater CMD flash)
                if (TryFetchGeminiViaAgy(res)) return;
                res.GeminiError = creds.Count == 0 ? "Antigravity oturumu yok" : "Antigravity oturumu yenilenmeli";
            }
            catch
            {
                if (!TryFetchGeminiViaAgy(res))
                    res.GeminiError = "Antigravity oturumu yenilenmeli";
            }
        }
    }

    class NotificationEntry
    {
        public string Time { get; set; }
        public string Title { get; set; }
        public string Message { get; set; }
        public string Kind { get; set; }
        public bool Read { get; set; }
    }

    static class NotificationLog
    {
        const int MaxEntries = 50;
        static readonly object _sync = new object();
        static readonly JavaScriptSerializer _ser = new JavaScriptSerializer();
        static List<NotificationEntry> _items;

        static string FilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIQuota");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "notifications.json");
            }
        }

        static void EnsureLoaded()
        {
            if (_items != null) return;
            _items = new List<NotificationEntry>();
            try
            {
                if (!File.Exists(FilePath)) return;
                string json = File.ReadAllText(FilePath, Encoding.UTF8);
                var list = _ser.Deserialize<List<NotificationEntry>>(json);
                if (list != null) _items = list;
            }
            catch { }
        }

        static void SaveLocked()
        {
            try
            {
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, _ser.Serialize(_items), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch { }
        }

        public static void Add(string title, string message, string kind)
        {
            lock (_sync)
            {
                EnsureLoaded();
                _items.Insert(0, new NotificationEntry
                {
                    Time = DateTime.Now.ToString("dd.MM HH:mm"),
                    Title = title ?? "",
                    Message = message ?? "",
                    Kind = string.IsNullOrEmpty(kind) ? "info" : kind,
                    Read = false
                });
                if (_items.Count > MaxEntries)
                    _items.RemoveRange(MaxEntries, _items.Count - MaxEntries);
                SaveLocked();
            }
        }

        public static int UnreadCount()
        {
            lock (_sync)
            {
                EnsureLoaded();
                int c = 0;
                foreach (var n in _items) if (!n.Read) c++;
                return c;
            }
        }

        public static List<NotificationEntry> GetAll()
        {
            lock (_sync)
            {
                EnsureLoaded();
                var copy = new List<NotificationEntry>(_items.Count);
                foreach (var n in _items)
                {
                    copy.Add(new NotificationEntry
                    {
                        Time = n.Time,
                        Title = n.Title,
                        Message = n.Message,
                        Kind = n.Kind,
                        Read = n.Read
                    });
                }
                return copy;
            }
        }

        public static void MarkAllRead()
        {
            lock (_sync)
            {
                EnsureLoaded();
                bool changed = false;
                foreach (var n in _items)
                {
                    if (!n.Read) { n.Read = true; changed = true; }
                }
                if (changed) SaveLocked();
            }
        }

        public static void Clear()
        {
            lock (_sync)
            {
                EnsureLoaded();
                _items.Clear();
                SaveLocked();
            }
        }
    }

    class ToastPopupForm : Form
    {
        const int DurationMs = 12000;
        const int TickMs = 100;
        string _title = "";
        string _message = "";
        string _kind = "info";
        int _elapsedMs;
        bool _hover;
        Rectangle _closeRect;
        System.Windows.Forms.Timer _timer;
        Action _onOpenHistory;
        readonly Queue<Tuple<string, string, string>> _queue = new Queue<Tuple<string, string, string>>();
        bool _showing;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // NOACTIVATE | TOOLWINDOW | TOPMOST
                return cp;
            }
        }

        public ToastPopupForm(Action onOpenHistory)
        {
            _onOpenHistory = onOpenHistory;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(24, 28, 39);
            Size = new Size(340, 88);
            DoubleBuffered = true;

            _timer = new System.Windows.Forms.Timer { Interval = TickMs };
            _timer.Tick += (s, e) =>
            {
                if (_hover) return;
                _elapsedMs += TickMs;
                if (_elapsedMs >= DurationMs)
                {
                    _timer.Stop();
                    _showing = false;
                    Hide();
                    ShowNextFromQueue();
                }
                else
                {
                    Invalidate(new Rectangle(0, Height - 4, Width, 4));
                }
            };

            MouseEnter += (s, e) => { _hover = true; };
            MouseLeave += (s, e) =>
            {
                _hover = false;
                if (DurationMs - _elapsedMs < 4000) _elapsedMs = DurationMs - 4000;
            };
            MouseMove += (s, e) =>
            {
                _hover = true;
                Cursor = Cursors.Hand;
            };
            MouseClick += (s, e) =>
            {
                _timer.Stop();
                _showing = false;
                Hide();
                if (!_closeRect.Contains(e.Location) && _onOpenHistory != null)
                    _onOpenHistory();
                else
                    ShowNextFromQueue();
            };
        }

        public void ShowToast(string title, string message, string kind)
        {
            if (_showing)
            {
                if (_queue.Count < 20)
                    _queue.Enqueue(Tuple.Create(title ?? "", message ?? "", string.IsNullOrEmpty(kind) ? "info" : kind));
                return;
            }
            DisplayToast(title ?? "", message ?? "", string.IsNullOrEmpty(kind) ? "info" : kind);
        }

        void ShowNextFromQueue()
        {
            if (_queue.Count > 0 && !IsDisposed)
            {
                var next = _queue.Dequeue();
                DisplayToast(next.Item1, next.Item2, next.Item3);
            }
        }

        void DisplayToast(string title, string message, string kind)
        {
            _showing = true;
            _title = title;
            _message = message;
            _kind = kind;
            _elapsedMs = 0;
            _hover = false;

            using (var g = CreateGraphics())
            using (var fMsg = new Font("Segoe UI", 8.8f))
            {
                var sz = g.MeasureString(_message, fMsg, 296);
                int h = Math.Max(78, Math.Min(150, 44 + (int)Math.Ceiling(sz.Height) + 12));
                Size = new Size(340, h);
            }

            var wa = ProviderPrefs.GetTargetScreen().WorkingArea;
            Location = new Point(wa.Right - Width - 14, wa.Bottom - Height - 14);
            _closeRect = new Rectangle(Width - 28, 6, 22, 22);

            if (!Visible) Show();
            WinCred.SetWindowPos(Handle, WinCred.HWND_TOPMOST, 0, 0, 0, 0,
                WinCred.SWP_NOMOVE | WinCred.SWP_NOSIZE | WinCred.SWP_NOACTIVATE);
            Invalidate();
            _timer.Stop();
            _timer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Color accent = _kind == "warn" ? Color.FromArgb(245, 158, 11) : Color.FromArgb(56, 189, 248);

            using (var pen = new Pen(Color.FromArgb(54, 62, 82), 1))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            using (var bBar = new SolidBrush(accent))
                g.FillRectangle(bBar, 0, 0, 4, Height);

            using (var fTitle = new Font("Segoe UI Semibold", 9.3f))
            using (var fMsg = new Font("Segoe UI", 8.8f))
            using (var fClose = new Font("Segoe UI", 9f))
            using (var bTitle = new SolidBrush(Color.White))
            using (var bMsg = new SolidBrush(Color.FromArgb(203, 213, 225)))
            using (var bDim = new SolidBrush(Color.FromArgb(148, 163, 184)))
            {
                g.DrawString(_title, fTitle, bTitle, new RectangleF(14, 10, Width - 48, 22));
                g.DrawString("✕", fClose, bDim, _closeRect.X + 4, _closeRect.Y + 2);
                g.DrawString(_message, fMsg, bMsg, new RectangleF(14, 34, Width - 28, Height - 44));
            }

            // Progress bar along the bottom edge
            float frac = Math.Max(0f, 1f - (float)_elapsedMs / DurationMs);
            int pw = (int)Math.Round((Width - 4) * frac);
            using (var bTrack = new SolidBrush(Color.FromArgb(36, 42, 58)))
                g.FillRectangle(bTrack, 4, Height - 3, Width - 4, 3);
            using (var bProg = new SolidBrush(accent))
                g.FillRectangle(bProg, 4, Height - 3, pw, 3);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _timer != null) { _timer.Stop(); _timer.Dispose(); }
            base.Dispose(disposing);
        }
    }

    class HistoryForm : Form
    {
        Panel _listPanel;
        Action _onChanged;
        Font _fTitle = new Font("Segoe UI Semibold", 9f);
        Font _fTime = new Font("Segoe UI", 7.8f);
        Font _fMsg = new Font("Segoe UI", 8.5f);
        Icon _icon;

        public HistoryForm(Action onChanged)
        {
            _onChanged = onChanged;
            try { _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = _icon; } catch { }
            Text = "AI Quota — Bildirim Geçmişi";
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(420, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 23, 31);
            ForeColor = Color.FromArgb(241, 245, 249);
            TopMost = true;

            var lblTitle = new Label
            {
                Text = "Bildirim Geçmişi",
                Font = new Font("Segoe UI Semibold", 11f),
                ForeColor = Color.White,
                Location = new Point(16, 12),
                AutoSize = true
            };
            Controls.Add(lblTitle);

            _listPanel = new Panel
            {
                Location = new Point(16, 44),
                Size = new Size(388, 342),
                AutoScroll = true,
                BackColor = Color.FromArgb(20, 23, 31)
            };
            Controls.Add(_listPanel);

            var btnClear = new Button
            {
                Text = "Geçmişi Temizle",
                Location = new Point(16, 396),
                Size = new Size(136, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 54, 72),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnClear.FlatAppearance.BorderSize = 0;
            btnClear.Click += (s, e) =>
            {
                NotificationLog.Clear();
                ReloadList();
                if (_onChanged != null) _onChanged();
            };

            var btnClose = new Button
            {
                Text = "Kapat",
                Location = new Point(312, 396),
                Size = new Size(92, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.Click += (s, e) => Close();

            Controls.Add(btnClear);
            Controls.Add(btnClose);

            NotificationLog.MarkAllRead();
            ReloadList();
            if (_onChanged != null) _onChanged();
        }

        public void ReloadList()
        {
            _listPanel.SuspendLayout();
            while (_listPanel.Controls.Count > 0)
            {
                var c = _listPanel.Controls[0];
                _listPanel.Controls.RemoveAt(0);
                c.Dispose();
            }
            var items = NotificationLog.GetAll();
            if (items.Count == 0)
            {
                _listPanel.Controls.Add(new Label
                {
                    Text = "Henüz kayıtlı bildirim yok.",
                    ForeColor = Color.FromArgb(148, 163, 184),
                    Location = new Point(4, 10),
                    AutoSize = true
                });
                _listPanel.ResumeLayout();
                return;
            }

            int y = 0;
            int cardW = 368;
            foreach (var n in items)
            {
                Color accent = n.Kind == "warn" ? Color.FromArgb(245, 158, 11) : Color.FromArgb(56, 189, 248);
                int msgH = 34;
                using (var g = CreateGraphics())
                {
                    var sz = g.MeasureString(n.Message ?? "", _fMsg, cardW - 24);
                    msgH = Math.Max(20, (int)Math.Ceiling(sz.Height) + 4);
                }
                int cardH = 30 + msgH + 8;

                var card = new Panel
                {
                    Location = new Point(0, y),
                    Size = new Size(cardW, cardH),
                    BackColor = Color.FromArgb(27, 31, 43)
                };
                var bar = new Panel
                {
                    Location = new Point(0, 0),
                    Size = new Size(3, cardH),
                    BackColor = accent
                };
                var lblT = new Label
                {
                    Text = n.Title ?? "",
                    Font = _fTitle,
                    ForeColor = Color.White,
                    Location = new Point(12, 7),
                    Size = new Size(cardW - 102, 18)
                };
                var lblTime = new Label
                {
                    Text = n.Time ?? "",
                    Font = _fTime,
                    ForeColor = Color.FromArgb(148, 163, 184),
                    Location = new Point(cardW - 86, 8),
                    Size = new Size(76, 16),
                    TextAlign = ContentAlignment.TopRight
                };
                var lblM = new Label
                {
                    Text = n.Message ?? "",
                    Font = _fMsg,
                    ForeColor = Color.FromArgb(203, 213, 225),
                    Location = new Point(12, 28),
                    Size = new Size(cardW - 22, msgH)
                };
                card.Controls.Add(bar);
                card.Controls.Add(lblT);
                card.Controls.Add(lblTime);
                card.Controls.Add(lblM);
                _listPanel.Controls.Add(card);
                y += cardH + 7;
            }
            _listPanel.ResumeLayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_fTitle != null) { _fTitle.Dispose(); _fTitle = null; }
                if (_fTime != null) { _fTime.Dispose(); _fTime = null; }
                if (_fMsg != null) { _fMsg.Dispose(); _fMsg = null; }
                if (_icon != null) { _icon.Dispose(); _icon = null; }
            }
            base.Dispose(disposing);
        }
    }

    class PopupForm : Form
    {
        QuotaResult _data = new QuotaResult();
        bool _loading = true;
        bool _agExpanded = false;
        Action _onRefresh;
        Action _onOpenSetup;
        Action _onOpenHistory;
        Rectangle _refreshRect;
        Rectangle _setupRect;
        Rectangle _historyRect;
        Rectangle _agToggleRect;
        public DateTime LastDeactivatedUtc = DateTime.MinValue;
        const int BaseW = 328;
        int _baseH = 382;

        static float PopupScale()
        {
            return Math.Max(1.0f, Math.Min(1.6f, ProviderPrefs.PillFontSize / 10.0f));
        }

        public PopupForm(Action onRefresh, Action onOpenSetup, Action onOpenHistory)
        {
            _onRefresh = onRefresh;
            _onOpenSetup = onOpenSetup;
            _onOpenHistory = onOpenHistory;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            float sc = PopupScale();
            Size = new Size((int)Math.Round(BaseW * sc), (int)Math.Round(_baseH * sc));
            BackColor = Color.FromArgb(20, 23, 31);
            DoubleBuffered = true;

            Deactivate += (s, e) => { LastDeactivatedUtc = DateTime.UtcNow; Hide(); };
            MouseClick += (s, e) =>
            {
                float s2 = PopupScale();
                var pt = new Point((int)(e.X / s2), (int)(e.Y / s2));
                if (_refreshRect.Contains(pt) && _onRefresh != null)
                {
                    _onRefresh();
                }
                else if (_setupRect.Contains(pt) && _onOpenSetup != null)
                {
                    Hide();
                    _onOpenSetup();
                }
                else if (_historyRect.Contains(pt) && _onOpenHistory != null)
                {
                    Hide();
                    _onOpenHistory();
                }
                else if (_agToggleRect.Contains(pt))
                {
                    _agExpanded = !_agExpanded;
                    UpdateHeightAndReposition();
                    Invalidate();
                }
            };
            MouseMove += (s, e) =>
            {
                float s2 = PopupScale();
                var pt = new Point((int)(e.X / s2), (int)(e.Y / s2));
                Cursor = (_refreshRect.Contains(pt) || _setupRect.Contains(pt) || _historyRect.Contains(pt) || _agToggleRect.Contains(pt))
                    ? Cursors.Hand : Cursors.Default;
            };
        }

        public void UpdateHeightAndReposition()
        {
            int cardsH = 0;
            int count = 0;
            if (ProviderPrefs.EnableClaude) { cardsH += 120; count++; }
            if (ProviderPrefs.EnableGemini) { cardsH += (_agExpanded ? 168 : 98); count++; }
            if (ProviderPrefs.EnableCodex)  { cardsH += 120; count++; }
            if (count == 0) cardsH = 60;
            else cardsH += (count - 1) * 8;
            _baseH = 40 + cardsH + 30;
            float sc = PopupScale();
            int targetW = (int)Math.Round(BaseW * sc);
            int targetH = (int)Math.Round(_baseH * sc);
            if (Width != targetW || Height != targetH)
            {
                Size = new Size(targetW, targetH);
                if (Visible)
                {
                    var wa = ProviderPrefs.GetTargetScreen().WorkingArea;
                    int x = Math.Max(wa.Left + 8, Math.Min(Left, wa.Right - Width - 8));
                    Location = new Point(x, wa.Bottom - Height - 10);
                }
                else
                {
                    PositionBottomRight();
                }
            }
            Invalidate();
        }

        public void SetData(QuotaResult data, bool loading)
        {
            if (data != null) _data = data;
            _loading = loading;
            Invalidate();
        }

        public void PositionBottomRight()
        {
            var wa = ProviderPrefs.GetTargetScreen().WorkingArea;
            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
        }

        public void PositionAbovePoint(int anchorX)
        {
            var wa = ProviderPrefs.GetTargetScreen().WorkingArea;
            int x = Math.Max(wa.Left + 8, Math.Min(anchorX, wa.Right - Width - 8));
            Location = new Point(x, wa.Bottom - Height - 10);
        }

        static Color BarColor(int pct, Color defaultColor)
        {
            if (pct < 20) return Color.FromArgb(239, 68, 68);
            if (pct < 50) return Color.FromArgb(245, 158, 11);
            return defaultColor;
        }

        static void FillRounded(Graphics g, Brush brush, Rectangle r, int radius)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            using (var path = new GraphicsPath())
            {
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
        }

        static void DrawRounded(Graphics g, Pen pen, Rectangle r, int radius)
        {
            int d = radius * 2;
            using (var path = new GraphicsPath())
            {
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.DrawPath(pen, path);
            }
        }

        static string WithClock(string countdown, string resetAt)
        {
            if (string.IsNullOrWhiteSpace(countdown) || countdown == "—" || string.IsNullOrWhiteSpace(resetAt))
                return countdown;
            DateTimeOffset dt;
            if (!DateTimeOffset.TryParse(resetAt, out dt)) return countdown;
            var local = dt.ToLocalTime();
            var diff = local - DateTimeOffset.Now;
            if (diff.TotalSeconds <= 0) return countdown;
            return countdown + " · " + (diff.TotalHours < 24 ? local.ToString("HH:mm") : local.ToString("dd.MM"));
        }

        static string ComputePace(int? leftPct, string resetAt, out Color color)
        {
            color = Color.FromArgb(148, 163, 184);
            if (!leftPct.HasValue || string.IsNullOrWhiteSpace(resetAt)) return null;
            DateTimeOffset dt;
            if (!DateTimeOffset.TryParse(resetAt, out dt)) return null;
            double hoursLeft = (dt.ToUniversalTime() - DateTimeOffset.UtcNow).TotalHours;
            if (hoursLeft <= 0 || hoursLeft > 170) return null;
            double expectedLeft = (hoursLeft / 168.0) * 100.0;
            int delta = (int)Math.Round(leftPct.Value - expectedLeft);
            if (delta >= 6) { color = Color.FromArgb(34, 197, 94); return "+" + delta + "% rahat"; }
            if (delta <= -6) { color = Color.FromArgb(245, 158, 11); return delta + "% hızlı"; }
            return "dengeli";
        }

        void DrawRow(Graphics g, int x, int y, int w, string label, int? pct, string reset, Color defColor)
        {
            DrawRow(g, x, y, w, label, pct, reset, defColor, null, Color.Empty);
        }

        void DrawRow(Graphics g, int x, int y, int w, string label, int? pct, string reset, Color defColor, string paceText, Color paceColor)
        {
            using (var fLabel = new Font("Segoe UI", 8.5f))
            using (var fPace = new Font("Segoe UI", 7.3f))
            using (var fVal = new Font("Segoe UI Semibold", 8.5f))
            using (var bMuted = new SolidBrush(Color.FromArgb(203, 213, 225)))
            using (var bVal = new SolidBrush(Color.FromArgb(248, 250, 252)))
            using (var bTrack = new SolidBrush(Color.FromArgb(42, 48, 64)))
            {
                g.DrawString(label, fLabel, bMuted, x, y);
                if (!string.IsNullOrEmpty(paceText))
                {
                    var lsz = g.MeasureString(label, fLabel);
                    using (var bPace = new SolidBrush(paceColor))
                        g.DrawString(paceText, fPace, bPace, x + lsz.Width + 2, y + 1.5f);
                }
                string valStr = pct.HasValue ? ("%" + pct.Value + "  ·  " + reset) : "—";
                var sz = g.MeasureString(valStr, fVal);
                g.DrawString(valStr, fVal, bVal, x + w - sz.Width, y);

                var track = new Rectangle(x, y + 18, w, 6);
                FillRounded(g, bTrack, track, 3);
                if (pct.HasValue)
                {
                    int fw = Math.Max(4, (int)Math.Round(w * (pct.Value / 100.0)));
                    using (var bFill = new SolidBrush(BarColor(pct.Value, defColor)))
                        FillRounded(g, bFill, new Rectangle(x, y + 18, fw, 6), 3);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float sc = PopupScale();
            g.ScaleTransform(sc, sc);
            int w = BaseW;
            int h = _baseH;

            // Outer border
            using (var pen = new Pen(Color.FromArgb(46, 52, 68), 1))
                g.DrawRectangle(pen, 0, 0, w - 1, h - 1);

            // Header
            using (var bDot = new SolidBrush(Color.FromArgb(56, 189, 248)))
                g.FillEllipse(bDot, 14, 15, 8, 8);
            using (var fHead = new Font("Segoe UI Semibold", 10f))
            using (var bWhite = new SolidBrush(Color.FromArgb(241, 245, 249)))
                g.DrawString("AI Quota", fHead, bWhite, 28, 10);

            // History, Settings & Refresh buttons
            _historyRect = new Rectangle(w - 168, 9, 25, 22);
            _setupRect = new Rectangle(w - 138, 9, 60, 22);
            _refreshRect = new Rectangle(w - 72, 9, 58, 22);
            using (var bBtn = new SolidBrush(Color.FromArgb(30, 35, 48)))
            using (var fBtn = new Font("Segoe UI", 8f))
            using (var fBell = new Font("Segoe UI Symbol", 8.2f))
            using (var bTxt = new SolidBrush(Color.FromArgb(148, 163, 184)))
            {
                FillRounded(g, bBtn, _historyRect, 5);
                g.DrawString("🔔", fBell, bTxt, _historyRect.X + 4, _historyRect.Y + 3);
                if (NotificationLog.UnreadCount() > 0)
                {
                    using (var bUnread = new SolidBrush(Color.FromArgb(239, 68, 68)))
                        g.FillEllipse(bUnread, _historyRect.Right - 7, _historyRect.Y + 1, 6, 6);
                }
                FillRounded(g, bBtn, _setupRect, 5);
                g.DrawString("⚙ Ayarlar", fBtn, bTxt, _setupRect.X + 6, _setupRect.Y + 3);
                FillRounded(g, bBtn, _refreshRect, 5);
                g.DrawString(_loading ? "..." : "↻ Yenile", fBtn, bTxt, _refreshRect.X + 7, _refreshRect.Y + 3);
            }

            int curY = 40;
            _agToggleRect = Rectangle.Empty;

            if (ProviderPrefs.EnabledCount() == 0)
            {
                using (var fEmpty = new Font("Segoe UI", 9f))
                using (var bDim = new SolidBrush(Color.FromArgb(148, 163, 184)))
                    g.DrawString("Sağlayıcı seçilmedi — 'Ayarlar'dan seçin.", fEmpty, bDim, 14, curY + 14);
            }

            // Card 1: Claude
            if (ProviderPrefs.EnableClaude)
            {
                var claudeRect = new Rectangle(12, curY, w - 24, 120);
                using (var bBg = new SolidBrush(Color.FromArgb(27, 31, 43)))
                using (var pBd = new Pen(Color.FromArgb(40, 46, 61), 1))
                {
                    FillRounded(g, bBg, claudeRect, 10);
                    DrawRounded(g, pBd, claudeRect, 10);
                }
                string cStat = _loading ? "Yükleniyor..." : (_data.ClaudeOk ? "Aktif" : _data.ClaudeError);
                using (var fTitle = new Font("Segoe UI Semibold", 9.2f))
                using (var fStat = new Font("Segoe UI", 8f))
                using (var bWhite = new SolidBrush(Color.FromArgb(248, 250, 252)))
                using (var bStat = new SolidBrush(_data.ClaudeOk ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11)))
                {
                    g.DrawString(_data.ClaudePlan, fTitle, bWhite, claudeRect.X + 11, claudeRect.Y + 8);
                    var sz = g.MeasureString(cStat, fStat);
                    g.DrawString(cStat, fStat, bStat, claudeRect.Right - sz.Width - 11, claudeRect.Y + 9);
                }
                Color cPaceCol;
                string cPace = ComputePace(_data.ClaudeWeeklyLeft, _data.ClaudeWeeklyResetAt, out cPaceCol);
                DrawRow(g, claudeRect.X + 11, claudeRect.Y + 32, claudeRect.Width - 22,
                    "Oturum (5s)", _data.ClaudeSessionLeft, _data.ClaudeSessionReset, Color.FromArgb(217, 119, 87));
                DrawRow(g, claudeRect.X + 11, claudeRect.Y + 63, claudeRect.Width - 22,
                    "Haftalık (7g)", _data.ClaudeWeeklyLeft, WithClock(_data.ClaudeWeeklyReset, _data.ClaudeWeeklyResetAt), Color.FromArgb(217, 119, 87), cPace, cPaceCol);

                // Banked reset credits row (cedar_ember)
                using (var pDiv = new Pen(Color.FromArgb(46, 52, 68), 1))
                    g.DrawLine(pDiv, claudeRect.X + 11, claudeRect.Y + 93, claudeRect.Right - 11, claudeRect.Y + 93);
                using (var fLabel = new Font("Segoe UI", 8.2f))
                using (var fVal = new Font("Segoe UI Semibold", 8.2f))
                using (var bMuted = new SolidBrush(Color.FromArgb(148, 163, 184)))
                {
                    int rc = _data.ClaudeResetCredits ?? 0;
                    bool hasRc = rc > 0;
                    string rcText = hasRc
                        ? (rc + " adet" + (_data.ClaudeResetExpiry != "—" ? " · " + _data.ClaudeResetExpiry : ""))
                        : (_data.ClaudeResetCredits.HasValue ? "0 adet" : "—");
                    using (var bRc = new SolidBrush(hasRc ? Color.FromArgb(217, 119, 87) : Color.FromArgb(100, 116, 139)))
                    {
                        g.DrawString("Banked Reset", fLabel, bMuted, claudeRect.X + 11, claudeRect.Y + 98);
                        var sz = g.MeasureString(rcText, fVal);
                        g.DrawString(rcText, fVal, bRc, claudeRect.Right - sz.Width - 11, claudeRect.Y + 98);
                    }
                }
                curY += 128;
            }

            // Card 2: Gemini (with expandable AG Claude section)
            if (ProviderPrefs.EnableGemini)
            {
                int gemCardH = _agExpanded ? 168 : 98;
                var gemRect = new Rectangle(12, curY, w - 24, gemCardH);
                using (var bBg = new SolidBrush(Color.FromArgb(27, 31, 43)))
                using (var pBd = new Pen(Color.FromArgb(40, 46, 61), 1))
                {
                    FillRounded(g, bBg, gemRect, 10);
                    DrawRounded(g, pBd, gemRect, 10);
                }
                string gemStat = _loading ? "Yükleniyor..." : (_data.GeminiOk ? "Aktif" : _data.GeminiError);
                using (var fTitle = new Font("Segoe UI Semibold", 9.2f))
                using (var fStat = new Font("Segoe UI", 8f))
                using (var bWhite = new SolidBrush(Color.FromArgb(248, 250, 252)))
                using (var bStat = new SolidBrush(_data.GeminiOk ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11)))
                {
                    g.DrawString(_data.GeminiPlan, fTitle, bWhite, gemRect.X + 11, gemRect.Y + 8);
                    var sz = g.MeasureString(gemStat, fStat);
                    g.DrawString(gemStat, fStat, bStat, gemRect.Right - sz.Width - 34, gemRect.Y + 9);
                }

                // Small expand/collapse arrow in top-right corner of Gemini card
                _agToggleRect = new Rectangle(gemRect.Right - 28, gemRect.Y + 5, 22, 20);
                using (var bArrowBg = new SolidBrush(Color.FromArgb(36, 42, 58)))
                using (var fArrow = new Font("Segoe UI", 8.5f))
                using (var bArrow = new SolidBrush(Color.FromArgb(148, 163, 184)))
                {
                    FillRounded(g, bArrowBg, _agToggleRect, 4);
                    g.DrawString(_agExpanded ? "▾" : "▸", fArrow, bArrow, _agToggleRect.X + 6, _agToggleRect.Y + 1);
                }

                DrawRow(g, gemRect.X + 11, gemRect.Y + 32, gemRect.Width - 22,
                    "Oturum (5s)", _data.GeminiSessionLeft, _data.GeminiSessionReset, Color.FromArgb(59, 130, 246));

                if (_data.GeminiWeeklyLeft.HasValue)
                {
                    Color gPaceCol;
                    string gPace = ComputePace(_data.GeminiWeeklyLeft, _data.GeminiWeeklyResetAt, out gPaceCol);
                    DrawRow(g, gemRect.X + 11, gemRect.Y + 63, gemRect.Width - 22,
                        "Haftalık (7g)", _data.GeminiWeeklyLeft, WithClock(_data.GeminiWeeklyReset, _data.GeminiWeeklyResetAt), Color.FromArgb(59, 130, 246), gPace, gPaceCol);
                }
                else
                {
                    using (var fLabel = new Font("Segoe UI", 8.5f))
                    using (var bMuted = new SolidBrush(Color.FromArgb(148, 163, 184)))
                    using (var bDim = new SolidBrush(Color.FromArgb(100, 116, 139)))
                    {
                        g.DrawString("Haftalık (7g)", fLabel, bMuted, gemRect.X + 11, gemRect.Y + 65);
                        string info = "API bildirmiyor";
                        var sz = g.MeasureString(info, fLabel);
                        g.DrawString(info, fLabel, bDim, gemRect.Right - sz.Width - 11, gemRect.Y + 65);
                    }
                }

                if (_agExpanded)
                {
                    using (var pDiv = new Pen(Color.FromArgb(46, 52, 68), 1))
                        g.DrawLine(pDiv, gemRect.X + 11, gemRect.Y + 95, gemRect.Right - 11, gemRect.Y + 95);

                    DrawRow(g, gemRect.X + 11, gemRect.Y + 103, gemRect.Width - 22,
                        "AG Claude (5s)", _data.AgSessionLeft, _data.AgSessionReset, Color.FromArgb(96, 165, 250));
                    DrawRow(g, gemRect.X + 11, gemRect.Y + 134, gemRect.Width - 22,
                        "AG Claude (7g)", _data.AgWeeklyLeft, _data.AgWeeklyReset, Color.FromArgb(96, 165, 250));
                }
                curY += gemCardH + 8;
            }

            // Card 3: Codex
            if (ProviderPrefs.EnableCodex)
            {
                var codexRect = new Rectangle(12, curY, w - 24, 120);
                using (var bBg = new SolidBrush(Color.FromArgb(27, 31, 43)))
                using (var pBd = new Pen(Color.FromArgb(40, 46, 61), 1))
                {
                    FillRounded(g, bBg, codexRect, 10);
                    DrawRounded(g, pBd, codexRect, 10);
                }
                string codexStat = _loading ? "Yükleniyor..." : (_data.CodexOk ? "Aktif" : _data.CodexError);
                using (var fTitle = new Font("Segoe UI Semibold", 9.2f))
                using (var fStat = new Font("Segoe UI", 8f))
                using (var bWhite = new SolidBrush(Color.FromArgb(248, 250, 252)))
                using (var bStat = new SolidBrush(_data.CodexOk ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11)))
                {
                    g.DrawString(_data.CodexPlan, fTitle, bWhite, codexRect.X + 11, codexRect.Y + 8);
                    var sz = g.MeasureString(codexStat, fStat);
                    g.DrawString(codexStat, fStat, bStat, codexRect.Right - sz.Width - 11, codexRect.Y + 9);
                }
                DrawRow(g, codexRect.X + 11, codexRect.Y + 32, codexRect.Width - 22,
                    _data.CodexPrimaryLabel, _data.CodexPrimaryLeft, _data.CodexPrimaryReset, Color.FromArgb(16, 163, 127));
                if (_data.CodexSecondaryLeft.HasValue)
                {
                    Color xPaceCol;
                    string xPace = ComputePace(_data.CodexSecondaryLeft, _data.CodexSecondaryResetAt, out xPaceCol);
                    DrawRow(g, codexRect.X + 11, codexRect.Y + 63, codexRect.Width - 22,
                        _data.CodexSecondaryLabel, _data.CodexSecondaryLeft, WithClock(_data.CodexSecondaryReset, _data.CodexSecondaryResetAt), Color.FromArgb(16, 163, 127), xPace, xPaceCol);
                }
                else
                {
                    using (var fLabel = new Font("Segoe UI", 8.5f))
                    using (var bMuted = new SolidBrush(Color.FromArgb(148, 163, 184)))
                    using (var bDim = new SolidBrush(Color.FromArgb(100, 116, 139)))
                    {
                        g.DrawString("İkincil (7g)", fLabel, bMuted, codexRect.X + 11, codexRect.Y + 65);
                        string info = "Plan dahilinde yok";
                        var sz = g.MeasureString(info, fLabel);
                        g.DrawString(info, fLabel, bDim, codexRect.Right - sz.Width - 11, codexRect.Y + 65);
                    }
                }

                // Banked reset credits row
                using (var pDiv = new Pen(Color.FromArgb(46, 52, 68), 1))
                    g.DrawLine(pDiv, codexRect.X + 11, codexRect.Y + 93, codexRect.Right - 11, codexRect.Y + 93);
                using (var fLabel = new Font("Segoe UI", 8.2f))
                using (var fVal = new Font("Segoe UI Semibold", 8.2f))
                using (var bMuted = new SolidBrush(Color.FromArgb(148, 163, 184)))
                {
                    int rc = _data.CodexResetCredits ?? 0;
                    bool hasRc = rc > 0;
                    string rcText = hasRc
                        ? (rc + " adet" + (_data.CodexResetExpiry != "—" ? " · " + _data.CodexResetExpiry : ""))
                        : (_data.CodexResetCredits.HasValue ? "0 adet" : "—");
                    using (var bRc = new SolidBrush(hasRc ? Color.FromArgb(16, 185, 129) : Color.FromArgb(100, 116, 139)))
                    {
                        g.DrawString("Banked Reset", fLabel, bMuted, codexRect.X + 11, codexRect.Y + 98);
                        var sz = g.MeasureString(rcText, fVal);
                        g.DrawString(rcText, fVal, bRc, codexRect.Right - sz.Width - 11, codexRect.Y + 98);
                    }
                }
            }

            // Footer
            using (var fFoot = new Font("Segoe UI", 7.8f))
            using (var bFoot = new SolidBrush(Color.FromArgb(100, 116, 139)))
            {
                g.DrawString("Son güncelleme: " + _data.UpdatedAt.ToString("HH:mm:ss"), fFoot, bFoot, 14, h - 22);
                string right = ProviderPrefs.RefreshMinutes + " dk otomatik";
                var sz = g.MeasureString(right, fFoot);
                g.DrawString(right, fFoot, bFoot, w - sz.Width - 14, h - 22);
            }
        }
    }

    class TaskbarPillForm : Form
    {
        QuotaResult _data = new QuotaResult();
        Action<int> _onClick;
        bool _dragging;
        Point _dragStart;
        int _startLeft;
        bool _moved;
        System.Windows.Forms.Timer _zTimer;
        bool _userHidden;

        public TaskbarPillForm(Action<int> onClick, ContextMenuStrip menu)
        {
            _onClick = onClick;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(316, 34);
            BackColor = Color.FromArgb(24, 27, 36);
            DoubleBuffered = true;
            ContextMenuStrip = menu;
            Cursor = Cursors.Hand;

            PositionOnTaskbar(LoadSavedX());

            MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    _dragging = true;
                    _moved = false;
                    _dragStart = Cursor.Position;
                    _startLeft = Left;
                }
            };
            MouseMove += (s, e) =>
            {
                if (_dragging)
                {
                    int dx = Cursor.Position.X - _dragStart.X;
                    if (Math.Abs(dx) > 4) _moved = true;
                    var scr = ProviderPrefs.GetTargetScreen().Bounds;
                    Left = Math.Max(scr.Left + 4, Math.Min(scr.Right - Width - 4, _startLeft + dx));
                }
            };
            MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && _dragging)
                {
                    _dragging = false;
                    if (_moved)
                    {
                        SaveX(Left);
                    }
                    else if (_onClick != null)
                    {
                        _onClick(Left);
                    }
                }
            };

            _zTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _zTimer.Tick += (s, e) => EnforceTaskbarZOrder();
            _zTimer.Start();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW (hide from Alt+Tab)
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return cp;
            }
        }

        public static int LoadSavedX()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\AIQuotaTray", false))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("PillX");
                        if (v != null) return Convert.ToInt32(v);
                    }
                }
            }
            catch { }
            return 14;
        }

        static void SaveX(int x)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\AIQuotaTray"))
                    if (key != null) key.SetValue("PillX", x);
            }
            catch { }
        }

        public void PositionOnTaskbar(int x)
        {
            var target = ProviderPrefs.GetTargetScreen();
            var scr = target.Bounds;
            var wa = target.WorkingArea;
            int tbHeight = scr.Bottom - wa.Bottom;
            if (tbHeight < 30) tbHeight = 48;
            int y = scr.Bottom - tbHeight + (tbHeight - Height) / 2;
            Location = new Point(Math.Max(scr.Left + 4, Math.Min(scr.Right - Width - 4, x)), y);
        }

        public void SnapTo(string pos)
        {
            var scr = ProviderPrefs.GetTargetScreen().Bounds;
            int x = scr.Left + 14;
            if (pos == "center") x = scr.Left + (scr.Width - Width) / 2;
            else if (pos == "right") x = scr.Right - Width - 220;
            PositionOnTaskbar(x);
            SaveX(Left);
        }

        public void SetUserVisible(bool vis)
        {
            _userHidden = !vis;
            if (_userHidden) Hide();
            else EnforceTaskbarZOrder();
        }

        void EnforceTaskbarZOrder()
        {
            if (_userHidden) return;
            if (WinCred.IsForegroundFullscreen())
            {
                if (Visible) Hide();
                return;
            }
            if (!Visible) Show();
            WinCred.SetWindowPos(Handle, WinCred.HWND_TOPMOST, 0, 0, 0, 0,
                WinCred.SWP_NOMOVE | WinCred.SWP_NOSIZE | WinCred.SWP_NOACTIVATE);
        }

        static float EffectiveFontSize()
        {
            float fSz = Math.Max(7, Math.Min(24, ProviderPrefs.PillFontSize));
            var tgt = ProviderPrefs.GetTargetScreen();
            int tbH = tgt.Bounds.Bottom - tgt.WorkingArea.Bottom;
            if (tbH < 30) tbH = 48;
            float maxFontForBar = Math.Max(8f, (tbH - 12) * 0.52f);
            return Math.Min(fSz, maxFontForBar);
        }

        static float ScaleFactor()
        {
            return EffectiveFontSize() / 9.5f;
        }

        static int SegmentWidth()
        {
            float sc = ScaleFactor();
            int baseW = ProviderPrefs.PillMode == 0 ? 116 : (ProviderPrefs.PillMode == 2 ? 78 : 70);
            return (int)Math.Round(baseW * sc);
        }

        public void UpdateLayout()
        {
            UpdateLayout(Left);
        }

        public void UpdateLayout(int preferredX)
        {
            Opacity = Math.Max(0.6, Math.Min(1.0, ProviderPrefs.PillOpacity / 100.0));
            float sc = ScaleFactor();
            var target = ProviderPrefs.GetTargetScreen();
            int tbHeight = target.Bounds.Bottom - target.WorkingArea.Bottom;
            if (tbHeight < 30) tbHeight = 48;
            // Cap height so the pill never overflows the Windows taskbar
            int targetH = Math.Min(tbHeight - 4, Math.Max(28, (int)Math.Round(34 * sc)));
            int cnt = ProviderPrefs.EnabledCount();
            int sw = SegmentWidth();
            int targetW = cnt == 0 ? (int)Math.Round(116 * sc) : (cnt * sw + 4);
            Size = new Size(targetW, targetH);
            PositionOnTaskbar(preferredX);
            Invalidate();
        }

        public void SetData(QuotaResult data)
        {
            if (data != null) _data = data;
            Invalidate();
        }

        static Color PillNumColor(int? pct)
        {
            if (!pct.HasValue) return Color.FromArgb(148, 163, 184);
            if (pct.Value < 20) return Color.FromArgb(248, 113, 113);
            if (pct.Value < 50) return Color.FromArgb(251, 191, 36);
            return Color.FromArgb(248, 250, 252);
        }

        static Color PillWeeklyColor(int? pct)
        {
            if (!pct.HasValue) return Color.FromArgb(148, 163, 184);
            if (pct.Value < 20) return Color.FromArgb(248, 113, 113);
            if (pct.Value < 50) return Color.FromArgb(251, 191, 36);
            return Color.FromArgb(148, 163, 184);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // Subtle border matching Win11 dark taskbar
            using (var pen = new Pen(Color.FromArgb(52, 58, 74), 1))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            float fSz = EffectiveFontSize();
            float fSubSz = Math.Max(6.5f, fSz * 0.84f);
            using (var fMain = new Font("Segoe UI Semibold", fSz))
            using (var fSub = new Font("Segoe UI", fSubSz))
            using (var bMuted = new SolidBrush(Color.FromArgb(148, 163, 184)))
            using (var bSep = new Pen(Color.FromArgb(56, 63, 80), 1))
            {
                int slot = 0;
                int sw = SegmentWidth();
                if (ProviderPrefs.EnabledCount() == 0)
                {
                    g.DrawString("AI Seçiniz", fSub, bMuted, 14, (Height - fSub.Height) / 2f);
                    return;
                }
                if (ProviderPrefs.EnableClaude)
                {
                    DrawPillSegment(g, slot * sw, sw, slot > 0, Color.FromArgb(217, 119, 87), "C",
                        _data.ClaudeSessionLeft, _data.ClaudeWeeklyLeft, _data.ClaudeWeeklyResetAt, _data.ClaudeResetCredits, fMain, fSub, bSep);
                    slot++;
                }
                if (ProviderPrefs.EnableGemini)
                {
                    DrawPillSegment(g, slot * sw, sw, slot > 0, Color.FromArgb(59, 130, 246), "G",
                        _data.GeminiSessionLeft, _data.GeminiWeeklyLeft, _data.GeminiWeeklyResetAt, null, fMain, fSub, bSep);
                    slot++;
                }
                if (ProviderPrefs.EnableCodex)
                {
                    DrawPillSegment(g, slot * sw, sw, slot > 0, Color.FromArgb(16, 163, 127), "X",
                        _data.CodexPrimaryLeft, _data.CodexSecondaryLeft, _data.CodexSecondaryResetAt, _data.CodexResetCredits, fMain, fSub, bSep);
                }
            }
        }

        void DrawPillSegment(Graphics g, int x, int segW, bool drawDivider, Color dotColor, string prefix, int? p1, int? p2,
            string weeklyResetAt, int? resetCount, Font fMain, Font fSub, Pen bSep)
        {
            float sc = ScaleFactor();
            if (drawDivider) g.DrawLine(bSep, x + 2, 6, x + 2, Height - 6);

            float dotSz = Math.Max(6f, 8f * sc);
            float dotX = x + 9 * sc;
            float dotY = (Height - dotSz) / 2f;
            using (var bDot = new SolidBrush(dotColor))
                g.FillEllipse(bDot, dotX, dotY, dotSz, dotSz);

            int? primary = (ProviderPrefs.PillMode == 2) ? p2 : p1;
            string s1 = prefix + " " + (primary.HasValue ? (primary.Value + "%") : "—");
            var sz1 = g.MeasureString(s1, fMain);
            float txtX = dotX + dotSz + 4 * sc;
            float txtY = (Height - sz1.Height) / 2f;
            using (var bVal = new SolidBrush(PillNumColor(primary)))
                g.DrawString(s1, fMain, bVal, txtX, txtY);

            float afterWeeklyX = txtX + sz1.Width - 2 * sc;
            bool showWeekly = (ProviderPrefs.PillMode == 0 || ProviderPrefs.PillMode == 2) && p2.HasValue;

            if (ProviderPrefs.PillMode == 0 && p2.HasValue)
            {
                string s2 = "/" + p2.Value + "%";
                var sz2 = g.MeasureString(s2, fSub);
                float s2X = txtX + sz1.Width - 4 * sc;
                float s2Y = (Height - sz2.Height) / 2f + 0.5f * sc;
                using (var bW = new SolidBrush(PillWeeklyColor(p2)))
                    g.DrawString(s2, fSub, bW, s2X, s2Y);
                afterWeeklyX = s2X + sz2.Width - 2 * sc;
            }

            // Weekly pace up/down arrow right next to the weekly percentage
            if (showWeekly && !string.IsNullOrWhiteSpace(weeklyResetAt))
            {
                DateTimeOffset dt;
                if (DateTimeOffset.TryParse(weeklyResetAt, out dt))
                {
                    double hrs = (dt.ToUniversalTime() - DateTimeOffset.UtcNow).TotalHours;
                    if (hrs > 0 && hrs <= 170)
                    {
                        double expectedPct = Math.Max(0.0, Math.Min(100.0, (hrs / 168.0) * 100.0));
                        double delta = p2.Value - expectedPct;
                        float aw = Math.Max(5.5f, 6.5f * sc);
                        float ah = Math.Max(4.5f, 5.5f * sc);
                        float ax = Math.Min(afterWeeklyX + 1.5f * sc, x + segW - aw - 5 * sc);
                        float cy = Height / 2f;

                        if (delta >= 6.0)
                        {
                            // Comfortable / ahead: green up arrow ▲
                            var pts = new[]
                            {
                                new PointF(ax + aw / 2f, cy - ah / 2f),
                                new PointF(ax + aw, cy + ah / 2f),
                                new PointF(ax, cy + ah / 2f)
                            };
                            using (var bUp = new SolidBrush(Color.FromArgb(34, 197, 94)))
                                g.FillPolygon(bUp, pts);
                        }
                        else if (delta <= -6.0)
                        {
                            // Burning fast: amber (or red if critical) down arrow ▼
                            Color downCol = (delta <= -20.0 || p2.Value < 20)
                                ? Color.FromArgb(239, 68, 68)
                                : Color.FromArgb(245, 158, 11);
                            var pts = new[]
                            {
                                new PointF(ax, cy - ah / 2f),
                                new PointF(ax + aw, cy - ah / 2f),
                                new PointF(ax + aw / 2f, cy + ah / 2f)
                            };
                            using (var bDn = new SolidBrush(downCol))
                                g.FillPolygon(bDn, pts);
                        }
                        else
                        {
                            // Balanced: subtle horizontal dash
                            float dh = Math.Max(1.6f, 2f * sc);
                            using (var bEq = new SolidBrush(Color.FromArgb(148, 163, 184)))
                                g.FillRectangle(bEq, ax, cy - dh / 2f, aw, dh);
                        }
                    }
                }
            }

            if (resetCount.HasValue && resetCount.Value > 0)
            {
                string cnt = resetCount.Value > 9 ? "9+" : resetCount.Value.ToString();
                int bSz = Math.Max(13, (int)Math.Round(13 * Math.Min(1.3f, sc)));
                var badge = new Rectangle(x + segW - bSz - 2, 2, bSz, bSz);
                using (var bRed = new SolidBrush(Color.FromArgb(239, 68, 68)))
                using (var bWhite = new SolidBrush(Color.White))
                using (var fBadge = new Font("Segoe UI", 6.5f * Math.Min(1.25f, sc), FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillEllipse(bRed, badge);
                    g.DrawString(cnt, fBadge, bWhite, new RectangleF(badge.X, badge.Y - 0.5f, badge.Width, badge.Height), sf);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _zTimer != null) _zTimer.Dispose();
            base.Dispose(disposing);
        }
    }

    class SetupForm : Form
    {
        Label _lblClaude, _lblGemini, _lblCodex;
        Button _btnClaude, _btnGemini, _btnCodex;
        CheckBox _chkClaude, _chkGemini, _chkCodex;
        CheckBox _chkShowPill, _chkStartup, _chkLowAlerts, _chkMobileWeb, _chkMobileLan;
        ComboBox _cmbInterval, _cmbPillMode, _cmbOpacity, _cmbScreen;
        bool _prevClaudeAuth, _prevAgAuth, _prevCodexAuth;
        bool _statusInitialized;
        Action _onDone;
        Action _onLayout;
        Action<string> _onSnap;
        Action _onBeforeUpdateExit;
        Icon _icon;

        public SetupForm(Action onDone, Action onLayout, Action<string> onSnap, Action onBeforeUpdateExit)
        {
            try { _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = _icon; } catch { }
            _onDone = onDone;
            _onLayout = onLayout;
            _onSnap = onSnap;
            _onBeforeUpdateExit = onBeforeUpdateExit;
            Text = "AI Quota — Ayarlar & AI Kurulumu";
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(456, 584);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 23, 31);
            ForeColor = Color.FromArgb(241, 245, 249);
            TopMost = true;

            var title = new Label
            {
                Text = "AI Sağlayıcıları & Ayarlar",
                Font = new Font("Segoe UI Semibold", 11.5f),
                ForeColor = Color.White,
                Location = new Point(18, 14),
                AutoSize = true
            };
            var sub = new Label
            {
                Text = "Takip etmek istediğiniz AI firmalarını seçin, eksikleri tek tıkla kurun.",
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(18, 39),
                AutoSize = true
            };
            Controls.Add(title);
            Controls.Add(sub);

            AddProviderCard(70, "Claude Code (Pro / Max)", ProviderPrefs.EnableClaude,
                "claude CLI yoksa otomatik kurar ve tarayıcıdan giriş açar.",
                out _chkClaude, out _lblClaude, out _btnClaude,
                c => { ProviderPrefs.EnableClaude = c; ProviderPrefs.Save(); if (_onDone != null) _onDone(); },
                (s, e) => LaunchNpmCliAndLogin("claude", "@anthropic-ai/claude-code", "claude auth login"));

            AddProviderCard(162, "Gemini / Antigravity", ProviderPrefs.EnableGemini,
                "agy CLI yoksa otomatik kurar ve Google ile giriş açar.",
                out _chkGemini, out _lblGemini, out _btnGemini,
                c => { ProviderPrefs.EnableGemini = c; ProviderPrefs.Save(); if (_onDone != null) _onDone(); },
                (s, e) => LaunchAntigravityCliAndLogin());

            AddProviderCard(254, "Codex CLI (Plus / Pro)", ProviderPrefs.EnableCodex,
                "codex CLI yoksa otomatik kurar ve tarayıcıdan giriş açar.",
                out _chkCodex, out _lblCodex, out _btnCodex,
                c => { ProviderPrefs.EnableCodex = c; ProviderPrefs.Save(); if (_onDone != null) _onDone(); },
                (s, e) => LaunchNpmCliAndLogin("codex", "@openai/codex", "codex login"));

            // General settings panel
            var genPanel = new Panel
            {
                Location = new Point(18, 346),
                Size = new Size(420, 180),
                BackColor = Color.FromArgb(27, 31, 43)
            };
            _chkShowPill = new CheckBox
            {
                Text = "Görev çubuğu şeridi",
                Checked = ProviderPrefs.ShowPill,
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(12, 10),
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            _chkLowAlerts = new CheckBox
            {
                Text = "Düşük kota uyarısı (<%20)",
                Checked = ProviderPrefs.LowQuotaAlerts,
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(214, 10),
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            _chkStartup = new CheckBox
            {
                Text = "Windows açılışında otomatik başlat",
                Checked = ProviderPrefs.IsStartupEnabled(),
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(12, 34),
                AutoSize = true,
                Cursor = Cursors.Hand
            };

            var lblInt = new Label { Text = "Yenileme:", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(12, 62), AutoSize = true };
            _cmbInterval = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(78, 58), Size = new Size(80, 22),
                BackColor = Color.FromArgb(36, 42, 58), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            _cmbInterval.Items.AddRange(new object[] { "1 dk", "2 dk", "5 dk", "10 dk" });
            int idx = _cmbInterval.Items.IndexOf(ProviderPrefs.RefreshMinutes + " dk");
            _cmbInterval.SelectedIndex = idx >= 0 ? idx : 1;

            var lblMode = new Label { Text = "Şerit Modu:", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(182, 62), AutoSize = true };
            _cmbPillMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(256, 58), Size = new Size(148, 22),
                BackColor = Color.FromArgb(36, 42, 58), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            _cmbPillMode.Items.AddRange(new object[] { "5s / 7g", "Sadece 5s", "Sadece 7g" });
            _cmbPillMode.SelectedIndex = Math.Max(0, Math.Min(2, ProviderPrefs.PillMode));

            var lblOp = new Label { Text = "Saydamlık:", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(12, 92), AutoSize = true };
            _cmbOpacity = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(78, 88), Size = new Size(80, 22),
                BackColor = Color.FromArgb(36, 42, 58), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            _cmbOpacity.Items.AddRange(new object[] { "100%", "90%", "80%", "70%" });
            int opIdx = _cmbOpacity.Items.IndexOf(ProviderPrefs.PillOpacity + "%");
            _cmbOpacity.SelectedIndex = opIdx >= 0 ? opIdx : 0;

            var lblScr = new Label { Text = "Ekran:", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(182, 92), AutoSize = true };
            _cmbScreen = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(256, 88), Size = new Size(148, 22),
                BackColor = Color.FromArgb(36, 42, 58), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            var screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
                _cmbScreen.Items.Add("Ekran " + (i + 1) + (screens[i].Primary ? " (Ana)" : ""));
            _cmbScreen.SelectedIndex = (ProviderPrefs.PillScreenIndex >= 0 && ProviderPrefs.PillScreenIndex < _cmbScreen.Items.Count) ? ProviderPrefs.PillScreenIndex : 0;

            var lblSnap = new Label { Text = "Konum:", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(12, 123), AutoSize = true };
            var btnSnapL = new Button { Text = "Sol", Location = new Point(78, 118), Size = new Size(46, 24), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(46, 54, 72), ForeColor = Color.White, Cursor = Cursors.Hand };
            var btnSnapC = new Button { Text = "Orta", Location = new Point(128, 118), Size = new Size(46, 24), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(46, 54, 72), ForeColor = Color.White, Cursor = Cursors.Hand };
            var btnSnapR = new Button { Text = "Sağ", Location = new Point(178, 118), Size = new Size(46, 24), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(46, 54, 72), ForeColor = Color.White, Cursor = Cursors.Hand };
            btnSnapL.FlatAppearance.BorderSize = 0; btnSnapC.FlatAppearance.BorderSize = 0; btnSnapR.FlatAppearance.BorderSize = 0;
            btnSnapL.Click += (s, e) => { if (_onSnap != null) _onSnap("left"); };
            btnSnapC.Click += (s, e) => { if (_onSnap != null) _onSnap("center"); };
            btnSnapR.Click += (s, e) => { if (_onSnap != null) _onSnap("right"); };

            var lblFont = new Label { Text = "Yazı (pt):", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(244, 123), AutoSize = true };
            var numFont = new NumericUpDown
            {
                Minimum = 7, Maximum = 24, Increment = 1,
                Value = Math.Max(7, Math.Min(24, ProviderPrefs.PillFontSize)),
                Location = new Point(312, 119), Size = new Size(92, 22),
                BackColor = Color.FromArgb(36, 42, 58), ForeColor = Color.White
            };
            numFont.ValueChanged += (s, e) => { ProviderPrefs.PillFontSize = (int)numFont.Value; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); };

            _chkShowPill.CheckedChanged  += (s, e) => { ProviderPrefs.ShowPill = _chkShowPill.Checked; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); };
            _chkLowAlerts.CheckedChanged += (s, e) => { ProviderPrefs.LowQuotaAlerts = _chkLowAlerts.Checked; ProviderPrefs.Save(); };
            _chkStartup.CheckedChanged   += (s, e) => { ProviderPrefs.SetStartup(_chkStartup.Checked); };
            _cmbInterval.SelectedIndexChanged += (s, e) =>
            {
                string sel = (_cmbInterval.SelectedItem ?? "2 dk").ToString().Replace(" dk", "");
                int mins;
                if (int.TryParse(sel, out mins)) { ProviderPrefs.RefreshMinutes = mins; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); }
            };
            _cmbPillMode.SelectedIndexChanged += (s, e) => { ProviderPrefs.PillMode = _cmbPillMode.SelectedIndex; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); };
            _cmbOpacity.SelectedIndexChanged  += (s, e) =>
            {
                string sel = (_cmbOpacity.SelectedItem ?? "100%").ToString().Replace("%", "");
                int op;
                if (int.TryParse(sel, out op)) { ProviderPrefs.PillOpacity = op; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); }
            };
            _cmbScreen.SelectedIndexChanged += (s, e) => { ProviderPrefs.PillScreenIndex = _cmbScreen.SelectedIndex; ProviderPrefs.Save(); if (_onLayout != null) _onLayout(); };

            _chkMobileWeb = new CheckBox
            {
                Text = "Web",
                Checked = ProviderPrefs.MobileWebEnabled,
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(12, 150),
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            _chkMobileLan = new CheckBox
            {
                Text = "Wi-Fi",
                Checked = ProviderPrefs.MobileWebLan,
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(66, 150),
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            var lblMobUrl = new Label
            {
                Text = MobileWebServer.GetDisplayUrl(ProviderPrefs.MobileWebPort, ProviderPrefs.MobileWebLan),
                ForeColor = Color.FromArgb(56, 189, 248),
                Location = new Point(126, 152),
                Size = new Size(204, 18),
                Cursor = Cursors.Hand
            };
            var btnCopyUrl = new Button
            {
                Text = "Kopyala",
                Location = new Point(334, 148),
                Size = new Size(70, 23),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 54, 72),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnCopyUrl.FlatAppearance.BorderSize = 0;
            Action copyUrl = () =>
            {
                try
                {
                    Clipboard.SetText(lblMobUrl.Text);
                    btnCopyUrl.Text = "Tamam!";
                    var t = new System.Windows.Forms.Timer { Interval = 1500 };
                    t.Tick += (ts, te) => { t.Stop(); t.Dispose(); if (!btnCopyUrl.IsDisposed) btnCopyUrl.Text = "Kopyala"; };
                    t.Start();
                }
                catch { }
            };
            lblMobUrl.Click += (s, e) => copyUrl();
            btnCopyUrl.Click += (s, e) => copyUrl();
            _chkMobileWeb.CheckedChanged += (s, e) =>
            {
                ProviderPrefs.MobileWebEnabled = _chkMobileWeb.Checked;
                ProviderPrefs.Save();
                if (_onLayout != null) _onLayout();
            };
            _chkMobileLan.CheckedChanged += (s, e) =>
            {
                ProviderPrefs.MobileWebLan = _chkMobileLan.Checked;
                ProviderPrefs.Save();
                lblMobUrl.Text = MobileWebServer.GetDisplayUrl(ProviderPrefs.MobileWebPort, ProviderPrefs.MobileWebLan);
                if (_onLayout != null) _onLayout();
            };

            genPanel.Controls.AddRange(new Control[] { _chkShowPill, _chkLowAlerts, _chkStartup, lblInt, _cmbInterval, lblMode, _cmbPillMode, lblOp, _cmbOpacity, lblScr, _cmbScreen, lblSnap, btnSnapL, btnSnapC, btnSnapR, lblFont, numFont, _chkMobileWeb, _chkMobileLan, lblMobUrl, btnCopyUrl });
            Controls.Add(genPanel);

            var btnRefresh = new Button
            {
                Text = "Kaydet & Yenile",
                Location = new Point(18, 536),
                Size = new Size(150, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnRefresh.FlatAppearance.BorderSize = 0;
            btnRefresh.Click += (s, e) => { RefreshStatus(); if (_onDone != null) _onDone(); };

            var btnUpdate = new Button
            {
                Text = "Güncelleme (v" + AppUpdater.CurrentVersion + ")",
                Location = new Point(176, 536),
                Size = new Size(162, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 54, 72),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnUpdate.FlatAppearance.BorderSize = 0;
            btnUpdate.Click += (s, e) => AppUpdater.CheckAndPrompt(true, this, null, _onBeforeUpdateExit ?? (() => Application.Exit()));

            var btnClose = new Button
            {
                Text = "Kapat",
                Location = new Point(346, 536),
                Size = new Size(92, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 46, 61),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.Click += (s, e) => Close();

            Controls.Add(btnRefresh);
            Controls.Add(btnUpdate);
            Controls.Add(btnClose);
            RefreshStatus();

            var poll = new System.Windows.Forms.Timer { Interval = 2000 };
            poll.Tick += (s, e) => RefreshStatus();
            poll.Start();
            FormClosed += (s, e) => { poll.Stop(); poll.Dispose(); };
        }

        void AddProviderCard(int y, string name, bool isEnabled, string desc, out CheckBox chk, out Label statusLbl, out Button actionBtn, Action<bool> onToggle, EventHandler onClick)
        {
            var panel = new Panel
            {
                Location = new Point(18, y),
                Size = new Size(420, 82),
                BackColor = Color.FromArgb(27, 31, 43)
            };
            chk = new CheckBox
            {
                Text = name,
                Checked = isEnabled,
                Font = new Font("Segoe UI Semibold", 9.5f),
                ForeColor = Color.White,
                Location = new Point(12, 8),
                AutoSize = true,
                Cursor = Cursors.Hand
            };
            var localChk = chk;
            chk.CheckedChanged += (s, e) => { if (onToggle != null) onToggle(localChk.Checked); };
            statusLbl = new Label
            {
                Text = "Kontrol ediliyor...",
                Font = new Font("Segoe UI Semibold", 8.5f),
                Location = new Point(12, 33),
                AutoSize = true
            };
            var lblDesc = new Label
            {
                Text = desc,
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(12, 54),
                Size = new Size(278, 22)
            };
            actionBtn = new Button
            {
                Text = "Kur / Giriş Yap",
                Location = new Point(296, 23),
                Size = new Size(112, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 54, 72),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            actionBtn.FlatAppearance.BorderSize = 0;
            actionBtn.Click += onClick;

            panel.Controls.Add(chk);
            panel.Controls.Add(statusLbl);
            panel.Controls.Add(lblDesc);
            panel.Controls.Add(actionBtn);
            Controls.Add(panel);
        }

        static bool HasCommand(string exeName)
        {
            string npmCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", exeName + ".cmd");
            if (File.Exists(npmCmd)) return true;
            string wingetLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", exeName + ".exe");
            if (File.Exists(wingetLink)) return true;
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    if (File.Exists(Path.Combine(dir.Trim(), exeName + ".exe")) ||
                        File.Exists(Path.Combine(dir.Trim(), exeName + ".cmd")))
                        return true;
                }
                catch { }
            }
            return false;
        }

        static bool HasValidClaudeCredFile()
        {
            try
            {
                string claudeCred = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
                if (!File.Exists(claudeCred)) return false;
                string raw = File.ReadAllText(claudeCred, Encoding.UTF8);
                if (raw.IndexOf("\"loginEnded\":true", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    raw.IndexOf("\"loginEnded\": true", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
                return raw.IndexOf("\"accessToken\":\"sk-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       raw.IndexOf("\"accessToken\": \"sk-", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        public static bool HasAnyCredentials()
        {
            string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            string codexCred = !string.IsNullOrWhiteSpace(codexHome)
                ? Path.Combine(codexHome, "auth.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
            bool hasAg = QuotaFetcher.HasGeminiCredentials();
            return HasValidClaudeCredFile() || File.Exists(codexCred) || hasAg;
        }

        public void RefreshStatus()
        {
            bool hasClaudeCli = HasCommand("claude");
            bool hasClaudeAuth = HasValidClaudeCredFile();
            _lblClaude.Text = hasClaudeAuth ? "● Oturum Aktif" : (hasClaudeCli ? "● Oturum Açılmamış (CLI kurulu)" : "● CLI Kurulu Değil");
            _lblClaude.ForeColor = hasClaudeAuth ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11);
            _btnClaude.Text = hasClaudeCli ? (hasClaudeAuth ? "Tekrar Giriş" : "Giriş Yap") : "CLI Kur + Giriş";

            bool hasAg = QuotaFetcher.HasGeminiCredentials();
            bool hasAgyCli = HasCommand("agy");
            _lblGemini.Text = hasAg ? "● Oturum Aktif" : (hasAgyCli ? "● Oturum Açılmamış (agy kurulu)" : "● CLI Kurulu Değil (agy)");
            _lblGemini.ForeColor = hasAg ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11);
            _btnGemini.Text = hasAgyCli ? (hasAg ? "Tekrar Giriş" : "Giriş Yap (agy)") : "CLI Kur + Giriş";

            string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            string codexCred = !string.IsNullOrWhiteSpace(codexHome)
                ? Path.Combine(codexHome, "auth.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
            bool hasCodexCli = HasCommand("codex");
            bool hasCodexAuth = File.Exists(codexCred);
            _lblCodex.Text = hasCodexAuth ? "● Oturum Aktif" : (hasCodexCli ? "● Oturum Açılmamış (CLI kurulu)" : "● CLI Kurulu Değil");
            _lblCodex.ForeColor = hasCodexAuth ? Color.FromArgb(34, 197, 94) : Color.FromArgb(245, 158, 11);
            _btnCodex.Text = hasCodexCli ? (hasCodexAuth ? "Hesap Değiştir" : "Giriş Yap") : "CLI Kur + Giriş";

            bool changed = _statusInitialized && ((hasClaudeAuth && !_prevClaudeAuth) || (hasAg && !_prevAgAuth) || (hasCodexAuth && !_prevCodexAuth));
            _prevClaudeAuth = hasClaudeAuth;
            _prevAgAuth = hasAg;
            _prevCodexAuth = hasCodexAuth;
            _statusInitialized = true;
            if (changed && _onDone != null) _onDone();
        }

        static void RunTempPsScript(string name, string content)
        {
            string scriptPath = Path.Combine(Path.GetTempPath(), "aiquota_" + name + ".ps1");
            File.WriteAllText(scriptPath, content, new UTF8Encoding(true));
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoExit -ExecutionPolicy Bypass -File \"" + scriptPath + "\"",
                UseShellExecute = true
            });
        }

        static void LaunchNpmCliAndLogin(string cmdName, string npmPkg, string loginCmd)
        {
            string ps = string.Join("\r\n", new[]
            {
                "$ErrorActionPreference = 'Continue'",
                "$env:PATH = [Environment]::GetEnvironmentVariable('PATH','Machine') + ';' + [Environment]::GetEnvironmentVariable('PATH','User') + ';' + (Join-Path $env:APPDATA 'npm')",
                "if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {",
                "  Write-Host 'Node.js bulunamadi, winget ile kuruluyor...' -ForegroundColor Yellow",
                "  winget install -e --id OpenJS.NodeJS.LTS --accept-package-agreements --accept-source-agreements",
                "  $env:PATH = [Environment]::GetEnvironmentVariable('PATH','Machine') + ';' + [Environment]::GetEnvironmentVariable('PATH','User') + ';' + (Join-Path $env:APPDATA 'npm')",
                "}",
                "if (-not (Get-Command " + cmdName + " -ErrorAction SilentlyContinue)) {",
                "  Write-Host '" + npmPkg + " kuruluyor...' -ForegroundColor Cyan",
                "  npm install -g " + npmPkg,
                "}",
                "Write-Host 'Giris baslatiliyor: " + loginCmd + "' -ForegroundColor Green",
                loginCmd,
                "Write-Host 'Tamamlandi! Bu pencereyi kapatip AI Quota -> Durumu Kontrol Et & Yenile butonuna basin.' -ForegroundColor Green"
            });
            RunTempPsScript(cmdName, ps);
        }

        static void LaunchAntigravityCliAndLogin()
        {
            string ps = string.Join("\r\n", new[]
            {
                "$ErrorActionPreference = 'Continue'",
                "$wgLinks = Join-Path $env:LOCALAPPDATA 'Microsoft\\WinGet\\Links'",
                "$env:PATH = [Environment]::GetEnvironmentVariable('PATH','Machine') + ';' + [Environment]::GetEnvironmentVariable('PATH','User') + ';' + $wgLinks",
                "if (-not (Get-Command agy -ErrorAction SilentlyContinue)) {",
                "  Write-Host 'Antigravity CLI (agy) kuruluyor...' -ForegroundColor Cyan",
                "  winget install -e --id Google.AntigravityCLI --accept-package-agreements --accept-source-agreements",
                "  $env:PATH = [Environment]::GetEnvironmentVariable('PATH','Machine') + ';' + [Environment]::GetEnvironmentVariable('PATH','User') + ';' + $wgLinks",
                "}",
                "if (Get-Command agy -ErrorAction SilentlyContinue) {",
                "  Write-Host 'Google girisi baslatiliyor (agy login)...' -ForegroundColor Green",
                "  agy login",
                "  Write-Host 'Kota kontrol ediliyor (agy usage)...' -ForegroundColor Cyan",
                "  agy usage",
                "} else {",
                "  Write-Host 'agy kurulamadi, Antigravity indirme sayfasi aciliyor...' -ForegroundColor Yellow",
                "  Start-Process 'https://antigravity.google'",
                "}",
                "Write-Host 'Tamamlandi! AI Quota penceresi otomatik guncellenecek.' -ForegroundColor Green"
            });
            RunTempPsScript("antigravity", ps);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _icon != null) { _icon.Dispose(); _icon = null; }
            base.Dispose(disposing);
        }
    }

    static class AppUpdater
    {
        public const string CurrentVersion = "1.0.26";
        const string Repo = "EczaciBey/ai-quota-tray";
        static string _notifiedVersion = "";

        static void SafeInvoke(Form owner, Action action)
        {
            if (owner == null || owner.IsDisposed || !owner.IsHandleCreated) return;
            try
            {
                owner.BeginInvoke((Action)(() =>
                {
                    if (owner.IsDisposed) return;
                    action();
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        static Version ParseVer(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            tag = tag.Trim().TrimStart('v', 'V');
            Version v;
            if (Version.TryParse(tag, out v)) return v;
            return null;
        }

        public static void CheckAndPrompt(bool manual, Form owner, Action<string, string, string> onNotify, Action onBeforeInstall)
        {
            Task.Run(() =>
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
                    req.UserAgent = "AIQuotaTray/" + CurrentVersion;
                    req.Accept = "application/vnd.github+json";
                    req.Timeout = 10000;
                    string json;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        json = sr.ReadToEnd();

                    var ser = new JavaScriptSerializer();
                    var root = ser.DeserializeObject(json) as Dictionary<string, object>;
                    if (root == null) return;
                    object tagObj;
                    if (!root.TryGetValue("tag_name", out tagObj) || tagObj == null) return;
                    string tag = tagObj.ToString();
                    Version latest = ParseVer(tag);
                    Version cur = ParseVer(CurrentVersion);
                    if (latest == null || cur == null) return;

                    if (latest <= cur)
                    {
                        if (manual)
                            SafeInvoke(owner, () => MessageBox.Show(owner,
                                "En güncel sürümü kullanıyorsunuz (v" + CurrentVersion + ").",
                                "AI Quota Güncelleme", MessageBoxButtons.OK, MessageBoxIcon.Information));
                        return;
                    }

                    string setupUrl = null;
                    object assetsObj;
                    if (root.TryGetValue("assets", out assetsObj) && assetsObj is IEnumerable)
                    {
                        foreach (var aObj in (IEnumerable)assetsObj)
                        {
                            var a = aObj as Dictionary<string, object>;
                            if (a == null) continue;
                            object nObj, uObj;
                            if (a.TryGetValue("name", out nObj) && a.TryGetValue("browser_download_url", out uObj))
                            {
                                if (nObj != null && nObj.ToString().Equals("AIQuota-Setup.exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    setupUrl = uObj.ToString();
                                    break;
                                }
                            }
                        }
                    }

                    if (!manual)
                    {
                        if (_notifiedVersion != tag)
                        {
                            _notifiedVersion = tag;
                            if (onNotify != null)
                                SafeInvoke(owner, () => onNotify(
                                    "AI Quota Güncellemesi Var!",
                                    "Yeni sürüm (" + tag + ") yayında. Güncellemek için Ayarlar → Güncelleme butonuna basın.",
                                    "info"));
                        }
                        return;
                    }

                    if (string.IsNullOrEmpty(setupUrl))
                    {
                        SafeInvoke(owner, () => MessageBox.Show(owner,
                            "Yeni sürüm (" + tag + ") bulundu ancak kurulum dosyası eklenmemiş.",
                            "AI Quota Güncelleme", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                        return;
                    }

                    Action promptInstall = () =>
                    {
                        var r = MessageBox.Show(owner,
                            "Yeni sürüm bulundu: " + tag + " (mevcut: v" + CurrentVersion + ")\n\nŞimdi indirilip kurulsun mu?",
                            "AI Quota Güncelleme", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (r != DialogResult.Yes) return;
                        Task.Run(() =>
                        {
                            try
                            {
                                string tmpPath = Path.Combine(Path.GetTempPath(), "AIQuota-Setup.exe");
                                using (var wc = new WebClient())
                                {
                                    wc.Headers["User-Agent"] = "AIQuotaTray/" + CurrentVersion;
                                    wc.DownloadFile(setupUrl, tmpPath);
                                }
                                SafeInvoke(owner, () =>
                                {
                                    owner.Hide();
                                    Process.Start(new ProcessStartInfo { FileName = tmpPath, Arguments = "--update", UseShellExecute = true });
                                    if (onBeforeInstall != null) onBeforeInstall();
                                });
                            }
                            catch (Exception ex)
                            {
                                SafeInvoke(owner, () => MessageBox.Show(owner, "Güncelleme indirilemedi: " + ex.Message,
                                    "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Error));
                            }
                        });
                    };

                    SafeInvoke(owner, promptInstall);
                }
                catch
                {
                    if (manual)
                        SafeInvoke(owner, () => MessageBox.Show(owner,
                            "Güncelleme kontrol edilemedi. İnternet bağlantınızı kontrol edin.",
                            "AI Quota Güncelleme", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }
            });
        }
    }

    class MobileWebServer : IDisposable
    {
        const int MaxRequestBytes = 8192;
        const int MaxConcurrentConnections = 8;
        const int RefreshCooldownSeconds = 60;

        readonly object _sync = new object();
        readonly JavaScriptSerializer _ser = new JavaScriptSerializer();
        readonly SemaphoreSlim _connSem = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);
        readonly Action _onRefresh;
        QuotaResult _latest = new QuotaResult();
        TcpListener _listener;
        TcpListener _loopbackListener;
        TcpListener _lanListener;
        Thread _thread;
        Thread _loopbackThread;
        Thread _lanThread;
        volatile bool _running;
        bool _lanEnabled;
        int _port;
        string _boundIp = "";
        string _lanIp = "";
        DateTime _lastRefreshUtc = DateTime.MinValue;

        public MobileWebServer(Action onRefresh)
        {
            _onRefresh = onRefresh;
        }

        public static IPAddress FindTailscaleIPv4()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        // Tailscale CGNAT range: 100.64.0.0/10
                        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                            return ua.Address;
                    }
                }
            }
            catch { }
            return null;
        }

        public static IPAddress FindLanIPv4()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string desc = ((ni.Name ?? "") + " " + (ni.Description ?? "")).ToLowerInvariant();
                    if (desc.Contains("tailscale") || desc.Contains("vethernet") || desc.Contains("virtual") ||
                        desc.Contains("vmware") || desc.Contains("vbox") || desc.Contains("wsl") || desc.Contains("docker"))
                        continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        bool isPrivate = (b[0] == 192 && b[1] == 168) ||
                                         (b[0] == 10) ||
                                         (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
                        if (isPrivate) return ua.Address;
                    }
                }
            }
            catch { }
            return null;
        }

        public static string GetDisplayUrl(int port, bool preferLan)
        {
            if (preferLan)
            {
                var lan = FindLanIPv4();
                if (lan != null) return "http://" + lan + ":" + port;
            }
            var ts = FindTailscaleIPv4();
            if (ts != null) return "http://" + ts + ":" + port;
            var fallbackLan = FindLanIPv4();
            if (fallbackLan != null) return "http://" + fallbackLan + ":" + port;
            return "Ağ bekleniyor (:" + port + ")";
        }

        public void UpdateData(QuotaResult res)
        {
            if (res == null) return;
            lock (_sync) { _latest = res; }
        }

        public void ApplyConfig(bool enabled, bool lanEnabled, int port)
        {
            if (!enabled) { Stop(); return; }
            if (_running && _port == port && _lanEnabled == lanEnabled) return;
            Stop();
            Start(port, lanEnabled);
        }

        void Start(int port, bool lanEnabled)
        {
            _port = port;
            _lanEnabled = lanEnabled;
            _running = true;
            _thread = new Thread(ServerLoop) { IsBackground = true, Name = "AIQuotaMobileWeb" };
            _thread.Start();
            _loopbackThread = new Thread(LoopbackLoop) { IsBackground = true, Name = "AIQuotaMobileLoopback" };
            _loopbackThread.Start();
            if (_lanEnabled)
            {
                _lanThread = new Thread(LanLoop) { IsBackground = true, Name = "AIQuotaMobileLan" };
                _lanThread.Start();
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_loopbackListener != null) _loopbackListener.Stop(); } catch { }
            try { if (_lanListener != null) _lanListener.Stop(); } catch { }
            _listener = null;
            _loopbackListener = null;
            _lanListener = null;
            _boundIp = "";
            _lanIp = "";
        }

        void LanLoop()
        {
            // Bind ONLY to specific private LAN IPv4 (e.g. 192.168.x.y) when Wi-Fi access is enabled — NEVER 0.0.0.0.
            while (_running && _lanEnabled)
            {
                IPAddress lanIp = FindLanIPv4();
                if (lanIp == null)
                {
                    for (int i = 0; i < 50 && _running && _lanEnabled; i++) Thread.Sleep(100);
                    continue;
                }
                try
                {
                    _lanIp = lanIp.ToString();
                    _lanListener = new TcpListener(lanIp, _port);
                    _lanListener.Start();
                    while (_running && _lanEnabled)
                        DispatchClient(_lanListener.AcceptTcpClient());
                }
                catch
                {
                    try { if (_lanListener != null) _lanListener.Stop(); } catch { }
                    _lanListener = null;
                    _lanIp = "";
                    for (int i = 0; i < 50 && _running && _lanEnabled; i++) Thread.Sleep(100);
                }
            }
        }

        void DispatchClient(TcpClient client)
        {
            if (!_connSem.Wait(0))
            {
                try
                {
                    using (client)
                    using (var ns = client.GetStream())
                        WriteResponse(ns, "503 Service Unavailable", "text/plain; charset=utf-8", "Busy");
                }
                catch { }
                return;
            }
            Task.Run(() =>
            {
                try { HandleClient(client); }
                finally { try { _connSem.Release(); } catch { } }
            });
        }

        void LoopbackLoop()
        {
            // Localhost-only listener (127.0.0.1) so 'tailscale serve --https=8444 http://127.0.0.1:19876' can proxy cleanly.
            while (_running)
            {
                try
                {
                    _loopbackListener = new TcpListener(IPAddress.Loopback, _port);
                    _loopbackListener.Start();
                    while (_running)
                        DispatchClient(_loopbackListener.AcceptTcpClient());
                }
                catch
                {
                    try { if (_loopbackListener != null) _loopbackListener.Stop(); } catch { }
                    _loopbackListener = null;
                    for (int i = 0; i < 50 && _running; i++) Thread.Sleep(100);
                }
            }
        }

        void ServerLoop()
        {
            // Bind ONLY to Tailscale IPv4; if Tailscale is not ready yet, wait and retry — NEVER bind 0.0.0.0.
            while (_running)
            {
                IPAddress tsIp = FindTailscaleIPv4();
                if (tsIp == null)
                {
                    for (int i = 0; i < 50 && _running; i++) Thread.Sleep(100);
                    continue;
                }
                try
                {
                    _boundIp = tsIp.ToString();
                    _listener = new TcpListener(tsIp, _port);
                    _listener.Start();
                    while (_running)
                        DispatchClient(_listener.AcceptTcpClient());
                }
                catch
                {
                    try { if (_listener != null) _listener.Stop(); } catch { }
                    _listener = null;
                    _boundIp = "";
                    for (int i = 0; i < 50 && _running; i++) Thread.Sleep(100);
                }
            }
        }

        void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    using (var ns = client.GetStream())
                    {
                        // Read up to 8 KB max (header + small body) with 5s timeout
                        byte[] buf = new byte[MaxRequestBytes + 1];
                        int total = 0;
                        int headerEnd = -1;
                        while (total < buf.Length)
                        {
                            int n = ns.Read(buf, total, buf.Length - total);
                            if (n <= 0) break;
                            total += n;
                            if (total > MaxRequestBytes)
                            {
                                WriteResponse(ns, "413 Payload Too Large", "text/plain; charset=utf-8", "Payload Too Large");
                                return;
                            }
                            string soFar = Encoding.ASCII.GetString(buf, 0, total);
                            headerEnd = soFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (headerEnd >= 0) break;
                        }
                        if (total <= 0 || headerEnd < 0)
                        {
                            WriteResponse(ns, "400 Bad Request", "text/plain; charset=utf-8", "Bad Request");
                            return;
                        }

                        string headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
                        string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0)
                        {
                            WriteResponse(ns, "400 Bad Request", "text/plain; charset=utf-8", "Bad Request");
                            return;
                        }

                        string[] reqParts = lines[0].Split(' ');
                        if (reqParts.Length < 2)
                        {
                            WriteResponse(ns, "400 Bad Request", "text/plain; charset=utf-8", "Bad Request");
                            return;
                        }
                        string method = reqParts[0].ToUpperInvariant();
                        string path = reqParts[1];
                        int qIdx = path.IndexOf('?');
                        if (qIdx >= 0) path = path.Substring(0, qIdx);

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon <= 0) continue;
                            string k = lines[i].Substring(0, colon).Trim();
                            string v = lines[i].Substring(colon + 1).Trim();
                            headers[k] = v;
                        }

                        // Strict Host validation: Tailscale IPv4, LAN IPv4 (if Wi-Fi enabled), 127.0.0.1, or Tailscale MagicDNS (*.ts.net)
                        string expectedHost = !string.IsNullOrEmpty(_boundIp) ? (_boundIp + ":" + _port) : "";
                        string lanHost = (_lanEnabled && !string.IsNullOrEmpty(_lanIp)) ? (_lanIp + ":" + _port) : "";
                        string loopbackHost = "127.0.0.1:" + _port;
                        string hostHdr;
                        bool hostOk = false;
                        bool isTsDns = false;
                        if (headers.TryGetValue("Host", out hostHdr) && !string.IsNullOrEmpty(hostHdr))
                        {
                            if ((!string.IsNullOrEmpty(expectedHost) && (hostHdr.Equals(expectedHost, StringComparison.OrdinalIgnoreCase) || hostHdr.Equals(_boundIp, StringComparison.OrdinalIgnoreCase))) ||
                                (!string.IsNullOrEmpty(lanHost) && (hostHdr.Equals(lanHost, StringComparison.OrdinalIgnoreCase) || hostHdr.Equals(_lanIp, StringComparison.OrdinalIgnoreCase))) ||
                                hostHdr.Equals(loopbackHost, StringComparison.OrdinalIgnoreCase) ||
                                hostHdr.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                            {
                                hostOk = true;
                            }
                            else if (Regex.IsMatch(hostHdr, @"^[a-z0-9][a-z0-9.-]*\.ts\.net(:\d{2,5})?$", RegexOptions.IgnoreCase))
                            {
                                hostOk = true;
                                isTsDns = true;
                            }
                        }
                        if (!hostOk)
                        {
                            WriteResponse(ns, "403 Forbidden", "text/plain; charset=utf-8", "Forbidden");
                            return;
                        }

                        // Strict Origin validation when Origin header is present (no CORS allowed)
                        string expectedOrigin = (isTsDns ? "https://" : "http://") + hostHdr;
                        string originHdr;
                        bool hasOrigin = headers.TryGetValue("Origin", out originHdr) && !string.IsNullOrEmpty(originHdr);
                        if (hasOrigin && !originHdr.Equals(expectedOrigin, StringComparison.OrdinalIgnoreCase))
                        {
                            WriteResponse(ns, "403 Forbidden", "text/plain; charset=utf-8", "Forbidden");
                            return;
                        }

                        if (path == "/api/quota" && method == "GET")
                        {
                            WriteResponse(ns, "200 OK", "application/json; charset=utf-8", BuildQuotaJson());
                        }
                        else if (path == "/api/refresh")
                        {
                            if (method != "POST")
                            {
                                WriteResponse(ns, "405 Method Not Allowed", "text/plain; charset=utf-8", "Method Not Allowed");
                                return;
                            }
                            string actionHdr;
                            if (!hasOrigin || !headers.TryGetValue("X-AIQuota-Action", out actionHdr) ||
                                !actionHdr.Equals("refresh", StringComparison.Ordinal))
                            {
                                WriteResponse(ns, "403 Forbidden", "text/plain; charset=utf-8", "Forbidden");
                                return;
                            }
                            lock (_sync)
                            {
                                double elapsed = (DateTime.UtcNow - _lastRefreshUtc).TotalSeconds;
                                if (elapsed < RefreshCooldownSeconds)
                                {
                                    int wait = Math.Max(1, (int)Math.Ceiling(RefreshCooldownSeconds - elapsed));
                                    WriteResponse(ns, "429 Too Many Requests", "application/json; charset=utf-8", "{\"ok\":false,\"retryAfter\":" + wait + "}");
                                    return;
                                }
                                _lastRefreshUtc = DateTime.UtcNow;
                            }
                            if (_onRefresh != null) _onRefresh();
                            WriteResponse(ns, "200 OK", "application/json; charset=utf-8", "{\"ok\":true}");
                        }
                        else if (path == "/manifest.json" && method == "GET")
                        {
                            string mf = "{\"name\":\"AI Quota\",\"short_name\":\"AI Quota\",\"start_url\":\"/\",\"display\":\"standalone\",\"background_color\":\"#14171f\",\"theme_color\":\"#14171f\"}";
                            WriteResponse(ns, "200 OK", "application/manifest+json; charset=utf-8", mf);
                        }
                        else if ((path == "/" || path == "/index.html") && method == "GET")
                        {
                            WriteResponse(ns, "200 OK", "text/html; charset=utf-8", MobileHtml);
                        }
                        else
                        {
                            WriteResponse(ns, "404 Not Found", "text/plain; charset=utf-8", "Not Found");
                        }
                    }
                }
                catch { }
            }
        }

        static void WriteResponse(NetworkStream ns, string status, string contentType, string body)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
            string hdr = "HTTP/1.1 " + status + "\r\n"
                + "Content-Type: " + contentType + "\r\n"
                + "Content-Length: " + bodyBytes.Length + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "X-Frame-Options: DENY\r\n"
                + "Connection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
            ns.Write(hdrBytes, 0, hdrBytes.Length);
            ns.Write(bodyBytes, 0, bodyBytes.Length);
            ns.Flush();
        }

        string BuildQuotaJson()
        {
            QuotaResult r;
            lock (_sync) { r = _latest ?? new QuotaResult(); }
            var d = new Dictionary<string, object>
            {
                { "version", AppUpdater.CurrentVersion },
                { "updatedAt", r.UpdatedAt.ToString("HH:mm:ss") },
                { "enableClaude", ProviderPrefs.EnableClaude },
                { "enableGemini", ProviderPrefs.EnableGemini },
                { "enableCodex", ProviderPrefs.EnableCodex },
                { "claude", new Dictionary<string, object> {
                    { "ok", r.ClaudeOk }, { "plan", r.ClaudePlan }, { "error", r.ClaudeError },
                    { "sLeft", r.ClaudeSessionLeft }, { "sReset", r.ClaudeSessionReset },
                    { "wLeft", r.ClaudeWeeklyLeft }, { "wReset", r.ClaudeWeeklyReset }, { "wResetAt", r.ClaudeWeeklyResetAt },
                    { "resets", r.ClaudeResetCredits }, { "resetExp", r.ClaudeResetExpiry }
                }},
                { "gemini", new Dictionary<string, object> {
                    { "ok", r.GeminiOk }, { "plan", r.GeminiPlan }, { "error", r.GeminiError },
                    { "sLeft", r.GeminiSessionLeft }, { "sReset", r.GeminiSessionReset },
                    { "wLeft", r.GeminiWeeklyLeft }, { "wReset", r.GeminiWeeklyReset }, { "wResetAt", r.GeminiWeeklyResetAt },
                    { "agSLeft", r.AgSessionLeft }, { "agSReset", r.AgSessionReset },
                    { "agWLeft", r.AgWeeklyLeft }, { "agWReset", r.AgWeeklyReset }
                }},
                { "codex", new Dictionary<string, object> {
                    { "ok", r.CodexOk }, { "plan", r.CodexPlan }, { "error", r.CodexError },
                    { "sLabel", r.CodexPrimaryLabel }, { "sLeft", r.CodexPrimaryLeft }, { "sReset", r.CodexPrimaryReset },
                    { "wLabel", r.CodexSecondaryLabel }, { "wLeft", r.CodexSecondaryLeft }, { "wReset", r.CodexSecondaryReset }, { "wResetAt", r.CodexSecondaryResetAt },
                    { "resets", r.CodexResetCredits }, { "resetExp", r.CodexResetExpiry }
                }}
            };
            return _ser.Serialize(d);
        }

        public void Dispose()
        {
            Stop();
            try { _connSem.Dispose(); } catch { }
        }

        const string MobileHtml = @"<!doctype html>
<html lang='tr'>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1,viewport-fit=cover'>
<meta name='theme-color' content='#14171f'>
<meta name='apple-mobile-web-app-capable' content='yes'>
<meta name='apple-mobile-web-app-status-bar-style' content='black-translucent'>
<link rel='manifest' href='/manifest.json'>
<title>AI Quota</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
body{background:#14171f;color:#f1f5f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;padding:16px;max-width:460px;margin:0 auto;-webkit-font-smoothing:antialiased}
.hdr{display:flex;align-items:center;justify-content:space-between;margin-bottom:14px}
.brand{display:flex;align-items:center;gap:8px;font-size:18px;font-weight:700}
.dot{width:10px;height:10px;border-radius:50%;background:#38bdf8}
.btn{background:#1e2330;color:#cbd5e1;border:1px solid #2e3444;border-radius:8px;padding:7px 12px;font-size:13px;font-weight:600;cursor:pointer}
.btn:active{opacity:.7}
.card{background:#1b1f2b;border:1px solid #282e3d;border-radius:14px;padding:14px;margin-bottom:12px}
.ctop{display:flex;align-items:center;justify-content:space-between;margin-bottom:10px}
.cname{display:flex;align-items:center;gap:8px;font-weight:700;font-size:15px}
.cdot{width:9px;height:9px;border-radius:50%}
.stat{font-size:12px;font-weight:600;padding:2px 8px;border-radius:999px;background:#242a3a}
.ok{color:#22c55e}.warn{color:#f59e0b}
.row{margin-bottom:10px}
.rhead{display:flex;justify-content:space-between;align-items:center;font-size:13px;margin-bottom:5px}
.rlbl{color:#cbd5e1;display:flex;align-items:center;gap:6px}
.rval{font-weight:700;color:#f8fafc}
.track{height:7px;background:#2a3040;border-radius:4px;overflow:hidden}
.fill{height:100%;border-radius:4px;transition:width .3s}
.pace{font-size:11px;font-weight:600}
.p-up{color:#22c55e}.p-dn{color:#f59e0b}.p-cr{color:#ef4444}.p-eq{color:#94a3b8}
.extra{border-top:1px solid #2e3444;padding-top:8px;margin-top:8px;display:flex;justify-content:space-between;font-size:12px;color:#94a3b8}
.badge{color:#10b981;font-weight:700}
.foot{display:flex;justify-content:space-between;font-size:12px;color:#64748b;margin-top:8px;padding:0 2px}
</style>
</head>
<body>
<div class='hdr'>
  <div class='brand'><span class='dot'></span>AI Quota</div>
  <button class='btn' id='btnRef' onclick='doRefresh()'>↻ Yenile</button>
</div>
<div id='cards'>Yükleniyor...</div>
<div class='foot'><span id='upd'>—</span><span id='ver'></span></div>
<script>
function barCol(p,def){return p<20?'#ef4444':(p<50?'#f59e0b':def)}
function paceHtml(left,resetAt){
  if(left==null||!resetAt)return '';
  var t=Date.parse(resetAt);if(isNaN(t))return '';
  var hrs=(t-Date.now())/3600000;if(hrs<=0||hrs>170)return '';
  var exp=(hrs/168)*100,d=Math.round(left-exp);
  if(d>=6)return '<span class=""pace p-up"">▲ +'+d+'% rahat</span>';
  if(d<=-20||left<20)return '<span class=""pace p-cr"">▼ '+d+'% hızlı</span>';
  if(d<=-6)return '<span class=""pace p-dn"">▼ '+d+'% hızlı</span>';
  return '<span class=""pace p-eq"">— dengeli</span>';
}
function rowHtml(lbl,pct,rst,col,pace){
  var v=pct!=null?('%'+pct+' · '+(rst||'—')):'—';
  var w=pct!=null?Math.max(3,Math.min(100,pct)):0;
  var fc=pct!=null?barCol(pct,col):col;
  return '<div class=""row""><div class=""rhead""><span class=""rlbl"">'+lbl+(pace||'')+'</span><span class=""rval"">'+v+'</span></div><div class=""track""><div class=""fill"" style=""width:'+w+'%;background:'+fc+'""></div></div></div>';
}
function cardHtml(title,dot,ok,err,body,extra){
  var st=ok?'<span class=""stat ok"">Aktif</span>':'<span class=""stat warn"">'+(err||'Hata')+'</span>';
  return '<div class=""card""><div class=""ctop""><div class=""cname""><span class=""cdot"" style=""background:'+dot+'""></span>'+title+'</div>'+st+'</div>'+body+(extra||'')+'</div>';
}
function render(d){
  var h='';
  if(d.enableClaude&&d.claude){
    var c=d.claude;
    var b=rowHtml('Oturum (5s)',c.sLeft,c.sReset,'#d97757')+rowHtml('Haftalık (7g)',c.wLeft,c.wReset,'#d97757',paceHtml(c.wLeft,c.wResetAt));
    var ex='<div class=""extra""><span>Banked Reset</span><span class=""'+(c.resets>0?'badge':'')+'"">'+(c.resets>0?(c.resets+' adet'+(c.resetExp&&c.resetExp!='—'?' · '+c.resetExp:'')):(c.resets!=null?'0 adet':'—'))+'</span></div>';
    h+=cardHtml(c.plan||'Claude','#d97757',c.ok,c.error,b,ex);
  }
  if(d.enableGemini&&d.gemini){
    var g=d.gemini;
    var b=rowHtml('Oturum (5s)',g.sLeft,g.sReset,'#3b82f6')+rowHtml('Haftalık (7g)',g.wLeft,g.wReset,'#3b82f6',paceHtml(g.wLeft,g.wResetAt));
    var ex='';
    if(g.agSLeft!=null||g.agWLeft!=null)
      ex='<div class=""extra""><span>AG Claude (5s / 7g)</span><span>'+(g.agSLeft!=null?'%'+g.agSLeft:'—')+' / '+(g.agWLeft!=null?'%'+g.agWLeft:'—')+'</span></div>';
    h+=cardHtml(g.plan||'Gemini','#3b82f6',g.ok,g.error,b,ex);
  }
  if(d.enableCodex&&d.codex){
    var x=d.codex;
    var b=rowHtml(x.sLabel||'Oturum (5s)',x.sLeft,x.sReset,'#10a37f')+rowHtml(x.wLabel||'Haftalık (7g)',x.wLeft,x.wReset,'#10a37f',paceHtml(x.wLeft,x.wResetAt));
    var ex='<div class=""extra""><span>Banked Reset</span><span class=""'+(x.resets>0?'badge':'')+'"">'+(x.resets>0?(x.resets+' adet'+(x.resetExp&&x.resetExp!='—'?' · '+x.resetExp:'')):(x.resets!=null?'0 adet':'—'))+'</span></div>';
    h+=cardHtml(x.plan||'Codex','#10a37f',x.ok,x.error,b,ex);
  }
  document.getElementById('cards').innerHTML=h||'<div class=""card"">Sağlayıcı seçilmedi.</div>';
  document.getElementById('upd').textContent='Son güncelleme: '+(d.updatedAt||'—');
  document.getElementById('ver').textContent='v'+(d.version||'');
}
async function load(){
  try{var r=await fetch('/api/quota');if(r.ok)render(await r.json());}catch(e){}
}
async function doRefresh(){
  var btn=document.getElementById('btnRef');btn.textContent='...';
  try{
    var r=await fetch('/api/refresh',{method:'POST',headers:{'X-AIQuota-Action':'refresh'}});
    if(r.status===429){
      var j=await r.json();
      btn.textContent=(j.retryAfter||60)+'s bekle';
      setTimeout(()=>{btn.textContent='↻ Yenile';},2000);
      return;
    }
  }catch(e){}
  setTimeout(async()=>{await load();btn.textContent='↻ Yenile';},2500);
}
load();setInterval(load,30000);
</script>
</body>
</html>";
    }

    class TrayApp : ApplicationContext
    {
        NotifyIcon _tray;
        IntPtr _iconHandle = IntPtr.Zero;
        PopupForm _popup;
        SetupForm _setup;
        HistoryForm _history;
        ToastPopupForm _toast;
        TaskbarPillForm _pill;
        MobileWebServer _web;
        System.Windows.Forms.Timer _timer;
        System.Windows.Forms.Timer _bootTimer;
        System.Windows.Forms.Timer _updTimer;
        System.Windows.Forms.Timer _firstRunTimer;
        bool _refreshing;
        bool _refreshPending;
        bool _lastOk;
        bool _exiting;

        public TrayApp(bool openSettingsOnStart)
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = 16;
            _toast = new ToastPopupForm(OpenHistory);
            _popup = new PopupForm(() => { QuotaFetcher.ClearBackoff(); RefreshAsync(); }, OpenSetup, OpenHistory);
            var h = _popup.Handle;
            _popup.UpdateHeightAndReposition();

            var menu = new ContextMenuStrip();
            menu.Items.Add("Detay Paneli Aç / Kapat", null, (s, e) => TogglePopup(null));
            menu.Items.Add("Şimdi Yenile", null, (s, e) => { QuotaFetcher.ClearBackoff(); RefreshAsync(); });
            menu.Items.Add("Bildirim Geçmişi", null, (s, e) => OpenHistory());
            menu.Items.Add("Ayarlar...", null, (s, e) => OpenSetup());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Çıkış", null, (s, e) => ExitApp());

            _pill = new TaskbarPillForm(anchorX => TogglePopup(anchorX), menu);
            _pill.UpdateLayout(TaskbarPillForm.LoadSavedX());
            _pill.SetUserVisible(ProviderPrefs.ShowPill);

            _web = new MobileWebServer(() =>
            {
                if (_exiting || _popup == null || _popup.IsDisposed || !_popup.IsHandleCreated) return;
                try { _popup.BeginInvoke((Action)(() => { QuotaFetcher.ClearBackoff(); RefreshAsync(); })); }
                catch { }
            });
            _web.ApplyConfig(ProviderPrefs.MobileWebEnabled, ProviderPrefs.MobileWebLan, ProviderPrefs.MobileWebPort);

            _tray = new NotifyIcon
            {
                Text = "AI Quota — Yükleniyor...",
                ContextMenuStrip = menu,
                Visible = true
            };
            SetTrayIcon();
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) TogglePopup(null);
            };

            _timer = new System.Windows.Forms.Timer { Interval = ProviderPrefs.RefreshMinutes * 60000 };
            _timer.Tick += (s, e) => RefreshAsync();
            _timer.Start();

            // Boot-time retry: if Wi-Fi wasn't ready at login, retry once after 15s + check for GitHub updates
            _bootTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            _bootTimer.Tick += (s, e) =>
            {
                _bootTimer.Stop();
                if (!_lastOk) RefreshAsync();
                AppUpdater.CheckAndPrompt(false, _popup, Notify, ExitApp);
            };
            _bootTimer.Start();

            // Periodic update check every 6 hours
            _updTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
            _updTimer.Tick += (s, e) => AppUpdater.CheckAndPrompt(false, _popup, Notify, ExitApp);
            _updTimer.Start();

            RefreshAsync();
            if (openSettingsOnStart || !SetupForm.HasAnyCredentials())
            {
                _firstRunTimer = new System.Windows.Forms.Timer { Interval = 500 };
                _firstRunTimer.Tick += (s, e) =>
                {
                    _firstRunTimer.Stop();
                    OpenSetup();
                };
                _firstRunTimer.Start();
            }
        }

        void ApplyLayoutChange()
        {
            ProviderPrefs.Save();
            _popup.UpdateHeightAndReposition();
            _pill.UpdateLayout();
            _pill.SetUserVisible(ProviderPrefs.ShowPill);
            _timer.Interval = ProviderPrefs.RefreshMinutes * 60000;
            if (_web != null) _web.ApplyConfig(ProviderPrefs.MobileWebEnabled, ProviderPrefs.MobileWebLan, ProviderPrefs.MobileWebPort);
        }

        void ApplyProviderChange()
        {
            ApplyLayoutChange();
            QuotaFetcher.ClearBackoff();
            RefreshAsync();
        }

        void OpenHistory()
        {
            if (_history == null || _history.IsDisposed)
            {
                _history = new HistoryForm(() => { if (_popup != null && !_popup.IsDisposed) _popup.Invalidate(); });
                _history.Show();
            }
            else
            {
                NotificationLog.MarkAllRead();
                _history.ReloadList();
                _history.Show();
                _history.Activate();
                if (_popup != null && !_popup.IsDisposed) _popup.Invalidate();
            }
        }

        void Notify(string title, string message, string kind)
        {
            NotificationLog.Add(title, message, kind);
            if (_history != null && !_history.IsDisposed && _history.Visible)
            {
                NotificationLog.MarkAllRead();
                _history.ReloadList();
            }
            if (_popup != null && !_popup.IsDisposed) _popup.Invalidate();
            if (!WinCred.ShouldSuppressPopups() && _toast != null && !_toast.IsDisposed)
                _toast.ShowToast(title, message, kind);
        }

        void OpenSetup()
        {
            if (_setup == null || _setup.IsDisposed)
            {
                _setup = new SetupForm(() => ApplyProviderChange(), () => ApplyLayoutChange(), pos => _pill.SnapTo(pos), ExitApp);
                _setup.Show();
            }
            else
            {
                _setup.RefreshStatus();
                _setup.Show();
                _setup.Activate();
            }
        }

        void SetTrayIcon()
        {
            try
            {
                _tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                return;
            }
            catch { }
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b1 = new SolidBrush(Color.FromArgb(217, 119, 87)))
                    g.FillPie(b1, 2, 2, 28, 28, 90, 180);
                using (var b2 = new SolidBrush(Color.FromArgb(59, 130, 246)))
                    g.FillPie(b2, 2, 2, 28, 28, 270, 180);
                using (var b3 = new SolidBrush(Color.FromArgb(20, 23, 31)))
                    g.FillEllipse(b3, 10, 10, 12, 12);
                _iconHandle = bmp.GetHicon();
                _tray.Icon = Icon.FromHandle(_iconHandle);
            }
        }

        void TogglePopup(int? anchorX)
        {
            if (_popup.Visible)
            {
                _popup.Hide();
            }
            else
            {
                if (!anchorX.HasValue && (DateTime.UtcNow - _popup.LastDeactivatedUtc).TotalMilliseconds < 250)
                    return;
                if (anchorX.HasValue) _popup.PositionAbovePoint(anchorX.Value);
                else _popup.PositionBottomRight();
                _popup.Show();
                _popup.Activate();
            }
        }

        static string TrimTip(string s)
        {
            return s.Length > 63 ? s.Substring(0, 63) : s;
        }

        readonly HashSet<string> _lowAlerted = new HashSet<string>();

        void CheckLowQuota(string key, string label, bool ok, int? left)
        {
            if (!ProviderPrefs.LowQuotaAlerts || !ok || !left.HasValue) return;
            if (left.Value >= 25) { _lowAlerted.Remove(key); return; }
            if (left.Value < 20 && !_lowAlerted.Contains(key))
            {
                _lowAlerted.Add(key);
                Notify("Düşük Kota Uyarısı",
                    label + " kotan %" + left.Value + " seviyesine düştü.",
                    "warn");
            }
        }

        void CheckEarlyReset(string providerName, bool ok, int? prevLeft, string prevResetAt, int? newLeft)
        {
            if (!ok || !prevLeft.HasValue || !newLeft.HasValue) return;
            if (newLeft.Value - prevLeft.Value < 25) return;
            if (string.IsNullOrWhiteSpace(prevResetAt)) return;
            DateTimeOffset scheduled;
            if (!DateTimeOffset.TryParse(prevResetAt, out scheduled)) return;
            if (DateTimeOffset.UtcNow < scheduled.ToUniversalTime().AddMinutes(-5))
            {
                Notify(providerName + " Erken Sıfırlandı!",
                    "Haftalık kotan planlanan zamandan önce yenilendi: %" + prevLeft.Value + " → %" + newLeft.Value,
                    "info");
            }
        }

        void RefreshAsync()
        {
            if (_exiting) return;
            if (_refreshing) { _refreshPending = true; return; }
            _refreshing = true;
            _refreshPending = false;
            _popup.SetData(null, true);
            bool uC = ProviderPrefs.EnableClaude;
            bool uG = ProviderPrefs.EnableGemini;
            bool uX = ProviderPrefs.EnableCodex;
            var prev = QuotaFetcher.GetLastGoodSnapshot();
            Task.Run(() => QuotaFetcher.FetchAll(uC, uG, uX)).ContinueWith(t =>
            {
                var res = t.IsFaulted ? new QuotaResult() : t.Result;
                if (_exiting || _popup == null || _popup.IsDisposed || !_popup.IsHandleCreated) return;
                try
                {
                    _popup.BeginInvoke((Action)(() =>
                    {
                        if (_exiting || _popup.IsDisposed) return;
                        _refreshing = false;
                        _lastOk = (!uC || res.ClaudeOk) && (!uG || res.GeminiOk) && (!uX || res.CodexOk);
                        _popup.SetData(res, false);
                        _pill.SetData(res);
                        if (_web != null) _web.UpdateData(res);

                        var parts = new List<string>();
                        if (uC) parts.Add(res.ClaudeSessionLeft.HasValue ? ("C:" + res.ClaudeSessionLeft + "%" + (res.ClaudeWeeklyLeft.HasValue ? "/" + res.ClaudeWeeklyLeft + "%" : "")) : "C:—");
                        if (uG) parts.Add(res.GeminiSessionLeft.HasValue ? ("G:" + res.GeminiSessionLeft + "%" + (res.GeminiWeeklyLeft.HasValue ? "/" + res.GeminiWeeklyLeft + "%" : "")) : "G:—");
                        if (uX) parts.Add(res.CodexPrimaryLeft.HasValue ? ("X:" + res.CodexPrimaryLeft + "%" + (res.CodexSecondaryLeft.HasValue ? "/" + res.CodexSecondaryLeft + "%" : "")) : "X:—");
                        _tray.Text = TrimTip(parts.Count > 0 ? ("AI Quota | " + string.Join(" | ", parts)) : "AI Quota");

                        // Persistent banked reset alerts (survive PC shutdown via cache.json; logged even in fullscreen)
                        if (uC && res.ClaudeOk && res.ClaudeResetCredits.HasValue)
                        {
                            if (prev.ClaudeResetCredits.HasValue && res.ClaudeResetCredits.Value > prev.ClaudeResetCredits.Value)
                            {
                                Notify("Claude Banked Reset Geldi!",
                                    "Yeni reset kredisi tanımlandı: " + res.ClaudeResetCredits.Value + " adet kullanılabilir.",
                                    "info");
                            }
                        }
                        if (uX && res.CodexOk && res.CodexResetCredits.HasValue)
                        {
                            if (prev.CodexResetCredits.HasValue && res.CodexResetCredits.Value > prev.CodexResetCredits.Value)
                            {
                                Notify("Codex Banked Reset Geldi!",
                                    "Yeni reset kredisi tanımlandı: " + res.CodexResetCredits.Value + " adet kullanılabilir.",
                                    "info");
                            }
                        }

                        // Persistent early/surprise weekly reset alerts (survive PC shutdown via cache.json)
                        if (uC) CheckEarlyReset("Claude", res.ClaudeOk, prev.ClaudeWeeklyLeft, prev.ClaudeWeeklyResetAt, res.ClaudeWeeklyLeft);
                        if (uG) CheckEarlyReset("Gemini", res.GeminiOk, prev.GeminiWeeklyLeft, prev.GeminiWeeklyResetAt, res.GeminiWeeklyLeft);
                        if (uX) CheckEarlyReset("Codex",  res.CodexOk,  prev.CodexSecondaryLeft, prev.CodexSecondaryResetAt, res.CodexSecondaryLeft);

                        // One-shot low quota alerts (<20%, reset at >=25%, silent in fullscreen)
                        if (uC) { CheckLowQuota("c5", "Claude (5s)", res.ClaudeOk, res.ClaudeSessionLeft); CheckLowQuota("c7", "Claude (7g)", res.ClaudeOk, res.ClaudeWeeklyLeft); }
                        if (uG) { CheckLowQuota("g5", "Gemini (5s)", res.GeminiOk, res.GeminiSessionLeft); CheckLowQuota("g7", "Gemini (7g)", res.GeminiOk, res.GeminiWeeklyLeft); }
                        if (uX) { CheckLowQuota("x5", "Codex (5s)",  res.CodexOk,  res.CodexPrimaryLeft);  CheckLowQuota("x7", "Codex (7g)",  res.CodexOk,  res.CodexSecondaryLeft); }

                        if (_refreshPending) RefreshAsync();
                    }));
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            });
        }

        void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            if (_timer != null) { _timer.Stop(); _timer.Dispose(); }
            if (_bootTimer != null) { _bootTimer.Stop(); _bootTimer.Dispose(); }
            if (_updTimer != null) { _updTimer.Stop(); _updTimer.Dispose(); }
            if (_firstRunTimer != null) { _firstRunTimer.Stop(); _firstRunTimer.Dispose(); }
            if (_tray != null)
            {
                _tray.Visible = false;
                if (_tray.Icon != null) { _tray.Icon.Dispose(); _tray.Icon = null; }
                _tray.Dispose();
            }
            if (_iconHandle != IntPtr.Zero) { WinCred.DestroyIcon(_iconHandle); _iconHandle = IntPtr.Zero; }
            if (_setup != null && !_setup.IsDisposed) _setup.Close();
            if (_pill != null && !_pill.IsDisposed) _pill.Close();
            if (_web != null) _web.Dispose();
            if (_toast != null && !_toast.IsDisposed) _toast.Close();
            if (_history != null && !_history.IsDisposed) _history.Close();
            if (_popup != null && !_popup.IsDisposed) _popup.Close();
            ExitThread();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool openSetup = args != null && args.Length > 0 && args[0].Equals("--setup", StringComparison.OrdinalIgnoreCase);
            bool created;
            using (var mutex = new Mutex(true, "Local\\AIQuotaTray_SingleInstance_v1", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(openSetup));
            }
        }
    }
}
