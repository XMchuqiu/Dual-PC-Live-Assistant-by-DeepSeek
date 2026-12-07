using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DoubaoLive
{
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern uint RegisterWindowMessage(string name);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string title);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr h, int cmd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr h);

        // 第二次双击 exe 时用这条消息把已经跑着的那个窗口叫回来（它可能正缩在托盘里）
        internal static uint ShowMsg = 0;
        internal const string WinTitle = "双机直播助手 · 方案甲";

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }

            try { ShowMsg = RegisterWindowMessage("DoubaoLiveAssistant_ShowWindow_v1"); } catch { }

            bool createdNew;
            using (Mutex m = new Mutex(true, "DoubaoLiveAssistant_SingleInstance_v1", out createdNew))
            {
                if (!createdNew)
                {
                    // 已经在跑了：把它的窗口从托盘/最小化里叫回来，再退出自己。
                    // 这样用户重复双击 exe 不会起第二个实例抢 1935 端口。
                    try
                    {
                        IntPtr hw = FindWindow(null, WinTitle);
                        if (hw != IntPtr.Zero)
                        {
                            // 先自己把窗口亮出来再激活：第二个实例是用户刚刚双击起来的，
                            // 属于"前台进程"，由它调 SetForegroundWindow 才不会被前台锁挡住。
                            // 只靠第一个进程内部 Activate() 的话，通常只会在任务栏闪一下。
                            ShowWindow(hw, 9);          // SW_RESTORE
                            SetForegroundWindow(hw);
                            if (ShowMsg != 0) PostMessage(hw, ShowMsg, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                    catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }

    static class DpiScale
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        static float _cached = 0f;

        public static float Factor()
        {
            if (_cached > 0f) return _cached;
            float dpi = 0f;
            try { dpi = GetDpiForSystem(); }
            catch { dpi = 0f; }
            if (dpi < 96f)
            {
                try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX; }
                catch { dpi = 96f; }
            }
            if (dpi < 96f || dpi > 480f) dpi = 96f;
            _cached = dpi / 96f;
            return _cached;
        }
    }

    static class P
    {
        public static readonly string Root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        public static string Ffmpeg { get { return Path.Combine(Root, @"bin\ffmpeg.exe"); } }
        public static string RecDir { get { return Path.Combine(Root, "rec"); } }
        public static string LogDir { get { return Path.Combine(Root, "logs"); } }
        public static string RelayLog { get { return Path.Combine(LogDir, "relay.log"); } }
        public static string PushUrlFile { get { return Path.Combine(Root, "push_url.txt"); } }
        public static string PushTargetFile { get { return Path.Combine(Root, "push_target.txt"); } }
        public static string ManualFile { get { return Path.Combine(Root, "说明.txt"); } }
        public static string VlcExe { get { return Path.Combine(Root, @"player\vlc\vlc.exe"); } }
        public static string MonitorIni { get { return Path.Combine(Root, "monitor.ini"); } }

        // ===== 外部程序路径：不再写死，改为 settings.ini + 自动扫描 =====
        // 这样整个文件夹拷到别的机器，只要点一下「程序路径」指过去就能用。
        public static string SettingsIni { get { return Path.Combine(Root, "settings.ini"); } }

        static string _obs, _mate;
        static bool _obsDone, _mateDone;

        public static string ObsExe
        {
            get
            {
                if (!_obsDone) { _obsDone = true; _obs = ResolveTool("OBS", "obs64.exe", ObsGuesses()); }
                return _obs ?? "";
            }
        }

        public static string ObsDir
        {
            get { string p = ObsExe; return p.Length == 0 ? "" : Path.GetDirectoryName(p); }
        }

        public static string MateExe
        {
            get
            {
                if (!_mateDone) { _mateDone = true; _mate = ResolveTool("Mate", "直播伴侣 Launcher.exe", MateGuesses()); }
                return _mate ?? "";
            }
        }

        // 改完路径要清缓存，否则还是旧的
        public static void ResetToolCache() { _obsDone = false; _mateDone = false; _obs = null; _mate = null; }

        static string ResolveTool(string key, string exeName, IEnumerable<string> guesses)
        {
            string saved = IniRead(key);
            if (saved.Length > 0 && File.Exists(saved)) return saved;
            foreach (string g in guesses)
            {
                try
                {
                    if (File.Exists(g))
                    {
                        IniWrite(key, g);   // 扫到了就记下来，下次不用再扫，也方便手看
                        return g;
                    }
                }
                catch { }
            }
            return "";
        }

        // 常见安装位置：Program Files、各盘 Steam 库、绿色版目录
        static IEnumerable<string> ObsGuesses()
        {
            List<string> list = new List<string>();
            foreach (string d in Drives())
            {
                list.Add(Path.Combine(d, @"Program Files\obs-studio\bin\64bit\obs64.exe"));
                list.Add(Path.Combine(d, @"Program Files (x86)\obs-studio\bin\64bit\obs64.exe"));
                list.Add(Path.Combine(d, @"steam\steamapps\common\OBS Studio\bin\64bit\obs64.exe"));
                list.Add(Path.Combine(d, @"Steam\steamapps\common\OBS Studio\bin\64bit\obs64.exe"));
                list.Add(Path.Combine(d, @"SteamLibrary\steamapps\common\OBS Studio\bin\64bit\obs64.exe"));
                list.Add(Path.Combine(d, @"obs-studio\bin\64bit\obs64.exe"));
            }
            list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"obs-studio\bin\64bit\obs64.exe"));
            list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"obs-studio\bin\64bit\obs64.exe"));
            return list;
        }

        static IEnumerable<string> MateGuesses()
        {
            List<string> list = new List<string>();
            foreach (string d in Drives())
            {
                list.Add(Path.Combine(d, @"webcast_mate\直播伴侣 Launcher.exe"));
                list.Add(Path.Combine(d, @"Program Files\webcast_mate\直播伴侣 Launcher.exe"));
                list.Add(Path.Combine(d, @"Program Files (x86)\webcast_mate\直播伴侣 Launcher.exe"));
                list.Add(Path.Combine(d, @"直播伴侣\直播伴侣 Launcher.exe"));
            }
            return list;
        }

        static IEnumerable<string> Drives()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                        // 必须保留结尾的反斜杠，否则 Path.Combine 拼出来是 "D:steam\..."（盘符相对路径）而不是 "D:\steam\..."
                        list.Add(d.RootDirectory.FullName);
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        // 界面「自动检测」按钮用：只扫描、不写配置
        public static string AutoFindObs()
        {
            foreach (string g in ObsGuesses()) { try { if (File.Exists(g)) return g; } catch { } }
            return "";
        }

        public static string AutoFindMate()
        {
            foreach (string g in MateGuesses()) { try { if (File.Exists(g)) return g; } catch { } }
            return "";
        }

        public static string IniRead(string key)
        {
            try
            {
                if (!File.Exists(SettingsIni)) return "";
                foreach (string raw in File.ReadAllLines(SettingsIni, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    if (line.Substring(0, i).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(i + 1).Trim();
                }
            }
            catch { }
            return "";
        }

        public static void IniWrite(string key, string val)
        {
            try
            {
                List<string> lines = new List<string>();
                bool done = false;
                if (File.Exists(SettingsIni))
                {
                    foreach (string raw in File.ReadAllLines(SettingsIni, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        int i = line.IndexOf('=');
                        if (i > 0 && !line.StartsWith("#") && !line.StartsWith(";")
                            && line.Substring(0, i).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        {
                            lines.Add(key + " = " + val);
                            done = true;
                        }
                        else lines.Add(raw);
                    }
                }
                else
                {
                    lines.Add("# 双机直播助手 · 外部程序路径");
                    lines.Add("# 换机器后可以在界面点「程序路径」自动改这里，一般不用手改");
                }
                if (!done) lines.Add(key + " = " + val);
                File.WriteAllLines(SettingsIni, lines.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        public const int RelayPort = 1935;
        public const long CapBytes = 10L * 1024L * 1024L * 1024L;
        public const long TinyBytes = 1024L * 1024L;
        public const string StreamKey = "game";
        public const string LanUrl = "udp://@:9000";  // 已停用：9000 广播会拖慢中继
        // 本机监看走 127.0.0.1 单播回环：零丢包，VLC 能稳定建音轨，画面和声音都正常
        // 9000 是局域网广播，本机用它容易被无线丢包打掉音轨（画面有、声音没有）
        public const string LocalUrl = "udp://@:12345";

        public static string HostName { get { return Environment.MachineName; } }
        public static string ServerUrl { get { return "rtmp://" + HostName + ":1935/live"; } }

        // 中继监听地址。ffmpeg 的 -listen 1 只处理一次推流握手，握手时校验 playpath，
        // 实测（ffmpeg 4.1，-listen 1）：推流端的路径/密钥与这里不一致时，ffmpeg 只在日志里
        // 打一行 "Unexpected stream xxx, expecting game" 然后照常接收，并不会断连。
        // 所以密钥不一致不是致命错误，但两边统一成 game 才能让日志干净、排查不绕弯路。
        public static string RelayInputUrl
        {
            get { return "rtmp://0.0.0.0:1935/live/" + StreamKey; }
        }

        static string _ipCache;
        static DateTime _ipCacheAt;

        // 每秒刷新界面都会问一次本机 IP，枚举网卡要几十毫秒，缓存 10 秒足够
        public static string LocalIp()
        {
            if (_ipCache != null && (DateTime.Now - _ipCacheAt).TotalSeconds < 10) return _ipCache;
            try
            {
                // 先找带默认网关的那块网卡：虚拟网卡、VPN、蓝牙网络通常没有默认网关，
                // 以前"第一个 Up 的网卡"很容易把 172.17.x.x 这类虚拟地址当成主机 IP。
                string fallback = "";
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string ip = FirstIPv4(ni);
                    if (ip.Length == 0) continue;
                    if (HasGateway(ni)) { _ipCache = ip; _ipCacheAt = DateTime.Now; return ip; }
                    if (fallback.Length == 0) fallback = ip;
                }
                if (fallback.Length > 0) { _ipCache = fallback; _ipCacheAt = DateTime.Now; return fallback; }
            }
            catch { }
            _ipCache = "0.0.0.0";
            _ipCacheAt = DateTime.Now;
            return _ipCache;
        }

        static string FirstIPv4(NetworkInterface ni)
        {
            try
            {
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    string s = ua.Address.ToString();
                    if (s.StartsWith("127.") || s.StartsWith("169.254.")) continue;
                    return s;
                }
            }
            catch { }
            return "";
        }

        static bool HasGateway(NetworkInterface ni)
        {
            try
            {
                foreach (GatewayIPAddressInformation g in ni.GetIPProperties().GatewayAddresses)
                    if (g.Address != null && g.Address.ToString() != "0.0.0.0") return true;
            }
            catch { }
            return false;
        }

        public static bool PortListening(int port)
        {
            try
            {
                foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                    if (ep.Port == port) return true;
            }
            catch { }
            return false;
        }

        // 界面每秒刷新一次状态，每次都读文件既慢又容易被别处占用；
        // 这里缓存 1 秒，写入时立刻失效，行为对用户仍然是"改完就生效"。
        static DateTime _urlAt = DateTime.MinValue;
        static string _urlVal = "";

        public static string ReadPushUrl()
        {
            if ((DateTime.Now - _urlAt).TotalMilliseconds < 1000) return _urlVal;
            _urlAt = DateTime.Now;
            _urlVal = ReadPushUrlRaw();
            return _urlVal;
        }

        static string ReadPushUrlRaw()
        {
            try
            {
                if (!File.Exists(PushUrlFile)) return "";
                foreach (string raw in File.ReadAllLines(PushUrlFile))
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#")) continue;
                    return line;
                }
            }
            catch { }
            return "";
        }

        // 平台推流地址会原样进 ffmpeg 命令行，只做最基本的形式校验：
        // 必须是 rtmp/rtmps 地址、不能含引号（引号会把命令行参数截断）。
        public static bool IsUsablePushUrl(string url, out string why)
        {
            why = "";
            if (string.IsNullOrEmpty(url)) return false;
            string low = url.ToLowerInvariant();
            if (!low.StartsWith("rtmp://") && !low.StartsWith("rtmps://"))
            {
                why = "只支持 rtmp:// 或 rtmps:// 开头的地址";
                return false;
            }
            if (url.IndexOf('"') >= 0 || url.IndexOf('\r') >= 0 || url.IndexOf('\n') >= 0)
            {
                why = "地址里不能有引号或换行";
                return false;
            }
            return true;
        }

        public static void WritePushUrl(string url)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# 平台推流地址（含串流密钥）。抖音不用填，走直播伴侣。");
                sb.AppendLine("# 以 # 开头是注释；粘贴时不要带引号、不要留空格。");
                if (!string.IsNullOrEmpty(url)) sb.AppendLine(url.Trim());
                File.WriteAllText(PushUrlFile, sb.ToString(), new UTF8Encoding(true));
                _urlAt = DateTime.MinValue;   // 让缓存立刻失效
            }
            catch { }
        }

        public static void PublishTarget()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("SERVER : " + ServerUrl);
                sb.AppendLine("IPALT  : rtmp://" + LocalIp() + ":1935/live");
                sb.AppendLine("KEY    : " + StreamKey);
                sb.AppendLine("UPDATED: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                File.WriteAllText(PushTargetFile, sb.ToString(), Encoding.ASCII);
            }
            catch { }
        }

        public static long RecBytes()
        {
            if ((DateTime.Now - _recAt).TotalSeconds < 2) return _recVal;
            _recAt = DateTime.Now;
            long total = 0;
            try
            {
                if (!Directory.Exists(RecDir)) return _recVal;
                foreach (FileInfo f in new DirectoryInfo(RecDir).GetFiles("*.flv")) total += f.Length;
                _recVal = total;
            }
            catch { }
            return _recVal;
        }

        static DateTime _recAt = DateTime.MinValue;
        static long _recVal;

        // 由本机 IP 推断 /24 广播地址，换网段也不用改程序
        public static string BroadcastIp()
        {
            string ip = LocalIp();
            string[] parts = ip.Split('.');
            if (parts.Length == 4) return parts[0] + "." + parts[1] + "." + parts[2] + ".255";
            return "255.255.255.255";
        }
    }

    class Theme
    {
        public Color Bg, Card, Border, Text, Sub, Accent, OnAccent, Ok, Warn, Bad, LogBg, LogText, Hover;
        public bool HighContrast;

        // 界面每秒刷新状态都会问一次"现在是浅色还是深色"，每次都开注册表既慢又没必要；
        // 缓存 3 秒，用户切换系统主题最多 3 秒后跟上。
        static bool _light = true;
        static DateTime _lightAt = DateTime.MinValue;

        public static bool IsLight()
        {
            if ((DateTime.Now - _lightAt).TotalSeconds < 3) return _light;
            _lightAt = DateTime.Now;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v is int) { _light = ((int)v) != 0; return _light; }
                    }
                }
            }
            catch { }
            _light = true;
            return _light;
        }

        public static Theme Create()
        {
            // 系统开了高对比度主题时，硬编码的浅/深配色会和用户的辅助设置打架：
            // 直接改用系统色，保证对比度由系统保证。
            if (SystemInformation.HighContrast)
            {
                return new Theme
                {
                    HighContrast = true,
                    Bg = SystemColors.Window,
                    Card = SystemColors.Window,
                    Border = SystemColors.ControlDark,
                    Text = SystemColors.WindowText,
                    Sub = SystemColors.WindowText,
                    Accent = SystemColors.Highlight,
                    OnAccent = SystemColors.HighlightText,
                    Ok = SystemColors.WindowText,
                    Warn = SystemColors.WindowText,
                    Bad = SystemColors.WindowText,
                    LogBg = SystemColors.Window,
                    LogText = SystemColors.WindowText,
                    Hover = SystemColors.Control
                };
            }
            if (IsLight())
            {
                return new Theme
                {
                    Bg = Color.FromArgb(244, 245, 247),
                    Card = Color.FromArgb(255, 255, 255),
                    Border = Color.FromArgb(223, 226, 231),
                    Text = Color.FromArgb(24, 26, 30),
                    Sub = Color.FromArgb(106, 111, 120),
                    Accent = Color.FromArgb(43, 106, 233),
                    OnAccent = Color.White,
                    Ok = Color.FromArgb(22, 145, 82),
                    Warn = Color.FromArgb(190, 118, 8),
                    Bad = Color.FromArgb(198, 56, 56),
                    LogBg = Color.FromArgb(250, 250, 252),
                    LogText = Color.FromArgb(58, 61, 67),
                    Hover = Color.FromArgb(236, 239, 244)
                };
            }
            return new Theme
            {
                Bg = Color.FromArgb(29, 30, 33),
                Card = Color.FromArgb(42, 44, 48),
                Border = Color.FromArgb(60, 63, 69),
                Text = Color.FromArgb(236, 237, 239),
                Sub = Color.FromArgb(158, 163, 170),
                Accent = Color.FromArgb(92, 156, 255),
                OnAccent = Color.FromArgb(14, 16, 20),
                Ok = Color.FromArgb(84, 201, 133),
                Warn = Color.FromArgb(232, 172, 74),
                Bad = Color.FromArgb(240, 110, 110),
                LogBg = Color.FromArgb(23, 24, 27),
                LogText = Color.FromArgb(198, 202, 208),
                Hover = Color.FromArgb(54, 57, 62)
            };
        }
    }

    static class Obs
    {
        static DateTime _vcAt = DateTime.MinValue;
        static bool _vcVal;
        static DateTime _procAt = DateTime.MinValue;
        static bool _procVal;

        public static bool Running()
        {
            if ((DateTime.Now - _procAt).TotalMilliseconds < 1200) return _procVal;
            _procAt = DateTime.Now;
            try { _procVal = Process.GetProcessesByName("obs64").Length > 0; }
            catch { _procVal = false; }
            return _procVal;
        }

        public static bool VirtualCamOn()
        {
            // 一秒一刷的情况下不要每次都整读日志，1.5 秒缓存
            if ((DateTime.Now - _vcAt).TotalMilliseconds < 1500) return _vcVal;
            _vcAt = DateTime.Now;
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"obs-studio\logs");
                if (!Directory.Exists(dir)) { _vcVal = false; return false; }
                FileInfo latest = null;
                foreach (FileInfo f in new DirectoryInfo(dir).GetFiles("*.txt"))
                    if (latest == null || f.LastWriteTimeUtc > latest.LastWriteTimeUtc) latest = f;
                if (latest == null) { _vcVal = false; return false; }

                int start = -1, stop = -1, i = 0;
                using (FileStream fs = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.IndexOf("Virtual Camera Start", StringComparison.OrdinalIgnoreCase) >= 0) start = i;
                        if (line.IndexOf("Virtual Camera End", StringComparison.OrdinalIgnoreCase) >= 0) stop = i;
                        i++;
                    }
                }
                _vcVal = start >= 0 && start > stop;
                return _vcVal;
            }
            catch { return _vcVal; }
        }
    }

    class RelayEngine
    {
        Process _proc;
        bool _want;
        readonly object _lock = new object();
        readonly object _logLock = new object();

        public DateTime StartedAt = DateTime.MinValue;      // 本次"手动启动"的时间，自动重启不清零
        public DateTime ProcessStartedAt = DateTime.MinValue; // 当前这个 ffmpeg 进程的启动时间
        public double Fps;
        public double Kbps;
        public DateTime LastFrame = DateTime.MinValue;
        public bool InputConnected;
        public string LastError = "";
        int _restarts;          // 连续自动重启次数，收到画面后清零，用于退避
        long _logBytes = -1;
        DateTime _capWarnAt = DateTime.MinValue;

        public event Action<string> LogLine;

        public TimeSpan Uptime
        {
            get
            {
                if (!Running || StartedAt == DateTime.MinValue) return TimeSpan.Zero;
                TimeSpan t = DateTime.Now - StartedAt;
                return t.TotalMilliseconds < 0 ? TimeSpan.Zero : t;
            }
        }

        public string LogPath { get { return P.RelayLog; } }

        public void ClearLastError() { LastError = ""; }

        public bool Running
        {
            get
            {
                Process p = _proc;
                try { return p != null && !p.HasExited; }
                catch { return false; }
            }
        }

        public bool Streaming
        {
            get { return Running && (DateTime.Now - LastFrame).TotalSeconds < 3.0; }
        }

        public string ModeText
        {
            get { return string.IsNullOrEmpty(P.ReadPushUrl()) ? "本地录像" : "录像 + 转发到平台"; }
        }

        void Emit(string text, bool stamp)
        {
            string line = stamp ? ("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + text) : text;
            try
            {
                Directory.CreateDirectory(P.LogDir);
                byte[] bytes = new UTF8Encoding(false).GetBytes(line + "\r\n");
                // stderr/stdout 是两条独立线程，界面线程也会写日志。
                // 以前每次 File.AppendAllText，撞车时抛 IOException 被吞掉，日志就缺行；
                // 现在统一走一把锁 + 追加流，并顺带用字节数判断滚动，不再每次 stat 文件。
                lock (_logLock)
                {
                    using (FileStream fs = new FileStream(P.RelayLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        fs.Write(bytes, 0, bytes.Length);
                    if (_logBytes < 0) _logBytes = 0;
                    _logBytes += bytes.Length;
                }
            }
            catch { }
            Action<string> h = LogLine;
            if (h != null) { try { h(line); } catch { } }
        }

        public void Note(string text) { Emit(text, true); }

        void RollLogIfBig()
        {
            try
            {
                if (_logBytes < 0)
                {
                    FileInfo fi = new FileInfo(P.RelayLog);
                    _logBytes = fi.Exists ? fi.Length : 0;
                }
                if (_logBytes <= 16L * 1024L * 1024L) return;
                lock (_logLock)
                {
                    string bak = P.RelayLog + ".1";
                    try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                    try { File.Move(P.RelayLog, bak); } catch { }
                    _logBytes = 0;
                }
            }
            catch { }
        }

        void CleanupTiny()
        {
            try
            {
                if (!Directory.Exists(P.RecDir)) return;
                foreach (FileInfo f in new DirectoryInfo(P.RecDir).GetFiles("relay_*.flv"))
                {
                    try { if (f.Length < P.TinyBytes) f.Delete(); }
                    catch { }
                }
            }
            catch { }
        }

        public bool Start(out string error)
        {
            error = null;
            lock (_lock)
            {
                if (Running) return true;
                if (!File.Exists(P.Ffmpeg))
                {
                    error = "程序目录不完整：找不到 bin\\ffmpeg.exe。请把整个「双机直播」文件夹一起拷贝。";
                    return false;
                }
                if (P.PortListening(P.RelayPort))
                {
                    error = "1935 端口已被占用，ffmpeg 起不来。常见原因：上次残留的 ffmpeg.exe（"
                          + "任务管理器里结束它即可），或别的直播软件/网页插件正在用 1935。"
                          + "清理后重试；实在找不出占用者就重启电脑。";
                    return false;
                }

                Directory.CreateDirectory(P.RecDir);
                Directory.CreateDirectory(P.LogDir);
                RollLogIfBig();
                CleanupTiny();
                CleanupRec();          // 上次退出时可能已经超限，先清一次再开录
                P.PublishTarget();

                _restarts = 0;
                StartedAt = DateTime.Now;   // 会话计时从"手动启动"开始，自动重连不归零
                _want = true;
                try
                {
                    StartProcess();
                    return true;
                }
                catch (Exception ex)
                {
                    _want = false;
                    StartedAt = DateTime.MinValue;
                    error = "启动 ffmpeg 失败：" + ex.Message;
                    return false;
                }
            }
        }

        void StartProcess()
        {
            string url = P.ReadPushUrl();
            if (url.Length > 0)
            {
                string why;
                if (!P.IsUsablePushUrl(url, out why))
                {
                    Emit("平台地址不可用（" + why + "），本次只做本地录像：" + url, true);
                    url = "";
                }
            }
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            StringBuilder a = new StringBuilder();
            a.Append("-hide_banner -nostdin -loglevel info -listen 1 -i \"").Append(P.RelayInputUrl).Append("\" ");
            // 录像始终保留：以前"有平台地址就只转发"，平台那边一断就什么都没留下，
            // 而界面/文档一直说"中继 + 落盘 + 本机监看"是同时做的。现在三路输出写在一起。
            a.Append("-c copy -f flv \"").Append(Path.Combine(P.RecDir, "relay_" + stamp + ".flv")).Append("\" ");
            if (url.Length > 0)
                a.Append("-c copy -f flv -flvflags no_duration_filesize \"").Append(url).Append("\" ");
            // 只保留本机回环这一路。实测：再挂 12346 或往局域网发广播/多播，会让
            // 本机网卡侧 UDP 发送阻塞，反压 RTMP 接收，A 端被迫丢帧（帧率掉到 12、码率掉到 1.9M）
            a.Append("-c copy -f mpegts \"udp://127.0.0.1:12345?pkt_size=1316\"");

            ProcessStartInfo si = new ProcessStartInfo(P.Ffmpeg, a.ToString());
            si.UseShellExecute = false;
            si.CreateNoWindow = true;
            si.RedirectStandardInput = true;
            si.RedirectStandardError = true;
            si.RedirectStandardOutput = true;
            si.WorkingDirectory = P.Root;
            si.StandardErrorEncoding = Encoding.UTF8;
            si.StandardOutputEncoding = Encoding.UTF8;

            Process p = new Process();
            p.StartInfo = si;
            p.EnableRaisingEvents = true;
            p.Exited += OnExited;
            p.ErrorDataReceived += OnData;
            p.OutputDataReceived += OnData;
            p.Start();
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();

            _proc = p;
            ProcessStartedAt = DateTime.Now;   // 只记进程启动时间；会话时长由 Start() 负责，重连不清零
            Fps = 0; Kbps = 0;
            LastFrame = DateTime.MinValue;
            InputConnected = false;
            LastError = "";

            Emit("中继已启动（" + (url.Length > 0 ? "录像 + 转发到平台" : "本地录像")
                 + "，PID " + p.Id + "），监听 1935，本机监看就绪", true);
        }

        void OnData(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            string line = e.Data;

            if (line.IndexOf("Input #0", StringComparison.Ordinal) >= 0) InputConnected = true;
            if (line.IndexOf("Error opening input", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("Cannot open connection", StringComparison.Ordinal) >= 0)
                LastError = "推流端连接异常：" + line.Trim();

            Match m = Regex.Match(line,
                @"frame=\s*(\d+)\s+fps=\s*([0-9.]+).*?bitrate=\s*([0-9.]+)kbits/s");
            if (m.Success)
            {
                double f, k;
                if (double.TryParse(m.Groups[2].Value, out f)) Fps = f;
                if (double.TryParse(m.Groups[3].Value, out k)) Kbps = k;
                LastFrame = DateTime.Now;
                InputConnected = true;
                LastError = "";
                _restarts = 0;   // 已经有画面了，退避计数清零
            }
            Emit(line, false);
        }

        void OnExited(object sender, EventArgs e)
        {
            _proc = null;
            Fps = 0; Kbps = 0; LastFrame = DateTime.MinValue; InputConnected = false;
            bool want;
            lock (_lock) { want = _want; }
            if (!want) return;

            // 退避：连续失败时 3s → 6s → 12s → 24s → 30s 封顶。
            // 以前固定 3 秒无限重启，端口被别的程序占着时每秒刷屏、CPU 也跟着抖。
            int n = _restarts;
            if (n > 4) n = 4;
            int delayMs = 3000 * (1 << n);
            if (delayMs > 30000) delayMs = 30000;
            _restarts++;

            Emit("ffmpeg 退出（或无输入被关闭），" + (delayMs / 1000) + " 秒后自动重启"
                 + (_restarts > 1 ? "（本次连续第 " + _restarts + " 次）" : ""), true);

            Thread t = new Thread(delegate ()
            {
                int slept = 0;
                while (slept < delayMs)
                {
                    Thread.Sleep(200);
                    slept += 200;
                    bool stillWant;
                    lock (_lock) { stillWant = _want; }
                    if (!stillWant) return;   // 用户中途点了停止，不再重启
                }
                bool want2;
                lock (_lock) { want2 = _want; }
                if (want2)
                {
                    try { lock (_lock) { if (!Running) { CleanupRec(); StartProcess(); } } }
                    catch (Exception ex) { LastError = "自动重启失败：" + ex.Message; }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public void Stop()
        {
            lock (_lock)
            {
                _want = false;
                Process p = _proc;
                _proc = null;
                if (p != null)
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
                Fps = 0; Kbps = 0; LastFrame = DateTime.MinValue; InputConnected = false;
            }
            // 等端口真正释放，避免刚停就点启动被"端口占用"挡住。
            // 只等 1.2 秒：ffmpeg 被 kill 后端口基本立刻回收，等太久会把界面卡住。
            for (int i = 0; i < 8; i++)
            {
                if (!P.PortListening(P.RelayPort)) break;
                Thread.Sleep(150);
            }
            Emit("已手动停止中继", true);
        }

        // 定时维护：日志超限就滚动、录像超限就清旧（长直播时日志不能只在启动时检查）
        public void Maintenance()
        {
            RollLogIfBig();
            CleanupRec();
        }

        public string CleanupRec()
        {
            try
            {
                if (!Directory.Exists(P.RecDir)) return null;
                List<FileInfo> files = new DirectoryInfo(P.RecDir).GetFiles("relay_*.flv")
                    .OrderBy(delegate (FileInfo f) { return f.LastWriteTimeUtc; }).ToList();
                if (files.Count == 0) return null;

                // 最新那个文件正在被 ffmpeg 写，不能删；但也不能像以前那样直接 return，
                // 否则"只有一个文件且已经超过 10GB"时永远不处理，盘满以后 ffmpeg 写失败，
                // 触发自动重启，重启又立刻写失败，形成死循环。
                long total = 0;
                foreach (FileInfo f in files) total += f.Length;
                string removed = null;
                while (total > P.CapBytes && files.Count > 1)
                {
                    FileInfo old = files[0];
                    long len = old.Length;
                    try { old.Delete(); }
                    catch { break; }
                    files.RemoveAt(0);
                    total -= len;
                    removed = old.Name;
                    Emit("录像超过 10GB，已删除最旧文件 " + old.Name, true);
                }

                if (total > P.CapBytes)
                {
                    // 只剩当前文件还超限：提示用户手工处理，别假装已经清理好了
                    if ((DateTime.Now - _capWarnAt).TotalMinutes >= 10)
                    {
                        _capWarnAt = DateTime.Now;
                        Emit("当前录像文件已超过 10GB（正在写入，不自动删除）。"
                             + "请结束直播后手工清理 " + P.RecDir, true);
                    }
                }
                return removed;
            }
            catch { return null; }
        }
    }

    class InputDialog : Form
    {
        TextBox _box;

        public static string Prompt(string title, string label, string initial)
        {
            using (InputDialog d = new InputDialog())
            {
                float sc = DpiScale.Factor();
                if (sc < 0.7f || sc > 5f) sc = 1f;
                Func<int, int> S = delegate (int v) { return (int)Math.Round(v * sc); };

                d.Text = title;
                d.ClientSize = new Size(S(600), S(200));
                d.FormBorderStyle = FormBorderStyle.FixedDialog;
                d.StartPosition = FormStartPosition.CenterScreen;
                d.MaximizeBox = false;
                d.MinimizeBox = false;
                d.Font = new Font("Microsoft YaHei UI", 9F);

                Theme th = Theme.Create();
                d.BackColor = th.Bg;

                Label lb = new Label();
                lb.Text = label;
                lb.SetBounds(S(18), S(16), S(564), S(48));
                lb.ForeColor = th.Text;
                d.Controls.Add(lb);

                d._box = new TextBox();
                d._box.SetBounds(S(18), S(72), S(564), S(28));
                d._box.Text = initial ?? "";
                d._box.BackColor = th.Card;
                d._box.ForeColor = th.Text;
                d._box.BorderStyle = BorderStyle.FixedSingle;
                d.Controls.Add(d._box);

                Button ok = new Button();
                ok.Text = "保存";
                ok.SetBounds(S(384), S(120), S(96), S(34));
                ok.FlatStyle = FlatStyle.Flat;
                ok.FlatAppearance.BorderColor = th.Border;
                ok.BackColor = th.Accent;
                ok.ForeColor = th.OnAccent;
                ok.DialogResult = DialogResult.OK;
                d.Controls.Add(ok);

                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.SetBounds(S(488), S(120), S(96), S(34));
                cancel.FlatStyle = FlatStyle.Flat;
                cancel.FlatAppearance.BorderColor = th.Border;
                cancel.BackColor = th.Card;
                cancel.ForeColor = th.Text;
                cancel.DialogResult = DialogResult.Cancel;
                d.Controls.Add(cancel);

                d.AcceptButton = ok;
                d.CancelButton = cancel;

                return d.ShowDialog() == DialogResult.OK ? d._box.Text.Trim() : null;
            }
        }
    }

    // 选监看用的播放器：内置 VLC 优先，也列出本机已装的其它播放器，或手动指定 exe
    class PlayerPicker : Form
    {
        ComboBox _box;
        float _sc = 1f;

        int S(int v) { return (int)Math.Round(v * _sc); }

        static readonly string[] Known =
        {
            @"player\vlc\vlc.exe",
            @"C:\Program Files\VideoLAN\VLC\vlc.exe",
            @"C:\Program Files (x86)\VideoLAN\VLC\vlc.exe",
            @"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe",
            @"C:\Program Files\PotPlayer\PotPlayerMini64.exe",
            @"C:\Program Files (x86)\PotPlayer\PotPlayerMini64.exe",
            @"C:\Program Files\MPC-HC\mpc-hc64.exe",
            @"C:\Program Files\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe",
            @"C:\Program Files\KMPlayer 64X\KMPlayer64.exe"
        };

        public PlayerPicker()
        {
            _sc = DpiScale.Factor();
            if (_sc < 0.7f || _sc > 5f) _sc = 1f;

            AutoScaleMode = AutoScaleMode.None;
            Text = "选择监看播放器";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(S(560), S(206));
            Font = new Font("Microsoft YaHei UI", 9F);

            Label t = new Label();
            t.AutoSize = false;
            t.Text = "监看地址 " + P.LocalUrl + "，用哪个播放器打开？";
            t.SetBounds(S(18), S(16), S(520), S(22));
            Controls.Add(t);

            _box = new ComboBox();
            _box.DropDownStyle = ComboBoxStyle.DropDownList;
            _box.SetBounds(S(18), S(48), S(416), S(26));
            Controls.Add(_box);
            Fill();

            Button browse = new Button();
            browse.Text = "浏览…";
            browse.SetBounds(S(444), S(48), S(96), S(28));
            browse.Click += delegate
            {
                using (OpenFileDialog o = new OpenFileDialog())
                {
                    o.Filter = "可执行文件 (*.exe)|*.exe";
                    o.Title = "选择监看用的播放器";
                    if (o.ShowDialog(this) == DialogResult.OK)
                    {
                        if (!_box.Items.Contains(o.FileName)) _box.Items.Add(o.FileName);
                        _box.SelectedItem = o.FileName;
                    }
                }
            };
            Controls.Add(browse);

            Label tip = new Label();
            tip.AutoSize = false;
            tip.Text = "内置 VLC 随程序附带，兼容性最好，不确定就选第一项。选择会记住，下次直接启动。";
            tip.ForeColor = SystemColors.GrayText;
            tip.SetBounds(S(18), S(88), S(520), S(22));
            Controls.Add(tip);

            Button ok = new Button();
            ok.Text = "确定";
            ok.SetBounds(S(340), S(146), S(96), S(32));
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { Commit(); };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.SetBounds(S(444), S(146), S(96), S(32));
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }

        void Fill()
        {
            string cur = null;
            try { if (File.Exists(P.MonitorIni)) cur = File.ReadAllText(P.MonitorIni, Encoding.UTF8).Trim(); }
            catch { }

            foreach (string rel in Known)
            {
                string full = rel.StartsWith("player") ? Path.Combine(P.Root, rel) : rel;
                if (File.Exists(full) && !_box.Items.Contains(full)) _box.Items.Add(full);
            }
            if (!string.IsNullOrEmpty(cur) && File.Exists(cur) && !_box.Items.Contains(cur)) _box.Items.Add(cur);
            if (_box.Items.Count == 0 && File.Exists(P.VlcExe)) _box.Items.Add(P.VlcExe);

            if (_box.Items.Count > 0)
            {
                int i = 0;
                if (!string.IsNullOrEmpty(cur))
                {
                    int k = _box.Items.IndexOf(cur);
                    if (k >= 0) i = k;
                }
                _box.SelectedIndex = i;
            }
        }

        void Commit()
        {
            string picked = _box.SelectedItem as string;
            if (string.IsNullOrEmpty(picked)) return;
            try { File.WriteAllText(P.MonitorIni, picked, Encoding.UTF8); } catch { }
        }
    }

    // 程序路径设置：OBS / 直播伴侣。换机器就靠这个指过去，不用改源码重编译
    class SettingsDialog : Form
    {
        TextBox _obs, _mate;
        float _sc = 1f;

        int S(int v) { return (int)Math.Round(v * _sc); }

        public SettingsDialog()
        {
            _sc = DpiScale.Factor();
            if (_sc < 0.7f || _sc > 5f) _sc = 1f;

            AutoScaleMode = AutoScaleMode.None;
            Text = "程序路径设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(S(660), S(240));
            Font = new Font("Microsoft YaHei UI", 9F);

            Label tip = new Label();
            tip.AutoSize = false;
            tip.Text = "换机器或装在别处时，在这里指过去就行，会记住。\r\n这台机器没装就留空，程序不会崩，只是对应功能用不了。";
            tip.ForeColor = SystemColors.GrayText;
            tip.SetBounds(S(18), S(12), S(624), S(40));
            Controls.Add(tip);

            Label lo = new Label();
            lo.AutoSize = false;
            lo.Text = "OBS";
            lo.SetBounds(S(18), S(62), S(68), S(24));
            Controls.Add(lo);

            _obs = new TextBox();
            _obs.SetBounds(S(90), S(60), S(470), S(26));
            _obs.Text = P.IniRead("OBS");
            Controls.Add(_obs);

            Button bo = new Button();
            bo.Text = "浏览…";
            bo.SetBounds(S(568), S(58), S(74), S(30));
            bo.Click += delegate { BrowseInto(_obs, "选择 obs64.exe"); };
            Controls.Add(bo);

            Label lm = new Label();
            lm.AutoSize = false;
            lm.Text = "直播伴侣";
            lm.SetBounds(S(18), S(102), S(68), S(24));
            Controls.Add(lm);

            _mate = new TextBox();
            _mate.SetBounds(S(90), S(100), S(470), S(26));
            _mate.Text = P.IniRead("Mate");
            Controls.Add(_mate);

            Button bm = new Button();
            bm.Text = "浏览…";
            bm.SetBounds(S(568), S(98), S(74), S(30));
            bm.Click += delegate { BrowseInto(_mate, "选择 直播伴侣 Launcher.exe"); };
            Controls.Add(bm);

            Button auto = new Button();
            auto.Text = "自动检测";
            auto.SetBounds(S(18), S(146), S(110), S(32));
            auto.Click += delegate { AutoDetect(); };
            Controls.Add(auto);

            Button ok = new Button();
            ok.Text = "确定";
            ok.SetBounds(S(444), S(190), S(96), S(32));
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { Commit(); };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.SetBounds(S(548), S(190), S(96), S(32));
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }

        void BrowseInto(TextBox box, string title)
        {
            using (OpenFileDialog o = new OpenFileDialog())
            {
                o.Filter = "可执行文件 (*.exe)|*.exe";
                o.Title = title;
                try
                {
                    if (!string.IsNullOrEmpty(box.Text) && File.Exists(box.Text))
                        o.InitialDirectory = Path.GetDirectoryName(box.Text);
                }
                catch { }
                if (o.ShowDialog(this) == DialogResult.OK) box.Text = o.FileName;
            }
        }

        void AutoDetect()
        {
            string o = P.AutoFindObs();
            string m = P.AutoFindMate();
            if (o.Length > 0) _obs.Text = o;
            if (m.Length > 0) _mate.Text = m;

            if (o.Length == 0 && m.Length == 0)
                MessageBox.Show(this, "常见位置都没找到，请点「浏览…」手动指定 exe。", "自动检测",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                MessageBox.Show(this,
                    (o.Length > 0 ? "OBS：" + o : "OBS：没找到") + "\r\n" +
                    (m.Length > 0 ? "直播伴侣：" + m : "直播伴侣：没找到"),
                    "自动检测", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void Commit()
        {
            P.IniWrite("OBS", _obs.Text.Trim());
            P.IniWrite("Mate", _mate.Text.Trim());
            P.ResetToolCache();
        }
    }

    // ================================================================
    // ffmpeg 自动安装
    //
    // 换一台电脑、只拷了 exe 的时候，bin 目录里不会有 ffmpeg，中继起不来。
    // 这里让程序自己下载并装好，用户不用去官网找、不用配环境变量。
    // 装的位置就是本程序自己的 bin\ffmpeg.exe，不碰系统任何地方，
    // 删程序目录就等于完全卸载。
    //
    // 下载源怎么选的（本机实测，不是抄来的列表）：
    //   gyan.dev（ffmpeg 官方 Windows 构建站） 113 MB，实测 0.01 MB/s → 要 170 分钟，废弃
    //   GitHub BtbN 构建                       196 MB，连接直接超时，国内基本不可用
    //   淘宝镜像 npm 包（@ffmpeg-installer）    21 MB，实测 16 MB/s → 1.3 秒下完
    // 所以首选淘宝镜像，npm 官方源第二，gyan.dev 只做最后兜底。
    // 这个包里的 ffmpeg 是 2018 年的构建，但本程序只做 -c copy 转封装，
    // 实测 720p/2.8 Mbps 转发正常，够用。
    // ================================================================
    static class FfmpegInstaller
    {
        class Source
        {
            public string Name;
            public string Url;
            public bool Zip;        // true = zip 包，false = tar.gz（npm 包）
            public string SizeText;
            public string Entry;    // 包内要找的成员名
        }

        static readonly Source[] Sources = new Source[]
        {
            new Source {
                Name  = "淘宝镜像（国内最快）",
                Url   = "https://registry.npmmirror.com/@ffmpeg-installer/win32-x64/-/win32-x64-4.1.0.tgz",
                Zip   = false, SizeText = "21 MB", Entry = "ffmpeg.exe" },
            new Source {
                Name  = "npm 官方源",
                Url   = "https://registry.npmjs.org/@ffmpeg-installer/win32-x64/-/win32-x64-4.1.0.tgz",
                Zip   = false, SizeText = "21 MB", Entry = "ffmpeg.exe" },
            new Source {
                Name  = "gyan.dev 官方构建（国内很慢，兜底）",
                Url   = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
                Zip   = true,  SizeText = "114 MB", Entry = "/bin/ffmpeg.exe" }
        };

        public static bool Missing()
        {
            try { return !File.Exists(P.Ffmpeg); }
            catch { return true; }
        }

        // 界面调用这个：弹下载窗口，装好返回 true，失败时 error 里有原因和手动办法
        public static bool Install(IWin32Window owner, out string error)
        {
            bool ok;
            using (DownloadForm d = new DownloadForm())
            {
                d.ShowDialog(owner);
                ok = d.Success;
                error = ok ? "" : d.Error;
            }
            // 用户直接点 X 关掉窗口时 d.Error 还是空的，以前会把空字符串弹成空对话框
            if (!ok && string.IsNullOrEmpty(error))
                error = "安装窗口已关闭，ffmpeg 没有安装。\r\n\r\n"
                      + "可以再点一次「启动中继」重新安装，或按提示手工把 ffmpeg.exe 放进 bin 目录。";
            return ok;
        }

        // 干活的部分：下载 → 解出 ffmpeg.exe → 试跑校验 → 换成正式文件名
        internal static bool InstallCore(DownloadForm ui, out string error)
        {
            error = "";
            string binDir = Path.GetDirectoryName(P.Ffmpeg);
            string dlFile = Path.Combine(binDir, "ffmpeg.download");
            string tmpExe = Path.Combine(binDir, "ffmpeg.new.exe");
            StringBuilder fails = new StringBuilder();

            try { Directory.CreateDirectory(binDir); }
            catch (Exception ex) { error = "建不了 bin 目录：" + ex.Message; return false; }

            // 老系统默认可能只开 TLS 1.0，https 会直接握手失败，这里强制 1.2
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            catch { }

            // 取消或出错时统一清场：bin 目录里不能留半个下载包、半个 exe
            Action wipe = delegate
            {
                try { if (File.Exists(tmpExe)) File.Delete(tmpExe); } catch { }
                try { if (File.Exists(dlFile)) File.Delete(dlFile); } catch { }
            };

            foreach (Source s in Sources)
            {
                if (ui.Cancelled) { wipe(); error = "已取消安装。"; return false; }

                try
                {
                    ui.Status = "正在连接 " + s.Name + " …";
                    ui.Percent = 0;
                    ui.Detail = "";
                    Download(s, dlFile, ui);

                    // 下载完到落盘之间用户可能已经点了取消，每跨一步都再确认一次。
                    // 之前只在下载后查一次，结果"解压时才点取消"会被忽略，而且会误报失败。
                    if (ui.Cancelled) { wipe(); error = "已取消安装。"; return false; }

                    ui.Status = "正在从压缩包里解出 ffmpeg.exe …";
                    ui.Percent = 1000;
                    ui.Detail = "";

                    bool got = s.Zip
                        ? ExtractZip(dlFile, s.Entry, tmpExe)
                        : ExtractTarGz(dlFile, s.Entry, tmpExe);
                    if (!got) throw new Exception("包里没找到 ffmpeg.exe，包结构可能变了");
                    if (ui.Cancelled) { wipe(); error = "已取消安装。"; return false; }

                    // 解出来的东西也要看一眼体积：几百 KB 的"ffmpeg.exe"肯定不是真的，
                    // 别只靠 -version 试跑（被截断的 PE 有时能启动但仍不可用）。
                    FileInfo tmpInfo = new FileInfo(tmpExe);
                    if (!tmpInfo.Exists || tmpInfo.Length < 5L * 1024L * 1024L)
                        throw new Exception("解出来的 ffmpeg.exe 体积异常（"
                            + (tmpInfo.Exists ? (tmpInfo.Length / 1024) + " KB" : "文件不存在") + "）");

                    ui.Status = "正在校验解出来的 ffmpeg 能不能跑 …";
                    if (!Verify(tmpExe)) throw new Exception("解出来的 ffmpeg 无法运行（文件损坏或不是 64 位）");
                    if (ui.Cancelled) { wipe(); error = "已取消安装。"; return false; }

                    // 替换时先改名保留旧的，新文件 Move 失败还能还原回去。
                    // 以前是"先 Delete 旧的再 Move"，Move 一失败就彻底没有 ffmpeg 了。
                    if (File.Exists(P.Ffmpeg))
                    {
                        string oldExe = P.Ffmpeg + ".old";
                        try { if (File.Exists(oldExe)) File.Delete(oldExe); } catch { }
                        try { File.Move(P.Ffmpeg, oldExe); }
                        catch { throw new Exception("旧的 ffmpeg.exe 删不掉，可能正被占用，先把中继停掉再试"); }
                        try { File.Move(tmpExe, P.Ffmpeg); }
                        catch (Exception mv)
                        {
                            try { File.Move(oldExe, P.Ffmpeg); } catch { }
                            throw new Exception("替换 ffmpeg.exe 失败：" + mv.Message);
                        }
                        try { File.Delete(oldExe); } catch { }
                    }
                    else
                    {
                        File.Move(tmpExe, P.Ffmpeg);   // 落到这一步就算装好了，之后不再响应取消
                    }

                    try { File.Delete(dlFile); } catch { }
                    long mb = new FileInfo(P.Ffmpeg).Length / (1024 * 1024);
                    ui.Status = "安装完成";
                    ui.Detail = "bin\\ffmpeg.exe  " + mb + " MB";
                    error = "";
                    return true;
                }
                catch (OperationCanceledException)
                {
                    wipe();
                    error = "已取消安装。";
                    return false;
                }
                catch (Exception ex)
                {
                    // 取消时 Abort 会抛 WebException，别当成"这个源坏了"记一笔
                    if (ui.Cancelled) { wipe(); error = "已取消安装。"; return false; }
                    fails.Append("· " + s.Name + "：" + Short(ex.Message) + "\r\n");
                    wipe();
                }
            }

            error = "自动安装没成功，三个源都试过了：\r\n" + fails.ToString()
                  + "\r\n手动解决（任选一种，都不难）：\r\n"
                  + "1）从另一台装好的电脑，把整个「双机直播」文件夹拷过来（里面有 bin\\ffmpeg.exe）；\r\n"
                  + "2）浏览器打开下面这个地址下载，用 7-Zip 或 WinRAR 解开，\r\n"
                  + "   把里面的 ffmpeg.exe 放到本程序的 bin 目录下，文件名保持 ffmpeg.exe：\r\n"
                  + "   https://registry.npmmirror.com/@ffmpeg-installer/win32-x64/-/win32-x64-4.1.0.tgz";
            return false;
        }

        static void Download(Source s, string dest, DownloadForm ui)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(s.Url);
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DualPcLiveAssistant";
            req.Timeout = 20000;            // 连上要多久
            req.ReadWriteTimeout = 30000;   // 中途卡住多久算断
            req.AllowAutoRedirect = true;
            ui.Current = req;               // 让"取消"能直接 Abort，不用等超时

            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    long total = resp.ContentLength;
                    using (Stream rs = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(dest, FileMode.Create, FileAccess.Write,
                                                          FileShare.None, 131072))
                    {
                        byte[] buf = new byte[131072];
                        long got = 0;
                        Stopwatch sw = Stopwatch.StartNew();
                        while (true)
                        {
                            if (ui.Cancelled) throw new OperationCanceledException();
                            int n = rs.Read(buf, 0, buf.Length);
                            if (n <= 0) break;
                            fs.Write(buf, 0, n);
                            got += n;
                            ui.UpdateProgress(got, total, sw.Elapsed.TotalSeconds);
                        }
                        if (ui.Cancelled) throw new OperationCanceledException();
                        if (total > 0 && got < total)
                            throw new Exception("下载不完整（只收到 " + (got / 1048576) + " MB）");
                        if (got < 1024 * 1024)
                            throw new Exception("下到的文件太小（" + got + " 字节），不像安装包");
                    }
                }
            }
            finally
            {
                ui.Current = null;
            }
        }

        // 试跑一次 ffmpeg -version，能打印版本号才算真的可用。
        // 用异步事件收集输出：先 ReadToEnd(stdout) 再 ReadToEnd(stderr) 在两边都有输出时
        // 会把管道缓冲区填满，形成互相等待的死锁（ffmpeg 的 banner 恰好走 stderr）。
        static bool Verify(string exe)
        {
            try
            {
                ProcessStartInfo si = new ProcessStartInfo(exe, "-version");
                si.UseShellExecute = false;
                si.CreateNoWindow = true;
                si.RedirectStandardOutput = true;
                si.RedirectStandardError = true;

                StringBuilder all = new StringBuilder();
                using (Process p = new Process())
                {
                    p.StartInfo = si;
                    DataReceivedEventHandler sink = delegate (object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (all) all.AppendLine(e.Data);
                    };
                    p.OutputDataReceived += sink;
                    p.ErrorDataReceived += sink;
                    if (!p.Start()) return false;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return false; }
                    p.WaitForExit();
                    string text;
                    lock (all) text = all.ToString();
                    return p.ExitCode == 0 &&
                           text.IndexOf("ffmpeg version", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        // ---- tar.gz 解压：只认 ustar 头，够读 npm 的包 ----
        static string CStr(byte[] b, int off, int len)
        {
            int end = off;
            while (end < off + len && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, off, end - off);
        }

        static long Octal(byte[] b, int off, int len)
        {
            string s = Encoding.ASCII.GetString(b, off, len).Trim('\0', ' ');
            if (s.Length == 0) return 0;
            try { return Convert.ToInt64(s, 8); }
            catch { return 0; }
        }

        static bool ReadExact(Stream s, byte[] buf, int len)
        {
            int got = 0;
            while (got < len)
            {
                int n = s.Read(buf, got, len - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        static void SkipExact(Stream s, long len)
        {
            byte[] buf = new byte[8192];
            long left = len;
            while (left > 0)
            {
                int n = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
                if (n <= 0) return;
                left -= n;
            }
        }

        static bool ExtractTarGz(string tgz, string wantSuffix, string dest)
        {
            using (FileStream fs = new FileStream(tgz, FileMode.Open, FileAccess.Read))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                byte[] hdr = new byte[512];
                while (true)
                {
                    if (!ReadExact(gz, hdr, 512)) return false;

                    bool allZero = true;
                    for (int i = 0; i < 512; i++) if (hdr[i] != 0) { allZero = false; break; }
                    if (allZero) return false;      // 两个全零块表示结束

                    string name = CStr(hdr, 0, 100).Replace('\\', '/');
                    long size = Octal(hdr, 124, 12);
                    char type = (char)hdr[156];
                    bool isFile = type == '0' || type == '\0' || type == '7';

                    if (isFile && name.EndsWith(wantSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        using (FileStream o = new FileStream(dest, FileMode.Create, FileAccess.Write))
                        {
                            byte[] buf = new byte[65536];
                            long left = size;
                            while (left > 0)
                            {
                                int n = (int)Math.Min(buf.Length, left);
                                if (!ReadExact(gz, buf, n)) return false;
                                o.Write(buf, 0, n);
                                left -= n;
                            }
                        }
                        return true;
                    }

                    SkipExact(gz, (size + 511) / 512 * 512);
                }
            }
        }

        // ---- zip 解压：官方包是 zip ----
        static bool ExtractZip(string zip, string wantSuffix, string dest)
        {
            using (ZipArchive za = ZipFile.OpenRead(zip))
            {
                foreach (ZipArchiveEntry en in za.Entries)
                {
                    string n = en.FullName.Replace('\\', '/');
                    if (!n.EndsWith(wantSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    using (Stream i = en.Open())
                    using (FileStream o = new FileStream(dest, FileMode.Create, FileAccess.Write))
                    {
                        byte[] buf = new byte[65536];
                        int r;
                        while ((r = i.Read(buf, 0, buf.Length)) > 0) o.Write(buf, 0, r);
                    }
                    return true;
                }
            }
            return false;
        }

        static string Short(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return s.Length > 110 ? s.Substring(0, 110) + "…" : s;
        }
    }

    // 下载进度窗口。真正的下载在后台线程，界面靠定时器读状态刷新，
    // 这样 100 MB 下载也不会把界面卡死（Windows 会标"未响应"）。
    class DownloadForm : Form
    {
        readonly Label _title = new Label();
        readonly Label _status = new Label();
        readonly ProgressBar _bar = new ProgressBar();
        readonly Label _detail = new Label();
        readonly Button _cancel = new Button();
        readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();

        float _sc = 1f;
        int S(int v) { return (int)Math.Round(v * _sc); }

        public volatile bool Cancelled = false;
        public volatile int Percent = 0;
        public volatile string Status = "准备中…";
        public volatile string Detail = "";
        public volatile bool Indeterminate = false;
        public volatile HttpWebRequest Current = null;   // 正在进行的请求，取消时直接 Abort
        public volatile bool Success = false;
        public volatile string Error = "";

        public DownloadForm()
        {
            _sc = DpiScale.Factor();
            if (_sc < 0.7f || _sc > 5f) _sc = 1f;

            AutoScaleMode = AutoScaleMode.None;
            Theme th = Theme.Create();

            Text = "安装 ffmpeg";
            ClientSize = new Size(S(580), S(250));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;   // 只在构造时设一次，不来回改（改会触发句柄重建）
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = th.Bg;
            ForeColor = th.Text;

            _title.Text = "正在安装 ffmpeg";
            _title.Font = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold);
            _title.ForeColor = th.Text;
            _title.SetBounds(S(20), S(18), S(540), S(28));
            Controls.Add(_title);

            Label sub = new Label();
            sub.Text = "中继要靠它转发视频。只装到本程序自己的 bin 目录，不碰系统其它地方。";
            sub.ForeColor = th.Sub;
            sub.SetBounds(S(20), S(50), S(540), S(22));
            Controls.Add(sub);

            _bar.SetBounds(S(20), S(84), S(540), S(18));
            _bar.Minimum = 0;
            _bar.Maximum = 1000;
            _bar.Style = ProgressBarStyle.Continuous;
            Controls.Add(_bar);

            _status.ForeColor = th.Text;
            _status.Text = Status;          // 先填上，避免刚弹出时那 150ms 是空白
            _status.SetBounds(S(20), S(112), S(540), S(22));
            Controls.Add(_status);

            _detail.ForeColor = th.Sub;
            _detail.SetBounds(S(20), S(136), S(540), S(22));
            Controls.Add(_detail);

            _cancel.Text = "取消";
            _cancel.SetBounds(S(444), S(190), S(116), S(34));
            _cancel.FlatStyle = FlatStyle.Flat;
            _cancel.FlatAppearance.BorderColor = th.Border;
            _cancel.BackColor = th.Card;
            _cancel.ForeColor = th.Text;
            _cancel.Click += delegate
            {
                Cancelled = true;
                _cancel.Enabled = false;
                _status.Text = "正在取消…";
                try { HttpWebRequest r = Current; if (r != null) r.Abort(); } catch { }
            };
            Controls.Add(_cancel);
            CancelButton = _cancel;

            _timer.Interval = 150;
            _timer.Tick += delegate { RefreshUi(); };
            _timer.Start();
        }

        public void UpdateProgress(long got, long total, double seconds)
        {
            long mb = 1048576;
            if (total > 0) Percent = (int)(got * 1000 / total);
            else { Percent = 0; Indeterminate = true; }

            string d = (got / (double)mb).ToString("0.0") + " MB";
            if (total > 0) d += " / " + (total / (double)mb).ToString("0.0") + " MB";

            if (seconds > 0.3)
            {
                double spd = got / (double)mb / seconds;
                d += "  ·  " + spd.ToString("0.0") + " MB/s";
                if (total > got && spd > 0.05)
                {
                    double left = (total - got) / (double)mb / spd;
                    d += "  ·  还剩 " + TimeText(left);
                }
            }
            Detail = d;
        }

        static string TimeText(double sec)
        {
            if (sec < 1) return "不到 1 秒";
            if (sec < 60) return ((int)sec) + " 秒";
            return ((int)(sec / 60)) + " 分 " + ((int)(sec % 60)) + " 秒";
        }

        void RefreshUi()
        {
            try
            {
                if (_status.Text != Status) _status.Text = Status;
                if (_detail.Text != Detail) _detail.Text = Detail;

                ProgressBarStyle want = Indeterminate
                    ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                if (_bar.Style != want) _bar.Style = want;

                if (!Indeterminate)
                {
                    int p = Percent;
                    if (p < 0) p = 0;
                    if (p > 1000) p = 1000;
                    if (_bar.Value != p) _bar.Value = p;
                }
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Start();
        }

        void Run()
        {
            string err;
            bool ok = false;
            try { ok = FfmpegInstaller.InstallCore(this, out err); }
            catch (Exception ex) { err = "安装过程出错：" + ex.Message; ok = false; }

            Status = ok ? "安装完成" : "安装失败";
            Success = ok;
            Error = ok ? "" : (err ?? "");

            // WinForms 的 Timer 要回到 UI 线程停：以前直接在下载线程里 Stop()，
            // 偶尔会和 OnFormClosing 里的 Dispose() 撞上，抛 ObjectDisposedException。
            try
            {
                BeginInvoke((MethodInvoker)delegate { try { _timer.Stop(); } catch { } });
            }
            catch { }
            if (ok)
            {
                // 成功时停一下让用户看到"安装完成"，再自动关
                Thread.Sleep(700);
            }
            try { BeginInvoke((MethodInvoker)delegate { Close(); }); }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            Cancelled = true;
            try { HttpWebRequest r = Current; if (r != null) r.Abort(); } catch { }
            try { _timer.Stop(); _timer.Dispose(); } catch { }
            base.OnFormClosing(e);
        }
    }

    // 「操作卡」的内置版本：发布包里没带 docs\使用说明.txt 时（比如只拷了 exe），
    // 以前只会弹一句"路径不存在"，用户就完全看不到步骤了。这里给一份最小可用的说明。
    class HelpForm : Form
    {
        public static void ShowCard(IWin32Window owner, string missingPath)
        {
            float sc = DpiScale.Factor();
            if (sc < 0.7f || sc > 5f) sc = 1f;

            using (Form f = new Form())
            {
                Theme th = Theme.Create();
                Rectangle wa = Screen.FromHandle(owner == null ? IntPtr.Zero : owner.Handle).WorkingArea;
                f.Text = "操作卡（内置）";
                f.AutoScaleMode = AutoScaleMode.None;
                f.Font = new Font("Microsoft YaHei UI", 9.5F);
                f.BackColor = th.Bg;
                f.ForeColor = th.Text;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.ShowInTaskbar = false;
                f.ClientSize = new Size((int)Math.Round(Math.Min(720, wa.Width * 0.8) * sc),
                                        (int)Math.Round(Math.Min(560, wa.Height * 0.8) * sc));
                try { f.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { }

                TextBox box = new TextBox();
                box.Multiline = true;
                box.ReadOnly = true;
                box.ScrollBars = ScrollBars.Vertical;
                box.WordWrap = true;
                box.BorderStyle = BorderStyle.None;
                box.BackColor = th.Card;
                box.ForeColor = th.LogText;
                box.Font = new Font("Microsoft YaHei UI", 9.5F);
                box.Text = CardText(missingPath);
                box.SetBounds((int)Math.Round(16 * sc), (int)Math.Round(16 * sc),
                              f.ClientSize.Width - (int)Math.Round(32 * sc),
                              f.ClientSize.Height - (int)Math.Round(74 * sc));
                box.Select(0, 0);
                f.Controls.Add(box);

                Button ok = new Button();
                ok.Text = "知道了";
                ok.FlatStyle = FlatStyle.Flat;
                ok.BackColor = th.Card;
                ok.ForeColor = th.Text;
                ok.FlatAppearance.BorderColor = th.Border;
                ok.SetBounds(f.ClientSize.Width - (int)Math.Round(120 * sc),
                             f.ClientSize.Height - (int)Math.Round(46 * sc),
                             (int)Math.Round(104 * sc), (int)Math.Round(32 * sc));
                ok.Click += delegate { f.Close(); };
                f.Controls.Add(ok);
                f.AcceptButton = ok;
                f.CancelButton = ok;

                f.ShowDialog(owner);
            }
        }

        static string CardText(string missingPath)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("这张卡是程序内置的简版说明。");
            if (!string.IsNullOrEmpty(missingPath))
            {
                sb.AppendLine("（原本要打开的完整说明不在这台机器上：");
                sb.AppendLine(" " + missingPath + "）");
            }
            sb.AppendLine();
            sb.AppendLine("一、A 机（推流端）");
            sb.AppendLine("  1. 用「推流端设置」把 OBS 的服务器指向 rtmp://<中继机名或IP>:1935/live，");
            sb.AppendLine("     串流密钥 game（发送端写的就是这个值；填别的也能连上，只是中继日志会告警）。");
            sb.AppendLine("  2. OBS 输出：编码器选硬件（NVENC/QSV/AMF）或 x264，码率按上行带宽给；");
            sb.AppendLine("     关键帧间隔 2 秒，B 帧 2，协议 RTMP。");
            sb.AppendLine("  3. 开播前先用「复制推流地址」核对一遍服务器与密钥。");
            sb.AppendLine();
            sb.AppendLine("二、B 机（本机，即这台中继）");
            sb.AppendLine("  1. 「启动中继」→ 状态出现实时帧率/码率说明已收到 A 机画面，同时开始本地录像。");
            sb.AppendLine("  2. 要同时推到平台：在「平台推流地址」里填 rtmp://...（含密钥），重启中继生效；");
            sb.AppendLine("     抖音走直播伴侣，不用填。");
            sb.AppendLine("  3. 「启动监看画面」用播放器看本机回环，用来确认画面和声音都正常。");
            sb.AppendLine();
            sb.AppendLine("三、顺序：伴侣结束直播 → 本程序停止中继 → 关闭 OBS。");
            sb.AppendLine("     直接关 OBS 会断开推流，B 机那边需要等 3 秒左右自动重连。");
            sb.AppendLine();
            sb.AppendLine("四、常见问题");
            sb.AppendLine("  · 提示 1935 端口被占用：多半是上次残留的 ffmpeg.exe，任务管理器结束它。");
            sb.AppendLine("  · 提示缺少 ffmpeg：点「启动中继」会引导自动安装（约 100MB，失败可手工放 bin 目录）。");
            sb.AppendLine("  · 有画面没声音：确认 A 机 OBS 的音频轨道没被静音，监看用 VLC 打开 udp://@:12345。");
            sb.AppendLine("  · 防火墙首次弹窗要允许「专用网络」，否则 A 机连不进来。");
            sb.AppendLine();
            sb.AppendLine("日志：程序目录 logs\\relay.log；录像：rec\\relay_*.flv（超过 10GB 自动删最旧）。");
            return sb.ToString();
        }
    }

}
