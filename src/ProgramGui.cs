using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
    class MainForm : Form
    {
        readonly RelayEngine _relay = new RelayEngine();
        Theme _th = Theme.Create();
        bool _wasLight = Theme.IsLight();
        float _sc = 1f;

        Panel _top, _content, _left, _right, _logPanel, _list, _leftCard, _rightCard;
        Label _lblTitle, _lblSub, _lblOverall, _lblHint, _lblFoot;
        Label _vHost, _vRelay, _vA, _vObs, _vDisk, _vLan, _vPlatform;
        TextBox _log;
        System.Windows.Forms.Timer _uiTimer, _cleanTimer;

        Panel[] _rows = new Panel[5];
        Label[] _rowTitle = new Label[5];
        Label[] _rowDesc = new Label[5];
        Label[] _rowBadge = new Label[5];
        Button[] _rowBtn = new Button[5];
        Button[] _small = new Button[8];
        Button _btnSender;   // 顶栏入口：推流端设置（改本机 OBS 的推流参数）
        Process _monitorProc;
        string _monitorPath;
        ToolTip _tip = new ToolTip();

        // OBS 是不是本程序拉起来的：只有自己拉起来的才在退出时关掉。
        // 以前无条件 CloseMainWindow/Kill 所有 obs64，用户手动开着 OBS 录制也被一起关。
        bool _obsLaunchedByUs;
        // 录像是每秒算一次目录大小，文件多的时候会拖慢刷新，缓存 3 秒
        long _recBytes;
        DateTime _recBytesAt = DateTime.MinValue;
        string _hintFull;    // 提示区被截断时的完整文本，点一下弹出来

        // 托盘：最小化后收进来，右键能叫回窗口或者彻底退出
        NotifyIcon _tray;
        bool _trayTipShown;
        bool _trayOk;   // 托盘真建起来了才允许「藏起来」，否则用户没入口把窗口叫回来
        // 恢复窗口期间要屏蔽 OnResize 里的「最小化就 Hide」逻辑，
        // 否则 Show() 那一瞬间若窗口还处于最小化态，会立刻被重新藏回去（表现为点了没反应）
        bool _restoring;

        public MainForm()
        {
            _sc = DpiScale.Factor();
            if (_sc < 0.7f || _sc > 5f) _sc = 1f;
            KillStaleFfmpeg();   // 上次异常退出残留的 ffmpeg 会一直占着 1935，启动时先清掉

            AutoScaleMode = AutoScaleMode.None;
            BuildUi();

            _relay.LogLine += OnLog;

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 1000;
            _uiTimer.Tick += delegate
            {
                if (Theme.IsLight() != _wasLight) { _wasLight = Theme.IsLight(); ApplyTheme(); }
                RefreshState();
            };
            _uiTimer.Start();

            _cleanTimer = new System.Windows.Forms.Timer();
            _cleanTimer.Interval = 60000;
            _cleanTimer.Tick += delegate { _relay.Maintenance(); };
            _cleanTimer.Start();

            AppendLog("（这里只显示本次运行；历史记录在 logs\\relay.log）");
            // 启动时先解析一遍外部程序路径，扫到的会写进 settings.ini，方便直接打开看
            AppendLog("OBS 路径：" + (P.ObsExe.Length > 0 ? P.ObsExe : "未找到（点「程序路径」指定）"));
            AppendLog("直播伴侣路径：" + (P.MateExe.Length > 0 ? P.MateExe : "未找到（点「程序路径」指定）"));
            AppendLog("ffmpeg：" + (File.Exists(P.Ffmpeg) ? P.Ffmpeg : "未找到（点「启动中继」会自动下载安装）"));
            _relay.Note("—— 双机直播助手已启动 ——");
            BuildTray();
            ApplyTheme();
            ApplySavedBounds();   // 记住上次的窗口位置/大小
            LayoutAll();
            RefreshState();
            Hint("按 ① → ④ 顺序操作，右侧状态会实时变化；出错时这里会说明原因", "sub");
        }

        static int ParseInt(string s, int def)
        {
            int v;
            return int.TryParse(s, out v) ? v : def;
        }

        // 上次关窗时的位置和大小，下次原样回来；换了分辨率/拔了副屏就忽略，用默认居中
        void ApplySavedBounds()
        {
            try
            {
                int x = ParseInt(P.IniRead("win_x"), int.MinValue);
                int y = ParseInt(P.IniRead("win_y"), int.MinValue);
                int w = ParseInt(P.IniRead("win_w"), 0);
                int h = ParseInt(P.IniRead("win_h"), 0);
                if (x == int.MinValue || y == int.MinValue || w < S(700) || h < S(500)) return;
                Rectangle r = new Rectangle(x, y, Math.Max(w, MinimumSize.Width), Math.Max(h, MinimumSize.Height));
                foreach (Screen s in Screen.AllScreens)
                {
                    Rectangle wa = s.WorkingArea;
                    Rectangle inter = Rectangle.Intersect(wa, r);
                    // 至少露出标题栏一大半才算"看得见"，否则会恢复到一个摸不到的角落
                    if (inter.Width >= S(240) && inter.Height >= S(120))
                    {
                        Bounds = r;
                        return;
                    }
                }
            }
            catch { }
        }

        void SaveBounds()
        {
            try
            {
                Rectangle r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                P.IniWrite("win_x", r.X.ToString());
                P.IniWrite("win_y", r.Y.ToString());
                P.IniWrite("win_w", r.Width.ToString());
                P.IniWrite("win_h", r.Height.ToString());
            }
            catch { }
        }

        // Alt+1 ~ Alt+5：不用鼠标也能走完五步
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if ((keyData & Keys.Alt) == Keys.Alt)
            {
                if (code >= Keys.D1 && code <= Keys.D5)
                {
                    OnRowButton((int)code - (int)Keys.D1);
                    return true;
                }
                if (code >= Keys.NumPad1 && code <= Keys.NumPad5)
                {
                    OnRowButton((int)code - (int)Keys.NumPad1);
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        int S(int v) { return (int)Math.Round(v * _sc); }

        void BuildUi()
        {
            Text = Program.WinTitle;
            // 标题栏和任务栏图标：直接从 exe 里取（编译时 /win32icon 嵌进去的）
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Font = new Font("Microsoft YaHei UI", 9F);
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = _th.Bg;

            // 默认 1100×800，但不能比工作区还大：1366×768 的机器上 800 高的窗口
            // 会把底部日志切掉一半，最小尺寸 940×760 更是直接超出屏幕。
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int maxW = Math.Max(S(720), wa.Width - S(20));
            int maxH = Math.Max(S(520), wa.Height - S(20));
            int w = Math.Min(S(1100), maxW);
            int h = Math.Min(S(800), maxH);
            ClientSize = new Size(w, h);
            MinimumSize = new Size(Math.Min(S(900), maxW), Math.Min(S(660), maxH));

            _top = new Panel();
            _top.Dock = DockStyle.Top;
            _top.Height = S(66);
            _top.Paint += delegate (object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(_th.Border)) e.Graphics.DrawLine(p, 0, _top.Height - 1, _top.Width, _top.Height - 1);
            };
            Controls.Add(_top);

            _lblTitle = new Label();
            _lblTitle.Text = "双机直播助手";
            _lblTitle.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold);
            _lblTitle.BackColor = Color.Transparent;
            _lblTitle.SetBounds(S(20), S(12), S(340), S(30));
            _top.Controls.Add(_lblTitle);

            _lblSub = new Label();
            _lblSub.Text = "方案甲 · 一台机器编码推流，一台零转码转发";
            _lblSub.Font = new Font("Microsoft YaHei UI", 8.5F);
            _lblSub.BackColor = Color.Transparent;
            _lblSub.SetBounds(S(20), S(40), S(560), S(18));
            _top.Controls.Add(_lblSub);

            _lblOverall = new Label();
            _lblOverall.Text = "初始化…";
            _lblOverall.TextAlign = ContentAlignment.MiddleCenter;
            _lblOverall.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
            _lblOverall.SetBounds(S(0), S(20), S(230), S(30));
            _lblOverall.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _top.Controls.Add(_lblOverall);

            // 顶栏右侧放「推流端设置」：换机器/换网段时不用进 OBS 翻菜单，
            // 在这里一次把服务器、码率、分辨率、编码器写进本机 OBS 配置。
            _btnSender = new Button();
            _btnSender.Text = "推流端设置";
            _btnSender.FlatStyle = FlatStyle.Flat;
            _btnSender.FlatAppearance.BorderColor = _th.Border;
            _btnSender.BackColor = _th.Card;
            _btnSender.ForeColor = _th.Accent;
            _btnSender.Font = new Font("Microsoft YaHei UI", 8.5F);
            _btnSender.Cursor = Cursors.Hand;
            _btnSender.SetBounds(S(0), S(24), S(112), S(28));
            _btnSender.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnSender.Click += delegate
            {
                using (SenderForm d = new SenderForm()) d.ShowDialog(this);
                RefreshState();
            };
            _top.Controls.Add(_btnSender);

            _top.Resize += delegate { PlaceTopRight(); };

            _logPanel = new Panel();
            _logPanel.Dock = DockStyle.Bottom;
            // 矮屏上日志区跟着缩，别把操作区挤没
            _logPanel.Height = Math.Max(S(104), Math.Min(S(166), (int)(maxH * 0.22)));
            Controls.Add(_logPanel);

            Label logTitle = new Label();
            logTitle.Text = "运行日志";
            logTitle.Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Bold);
            logTitle.BackColor = Color.Transparent;
            logTitle.SetBounds(S(20), S(8), S(200), S(18));
            _logPanel.Controls.Add(logTitle);

            _log = new TextBox();
            _log.Multiline = true;
            _log.ReadOnly = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.WordWrap = false;
            _log.BorderStyle = BorderStyle.None;
            _log.Font = new Font("Consolas", 8.5F);
            _log.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            // 日志内容要能带走：出问题时用户第一反应是复制几行发给别人，
            // 以前只读文本框没有右键菜单，只能整段截图。
            ContextMenuStrip logMenu = new ContextMenuStrip();
            logMenu.Font = new Font("Microsoft YaHei UI", 9F);
            ToolStripMenuItem miCopy = new ToolStripMenuItem("复制选中内容");
            miCopy.Click += delegate
            {
                try
                {
                    if (!string.IsNullOrEmpty(_log.SelectedText)) Clipboard.SetText(_log.SelectedText);
                    else Hint("先在日志里选中几行再复制", "warn");
                }
                catch (Exception ex) { Hint("复制失败：" + ex.Message, "bad"); }
            };
            ToolStripMenuItem miAll = new ToolStripMenuItem("全选");
            miAll.Click += delegate { try { _log.SelectAll(); } catch { } };
            ToolStripMenuItem miClear = new ToolStripMenuItem("清空显示");
            miClear.Click += delegate { try { _log.Clear(); } catch { } };
            ToolStripMenuItem miOpen = new ToolStripMenuItem("打开完整日志文件");
            miOpen.Click += delegate { OpenPath(P.RelayLog); };
            logMenu.Items.Add(miCopy);
            logMenu.Items.Add(miAll);
            logMenu.Items.Add(new ToolStripSeparator());
            logMenu.Items.Add(miClear);
            logMenu.Items.Add(miOpen);
            _log.ContextMenuStrip = logMenu;
            _logPanel.Controls.Add(_log);

            _content = new Panel();
            _content.Dock = DockStyle.Fill;
            _content.Padding = new Padding(S(16), S(12), S(16), S(8));
            Controls.Add(_content);
            _content.BringToFront();

            _right = new Panel();
            _right.Dock = DockStyle.Fill;
            _content.Controls.Add(_right);

            Panel gap = new Panel();
            gap.Dock = DockStyle.Left;
            gap.Width = S(12);
            gap.BackColor = Color.Transparent;
            _content.Controls.Add(gap);

            _left = new Panel();
            _left.Dock = DockStyle.Left;
            _left.Width = S(600);
            _content.Controls.Add(_left);

            BuildLeft();
            BuildRight();

            _content.Resize += delegate { LayoutAll(); };
            _logPanel.Resize += delegate { PlaceLog(); };
        }

        void PlaceLog()
        {
            _log.SetBounds(S(20), S(28), Math.Max(S(100), _logPanel.ClientSize.Width - S(40)),
                Math.Max(S(60), _logPanel.ClientSize.Height - S(36)));
        }

        void LayoutAll()
        {
            // 左栏跟着窗口宽度走（54%），夹在 500~680 之间，右边至少留 300 给状态卡。
            // 以前左栏写死 600，窄屏时右侧按钮挤成一团、宽屏时又留一大片空白。
            if (_content != null && _left != null && _right != null)
            {
                int avail = _content.ClientSize.Width - _content.Padding.Horizontal - S(12);
                if (avail > S(600))
                {
                    int lw = (int)Math.Round(avail * 0.54);
                    lw = Math.Max(S(500), Math.Min(S(680), lw));
                    if (avail - lw < S(300)) lw = Math.Max(S(420), avail - S(300));
                    if (_left.Width != lw) _left.Width = lw;
                }
            }
            PlaceTopRight();
            LayoutRows();
            LayoutRight();
            PlaceLog();
        }

        // 顶栏右侧两个控件（推流端设置按钮 + 总状态）靠右排。
        // 只在 _top.Resize 里算是不够的：窗口刚建时 ClientSize 还没定下来，
        // 会算出一个很靠左的位置，按钮就压到标题上了。所以布局完成时也调一次。
        void PlaceTopRight()
        {
            if (_top == null || _lblOverall == null) return;
            int w = _top.ClientSize.Width;
            _lblOverall.Left = w - _lblOverall.Width - S(20);
            if (_btnSender != null) _btnSender.Left = _lblOverall.Left - _btnSender.Width - S(10);
        }

        Panel Card(Control parent, string title)
        {
            Panel card = new Panel();
            card.BackColor = _th.Card;
            card.Paint += delegate (object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(_th.Border))
                    e.Graphics.DrawRectangle(p, 0, 0, card.ClientSize.Width - 1, card.ClientSize.Height - 1);
            };
            parent.Controls.Add(card);

            Label t = new Label();
            t.Text = title;
            t.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
            t.BackColor = Color.Transparent;
            t.SetBounds(S(16), S(12), S(320), S(24));
            card.Controls.Add(t);
            card.Tag = t;
            return card;
        }

        void BuildLeft()
        {
            Panel card = Card(_left, "操作步骤");
            card.Dock = DockStyle.Fill;
            _leftCard = card;
            card.Resize += delegate { LayoutRows(); };

            _list = new Panel();
            _list.AutoScroll = false;
            _list.BackColor = _th.Card;
            card.Controls.Add(_list);

            string[] titles =
            {
                "启动中继服务",
                "启动 OBS 与虚拟摄像头",
                "游戏机 A 的推流地址",
                "直播伴侣开播",
                "结束直播"
            };
            string[] descs =
            {
                "监听 1935，输出两路：本地录像 + 本机 VLC 监看",
                "OBS 最小化到托盘，虚拟摄像头供给直播伴侣当「摄像头」素材",
                "用主机名而不是 IP，重启换 IP 也不用改，填到 A 的 OBS 直播设置里",
                "素材：摄像头 = OBS Virtual Camera，音频 = 扬声器，然后点开播",
                "顺序：伴侣结束直播 → 这里停止中继 → 关闭 OBS"
            };
            string[] btns = { "启动中继", "启动 OBS", "复制地址", "打开伴侣", "结束并停止" };

            for (int i = 0; i < 5; i++)
            {
                Panel row = new Panel();
                row.BackColor = _th.Card;
                _list.Controls.Add(row);
                _rows[i] = row;

                Label idx = new Label();
                idx.Text = (i + 1).ToString();
                idx.TextAlign = ContentAlignment.MiddleCenter;
                idx.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
                idx.Tag = "idx";
                row.Controls.Add(idx);

                Label ttl = new Label();
                ttl.Text = titles[i];
                ttl.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
                ttl.BackColor = Color.Transparent;
                ttl.AutoEllipsis = true;
                row.Controls.Add(ttl);
                _rowTitle[i] = ttl;

                Label badge = new Label();
                badge.Text = "未开始";
                badge.Font = new Font("Microsoft YaHei UI", 8.5F);
                badge.TextAlign = ContentAlignment.MiddleRight;
                badge.BackColor = Color.Transparent;
                row.Controls.Add(badge);
                _rowBadge[i] = badge;

                Label ds = new Label();
                ds.Text = descs[i];
                ds.Font = new Font("Microsoft YaHei UI", 8.5F);
                ds.BackColor = Color.Transparent;
                row.Controls.Add(ds);
                _rowDesc[i] = ds;

                Button b = new Button();
                b.Text = btns[i];
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = _th.Border;
                b.Font = new Font("Microsoft YaHei UI", 9F);
                b.Cursor = Cursors.Hand;
                _tip.SetToolTip(b, "第 " + (i + 1) + " 步（快捷键 Alt+" + (i + 1) + "）");
                int captured = i;
                b.Click += delegate { OnRowButton(captured); };
                row.Controls.Add(b);
                _rowBtn[i] = b;

                Label sep = new Label();
                sep.Tag = "sep";
                sep.BackColor = _th.Border;
                row.Controls.Add(sep);
            }
        }

        void LayoutRows()
        {
            if (_leftCard == null || _list == null) return;
            _list.SetBounds(S(14), S(44), _leftCard.ClientSize.Width - S(28),
                Math.Max(S(120), _leftCard.ClientSize.Height - S(54)));

            int rowW = Math.Max(S(360), _list.ClientSize.Width);
            int avail = Math.Max(S(300), _list.ClientSize.Height - S(4));
            int pitch = Math.Max(S(70), avail / 5);
            int rowH = pitch - S(4);
            for (int i = 0; i < 5; i++)
            {
                Panel row = _rows[i];
                if (row == null) continue;
                row.SetBounds(0, i * pitch, rowW, rowH);

                foreach (Control c in row.Controls)
                {
                    string tag = c.Tag == null ? "" : c.Tag.ToString();
                    if (tag == "idx") c.SetBounds(S(4), S(8), S(28), S(28));
                    else if (tag == "sep") c.SetBounds(S(42), rowH - S(2), Math.Max(S(80), rowW - S(58)), 1);
                }

                _rowTitle[i].SetBounds(S(42), S(4), Math.Max(S(80), rowW - S(310)), S(24));
                _rowBadge[i].SetBounds(Math.Max(S(120), rowW - S(264)), S(7), S(126), S(20));
                _rowDesc[i].SetBounds(S(42), S(27), Math.Max(S(120), rowW - S(172)), rowH - S(30));
                _rowBtn[i].SetBounds(Math.Max(S(60), rowW - S(126)), S(20), S(108), S(34));
            }
        }

        void BuildRight()
        {
            Panel card = Card(_right, "运行状态");
            card.Dock = DockStyle.Fill;
            _rightCard = card;

            _vHost = AddStatusRow(card, "本机");
            _vRelay = AddStatusRow(card, "中继服务");
            _vA = AddStatusRow(card, "推流端 A");
            _vObs = AddStatusRow(card, "OBS");
            _vDisk = AddStatusRow(card, "录像占用");
            _vLan = AddStatusRow(card, "本机监看");
            _vPlatform = AddStatusRow(card, "平台推流");

            _small[0] = SmallButton(card, "复制推流地址");
            _small[0].Click += delegate { Copy(P.ServerUrl, "服务器地址已复制；串流密钥是 " + P.StreamKey); };
            _small[1] = SmallButton(card, "复制监看地址");
            _small[1].Click += delegate { Copy(P.LocalUrl, "本机监看地址已复制，用 VLC 打开就有画面有声音"); };
            _small[2] = SmallButton(card, "打开录像目录");
            _small[2].Click += delegate { OpenPath(P.RecDir); };
            _small[3] = SmallButton(card, "设置平台地址");
            _small[3].Click += delegate { EditPlatform(); };
            _small[4] = SmallButton(card, "打开操作卡");
            _small[4].Click += delegate { OpenManual(); };
            _small[5] = SmallButton(card, "程序路径");
            _small[5].Click += delegate { EditToolPaths(); };
            // 密钥以前只出现在提示文案里，用户要么手抄要么复制整句，很容易多带空格
            _small[6] = SmallButton(card, "复制串流密钥");
            _small[6].Click += delegate
            {
                Copy(P.StreamKey, "串流密钥已复制：" + P.StreamKey + "（填到 A 机 OBS 的「串流密钥」里）");
            };
            _small[7] = SmallButton(card, "启动监看画面");
            _small[7].Click += delegate { ToggleMonitor(); };

            _lblHint = new Label();
            _lblHint.Font = new Font("Microsoft YaHei UI", 8.5F);
            _lblHint.BackColor = Color.Transparent;
            _lblHint.AutoSize = false;      // 让 Label 自己换行，长错误不再被右侧截断
            _lblHint.Cursor = Cursors.Hand; // 点一下看完整文本
            _lblHint.Text = "";
            _lblHint.Click += delegate { ShowHintDetail(); };
            card.Controls.Add(_lblHint);

            _lblFoot = new Label();
            _lblFoot.Text = "配色跟随系统浅色 / 深色，高对比度自动适配";
            _lblFoot.Font = new Font("Microsoft YaHei UI", 8F);
            _lblFoot.BackColor = Color.Transparent;
            _lblFoot.Tag = "foot";
            card.Controls.Add(_lblFoot);

            card.Resize += delegate { LayoutRight(); };
        }

        Label[] _rowNames = new Label[7];

        Label AddStatusRow(Panel card, string name)
        {
            Label n = new Label();
            n.Text = name;
            n.Font = new Font("Microsoft YaHei UI", 8.5F);
            n.BackColor = Color.Transparent;
            n.Tag = "name";
            card.Controls.Add(n);
            for (int i = 0; i < 7; i++) if (_rowNames[i] == null) { _rowNames[i] = n; break; }

            Label v = new Label();
            v.Text = "—";
            v.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            v.BackColor = Color.Transparent;
            v.Tag = "val";
            card.Controls.Add(v);
            return v;
        }

        Button SmallButton(Panel parent, string text)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = _th.Border;
            b.Font = new Font("Microsoft YaHei UI", 8.5F);
            b.Cursor = Cursors.Hand;
            b.Tag = "small";
            parent.Controls.Add(b);
            return b;
        }

        void LayoutRight()
        {
            Panel card = _rightCard;
            if (card == null) return;
            int pad = S(16);
            int w = card.ClientSize.Width;

            Label[] vals = { _vHost, _vRelay, _vA, _vObs, _vDisk, _vLan, _vPlatform };
            for (int i = 0; i < 7; i++)
            {
                if (_rowNames[i] != null) _rowNames[i].SetBounds(pad, S(48) + i * S(38), S(82), S(22));
                if (vals[i] != null) vals[i].SetBounds(pad + S(86), S(48) + i * S(38), Math.Max(S(120), w - pad * 2 - S(86)), S(22));
            }

            int by = S(48) + 7 * S(38) + S(12);
            // 小按钮宽度够就 4 列 × 2 行，窄了退成 3 列 × 3 行。
            // 以前固定 3 列、按钮宽 Math.Max(96, …)，最小窗口时 3×96+16 比卡片还宽，第三列直接被裁掉。
            int cols = (w - pad * 2) >= S(392) ? 4 : 3;
            int gap = S(8);
            int bw = (w - pad * 2 - gap * (cols - 1)) / cols;
            int smallCount = _small.Length - 1;   // 最后一个「启动监看画面」单独占一整行
            for (int i = 0; i < smallCount; i++)
            {
                Button b = _small[i];
                if (b == null) continue;
                b.SetBounds(pad + (i % cols) * (bw + gap), by + (i / cols) * S(40), bw, S(32));
            }
            int rows = (smallCount + cols - 1) / cols;
            int monitorTop = by + rows * S(40) + S(6);
            if (_small[smallCount] != null)
                _small[smallCount].SetBounds(pad, monitorTop, Math.Max(S(120), w - pad * 2), S(34));

            int hintTop = monitorTop + S(34) + S(10);
            int hintH = Math.Max(S(54), Math.Min(S(78), card.ClientSize.Height - hintTop - S(40)));
            _lblHint.SetBounds(pad, hintTop, Math.Max(S(120), w - pad * 2), hintH);
            _lblFoot.SetBounds(pad, Math.Max(hintTop + hintH + S(4), card.ClientSize.Height - S(26)),
                Math.Max(S(120), w - pad * 2), S(20));
        }

        void OnRowButton(int i)
        {
            if (i == 0)
            {
                if (_relay.Running) { _relay.Stop(); Hint("中继已停止", "warn"); }
                else StartRelayWithInstall();
            }
            else if (i == 1)
            {
                if (Obs.Running()) ShowObsStatus();
                else StartObs();
            }
            else if (i == 2) Copy(P.ServerUrl, "服务器地址已复制；串流密钥是 " + P.StreamKey);
            else if (i == 3) OpenMate();
            else if (i == 4)
            {
                if (!_relay.Running && !MonitorRunning() && !Obs.Running())
                {
                    Hint("中继、监看、OBS 都没在运行，不用收尾", "warn");
                }
                else
                {
                    DialogResult r = MessageBox.Show(
                        "请确认已在直播伴侣里点了「结束直播」。\r\n\r\n"
                        + "接下来会：停止中继（结束录像）" + (MonitorRunning() ? " → 关闭监看窗口" : "")
                        + (Obs.Running() ? " → 询问是否关闭 OBS" : "") + "。\r\n\r\n继续吗？",
                        "结束直播", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r == DialogResult.Yes) StopEverything();
                }
            }
            RefreshState();
        }

        // 第 2 步在 OBS 已运行时点进去，以前只弹一句"虚拟摄像头已开启/没开"，
        // 用户想知道的是"OBS 在哪、版本多少、为什么没自动开"。
        void ShowObsStatus()
        {
            bool vcam = Obs.VirtualCamOn();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("OBS：运行中");
            sb.AppendLine("虚拟摄像头：" + (vcam ? "已开启（直播伴侣能选到）" : "未开启"));
            sb.AppendLine("程序路径：" + (P.ObsExe.Length > 0 ? P.ObsExe : "未设置"));
            sb.AppendLine("由本程序启动：" + (_obsLaunchedByUs ? "是（退出时会一并关闭）" : "否（退出时不会动它）"));
            if (!vcam)
            {
                sb.AppendLine();
                sb.AppendLine("没开的话，到 OBS 窗口右下角点「启动虚拟摄像机」，或在本程序退出重开一次 OBS。");
            }
            MessageBox.Show(this, sb.ToString(), "OBS 状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // 结束直播的统一收尾：先在伴侣里停播，再由这里停中继/监看，最后问要不要关 OBS
        void StopEverything()
        {
            try
            {
                if (_relay.Running) { _relay.Stop(); }
            }
            catch { }
            try { if (MonitorRunning()) StopMonitor(); } catch { }

            bool obsOn = Obs.Running();
            if (obsOn)
            {
                DialogResult r = MessageBox.Show(this,
                    "中继和监看已停止。要顺便关闭 OBS 吗？\r\n\r\n"
                    + (_obsLaunchedByUs ? "（OBS 是本程序拉起来的，建议关闭以释放内存）"
                                        : "（OBS 是你自己打开的，选「否」就不会动它）"),
                    "关闭 OBS", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes) CloseObs();
                else Hint("中继已停止，OBS 保持运行", "ok");
            }
            else Hint("中继已停止，可以关闭 OBS 了", "ok");
            RefreshState();
        }

        void CloseObs()
        {
            try
            {
                Process[] obs = Process.GetProcessesByName("obs64");
                foreach (Process p in obs) { try { p.CloseMainWindow(); } catch { } }
                for (int i = 0; i < 24; i++)
                {
                    if (Process.GetProcessesByName("obs64").Length == 0) break;
                    Thread.Sleep(150);
                }
                foreach (Process p in Process.GetProcessesByName("obs64")) { try { p.Kill(); } catch { } }
                _obsLaunchedByUs = false;
                Hint("OBS 已关闭", "ok");
            }
            catch (Exception ex) { Hint("关闭 OBS 失败：" + ex.Message, "bad"); }
        }

        // 启动中继。缺 ffmpeg 时不甩一句错误就完事，而是问用户要不要自动装，
        // 装完当场接着启动，省得用户自己去官网翻下载页。
        void StartRelayWithInstall()
        {
            string err;
            if (_relay.Start(out err)) { Hint("中继已启动，正在监听 1935，等 A 推流", "ok"); return; }

            // 不是缺 ffmpeg（比如端口被占），照原样报错
            if (!FfmpegInstaller.Missing()) { Hint(err, "bad"); return; }

            DialogResult r = MessageBox.Show(this,
                "中继需要 ffmpeg（视频转发组件），但程序目录里没有：\r\n"
                + "    bin\\ffmpeg.exe\r\n\r\n"
                + "要现在自动下载安装吗？\r\n"
                + "约 21 MB。只装到本程序自己的 bin 目录，不动系统其它地方，\r\n"
                + "删掉程序文件夹就等于彻底卸载。",
                "缺少 ffmpeg", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            if (r != DialogResult.Yes)
            {
                Hint("没有 ffmpeg，中继起不来。想装的话再点一次「启动中继」，"
                     + "或手动把 ffmpeg.exe 放进 bin 目录", "warn");
                return;
            }

            string installErr;
            if (!FfmpegInstaller.Install(this, out installErr))
            {
                Hint("ffmpeg 没装上，中继仍是停止状态", "bad");
                MessageBox.Show(this, installErr, "安装 ffmpeg 失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            Hint("ffmpeg 装好了，接着启动中继…", "ok");
            if (_relay.Start(out err)) Hint("中继已启动，正在监听 1935，等 A 推流", "ok");
            else Hint(err, "bad");
        }

        void StartObs()
        {
            if (Obs.Running())
            {
                if (Obs.VirtualCamOn()) Hint("OBS 已在运行，虚拟摄像头已开启", "ok");
                else Hint("OBS 已在运行，但虚拟摄像头没开：到 OBS 窗口里点「启动虚拟摄像机」", "warn");
                return;
            }
            if (!File.Exists(P.ObsExe)) { Hint("找不到 OBS：路径没设置或文件不在了，先点「程序路径」指过去", "bad"); EditToolPaths(); if (!File.Exists(P.ObsExe)) return; }
            try
            {
                ProcessStartInfo si = new ProcessStartInfo(P.ObsExe, "--startvirtualcam --minimize-to-tray");
                si.WorkingDirectory = P.ObsDir;
                si.UseShellExecute = false;
                Process.Start(si);
                _obsLaunchedByUs = true;   // 只有本程序拉起来的 OBS，退出时才自动关
                Hint("OBS 正在启动（最小化到托盘，自动开虚拟摄像头）", "ok");
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 7000;
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    if (!Obs.Running())
                    {
                        _obsLaunchedByUs = false;
                        Hint("OBS 没起来：多半是上次异常退出留下的提示卡住了。手动双击一次 OBS 就能恢复。", "bad");
                    }
                    else RefreshState();
                };
                t.Start();
            }
            catch (Exception ex) { Hint("启动 OBS 失败：" + ex.Message, "bad"); }
        }

        void OpenMate()
        {
            if (!File.Exists(P.MateExe)) { Hint("找不到直播伴侣：路径没设置或文件不在了，先点「程序路径」指过去", "bad"); EditToolPaths(); if (!File.Exists(P.MateExe)) return; }
            try
            {
                ProcessStartInfo si = new ProcessStartInfo(P.MateExe);
                si.WorkingDirectory = Path.GetDirectoryName(P.MateExe);
                si.UseShellExecute = true;
                Process.Start(si);
                Hint("已打开伴侣：加「摄像头 = OBS Virtual Camera」和「扬声器」两个素材", "ok");
            }
            catch (Exception ex) { Hint("打开伴侣失败：" + ex.Message, "bad"); }
        }

        void EditPlatform()
        {
            string cur = P.ReadPushUrl();
            string url = InputDialog.Prompt("设置平台推流地址",
                "抖音不用填（走直播伴侣）。虎牙、斗鱼、B 站等填完整地址（含串流密钥），留空就是只本地录像。", cur);
            if (url == null) return;
            url = url.Trim();
            string why;
            if (url.Length > 0 && !P.IsUsablePushUrl(url, out why))
            {
                Hint("平台地址没保存：格式不对（" + why + "）", "bad");
                MessageBox.Show(this,
                    "只有需要转发到平台时才填，格式必须是 rtmp:// 或 rtmps:// 开头，\r\n"
                    + "例如 rtmp://push.example.com/live/你的串流密钥。\r\n\r\n"
                    + "刚才填的是：" + url + "\r\n\r\n"
                    + "如果只是本机录像，直接留空就行。",
                    "平台地址格式不对", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            P.WritePushUrl(url);
            if (_relay.Running)
            {
                _relay.Stop();   // Stop 内部已经等端口释放，不用再 Sleep
                string err;
                if (_relay.Start(out err)) Hint("地址已保存，中继已按新模式重启", "ok");
                else Hint(err, "bad");
            }
            else Hint("地址已保存，下次启动中继生效", "ok");
            RefreshState();
        }

        // 程序路径：OBS 和直播伴侣装在哪
        void EditToolPaths()
        {
            using (SettingsDialog d = new SettingsDialog())
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                P.ResetToolCache();
                RefreshState();
                bool hasObs = P.ObsExe.Length > 0 && File.Exists(P.ObsExe);
                bool hasMate = P.MateExe.Length > 0 && File.Exists(P.MateExe);
                if (hasObs && hasMate) Hint("两个路径都可用，已记到 settings.ini，换机器不用再改源码", "ok");
                else if (!hasObs && !hasMate) Hint("两个路径都还是空的：要用 OBS / 伴侣的时候再点「程序路径」设置", "warn");
                else Hint((hasObs ? "OBS 路径可用" : "OBS 路径还不对") + "；" +
                          (hasMate ? "伴侣路径可用" : "伴侣路径还不对"), hasObs && hasMate ? "ok" : "warn");
            }
        }

        void Copy(string text, string msg)
        {
            try { Clipboard.SetText(text); Hint(msg, "ok"); }
            catch (Exception ex) { Hint("复制失败：" + ex.Message, "bad"); }
        }

        void OpenPath(string path)
        {
            try
            {
                if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
                else if (File.Exists(path)) Process.Start("notepad.exe", "\"" + path + "\"");
                else Hint("路径不存在：" + path, "warn");
            }
            catch (Exception ex) { Hint("打开失败：" + ex.Message, "bad"); }
        }

        string _hintLevel = "sub";
        DateTime _hintAt = DateTime.MinValue;

        void Hint(string msg, string level)
        {
            if (IsDisposed || _lblHint == null) return;
            _hintLevel = level;
            _hintAt = DateTime.Now;
            _hintFull = msg;
            _lblHint.ForeColor = HintColor();
            _lblHint.Text = msg;
        }

        // 状态类提示：不刷新操作时间戳，避免把刚弹出的操作反馈立刻盖掉
        void HintAuto(string msg, string level)
        {
            if (IsDisposed || _lblHint == null) return;
            // 报错提示优先，至少保留 30 秒不被状态文案盖掉（以前 12 秒，用户还在看就没了）
            if (_hintLevel == "bad" && (DateTime.Now - _hintAt).TotalSeconds < 30) return;
            if (_lblHint.Text == msg) return;
            _hintLevel = level;
            _hintFull = msg;
            _lblHint.ForeColor = HintColor();
            _lblHint.Text = msg;
        }

        // 提示区高度有限，长错误点一下看全文
        void ShowHintDetail()
        {
            if (IsDisposed) return;
            string full = string.IsNullOrEmpty(_hintFull) ? _lblHint.Text : _hintFull;
            if (string.IsNullOrEmpty(full)) return;
            MessageBox.Show(this, full, "提示详情", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void OpenManual()
        {
            // 发布包里可能只有 exe 一个文件，这时不能只弹"路径不存在"
            if (File.Exists(P.ManualFile)) { OpenPath(P.ManualFile); return; }
            HelpForm.ShowCard(this, P.ManualFile);
        }

        Color HintColor()
        {
            return _hintLevel == "ok" ? _th.Ok : _hintLevel == "warn" ? _th.Warn
                 : _hintLevel == "bad" ? _th.Bad : _th.Sub;
        }

        void OnLog(string line)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action<string>(AppendLog), line); return; }
                AppendLog(line);
            }
            catch { }
        }

        void AppendLog(string line)
        {
            if (_log.TextLength > 200000) _log.Text = _log.Text.Substring(_log.TextLength - 120000);
            _log.AppendText(line + "\r\n");
            try
            {
                _log.SelectionStart = _log.TextLength;
                _log.ScrollToCaret();
            }
            catch { }
        }

        void LoadLogTail()
        {
            try
            {
                if (!File.Exists(P.RelayLog)) return;
                string[] lines = File.ReadAllLines(P.RelayLog, Encoding.UTF8);
                int start = Math.Max(0, lines.Length - 50);
                for (int i = start; i < lines.Length; i++) AppendLog(lines[i]);
            }
            catch { }
        }

        void RefreshState()
        {
            if (IsDisposed) return;
            bool relayRun = _relay.Running;
            bool streaming = _relay.Streaming;
            bool obsRun = Obs.Running();
            bool vcam = obsRun && Obs.VirtualCamOn();
            long rec = RecBytesCached();
            string pushUrl = P.ReadPushUrl();
            bool pushOn = pushUrl.Length > 0;

            _vHost.Text = P.HostName + " · " + P.LocalIp();
            _vRelay.Text = relayRun
                ? ("运行中 " + _relay.Uptime.ToString(@"hh\:mm\:ss")
                   + (streaming ? " · " + _relay.Fps.ToString("0.0") + " fps · " + (_relay.Kbps / 1000.0).ToString("0.00") + " Mbps" : " · 等待画面"))
                : "未启动";
            _vRelay.ForeColor = relayRun ? (streaming ? _th.Ok : _th.Warn) : _th.Sub;

            _vA.Text = streaming ? "已连接，正在收流" : (relayRun ? "等待 A 开始推流" : "—");
            _vA.ForeColor = streaming ? _th.Ok : (relayRun ? _th.Warn : _th.Sub);

            _vObs.Text = obsRun
                ? (vcam ? "运行中 · 虚拟摄像头已开启" : "运行中 · 虚拟摄像头未开启")
                : (P.ObsExe.Length == 0 ? "未设置路径（点「程序路径」）" : "未启动");
            _vObs.ForeColor = obsRun ? (vcam ? _th.Ok : _th.Warn) : _th.Sub;

            _vDisk.Text = (rec / 1073741824.0).ToString("0.00") + " GB / 10 GB（自动清理最旧）";
            _vDisk.ForeColor = rec > P.CapBytes * 0.92 ? _th.Warn : _th.Text;

            _vLan.Text = "udp://@:12345（本机 VLC 打开）";
            // 平台地址里带着串流密钥，界面上只显示到路径为止，避免截图/录屏时泄露
            _vPlatform.Text = pushOn ? "已设置 · " + MaskUrl(pushUrl) : "未设置（抖音走直播伴侣）";
            _vPlatform.ForeColor = pushOn ? _th.Text : _th.Sub;

            SetRow(0, relayRun ? (streaming ? "运行中" : "已启动") : "未开始",
                relayRun ? _th.Ok : _th.Sub, relayRun ? "停止中继" : "启动中继",
                "监听 1935：" + (pushOn ? "本地录像 + 转发平台 + 本机监看" : "本地录像 + 本机监看"));

            SetRow(1, obsRun ? (vcam ? "已就绪" : "待开虚拟摄像头") : "未开始",
                obsRun ? (vcam ? _th.Ok : _th.Warn) : _th.Sub, obsRun ? "查看状态" : "启动 OBS",
                "OBS 最小化到托盘，虚拟摄像头供给直播伴侣当「摄像头」素材");

            SetRow(2, "已生成", _th.Sub, "复制地址",
                "服务器 " + P.ServerUrl + " ｜ 密钥 " + P.StreamKey + "（用主机名，重启换 IP 也不用改）");

            SetRow(3, streaming ? "可以开播" : "等待上游画面",
                streaming ? _th.Warn : _th.Sub, "打开伴侣",
                "素材：摄像头 = OBS Virtual Camera，音频 = 扬声器，然后点开播");

            SetRow(4, relayRun ? "进行中" : "已停止", _th.Sub, "结束并停止",
                "顺序：伴侣结束直播 → 这里停止中继 → 关闭 OBS");

            string overall;
            Color oc;
            if (!relayRun) { overall = "未就绪"; oc = _th.Sub; }
            else if (!streaming) { overall = "等待 A 推流"; oc = _th.Warn; }
            else if (!obsRun) { overall = "缺少 OBS"; oc = _th.Warn; }
            else if (!vcam) { overall = "虚拟摄像头未开"; oc = _th.Warn; }
            else { overall = "就绪，可以开播"; oc = _th.Ok; }
            _lblOverall.Text = overall;
            _lblOverall.ForeColor = oc;

            // ffmpeg 报的错直接摆到提示区，不用去翻日志
            if (relayRun && !string.IsNullOrEmpty(_relay.LastError))
                Hint(_relay.LastError, "bad");
            else if ((DateTime.Now - _hintAt).TotalSeconds > 6)
            {
                // 状态类提示跟随实际情况刷新，操作类提示保留 6 秒不覆盖
                if (!relayRun) HintAuto("中继未启动：点第 1 步「启动中继」开始", "sub");
                else if (streaming) HintAuto("正在转发：本地录像 + 本机 VLC 监看，延迟约 1 秒", "ok");
                else HintAuto("中继已启动，正在监听 1935，等 A 推流", "sub");
            }

            if (_small[7] != null) _small[7].Text = MonitorRunning() ? "停止监看画面" : "启动监看画面";
        }

        long RecBytesCached()
        {
            if ((DateTime.Now - _recBytesAt).TotalSeconds >= 3)
            {
                _recBytesAt = DateTime.Now;
                _recBytes = P.RecBytes();
            }
            return _recBytes;
        }

        // 平台推流地址里带着串流密钥，界面上只显示到路径为止
        static string MaskUrl(string url)
        {
            try
            {
                int i = url.LastIndexOf('/');
                if (i > 8 && url.Length - i > 6) return url.Substring(0, i + 1) + "******";
            }
            catch { }
            return url;
        }

        void SetRow(int i, string badge, Color badgeColor, string btnText, string desc)
        {
            _rowBadge[i].Text = badge;
            _rowBadge[i].ForeColor = badgeColor;
            _rowBtn[i].Text = btnText;
            if (desc != null) _rowDesc[i].Text = desc;
            _rowTitle[i].ForeColor = _th.Text;
        }

        void ApplyTheme()
        {
            _th = Theme.Create();
            BackColor = _th.Bg;
            _top.BackColor = _th.Bg;
            _content.BackColor = _th.Bg;
            _left.BackColor = _th.Bg;
            _right.BackColor = _th.Bg;
            _logPanel.BackColor = _th.Bg;
            if (_list != null) _list.BackColor = _th.Card;

            _lblTitle.ForeColor = _th.Text;
            _lblSub.ForeColor = _th.Sub;
            _log.ForeColor = _th.LogText;
            _log.BackColor = _th.LogBg;
            _lblHint.ForeColor = HintColor();
            _lblOverall.ForeColor = _th.Sub;

            StyleTree(_top);
            StyleTree(_content);
            StyleTree(_logPanel);
            Invalidate(true);
        }

        void StyleTree(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                Label l = c as Label;
                if (l != null)
                {
                    string tag = l.Tag == null ? "" : l.Tag.ToString();
                    if (tag == "idx") { l.BackColor = _th.Bg; l.ForeColor = _th.Sub; }
                    else if (tag == "sep") { l.BackColor = _th.Border; }
                    else
                    {
                        l.BackColor = Color.Transparent;
                        if (tag == "name") l.ForeColor = _th.Sub;
                        else if (tag == "val") l.ForeColor = _th.Text;
                        else if (tag == "foot") l.ForeColor = _th.Sub;
                        else if (l.Font != null && l.Font.Bold) l.ForeColor = _th.Text;
                        else l.ForeColor = _th.Sub;
                    }
                }
                Button b = c as Button;
                if (b != null)
                {
                    b.BackColor = _th.Card;
                    b.ForeColor = _th.Accent;
                    b.FlatAppearance.BorderColor = _th.Border;
                    b.FlatAppearance.MouseOverBackColor = _th.Hover;
                }
                Panel p = c as Panel;
                if (p != null)
                {
                    bool isCard = p.Tag is Label;
                    bool isRow = false;
                    for (int i = 0; i < 5; i++) if (p == _rows[i]) isRow = true;
                    if (isCard || isRow) p.BackColor = _th.Card;
                    p.Invalidate();
                }
                if (c.HasChildren) StyleTree(c);
            }
        }

        // ================= 监看画面 =================

        bool MonitorRunning()
        {
            try { return _monitorProc != null && !_monitorProc.HasExited; }
            catch { return false; }
        }

        void ToggleMonitor()
        {
            if (MonitorRunning()) { StopMonitor(); return; }

            if (!_relay.Running)
            {
                Hint("中继还没启动，没有画面可看：先点第 1 步「启动中继」", "warn");
                return;
            }

            string exe = ReadMonitorPlayer();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                using (PlayerPicker d = new PlayerPicker())
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                }
                exe = ReadMonitorPlayer();
            }
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                Hint("没选到可用的播放器，请重新点「启动监看画面」选择", "bad");
                return;
            }
            StartMonitor(exe);
        }

        void StartMonitor(string exe)
        {
            try
            {
                ProcessStartInfo si = new ProcessStartInfo(exe, MonitorArgs(exe));
                si.UseShellExecute = false;
                si.WorkingDirectory = Path.GetDirectoryName(exe);
                _monitorProc = Process.Start(si);
                _monitorPath = exe;
                Hint("监看已启动：" + Path.GetFileNameWithoutExtension(exe) + " 正在播放 " + P.LocalUrl, "ok");
            }
            catch (Exception ex) { Hint("启动监看失败：" + ex.Message, "bad"); }
            RefreshState();
        }

        string MonitorArgs(string exe)
        {
            string n = Path.GetFileName(exe).ToLowerInvariant();
            // VLC 加大缓存，避免 UDP 直播的时钟抖动造成一顿一顿
            if (n.StartsWith("vlc")) return "\"" + P.LocalUrl + "\" --network-caching=1200 --no-video-title-show";
            return "\"" + P.LocalUrl + "\"";
        }

        void StopMonitor()
        {
            Process p = _monitorProc;
            _monitorProc = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited) { p.CloseMainWindow(); if (!p.WaitForExit(2500)) p.Kill(); }
                }
                catch { try { p.Kill(); } catch { } }
            }
            _monitorPath = null;
            Hint("监看已停止，播放器已关闭", "warn");
            RefreshState();
        }

        string ReadMonitorPlayer()
        {
            try
            {
                if (!File.Exists(P.MonitorIni)) return null;
                string s = File.ReadAllText(P.MonitorIni, Encoding.UTF8).Trim();
                return s.Length > 0 ? s : null;
            }
            catch { return null; }
        }

        void SaveMonitorPlayer(string exe)
        {
            try { File.WriteAllText(P.MonitorIni, exe, Encoding.UTF8); } catch { }
        }

        // ================= 退出清理 =================

        void ReleaseAll()
        {
            try { if (MonitorRunning()) StopMonitor(); } catch { }
            try { if (_relay.Running) _relay.Stop(); } catch { }

            // OBS 占内存最大，退出时一并收掉，避免 B 端越跑越卡。
            // 但只关本程序拉起来的那份：以前无条件杀所有 obs64，用户自己开着的 OBS 也遭殃。
            if (_obsLaunchedByUs)
            {
                try
                {
                    Process[] obs = Process.GetProcessesByName("obs64");
                    if (obs.Length > 0)
                    {
                        foreach (Process p in obs) { try { p.CloseMainWindow(); } catch { } }
                        for (int i = 0; i < 24; i++)
                        {
                            if (Process.GetProcessesByName("obs64").Length == 0) break;
                            Thread.Sleep(150);
                        }
                        foreach (Process p in Process.GetProcessesByName("obs64")) { try { p.Kill(); } catch { } }
                    }
                }
                catch { }
                _obsLaunchedByUs = false;
            }

            KillStaleFfmpeg();

            // 托盘图标一起收掉，否则退出后任务栏右下角还留个点不动的幽灵图标
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; } } catch { }
        }

        // 只清理本目录的 ffmpeg，不碰用户自己的其他 ffmpeg
        int KillStaleFfmpeg()
        {
            int n = 0;
            try
            {
                foreach (Process p in Process.GetProcessesByName("ffmpeg"))
                {
                    try
                    {
                        string path = p.MainModule.FileName;
                        if (string.Equals(path, P.Ffmpeg, StringComparison.OrdinalIgnoreCase)) { p.Kill(); n++; }
                    }
                    catch { }
                }
            }
            catch { }
            return n;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_closingConfirmed)
            {
                bool relayOn = _relay.Running;
                bool monOn = MonitorRunning();
                bool obsOn = Obs.Running();
                if (relayOn || monOn || obsOn)
                {
                    StringBuilder m = new StringBuilder();
                    m.AppendLine("退出前会释放这些资源：");
                    if (relayOn) m.AppendLine("· 停止中继（结束 ffmpeg、停止录像）");
                    if (monOn) m.AppendLine("· 关闭监看窗口");
                    if (obsOn)
                    {
                        m.AppendLine(_obsLaunchedByUs
                            ? "· 关闭 OBS（由本程序启动，含虚拟摄像头）"
                            : "· OBS 是你自己打开的，不会动它");
                    }
                    m.AppendLine();
                    m.Append("继续退出吗？");
                    DialogResult r = MessageBox.Show(m.ToString(),
                        "双机直播助手", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (r != DialogResult.Yes) { e.Cancel = true; return; }
                }
                _closingConfirmed = true;
                SaveBounds();
                ReleaseAll();
            }
            base.OnFormClosing(e);
        }

        bool _closingConfirmed;

        // ================= 托盘 =================

        void BuildTray()
        {
            try
            {
                _tray = new NotifyIcon();
                _tray.Icon = this.Icon != null ? this.Icon : SystemIcons.Application;
                _tray.Text = "双机直播助手";
                _tray.Visible = true;

                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Font = new Font("Microsoft YaHei UI", 9F);

                ToolStripMenuItem show = new ToolStripMenuItem("显示主界面");
                show.Click += delegate { RestoreFromTray(); };
                menu.Items.Add(show);

                // 最小化到托盘后也能开关中继，不用每次都把窗口叫回来
                ToolStripMenuItem toggleRelay = new ToolStripMenuItem("启动中继");
                toggleRelay.Click += delegate
                {
                    if (_relay.Running) { _relay.Stop(); Hint("中继已停止（托盘）", "warn"); }
                    else StartRelayWithInstall();
                    RefreshState();
                };
                menu.Items.Add(toggleRelay);
                menu.Opening += delegate (object s, System.ComponentModel.CancelEventArgs ce)
                {
                    try { toggleRelay.Text = _relay.Running ? "停止中继" : "启动中继"; }
                    catch { }
                };

                menu.Items.Add(new ToolStripSeparator());

                ToolStripMenuItem exit = new ToolStripMenuItem("完全退出");
                exit.Click += delegate { ExitFromTray(); };
                menu.Items.Add(exit);

                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += delegate { RestoreFromTray(); };
                // Win11 的托盘对 DoubleClick 偶有丢事件，单击左键也直接恢复，反正只有一个窗口
                _tray.MouseClick += delegate (object s, MouseEventArgs me)
                {
                    if (me.Button == MouseButtons.Left) RestoreFromTray();
                };
                _trayOk = true;
                _relay.Note("托盘图标已就绪：点最小化会收到右下角，单击/双击图标恢复窗口，右键可完全退出");
            }
            catch
            {
                // 托盘没建成（极少见）：保持普通最小化，别把窗口藏进一个找不到的角落
                _trayOk = false;
                try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; } } catch { }
                _relay.Note("托盘图标创建失败：最小化将保持普通最小化，不影响直播功能");
            }
        }

        void RestoreFromTray()
        {
            if (_restoring) return;   // 防止重入（单击/双击/菜单可能连发）
            _restoring = true;
            try
            {
                // 注意：这里绝对不要碰 ShowInTaskbar。
                // 切换它会触发 WinForms 重建窗口句柄，句柄一换，托盘那边的恢复就落空，
                // 表现就是"点了显示主界面，窗口出不来"。Hide/Show 只走 SW_HIDE/SW_SHOW，句柄不变。
                Show();
                // Show() 之后窗口常常还带着进来时的「最小化」状态（Hide 之前就是最小化的），
                // 必须在这之后再压一次，否则用户只能看到一个任务栏按钮，窗口本身不展开
                WindowState = FormWindowState.Normal;
                Activate();
                BringToFront();
            }
            catch (Exception ex) { _relay.Note("[恢复窗口失败] " + ex.GetType().Name + ": " + ex.Message); }
            finally { _restoring = false; }
        }

        void ExitFromTray()
        {
            // 先把窗口露出来：退出确认框需要一个看得见的父窗口，
            // 不然可能弹在被隐藏的窗口后面，看着像"点了没反应"。
            if (!Visible) RestoreFromTray();
            Close();   // 走正常关闭流程：该确认的确认，该释放的释放
            // 用户在确认框里点了「否」，那就停在这儿别退，窗口已经显示出来了
        }

        protected override void WndProc(ref Message m)
        {
            // 用户又双击了一次 exe：第二个实例会发这条消息过来，把窗口叫出来
            if (Program.ShowMsg != 0 && m.Msg == (int)Program.ShowMsg)
            {
                RestoreFromTray();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_restoring) return;   // 正在从托盘恢复，别又把窗口收回去
            if (WindowState == FormWindowState.Minimized && _trayOk && _tray != null)
            {
                // 只 Hide，不碰 ShowInTaskbar：窗口一旦不可见，任务栏按钮自然就没了，
                // 而切换 ShowInTaskbar 会重建句柄，反而会破坏托盘恢复（旧 bug 的根源）
                Hide();
                if (!_trayTipShown)
                {
                    _trayTipShown = true;
                    try
                    {
                        _tray.ShowBalloonTip(2000, "双机直播助手",
                            "已缩到托盘，直播照常进行。双击图标叫回窗口，右键可以完全退出。", ToolTipIcon.Info);
                    }
                    catch { }
                }
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // 按真实尺寸居中，避免在 200% 缩放下窗口跑到屏幕外
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int x = wa.Left + (wa.Width - Width) / 2;
            int y = wa.Top + (wa.Height - Height) / 2;
            if (x < wa.Left) x = wa.Left;
            if (y < wa.Top) y = wa.Top;
            Location = new Point(x, y);
            LayoutAll();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseAll();
                if (_uiTimer != null) _uiTimer.Dispose();
                if (_cleanTimer != null) _cleanTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
