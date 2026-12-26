using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Wave;

namespace DesktopNotes
{
    // ============================ 聊天数据 ============================
    public class ChatMsg
    {
        public bool Mine { get; set; }
        public string Kind { get; set; } = "text";   // text / file / voice / sys
        public string Text { get; set; } = "";
        public string FilePath { get; set; } = "";
        public long FileSize { get; set; }
        public int Dur { get; set; }
        public string Mode { get; set; } = "cam";   // 视频通话画面来源：cam / screen
        public string Time { get; set; } = "";

        // 下面几项只用于正在传的文件，不写进聊天记录
        [JsonIgnore] public long Transferred { get; set; }        // 已经传了多少字节
        [JsonIgnore] public DateTime StartAt { get; set; } = DateTime.MinValue;
        [JsonIgnore] public string Error { get; set; } = "";      // 非空表示这次没传成

        public bool InTransfer
        {
            get { return Kind == "file" && Error.Length == 0 && FileSize > 0 && Transferred < FileSize; }
        }
    }

    internal static class ChatStore
    {
        private static string _file = "";
        private static Dictionary<string, List<ChatMsg>> _all = new Dictionary<string, List<ChatMsg>>();

        public static void Init(string dataDir)
        {
            _file = Path.Combine(dataDir, "lan_chat.json");
            try
            {
                if (File.Exists(_file))
                {
                    string s = File.ReadAllText(_file, Encoding.UTF8);
                    var d = JsonSerializer.Deserialize<Dictionary<string, List<ChatMsg>>>(s);
                    if (d != null) _all = d;
                }
            }
            catch { }
        }

        public static List<ChatMsg> Get(string key)
        {
            List<ChatMsg> l;
            if (!_all.TryGetValue(key, out l))
            {
                l = new List<ChatMsg>();
                _all[key] = l;
            }
            return l;
        }

        public static void Add(string key, ChatMsg m)
        {
            var l = Get(key);
            l.Add(m);
            while (l.Count > 300) l.RemoveAt(0);
            Save();
        }

        public static void Save()
        {
            try { File.WriteAllText(_file, JsonSerializer.Serialize(_all), Encoding.UTF8); } catch { }
        }
    }

    // ============================ 小图标按钮 ============================
    internal class IconBtn : Control
    {
        private bool _hover;
        public bool Active;

        public IconBtn(string glyph, float size)
        {
            Text = glyph;
            Font = new Font("Segoe UI Emoji", size, FontStyle.Regular, GraphicsUnit.Pixel);
            Size = new Size(26, 26);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hover || Active)
            {
                using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 6))
                using (var b = new SolidBrush(Active ? Theme.Accent : Theme.CardHi))
                    g.FillPath(b, p);
            }
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(Active ? Color.White : Theme.Sub))
                g.DrawString(Text, Font, b, new RectangleF(0, 1, Width, Height), sf);
        }
    }

    // ============================ 文字小胶囊 ============================
    // 输入区底部那排按钮：白底圆角、居中文字，比图标更好认
    internal class PillButton : Control
    {
        private bool _hover;

        public bool Active;   // 录音中之类的“进行中”状态，用红色描边区分
        public bool Dim;      // 灰掉：当前用不上这个键（比如还没连上手机）

        public PillButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Font = Theme.F(12f, FontStyle.Regular);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int rad = rect.Height / 2;

            Color fill = Active ? Color.FromArgb(253, 236, 236) : (_hover ? Theme.CardHi : Color.White);
            Color line = Active ? Color.FromArgb(232, 78, 78) : (_hover ? Theme.Line : Theme.Line);
            Color text = Dim ? Theme.Dim : (Active ? Color.FromArgb(214, 62, 62) : (_hover ? Theme.TextColor : Theme.Sub));

            using (var p = Gfx.Round(rect, rad))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, p);
            Gfx.StrokeRound(g, line, rect, rad, 1f);

            // 按文字实际像素范围居中，水平垂直都摆正
            TextFit.Draw(g, Text, Font, text, new Rectangle(0, 0, Width, Height));
        }
    }

    // ============================ 聊天内容区 ============================
    internal class ChatView : Control
    {
        private readonly List<ChatMsg> _msgs = new List<ChatMsg>();
        private readonly List<object[]> _hit = new List<object[]>();
        private int _scroll;
        private int _total;
        private bool _stick = true;
        private const int MaxBubble = 248;

        public event Action<string, string> ActionClicked;   // kind, path
        public event Action<string, string> MenuRequested;   // 右键：kind, path

        public ChatView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Bg;
        }

        public void SetMessages(List<ChatMsg> list)
        {
            _msgs.Clear();
            if (list != null) _msgs.AddRange(list);
            ScrollToEnd();
        }

        public void Add(ChatMsg m)
        {
            if (m == null || _msgs.Contains(m)) return;
            _msgs.Add(m);
            ScrollToEnd();
        }

        public void ScrollToEnd()
        {
            _stick = true;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            _stick = false;
            _scroll -= e.Delta / 2;
            if (_scroll < 0) _scroll = 0;
            int max = Math.Max(0, _total - Height);
            if (_scroll > max) _scroll = max;
            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            foreach (var h in _hit)
            {
                var r = (Rectangle)h[0];
                if (r.Contains(e.Location))
                {
                    string kind = (string)h[1];
                    string path = (string)h[2];
                    var a = ActionClicked;
                    if (a != null) a(kind, path);
                    return;
                }
            }
        }

        // 右键气泡：另存为 / 打开文件 / 打开所在文件夹
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Right) return;
            foreach (var h in _hit)
            {
                var r = (Rectangle)h[0];
                if (!r.Contains(e.Location)) continue;
                var m = MenuRequested;
                if (m != null) m((string)h[1], (string)h[2]);
                return;
            }
        }

        private static string DurText(int sec)
        {
            if (sec <= 0) sec = 1;
            return (sec / 60) + ":" + (sec % 60).ToString("00");
        }

        public static string SizeText(long b)
        {
            if (b >= 1024L * 1024 * 1024 * 1024) return (b / 1024.0 / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " TB";
            if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
            if (b >= 1024 * 1024) return (b / 1024.0 / 1024.0).ToString("0.0") + " MB";
            if (b >= 1024) return (b / 1024.0).ToString("0") + " KB";
            return b + " B";
        }

        // 先量一遍总高度，滑动位置才不会算错
        private void Measure()
        {
            using (var fText = Theme.F(14f, FontStyle.Regular))
            using (var fSmall = Theme.F(11f, FontStyle.Regular))
            {
                int y = 8;
                foreach (var m in _msgs)
                {
                    if (m.Kind == "sys")
                    {
                        var sz0 = TextRenderer.MeasureText(m.Text, fSmall, new Size(Math.Max(40, Width - 40), int.MaxValue), TextFormatFlags.WordBreak);
                        y += sz0.Height + 12;
                        continue;
                    }
                    int h;
                    if (m.Kind == "text")
                        h = Wrap(m.Text ?? "", fText).Count * LineH + 18;
                    else if (m.Kind == "file") h = m.InTransfer ? 64 : 54;
                    else h = 42;
                    y += h + 4 + 24;
                }
                _total = Math.Max(Height, y + 8);
            }

            if (_stick) _scroll = Math.Max(0, _total - Height);
            int max = Math.Max(0, _total - Height);
            if (_scroll > max) _scroll = max;
            if (_scroll < 0) _scroll = 0;
        }

        // 纯文字折行：按气泡可用宽度逐字试排，超宽就换行
        private const int LineH = 20;

        private List<string> Wrap(string text, Font f)
        {
            int maxW = MaxBubble - 24;
            var lines = new List<string>();
            if (text == null) text = "";
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');

            foreach (var para in text.Split('\n'))
            {
                if (para.Length == 0) { lines.Add(""); continue; }
                var buf = new StringBuilder();
                foreach (char c in para)
                {
                    string test = buf.ToString() + c;
                    int tw = TextRenderer.MeasureText(test, f, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Width;
                    if (tw > maxW && buf.Length > 0)
                    {
                        lines.Add(buf.ToString());
                        buf.Clear();
                    }
                    buf.Append(c);
                }
                lines.Add(buf.ToString());
            }

            if (lines.Count == 0) lines.Add("");
            return lines;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg);

            Measure();
            _hit.Clear();

            using (var fText = Theme.F(14f, FontStyle.Regular))
            using (var fMeta = Theme.F(13f, FontStyle.Regular))
            using (var fSmall = Theme.F(11f, FontStyle.Regular))
            {
                int y = 8 - _scroll;

                foreach (var m in _msgs)
                {
                    if (m.Kind == "sys")
                    {
                        var sz0 = TextRenderer.MeasureText(m.Text, fSmall, new Size(Width - 40, int.MaxValue), TextFormatFlags.WordBreak);
                        TextRenderer.DrawText(g, m.Text, fSmall, new Rectangle(20, y, Width - 40, sz0.Height), Theme.Dim,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                        y += sz0.Height + 12;
                        continue;
                    }

                    int w, h;
                    List<string> lines = null;
                    if (m.Kind == "text")
                    {
                        lines = Wrap(m.Text ?? "", fText);
                        int lw = 0;
                        foreach (var ln in lines)
                        {
                            int sum = TextRenderer.MeasureText(ln, fText,
                                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Width;
                            if (sum > lw) lw = sum;
                        }
                        w = Math.Min(MaxBubble, Math.Max(60, lw + 24));
                        h = lines.Count * LineH + 18;
                    }
                    else if (m.Kind == "file")
                    {
                        w = m.InTransfer ? Math.Max(MaxBubble, Width - 24) : MaxBubble;
                        h = m.InTransfer ? 64 : 54;
                    }
                    else
                    {
                        w = 150;
                        h = 42;
                    }

                    int x = m.Mine ? Width - 12 - w : 12;
                    var rect = new Rectangle(x, y, w, h);

                    using (var p = Gfx.Round(rect, 10))
                    using (var b = new SolidBrush(m.Mine ? Theme.Accent : Theme.Card))
                        g.FillPath(b, p);

                    Color fg = m.Mine ? Color.White : Theme.TextColor;
                    Color sub = m.Mine ? Color.FromArgb(225, 255, 255, 255) : Theme.Dim;

                    if (m.Kind == "text")
                    {
                        int cy = rect.Y + 9;
                        foreach (var ln in lines)
                        {
                            TextRenderer.DrawText(g, ln, fText, new Rectangle(rect.X + 12, cy, rect.Width - 24, LineH), fg,
                                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                            cy += LineH;
                        }
                    }
                    else if (m.Kind == "file")
                    {
                        string nm = Path.GetFileName(m.FilePath);
                        if (string.IsNullOrEmpty(nm)) nm = "文件";
                        TextRenderer.DrawText(g, "📄", new Font("Segoe UI Emoji", 15f, FontStyle.Regular, GraphicsUnit.Pixel),
                            new Rectangle(rect.X + 10, rect.Y + 14, 24, 24), fg, TextFormatFlags.NoPrefix);
                        TextRenderer.DrawText(g, nm, fMeta, new Rectangle(rect.X + 38, rect.Y + 9, rect.Width - 50, 20), fg,
                            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                        if (m.Error.Length > 0)
                        {
                            // 传输失败：把原因直接写在气泡里，不再静默吞掉
                            TextRenderer.DrawText(g, m.Error, fSmall, new Rectangle(rect.X + 38, rect.Y + 29, rect.Width - 50, 16),
                                m.Mine ? Color.FromArgb(255, 226, 226) : Color.FromArgb(208, 74, 70),
                                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                        }
                        else if (m.InTransfer)
                        {
                            int pct = m.FileSize > 0 ? (int)(m.Transferred * 100 / m.FileSize) : 0;
                            var track = new Rectangle(rect.X + 38, rect.Y + 33, rect.Width - 52, 6);
                            using (var tb = new SolidBrush(m.Mine ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0)))
                                g.FillRectangle(tb, track);
                            int fw = (int)(track.Width * (m.Transferred / (double)m.FileSize));
                            if (fw < 3) fw = 3;
                            if (fw > track.Width) fw = track.Width;
                            using (var fb = new SolidBrush(m.Mine ? Color.White : Theme.Accent))
                                g.FillRectangle(fb, new Rectangle(track.X, track.Y, fw, track.Height));

                            double secs = m.StartAt == DateTime.MinValue ? 0 : (DateTime.Now - m.StartAt).TotalSeconds;
                            double sp = secs > 0.5 ? m.Transferred / secs : 0;
                            string info = pct + "%　" + SizeText(m.Transferred) + " / " + SizeText(m.FileSize);
                            if (sp > 1024)
                            {
                                info += "　" + SizeText((long)sp) + "/s";
                                long leftB = Math.Max(0, m.FileSize - m.Transferred);
                                long leftS = (long)Math.Min(359999, leftB / sp);
                                info += "　剩 " + (leftS / 60) + ":" + (leftS % 60).ToString("00");
                            }
                            TextRenderer.DrawText(g, info, fSmall, new Rectangle(rect.X + 38, rect.Y + 41, rect.Width - 50, 16), sub,
                                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                        }
                        else
                        {
                            TextRenderer.DrawText(g, SizeText(m.FileSize) + "　点一下打开 · 右键另存为", fSmall,
                                new Rectangle(rect.X + 38, rect.Y + 29, rect.Width - 50, 16), sub, TextFormatFlags.NoPrefix);
                        }
                        _hit.Add(new object[] { rect, "file", m.FilePath });
                    }
                    else if (m.Kind == "voice")
                    {
                        TextRenderer.DrawText(g, "▶", fMeta, new Rectangle(rect.X + 12, rect.Y + 11, 18, 20), fg, TextFormatFlags.NoPrefix);
                        TextRenderer.DrawText(g, "语音", fMeta, new Rectangle(rect.X + 32, rect.Y + 11, 40, 20), fg, TextFormatFlags.NoPrefix);
                        TextRenderer.DrawText(g, DurText(m.Dur) + "″", fSmall,
                            new Rectangle(rect.Right - 46, rect.Y + 14, 34, 16), sub, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
                        _hit.Add(new object[] { rect, "voice", m.FilePath });
                    }

                    y = rect.Bottom + 4;
                    TextRenderer.DrawText(g, m.Time, fSmall,
                        new Rectangle(m.Mine ? rect.Right - 70 : rect.X + 2, y, 68, 14), Theme.Dim,
                        (m.Mine ? TextFormatFlags.Right : TextFormatFlags.Left) | TextFormatFlags.NoPrefix);
                    y += 24;
                }

                if (_msgs.Count == 0)
                    TextRenderer.DrawText(g, "打个招呼吧，消息只在局域网内直传", fMeta,
                        new Rectangle(12, 30, Width - 24, 24), Theme.Dim,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            }
        }
    }

    // ============================ 聊天窗口 ============================
    internal class ChatForm : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);

        private readonly LanPeer _peer;
        private readonly LanService _svc;
        private readonly string _key;
        private readonly string _recDir;

        private ChatView _view;
        private TextBox _input;
        private Label _ph;
        private Panel _bar;
        private Label _nameLb;
        private IconBtn _close;
        private Panel _card;
        private PillButton _mic;
        private Recorder _rec;
        private System.Windows.Forms.Timer _recTimer;
        private int _recSec;
        private WaveOutEvent _out;
        private AudioFileReader _reader;

        public LanPeer Peer { get { return _peer; } }

        public ChatForm(LanPeer peer, LanService svc, string recDir)
        {
            _peer = peer;
            _svc = svc;
            _recDir = recDir;
            _key = (peer.Name ?? "") + "@" + (peer.Ip ?? "");

            Text = "和 " + peer.Name + " 聊天";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            AppIcon.Apply(this);
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            Font = Theme.FR(14f);
            ClientSize = new Size(392, 520);
            MinimumSize = new Size(380, 380);

            BuildUi();
        }

        private void BuildUi()
        {
            _bar = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(1, 1, ClientSize.Width - 2, 44) };
            // 整个顶部栏（含头像、昵称文字）都能按住拖动窗口；
            // 之前只给 Panel 自己挂了拖动，鼠标落在头像/昵称这些子控件上就没反应
            MouseEventHandler dragBar = (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
            };
            _bar.MouseDown += dragBar;
            Controls.Add(_bar);

            var av = new PictureBox { Bounds = new Rectangle(14, 10, 26, 26), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Bg };
            if (_peer.Avatar != null) av.Image = _peer.Avatar;
            else
            {
                var bmp = new Bitmap(26, 26);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, 0, 0, 25, 25);
                    using (var f = Theme.F(12f, FontStyle.Bold))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(string.IsNullOrEmpty(_peer.Name) ? "?" : _peer.Name.Substring(0, 1), f, Brushes.White, new RectangleF(0, 0, 26, 26), sf);
                }
                av.Image = bmp;
            }
            _bar.Controls.Add(av);
            av.MouseDown += dragBar;

            _nameLb = new Label
            {
                Text = _peer.Name ?? "",
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Bold),
                BackColor = Theme.Bg,
                Bounds = new Rectangle(47, 11, _bar.Width - 94, 22),
                AutoEllipsis = true
            };
            _bar.Controls.Add(_nameLb);
            _nameLb.MouseDown += dragBar;

            _close = new IconBtn("✕", 13f) { Bounds = new Rectangle(_bar.Width - 34, 9, 26, 26) };
            _close.Click += (s, e) => Close();
            _bar.Controls.Add(_close);

            _view = new ChatView { Bounds = new Rectangle(1, 45, ClientSize.Width - 2, ClientSize.Height - 45 - 128) };
            _view.ActionClicked += (kind, path) =>
            {
                if (kind == "file") OpenFile(path);
                else PlayVoice(path);
            };
            _view.MenuRequested += (kind, path) => ShowBubbleMenu(path);
            Controls.Add(_view);

            // 输入区
            _card = new Panel { BackColor = Theme.Card, Bounds = new Rectangle(10, ClientSize.Height - 124, ClientSize.Width - 20, 112) };
            _card.Resize += (s, e) =>
            {
                try
                {
                    using (var p = Gfx.Round(new Rectangle(0, 0, _card.Width, _card.Height), 12))
                        _card.Region = new Region(p);
                }
                catch { }
            };
            Controls.Add(_card);

            _input = new TextBox
            {
                Multiline = true,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(14f, FontStyle.Regular),
                Bounds = new Rectangle(12, 10, _card.Width - 24, 56),
                ScrollBars = ScrollBars.None
            };
            _input.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    SendText();
                }
            };
            _input.TextChanged += (s, e) => UpdatePh();
            _card.Controls.Add(_input);

            _ph = new Label
            {
                Text = "说点什么，回车发送，Shift+回车换行",
                ForeColor = Theme.Dim,
                Font = Theme.F(13f, FontStyle.Regular),
                BackColor = Theme.Card,
                Bounds = new Rectangle(16, 12, _card.Width - 32, 20),
                AutoEllipsis = true,
                Enabled = false
            };
            _ph.Click += (s, e) => _input.Focus();
            _card.Controls.Add(_ph);
            _ph.BringToFront();

            var fileBtn = new PillButton { Text = "文件", Bounds = new Rectangle(6, 76, 44, 24) };
            fileBtn.Click += (s, e) => SendFile();
            _card.Controls.Add(fileBtn);

            _mic = new PillButton { Text = "语音", Bounds = new Rectangle(56, 76, 44, 24) };
            _mic.Click += (s, e) => ToggleVoice();
            _card.Controls.Add(_mic);

            var callBtn = new PillButton { Text = "电话", Bounds = new Rectangle(106, 76, 44, 24) };
            callBtn.Click += (s, e) =>
            {
                if (CallHub.Svc == null) { ShowTip("内部通讯还没启动，先在主界面打开局域网互传"); return; }
                CallHub.Start(_peer);
            };
            _card.Controls.Add(callBtn);

            var videoBtn = new PillButton { Text = "视频", Bounds = new Rectangle(156, 76, 44, 24) };
            videoBtn.Click += (s, e) =>
            {
                if (VideoHub.Svc == null) { ShowTip("内部通讯还没启动，先在主界面打开局域网互传"); return; }
                VideoHub.Start(_peer, "cam");
            };
            _card.Controls.Add(videoBtn);

            var rcBtn = new PillButton { Text = "远程", Bounds = new Rectangle(206, 76, 44, 24) };
            rcBtn.Click += (s, e) =>
            {
                if (VideoHub.Svc == null) { ShowTip("内部通讯还没启动，先在主界面打开局域网互传"); return; }
                VideoHub.Start(_peer, "screen");
            };
            _card.Controls.Add(rcBtn);

            var send = new FlatButton { Text = "发送", TextSize = 13f, Bounds = new Rectangle(_card.Width - 78, 74, 66, 28) };
            send.Click += (s, e) => SendText();
            _card.Controls.Add(send);

            _card.Resize += (s, e) =>
            {
                send.Left = _card.Width - 78;
                _input.Width = _card.Width - 24;
                _ph.Width = _card.Width - 32;
                _view.Height = Math.Max(80, ClientSize.Height - 45 - 128);
                _view.Width = ClientSize.Width - 2;
            };

            _view.SetMessages(ChatStore.Get(_key));
        }

        private void UpdatePh()
        {
            if (_ph == null) return;
            _ph.Visible = _input.TextLength == 0 && _rec == null;
        }

        // 点「视频」先问一句发什么画面
        private void OpenVideoMenu(Control anchor)
        {
            var m = new ContextMenuStrip { ShowImageMargin = false };
            m.Items.Add("用摄像头", null, (s, e) => VideoHub.Start(_peer, "cam"));
            m.Items.Add("共享我的屏幕", null, (s, e) => VideoHub.Start(_peer, "screen"));
            m.Show(anchor, new Point(0, anchor.Height + 2));
        }

        // 临时提示：借输入框上方的占位文字显示，2.6 秒后自己还原
        private System.Windows.Forms.Timer _tipTimer;

        private void ShowTip(string text)
        {
            if (_ph == null) return;
            if (_tipTimer != null) { _tipTimer.Stop(); _tipTimer.Dispose(); _tipTimer = null; }
            _ph.Text = text;
            _ph.Visible = true;

            _tipTimer = new System.Windows.Forms.Timer { Interval = 2600 };
            _tipTimer.Tick += (s, e) =>
            {
                _tipTimer.Stop();
                _tipTimer.Dispose();
                _tipTimer = null;
                _ph.Text = "说点什么，回车发送，Shift+回车换行";
                UpdatePh();
            };
            _tipTimer.Start();
        }

        private void SendText()
        {
            string t = _input.Text.Trim();
            if (t.Length == 0) return;
            var m = new ChatMsg { Mine = true, Kind = "text", Text = t, Time = DateTime.Now.ToString("HH:mm") };
            _input.Clear();
            UpdatePh();
            Deliver(m);
        }

        private void Deliver(ChatMsg m)
        {
            _view.Add(m);
            ChatStore.Add(_key, m);

            var peer = _peer;
            var svc = _svc;
            bool isFile = m.Kind == "file";
            if (isFile) m.StartAt = DateTime.Now;

            Task.Run(() =>
            {
                // 传文件时把进度实时塞回气泡；普通消息不需要
                Action<long> prog = null;
                if (isFile)
                {
                    prog = sent =>
                    {
                        m.Transferred = sent;
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try { BeginInvoke(new Action(() => _view.Invalidate())); } catch { }
                        }
                    };
                }

                bool ok = svc.SendTo(peer, m, prog);
                if (!ok)
                {
                    string err = svc.LastError;
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke(new Action(() =>
                            {
                                if (isFile) { m.Error = err; _view.Invalidate(); }
                                else _view.Add(new ChatMsg { Kind = "sys", Text = "没发出去：" + err, Time = "" });
                            }));
                        }
                        catch { }
                    }
                }
                else if (isFile)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke(new Action(() =>
                            {
                                m.Transferred = m.FileSize;   // 收尾：进度条走满，恢复成正常样式
                                m.Error = "";
                                _view.Invalidate();
                            }));
                        }
                        catch { }
                    }
                }
            });
        }

        public void Receive(ChatMsg m)
        {
            _view.Add(m);
            ChatStore.Add(_key, m);
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        }

        // 对方开始发文件／传文件／传失败
        public void TransferStart(ChatMsg m)
        {
            _view.Add(m);
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            _view.Invalidate();
        }

        public void TransferTick(ChatMsg m)
        {
            _view.Invalidate();
        }

        private void SendFile()
        {
            using (var d = new OpenFileDialog { Filter = "所有文件 (*.*)|*.*", Title = "选个文件发给 " + _peer.Name })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                var fi = new FileInfo(d.FileName);
                var m = new ChatMsg
                {
                    Mine = true,
                    Kind = "file",
                    FilePath = d.FileName,
                    FileSize = fi.Length,
                    Time = DateTime.Now.ToString("HH:mm")
                };
                Deliver(m);
            }
        }

        // ---------------- 语音消息（最长 60 秒） ----------------
        private void ToggleVoice()
        {
            if (_rec != null) { StopVoice(true); return; }

            try
            {
                _rec = new Recorder();
                _rec.Start();
            }
            catch (Exception ex)
            {
                _rec = null;
                MessageBox.Show(this, "打不开麦克风：" + ex.Message, "内部通讯");
                return;
            }

            _recSec = 0;
            _recTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _recTimer.Tick += (s, e) =>
            {
                _recSec++;
                _ph.Text = "录音中 " + _recSec + "″ / 60″，再点「发语音」发送";
                if (_recSec >= 60) StopVoice(true);
            };
            _recTimer.Start();

            _mic.Active = true;
            _mic.Invalidate();
            _ph.Text = "录音中 0″ / 60″，再点「发语音」发送";
            _ph.Visible = true;
        }

        private void StopVoice(bool send)
        {
            if (_rec == null) return;

            if (_recTimer != null) { _recTimer.Stop(); _recTimer.Dispose(); _recTimer = null; }

            int dur = Math.Max(1, _recSec);
            string path = null;
            try { path = _rec.Stop(_recDir); } catch { }
            try { _rec.Dispose(); } catch { }
            _rec = null;

            _mic.Active = false;
            _mic.Invalidate();
            _ph.Text = "说点什么，回车发送，Shift+回车换行";
            UpdatePh();

            if (!send || string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            var m = new ChatMsg
            {
                Mine = true,
                Kind = "voice",
                FilePath = path,
                Dur = dur,
                Time = DateTime.Now.ToString("HH:mm")
            };
            Deliver(m);
        }

        // ---------------- 播放 / 打开 ----------------
        private void StopPlay()
        {
            try { if (_out != null) { _out.Stop(); _out.Dispose(); } } catch { }
            try { if (_reader != null) _reader.Dispose(); } catch { }
            _out = null;
            _reader = null;
        }

        private void PlayVoice(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                StopPlay();
                _reader = new AudioFileReader(path);
                _out = new WaveOutEvent();
                _out.Init(_reader);
                _out.PlaybackStopped += (s, e) => { try { StopPlay(); } catch { } };
                _out.Play();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "播放失败：" + ex.Message, "内部通讯");
            }
        }

        private void OpenFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch { }
        }

        // 文件 / 语音气泡的右键菜单：另存为、打开文件、打开所在文件夹
        private ContextMenuStrip _bubbleMenu;

        private void ShowBubbleMenu(string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            // 上一个菜单不能在这里就地释放：点中菜单项的瞬间它还在执行，释放了会报“已释放对象”
            if (_bubbleMenu != null) { try { _bubbleMenu.Dispose(); } catch { } }

            var menu = new ContextMenuStrip { ShowImageMargin = false };
            _bubbleMenu = menu;

            menu.Items.Add("另存为…", null, (s, e) => SaveAs(path));
            if (File.Exists(path))
            {
                menu.Items.Add("打开文件", null, (s, e) =>
                {
                    try
                    {
                        var p = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
                        System.Diagnostics.Process.Start(p);
                    }
                    catch (Exception ex) { MessageBox.Show(this, "打不开：" + ex.Message, "内部通讯"); }
                });
                menu.Items.Add("打开所在文件夹", null, (s, e) => OpenFile(path));
            }

            menu.Show(_view, _view.PointToClient(Cursor.Position));
        }

        private void SaveAs(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                MessageBox.Show(this, "原文件已经不在了（可能被移动或删除）。", "内部通讯");
                return;
            }

            try
            {
                using (var d = new SaveFileDialog
                {
                    FileName = Path.GetFileName(path),
                    Filter = "所有文件 (*.*)|*.*",
                    Title = "另存为"
                })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    if (string.Equals(d.FileName, path, StringComparison.OrdinalIgnoreCase)) return;

                    File.Copy(path, d.FileName, true);
                    ShowTip("已另存为 " + Path.GetFileName(d.FileName));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "另存为失败：" + ex.Message, "内部通讯");
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            DoLayout();
            UpdatePh();
            _input.Focus();
        }

        // 无边框窗口的缩放：自己答 WM_NCHITTEST，让四条边和四个角都能拖
        private const int WM_NCHITTEST = 0x0084;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != WM_NCHITTEST) return;
            if ((int)m.Result != 1) return;                 // 客户区才继续判断

            long lp = m.LParam.ToInt64();
            int sx = (short)(lp & 0xFFFF);
            int sy = (short)((lp >> 16) & 0xFFFF);
            var pt = PointToClient(new Point(sx, sy));

            const int G = 6;                                 // 边框能抓的范围
            bool l = pt.X <= G, r = pt.X >= ClientSize.Width - G;
            bool t = pt.Y <= G, b = pt.Y >= ClientSize.Height - G;

            if (t && l) m.Result = (IntPtr)13;               // HTTOPLEFT
            else if (t && r) m.Result = (IntPtr)14;          // HTTOPRIGHT
            else if (b && l) m.Result = (IntPtr)16;          // HTBOTTOMLEFT
            else if (b && r) m.Result = (IntPtr)17;          // HTBOTTOMRIGHT
            else if (l) m.Result = (IntPtr)10;               // HTLEFT
            else if (r) m.Result = (IntPtr)11;               // HTRIGHT
            else if (t) m.Result = (IntPtr)12;               // HTTOP
            else if (b) m.Result = (IntPtr)15;               // HTBOTTOM
        }

        private void DoLayout()
        {
            if (_bar == null) return;
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);

            _bar.Width = ClientSize.Width - 2;
            _nameLb.Width = Math.Max(40, _bar.Width - 94);
            _close.Left = _bar.Width - 34;

            _view.Width = ClientSize.Width - 2;
            _view.Height = Math.Max(80, ClientSize.Height - 45 - 128);

            _card.Top = ClientSize.Height - 124;
            _card.Width = ClientSize.Width - 20;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            DoLayout();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            StopVoice(false);
            StopPlay();
            if (_bubbleMenu != null) { try { _bubbleMenu.Dispose(); } catch { } _bubbleMenu = null; }
            base.OnFormClosing(e);
        }
    }
}






