using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Ellipse = System.Windows.Shapes.Ellipse;
using Forms = System.Windows.Forms;
using Path = System.IO.Path;

namespace WeAccountLauncher
{
    public class AccountItem
    {
        public string id { get; set; }
        public string name { get; set; }
        public string data_root { get; set; }
        public string wxid_hint { get; set; }
        public string avatar_path { get; set; }
        public bool is_default { get; set; }
    }

    public class AppConfig
    {
        public string default_data_root { get; set; }
        public string ini_path { get; set; }
        public string weixin_exe { get; set; }
        public bool? auto_enter { get; set; }
        public List<AccountItem> accounts { get; set; }
    }

    public enum AccountState
    {
        Running,
        Ready,
        FirstTime
    }

    public static class NativeMethods
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        public const int ERROR_SHARING_VIOLATION = 32;
        public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        public const uint WM_KEYDOWN = 0x0100;
        public const uint WM_KEYUP = 0x0101;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const byte VK_RETURN = 0x0D;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }

    public static class CoreEngine
    {
        private static readonly object LaunchLock = new object();
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer();

        public static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string ConfigFilePath { get { return Path.Combine(BaseDir, "accounts.json"); } }
        public static string ProfilesDir { get { return Path.Combine(BaseDir, "profiles"); } }

        public static string DetectWeixinExe()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Tencent\Weixin"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("InstallPath");
                        if (val != null)
                        {
                            string candidate = Path.Combine(val.ToString(), "Weixin.exe");
                            if (File.Exists(candidate)) return candidate;
                        }
                    }
                }
            }
            catch { }

            string[] fallbacks = new string[]
            {
                @"C:\Program Files (x86)\Tencent\Weixin\Weixin.exe",
                @"C:\Program Files\Tencent\Weixin\Weixin.exe"
            };
            foreach (string p in fallbacks)
            {
                if (File.Exists(p)) return p;
            }
            return fallbacks[0];
        }

        public static string DetectIniPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string configDir = Path.Combine(appData, "Tencent", "xwechat", "config");
            string preferred = Path.Combine(configDir, "51a1fffea11325a1e4104c6b3de47af7.ini");
            if (File.Exists(preferred)) return preferred;

            if (Directory.Exists(configDir))
            {
                string[] inis = Directory.GetFiles(configDir, "*.ini");
                Array.Sort(inis, StringComparer.OrdinalIgnoreCase);
                foreach (string ini in inis)
                {
                    try
                    {
                        string content = File.ReadAllText(ini, Encoding.UTF8).Trim();
                        if (!string.IsNullOrEmpty(content) && (content == "MyDocument:" || Directory.Exists(content)))
                        {
                            return ini;
                        }
                    }
                    catch { }
                }
            }
            return preferred;
        }

        public static AppConfig LoadConfig()
        {
            AppConfig cfg = null;
            if (File.Exists(ConfigFilePath))
            {
                try
                {
                    string json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
                    cfg = Serializer.Deserialize<AppConfig>(json);
                }
                catch { }
            }

            if (cfg == null)
            {
                string iniPath = DetectIniPath();
                string defaultRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (File.Exists(iniPath))
                {
                    try
                    {
                        string txt = File.ReadAllText(iniPath, Encoding.UTF8).Trim();
                        if (!string.IsNullOrEmpty(txt) && txt != "MyDocument:") defaultRoot = txt;
                    }
                    catch { }
                }

                cfg = new AppConfig();
                cfg.default_data_root = defaultRoot;
                cfg.ini_path = iniPath;
                cfg.weixin_exe = DetectWeixinExe();
                cfg.accounts = new List<AccountItem>();
                cfg.accounts.Add(new AccountItem
                {
                    id = "acc1",
                    name = "账号 1（主号）",
                    data_root = defaultRoot,
                    wxid_hint = "",
                    avatar_path = "",
                    is_default = true
                });
                SaveConfig(cfg);
            }

            if (cfg.accounts == null) cfg.accounts = new List<AccountItem>();
            if (!cfg.auto_enter.HasValue) cfg.auto_enter = true;
            if (string.IsNullOrEmpty(cfg.weixin_exe) || !File.Exists(cfg.weixin_exe)) cfg.weixin_exe = DetectWeixinExe();
            if (string.IsNullOrEmpty(cfg.ini_path) || !File.Exists(cfg.ini_path)) cfg.ini_path = DetectIniPath();
            return cfg;
        }

        public static void SaveConfig(AppConfig cfg)
        {
            string json = FormatJson(Serializer.Serialize(cfg));
            File.WriteAllText(ConfigFilePath, json, new UTF8Encoding(false));
        }

        private static string FormatJson(string json)
        {
            StringBuilder sb = new StringBuilder();
            bool inQuotes = false;
            int indent = 0;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (ch == '"' && (i == 0 || json[i - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    sb.Append(ch);
                }
                else if (!inQuotes)
                {
                    if (ch == '{' || ch == '[')
                    {
                        sb.Append(ch);
                        sb.AppendLine();
                        indent++;
                        sb.Append(new string(' ', indent * 2));
                    }
                    else if (ch == '}' || ch == ']')
                    {
                        sb.AppendLine();
                        indent = Math.Max(0, indent - 1);
                        sb.Append(new string(' ', indent * 2));
                        sb.Append(ch);
                    }
                    else if (ch == ',')
                    {
                        sb.Append(ch);
                        sb.AppendLine();
                        sb.Append(new string(' ', indent * 2));
                    }
                    else if (ch == ':')
                    {
                        sb.Append(": ");
                    }
                    else if (!char.IsWhiteSpace(ch))
                    {
                        sb.Append(ch);
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        public static string GetGlobalConfigPath(string dataRoot)
        {
            return Path.Combine(dataRoot, "xwechat_files", "all_users", "config", "global_config");
        }

        public static string ResolveWxid(AccountItem acc)
        {
            if (!string.IsNullOrEmpty(acc.wxid_hint)) return acc.wxid_hint;
            try
            {
                string xw = Path.Combine(acc.data_root, "xwechat_files");
                if (Directory.Exists(xw))
                {
                    string[] dirs = Directory.GetDirectories(xw, "wxid_*");
                    if (dirs.Length > 0)
                    {
                        string folder = Path.GetFileName(dirs[0]);
                        int lastUnderscore = folder.LastIndexOf('_');
                        return lastUnderscore > 5 ? folder.Substring(0, lastUnderscore) : folder;
                    }
                }
            }
            catch { }
            return "";
        }

        public static string ResolveAvatarPath(AccountItem acc)
        {
            if (!acc.is_default)
            {
                string ownImg = FindNewestHeadImg(Path.Combine(acc.data_root, "xwechat_files", "all_users", "head_imgs"));
                if (!string.IsNullOrEmpty(ownImg)) return ownImg;
            }
            if (!string.IsNullOrEmpty(acc.avatar_path) && File.Exists(acc.avatar_path))
            {
                return acc.avatar_path;
            }
            return FindNewestHeadImg(Path.Combine(acc.data_root, "xwechat_files", "all_users", "head_imgs"));
        }

        private static string FindNewestHeadImg(string headImgsDir)
        {
            if (string.IsNullOrEmpty(headImgsDir) || !Directory.Exists(headImgsDir)) return "";
            try
            {
                string newest = "";
                DateTime newestTime = DateTime.MinValue;
                string[] files = Directory.GetFiles(headImgsDir, "*", SearchOption.AllDirectories);
                foreach (string f in files)
                {
                    FileInfo fi = new FileInfo(f);
                    if (fi.Length > 1024 && fi.LastWriteTimeUtc > newestTime)
                    {
                        newestTime = fi.LastWriteTimeUtc;
                        newest = f;
                    }
                }
                return newest;
            }
            catch { return ""; }
        }

        public static BitmapImage LoadAvatarBitmap(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 128;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { return null; }
        }

        public static bool IsFileLocked(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            IntPtr handle = NativeMethods.CreateFileW(
                path,
                NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
                0,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (handle == NativeMethods.INVALID_HANDLE_VALUE)
            {
                return Marshal.GetLastWin32Error() == NativeMethods.ERROR_SHARING_VIOLATION;
            }
            NativeMethods.CloseHandle(handle);
            return false;
        }

        public static AccountState GetAccountState(AccountItem acc)
        {
            string gcfg = GetGlobalConfigPath(acc.data_root);
            if (IsFileLocked(gcfg)) return AccountState.Running;
            if (File.Exists(gcfg)) return AccountState.Ready;
            return AccountState.FirstTime;
        }

        public static string GetStateText(AccountState state)
        {
            switch (state)
            {
                case AccountState.Running: return "运行中";
                case AccountState.Ready: return "已授权就绪";
                default: return "待首次授权";
            }
        }

        public static void EnsureProfileDirs(string dataRoot)
        {
            string dir = Path.Combine(dataRoot, "xwechat_files", "all_users", "config");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }

        public static void WriteIniDataRoot(string iniPath, string dataRoot)
        {
            string dir = Path.GetDirectoryName(iniPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(iniPath, new UTF8Encoding(false).GetBytes(dataRoot));
        }

        private static HashSet<int> GetWeixinPids()
        {
            HashSet<int> pids = new HashSet<int>();
            try
            {
                Process[] procs = Process.GetProcessesByName("Weixin");
                foreach (Process p in procs)
                {
                    pids.Add(p.Id);
                    p.Dispose();
                }
            }
            catch { }
            return pids;
        }

        private static List<IntPtr> FindVisibleWindowsForPids(HashSet<int> targetPids)
        {
            List<IntPtr> result = new List<IntPtr>();
            if (targetPids == null || targetPids.Count == 0) return result;
            NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                int pid;
                NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                if (targetPids.Contains(pid) && NativeMethods.IsWindowVisible(hWnd))
                {
                    NativeMethods.RECT r;
                    if (NativeMethods.GetWindowRect(hWnd, out r))
                    {
                        int w = r.Right - r.Left;
                        int h = r.Bottom - r.Top;
                        if (w >= 200 && h >= 250)
                        {
                            result.Add(hWnd);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private static bool TryClickEnterButton(IntPtr hWnd)
        {
            try
            {
                AutomationElement win = AutomationElement.FromHandle(hWnd);
                if (win == null) return false;

                string[] buttonNames = new string[] { "进入微信", "Enter WeChat", "登录", "Log In" };
                foreach (string bName in buttonNames)
                {
                    AutomationElement btn = win.FindFirst(
                        TreeScope.Descendants,
                        new AndCondition(
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                            new PropertyCondition(AutomationElement.NameProperty, bName)));
                    if (btn != null)
                    {
                        object patObj;
                        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out patObj))
                        {
                            ((InvokePattern)patObj).Invoke();
                            return true;
                        }
                        Rect rect = btn.Current.BoundingRectangle;
                        if (!rect.IsEmpty && rect.Width > 10 && rect.Height > 10)
                        {
                            NativeMethods.SetForegroundWindow(hWnd);
                            Thread.Sleep(120);
                            int cx = (int)(rect.Left + rect.Width / 2.0);
                            int cy = (int)(rect.Top + rect.Height / 2.0);
                            NativeMethods.SetCursorPos(cx, cy);
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                            Thread.Sleep(40);
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static void TryAutoEnterWeChat(HashSet<int> newPids, bool wasReady, string accName, Action<string> log)
        {
            if (newPids == null || newPids.Count == 0) return;

            DateTime deadline = DateTime.UtcNow.AddSeconds(7);
            IntPtr loginWndCandidate = IntPtr.Zero;

            while (DateTime.UtcNow < deadline)
            {
                List<IntPtr> wins = FindVisibleWindowsForPids(newPids);
                foreach (IntPtr hWnd in wins)
                {
                    if (TryClickEnterButton(hWnd))
                    {
                        if (log != null) log(accName + " 已自动点击「进入微信」");
                        return;
                    }

                    // Remember compact login-sized window for keyboard Enter fallback if UIA tree is collapsed
                    NativeMethods.RECT r;
                    if (NativeMethods.GetWindowRect(hWnd, out r))
                    {
                        int w = r.Right - r.Left;
                        int h = r.Bottom - r.Top;
                        if (w >= 240 && w <= 460 && h >= 320 && h <= 560)
                        {
                            loginWndCandidate = hWnd;
                        }
                    }
                }

                // If login window is visible and account already had saved auth, try sending Return after 2.2s
                if (wasReady && loginWndCandidate != IntPtr.Zero && DateTime.UtcNow > deadline.AddSeconds(-4.8))
                {
                    try
                    {
                        NativeMethods.SetForegroundWindow(loginWndCandidate);
                        Thread.Sleep(150);
                        NativeMethods.keybd_event(NativeMethods.VK_RETURN, 0, 0, UIntPtr.Zero);
                        Thread.Sleep(40);
                        NativeMethods.keybd_event(NativeMethods.VK_RETURN, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
                        if (log != null) log(accName + " 已自动触发「进入微信」");
                        return;
                    }
                    catch { }
                }

                Thread.Sleep(300);
            }
        }

        public static bool LaunchAccount(AppConfig cfg, AccountItem acc, Action<string> log)
        {
            if (!File.Exists(cfg.weixin_exe))
            {
                if (log != null) log("未找到微信程序：" + cfg.weixin_exe);
                return false;
            }

            string gcfg = GetGlobalConfigPath(acc.data_root);
            if (IsFileLocked(gcfg))
            {
                if (log != null) log(acc.name + " 已在运行中");
                return true;
            }

            bool wasReady = File.Exists(gcfg);
            EnsureProfileDirs(acc.data_root);

            HashSet<int> newPids = new HashSet<int>();
            bool launched = false;

            lock (LaunchLock)
            {
                try
                {
                    HashSet<int> prePids = GetWeixinPids();

                    if (log != null) log("正在启动 " + acc.name + " ...");
                    WriteIniDataRoot(cfg.ini_path, acc.data_root);

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = cfg.weixin_exe;
                    psi.WorkingDirectory = Path.GetDirectoryName(cfg.weixin_exe);
                    psi.UseShellExecute = true;
                    Process started = Process.Start(psi);

                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    bool bound = false;
                    while (DateTime.UtcNow < deadline)
                    {
                        if (IsFileLocked(gcfg))
                        {
                            bound = true;
                            break;
                        }
                        Thread.Sleep(250);
                    }

                    if (bound)
                    {
                        Thread.Sleep(800);
                        if (log != null) log(acc.name + " 启动成功");
                    }
                    else
                    {
                        Thread.Sleep(1500);
                        if (log != null) log(acc.name + " 已拉起（首次使用需手机授权一次）");
                    }

                    HashSet<int> postPids = GetWeixinPids();
                    foreach (int p in postPids)
                    {
                        if (!prePids.Contains(p)) newPids.Add(p);
                    }
                    if (started != null)
                    {
                        try { newPids.Add(started.Id); } catch { }
                    }
                    launched = true;
                }
                catch (Exception ex)
                {
                    if (log != null) log("启动失败：" + ex.Message);
                    return false;
                }
                finally
                {
                    try { WriteIniDataRoot(cfg.ini_path, cfg.default_data_root); } catch { }
                }
            }

            if (launched && cfg.auto_enter != false && wasReady)
            {
                TryAutoEnterWeChat(newPids, wasReady, acc.name, log);
            }
            return launched;
        }

        public static void LaunchAll(AppConfig cfg, Action<string> log)
        {
            if (log != null) log("正在依次启动全部账号...");
            foreach (AccountItem acc in cfg.accounts)
            {
                LaunchAccount(cfg, acc, log);
                Thread.Sleep(600);
            }
            if (log != null) log("全部账号已启动");
        }

        public static bool CreateDesktopShortcut(string exePath, string arguments, string linkName, string description)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnkPath = Path.Combine(desktop, linkName + ".lnk");

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { exePath });
                if (!string.IsNullOrEmpty(arguments))
                {
                    scType.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
                }
                scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(exePath) });
                scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { exePath + ",0" });
                scType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
                return true;
            }
            catch { return false; }
        }
    }

    public class MainWindow : Window
    {
        private AppConfig _config;
        private StackPanel _cardsPanel;
        private TextBlock _summaryText;
        private TextBlock _statusText;
        private Button _launchAllBtn;
        private Forms.NotifyIcon _trayIcon;
        private DispatcherTimer _refreshTimer;

        private static readonly SolidColorBrush TextPrimary = BrushFromHex("#0F172A");
        private static readonly SolidColorBrush TextSecondary = BrushFromHex("#64748B");
        private static readonly SolidColorBrush TextMuted = BrushFromHex("#94A3B8");
        private static readonly SolidColorBrush CardBg = BrushFromHex("#FFFFFF");
        private static readonly SolidColorBrush CardBorder = BrushFromHex("#E2E8F0");
        private static readonly SolidColorBrush CardHoverBorder = BrushFromHex("#CBD5E1");
        private static readonly SolidColorBrush WeChatGreen = BrushFromHex("#07C160");
        private static readonly SolidColorBrush WeChatGreenHover = BrushFromHex("#06AD56");
        private static readonly SolidColorBrush SubtleBg = BrushFromHex("#FFFFFF");
        private static readonly SolidColorBrush SubtleHover = BrushFromHex("#F1F5F9");
        private static readonly SolidColorBrush GhostHover = BrushFromHex("#F1F5F9");
        private static readonly SolidColorBrush DangerText = BrushFromHex("#DC2626");
        private static readonly SolidColorBrush DangerHover = BrushFromHex("#FEE2E2");

        private static readonly string[] AvatarColors = new string[]
        {
            "#07C160", "#2563EB", "#7C3AED", "#D97706", "#DB2777", "#0284C7"
        };

        public MainWindow()
        {
            _config = CoreEngine.LoadConfig();
            InitializeWindow();
            BuildUi();
            SetupTrayIcon();
            RefreshAccountCards();

            _refreshTimer = new DispatcherTimer();
            _refreshTimer.Interval = TimeSpan.FromSeconds(3);
            _refreshTimer.Tick += delegate { RefreshAccountCards(); };
            _refreshTimer.Start();
        }

        private static SolidColorBrush BrushFromHex(string hex)
        {
            System.Windows.Media.Color c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static LinearGradientBrush CreateGradient(string hex1, string hex2)
        {
            System.Windows.Media.Color c1 = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex1);
            System.Windows.Media.Color c2 = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex2);
            LinearGradientBrush g = new LinearGradientBrush(c1, c2, new System.Windows.Point(0, 0), new System.Windows.Point(1, 1));
            g.Freeze();
            return g;
        }

        private void InitializeWindow()
        {
            this.Title = "微信多账号启动器";
            this.Width = 640;
            this.Height = 500;
            this.MinWidth = 560;
            this.MinHeight = 420;
            this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            this.Background = CreateGradient("#F8FAFC", "#EFF4F9");
            this.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

            WindowChrome chrome = new WindowChrome();
            chrome.CaptionHeight = 44;
            chrome.CornerRadius = new CornerRadius(12);
            chrome.GlassFrameThickness = new Thickness(-1);
            chrome.ResizeBorderThickness = new Thickness(6);
            chrome.UseAeroCaptionButtons = false;
            WindowChrome.SetWindowChrome(this, chrome);

            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                Icon ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (ico != null)
                {
                    this.Icon = Imaging.CreateBitmapSourceFromHIcon(
                        ico.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                }
            }
            catch { }

            this.Closing += delegate { CleanupTray(); };
        }

        private void SetupTrayIcon()
        {
            _trayIcon = new Forms.NotifyIcon();
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
            catch { }
            _trayIcon.Text = "微信多账号启动器";
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };
            RebuildTrayMenu();
        }

        private void RebuildTrayMenu()
        {
            if (_trayIcon == null) return;
            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();

            Forms.ToolStripMenuItem launchAllItem = new Forms.ToolStripMenuItem("一键启动全部账号");
            launchAllItem.Click += delegate { TriggerLaunchAll(); };
            menu.Items.Add(launchAllItem);
            menu.Items.Add(new Forms.ToolStripSeparator());

            foreach (AccountItem acc in _config.accounts)
            {
                AccountItem localAcc = acc;
                Forms.ToolStripMenuItem item = new Forms.ToolStripMenuItem("启动 " + localAcc.name);
                item.Click += delegate { TriggerLaunchOne(localAcc); };
                menu.Items.Add(item);
            }

            menu.Items.Add(new Forms.ToolStripSeparator());

            Forms.ToolStripMenuItem showItem = new Forms.ToolStripMenuItem("显示主界面");
            showItem.Click += delegate { RestoreFromTray(); };
            menu.Items.Add(showItem);

            Forms.ToolStripMenuItem exitItem = new Forms.ToolStripMenuItem("退出");
            exitItem.Click += delegate
            {
                CleanupTray();
                this.Close();
            };
            menu.Items.Add(exitItem);

            _trayIcon.ContextMenuStrip = menu;
        }

        private void RestoreFromTray()
        {
            this.Show();
            this.WindowState = WindowState.Normal;
            this.Activate();
        }

        private void CleanupTray()
        {
            if (_refreshTimer != null) _refreshTimer.Stop();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }

        private Button CreateStyledButton(string text, System.Windows.Media.Brush bg, System.Windows.Media.Brush hoverBg, System.Windows.Media.Brush fg, double height, double radius, double fontSize, bool bold, System.Windows.Media.Brush borderBrush)
        {
            Button btn = new Button();
            btn.Content = text;
            btn.Height = height;
            btn.Padding = new Thickness(14, 0, 14, 0);
            btn.Foreground = fg;
            btn.FontSize = fontSize;
            btn.FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal;
            btn.Cursor = Cursors.Hand;
            btn.BorderThickness = new Thickness(0);

            ControlTemplate template = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "bd";
            border.SetValue(Border.BackgroundProperty, bg);
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            if (borderBrush != null)
            {
                border.SetValue(Border.BorderBrushProperty, borderBrush);
                border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            }

            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;

            Trigger hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bd"));
            template.Triggers.Add(hoverTrigger);

            Trigger disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.72, "bd"));
            template.Triggers.Add(disabledTrigger);

            btn.Template = template;
            return btn;
        }

        private Button CreateCaptionButton(string symbol, string tooltip, bool isClose)
        {
            Button btn = CreateStyledButton(
                symbol,
                System.Windows.Media.Brushes.Transparent,
                isClose ? BrushFromHex("#EF4444") : BrushFromHex("#E2E8F0"),
                TextSecondary,
                30,
                8,
                12.5,
                false,
                null);
            btn.Width = 34;
            btn.Padding = new Thickness(0);
            btn.ToolTip = tooltip;
            WindowChrome.SetIsHitTestVisibleInChrome(btn, true);

            if (isClose)
            {
                Trigger hoverFg = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
                hoverFg.Setters.Add(new Setter(Button.ForegroundProperty, System.Windows.Media.Brushes.White));
                Style st = new Style(typeof(Button));
                st.Triggers.Add(hoverFg);
                btn.Style = st;
            }
            return btn;
        }

        private void BuildUi()
        {
            Grid outer = new Grid();
            outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
            outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Row 0: Custom Minimal Title Bar
            DockPanel titleBar = new DockPanel
            {
                LastChildFill = false,
                Margin = new Thickness(18, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            StackPanel brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (this.Icon != null)
            {
                System.Windows.Controls.Image miniIco = new System.Windows.Controls.Image
                {
                    Source = this.Icon,
                    Width = 18,
                    Height = 18,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                brand.Children.Add(miniIco);
            }
            TextBlock brandName = new TextBlock
            {
                Text = "微信多账号启动器",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            };
            Border verBadge = new Border
            {
                Background = BrushFromHex("#ECFDF5"),
                BorderBrush = BrushFromHex("#A7F3D0"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 1.5, 7, 1.5),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            verBadge.Child = new TextBlock
            {
                Text = "多账号独立配置",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushFromHex("#047857")
            };
            brand.Children.Add(brandName);
            brand.Children.Add(verBadge);
            DockPanel.SetDock(brand, Dock.Left);
            titleBar.Children.Add(brand);

            StackPanel winBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            Button trayWinBtn = CreateCaptionButton("↓", "收起到右下角托盘", false);
            trayWinBtn.Margin = new Thickness(0, 0, 2, 0);
            trayWinBtn.Click += delegate { this.Hide(); };

            Button minBtn = CreateCaptionButton("─", "最小化", false);
            minBtn.Margin = new Thickness(0, 0, 2, 0);
            minBtn.Click += delegate { this.WindowState = WindowState.Minimized; };

            Button closeBtn = CreateCaptionButton("✕", "关闭", true);
            closeBtn.Click += delegate { this.Close(); };

            winBtns.Children.Add(trayWinBtn);
            winBtns.Children.Add(minBtn);
            winBtns.Children.Add(closeBtn);
            DockPanel.SetDock(winBtns, Dock.Right);
            titleBar.Children.Add(winBtns);

            Grid.SetRow(titleBar, 0);
            outer.Children.Add(titleBar);

            // Row 1: Main Content
            Grid content = new Grid();
            content.Margin = new Thickness(24, 6, 24, 18);
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Hero Header
            DockPanel hero = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 18) };

            StackPanel heroLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            heroLeft.Children.Add(new TextBlock
            {
                Text = "我的微信账号",
                FontSize = 21,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary
            });
            _summaryText = new TextBlock
            {
                Text = "正在加载账号状态...",
                FontSize = 12.5,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 4, 0, 0)
            };
            heroLeft.Children.Add(_summaryText);
            DockPanel.SetDock(heroLeft, Dock.Left);
            hero.Children.Add(heroLeft);

            _launchAllBtn = CreateStyledButton(
                "▶  一键启动全部",
                CreateGradient("#07C160", "#05A852"),
                CreateGradient("#06B257", "#04994A"),
                System.Windows.Media.Brushes.White,
                40,
                20,
                13.5,
                true,
                null);
            _launchAllBtn.Padding = new Thickness(20, 0, 20, 0);
            _launchAllBtn.Effect = new DropShadowEffect
            {
                Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#07C160"),
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.25
            };
            _launchAllBtn.Click += delegate { TriggerLaunchAll(); };
            DockPanel.SetDock(_launchAllBtn, Dock.Right);
            hero.Children.Add(_launchAllBtn);

            Grid.SetRow(hero, 0);
            content.Children.Add(hero);

            // Cards ScrollViewer
            ScrollViewer scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(0, 0, 2, 0)
            };
            _cardsPanel = new StackPanel();
            scroll.Content = _cardsPanel;
            Grid.SetRow(scroll, 1);
            content.Children.Add(scroll);

            // Footer Utility Bar
            DockPanel footer = new DockPanel
            {
                LastChildFill = true,
                Margin = new Thickness(0, 14, 0, 0)
            };

            StackPanel footerBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            Button addBtn = CreateStyledButton("+ 添加账号", SubtleBg, SubtleHover, TextPrimary, 32, 16, 12, false, CardBorder);
            addBtn.Margin = new Thickness(0, 0, 8, 0);
            addBtn.Click += delegate { OnAddAccount(); };
            footerBtns.Children.Add(addBtn);

            Button shortcutBtn = CreateStyledButton("桌面快捷方式", SubtleBg, SubtleHover, TextPrimary, 32, 16, 12, false, CardBorder);
            shortcutBtn.Margin = new Thickness(0, 0, 8, 0);
            shortcutBtn.Click += delegate { OnCreateShortcuts(); };
            footerBtns.Children.Add(shortcutBtn);

            Button refreshBtn = CreateStyledButton("刷新", SubtleBg, SubtleHover, TextSecondary, 32, 16, 12, false, CardBorder);
            refreshBtn.Margin = new Thickness(0, 0, 8, 0);
            refreshBtn.Click += delegate
            {
                RefreshAccountCards();
                SetStatus("已刷新状态");
            };
            footerBtns.Children.Add(refreshBtn);

            CheckBox autoEnterCb = new CheckBox
            {
                Content = "自动点击「进入微信」",
                IsChecked = (_config.auto_enter != false),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = TextSecondary,
                Cursor = Cursors.Hand,
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "启动已授权账号后，自动点击登录页的「进入微信」按钮"
            };
            autoEnterCb.Checked += delegate
            {
                _config.auto_enter = true;
                CoreEngine.SaveConfig(_config);
                SetStatus("已开启自动点击「进入微信」");
            };
            autoEnterCb.Unchecked += delegate
            {
                _config.auto_enter = false;
                CoreEngine.SaveConfig(_config);
                SetStatus("已关闭自动点击「进入微信」");
            };
            footerBtns.Children.Add(autoEnterCb);

            DockPanel.SetDock(footerBtns, Dock.Left);
            footer.Children.Add(footerBtns);

            _statusText = new TextBlock
            {
                Text = "独立配置隔离 · 已授权账号可直接进入",
                FontSize = 11.5,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(12, 0, 0, 0)
            };
            footer.Children.Add(_statusText);

            Grid.SetRow(footer, 2);
            content.Children.Add(footer);

            Grid.SetRow(content, 1);
            outer.Children.Add(content);

            this.Content = outer;
        }

        private void SetStatus(string msg)
        {
            this.Dispatcher.BeginInvoke(new Action(delegate
            {
                _statusText.Text = msg;
            }));
        }

        private void RefreshAccountCards()
        {
            _cardsPanel.Children.Clear();
            int runningCount = 0;

            for (int i = 0; i < _config.accounts.Count; i++)
            {
                AccountItem acc = _config.accounts[i];
                AccountState state = CoreEngine.GetAccountState(acc);
                if (state == AccountState.Running) runningCount++;
                _cardsPanel.Children.Add(BuildAccountCard(acc, i, state));
            }

            _summaryText.Text = string.Format("共 {0} 个账号 · {1} 个正在运行", _config.accounts.Count, runningCount);
            RebuildTrayMenu();
        }

        private Border BuildAccountCard(AccountItem acc, int index, AccountState state)
        {
            Border card = new Border
            {
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 12),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 14,
                    ShadowDepth = 2,
                    Opacity = 0.05
                }
            };

            card.MouseEnter += delegate { card.BorderBrush = CardHoverBorder; };
            card.MouseLeave += delegate { card.BorderBrush = CardBorder; };

            DockPanel dock = new DockPanel { LastChildFill = true };

            // Right actions
            StackPanel rightBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            bool isRunning = (state == AccountState.Running);
            Button startBtn = CreateStyledButton(
                isRunning ? "运行中" : "启动",
                isRunning ? BrushFromHex("#ECFDF5") : WeChatGreen,
                isRunning ? BrushFromHex("#ECFDF5") : WeChatGreenHover,
                isRunning ? BrushFromHex("#059669") : System.Windows.Media.Brushes.White,
                34,
                17,
                12.5,
                true,
                isRunning ? BrushFromHex("#A7F3D0") : null);
            startBtn.MinWidth = 72;
            startBtn.IsEnabled = !isRunning;
            startBtn.Margin = new Thickness(0, 0, 6, 0);
            startBtn.Click += delegate { TriggerLaunchOne(acc); };
            rightBtns.Children.Add(startBtn);

            Button renameBtn = CreateStyledButton("改名", System.Windows.Media.Brushes.Transparent, GhostHover, TextSecondary, 32, 10, 12, false, null);
            renameBtn.Padding = new Thickness(10, 0, 10, 0);
            renameBtn.Click += delegate { OnRenameAccount(acc); };
            rightBtns.Children.Add(renameBtn);

            if (!acc.is_default)
            {
                Button delBtn = CreateStyledButton("移除", System.Windows.Media.Brushes.Transparent, DangerHover, DangerText, 32, 10, 12, false, null);
                delBtn.Padding = new Thickness(10, 0, 10, 0);
                delBtn.Margin = new Thickness(2, 0, 0, 0);
                delBtn.Click += delegate { OnDeleteAccount(acc); };
                rightBtns.Children.Add(delBtn);
            }

            DockPanel.SetDock(rightBtns, Dock.Right);
            dock.Children.Add(rightBtns);

            // Left avatar (52x52 circle + online dot)
            Grid avatar = new Grid
            {
                Width = 52,
                Height = 52,
                Margin = new Thickness(0, 0, 15, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = "点击更换自定义头像"
            };
            avatar.MouseLeftButtonUp += delegate { OnChangeAvatar(acc); };

            string avatarPath = CoreEngine.ResolveAvatarPath(acc);
            BitmapImage bmp = CoreEngine.LoadAvatarBitmap(avatarPath);

            if (bmp != null)
            {
                Ellipse imgCircle = new Ellipse
                {
                    Width = 52,
                    Height = 52,
                    Stroke = BrushFromHex("#E2E8F0"),
                    StrokeThickness = 1.5,
                    Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill }
                };
                avatar.Children.Add(imgCircle);
            }
            else
            {
                Ellipse circle = new Ellipse
                {
                    Width = 52,
                    Height = 52,
                    Fill = BrushFromHex(AvatarColors[index % AvatarColors.Length])
                };
                TextBlock numText = new TextBlock
                {
                    Text = (index + 1).ToString(),
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                avatar.Children.Add(circle);
                avatar.Children.Add(numText);
            }

            if (isRunning)
            {
                Ellipse onlineDot = new Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = WeChatGreen,
                    Stroke = System.Windows.Media.Brushes.White,
                    StrokeThickness = 2.5,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom
                };
                avatar.Children.Add(onlineDot);
            }

            DockPanel.SetDock(avatar, Dock.Left);
            dock.Children.Add(avatar);

            // Center account info
            StackPanel infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            StackPanel topRow = new StackPanel { Orientation = Orientation.Horizontal };
            topRow.Children.Add(new TextBlock
            {
                Text = acc.name,
                FontSize = 15.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });

            SolidColorBrush badgeBg;
            SolidColorBrush badgeFg;
            if (state == AccountState.Running)
            {
                badgeBg = BrushFromHex("#ECFDF5");
                badgeFg = BrushFromHex("#059669");
            }
            else if (state == AccountState.Ready)
            {
                badgeBg = BrushFromHex("#EFF6FF");
                badgeFg = BrushFromHex("#2563EB");
            }
            else
            {
                badgeBg = BrushFromHex("#FFFBEB");
                badgeFg = BrushFromHex("#D97706");
            }

            Border badge = new Border
            {
                Background = badgeBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new TextBlock
            {
                Text = CoreEngine.GetStateText(state),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = badgeFg
            };
            topRow.Children.Add(badge);

            string wxid = CoreEngine.ResolveWxid(acc);
            string subLine = !string.IsNullOrEmpty(wxid) ? wxid : "首次扫码登录后自动关联";

            TextBlock subTxt = new TextBlock
            {
                Text = subLine,
                FontSize = 12,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 5, 10, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = "数据目录：" + acc.data_root
            };

            infoStack.Children.Add(topRow);
            infoStack.Children.Add(subTxt);
            dock.Children.Add(infoStack);

            card.Child = dock;
            return card;
        }

        private void TriggerLaunchOne(AccountItem acc)
        {
            Task.Factory.StartNew(delegate
            {
                CoreEngine.LaunchAccount(_config, acc, SetStatus);
                this.Dispatcher.BeginInvoke(new Action(RefreshAccountCards));
            });
        }

        private void TriggerLaunchAll()
        {
            _launchAllBtn.IsEnabled = false;
            Task.Factory.StartNew(delegate
            {
                try
                {
                    CoreEngine.LaunchAll(_config, SetStatus);
                }
                finally
                {
                    this.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _launchAllBtn.IsEnabled = true;
                        RefreshAccountCards();
                    }));
                }
            });
        }

        private string PromptInput(string title, string prompt, string defaultValue)
        {
            Window dlg = new Window
            {
                Title = title,
                Width = 380,
                Height = 185,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = BrushFromHex("#F8FAFC"),
                FontFamily = this.FontFamily
            };

            StackPanel sp = new StackPanel { Margin = new Thickness(20, 18, 20, 16) };
            sp.Children.Add(new TextBlock
            {
                Text = prompt,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 10)
            });

            Border inputWrap = new Border
            {
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 6, 10, 6)
            };
            TextBox tb = new TextBox
            {
                Text = defaultValue,
                FontSize = 13.5,
                BorderThickness = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = TextPrimary
            };
            tb.SelectAll();
            inputWrap.Child = tb;
            sp.Children.Add(inputWrap);

            StackPanel btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };

            string result = null;
            Button cancelBtn = CreateStyledButton("取消", SubtleBg, SubtleHover, TextSecondary, 32, 16, 12.5, false, CardBorder);
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += delegate { dlg.DialogResult = false; dlg.Close(); };

            Button okBtn = CreateStyledButton("确定", WeChatGreen, WeChatGreenHover, System.Windows.Media.Brushes.White, 32, 16, 12.5, true, null);
            okBtn.IsDefault = true;
            okBtn.Click += delegate
            {
                result = tb.Text.Trim();
                dlg.DialogResult = true;
                dlg.Close();
            };

            btnRow.Children.Add(cancelBtn);
            btnRow.Children.Add(okBtn);
            sp.Children.Add(btnRow);

            dlg.Content = sp;
            tb.Focus();
            bool? ok = dlg.ShowDialog();
            return (ok == true && !string.IsNullOrEmpty(result)) ? result : null;
        }

        private void OnAddAccount()
        {
            int idx = _config.accounts.Count + 1;
            HashSet<string> ids = new HashSet<string>();
            foreach (AccountItem a in _config.accounts) ids.Add(a.id);
            while (ids.Contains("acc" + idx)) idx++;

            string name = PromptInput("添加新账号", "为新账号起个备注名：", "账号 " + idx);
            if (string.IsNullOrEmpty(name)) return;

            string accId = "acc" + idx;
            string dataRoot = Path.Combine(CoreEngine.ProfilesDir, accId);
            CoreEngine.EnsureProfileDirs(dataRoot);

            _config.accounts.Add(new AccountItem
            {
                id = accId,
                name = name,
                data_root = dataRoot,
                wxid_hint = "",
                avatar_path = "",
                is_default = false
            });
            CoreEngine.SaveConfig(_config);
            RefreshAccountCards();
            SetStatus("已添加 " + name);
        }

        private void OnChangeAvatar(AccountItem acc)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "选择账号头像";
            dlg.Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.webp|所有文件|*.*";
            if (dlg.ShowDialog(this) == true)
            {
                acc.avatar_path = dlg.FileName;
                CoreEngine.SaveConfig(_config);
                RefreshAccountCards();
                SetStatus("已更换 " + acc.name + " 的头像");
            }
        }

        private void OnRenameAccount(AccountItem acc)
        {
            string newName = PromptInput("重命名账号", "输入新的备注名：", acc.name);
            if (string.IsNullOrEmpty(newName)) return;
            acc.name = newName;
            CoreEngine.SaveConfig(_config);
            RefreshAccountCards();
            SetStatus("已重命名为 " + newName);
        }

        private void OnDeleteAccount(AccountItem acc)
        {
            MessageBoxResult res = MessageBox.Show(
                this,
                "确定从列表中移除“" + acc.name + "”吗？\n（仅移除列表项，不会删除你的原有聊天记录）",
                "确认移除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res == MessageBoxResult.Yes)
            {
                _config.accounts.Remove(acc);
                CoreEngine.SaveConfig(_config);
                RefreshAccountCards();
                SetStatus("已移除 " + acc.name);
            }
        }

        private void OnCreateShortcuts()
        {
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            bool ok1 = CoreEngine.CreateDesktopShortcut(exePath, "", "微信多账号启动器", "微信 4.x 多账号独立配置管理");
            bool ok2 = CoreEngine.CreateDesktopShortcut(exePath, "--launch-all", "一键启动全部微信", "一键启动全部已配置微信账号");
            if (ok1 && ok2)
            {
                SetStatus("已创建桌面快捷方式");
                MessageBox.Show(this, "已在桌面创建两个快捷方式：\n1. 微信多账号启动器（打开管理界面）\n2. 一键启动全部微信（双击直接启动全部已配置账号）", "创建成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                SetStatus("创建快捷方式失败");
            }
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            try { NativeMethods.SetProcessDPIAware(); } catch { }

            if (args != null && args.Length > 0)
            {
                string cmd = args[0].ToLowerInvariant();
                if (cmd == "--launch-all")
                {
                    AppConfig cfg = CoreEngine.LoadConfig();
                    CoreEngine.LaunchAll(cfg, null);
                    return;
                }
                if (cmd == "--launch" && args.Length > 1)
                {
                    AppConfig cfg = CoreEngine.LoadConfig();
                    foreach (AccountItem acc in cfg.accounts)
                    {
                        if (string.Equals(acc.id, args[1], StringComparison.OrdinalIgnoreCase))
                        {
                            CoreEngine.LaunchAccount(cfg, acc, null);
                            return;
                        }
                    }
                    return;
                }
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "WeAccountLauncher_SingleUI_Mutex", out createdNew))
            {
                if (!createdNew) return;
                Application app = new Application();
                app.Run(new MainWindow());
            }
        }
    }
}
