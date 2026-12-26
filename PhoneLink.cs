using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DesktopNotes
{
    // ============================ 手机互联：设备信息 ============================
    internal class PhoneDev
    {
        public string Serial = "";
        public string State = "";
        public string Model = "";
        public bool Wifi;

        public bool Ok { get { return State == "device"; } }

        public string Title
        {
            get
            {
                string name = Model.Length > 0 ? Model : Serial;
                if (Wifi) name += " · 无线";
                else name += " · USB";
                if (State == "unauthorized") name += "（未允许调试）";
                else if (State == "offline") name += "（离线）";
                return name;
            }
        }
    }

    // ============================ 手机互联：偏好 ============================
    internal class PhonePrefs
    {
        public int Audio { get; set; }          // 0 仅电脑 1 仅手机 2 同时
        public int Orient { get; set; }         // 画面方向：0 自动（跟手机屏幕走）1 横屏 2 竖屏
        public int ViewRot { get; set; }        // 系统不让转的设备（折叠屏），靠 scrcpy 转画面：0 不转 / 90 顺时针 / 270 逆时针
        public string LastIp { get; set; } = "";
        public int WinW { get; set; }
        public int WinH { get; set; }
        public int WinSize { get; set; }        // 窗口版式：0 大窗（按钮在底部两排）1 小窗（按钮移到画面左右两侧竖排）
        public string Serial { get; set; } = "";
        public bool KeepFront { get; set; } = true;   // 投屏窗口钉在最前面

        private static string PathOf(string dataDir)
        {
            return Path.Combine(dataDir, "phone.json");
        }

        public static PhonePrefs Load(string dataDir)
        {
            try
            {
                string p = PathOf(dataDir);
                if (File.Exists(p))
                {
                    var v = JsonSerializer.Deserialize<PhonePrefs>(File.ReadAllText(p, Encoding.UTF8));
                    if (v != null) return v;
                }
            }
            catch { }
            return new PhonePrefs();
        }

        public void Save(string dataDir)
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                File.WriteAllText(PathOf(dataDir), JsonSerializer.Serialize(this), Encoding.UTF8);
            }
            catch { }
        }
    }

    // ============================ 手机互联：投屏引擎（内置 scrcpy） ============================
    internal static class PhoneTools
    {
        public const string Ver = "5.2";

        public static string DataRoot = "";
        public static string ToolsRoot { get { return Path.Combine(DataRoot, "tools"); } }
        public static string Dir { get { return Path.Combine(ToolsRoot, "scrcpy"); } }
        public static string ScrcpyExe { get { return Path.Combine(Dir, "scrcpy.exe"); } }
        public static string AdbExe { get { return Path.Combine(Dir, "adb.exe"); } }

        public static bool Ready
        {
            get
            {
                return File.Exists(ScrcpyExe) && File.Exists(AdbExe)
                    && File.Exists(Path.Combine(Dir, "scrcpy-server"));
            }
        }

        public static void Init(string dataDir)
        {
            if (dataDir != null && dataDir.Length > 0) DataRoot = dataDir;
        }

        private static readonly string[] Urls =
        {
            "https://ghfast.top/https://github.com/Genymobile/scrcpy/releases/download/v" + Ver + "/scrcpy-win64-v" + Ver + ".zip",
            "https://github.com/Genymobile/scrcpy/releases/download/v" + Ver + "/scrcpy-win64-v" + Ver + ".zip",
        };

        // 首次使用下载一次；下好解压到 data\tools\scrcpy
        public static bool Download(Action<string, int> report)
        {
            try { Directory.CreateDirectory(ToolsRoot); } catch { }
            string zip = Path.Combine(ToolsRoot, "scrcpy-win64.zip");
            string tmpDir = Path.Combine(ToolsRoot, "scrcpy-unzip");

            foreach (string u in Urls)
            {
                try
                {
                    if (report != null) report("正在下载投屏组件…", 0);
                    if (!Fetch(u, zip, report)) continue;
                    if (report != null) report("正在解压…", 99);
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                    ZipFile.ExtractToDirectory(zip, tmpDir);
                    string src = FindEngineDir(tmpDir);
                    if (src == null) continue;
                    try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
                    Directory.CreateDirectory(Dir);
                    foreach (string f in Directory.GetFiles(src))
                        File.Copy(f, Path.Combine(Dir, Path.GetFileName(f)), true);
                    try { File.Delete(zip); } catch { }
                    try { Directory.Delete(tmpDir, true); } catch { }
                    if (Ready) return true;
                }
                catch { }
            }
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            return false;
        }

        // 上次异常退出可能留下没人管的 scrcpy，开着模块时顺手清掉（只清本程序目录下的那个）
        public static void KillOrphans()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("scrcpy"))
                {
                    try
                    {
                        string path = p.MainModule.FileName;
                        if (!string.Equals(path, ScrcpyExe, StringComparison.OrdinalIgnoreCase)) continue;
                        p.Kill(true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string FindEngineDir(string root)
        {
            try
            {
                foreach (string f in Directory.GetFiles(root, "scrcpy.exe", SearchOption.AllDirectories))
                    return Path.GetDirectoryName(f);
            }
            catch { }
            return null;
        }

        private static bool Fetch(string url, string path, Action<string, int> report)
        {
            try
            {
                using (var hc = new HttpClient())
                {
                    hc.Timeout = TimeSpan.FromMinutes(10);
                    hc.DefaultRequestHeaders.UserAgent.ParseAdd("Deskro-Phone/1.0");
                    using (var resp = hc.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).Result)
                    {
                        resp.EnsureSuccessStatusCode();
                        long total = resp.Content.Headers.ContentLength ?? -1;
                        using (var st = resp.Content.ReadAsStreamAsync().Result)
                        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var buf = new byte[131072];
                            long got = 0;
                            int n, last = -1;
                            while ((n = st.Read(buf, 0, buf.Length)) > 0)
                            {
                                fs.Write(buf, 0, n);
                                got += n;
                                int pct = total > 0 ? (int)(got * 98 / total) : 50;
                                if (pct != last)
                                {
                                    last = pct;
                                    if (report != null)
                                    {
                                        string mb = (got / 1048576.0).ToString("0.0");
                                        report(total > 0
                                            ? "正在下载投屏组件… " + (got * 100 / total) + "%（" + mb + " MB）"
                                            : "正在下载投屏组件… " + mb + " MB", pct);
                                    }
                                }
                            }
                        }
                    }
                }
                var fi = new FileInfo(path);
                return fi.Exists && fi.Length > 4 * 1024 * 1024;
            }
            catch { return false; }
        }
    }

    // ============================ 手机互联：adb 命令行 ============================
    internal static class AdbCli
    {
        public static string Run(string args, int timeoutMs = 20000)
        {
            if (!File.Exists(PhoneTools.AdbExe)) return "";
            var psi = new ProcessStartInfo(PhoneTools.AdbExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = PhoneTools.Dir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var so = p.StandardOutput.ReadToEndAsync();
                    var se = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(true); } catch { }
                        return "";
                    }
                    string a = so.Result;
                    string b = se.Result;
                    if (b.Length > 0) a = a.Length > 0 ? a + "\n" + b : b;
                    return a.Trim();
                }
            }
            catch { return ""; }
        }

        public static List<PhoneDev> Devices()
        {
            var list = Parse(Run("devices -l", 25000));
            if (list.Count > 0) return list;
            // 一次都没认到设备时，adb 服务常会卡在旧状态，重启一次再找
            try
            {
                Run("kill-server", 15000);
                Thread.Sleep(600);
                Run("start-server", 25000);
                Thread.Sleep(1200);
                list = Parse(Run("devices -l", 25000));
            }
            catch { }
            return list;
        }

        private static List<PhoneDev> Parse(string outp)
        {
            var list = new List<PhoneDev>();
            if (outp == null || outp.Length == 0) return list;
            foreach (string raw in outp.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("List of devices")) continue;
                if (line.StartsWith("*")) continue;
                if (line.StartsWith("adb server")) continue;
                var parts = Regex.Split(line, "\\s+");
                if (parts.Length < 2) continue;
                string st = parts[1];
                if (st != "device" && st != "offline" && st != "unauthorized" && st != "authorizing" && st != "recovery") continue;
                var d = new PhoneDev { Serial = parts[0], State = st };
                foreach (string kv in parts)
                    if (kv.StartsWith("model:")) d.Model = kv.Substring(6).Replace('_', ' ');
                d.Wifi = d.Serial.Contains(":");
                list.Add(d);
            }
            return list;
        }

        public static int Sdk(string serial)
        {
            string s = Run(Dev(serial) + " shell getprop ro.build.version.sdk", 15000).Trim();
            int v;
            if (int.TryParse(Regex.Match(s, "\\d+").Value, out v)) return v;
            return 0;
        }

        public static string Dev(string serial)
        {
            return serial == null || serial.Length == 0 ? "" : "-s " + serial + " ";
        }

        // adb shell 里的单引号转义
        public static string Sh(string s)
        {
            if (s == null) return "''";
            return "'" + s.Replace("'", "'\\''") + "'";
        }

        // 本地路径（Windows）用双引号
        public static string Q(string s)
        {
            return "\"" + (s ?? "") + "\"";
        }
    }

    // ============================ 手机互联：无边框窗口底座 ============================
    internal class PhoneWin : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);

        protected Panel Head;
        protected Label TitleLb;
        protected IconBtn CloseBtn;
        protected IconBtn MinBtn;
        protected FrontChip KeepChip;
        protected Label DevLb;
        protected ToolTip Tip;
        public bool Moved;   // 用户自己拖过窗口，之后自动适配尺寸时不要再把它拽回屏幕正中

        // 关键：WS_CLIPCHILDREN。视频窗口是 SetParent 挂进来的原生子窗口，WinForms 并不知道它存在，
        // 窗体自己刷新时会用双缓冲位图把整块客户区刷一遍，连视频区一起盖掉，看着就是整窗在闪。
        // 打上这个样式，窗体绘制时 GDI 会把所有子窗口区域让出来
        private const int WS_CLIPCHILDREN = 0x02000000;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= WS_CLIPCHILDREN;
                return cp;
            }
        }

        public PhoneWin(string title, Size size, Size minSize)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            AppIcon.Apply(this);
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            Font = Theme.FR(14f);
            ClientSize = size;
            MinimumSize = minSize;
            KeyPreview = true;
            // 缩放时整块重画，否则旧边缘那一圈线会残留在窗口里
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

            Tip = new ToolTip { InitialDelay = 250, ReshowDelay = 100 };

            Head = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(1, 1, ClientSize.Width - 2, 44) };
            // 自己跟着鼠标挪窗口：交给系统的 HTCAPTION 拖动在无边框窗口上会失效/回弹
            Head.MouseDown += (s, e) => DragStart(e);
            Controls.Add(Head);
            // 拖动开始以后鼠标被窗体接住，后面的移动/抬手都从窗体上收
            MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && e.Y <= 44) DragStart(e); };
            MouseMove += (s, e) => DragMove();
            MouseUp += (s, e) => DragEnd();

            TitleLb = new Label
            {
                Text = title,
                AutoSize = false,
                BackColor = Color.Transparent,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Bold),
                Bounds = new Rectangle(14, 8, 240, 28),
                TextAlign = ContentAlignment.MiddleLeft
            };
            TitleLb.MouseDown += (s, e) => DragStart(e);
            Head.Controls.Add(TitleLb);

            CloseBtn = new IconBtn("✕", 13f) { Bounds = new Rectangle(0, 9, 26, 26) };
            Tip.SetToolTip(CloseBtn, "关闭");
            CloseBtn.Click += (s, e) => Close();
            Head.Controls.Add(CloseBtn);

            // 独立窗口，需要自己的最小化
            MinBtn = new IconBtn("—", 13f) { Bounds = new Rectangle(0, 9, 26, 26) };
            Tip.SetToolTip(MinBtn, "最小化");
            MinBtn.Click += (s, e) => WindowState = FormWindowState.Minimized;
            Head.Controls.Add(MinBtn);

            LayoutHead();
        }

        protected void LayoutHead()
        {
            if (Head == null || CloseBtn == null) return;
            Head.Bounds = new Rectangle(1, 1, ClientSize.Width - 2, 44);
            CloseBtn.Location = new Point(Head.Width - 34, 9);
            if (MinBtn != null) MinBtn.Location = new Point(Head.Width - 64, 9);
            if (KeepChip != null)
            {
                // 宽度按「点 + 文字 + 四边留白」收紧，右边贴着最小化按钮留 6px
                int cw2 = Math.Max(56, KeepChip.FitWidth());
                KeepChip.Bounds = new Rectangle(Math.Max(60, Head.Width - 70 - cw2), 9, cw2, 26);
            }
            if (TitleLb != null) TitleLb.Width = Math.Max(50, Head.Width - 170);
            // 设备名那块文字只占标题右边的空档，别伸到「保持前端」胶囊底下（它会把自己的白底刷到胶囊上）
            if (DevLb != null)
            {
                int lbX = 96;
                int lbRight = (KeepChip != null ? KeepChip.Left : Head.Width - 70) - 6;
                DevLb.Bounds = new Rectangle(lbX, 12, Math.Max(0, lbRight - lbX), 24);
            }
            if (KeepChip != null) KeepChip.BringToFront();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Theme.Line))
                e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        private const int WM_NCHITTEST = 0x84;
        private const int WM_NCLBUTTONDOWN = 0xA1;

        private int _rsHit;                 // 正在拖的边，0 表示没在缩放
        private Point _rsCursor;            // 按下时的屏幕坐标
        protected Rectangle _rsRect;        // 按下时的窗口矩形

        private bool _dragging;             // 正在拖动整窗
        private Point _dragOff;             // 按下时鼠标相对窗口左上角的偏移

        // 整窗拖动：记下鼠标与窗口的相对位置，移动时直接改 Location，不依赖系统拖动循环
        private void DragStart(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_dragging) return;          // 已经在拖了就别再重置基准点，否则窗口会自己往前跳
            Moved = true;
            var p = Cursor.Position;
            _dragOff = new Point(p.X - Location.X, p.Y - Location.Y);
            _dragging = true;
            Capture = true;
        }

        private void DragMove()
        {
            if (!_dragging) return;
            // 左键其实已经松了（点击后会漏进来一串 MouseMove），当次拖动立刻结束，
            // 否则窗口会按过期基准点往鼠标那边一下下窜
            if ((Control.MouseButtons & MouseButtons.Left) == 0) { DragEnd(); return; }
            var p = Cursor.Position;
            var np = new Point(p.X - _dragOff.X, p.Y - _dragOff.Y);
            if (np != Location) Location = np;
        }

        private void DragEnd()
        {
            if (!_dragging) return;
            _dragging = false;
            Capture = false;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal && AllowEdgeResize)
            {
                base.WndProc(ref m);
                if ((int)m.Result == 1)
                {
                    int lp = (int)(long)m.LParam;
                    int sx = (short)(lp & 0xFFFF);
                    int sy = (short)((lp >> 16) & 0xFFFF);
                    var pt = PointToClient(new Point(sx, sy));
                    const int g = 6;
                    bool l = pt.X <= g, r = pt.X >= ClientSize.Width - g;
                    bool t = pt.Y <= g, b = pt.Y >= ClientSize.Height - g;
                    int hit = 0;
                    if (t && l) hit = 13;
                    else if (t && r) hit = 14;
                    else if (b && l) hit = 16;
                    else if (b && r) hit = 17;
                    else if (l) hit = 10;
                    else if (r) hit = 11;
                    else if (t) hit = 12;
                    else if (b) hit = 15;
                    if (hit != 0) m.Result = (IntPtr)hit;
                }
                return;
            }

            // 这个窗口是无边框的，没有 WS_THICKFRAME。直接交给系统去拖边，
            // 系统只会画一圈虚线框（就是那个虚线），窗口尺寸其实一点不变，
            // 松手后虚线还留在边上。所以四边缩放自己做：按下记起点，移动直接改 Bounds。
            if (m.Msg == WM_NCLBUTTONDOWN && WindowState == FormWindowState.Normal)
            {
                int hit = (int)m.WParam;
                if (hit >= 10 && hit <= 17)
                {
                    _rsHit = hit;
                    _rsCursor = Cursor.Position;
                    _rsRect = Bounds;
                    Capture = true;
                    return;
                }
            }
            if (_rsHit != 0 && m.Msg == 0x0200)      // WM_MOUSEMOVE
            {
                DragResize();
                return;
            }
            if (_rsHit != 0 && m.Msg == 0x0202)      // WM_LBUTTONUP
            {
                _rsHit = 0;
                Capture = false;
                Invalidate();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) _rsHit = 0;
        }

        private void DragResize()
        {
            var cur = Cursor.Position;
            int dx = cur.X - _rsCursor.X, dy = cur.Y - _rsCursor.Y;
            int minW = MinimumSize.Width > 0 ? MinimumSize.Width : 300;
            int minH = MinimumSize.Height > 0 ? MinimumSize.Height : 400;
            int left = _rsRect.Left, top = _rsRect.Top, right = _rsRect.Right, bottom = _rsRect.Bottom;
            bool l = _rsHit == 10 || _rsHit == 13 || _rsHit == 16;
            bool r = _rsHit == 11 || _rsHit == 14 || _rsHit == 17;
            bool t = _rsHit == 12 || _rsHit == 13 || _rsHit == 14;
            bool b = _rsHit == 15 || _rsHit == 16 || _rsHit == 17;
            if (l) left = Math.Min(_rsRect.Left + dx, right - minW);
            if (r) right = Math.Max(_rsRect.Right + dx, left + minW);
            if (t) top = Math.Min(_rsRect.Top + dy, bottom - minH);
            if (b) bottom = Math.Max(_rsRect.Bottom + dy, top + minH);
            var nr = Rectangle.FromLTRB(left, top, right, bottom);
            ApplyAspect(ref nr, l, t, r, b);
            if (nr != Bounds) Bounds = nr;
        }

        // 拖边/拖角缩放时给子类一个按比例约束的机会（手机投屏要保证画面不变形，这里是空的）
        protected virtual void ApplyAspect(ref Rectangle nr, bool left, bool top, bool right, bool bottom) { }

        // 子类可接调试日志 / 报自己的画面比例
        protected virtual void Trace(string s) { }
        protected virtual double AspectHint { get { return 0; } }

        // 允许拖边改尺寸吗？手机投屏窗尺寸由手机画面比例决定，不给拖（拖了也只会变形/打架）
        protected virtual bool AllowEdgeResize { get { return true; } }

        // 只把窗口收进屏幕里，不改变用户放的位置
        public void KeepOnScreen()
        {
            var wa = (Screen.FromHandle(Handle) ?? Screen.PrimaryScreen).WorkingArea;
            int x = Math.Min(Math.Max(Location.X, wa.Left), Math.Max(wa.Left, wa.Right - Width));
            int y = Math.Min(Math.Max(Location.Y, wa.Top), Math.Max(wa.Top, wa.Bottom - Height));
            if (x != Location.X || y != Location.Y) Location = new Point(x, y);
        }

        public void CenterOn(Form owner)
        {
            // 开在哪块屏：优先主程序所在那块，没主程序就按鼠标所在屏
            Screen sc = owner != null && !owner.IsDisposed && owner.Visible
                ? (Screen.FromHandle(owner.Handle) ?? Screen.PrimaryScreen)
                : (Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen);
            if (sc == null) sc = Screen.PrimaryScreen;
            var wa = sc.WorkingArea;
            int x = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
            int y = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
            Location = new Point(x, y);
        }
    }

    // ============================ 手机互联：单行输入框 ============================
    internal class PhoneInputForm : PhoneWin
    {
        private readonly TextBox _box;

        public string Value { get { return _box.Text.Trim(); } }

        public PhoneInputForm(string title, string label, string initial)
            : base(title, new Size(360, 168), new Size(320, 168))
        {
            var lb = new Label
            {
                Text = label,
                AutoSize = false,
                Bounds = new Rectangle(16, 52, 328, 22),
                ForeColor = Theme.Sub,
                BackColor = Color.Transparent,
                Font = Theme.FR(13f)
            };
            Controls.Add(lb);

            _box = new TextBox
            {
                Bounds = new Rectangle(16, 76, 328, 26),
                Font = Theme.FR(14f),
                BorderStyle = BorderStyle.FixedSingle,
                Text = initial ?? ""
            };
            Controls.Add(_box);

            var ok = new FlatButton { Text = "确定", TextSize = 13f, Bounds = new Rectangle(272, 116, 72, 30) };
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(ok);

            var no = new PillButton { Text = "取消", Bounds = new Rectangle(200, 116, 62, 30) };
            no.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(no);

            AcceptButton = null;
            Load += (s, e) =>
            {
                CenterOn(Owner);
                _box.SelectAll();
                _box.Focus();
            };
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
        }
    }

    // ============================ 手机互联：文本查看 ============================
    internal class PhoneTextForm : PhoneWin
    {
        public PhoneTextForm(string title, string text)
            : base(title, new Size(520, 560), new Size(360, 320))
        {
            TitleLb.Text = title;
            var box = new TextBox
            {
                Bounds = new Rectangle(12, 50, ClientSize.Width - 24, ClientSize.Height - 62),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 13f, FontStyle.Regular, GraphicsUnit.Pixel),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Text = text
            };
            Controls.Add(box);
            Resize += (s, e) => box.Bounds = new Rectangle(12, 50, ClientSize.Width - 24, ClientSize.Height - 62);
            Load += (s, e) => CenterOn(Owner);
        }
    }

    // ============================ 手机互联：无线连接 ============================
    internal class PhoneWifiForm : PhoneWin
    {
        private readonly TextBox _ip, _pairPort, _code, _port;

        public string Ip { get { return _ip.Text.Trim(); } }
        public string PairPort { get { return _pairPort.Text.Trim(); } }
        public string Code { get { return _code.Text.Trim(); } }
        public string Port { get { return _port.Text.Trim().Length == 0 ? "5555" : _port.Text.Trim(); } }

        public PhoneWifiForm(string lastIp)
            : base("无线连接手机", new Size(400, 380), new Size(380, 380))
        {
            int y = 50;
            Label Make(string t)
            {
                var l = new Label
                {
                    Text = t,
                    AutoSize = false,
                    Bounds = new Rectangle(16, y, 368, 20),
                    ForeColor = Theme.Sub,
                    BackColor = Color.Transparent,
                    Font = Theme.FR(12.5f)
                };
                y += 22;
                Controls.Add(l);
                return l;
            }
            TextBox MakeBox(string text)
            {
                var b = new TextBox
                {
                    Bounds = new Rectangle(16, y, 368, 26),
                    Font = Theme.FR(13.5f),
                    BorderStyle = BorderStyle.FixedSingle,
                    Text = text ?? ""
                };
                y += 34;
                Controls.Add(b);
                return b;
            }

            Make("手机 IP（设置 → 开发者选项 → 无线调试 里能看到）");
            _ip = MakeBox(lastIp);
            Make("配对端口 + 配对码（首次无线连接需要，已在同一 WiFi 下连过可留空）");
            _pairPort = MakeBox("");
            _pairPort.Width = 150;
            _code = MakeBox("");
            _code.Left = 176;
            _code.Width = 208;
            _code.Top = _pairPort.Top;
            Make("连接端口（一般不用改）");
            _port = MakeBox("5555");
            _port.Width = 120;

            var hint = new Label
            {
                Text = "配对成功后会记住这台手机，下次直接点连接即可。",
                AutoSize = false,
                Bounds = new Rectangle(16, y, 368, 20),
                ForeColor = Theme.Dim,
                BackColor = Color.Transparent,
                Font = Theme.FR(12f)
            };
            Controls.Add(hint);

            var ok = new FlatButton { Text = "配对并连接", TextSize = 13f, Bounds = new Rectangle(246, ClientSize.Height - 44, 138, 30) };
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(ok);

            var cancel = new PillButton { Text = "取消", Bounds = new Rectangle(176, ClientSize.Height - 43, 62, 28) };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(cancel);

            Load += (s, e) => CenterOn(Owner);
        }
    }

    // 画面宿主面板：带 WS_CLIPCHILDREN，父面板重绘时不会去擦视频子窗口那块区域；
    // 也不做背景擦除（Opaque + 自己填色），避免每次刷新先把视频区刷成底色再等子窗口画回来，看着就像闪一下
    internal class StagePanel : Panel
    {
        private const int WS_CLIPCHILDREN = 0x02000000;

        public StagePanel()
        {
            SetStyle(ControlStyles.Opaque, true);
            SetStyle(ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.AllPaintingInWmPaint, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= WS_CLIPCHILDREN;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // 不擦背景：整块由 OnPaint 自己填，子窗口区域已被 WS_CLIPCHILDREN 让出来
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
        }
    }

    // ============================ 手机互联：主窗口（投屏） ============================
    internal class PhoneLinkForm : PhoneWin
    {
        [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", CharSet = CharSet.Unicode)] private static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr val);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int idx, int val);
        [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr p);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr rgn, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
        private delegate bool EnumProc(IntPtr h, IntPtr p);

        private enum Cover { Download, Device, Wait, Error, None }

        private readonly string _dataDir;
        private readonly PhonePrefs _prefs;

        private Panel _stage;
        private Panel _bottom;
        private Panel _nav;
        private Panel _navL, _navR;        // 小窗版式：第一排键竖排在画面左侧，第二排键竖排在画面右侧
        private readonly List<PillButton> _navKeys = new List<PillButton>();
        private PillButton _btnAudio, _btnScreen, _btnFiles, _btnStop, _btnVolDown;
        private ContextMenuStrip _audioMenu, _screenMenu;
        private Label _devLb;

        private Panel _cover;
        private Label _coverTitle, _coverHint;
        private ListBox _devList;
        private FlatButton _btnConnect, _btnDownload;
        private PillButton _btnRefresh, _btnWifi, _btnUsbWifi;
        private Panel _dlTrack, _dlFill;
        private TextBox _errBox;

        private Process _proc;
        private Process _orientProc;       // 手机那头跑的方向监听（只起一个 adb 进程，不刷进程）
        private IntPtr _child = IntPtr.Zero;
        private System.Windows.Forms.Timer _findTimer;
        private int _findTries;
        private int _mirrorRetry;
        private string _vcodec = "h264";   // 先用 H.264：HEVC 在部分显卡驱动上解出来是绿条/花屏，先保稳，需要再手动换 H.265
        private int _viewRot;              // 0 / 90 / 270，折叠屏这类转不动的机器靠它把画面转过来
        private System.Windows.Forms.Timer _watchTimer;
        private System.Windows.Forms.Timer _sizeTimer;      // 只盯自家窗口，不碰手机：手机画面比例一变就跟着套
        private int _lastChildW, _lastChildH;              // 上一次我们给画面窗口设的尺寸
        private int _lastFitW, _lastFitH;                  // 上一次按哪个画面尺寸套过窗口
        private int _lastOrientW, _lastOrientH;            // 手机最近一次报上来的显示尺寸
        private bool _rotRestarted;                        // 这一轮已经因为旋转角重开过一次投屏，防止来回重连
        private int _lastRotRestartTicks;                  // 上次因角度重开的时间戳，做 3 秒冷却，避免反复重连
        private System.Windows.Forms.Timer _orientTimer;   // 「自动」时盯着手机屏幕方向，变了就跟着变
        private bool _lastDevLand;
        private int _orientBusy;
        private int _watchTries;
        private int _fixTries;             // 已纠正画面尺寸的次数，防止和 SDL 反复抢尺寸
        private bool _layBusy;             // 正在排版，避免 OnResize 叠进来反复排
        private string _serial;
        private string _model = "";
        private int _sdk;
        private List<PhoneDev> _devs = new List<PhoneDev>();
        private string _titleTag = "DeskroMirror";
        private PhoneFilesForm _files;
        private readonly StringBuilder _log = new StringBuilder();

        public PhoneLinkForm(string dataDir)
            : base("手机连接", new Size(400, 900), new Size(200, 340))
        {
            _dataDir = dataDir;
            PhoneTools.Init(dataDir);
            _prefs = PhonePrefs.Load(dataDir);
            // 0 跟随画面 / 1 横屏 / 2 竖屏；老配置里其它值一律当「跟随画面」
            if (_prefs.Orient < 0 || _prefs.Orient > 2) _prefs.Orient = 0;
            // 上次用过的客户端旋转角（0 / 90 / 180 / 270），连线时会按手机当前状态重新算一次
            _viewRot = _prefs.ViewRot == 90 || _prefs.ViewRot == 180 || _prefs.ViewRot == 270 ? _prefs.ViewRot : 0;
            _prefs.ViewRot = _viewRot;

            BuildUi();
            ApplyWinSize();      // 大窗（按钮在底部）/ 小窗（按钮竖排在两侧），按上次的选择摆

            // 右上角「保持前端」开关：绿点亮着 = 窗口压在别的窗口上面；红点 = 普普通通的窗口
            _keepFront = _prefs.KeepFront;
            KeepChip = new FrontChip { Bounds = new Rectangle(0, 9, 92, 26), On = _keepFront, Caption = "保持前端" };
            Tip.SetToolTip(KeepChip, "保持前端：开着就一直显示在最上面");
            KeepChip.Click += (s, e) => SetKeepFront(KeepChip.On);
            Head.Controls.Add(KeepChip);
            LayoutHead();
            ApplyKeepFront();

            // 画面窗口是跟着我们的：窗口挪动/最小化/恢复时都要同步摆一次位置
            Move += (s, e) => { if (_child != IntPtr.Zero) MoveChildAsync(); };
            LocationChanged += (s, e) => { if (_child != IntPtr.Zero) MoveChildAsync(); };
            VisibleChanged += (s, e) => { if (_child != IntPtr.Zero) MoveChildAsync(); };

            Load += (s, e) =>
            {
                ApplyWinSize();          // 按上次选的大窗/小窗先把按钮摆好，再算窗口尺寸
                if (_prefs.WinW >= 200 && _prefs.WinH >= 300)
                    ClientSize = new Size(_prefs.WinW, _prefs.WinH);
                CenterOn(Owner);
                LayoutAll();
                if (_prefs.Orient == 1 && ClientSize.Width < 600) ResizeForOrientation(true);
                // 换到小屏电脑上，上次的尺寸可能比屏幕还高（下面两排键会被屏幕裁掉）。
                // 这里按「盘面比例」重套一次：绝不能按整窗比例缩，那样盘面比例会歪，画面左右就出黑边
                // capToSource=false：上次窗口大小只用来定比例，不能反过来压小这次要开的尺寸
                FitToAspect(Math.Max(40, _stage.Width), Math.Max(40, _stage.Height), false);
                KeepOnScreen();
                // 上次的窗口尺寸（已经是按手机屏幕比例套好的），先按它开；连上以后再按手机实际分辨率校一次
                if (!PhoneTools.Ready) ShowCover(Cover.Download);
                else { PhoneTools.KillOrphans(); RefreshDevices(); }

                // 自动化测试用：DESKRO_FIT=1176x2480 直接按这个手机分辨率套窗口，没有真机也能验版式
                string fit = Environment.GetEnvironmentVariable("DESKRO_FIT");
                if (!string.IsNullOrEmpty(fit))
                {
                    var fm = Regex.Match(fit, @"^(\d+)x(\d+)$");
                    if (fm.Success)
                    {
                        int fw = int.Parse(fm.Groups[1].Value), fh = int.Parse(fm.Groups[2].Value);
                        BeginInvoke(new Action(() => FitToAspect(fw, fh)));
                    }
                }

                // 自动化测试用：DESKRO_ROT=p/l 直接按竖屏/横屏走一遍，不走菜单
                string force = Environment.GetEnvironmentVariable("DESKRO_ROT");
                if (force == "p" || force == "l")
                    BeginInvoke(new Action(() =>
                    {
                        bool land = force == "l";
                        SetOrientation(land ? 1 : 2);
                        if (SelectedDev() != null) ConnectSelected();
                    }));
            };
            FormClosing += (s, e) => { StopMirror(); SavePrefs(); };
        }

        private void SavePrefs()
        {
            try
            {
                _prefs.WinW = ClientSize.Width;
                _prefs.WinH = ClientSize.Height;
                _prefs.Save(_dataDir);
            }
            catch { }
        }

        private bool _keepFront;

        // 临时诊断：只有 DESKRO_DBG=1 时才写日志，平时一点都不写
        internal static void Dbg(string s)
        {
            try
            {
                if (Environment.GetEnvironmentVariable("DESKRO_DBG") != "1") return;
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "deskro_fit.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        // 保持前端：开着就 TopMost，关掉就是普通窗口，会被别的程序压住
        private void ApplyKeepFront()
        {
            try { TopMost = _keepFront; } catch { }
            if (KeepChip != null) { KeepChip.On = _keepFront; KeepChip.Invalidate(); }
            ApplyChildZ();
        }

        // 画面窗口是另一个进程的顶层窗口，它自己不知道我们「保持前端」还是「普通窗口」。
        // 两层的前后层级必须一起改，否则我们一置顶，画面就被压在窗框底下 —— 看上去就是连上了黑屏，
        // 点一下这个开关才突然出画面（以前就是这个毛病）。
        private void ApplyChildZ()
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                SetWindowPos(_child, _keepFront ? new IntPtr(-1) : new IntPtr(-2),  // HWND_TOPMOST / HWND_NOTOPMOST
                             0, 0, 0, 0,
                             0x0001    // SWP_NOSIZE
                           | 0x0002    // SWP_NOMOVE
                           | 0x0010);  // SWP_NOACTIVATE
            }
            catch { }
        }

        private void SetKeepFront(bool on)
        {
            _keepFront = on;
            _prefs.KeepFront = on;
            _prefs.Save(_dataDir);
            ApplyKeepFront();
            MoveChildAsync();
        }

        private void BuildUi()
        {
            _devLb = new Label
            {
                Text = "",
                AutoSize = false,
                BackColor = Color.Transparent,
                ForeColor = Theme.Sub,
                Font = Theme.FR(12.5f),
                Bounds = new Rectangle(90, 12, 200, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            Head.Controls.Add(_devLb);
            DevLb = _devLb;

            _stage = new StagePanel { BackColor = Color.FromArgb(18, 18, 20), Bounds = new Rectangle(6, 46, 388, 800) };
            Controls.Add(_stage);

            _bottom = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(6, 850, 388, 46) };
            Controls.Add(_bottom);

            // 第二排：声音（菜单）/ 显示（菜单）/ 文件 / 断开 / 音量-
            _btnAudio = new PillButton { Text = "声音 ▾" };
            Tip.SetToolTip(_btnAudio, "声音输出：仅电脑 / 仅手机 / 同时");
            _btnAudio.Click += (s, e) => ShowAudioMenu();
            _bottom.Controls.Add(_btnAudio);

            _btnScreen = new PillButton { Text = "画面 ▾" };
            Tip.SetToolTip(_btnScreen, "画面方向：横屏 / 竖屏 / 自动");
            _btnScreen.Click += (s, e) => ShowScreenMenu();
            _bottom.Controls.Add(_btnScreen);

            _btnFiles = new PillButton { Text = "文件" };
            Tip.SetToolTip(_btnFiles, "手机文件管理");
            _btnFiles.Click += (s, e) => OpenFiles();
            _bottom.Controls.Add(_btnFiles);

            _btnStop = new PillButton { Text = "断开" };
            Tip.SetToolTip(_btnStop, "断开投屏");
            _btnStop.Click += (s, e) => { StopMirror(); ShowCover(PhoneTools.Ready ? Cover.Device : Cover.Download); RefreshDevices(); };
            _bottom.Controls.Add(_btnStop);

            _btnVolDown = new PillButton { Text = "音量-" };
            Tip.SetToolTip(_btnVolDown, "音量减");
            _btnVolDown.Click += (s, e) => SendKey(25);
            _bottom.Controls.Add(_btnVolDown);

            // 第一排：返回 / 主页 / 任务 / 电源 / 音量+
            _nav = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(6, 760, 388, 44) };
            Controls.Add(_nav);

            // 小窗版式用的两条竖排键列（默认隐藏，切到小窗时再把键挪进来）
            _navL = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(6, 46, 56, 600), Visible = false };
            _navR = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(6, 46, 56, 600), Visible = false };
            Controls.Add(_navL);
            Controls.Add(_navR);
            MakeKey("返回", 4, "返回上一级");
            MakeKey("主页", 3, "回到手机桌面");
            MakeKey("任务", 187, "最近任务");
            MakeKey("电源", 26, "锁屏 / 亮屏");
            MakeKey("音量+", 24, "音量加");

            // ===== 覆盖层（未投屏时显示）=====
            _cover = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(20, 60, 340, 250) };
            _stage.Controls.Add(_cover);

            _coverTitle = new Label
            {
                Text = "连接手机",
                AutoSize = false,
                Bounds = new Rectangle(0, 4, 340, 26),
                ForeColor = Theme.TextColor,
                BackColor = Color.Transparent,
                Font = Theme.F(15f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _cover.Controls.Add(_coverTitle);

            _coverHint = new Label
            {
                Text = "",
                AutoSize = false,
                Bounds = new Rectangle(0, 32, 340, 40),
                ForeColor = Theme.Sub,
                BackColor = Color.Transparent,
                Font = Theme.FR(12f),
                TextAlign = ContentAlignment.TopCenter
            };
            _cover.Controls.Add(_coverHint);

            _devList = new ListBox
            {
                Bounds = new Rectangle(0, 76, 340, 84),
                Font = Theme.FR(13.5f),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                IntegralHeight = false
            };
            _devList.DoubleClick += (s, e) => ConnectSelected();
            _cover.Controls.Add(_devList);

            _btnConnect = new FlatButton { Text = "连接", TextSize = 13f, Bounds = new Rectangle(43, 168, 88, 30) };
            _btnConnect.Click += (s, e) => ConnectSelected();
            _cover.Controls.Add(_btnConnect);

            _btnRefresh = new PillButton { Text = "刷新", Bounds = new Rectangle(139, 169, 62, 28) };
            Tip.SetToolTip(_btnRefresh, "重新检测手机");
            _btnRefresh.Click += (s, e) => RefreshDevices();
            _cover.Controls.Add(_btnRefresh);

            _btnWifi = new PillButton { Text = "无线连接", Bounds = new Rectangle(209, 169, 88, 28) };
            Tip.SetToolTip(_btnWifi, "用同一个 WiFi 连手机");
            _btnWifi.Click += (s, e) => WirelessConnect();
            _cover.Controls.Add(_btnWifi);

            _btnUsbWifi = new PillButton { Text = "转为无线（拔掉数据线也能连）", Bounds = new Rectangle(20, 204, 300, 28) };
            Tip.SetToolTip(_btnUsbWifi, "记下手机的无线 IP 并切成 WiFi 连接，之后可以拔掉数据线");
            _btnUsbWifi.Click += (s, e) => UsbToWifi();
            _cover.Controls.Add(_btnUsbWifi);

            _btnDownload = new FlatButton { Text = "下载", TextSize = 13f, Bounds = new Rectangle(126, 152, 88, 30) };
            _btnDownload.Click += (s, e) => StartDownload();
            _cover.Controls.Add(_btnDownload);

            _dlTrack = new Panel { BackColor = Theme.Card, Bounds = new Rectangle(40, 190, 260, 6), Visible = false };
            _dlFill = new Panel { BackColor = Theme.Accent, Bounds = new Rectangle(0, 0, 0, 6) };
            _dlTrack.Controls.Add(_dlFill);
            _cover.Controls.Add(_dlTrack);

            _errBox = new TextBox
            {
                Bounds = new Rectangle(0, 74, 340, 156),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                Font = new Font("Consolas", 12f, FontStyle.Regular, GraphicsUnit.Pixel),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Visible = false
            };
            _cover.Controls.Add(_errBox);

            _findTimer = new System.Windows.Forms.Timer { Interval = 300 };
            _findTimer.Tick += (s, e) => FindWindowTick();

            LayoutAll();
            UpdateAudioPills();
            UpdateNavState();
        }

        private void LayoutAll()
        {
            if (_layBusy) return;   // 排一次就够了，重排时再排进去会反复触发尺寸变化
            _layBusy = true;
            try
            {
            int w = ClientSize.Width, h = ClientSize.Height;
            LayoutHead();
            if (_devLb != null)
                _devLb.Bounds = new Rectangle(90, 12, Math.Max(60, Head.Width - 172), 24);
            int top = 46, botH = 46, navH = 44;
            int bottomTop = h - botH - Pad;
            if (_prefs.WinSize == 1)
            {
                // 小窗：按钮不再占底部，全部竖排在画面右侧一列，窗口宽度就能跟着画面一起缩下去
                const int colW = 44, gap = 5;
                int colH = Math.Max(120, h - top - Pad);
                _navR.Bounds = new Rectangle(w - Pad - colW, top, colW, colH);
                _stage.Bounds = new Rectangle(Pad, top,
                    Math.Max(80, w - Pad * 2 - colW - gap), Math.Max(120, h - top - Pad));
                LayoutCol(SmallColumn(), _navR);
            }
            else
            {
                _bottom.Bounds = new Rectangle(Pad, bottomTop, w - Pad * 2, botH);
                _nav.Bounds = new Rectangle(Pad, bottomTop - navH - 2, w - Pad * 2, navH);
                _stage.Bounds = new Rectangle(Pad, top, w - Pad * 2, Math.Max(140, _nav.Top - top - 4));
                LayoutNav();
            }
            LayoutBottom();
            LayoutCover();

            if (_child != IntPtr.Zero)
                MatchChild();   // 尺寸本来就对就不动它（强行重画一次就闪一次）
            else
                SyncChild();
            }
            finally { _layBusy = false; }
        }

        // 连接覆盖层要跟着画面宽度走：小窗时盘面只有两百多宽，覆盖层不能还是死死钉在 340
        private void LayoutCover()
        {
            if (_cover == null || _stage == null || _coverTitle == null) return;
            const int coverH = 250;
            int cw = Math.Max(170, Math.Min(340, _stage.Width - 10));
            _cover.Bounds = new Rectangle(Math.Max(0, (_stage.Width - cw) / 2),
                                          Math.Max(0, (_stage.Height - coverH) / 2), cw, coverH);
            _coverTitle.Bounds = new Rectangle(0, 4, cw, 26);
            _coverHint.Bounds = new Rectangle(0, 32, cw, 40);
            if (_devList != null) _devList.Bounds = new Rectangle(4, 76, cw - 8, 84);
            if (_errBox != null) _errBox.Bounds = new Rectangle(4, 74, cw - 8, 156);

            int pad = 10, gap = 6;
            int rowW = Math.Max(60, cw - pad * 2);
            int bw = Math.Max(40, (rowW - gap * 2) / 3);
            if (_btnConnect != null) _btnConnect.Bounds = new Rectangle(pad, 168, bw, 30);
            if (_btnRefresh != null) _btnRefresh.Bounds = new Rectangle(pad + bw + gap, 169, bw, 28);
            if (_btnWifi != null) _btnWifi.Bounds = new Rectangle(pad + (bw + gap) * 2, 169, bw, 28);
            if (_btnUsbWifi != null) _btnUsbWifi.Bounds = new Rectangle(pad, 204, rowW, 28);
            if (_btnDownload != null) _btnDownload.Bounds = new Rectangle((cw - 88) / 2, 152, 88, 30);
            if (_dlTrack != null) _dlTrack.Bounds = new Rectangle(pad + 6, 190, Math.Max(40, rowW - 12), 6);
        }

        // 小窗那一列固定顺序：返回 主页 任务 电源 文件 断开 声音 画面 音量+ 音量-
        private Control[] SmallColumn()
        {
            return new Control[]
            {
                _navKeys[0], _navKeys[1], _navKeys[2], _navKeys[3],
                _btnFiles, _btnStop, _btnAudio, _btnScreen,
                _navKeys[4], _btnVolDown
            };
        }

        // 小窗版式：一列按钮竖着排，整列铺满容器宽度
        private void LayoutCol(IList<PillButton> list, Panel host)
        {
            if (host == null || list == null || list.Count == 0) return;
            var items = new Control[list.Count];
            for (int i = 0; i < list.Count; i++) items[i] = list[i];
            LayoutCol(items, host);
        }

        private void LayoutCol(Control[] items, Panel host)
        {
            if (host == null || items == null || items.Length == 0) return;
            const int gap = 6;
            int n = items.Length;
            int availH = Math.Max(40, host.Height);
            int bh = Math.Max(18, Math.Min(44, (availH - gap * (n - 1)) / n));
            int rem = Math.Max(0, availH - gap * (n - 1) - bh * n);
            int extra = rem / n, left = rem % n;
            int wd = host.Width;
            Font fnt = wd < 40 ? BtnFontSmall : (wd < 47 ? BtnFontMid : BtnFont);
            int y = 0;
            for (int i = 0; i < n; i++)
            {
                int hgt = bh + extra + (i < left ? 1 : 0);
                items[i].Bounds = new Rectangle(0, y, wd, hgt);
                if (!ReferenceEquals(items[i].Font, fnt)) items[i].Font = fnt;
                y += hgt + gap;
            }
        }

        // 大窗口 / 小窗口：只换「按钮放哪儿」，不换按钮本身
        private void ApplyWinSize()
        {
            bool small = _prefs.WinSize == 1;
            var row2 = new Control[] { _btnAudio, _btnScreen, _btnFiles, _btnStop, _btnVolDown };
            if (small)
            {
                foreach (var k in SmallColumn()) if (k != null) _navR.Controls.Add(k);
                _navL.Controls.Clear();
                _nav.Controls.Clear();
                _bottom.Controls.Clear();
                _nav.Visible = false;
                _bottom.Visible = false;
                _navL.Visible = false;
                _navR.Visible = true;
                _navR.BringToFront();
            }
            else
            {
                foreach (var k in _navKeys) if (k != null) _nav.Controls.Add(k);
                foreach (var k in row2) if (k != null) _bottom.Controls.Add(k);
                _navL.Controls.Clear();
                _navR.Controls.Clear();
                _navL.Visible = false;
                _navR.Visible = false;
                _nav.Visible = true;
                _bottom.Visible = true;
            }
        }

        private void SetWinSize(int mode)
        {
            _prefs.WinSize = mode == 1 ? 1 : 0;
            _prefs.Save(_dataDir);
            ApplyWinSize();
            UpdateScreenMenu();
            LayoutAll();
            // 版式变了，窗口的“画面以外占多少”也变了：按同一个画面比例重套一次尺寸
            if (_lastFitW > 0 && _lastFitH > 0) FitPlan(_lastFitW, _lastFitH, _viewRot);
            else FitToAspect(Math.Max(40, _stage.Width), Math.Max(40, _stage.Height));
        }

        // 两排按钮按 5 列网格排：上下两排同一列左边缘对齐、宽度一致
        private const int Pad = 6;

        private void LayoutNav()
        {
            var row2 = new Control[] { _btnAudio, _btnScreen, _btnFiles, _btnStop, _btnVolDown };
            var row1 = new Control[_navKeys.Count];
            for (int i = 0; i < _navKeys.Count; i++) row1[i] = _navKeys[i];
            LayoutRow(row1, _nav);
            LayoutRow(row2, _bottom);
        }

        private void LayoutRow(Control[] items, Panel host)
        {
            if (host == null || items == null || items.Length == 0) return;
            const int gap = 6;
            int n = items.Length;
            int avail = host.Width;
            int bw = Math.Max(34, (avail - gap * (n - 1)) / n);
            int rem = Math.Max(0, avail - gap * (n - 1) - bw * n);   // 除不尽的余数摊到前几个
            int y = (host.Height - 26) / 2;
            // 窗口被笔记本小屏压窄时，字也跟着缩一档，"音量+"这种三个字就不会顶出胶囊
            Font fnt = bw < 40 ? BtnFontSmall : (bw < 47 ? BtnFontMid : BtnFont);
            int x = 0;
            for (int i = 0; i < n; i++)
            {
                int wd = bw + (i < rem ? 1 : 0);
                items[i].Bounds = new Rectangle(x, y, wd, 26);
                if (!ReferenceEquals(items[i].Font, fnt)) items[i].Font = fnt;
                x += wd + gap;
            }
        }

        // 按钮字体的三档（缓存起来，别每次排布都 new Font）
        private static readonly Font BtnFont = Theme.F(12f, FontStyle.Regular);
        private static readonly Font BtnFontMid = Theme.F(11f, FontStyle.Regular);
        private static readonly Font BtnFontSmall = Theme.F(10f, FontStyle.Regular);

        private void LayoutBottom()
        {
            // 已经并进 LayoutNav 一起按列排，这里留空避免重复设置
        }

        private void MakeKey(string text, int code, string tip)
        {
            var b = new PillButton { Text = text, Bounds = new Rectangle(0, 0, 56, 26) };
            Tip.SetToolTip(b, tip);
            b.Click += (s, e) => SendKey(code);
            _nav.Controls.Add(b);
            _navKeys.Add(b);
        }

        // 声音：三个模式收进菜单里选
        private void ShowAudioMenu()
        {
            if (_audioMenu == null)
            {
                _audioMenu = new ContextMenuStrip { Font = Theme.FR(12.5f), ShowCheckMargin = true, ShowImageMargin = true };
                var i0 = new ToolStripMenuItem("仅电脑：声音只从电脑出，手机静音");
                var i1 = new ToolStripMenuItem("仅手机：声音只从手机出，电脑不出声");
                var i2 = new ToolStripMenuItem("同时：电脑和手机一起出声（需 Android 13）");
                i0.Click += (s, e) => SetAudio(0);
                i1.Click += (s, e) => SetAudio(1);
                i2.Click += (s, e) => SetAudio(2);
                _audioMenu.Items.AddRange(new ToolStripItem[] { i0, i1, i2 });
            }
            UpdateAudioMenu();
            _audioMenu.Show(_btnAudio, new Point(0, _btnAudio.Height + 2));
        }

        private void ShowScreenMenu()
        {
            if (_screenMenu == null)
            {
                _screenMenu = new ContextMenuStrip { Font = Theme.FR(12.5f), ShowCheckMargin = true, ShowImageMargin = true, ShowItemToolTips = true };
                var auto = new ToolStripMenuItem("自动");
                var land = new ToolStripMenuItem("横屏");
                var port = new ToolStripMenuItem("竖屏");
                auto.Click += (s, e) => SetOrientation(0);
                land.Click += (s, e) => SetOrientation(1);
                port.Click += (s, e) => SetOrientation(2);
                var big = new ToolStripMenuItem("大窗口") { ToolTipText = "按钮在底部两排，窗口按手机画面比例放大" };
                var small = new ToolStripMenuItem("小窗口") { ToolTipText = "按钮竖排在画面右侧一列，窗口更窄更小" };
                big.Click += (s, e) => SetWinSize(0);
                small.Click += (s, e) => SetWinSize(1);
                _screenMenu.Items.AddRange(new ToolStripItem[] { auto, land, port, big, small });
            }
            UpdateScreenMenu();
            _screenMenu.Show(_btnScreen, new Point(0, _btnScreen.Height + 2));
        }

        // mode：0 跟随画面 1 横屏 2 竖屏
        // 全程只读手机：只看一眼手机现在帧多大、呈现出来是横还是竖，绝不写手机任何设置。
        // 画面要转只动电脑这边（scrcpy 的 --angle 是客户端旋转，手机屏幕不受影响）
        private void SetOrientation(int mode)
        {
            if (mode < 0 || mode > 2) mode = 0;
            _prefs.Orient = mode;
            _prefs.Save(_dataDir);
            UpdateScreenMenu();

            // 没连手机：只按菜单给个大致尺寸
            if (_serial == null || _proc == null)
            {
                ResizeForOrientation(mode == 1);
                return;
            }

            // 点菜单只读一次手机（画面真实尺寸 + 现在呈现的横竖），不是后台轮询，不会让鼠标一直转
            _rotRestarted = false;
            RefreshFitAsync(true);
        }

        // 统一的「按手机当前画面校正窗口」：画面真实尺寸以 scrcpy 自己报的为准（INFO: Texture: 宽x高），
        // 手机呈现的横竖用一张截图头判断（只读）。方向不对就在电脑这边转，绝不动手机。
        // allowRestart：旋转角变了要不要带新 --angle 重开一次投屏（只重启电脑这边）
        private void RefreshFitAsync(bool allowRestart)
        {
            string s = _serial;
            if (s == null || _proc == null) return;
            if (Interlocked.CompareExchange(ref _orientBusy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int vw = 0, vh = 0;
                for (int i = 0; i < 8; i++)          // 等 scrcpy 报出画面尺寸，最多约 2.4 秒
                {
                    if (LastVideoSize(out vw, out vh)) break;
                    Thread.Sleep(300);
                }
                int pres = DevicePresentedLand(s);
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        Interlocked.Exchange(ref _orientBusy, 0);
                        if (s != _serial || _proc == null) return;
                        if (vw <= 0 || vh <= 0) return;
                        bool frameLand = vw > vh;
                        bool presLand = pres >= 0 ? pres == 1 : frameLand;
                        bool wantLand = _prefs.Orient == 1 ? true : _prefs.Orient == 2 ? false : presLand;
                        int angle = frameLand == presLand ? 0 : 90;      // 横画面被塞在竖帧里就得转 90°
                        if (presLand != wantLand) angle = (angle + 90) % 360;   // 再掰成想要的方向
                        Dbg("refresh frame=" + vw + "x" + vh + " pres=" + pres + " want=" + wantLand + " angle=" + angle + " rot=" + _viewRot);
                        if (angle != _viewRot)
                        {
                            _viewRot = angle;
                            _prefs.ViewRot = angle;
                            _prefs.Save(_dataDir);
                            if (allowRestart && !_rotRestarted
                                && Environment.TickCount - _lastRotRestartTicks > 3000)
                            {
                                _rotRestarted = true;
                                _lastRotRestartTicks = Environment.TickCount;
                                StartMirror(s);      // 带新角度重开一次投屏（手机不动）
                                return;
                            }
                        }
                        FitPlan(vw, vh, _viewRot);
                    }));
                }
                catch { Interlocked.Exchange(ref _orientBusy, 0); }
            });
        }

        // 只读：看手机现在锁没锁旋转，用来在界面上提示，不做任何写入
        private void ApplyRotation(string serial, bool land, bool allowRestart)
        {
            // 保留空实现：之前这里会写手机系统旋转设置，用户明确要求不许改手机任何参数
        }

        // 只读：不改手机任何参数（原来这里会写 accelerometer_rotation / user-rotation，已按用户要求全部去掉）
        // 屏幕现在是横的还是竖的（看 dumpsys window displays 里的 cur=宽x高）
        private static bool DeviceLandscape(string serial)
        {
            string s = AdbCli.Run(AdbCli.Dev(serial) + " shell dumpsys window displays", 15000);
            var m = Regex.Match(s ?? "", @"cur=(\d+)x(\d+)");
            if (!m.Success) return false;
            int w = int.Parse(m.Groups[1].Value);
            int h = int.Parse(m.Groups[2].Value);
            return w > h;
        }

        // 「跟随画面」要盯着手机方向变没变。这里不再用「每轮都新开一个 adb.exe」的轮询
        // （那会把 Windows 的光标反复切成忙碌态，用户机器上就是鼠标一直转圈），
        // 改成在手机那头跑一个小循环、全程只起一个 adb 进程，尺寸真变了才回一行。
        private void StartOrientWatch()
        {
            StopOrientWatch();
            if (_serial == null) return;
            try
            {
                // 手机端每秒看一次当前显示尺寸（dumpsys 里的 cur=宽x高），变了才 echo，没变一行都不回
                string script = "while true; do s=$(dumpsys window displays | grep -o 'cur=[0-9]*x[0-9]*' | head -n1); "
                              + "test x$s != x$p && { echo $s; p=$s; }; sleep 1; done";
                var psi = new ProcessStartInfo(PhoneTools.AdbExe, "-s " + _serial + " shell \"" + script + "\"")
                {
                    WorkingDirectory = PhoneTools.Dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                _orientProc = Process.Start(psi);
                _orientProc.OutputDataReceived += (s2, e2) => OnOrientLine(e2.Data);
                _orientProc.BeginOutputReadLine();
            }
            catch { }
        }

        private void StopOrientWatch()
        {
            if (_orientTimer != null) { try { _orientTimer.Stop(); _orientTimer.Dispose(); } catch { } _orientTimer = null; }
            if (_orientProc != null)
            {
                try { if (!_orientProc.HasExited) _orientProc.Kill(true); } catch { }
                try { _orientProc.Dispose(); } catch { }
                _orientProc = null;
            }
        }

        private void OnOrientLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            var m = Regex.Match(line, @"cur=(\d+)x(\d+)");
            if (!m.Success) return;
            int w = int.Parse(m.Groups[1].Value), h = int.Parse(m.Groups[2].Value);
            bool first = _lastOrientW == 0 && _lastOrientH == 0;   // 第一行只是基线，连接时已经校过一次，别再重复探一遍
            if (w == _lastOrientW && h == _lastOrientH) return;
            _lastOrientW = w; _lastOrientH = h;
            if (first) return;
            try { BeginInvoke(new Action(() => HandleOrientChange(w, h))); } catch { }
        }

        // 手机转向了：等它稳定一下再按新画面校正窗口（必要时在电脑这边把画面转正，绝不碰手机）
        private void HandleOrientChange(int fw, int fh)
        {
            if (_serial == null || _proc == null) return;
            if (_prefs.Orient != 0) return;                                  // 手动锁了横屏/竖屏就不自动跟
            if (!Visible || WindowState == FormWindowState.Minimized) return;
            _rotRestarted = false;
            var t = new System.Windows.Forms.Timer { Interval = 700 };       // 转向过程里 cur= 会抖，等它定下来
            t.Tick += (s2, e2) =>
            {
                t.Stop();
                t.Dispose();
                RefreshFitAsync(true);
            };
            t.Start();
        }

        // 手机屏幕当前分辨率（只读）
        // 先用 wm size（几十毫秒就回来，能拿到覆盖尺寸/物理尺寸），再用 dumpsys 的 cur= 校正横竖
        private static void DeviceSize(string serial, out int w, out int h)
        {
            w = 0; h = 0;
            string ws = AdbCli.Run(AdbCli.Dev(serial) + " shell wm size", 8000);
            if (!string.IsNullOrEmpty(ws))
            {
                var mo = Regex.Match(ws, @"Override size:\s*(\d+)x(\d+)");
                var mp = Regex.Match(ws, @"Physical size:\s*(\d+)x(\d+)");
                var m = mo.Success ? mo : mp;
                if (m.Success)
                {
                    w = int.Parse(m.Groups[1].Value);
                    h = int.Parse(m.Groups[2].Value);
                }
            }
            string s = AdbCli.Run(AdbCli.Dev(serial) + " shell dumpsys window displays", 8000);
            var mc = Regex.Match(s ?? "", @"cur=(\d+)x(\d+)");
            if (mc.Success)
            {
                w = int.Parse(mc.Groups[1].Value);
                h = int.Parse(mc.Groups[2].Value);
            }
        }

        // 按手机画面比例把窗口套好：画面整块铺满盘面，不出现黑边
        // 比例必须和画面一模一样。差一点点 SDL 就会自己再拉一次尺寸，两边来回抢，画面就一直闪
        private void FitToAspect(int dw, int dh)
        {
            FitToAspect(dw, dh, true);
        }

        // capToSource=false：dw/dh 只当「比例」用（启动时手上只有上次窗口的大小，不是手机真实分辨率）。
        // 这时绝不能用它来压最大宽度，否则小窗口每开一次就被自己的上一个尺寸再压小一圈。
        private void FitToAspect(int dw, int dh, bool capToSource)
        {
            if (dw <= 0 || dh <= 0) return;
            try
            {
                Dbg("fit in " + dw + "x" + dh + " cur=" + ClientSize.Width + "x" + ClientSize.Height + " loc=" + Location.X + "," + Location.Y);
                LayoutAll();
                int extraW = Math.Max(0, ClientSize.Width - _stage.Width);   // 盘面以外左右占的宽度
                int extraH = Math.Max(0, ClientSize.Height - _stage.Height); // 顶栏 + 两排按钮占的高度
                var wa = Screen.FromHandle(Handle).WorkingArea;
                double a = dw / (double)dh;

                // 整窗必须落在桌面可用区域里：笔记本小屏上也不能比屏幕高，否则下面那排键就被屏幕裁掉
                int maxCh = Math.Max(320, wa.Height - 70);
                int maxCw = Math.Max(220, wa.Width - 40);
                int maxSw = capToSource
                    ? Math.Min(maxCw - extraW, dw)                 // 最多 1:1，绝不放得比手机本身还大
                    : Math.Max(120, maxCw - extraW);
                int maxSh = Math.Max(160, maxCh - extraH);
                int minSw = _prefs.WinSize == 1 ? 110 : 206;   // 小窗时键竖排在两侧，画面可以更窄

                // 宽度一路算到底，高度只按比例派生，绝不单独拉高（一拉歪就是黑边 + 闪）
                int sw = (int)Math.Round(maxSh * a);
                if (sw > maxSw) sw = maxSw;
                if (sw < minSw) sw = minSw;
                if (sw > maxSw) sw = Math.Max(120, maxSw);         // 屏幕实在太窄时以放得下为先
                int sh = (int)Math.Round(sw / a);
                if (_prefs.WinSize == 1)
                {
                    // 小窗：整体只取大窗的六成左右，宽度自然跟着画面一起缩下去
                    sw = Math.Max(120, (int)Math.Round(sw * 0.58));
                    sh = (int)Math.Round(sw / a);
                }
                int cw = sw + extraW, ch = sh + extraH;
                bool sizeChanged = ClientSize.Width != cw || ClientSize.Height != ch;
                if (sizeChanged)
                {
                    // 换比例时窗口中心点不动：手机从竖变横，窗口就以原中心向两侧长开，
                    // 不会跳到屏幕中间，也不会把用户拖好的位置甩掉（只保证不出屏）
                    int cx = Location.X + Width / 2;
                    int cy = Location.Y + Height / 2;

                    // 窗体尺寸一变，画面窗（另一个进程的顶层窗口）必须**同一时刻**跟上。
                    // 以前这里用异步摆位 + 先藏后显，异步会拖到下一帧甚至下几帧，
                    // 中间那一帧画面就露到框外/闪一下 —— 用户能看得出来的"半隐藏"就是这么来的。
                    // 现在改成：改完窗体立刻用同步 SetWindowPos 把画面摆到位，一帧之内完成，不藏、不显、不出框
                    try
                    {
                        ClientSize = new Size(cw, ch);
                        Location = new Point(cx - Width / 2, cy - Height / 2);
                        KeepOnScreen();
                        LayoutAll();
                        MoveChildNow();
                        if (_child != IntPtr.Zero && IsWindow(_child)) { try { ShowWindow(_child, 5); } catch { } }
                    }
                    catch { }
                }
                else
                {
                    LayoutAll();
                    MatchChild();  // 盘面尺寸没变，只是位置动了，画面跟一下就行
                }
                SavePrefs();   // 下次打开直接就是这个尺寸
                Dbg("fit out -> " + ClientSize.Width + "x" + ClientSize.Height + " loc=" + Location.X + "," + Location.Y);
            }
            catch { }
        }

        // 把画面窗口对齐到盘面：尺寸本来就是对的就别再动它，动一次就闪一次
        private void MatchChild()
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                int w = _stage.ClientSize.Width, h = _stage.ClientSize.Height;
                if (w <= 0 || h <= 0) return;
                bool hidden = !IsWindowVisible(_child);
                Point sp = _stage.PointToScreen(Point.Empty);
                RECT rc;
                if (GetWindowRect(_child, out rc))
                {
                    // 位置和尺寸都对得上就什么都不做：动一次就重画一次，能不动就不动
                    if (Math.Abs(rc.Left - sp.X) <= 1 && Math.Abs(rc.Top - sp.Y) <= 1
                        && Math.Abs((rc.Right - rc.Left) - w) <= 1 && Math.Abs((rc.Bottom - rc.Top) - h) <= 1)
                    {
                        // 之前为了换形状把它藏起来了，这里要负责放出来，不然就是一片黑
                        if (hidden) { ClampChild(w, h); try { ShowWindow(_child, 5); } catch { } }
                        return;
                    }
                }
                MoveChildAsync();
                if (hidden) { try { ShowWindow(_child, 5); } catch { } }
                PostMessage(_child, 0x0005, IntPtr.Zero, (IntPtr)((h << 16) | (w & 0xFFFF)));
            }
            catch { }
        }

        // 还没连手机时按方向给个粗略尺寸，连上以后一律按手机实际分辨率套
        private void ResizeForOrientation(bool land)
        {
            try
            {
                int nw = land ? 840 : 400;
                int nh = land ? 540 : 900;
                var wa = Screen.FromHandle(Handle).WorkingArea;
                int maxW = Math.Max(480, wa.Width - 80);
                int maxH = Math.Max(360, wa.Height - 80);
                if (nw > maxW) { nh = (int)(nh * (double)maxW / nw); nw = maxW; }
                if (nh > maxH) { nw = (int)(nw * (double)maxH / nh); nh = maxH; }
                nw = Math.Max(MinimumSize.Width, nw);
                nh = Math.Max(MinimumSize.Height, nh);
                if (ClientSize.Width == nw && ClientSize.Height == nh) return;
                ClientSize = new Size(nw, nh);
                if (Moved) KeepOnScreen(); else CenterOn(Owner);
                LayoutAll();
                SavePrefs();   // 记住这个尺寸，下次打开就是上次选的方向
            }
            catch { }
        }

        // 手机导航键走 adb keyevent：跟投屏的控制通道互不干扰
        private void SendKey(int code)
        {
            if (_serial == null) return;
            string s = _serial;
            ThreadPool.QueueUserWorkItem(_ => AdbCli.Run(AdbCli.Dev(s) + " shell input keyevent " + code, 15000));
        }

        private void UpdateNavState()
        {
            bool on = _child != IntPtr.Zero;
            foreach (var b in _navKeys)
            {
                b.Dim = !on;
                b.Invalidate();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_stage != null) LayoutAll();
        }

        private void UpdateAudioPills()
        {
            UpdateAudioMenu();
        }

        private void UpdateAudioMenu()
        {
            if (_audioMenu != null)
                for (int i = 0; i < _audioMenu.Items.Count; i++)
                {
                    var mi = _audioMenu.Items[i] as ToolStripMenuItem;
                    if (mi != null) mi.Checked = _prefs.Audio == i;
                }
        }

        private void UpdateScreenMenu()
        {
            if (_screenMenu == null) return;
            var auto = _screenMenu.Items[0] as ToolStripMenuItem;
            var land = _screenMenu.Items[1] as ToolStripMenuItem;
            var port = _screenMenu.Items[2] as ToolStripMenuItem;
            var big = _screenMenu.Items[3] as ToolStripMenuItem;
            var small = _screenMenu.Items[4] as ToolStripMenuItem;
            if (auto != null) auto.Checked = _prefs.Orient == 0;
            if (land != null) land.Checked = _prefs.Orient == 1;
            if (port != null) port.Checked = _prefs.Orient == 2;
            if (big != null) big.Checked = _prefs.WinSize == 0;
            if (small != null) small.Checked = _prefs.WinSize == 1;
        }

        // ===== 覆盖层状态 =====
        // 忙碌光标复位：有些异步/异常路径会漏掉复位，窗口上就会一直转圈
        private void ClearBusyCursor()
        {
            try
            {
                UseWaitCursor = false;
                Cursor = Cursors.Default;
                Cursor.Current = Cursors.Default;
                ResetCursorDeep(this);
            }
            catch { }
        }

        // 控件自己的 Cursor 一旦被设成 WaitCursor 就会一直压着窗体的设置，
        // 所以整棵树都得扫一遍，包括画面那块面板和它下面的子控件
        private static void ResetCursorDeep(Control c)
        {
            if (c == null) return;
            try
            {
                c.UseWaitCursor = false;
                if (c.Cursor != Cursors.Default) c.Cursor = Cursors.Default;
                foreach (Control k in c.Controls) ResetCursorDeep(k);
            }
            catch { }
        }

        private void ShowCover(Cover st)
        {
            _cover.Visible = st != Cover.None;
            // 遮罩收起来就说明这轮操作结束了，把忙碌光标复位，
            // 免得某条路径漏了复位，窗口上一直转圈
            if (st == Cover.None) { ClearBusyCursor(); return; }
            if (st == Cover.Wait)
            {
                UseWaitCursor = false;
                Cursor = Cursors.WaitCursor;
            }
            else
            {
                ClearBusyCursor();
            }

            bool dl = st == Cover.Download;
            bool dev = st == Cover.Device;
            bool wait = st == Cover.Wait;
            bool err = st == Cover.Error;

            _devList.Visible = dev;
            _btnConnect.Visible = dev;
            _btnRefresh.Visible = dev || err;
            _btnWifi.Visible = dev;
            var pick = SelectedDev();
            _btnUsbWifi.Visible = dev && pick != null && !pick.Wifi;
            _btnDownload.Visible = dl;
            _dlTrack.Visible = dl;
            _errBox.Visible = err;
            _coverHint.Visible = !err;
            _btnRefresh.Bounds = err ? new Rectangle(139, 236, 62, 28) : new Rectangle(139, 169, 62, 28);

            if (dl)
            {
                _coverTitle.Text = "首次使用要下载一次投屏组件";
                if (_coverHint.Text.Length == 0 || !_coverHint.Text.Contains("MB"))
                    _coverHint.Text = "约 11 MB，装好以后不用再下。\r\n连接方式：数据线，或同一个 WiFi。";
                _dlTrack.Top = 190;
            }
            else if (dev)
            {
                _coverTitle.Text = "连接手机";
                _dlTrack.Visible = false;
            }
            else if (wait)
            {
                _coverTitle.Text = "正在连接手机…";
                _coverHint.Text = "第一次连接时手机上会弹「允许 USB 调试」，点允许即可。";
            }
        }

        private void RefreshDevices()
        {
            if (!PhoneTools.Ready) { ShowCover(Cover.Download); return; }
            ShowCover(Cover.Device);
            _coverHint.Text = "正在检测手机…";
            _devList.Items.Clear();
            _devList.Items.Add("正在检测…");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var list = AdbCli.Devices();
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        _devs = list;
                        FillDevList();
                    }));
                }
                catch { }
            });
        }

        private void FillDevList()
        {
            _devList.Items.Clear();
            foreach (var d in _devs) _devList.Items.Add(d.Title);
            if (_devs.Count > 0)
            {
                _devList.SelectedIndex = 0;
                bool ok = _devs[0].Ok;
                _coverHint.Text = ok ? "选一台设备，点「连接」开始投屏。" : "手机上还没允许调试，请解锁屏幕后点「允许 USB 调试」。";
            }
            else
            {
                _coverHint.Text = "没找到手机：用数据线连上电脑，\r\n手机上打开 开发者选项 → USB 调试 并点允许。";
            }
            ShowCover(Cover.Device);
        }

        private PhoneDev SelectedDev()
        {
            int i = _devList.SelectedIndex;
            if (i < 0 || i >= _devs.Count) return null;
            return _devs[i];
        }

        private void StartDownload()
        {
            _btnDownload.Enabled = false;
            _dlFill.Width = 0;
            _coverHint.Text = "正在准备…";
            ShowCover(Cover.Download);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ok = PhoneTools.Download((txt, pct) =>
                {
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            _coverHint.Text = txt;
                            int maxw = Math.Max(1, _dlTrack.Width);
                            _dlFill.Width = (int)(maxw * Math.Min(100, Math.Max(0, pct)) / 100.0);
                        }));
                    }
                    catch { }
                });
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        _btnDownload.Enabled = true;
                        if (ok) { _coverHint.Text = "装好了"; RefreshDevices(); }
                        else _coverHint.Text = "下载失败，请检查网络后重试（点「下载」再试一次）。";
                    }));
                }
                catch { }
            });
        }

        private void ConnectSelected()
        {
            var d = SelectedDev();
            if (d == null) return;
            // 连之前现查一次真实状态：手机要是卡在「待授权 / 未授权」，后面每条 adb 命令都会一直等到超时，
            // 界面看着就像点一下就卡死了。这种时候直接给提示，不往下走
            string live = "";
            try { live = AdbCli.Run("devices", 4000) ?? ""; } catch { }
            bool ready = false;
            foreach (string raw in live.Split('\n'))
            {
                string[] parts = Regex.Split(raw.Trim(), "\\s+");
                if (parts.Length >= 2 && parts[0] == d.Serial && parts[1] == "device") { ready = true; break; }
            }
            if (!ready)
            {
                bool auth = live.Contains("authorizing") || live.Contains("unauthorized");
                MessageBox.Show(this, auth
                        ? "手机上还没允许调试。\r\n\r\n把手机解锁，屏幕上会弹「允许 USB 调试吗？」，点允许（可勾「一律允许」），再点刷新。"
                        : "手机现在不是「已连接」状态。拔插一下数据线，或者在手机上确认调试授权，再点刷新。",
                    "手机连接", MessageBoxButtons.OK, MessageBoxIcon.Information);
                RefreshDevices();
                return;
            }
            if (d.State == "unauthorized")
            {
                MessageBox.Show(this, "手机上还没允许调试。\r\n\r\n把手机解锁，屏幕上会弹「允许 USB 调试吗？」，点允许，再点刷新。",
                    "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!d.Ok)
            {
                MessageBox.Show(this, "这台设备现在连不上（" + d.State + "），拔插一下数据线或者点刷新再试。",
                    "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _model = d.Model;
            _mirrorRetry = 1;
            StartMirror(d.Serial);
        }

        private void WirelessConnect()
        {
            using (var f = new PhoneWifiForm(_prefs.LastIp))
            {
                f.ShowDialog(this);
                if (f.DialogResult != DialogResult.OK) return;
                string ip = f.Ip;
                if (ip.Length == 0)
                {
                    MessageBox.Show(this, "请先填手机的 IP 地址。", "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                _prefs.LastIp = ip;
                _prefs.Save(_dataDir);

                ShowCover(Cover.Wait);
                _coverTitle.Text = "正在无线连接…";
                _coverHint.Text = "手机和电脑要在同一个 WiFi 下。";

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string msg = "";
                    try
                    {
                        if (f.PairPort.Length > 0 && f.Code.Length > 0)
                        {
                            msg = AdbCli.Run("pair " + ip + ":" + f.PairPort + " " + f.Code, 40000);
                        }
                        string r = AdbCli.Run("connect " + ip + ":" + f.Port, 40000);
                        msg = msg + "\n" + r;
                    }
                    catch { }
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            _log.Clear();
                            _log.Append(msg);
                            RefreshDevices();
                        }));
                    }
                    catch { }
                });
            }
        }

        private void UsbToWifi()
        {
            var d = SelectedDev();
            if (d == null || d.Wifi) return;
            ShowCover(Cover.Wait);
            _coverTitle.Text = "正在切换成无线…";
            _coverHint.Text = "手机和电脑要在同一个 WiFi 下。";
            string serial = d.Serial;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string ip = "";
                try
                {
                    string route = AdbCli.Run(AdbCli.Dev(serial) + " shell ip route", 15000);
                    var m = Regex.Match(route, @"src\s+(\d+\.\d+\.\d+\.\d+)");
                    if (m.Success) ip = m.Groups[1].Value;
                    if (ip.Length == 0)
                    {
                        string w = AdbCli.Run(AdbCli.Dev(serial) + " shell ip addr show wlan0", 15000);
                        var m2 = Regex.Match(w, @"inet\s+(\d+\.\d+\.\d+\.\d+)");
                        if (m2.Success) ip = m2.Groups[1].Value;
                    }
                    if (ip.Length > 0)
                    {
                        AdbCli.Run(AdbCli.Dev(serial) + " tcpip 5555", 20000);
                        Thread.Sleep(1500);
                        AdbCli.Run("connect " + ip + ":5555", 30000);
                    }
                }
                catch { }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (ip.Length > 0)
                        {
                            _prefs.LastIp = ip;
                            _prefs.Save(_dataDir);
                            _coverHint.Text = "已切成无线：" + ip + ":5555\r\n现在可以拔掉数据线了。";
                        }
                        else
                        {
                            _coverHint.Text = "没读到手机的无线 IP，确认手机连着 WiFi 再试。";
                        }
                        RefreshDevices();
                    }));
                }
                catch { }
            });
        }

        // ===== 投屏会话 =====
        private string BuildArgs(string serial)
        {
            var sb = new StringBuilder();
            sb.Append("--serial=").Append(serial).Append(' ');
            sb.Append("--window-title=").Append(_titleTag).Append(' ');
            sb.Append("--window-borderless --window-x=-9000 --window-y=-9000 ");
            sb.Append("--keyboard=uhid ");
            // 码率：scrcpy 默认只有 8M，看文字明显发糊；有线给足 32M，无线收敛到 12M 免得卡顿
            bool wireless = serial.Contains(":");
            sb.Append(wireless ? "--video-bit-rate=12M " : "--video-bit-rate=32M ");
            // 开着显卡硬解（Windows 上走 D3D11VA，取不到就自动退回软解）
            sb.Append("--hwdec=auto ");
            // 渲染器走 OpenGL：SDL 软件渲染嵌进子窗口后是纯黑（SDL 的软渲染表面贴不到被 SetParent 的窗口上），
            // 而 D3D9/D3D11 会建硬件交换链，被 DWM 当成 overlay 平面反复开关，整片区域（甚至整个桌面）会闪。
            // OpenGL 走 WGL，由 DWM 按普通窗口合成，不进 overlay 通道，既保留显卡缩放又不闪
            sb.Append("--render-driver=opengl ");
            sb.Append("--max-fps=60 ");
            if (_vcodec == "h265") sb.Append("--video-codec=h265 ");
            // 画面旋转只用客户端旋转（--angle），绝对不用 --display-orientation：
            // 那个会把旋转下发到手机本身（实测手机屏幕会跟着转、应用被重排），用户明令只许读不许改
            if (_viewRot != 0) sb.Append("--angle=").Append(_viewRot).Append(' ');
            if (_prefs.Audio == 1) sb.Append("--no-audio ");
            else if (_prefs.Audio == 2) sb.Append("--audio-dup ");
            // 默认 --audio-source=output：手机静音，声音只从电脑出
            return sb.ToString();
        }

        private void StartMirror(string serial)
        {
            StopMirror();
            _serial = serial;
            _devLb.Text = _model.Length > 0 ? _model : serial;
            ShowCover(Cover.Wait);
            _log.Clear();
            _rotRestarted = false;
            _lastFitW = 0; _lastFitH = 0;
            _lastOrientW = 0; _lastOrientH = 0;

            // 画面尺寸和旋转角都等 scrcpy 起来后按它自己报的尺寸来校正（LaunchMirror 末尾会调）
            // 这里先把窗口按上次记住的尺寸摆好，避免等待期间窗口尺寸突变
            ResizeForOrientation(_prefs.Orient == 1);

            // 同时只读地问一下手机现在到底是什么屏幕（wm size，几十毫秒），
            // 窗口一开始就按手机屏幕本身的比例开，等第一帧到了再对齐到像素级
            string ss = serial;
            bool landPref = _prefs.Orient == 1;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    int pww, phh;
                    DeviceSize(ss, out pww, out phh);
                    if (pww <= 0 || phh <= 0) return;
                    int nw0 = pww, nh0 = phh;
                    if (landPref && nw0 < nh0) { int t2 = nw0; nw0 = nh0; nh0 = t2; }
                    BeginInvoke(new Action(() =>
                    {
                        if (_serial != ss || _child != IntPtr.Zero) return;   // 已经出画面了就听画面的
                        _fitAsp = (double)nw0 / nh0;
                        FitToAspect(nw0, nh0);
                    }));
                }
                catch { }
            });

            LaunchMirror(serial);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                int sdk = AdbCli.Sdk(serial);
                try { BeginInvoke(new Action(() => { _sdk = sdk; })); } catch { }
            });
        }

        // 真正把 scrcpy 拉起来（这时窗口尺寸已经按画面比例摆好了）
        private void LaunchMirror(string serial)
        {
            _titleTag = "DeskroMirror_" + DateTime.Now.Ticks.ToString();
            try
            {
                var psi = new ProcessStartInfo(PhoneTools.ScrcpyExe, BuildArgs(serial))
                {
                    WorkingDirectory = PhoneTools.Dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                _proc = Process.Start(psi);
                _proc.OutputDataReceived += (s, e) => KeepLog(e.Data);
                _proc.ErrorDataReceived += (s, e) => KeepLog(e.Data);
                _proc.BeginOutputReadLine();
                _proc.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                ShowCover(Cover.Error);
                _coverTitle.Text = "启动失败";
                _errBox.Text = ex.Message;
                return;
            }

            _findTries = 0;
            _findTimer.Start();

            // 等 scrcpy 报出画面尺寸后，按真实尺寸 + 手机呈现的横竖 把窗口和旋转角校一次
            RefreshFitAsync(true);

            // 起方向监听：「跟随画面」时手机横竖一变，窗口就跟着变。
            // 注意这不是每轮开一个 adb.exe 的轮询（那才是之前鼠标一直转圈的根源），
            // 而是手机那头跑一个小循环、全程只一个 adb 进程，尺寸变了才回一行
            StartOrientWatch();
        }

        // 算该转多少度：
        //   frameLand = scrcpy 出来的视频帧本身是不是横的（手机常常是「竖着的帧里横着放画面」）
        //   presLand  = 手机实际呈现给用户看的是不是横的（截图宽高判断，只读）
        // 两者不一致就说明画面在帧里躺了 90°，得在电脑这边顺时针转 90° 才正；
        // 再按用户选的横屏/竖屏决定要不要多转 90°。「跟随画面」就是跟着手机当前呈现的方向走。
        private void PlanAngle(int fw, int fh, int pres, out int angle)
        {
            angle = 0;
            if (fw <= 0 || fh <= 0) { angle = _viewRot; return; }
            bool frameLand = fw > fh;
            bool presLand = pres >= 0 ? pres == 1 : frameLand;
            bool wantLand;
            if (_prefs.Orient == 1) wantLand = true;
            else if (_prefs.Orient == 2) wantLand = false;
            else wantLand = presLand;
            int a = frameLand == presLand ? 0 : 90;
            if (presLand != wantLand) a = (a + 90) % 360;
            angle = a;
        }

        // 窗口按「转过之后」的画面比例套，永远不留黑边
        private void FitPlan(int fw, int fh, int angle)
        {
            if (fw <= 0 || fh <= 0) return;
            _lastFitW = fw;
            _lastFitH = fh;
            bool swap = angle % 180 != 0;
            int nw = swap ? fh : fw, nh = swap ? fw : fh;
            _fitAsp = (double)nw / nh;   // 画面比例，窗口按比例套尺寸时靠它保证不变形
            FitToAspect(nw, nh);
        }

        // 画面（转过之后）的宽高比；0 表示还没连手机
        private double _fitAsp;
        // 手机连接窗口不提供拖边缩放：尺寸只跟手机画面比例走
        protected override bool AllowEdgeResize { get { return false; } }

        // 从 scrcpy 自己的日志里取最后一次报出来的画面尺寸（INFO: Texture: 2480x1176）。
        // 手机一转、进了横屏应用，scrcpy 会再报一行，这里读到就知道画面比例变了 —— 全程只看日志，不碰手机
        private bool LastVideoSize(out int w, out int h)
        {
            w = 0; h = 0;
            string t;
            lock (_log) t = _log.ToString();
            var ms = Regex.Matches(t, @"Texture:\s*(\d+)x(\d+)");
            if (ms.Count == 0) return false;
            var m = ms[ms.Count - 1];
            w = int.Parse(m.Groups[1].Value);
            h = int.Parse(m.Groups[2].Value);
            return w > 0 && h > 0;
        }

        // 只读：手机现在呈现给用户看的画面是横的（1）还是竖的（0），读不到给 -1。
        // 做法：截一张原始帧存到手机 /sdcard，只回读文件头 12 字节（宽/高/格式都是小端 int32），
        // 不下载整张图、不动手机任何设置。用 raw 不用 png：png 要编码，一张要 2 秒，raw 只要 0.25 秒
        private static int DevicePresentedLand(string serial)
        {
            try
            {
                string dev = AdbCli.Dev(serial);
                const string tmp = "/sdcard/deskro_probe.raw";
                AdbCli.Run(dev + " shell screencap " + tmp, 12000);
                string hex = AdbCli.Run(dev + " shell \"head -c 12 " + tmp + " | od -An -tu1\"", 10000);
                AdbCli.Run(dev + " shell rm -f " + tmp, 6000);
                if (string.IsNullOrEmpty(hex)) return -1;
                var nums = new List<int>();
                foreach (string p in hex.Split(new char[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int v;
                    if (int.TryParse(p, out v)) nums.Add(v);
                }
                if (nums.Count < 8) return -1;
                int w = nums[0] | (nums[1] << 8) | (nums[2] << 16) | (nums[3] << 24);
                int h = nums[4] | (nums[5] << 8) | (nums[6] << 16) | (nums[7] << 24);
                if (w <= 0 || h <= 0 || w > 20000 || h > 20000) return -1;
                return w > h ? 1 : 0;
            }
            catch { return -1; }
        }

        private void KeepLog(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            lock (_log)
            {
                _log.AppendLine(s);
                if (_log.Length > 4000) _log.Remove(0, _log.Length - 3000);
            }
            // scrcpy 每一次报出新画面尺寸（手机转向、进/退横屏应用）都在这里第一时间知道，
            // 不用等定时器 —— 反应快，画面才来不及跑到窗框外面去
            if (s.IndexOf("Texture:", StringComparison.Ordinal) >= 0)
            {
                var m = Regex.Match(s, @"Texture:\s*(\d+)x(\d+)");
                if (m.Success)
                {
                    int w = 0, h = 0;
                    int.TryParse(m.Groups[1].Value, out w);
                    int.TryParse(m.Groups[2].Value, out h);
                    OnTexSizeFromLog(w, h);
                }
            }
        }

        private int _texW, _texH;

        private void OnTexSizeFromLog(int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            if (w == _texW && h == _texH) return;
            _texW = w; _texH = h;
            // 手动锁了横屏/竖屏就不自动跟
            if (_prefs != null && _prefs.Orient != 0) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    try
                    {
                        if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                        bool swap = (_viewRot % 180) != 0;
                        int nw = swap ? h : w, nh = swap ? w : h;
                        int pw = Math.Max(1, _stage.ClientSize.Width), ph = Math.Max(1, _stage.ClientSize.Height);
                        // 比例变了说明窗口马上要换形状：趁 scrcpy 已经把窗口撑大、我们还没跟上这一瞬，
                        // 先把画面藏起来，等窗体量好、画面摆正再露出来 —— 就不会看到它跑到窗框外面
                        if (Math.Abs((double)nw / nh - (double)pw / ph) > 0.02)
                        {
                            try { ShowWindow(_child, 0); } catch { }
                        }
                        _rotRestarted = false;
                        RefreshFitAsync(true);
                    }
                    catch { }
                }));
            }
            catch { }
        }

        private void FindWindowTick()
        {
            _findTries++;
            if (_proc == null || _proc.HasExited)
            {
                _findTimer.Stop();
                // 第一次连接经常栽在 adb 冷启 / 首次推组件上，自动重来一次基本都能成
                if (_mirrorRetry > 0 && _serial != null)
                {
                    _mirrorRetry--;
                    // 第一次重试顺便把编码降级：H.265 遇到不支持的机器就退回 H.264
                    _vcodec = "h264";
                    string serial = _serial;
                    // 手机被系统标成 offline（连接掉线）时，先在电脑这边把 adb 连接重连一次，
                    // 只动电脑侧，不碰手机任何设置
                    if (FullLog().IndexOf("offline", StringComparison.OrdinalIgnoreCase) >= 0)
                        AdbCli.Run("reconnect offline", 5000);
                    StopMirror();
                    ShowCover(Cover.Wait);
                    _coverHint.Text = "第一次没连上，正在自动重试…";
                    var t = new System.Windows.Forms.Timer { Interval = 1200 };
                    t.Tick += (s2, e2) =>
                    {
                        t.Stop();
                        t.Dispose();
                        StartMirror(serial);
                    };
                    t.Start();
                    return;
                }
                ShowCover(Cover.Error);
                _coverTitle.Text = "连接失败";
                string lg = FullLog();
                if (lg.IndexOf("offline", StringComparison.OrdinalIgnoreCase) >= 0)
                    lg = "手机这会儿被系统标成「offline」了（连接掉线），不是软件坏了：\r\n"
                       + "把数据线拔下来重插一下（或者换个 USB 口），再点下面的「刷新」→「连接」。\r\n\r\n" + lg;
                _errBox.Text = lg;
                return;
            }
            IntPtr h = FindByPid(_proc.Id);
            if (h == IntPtr.Zero)
            {
                // 首次连接要先往手机里推投屏组件（几百 KB），慢的时候十几秒很正常，
                // 所以这里给足 120 秒，别刚推一半就判失败
                int secs = _findTries * 300 / 1000;
                if (_coverHint != null && _coverHint.Visible)
                    _coverHint.Text = secs < 20
                        ? "正在连接手机…"
                        : "正在连接手机…已等 " + secs + " 秒\r\n第一次连接要先往手机里放投屏组件，慢一点正常";
                if (_findTries > 400)
                {
                    _findTimer.Stop();
                    ShowCover(Cover.Error);
                    _coverTitle.Text = "连接超时";
                    _errBox.Text = FullLog();
                    StopMirror();
                }
                return;
            }
            _findTimer.Stop();
            Embed(h);
        }

        private string FullLog()
        {
            string s;
            lock (_log) s = _log.ToString().Trim();
            if (s.Length == 0) s = "没拿到详细信息。拔插一下数据线，或者点「刷新」再连一次。";
            return s;
        }

        private static IntPtr FindByPid(int pid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, p) =>
            {
                uint wp;
                GetWindowThreadProcessId(h, out wp);
                if (wp != (uint)pid) return true;
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                string c = cls.ToString();
                // scrcpy 的画面窗口就是 SDL 那个顶层窗口
                if (c.IndexOf("SDL", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // 跨进程挪画面窗口一律改成异步投递：MoveWindow/SetWindowPos 默认是同步 SendMessage，
        // scrcpy 那侧正在解码时会把本程序的界面线程一起拖住（表现就是鼠标一直转圈、点按钮没反应）
        private void MoveChildAsync()
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                if (!Visible || WindowState == FormWindowState.Minimized)
                {
                    ShowWindow(_child, 0);   // 主窗口收起来了，画面也一起收
                    return;
                }
                // 画面窗口不再是子窗口了，改成按“盘面在屏幕上的位置”把它摆过去
                Point p = _stage.PointToScreen(Point.Empty);
                int w = Math.Max(1, _stage.ClientSize.Width), h = Math.Max(1, _stage.ClientSize.Height);
                SetWindowPos(_child, IntPtr.Zero, p.X, p.Y, w, h,
                             0x0004   // SWP_NOZORDER
                           | 0x0010   // SWP_NOACTIVATE
                           | 0x0040   // SWP_SHOWWINDOW
                           | 0x4000); // SWP_ASYNCWINDOWPOS
                ClampChild(w, h);
                _lastChildW = w;
                _lastChildH = h;
            }
            catch { }
        }

        // 同步版：换横竖屏那一下必须先把画面摆到位再露出来，异步会晚一拍、露在窗框外
        // （只在换比例的这一瞬间用一次，平时一律走 MoveChildAsync，避免拖住界面线程）
        private void MoveChildNow()
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                Point p = _stage.PointToScreen(Point.Empty);
                int w = Math.Max(1, _stage.ClientSize.Width), h = Math.Max(1, _stage.ClientSize.Height);
                SetWindowPos(_child, IntPtr.Zero, p.X, p.Y, w, h,
                             0x0004 | 0x0010 | 0x0040);
                ClampChild(w, h);
                _lastChildW = w;
                _lastChildH = h;
            }
            catch { }
        }

        // 给画面窗口切一块"只允许画在这里"的区域，尺寸就是我们盘面的大小。
        // 这样手机一转向、scrcpy 自己把窗口撑大那一瞬间，画面也只会在盘面这块区域里画，
        // 绝不会甩到窗口外面去（等我们跟上尺寸再重切一次，就恢复满屏）
        private void ClampChild(int w, int h)
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child)) return;
                IntPtr rgn = CreateRectRgn(0, 0, Math.Max(1, w), Math.Max(1, h));
                SetWindowRgn(_child, rgn, true);   // 区域交给系统管，不用自己删
            }
            catch { }
        }

        private void SyncChild()
        {
            try
            {
                if (_child == IntPtr.Zero || !IsWindow(_child))
                {
                    IntPtr h = FindStageSdl();
                    if (h != IntPtr.Zero) _child = h;
                    else if (_proc != null && !_proc.HasExited)
                    {
                        h = FindByPid(_proc.Id);
                        if (h != IntPtr.Zero) { Embed(h); return; }
                    }
                }
                if (_child == IntPtr.Zero) return;
                MoveChildAsync();
            }
            catch { }
        }

        // 接进面板以后 SDL 窗口就成了本面板的子窗口，只能从子窗口里找
        private IntPtr FindStageSdl()
        {
            IntPtr found = IntPtr.Zero;
            EnumChildWindows(_stage.Handle, (h, p) =>
            {
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString().IndexOf("SDL", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private void Embed(IntPtr hwnd)
        {
            try
            {
                // 先认下这个句柄：下面会触发布局，布局看到 _child==0 又会走 SyncChild→Embed，
                // 不先占住就是死循环（会把程序堆栈打爆）
                _child = hwnd;
                int style = GetWindowLong(hwnd, -16);
                style &= ~0x00C00000;   // WS_CAPTION
                style &= ~0x00040000;   // WS_THICKFRAME
                style &= ~0x00010000;   // WS_SYSMENU
                style &= ~0x40000000;   // 去掉 WS_CHILD：它保持顶层窗口身份
                style |= unchecked((int)0x80000000);   // WS_POPUP
                SetWindowLong(hwnd, -16, style);
                // 不让它在任务栏单独占一个按钮，归属到我们窗口就行
                int ex = GetWindowLong(hwnd, -20);
                SetWindowLong(hwnd, -20, ex | 0x00000080 /*WS_EX_TOOLWINDOW*/);
                // 只设“归属窗口”，不做 SetParent：归属窗口始终浮在主人上面、跟着主人一起最小化，
                // 而 DWM 仍把它当普通顶层窗口合成，不会和 WinForms 抢绘制，也不会被当成视频叠加层
                SetWindowLongPtr(hwnd, -8 /*GWLP_HWNDPARENT*/, Handle);
                ApplyChildZ();      // 前后层级要和我们这个窗口一致，不然画面会被压在自己窗框底下（黑屏）
                ShowWindow(hwnd, 5);
                MoveChildAsync();
                // 明确喂一个 WM_SIZE：SDL 收到才会按新尺寸重建渲染目标，否则第一帧就是黑的
                PostMessage(hwnd, 0x0005, IntPtr.Zero, (IntPtr)((_stage.ClientSize.Height << 16) | (_stage.ClientSize.Width & 0xFFFF)));
                _cover.Visible = false;
                ClearBusyCursor();
                SetFocus(hwnd);
                UpdateNavState();
                // 窗口尺寸/旋转角统一由 RefreshFitAsync 按 scrcpy 自报的画面尺寸校正，
                // 这里不再按 dumpsys 的 cur= 套（那个数会和真实画面不符，套出来就是大黑边）
                RefreshFitAsync(true);
                // 半秒后再兜一次：确认尺寸、可见性、重画（第一次连接偶发黑屏就是这一步救回来的）
                RepairChildLater();
                StartWatch();
            }
            catch
            {
                _coverTitle.Text = "画面嵌入失败";
                _coverHint.Text = "投屏已经起来了，但没能放进窗口里。点断开重试一次。";
            }
        }

        private void RepairChildLater()
        {
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                if (_child == IntPtr.Zero) return;
                try
                {
                    ApplyChildZ();
                    bool need = false;
                    if (!IsWindowVisible(_child)) { ShowWindow(_child, 5); need = true; }
                    // 只在这一刻发现尺寸不对才改一次；尺寸本来就对就不动，少一次重画就少一次闪
                    RECT rc;
                    if (GetWindowRect(_child, out rc))
                    {
                        int cw = rc.Right - rc.Left, chh = rc.Bottom - rc.Top;
                        if (Math.Abs(cw - _stage.ClientSize.Width) > 1 || Math.Abs(chh - _stage.ClientSize.Height) > 1)
                        {
                            MoveChildAsync();
                            need = true;
                        }
                    }
                    if (need) RedrawWindow(_child, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100);
                    _cover.Visible = false;
                }
                catch { }
            };
            t.Start();
        }

        // 连上之后再盯 8 秒：scrcpy 有时会重建自己的窗口，或者掉出面板，
        // 一旦发现孩子窗口没了/换了/不在了，就重新找一次接进来，免得只剩黑屏
        private void StartWatch()
        {
            StopWatch();
            _watchTries = 0;
            _fixTries = 0;
            StartSizeWatch();   // 长期跟着画面比例走（只读本地窗口，不碰手机，也不会让鼠标转圈）
            _watchTimer = new System.Windows.Forms.Timer { Interval = 900 };
            _watchTimer.Tick += (s, e) =>
            {
                _watchTries++;
                if (_watchTries > 8 || _proc == null || _proc.HasExited)
                {
                    StopWatch();
                    return;
                }
                try
                {
                    if (_child != IntPtr.Zero && IsWindow(_child))
                    {
                        // 位置/尺寸对得上就什么都不做（只读判断，不重画）
                        RECT rc;
                        Point sp = _stage.PointToScreen(Point.Empty);
                        if (GetWindowRect(_child, out rc))
                        {
                            int cw = rc.Right - rc.Left, chh = rc.Bottom - rc.Top;
                            if (Math.Abs(cw - _stage.ClientSize.Width) <= 1 && Math.Abs(chh - _stage.ClientSize.Height) <= 1
                                && Math.Abs(rc.Left - sp.X) <= 1 && Math.Abs(rc.Top - sp.Y) <= 1) return;
                        }
                        // 最多纠正两次：再改下去就是和 SDL 抢尺寸，越改越闪
                        if (_fixTries >= 2) { StopWatch(); return; }
                        _fixTries++;
                        MatchChild();
                        return;
                    }
                    // 画面窗口现在是顶层窗口（只设了归属），直接按进程找
                    IntPtr h = FindByPid(_proc.Id);
                    if (h == IntPtr.Zero) return;      // 真找不到就保留原句柄，别清空
                    StopWatch();
                    Embed(h);
                }
                catch { }
            };
            _watchTimer.Start();
        }

        private void StopWatch()
        {
            StopSizeWatch();
            if (_watchTimer == null) return;
            try { _watchTimer.Stop(); _watchTimer.Dispose(); } catch { }
            _watchTimer = null;
        }

        // 「跟随画面」：手机画面比例一变（手机转了、进了横屏应用），scrcpy 会自己改自己窗口的尺寸。
        // 这里只读自家这个窗口的矩形，发现尺寸不是我们上次设的那个，就说明画面比例变了，
        // 按新比例把我们的窗口套一次。全程不碰手机、不发 adb，所以不会有鼠标转圈的问题。
        private void StartSizeWatch()
        {
            StopSizeWatch();
            _sizeTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _sizeTimer.Tick += (s, e) => SizeWatchTick();
            _sizeTimer.Start();
        }

        private void StopSizeWatch()
        {
            if (_sizeTimer == null) return;
            try { _sizeTimer.Stop(); _sizeTimer.Dispose(); } catch { }
            _sizeTimer = null;
        }

        private void SizeWatchTick()
        {
            try
            {
                if (_proc == null || _proc.HasExited) { StopSizeWatch(); return; }
                if (!Visible || WindowState == FormWindowState.Minimized) return;
                // 兜底：窗口在、我们也在显示，画面却还是藏着的（换比例那一瞬间出错，或 scrcpy 自己把窗藏了）
                // 就把它亮出来 —— 这就是"第一次连接一片黑"的保险
                if (_child != IntPtr.Zero && IsWindow(_child) && !IsWindowVisible(_child))
                {
                    ShowWindow(_child, 5);
                    MoveChildAsync();
                    Dbg("watchdog: child was hidden, reshow");
                    return;
                }
                // 只有「跟随画面」才自动变窗口；用户手动锁了横屏/竖屏就不插手
                if (_prefs.Orient != 0) return;
                int vw, vh;
                if (!LastVideoSize(out vw, out vh)) return;
                if (vw == _lastFitW && vh == _lastFitH) return;
                // 画面尺寸变了（手机转向/应用全屏化）：连旋转角一起重新校一遍
                _rotRestarted = false;
                RefreshFitAsync(true);
            }
            catch { }
        }

        private void StopMirror()
        {
            _findTimer.Stop();
            StopWatch();
            StopOrientWatch();
            if (_child != IntPtr.Zero)
            {
                // 画面窗口是独立的顶层窗口（只是归属我们），这里先收起来，进程随后被杀掉
                try { ShowWindow(_child, 0); } catch { }
                _child = IntPtr.Zero;
            }
            if (_proc != null)
            {
                try { if (!_proc.HasExited) _proc.Kill(true); } catch { }
                try { _proc.Dispose(); } catch { }
                _proc = null;
            }
            _stage.SuspendLayout();
            _cover.Visible = true;
            _stage.ResumeLayout();
            UpdateNavState();
        }

        private void SetAudio(int mode)
        {
            if (mode == 2)
            {
                if (_sdk == 0 && _serial != null) _sdk = AdbCli.Sdk(_serial);
                if (_sdk > 0 && _sdk < 33)
                {
                    MessageBox.Show(this,
                        "「同时出声」需要 Android 13 及以上。\r\n这台手机是 Android " + (int)(_sdk - 20) + "，只能选「仅电脑」或「仅手机」。",
                        "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }
            if (_prefs.Audio == mode) return;
            _prefs.Audio = mode;
            _prefs.Save(_dataDir);
            UpdateAudioPills();
            if (_serial != null && _proc != null) StartMirror(_serial);   // 声音模式是启动参数，切换要重连一次
        }

        private void OpenFiles()
        {
            if (_serial == null)
            {
                MessageBox.Show(this, "先连上手机，再看手机里的文件。", "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_files != null && !_files.IsDisposed)
            {
                _files.Activate();
                return;
            }
            _files = new PhoneFilesForm(_serial, _model.Length > 0 ? _model : _serial);
            _files.FormClosed += (s, e) => _files = null;
            _files.Show(this);
            _files.CenterOn(this);
        }
    }

    // ============================ 手机互联：文件管理 ============================
    internal class PhoneFileItem
    {
        public string Name = "";
        public bool Dir;
        public long Size;
        public string Time = "";
        public string Perm = "";
    }

    internal class PhoneFilesForm : PhoneWin
    {
        private readonly string _serial;
        private string _cwd = "/sdcard";
        private readonly ListView _list;
        private readonly Label _pathLb;
        private readonly Label _status;
        private PillButton _btnUp, _btnRefresh, _btnUpload, _btnDownload, _btnMkdir, _btnRename, _btnDel, _btnView;
        private readonly List<PhoneFileItem> _items = new List<PhoneFileItem>();

        private static readonly string[] TextExt =
        {
            ".txt", ".log", ".md", ".json", ".xml", ".ini", ".cfg", ".conf", ".csv", ".properties",
            ".js", ".css", ".html", ".htm", ".java", ".kt", ".py", ".sh", ".bat", ".cs", ".c", ".h",
            ".yml", ".yaml", ".gradle", ".pro"
        };

        public PhoneFilesForm(string serial, string model)
            : base("手机文件", new Size(480, 620), new Size(430, 420))
        {
            _serial = serial;
            TitleLb.Text = "手机文件 · " + model;

            _pathLb = new Label
            {
                Text = _cwd,
                AutoSize = false,
                Bounds = new Rectangle(78, 50, ClientSize.Width - 90, 26),
                ForeColor = Theme.TextColor,
                BackColor = Color.Transparent,
                Font = Theme.FR(13f),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            Controls.Add(_pathLb);

            _btnUp = new PillButton { Text = "上一级", Bounds = new Rectangle(8, 50, 62, 26) };
            _btnUp.Click += (s, e) => GoUp();
            Controls.Add(_btnUp);

            int x = 8;
            _btnUpload = Make("上传", ref x, (s, e) => Upload());
            _btnDownload = Make("下载", ref x, (s, e) => Download());
            _btnMkdir = Make("新建文件夹", ref x, (s, e) => NewFolder());
            _btnRename = Make("重命名", ref x, (s, e) => RenameSel());
            _btnDel = Make("删除", ref x, (s, e) => DeleteSel());
            _btnView = Make("查看", ref x, (s, e) => ViewSel());
            _btnRefresh = Make("刷新", ref x, (s, e) => Reload());

            _list = new ListView
            {
                Bounds = new Rectangle(8, 118, ClientSize.Width - 16, ClientSize.Height - 148),
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                HideSelection = false,
                Font = Theme.FR(13f),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White
            };
            _list.Columns.Add("名称", 250);
            _list.Columns.Add("大小", 80);
            _list.Columns.Add("时间", 116);
            _list.DoubleClick += (s, e) => OpenSel();
            _list.Resize += (s, e) => FitColumns();
            Controls.Add(_list);

            _status = new Label
            {
                Text = "",
                AutoSize = false,
                Bounds = new Rectangle(8, ClientSize.Height - 26, ClientSize.Width - 16, 20),
                ForeColor = Theme.Dim,
                BackColor = Color.Transparent,
                Font = Theme.FR(12f),
                AutoEllipsis = true
            };
            Controls.Add(_status);

            Resize += (s, e) => LayoutInner();
            Load += (s, e) => { CenterOn(Owner); LayoutInner(); Reload(); };
        }

        private PillButton Make(string text, ref int x, EventHandler onClick)
        {
            int w = Math.Max(52, (int)(text.Length * 17) + 8);
            var b = new PillButton { Text = text, Bounds = new Rectangle(x, 82, w, 26) };
            b.Click += onClick;
            Controls.Add(b);
            x += w + 6;
            return b;
        }

        private void LayoutInner()
        {
            _pathLb.Width = Math.Max(60, ClientSize.Width - 90);
            _list.Width = ClientSize.Width - 16;
            _list.Height = ClientSize.Height - 148;
            _status.Top = ClientSize.Height - 26;
            _status.Width = ClientSize.Width - 16;
            FitColumns();
        }

        private void FitColumns()
        {
            if (_list == null || _list.Columns.Count < 3) return;
            int w = _list.ClientSize.Width;
            _list.Columns[1].Width = 74;
            _list.Columns[2].Width = 112;
            _list.Columns[0].Width = Math.Max(120, w - 74 - 112 - 4);
        }

        private string Remote(string name)
        {
            return JoinPath(_cwd, name);
        }

        private static string JoinPath(string dir, string name)
        {
            if (name.StartsWith("/")) return name;
            if (dir.EndsWith("/")) return dir + name;
            return dir + "/" + name;
        }

        private string ParentOf(string p)
        {
            if (p == "/" || p.Length == 0) return "/";
            p = p.TrimEnd('/');
            int i = p.LastIndexOf('/');
            if (i <= 0) return "/";
            return p.Substring(0, i);
        }

        private void GoUp()
        {
            _cwd = ParentOf(_cwd);
            Reload();
        }

        private void Reload()
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                _pathLb.Text = _cwd;
                // /sdcard 这类是软链接，末尾不加 / 只会列出链接本身
                string lsPath = _cwd.EndsWith("/") ? _cwd : _cwd + "/";
                string outp = AdbCli.Run(AdbCli.Dev(_serial) + "shell ls -la " + AdbCli.Sh(lsPath), 30000);
                _items.Clear();
                foreach (string raw in outp.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    char c0 = line[0];
                    if (c0 != '-' && c0 != 'd' && c0 != 'l') continue;
                    var parts = Regex.Split(line, "\\s+");
                    if (parts.Length < 8) continue;
                    var it = new PhoneFileItem();
                    it.Perm = parts[0];
                    it.Dir = parts[0][0] == 'd';
                    long sz;
                    if (long.TryParse(parts[4], out sz)) it.Size = sz;
                    it.Time = parts[5] + " " + parts[6];
                    string name = string.Join(" ", parts, 7, parts.Length - 7);
                    int arrow = name.IndexOf(" -> ");
                    if (arrow > 0) name = name.Substring(0, arrow);
                    if (name == "." || name == "..") continue;
                    it.Name = name.Trim();
                    if (it.Name.Length == 0) continue;
                    _items.Add(it);
                }

                _items.Sort((a, b) =>
                {
                    if (a.Dir != b.Dir) return a.Dir ? -1 : 1;
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });

                _list.BeginUpdate();
                _list.Items.Clear();
                foreach (var it in _items)
                {
                    var row = new ListViewItem(it.Dir ? "📁 " + it.Name : it.Name);
                    row.SubItems.Add(it.Dir ? "<文件夹>" : SizeText(it.Size));
                    row.SubItems.Add(it.Time);
                    row.Tag = it;
                    _list.Items.Add(row);
                }
                _list.EndUpdate();
                _status.Text = _items.Count + " 项" + (outp.Length == 0 ? "（读不到：手机可能已断开，或这个目录没有权限）" : "");
            }
            catch (Exception ex)
            {
                _status.Text = "读取失败：" + ex.Message;
            }
            finally { Cursor = Cursors.Default; }
        }

        private static string SizeText(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1048576) return (b / 1024.0).ToString("0.0") + " KB";
            if (b < 1073741824L) return (b / 1048576.0).ToString("0.0") + " MB";
            return (b / 1073741824.0).ToString("0.00") + " GB";
        }

        private PhoneFileItem Sel()
        {
            if (_list.SelectedItems.Count == 0) return null;
            return _list.SelectedItems[0].Tag as PhoneFileItem;
        }

        private void OpenSel()
        {
            var it = Sel();
            if (it == null) return;
            if (it.Dir)
            {
                _cwd = Remote(it.Name);
                Reload();
                return;
            }
            ViewSel();
        }

        private void NewFolder()
        {
            using (var f = new PhoneInputForm("新建文件夹", "文件夹名字", "新建文件夹"))
            {
                f.ShowDialog(this);
                if (f.DialogResult != DialogResult.OK || f.Value.Length == 0) return;
                AdbCli.Run(AdbCli.Dev(_serial) + "shell mkdir -p " + AdbCli.Sh(Remote(f.Value)), 30000);
                Reload();
            }
        }

        private void RenameSel()
        {
            var it = Sel();
            if (it == null) return;
            using (var f = new PhoneInputForm("重命名", "新名字", it.Name))
            {
                f.ShowDialog(this);
                if (f.DialogResult != DialogResult.OK || f.Value.Length == 0 || f.Value == it.Name) return;
                AdbCli.Run(AdbCli.Dev(_serial) + "shell mv " + AdbCli.Sh(Remote(it.Name)) + " " + AdbCli.Sh(Remote(f.Value)), 30000);
                Reload();
            }
        }

        private void DeleteSel()
        {
            var it = Sel();
            if (it == null) return;
            if (MessageBox.Show(this, "删除 " + it.Name + " ？删了找不回来。", "手机文件",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            AdbCli.Run(AdbCli.Dev(_serial) + "shell rm -rf " + AdbCli.Sh(Remote(it.Name)), 60000);
            Reload();
        }

        private void Upload()
        {
            var ofd = new OpenFileDialog { Multiselect = true, Title = "选择要传到手机的文件" };
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            var files = ofd.FileNames;
            Cursor = Cursors.WaitCursor;
            _status.Text = "正在上传…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int i = 0, ok = 0;
                foreach (string f in files)
                {
                    i++;
                    try
                    {
                        string r = AdbCli.Run(AdbCli.Dev(_serial) + "push " + AdbCli.Q(f) + " " + AdbCli.Q(Remote(Path.GetFileName(f))), 3600000);
                        if (r.IndexOf("error", StringComparison.OrdinalIgnoreCase) < 0) ok++;
                    }
                    catch { }
                }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        Cursor = Cursors.Default;
                        _status.Text = "上传完成：" + ok + " / " + i;
                        Reload();
                    }));
                }
                catch { }
            });
        }

        private void Download()
        {
            var it = Sel();
            if (it == null) return;
            using (var fbd = new FolderBrowserDialog())
            {
                fbd.Description = "把这个" + (it.Dir ? "文件夹" : "文件") + "存到电脑的哪个位置";
                if (fbd.ShowDialog(this) != DialogResult.OK) return;
                string dir = fbd.SelectedPath;
                Cursor = Cursors.WaitCursor;
                _status.Text = "正在下载…";
                string remote = Remote(it.Name);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string r = "";
                    try { r = AdbCli.Run(AdbCli.Dev(_serial) + "pull " + AdbCli.Q(remote) + " " + AdbCli.Q(dir), 3600000); }
                    catch { }
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            Cursor = Cursors.Default;
                            _status.Text = r.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ? "下载失败：" + r : "已存到 " + dir;
                        }));
                    }
                    catch { }
                });
            }
        }

        private void ViewSel()
        {
            var it = Sel();
            if (it == null) return;
            if (it.Dir)
            {
                _cwd = Remote(it.Name);
                Reload();
                return;
            }
            string remote = Remote(it.Name);
            string ext = Path.GetExtension(it.Name).ToLowerInvariant();
            bool isText = Array.IndexOf(TextExt, ext) >= 0;

            if (isText)
            {
                if (it.Size > 3 * 1024 * 1024)
                {
                    MessageBox.Show(this, "这个文件有点大（" + SizeText(it.Size) + "），不适合直接看。\r\n点「下载」存到电脑上再打开吧。",
                        "手机文件", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Cursor = Cursors.WaitCursor;
                _status.Text = "正在读取…";
                string txt = AdbCli.Run(AdbCli.Dev(_serial) + "shell cat " + AdbCli.Sh(remote), 60000);
                Cursor = Cursors.Default;
                _status.Text = "";
                new PhoneTextForm(it.Name, txt).Show(this);
                return;
            }

            // 其它类型：先拉到临时目录，再用系统默认程序打开
            string tmpDir = Path.Combine(Path.GetTempPath(), "DeskroPhone");
            try { Directory.CreateDirectory(tmpDir); } catch { }
            string local = Path.Combine(tmpDir, it.Name);
            Cursor = Cursors.WaitCursor;
            _status.Text = "正在取回文件…";
            AdbCli.Run(AdbCli.Dev(_serial) + "pull " + AdbCli.Q(remote) + " " + AdbCli.Q(local), 1800000);
            Cursor = Cursors.Default;
            _status.Text = "";
            if (File.Exists(local))
            {
                try { Process.Start(new ProcessStartInfo(local) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(this, "打不开：" + ex.Message, "手机文件"); }
            }
            else _status.Text = "取回失败，可以试试点「下载」另存一份。";
        }
    }


    // ============================ 「保持前端」胶囊开关 ============================
    // 一个小胶囊：左边一颗红/绿圆点，右边写「保持前端」。绿点=开着（窗口压在别人上面），红点=关着。
    internal class FrontChip : Control
    {
        public bool On;
        public string Caption = "保持前端";
        private bool _hover;

        public FrontChip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                   | ControlStyles.UserPaint | ControlStyles.ResizeRedraw
                   | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e) { On = !On; Invalidate(); base.OnClick(e); }

        // 点与四边的留白统一 8px：点 10px 高正好在 26 高的胶囊里 8 上 8 下，左边也留 8
        private const int Pad = 8;
        private const int Dot = 10;
        private const int Gap = 8;      // 点和文字之间
        private const int TextX = Pad + Dot + Gap;   // = 26

        private int TextWidth()
        {
            using (var f = Theme.F(11f, FontStyle.Regular))
                return TextRenderer.MeasureText(Caption, f, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        }

        // 按内容收紧：左边留白 + 点 + 间距 + 文字 + 右边留白
        public int FitWidth()
        {
            return TextX + TextWidth() + Pad;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            int rad = Math.Max(6, (Height - 1) / 2);

            Gfx.FillRound(g, _hover ? Theme.CardHi : Theme.Card, r, rad);
            Gfx.StrokeRound(g, On ? Color.FromArgb(46, 178, 107) : Theme.Line, r, rad, 1f);

            // 左边一颗红/绿点：绿 = 保持前端开着，红 = 普通窗口
            using (var b = new SolidBrush(On ? Color.FromArgb(40, 190, 100) : Color.FromArgb(226, 74, 74)))
                g.FillEllipse(b, Pad, (Height - Dot) / 2, Dot, Dot);

            // 文字框宽度就等于文字宽度，这样「居中」不会有富余，字就紧贴红绿点右边、右边留白也一致
            using (var f = Theme.F(11f, FontStyle.Regular))
                TextFit.Draw(g, Caption, f, On ? Theme.TextColor : Theme.Sub,
                             new Rectangle(TextX, 0, Math.Max(8, TextWidth()), Height));
        }
    }}

