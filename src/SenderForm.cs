using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DoubaoLive
{
    // ================================================================
    // 推流端设置：在程序里直接改 OBS 的推流配置
    //
    // 解决的问题：换一台机器当 A 端，或者 B 机改名/换网段之后，
    // 得打开 OBS 一层层翻「设置 → 直播 → 输出 → 视频 → 音频」，
    // 还容易漏关键帧间隔、码率、音频采样率这些不出错但影响画质的项。
    // 这里把这几十项收成一个窗口，填好点「写入 OBS」就完事。
    //
    // 为什么不走 obs-websocket：那东西要 A 端在 OBS 里手动开服务器、
    // 记密码，而且它改不了编码器参数（码率、preset 存在 streamEncoder.json 里，
    // 协议没有对应接口）。直接改配置文件覆盖最全，也不依赖网络。
    //
    // 安全前提：OBS 退出时会把内存里的设置写回文件，所以必须等 OBS
    // 真的退出了再写，否则会被它覆盖回去。写入前把原文件备份到
    // <配置目录>\backup_时间戳\，点「还原上次备份」可以整份退回去。
    // ================================================================
    class SenderForm : Form
    {
        Theme _th = Theme.Create();
        float _sc = 1f;
        int S(int v) { return (int)Math.Round(v * _sc); }

        TextBox _host, _key;
        ComboBox _prof, _res, _fps, _enc, _bit, _abit;
        Label _tip, _url, _status, _note;
        Button _write, _restore, _close;

        string _root;      // OBS 配置根目录（含 basic\profiles）
        string _profDir;   // 当前选中方案的目录
        string _activeName = "";   // OBS 当前正在用的方案（记在 user.ini 的 [Basic] Profile）

        readonly string[] EncNames = {
            "自动（按显卡判断）",
            "x264 软编（最保险，任何机器都能用）",
            "NVIDIA NVENC H.264（N 卡）",
            "Intel QSV H.264（Intel 核显）",
            "AMD AMF H.264（A 卡）"
        };
        readonly string[] ResNames = {
            "1920 × 1080（推荐）", "2560 × 1440", "1280 × 720", "3840 × 2160"
        };

        public SenderForm()
        {
            _sc = DpiScale.Factor();
            if (_sc < 0.7f || _sc > 5f) _sc = 1f;

            AutoScaleMode = AutoScaleMode.None;
            Text = "推流端设置（写入本机 OBS）";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(S(700), S(660));
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = _th.Bg;
            ForeColor = _th.Text;

            _root = FindObsConfigRoot();
            _activeName = ReadActiveProfile();

            _tip = new Label();
            _tip.AutoSize = false;
            _tip.SetBounds(S(18), S(14), S(664), S(42));
            _tip.ForeColor = _th.Sub;
            Controls.Add(_tip);

            int y = S(64);
            AddLabel("目标接收端", y);
            _host = AddText(S(150), y, S(330));
            _host.TextChanged += delegate { UpdateUrl(); };

            Button clip = AddBtn("从剪贴板", S(490), y - S(2), S(96));
            clip.Click += delegate { PasteClipboard(); };

            _url = new Label();
            _url.AutoSize = false;
            _url.SetBounds(S(150), y + S(30), S(530), S(20));
            _url.ForeColor = _th.Sub;
            _url.Font = new Font("Consolas", 8.5F);
            Controls.Add(_url);

            y += S(62);
            AddLabel("串流密钥", y);
            _key = AddText(S(150), y, S(180));
            _key.TextChanged += delegate { RefreshStatus(); };

            y += S(42);
            AddLabel("OBS 配置方案", y);
            _prof = AddCombo(S(150), y, S(300));
            _prof.SelectedIndexChanged += delegate
            {
                if (_prof.SelectedIndex < 0) return;
                _profDir = Path.Combine(_root, @"basic\profiles", _prof.Text);
                LoadFromProfile();
            };
            Button refresh = AddBtn("刷新", S(458), y - S(2), S(70));
            refresh.Click += delegate { LoadProfiles(); };

            y += S(42);
            AddLabel("分辨率", y);
            _res = AddCombo(S(150), y, S(230));
            foreach (string s in ResNames) _res.Items.Add(s);
            _res.SelectedIndex = 0;

            y += S(42);
            AddLabel("帧率", y);
            _fps = AddCombo(S(150), y, S(120));
            _fps.Items.Add("60");
            _fps.Items.Add("30");
            _fps.SelectedIndex = 0;

            y += S(42);
            AddLabel("编码器", y);
            _enc = AddCombo(S(150), y, S(360));
            foreach (string s in EncNames) _enc.Items.Add(s);
            _enc.SelectedIndex = 0;

            y += S(42);
            AddLabel("码率 kbps", y);
            _bit = AddCombo(S(150), y, S(120));
            _bit.DropDownStyle = ComboBoxStyle.DropDown;
            foreach (string s in new string[] { "4000", "5000", "6000", "7000", "8000", "10000", "12000" })
                _bit.Items.Add(s);
            _bit.Text = "7000";

            y += S(42);
            AddLabel("音频码率", y);
            _abit = AddCombo(S(150), y, S(120));
            foreach (string s in new string[] { "128", "160", "192", "256" }) _abit.Items.Add(s);
            _abit.SelectedIndex = 2;

            _note = new Label();
            _note.AutoSize = false;
            _note.SetBounds(S(18), S(412), S(664), S(64));
            _note.ForeColor = _th.Sub;
            _note.Text = "以下项目按方案甲固定写死，不提供修改：\r\n"
                       + "关键帧间隔 2 秒（抖音/伴侣硬性要求）· 色彩 NV12 / 709 / 部分 · 音频 48 kHz 立体声\r\n"
                       + "输出模式设为「高级」，编码器参数直接写进 OBS 的 streamEncoder.json";
            Controls.Add(_note);

            _status = new Label();
            _status.AutoSize = false;
            _status.SetBounds(S(18), S(482), S(664), S(80));
            _status.ForeColor = _th.Sub;
            Controls.Add(_status);

            _write = AddBtn("写入 OBS", S(18), S(566), S(120));
            _write.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
            _write.Click += delegate { DoWrite(); };

            _restore = AddBtn("还原上次备份", S(150), S(566), S(120));
            _restore.Click += delegate { DoRestore(); };

            _close = AddBtn("关闭", S(584), S(566), S(98));
            _close.Click += delegate { Close(); };
            CancelButton = _close;

            LoadProfiles();
            UpdateUrl();
            RefreshStatus();
        }

        // ---------- 布局小工具 ----------

        void AddLabel(string text, int y)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.Text = text;
            l.SetBounds(S(18), y + S(4), S(126), S(22));
            l.ForeColor = _th.Text;
            Controls.Add(l);
        }

        TextBox AddText(int x, int y, int w)
        {
            TextBox t = new TextBox();
            t.SetBounds(x, y, w, S(26));
            Controls.Add(t);
            return t;
        }

        ComboBox AddCombo(int x, int y, int w)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.SetBounds(x, y, w, S(26));
            Controls.Add(c);
            return c;
        }

        Button AddBtn(string text, int x, int y, int w)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, S(32));
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = _th.Border;
            b.BackColor = _th.Card;
            b.ForeColor = _th.Accent;
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.MouseOverBackColor = _th.Hover;
            Controls.Add(b);
            return b;
        }

        // ---------- 找 OBS 配置目录 ----------

        // 普通安装：%APPDATA%\obs-studio。便携版：<OBS 目录>\config\obs-studio
        string FindObsConfigRoot()
        {
            try
            {
                string obsDir = P.ObsDir;
                if (obsDir.Length > 0)
                {
                    DirectoryInfo di = new DirectoryInfo(obsDir);
                    string baseDir = di.Parent == null ? "" : di.Parent.Parent == null ? "" : di.Parent.Parent.FullName;
                    if (baseDir.Length > 0)
                    {
                        string portable = Path.Combine(baseDir, @"config\obs-studio");
                        if (Directory.Exists(Path.Combine(portable, @"basic\profiles"))) return portable;
                    }
                }
            }
            catch { }

            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");
            if (Directory.Exists(Path.Combine(appData, @"basic\profiles"))) return appData;
            if (Directory.Exists(appData)) return appData;
            return "";
        }

        // OBS 把「当前用哪个配置方案」记在 user.ini 的 [Basic] Profile 里。
        // 靠这个才知道用户选的方案是不是真的正在生效。
        string ReadActiveProfile()
        {
            try
            {
                if (_root.Length == 0) return "";
                string ui = Path.Combine(_root, "user.ini");
                if (!File.Exists(ui)) return "";
                IniDoc doc = IniDoc.Load(ui);
                string p = doc.Get("Basic", "Profile");
                return p;
            }
            catch { return ""; }
        }

        void LoadProfiles()
        {
            _prof.Items.Clear();
            if (_root.Length == 0)
            {
                _tip.Text = "没找到 OBS 的配置目录，说明这台机器没装过 OBS，或 OBS 还没运行过一次。\r\n"
                          + "先装好并启动一次 OBS，再回来点「刷新」。";
                _write.Enabled = false;
                _restore.Enabled = false;
                return;
            }

            string dir = Path.Combine(_root, @"basic\profiles");
            if (!Directory.Exists(dir))
            {
                _tip.Text = "OBS 配置目录里还没有任何「配置方案」：\r\n先启动一次 OBS，它会自己建一个默认方案，再回来点「刷新」。";
                _write.Enabled = false;
                _restore.Enabled = false;
                return;
            }

            string latest = "";
            DateTime latestAt = DateTime.MinValue;
            foreach (string d in Directory.GetDirectories(dir))
            {
                string name = Path.GetFileName(d);
                if (!File.Exists(Path.Combine(d, "basic.ini"))) continue;
                _prof.Items.Add(name);
                DateTime t = File.GetLastWriteTime(Path.Combine(d, "basic.ini"));
                if (t > latestAt) { latestAt = t; latest = name; }
            }

            if (_prof.Items.Count == 0)
            {
                _tip.Text = "没有可用的配置方案，先打开一次 OBS 再刷新。";
                _write.Enabled = false;
                _restore.Enabled = false;
                return;
            }

            _write.Enabled = true;
            _restore.Enabled = true;
            _tip.Text = "这里改的是本机（推流端 A）的 OBS。填 B 机的主机名或 IP，"
                      + "B 机主界面点「复制推流地址」拿到的就是同一串。\r\n"
                      + "写入前会先关掉 OBS 并备份原配置，改坏了可以点「还原上次备份」。";

            // 优先默认到 OBS 正在用的方案；读不到就退回「最近改过的那个」
            string want = _activeName.Length > 0 ? _activeName : latest;
            int idx = 0;
            bool found = false;
            for (int i = 0; i < _prof.Items.Count; i++)
                if ((string)_prof.Items[i] == want) { idx = i; found = true; break; }
            if (!found) idx = 0;
            _prof.SelectedIndex = idx;
        }

        // ---------- 读现有配置填进界面 ----------

        void LoadFromProfile()
        {
            if (_profDir == null || !Directory.Exists(_profDir)) return;

            IniDoc ini = IniDoc.Load(Path.Combine(_profDir, "basic.ini"));

            // 服务器：从 service.json 里抠主机名，抠不到就留空等用户填
            string server = "";
            try
            {
                string sj = Path.Combine(_profDir, "service.json");
                if (File.Exists(sj))
                {
                    string text = File.ReadAllText(sj, Encoding.UTF8);
                    Match m = Regex.Match(text, "\"server\"\\s*:\\s*\"(.+?)\"");
                    if (m.Success) server = m.Groups[1].Value;
                    Match k = Regex.Match(text, "\"key\"\\s*:\\s*\"(.+?)\"");
                    if (k.Success && k.Groups[1].Value.Length > 0) _key.Text = k.Groups[1].Value;
                }
            }
            catch { }

            Match hm = Regex.Match(server, @"rtmp://([^:/]+)");
            _host.Text = hm.Success ? hm.Groups[1].Value : "";
            if (_key.Text.Length == 0) _key.Text = P.StreamKey;

            // 视频
            SelectRes(ini.Get("Video", "OutputCX"), ini.Get("Video", "OutputCY"));
            string fps = ini.Get("Video", "FPSCommon");
            if (fps.Length == 0) fps = "60";
            _fps.SelectedIndex = fps == "30" ? 1 : 0;

            // 编码器：文件里是什么就选什么，认不出来就「自动」
            string encId = ini.Get("AdvOut", "Encoder");
            if (encId.Length == 0) encId = ini.Get("SimpleOutput", "StreamEncoder");
            _enc.SelectedIndex = MatchEnc(encId);

            // 码率：编码器参数在 streamEncoder.json，不在 basic.ini
            string bit = "";
            try
            {
                string se = Path.Combine(_profDir, "streamEncoder.json");
                if (File.Exists(se))
                {
                    string text = File.ReadAllText(se, Encoding.UTF8);
                    Match m = Regex.Match(text, "\"bitrate\"\\s*:\\s*(\\d+)");
                    if (m.Success) bit = m.Groups[1].Value;
                }
            }
            catch { }
            if (bit.Length > 0) _bit.Text = bit;

            string abit = ini.Get("AdvOut", "Track1Bitrate");
            if (abit.Length == 0) abit = ini.Get("SimpleOutput", "ABitrate");
            _abit.Text = abit.Length > 0 ? abit : "192";

            UpdateUrl();
            RefreshStatus();
        }

        void SelectRes(string cx, string cy)
        {
            int w = 1920, h = 1080;
            int.TryParse(cx, out w);
            int.TryParse(cy, out h);
            for (int i = 0; i < ResNames.Length; i++)
            {
                Match m = Regex.Match(ResNames[i], @"(\d+)\s*×\s*(\d+)");
                if (m.Success && m.Groups[1].Value == w.ToString() && m.Groups[2].Value == h.ToString())
                {
                    _res.SelectedIndex = i;
                    return;
                }
            }
            _res.SelectedIndex = 0;
        }

        int MatchEnc(string id)
        {
            if (id.Length == 0) return 0;
            string low = id.ToLowerInvariant();
            if (low.Contains("x264")) return 1;
            if (low.Contains("nvenc")) return 2;
            if (low.Contains("qsv")) return 3;
            if (low.Contains("amf")) return 4;
            return 0;
        }

        void PasteClipboard()
        {
            try
            {
                string text = Clipboard.GetText();
                Match m = Regex.Match(text, @"rtmp://([^:/]+)");
                if (m.Success) { _host.Text = m.Groups[1].Value; return; }
                if (text.Trim().Length > 0 && !text.Contains("://")) { _host.Text = text.Trim(); return; }
                MessageBox.Show(this, "剪贴板里没有 rtmp:// 地址。在 B 机主界面点「复制推流地址」再来粘贴。",
                    "从剪贴板", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch { }
        }

        void UpdateUrl()
        {
            string h = _host.Text.Trim();
            _url.Text = h.Length == 0
                ? "（还没填接收端；形如 rtmp://主机名:1935/live/" + P.StreamKey + "）"
                : "rtmp://" + h + ":" + P.RelayPort + "/live/" + P.StreamKey;
        }

        void RefreshStatus()
        {
            if (_root.Length == 0) return;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("OBS 配置目录：" + _root);
            sb.AppendLine("中继端监听 rtmp://…/live/" + P.StreamKey + "（密钥不一致也能连上，但 ffmpeg 会在日志里告警，建议两边都填 " + P.StreamKey + "）");
            string typedKey = _key.Text.Trim();
            if (typedKey.Length > 0 && !string.Equals(typedKey, P.StreamKey, StringComparison.Ordinal))
                sb.AppendLine("提示：密钥栏填的是「" + typedKey + "」，与中继的默认值不一致（能连上，只是排查时多一行告警）。");
            if (_profDir != null && Directory.Exists(_profDir))
            {
                sb.AppendLine("当前方案目录：" + _profDir);
                sb.AppendLine("OBS 版本：" + (ObsMajor() > 0 ? ("主版本 " + ObsMajor()) : "未检测到（按 30+ 处理）")
                            + "　显卡：" + GpuVendor());
                // 选中的方案和正在用的不是一个时提一句，否则用户会以为改完没效果
                if (_activeName.Length > 0 && !_activeName.Equals(Path.GetFileName(_profDir), StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("注意：OBS 现在用的是「" + _activeName + "」，写入后要在 OBS 右下角切到这个方案才生效。");
                }
            }
            _status.Text = sb.ToString();
        }

        // ---------- 显卡与 OBS 版本 ----------

        string GpuVendor()
        {
            try
            {
                string key = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(key))
                {
                    if (k != null)
                    {
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (RegistryKey s = k.OpenSubKey(sub))
                            {
                                if (s == null) continue;
                                string desc = s.GetValue("DriverDesc") as string;
                                if (string.IsNullOrEmpty(desc)) continue;
                                if (desc.Contains("NVIDIA")) return "NVIDIA";
                                if (desc.Contains("Intel")) return "Intel";
                                if (desc.Contains("AMD") || desc.Contains("Radeon")) return "AMD";
                            }
                        }
                    }
                }
            }
            catch { }
            return "未知";
        }

        int ObsMajor()
        {
            try
            {
                if (_root.Length == 0) return 0;
                IniDoc g = IniDoc.Load(Path.Combine(_root, "global.ini"));
                int v;
                if (!int.TryParse(g.Get("General", "LastVersion"), out v) || v <= 0) return 0;
                return v >> 24;
            }
            catch { return 0; }
        }

        // 编码器 id 按 OBS 版本区分：30 之前 NVENC/QSV 还是旧 id，
        // 写错了 OBS 会提示「编码器不存在」直接起不了推流。
        string ResolveEncoder()
        {
            int sel = _enc.SelectedIndex;
            int major = ObsMajor();
            string vendor = GpuVendor();

            if (sel == 1) return "obs_x264";

            if (sel == 0)
            {
                if (vendor == "NVIDIA") sel = 2;
                else if (vendor == "Intel") sel = 3;
                else if (vendor == "AMD") sel = 4;
                else return "obs_x264";   // 认不出显卡就用软编，肯定能跑
            }

            if (sel == 2) return major >= 30 ? "obs_nvenc_h264_tex" : "jim_nvenc";
            if (sel == 3) return major >= 30 ? "obs_qsv11_v2" : "obs_qsv11";
            if (sel == 4) return "h264_texture_amf";
            return "obs_x264";
        }

        // ---------- 写入 ----------

        void DoWrite()
        {
            if (_profDir == null || !Directory.Exists(_profDir))
            {
                MessageBox.Show(this, "没选到 OBS 配置方案。先打开一次 OBS，再点「刷新」。",
                    "推流端设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string host = _host.Text.Trim();
            if (host.Length == 0)
            {
                MessageBox.Show(this, "还没填目标接收端（B 机的主机名或 IP）。", "推流端设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _host.Focus();
                return;
            }
            if (host.Contains(" ") || host.Contains("/") || host.Contains(":"))
            {
                MessageBox.Show(this, "接收端只填主机名或 IP，不要带端口、协议和斜杠。", "推流端设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _host.Focus();
                return;
            }

            int bitrate;
            if (!int.TryParse(_bit.Text.Trim(), out bitrate) || bitrate < 1000 || bitrate > 20000)
            {
                MessageBox.Show(this, "码率填 1000 – 20000 之间的整数（单位 kbps）。", "推流端设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _bit.Focus();
                return;
            }

            int abit;
            if (!int.TryParse(_abit.Text.Trim(), out abit) || abit < 64 || abit > 320) abit = 192;

            string key = _key.Text.Trim();
            if (key.Length == 0) key = P.StreamKey;

            // B 机中继在 /live/game 上监听。实测密钥不一致时 ffmpeg 仍会接收（只打一行告警），
            // 所以这里不是拦路，而是给一次"顺手对齐"的机会，免得日志里多出看不懂的告警。
            if (!string.Equals(key, P.StreamKey, StringComparison.Ordinal))
            {
                DialogResult kr = MessageBox.Show(this,
                    "B 机中继监听的是 rtmp://…/live/" + P.StreamKey + "，你现在填的是「" + key + "」。\r\n\r\n"
                    + "密钥不一致也能连上（ffmpeg 只在日志里告警一行），但为了一致、少踩坑，\r\n"
                    + "建议统一成「" + P.StreamKey + "」。要现在改过来吗？",
                    "串流密钥与中继默认值不同", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                if (kr == DialogResult.Cancel) return;
                if (kr == DialogResult.Yes)
                {
                    key = P.StreamKey;
                    _key.Text = key;
                }
            }
            if (key.IndexOf('"') >= 0 || key.IndexOf('\\') >= 0 ||
                key.IndexOf('\r') >= 0 || key.IndexOf('\n') >= 0)
            {
                MessageBox.Show(this, "串流密钥里不能有引号、反斜杠或换行。", "推流端设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _key.Focus();
                return;
            }

            int w, h;
            Match rm = Regex.Match(ResNames[_res.SelectedIndex], @"(\d+)\s*×\s*(\d+)");
            if (!rm.Success) { w = 1920; h = 1080; }
            else { w = int.Parse(rm.Groups[1].Value); h = int.Parse(rm.Groups[2].Value); }

            int fps = _fps.SelectedIndex == 1 ? 30 : 60;
            string encId = ResolveEncoder();

            // OBS 活着的时候写文件会被它退出时覆盖回去，必须先关干净
            if (Obs.Running())
            {
                DialogResult r = MessageBox.Show(this,
                    "OBS 正在运行。写入设置要先关掉它——正在直播会立刻中断，正在录制也会中断。\r\n\r\n现在关掉 OBS 并写入？",
                    "需要先关闭 OBS", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
                if (!CloseObs()) return;
            }

            string backup;
            if (!Backup(out backup)) return;

            string err;
            if (!ApplyTo(_profDir, w, h, fps, bitrate, abit, encId, key, host, out err))
            {
                MessageBox.Show(this, "写入失败：\r\n" + err + "\r\n\r\n原配置已备份在：\r\n" + backup,
                    "推流端设置", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string problems = VerifyTo(_profDir, w, h, fps, bitrate, encId, key, host);

            // 先按文件回填界面，再把「写好了、备份在哪」盖到状态栏上，
            // 反过来会被 RefreshStatus 冲掉
            LoadFromProfile();
            _status.Text = "已写入：" + Path.GetFileName(_profDir) + "\r\n备份：" + backup;

            StringBuilder ok = new StringBuilder();
            ok.AppendLine("设置已写入 OBS 配置「" + Path.GetFileName(_profDir) + "」。");
            ok.AppendLine();
            ok.AppendLine("服务器：" + "rtmp://" + host + ":" + P.RelayPort + "/live");
            ok.AppendLine("密钥：" + key);
            ok.AppendLine("画面：" + w + " × " + h + " @ " + fps + "fps，" + bitrate + " kbps CBR");
            ok.AppendLine("编码器：" + encId + "　音频：48kHz 立体声 " + abit + " kbps");
            ok.AppendLine();
            ok.AppendLine("备份在：" + backup);
            if (problems.Length > 0)
            {
                ok.AppendLine();
                ok.AppendLine("但下面几项回读不一致，建议重新打开界面确认：");
                ok.AppendLine(problems);
            }
            else ok.AppendLine("全部项目回读校验一致。");

            if (problems.Length == 0 && File.Exists(P.ObsExe))
            {
                if (MessageBox.Show(this, ok.ToString() + "\r\n要现在打开 OBS 吗？", "写入完成",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    try
                    {
                        ProcessStartInfo si = new ProcessStartInfo(P.ObsExe);
                        si.WorkingDirectory = P.ObsDir;
                        si.UseShellExecute = true;
                        Process.Start(si);
                    }
                    catch { }
                }
                return;
            }
            MessageBox.Show(this, ok.ToString(), "写入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // 备份只留最近 5 份，免得改来改去攒一堆
        void TrimBackups()
        {
            try
            {
                List<string> dirs = new List<string>();
                foreach (string d in Directory.GetDirectories(_profDir, "backup_*"))
                    dirs.Add(Path.GetFileName(d));
                dirs.Sort(StringComparer.Ordinal);
                while (dirs.Count > 5)
                {
                    Directory.Delete(Path.Combine(_profDir, dirs[0]), true);
                    dirs.RemoveAt(0);
                }
            }
            catch { }
        }

        bool CloseObs()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("obs64"))
                {
                    try { p.CloseMainWindow(); } catch { }
                }
                // OBS 有「确认退出」提示时会停在那儿，先给 6 秒正常退出；
                // 再不退才强制结束（强制结束不会冲掉我们后面写的文件）
                if (!WaitGone(6000))
                {
                    foreach (Process p in Process.GetProcessesByName("obs64"))
                    {
                        try { p.Kill(); } catch { }
                    }
                    WaitGone(4000);
                }
                if (!WaitGone(8000))
                {
                    MessageBox.Show(this, "OBS 关不掉（可能在弹框或卡住了），请手动退出 OBS 再试。",
                        "推流端设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "关闭 OBS 失败：" + ex.Message, "推流端设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        bool WaitGone(int ms)
        {
            DateTime end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                if (Process.GetProcessesByName("obs64").Length == 0) return true;
                System.Threading.Thread.Sleep(200);
            }
            return Process.GetProcessesByName("obs64").Length == 0;
        }

        bool Backup(out string dir)
        {
            dir = "";
            try
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                dir = Path.Combine(_profDir, "backup_" + stamp);
                Directory.CreateDirectory(dir);
                StringBuilder manifest = new StringBuilder();
                foreach (string f in new string[] { "basic.ini", "service.json", "streamEncoder.json" })
                {
                    string src = Path.Combine(_profDir, f);
                    if (!File.Exists(src)) continue;
                    File.Copy(src, Path.Combine(dir, f), true);
                    manifest.AppendLine(f);
                }
                // 记下这一份备份到底有哪些文件。还原时靠它判断
                // 「写入后新造出来的文件」要删掉，否则还原不彻底。
                File.WriteAllText(Path.Combine(dir, "_files.txt"), manifest.ToString(), new UTF8Encoding(false));
                TrimBackups();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "备份原配置失败，为安全起见不再写入：\r\n" + ex.Message,
                    "推流端设置", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        // static 版：把设置写进指定方案的目录。抽成 static 是为了能单独跑测试，
        // 不依赖窗口实例。参数含义与界面上一一对应。
        public static bool ApplyTo(string profDir,
                   int w, int h, int fps, int bitrate, int abit, string encId,
                   string key, string host, out string err)
        {
            err = "";
            try
            {
                // 方案目录里没有 basic.ini 说明选错了目录；继续写会凭空造一个残缺的 OBS 配置
                string iniPath = Path.Combine(profDir, "basic.ini");
                if (!File.Exists(iniPath))
                {
                    err = "方案目录里没有 basic.ini，可能选错了目录：" + profDir;
                    return false;
                }
                key = key ?? "";
                if (key.IndexOf('"') >= 0 || key.IndexOf('\\') >= 0 ||
                    key.IndexOf('\r') >= 0 || key.IndexOf('\n') >= 0)
                {
                    err = "串流密钥含非法字符（引号、反斜杠或换行）";
                    return false;
                }

                // 1) basic.ini
                IniDoc ini = IniDoc.Load(iniPath);
                ini.Set("Output", "Mode", "Advanced");
                ini.Set("Video", "BaseCX", w.ToString());
                ini.Set("Video", "BaseCY", h.ToString());
                ini.Set("Video", "OutputCX", w.ToString());
                ini.Set("Video", "OutputCY", h.ToString());
                ini.Set("Video", "FPSType", "0");
                ini.Set("Video", "FPSCommon", fps.ToString());
                ini.Set("Video", "ColorFormat", "NV12");
                ini.Set("Video", "ColorSpace", "709");
                ini.Set("Video", "ColorRange", "Partial");
                ini.Set("Audio", "SampleRate", "48000");
                ini.Set("Audio", "ChannelSetup", "Stereo");
                ini.Set("AdvOut", "ApplyServiceSettings", "true");
                ini.Set("AdvOut", "Encoder", encId);
                ini.Set("AdvOut", "TrackIndex", "1");
                ini.Set("AdvOut", "UseRescale", "false");
                ini.Set("AdvOut", "AudioEncoder", "ffmpeg_aac");
                ini.Set("AdvOut", "Track1Bitrate", abit.ToString());
                // 万一用户把输出模式切回「简单」，这两项也保持一致
                ini.Set("SimpleOutput", "VBitrate", bitrate.ToString());
                ini.Set("SimpleOutput", "ABitrate", abit.ToString());
                ini.Save(iniPath);

                // 2) service.json —— 推流目的地
                string sj = "{\r\n"
                          + "    \"type\": \"rtmp_custom\",\r\n"
                          + "    \"settings\": {\r\n"
                          + "        \"server\": \"rtmp://" + host + ":" + P.RelayPort + "/live\",\r\n"
                          + "        \"use_auth\": false,\r\n"
                          + "        \"bwtest\": false,\r\n"
                          + "        \"key\": \"" + key + "\"\r\n"
                          + "    }\r\n"
                          + "}";
                File.WriteAllText(Path.Combine(profDir, "service.json"), sj, new UTF8Encoding(false));

                // 3) streamEncoder.json —— 编码器参数，OBS 的视频码率/preset 都在这
                string profile = "high";
                string preset = encId.Contains("x264") ? "veryfast"
                              : encId.Contains("qsv") ? "balanced"
                              : encId.Contains("amf") ? "balanced"
                              : "p5";
                bool isNv = encId.Contains("nvenc");
                string se = "{\"bitrate\":" + bitrate
                          + ",\"rate_control\":\"CBR\""
                          + ",\"keyint_sec\":2"
                          + ",\"preset\":\"" + preset + "\""
                          + ",\"tuning\":\"" + (isNv ? "hq" : "ll") + "\""
                          + ",\"multipass\":\"" + (isNv ? "qres" : "disabled") + "\""
                          + ",\"profile\":\"" + profile + "\""
                          + ",\"bf\":2"
                          + ",\"lookahead\":false"
                          + "}";
                File.WriteAllText(Path.Combine(profDir, "streamEncoder.json"), se, new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        public static string VerifyTo(string profDir, int w, int h, int fps, int bitrate, string encId, string key, string host)
        {
            StringBuilder bad = new StringBuilder();
            try
            {
                IniDoc ini = IniDoc.Load(Path.Combine(profDir, "basic.ini"));
                Chk(bad, "输出模式", ini.Get("Output", "Mode"), "Advanced");
                Chk(bad, "画布分辨率", ini.Get("Video", "BaseCX") + "x" + ini.Get("Video", "BaseCY"),
                        w + "x" + h);
                Chk(bad, "输出分辨率", ini.Get("Video", "OutputCX") + "x" + ini.Get("Video", "OutputCY"),
                        w + "x" + h);
                Chk(bad, "帧率", ini.Get("Video", "FPSCommon"), fps.ToString());
                Chk(bad, "音频采样率", ini.Get("Audio", "SampleRate"), "48000");
                Chk(bad, "声道", ini.Get("Audio", "ChannelSetup"), "Stereo");
                Chk(bad, "编码器", ini.Get("AdvOut", "Encoder"), encId);

                string sj = File.ReadAllText(Path.Combine(profDir, "service.json"), Encoding.UTF8);
                Chk(bad, "服务器", Regex.Match(sj, "\"server\"\\s*:\\s*\"(.+?)\"").Groups[1].Value,
                        "rtmp://" + host + ":" + P.RelayPort + "/live");
                Chk(bad, "密钥", Regex.Match(sj, "\"key\"\\s*:\\s*\"(.+?)\"").Groups[1].Value, key);

                string se = File.ReadAllText(Path.Combine(profDir, "streamEncoder.json"), Encoding.UTF8);
                Chk(bad, "码率", Regex.Match(se, "\"bitrate\"\\s*:\\s*(\\d+)").Groups[1].Value, bitrate.ToString());
                Chk(bad, "关键帧间隔", Regex.Match(se, "\"keyint_sec\"\\s*:\\s*(\\d+)").Groups[1].Value, "2");
                if (!se.Contains("\"preset\"")) bad.AppendLine("· 编码器 preset 没写进去");
            }
            catch (Exception ex) { bad.AppendLine("回读失败：" + ex.Message); }
            return bad.ToString();
        }

        static void Chk(StringBuilder bad, string name, string got, string want)
        {
            if (got != want) bad.AppendLine("· " + name + "：期望 " + want + "，实际 " + got);
        }

        // ---------- 还原 ----------

        void DoRestore()
        {
            if (_profDir == null || !Directory.Exists(_profDir)) return;

            string last = null;
            foreach (string d in Directory.GetDirectories(_profDir, "backup_*"))
            {
                string name = Path.GetFileName(d);
                if (last == null || string.CompareOrdinal(name, Path.GetFileName(last)) > 0) last = d;
            }
            if (last == null)
            {
                MessageBox.Show(this, "这个方案下还没有备份记录。", "还原",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (MessageBox.Show(this, "把 OBS 配置还原到 " + Path.GetFileName(last) + " 那一份？\r\n"
                    + "还原后会丢掉这之后的所有改动。", "还原上次备份",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            if (Obs.Running())
            {
                if (MessageBox.Show(this, "还原也要先关掉 OBS，现在关掉？", "还原上次备份",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!CloseObs()) return;
            }

            try
            {
                int n = 0;
                // 备份里记了当时有哪些文件；备份没有、现在却存在的，
                // 是本次写入新造出来的，还原时一并删掉，否则等于没还原干净
                string mf = Path.Combine(last, "_files.txt");
                List<string> had = new List<string>();
                if (File.Exists(mf))
                    foreach (string line in File.ReadAllLines(mf, Encoding.UTF8))
                        if (line.Trim().Length > 0) had.Add(line.Trim());

                foreach (string f in new string[] { "basic.ini", "service.json", "streamEncoder.json" })
                {
                    string src = Path.Combine(last, f);
                    string dst = Path.Combine(_profDir, f);
                    if (File.Exists(src)) { File.Copy(src, dst, true); n++; }
                    else if (File.Exists(mf) && !had.Contains(f))
                    {
                        if (File.Exists(dst)) { File.Delete(dst); n++; }
                    }
                }
                _status.Text = "已还原 " + n + " 个文件：" + Path.GetFileName(last);
                LoadFromProfile();
                MessageBox.Show(this, "已还原到 " + Path.GetFileName(last) + "（" + n + " 个文件）。",
                    "还原完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "还原失败：" + ex.Message, "还原",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    // ================================================================
    // 极简 INI 读写：只做这个功能需要的事 —— 按节按键取、改、保留其它行
    // 不引第三方库，也不动原有注释和顺序，OBS 读起来和原来没差别。
    // ================================================================
    class IniDoc
    {
        class Sec
        {
            public string Name;
            public List<string> Lines = new List<string>();
        }

        List<Sec> _secs = new List<Sec>();
        List<string> _head = new List<string>();   // 第一个节之前的杂行

        public static IniDoc Load(string path)
        {
            IniDoc doc = new IniDoc();
            if (!File.Exists(path)) return doc;

            Sec cur = null;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string t = raw.Trim();
                if (t.StartsWith("[") && t.EndsWith("]") && t.Length > 2)
                {
                    cur = new Sec();
                    cur.Name = t.Substring(1, t.Length - 2);
                    doc._secs.Add(cur);
                    continue;
                }
                if (cur == null) doc._head.Add(raw);
                else cur.Lines.Add(raw);
            }
            return doc;
        }

        Sec Find(string name)
        {
            foreach (Sec s in _secs)
                if (s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return s;
            return null;
        }

        public string Get(string sec, string key)
        {
            Sec s = Find(sec);
            if (s == null) return "";
            foreach (string raw in s.Lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                if (line.Substring(0, i).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(i + 1).Trim();
            }
            return "";
        }

        public void Set(string sec, string key, string val)
        {
            Sec s = Find(sec);
            if (s == null)
            {
                s = new Sec();
                s.Name = sec;
                _secs.Add(s);
            }

            for (int i = 0; i < s.Lines.Count; i++)
            {
                string line = s.Lines[i].Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                int p = line.IndexOf('=');
                if (p <= 0) continue;
                if (line.Substring(0, p).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    s.Lines[i] = key + "=" + val;
                    return;
                }
            }
            s.Lines.Add(key + "=" + val);
        }

        public void Save(string path)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string h in _head) sb.AppendLine(h);
            foreach (Sec s in _secs)
            {
                sb.AppendLine("[" + s.Name + "]");
                foreach (string l in s.Lines) sb.AppendLine(l);
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
