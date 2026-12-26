using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Media;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DesktopNotes
{
    // ============================ 窗口图标 ============================
    // 无边框窗口如果不显式给 Icon，任务栏上会退成系统那个灰方块，
    // 所以统一从自己的 exe 里取图标（csproj 里 ApplicationIcon = app.ico）
    internal static class AppIcon
    {
        private static Icon _ico;
        private static bool _tried;

        public static Icon Get()
        {
            if (_tried) return _ico;
            _tried = true;
            try { _ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (_ico == null) { try { _ico = SystemIcons.Application; } catch { } }
            return _ico;
        }

        public static void Apply(Form f)
        {
            if (f == null) return;
            try { var i = Get(); if (i != null) f.Icon = i; } catch { }
        }
    }

    // ============================ 主题 ============================
    internal static class Theme
    {
        public static readonly Color DefaultBg = Color.White;
        public static readonly Color DefaultText = Color.Black;

        public static Color Bg = DefaultBg;
        public static Color Card = Color.FromArgb(243, 243, 245);
        public static Color CardHi = Color.FromArgb(230, 230, 233);
        public static Color Line = Color.FromArgb(217, 217, 220);
        public static Color TextColor = DefaultText;
        public static Color Sub = Color.FromArgb(110, 110, 116);
        public static Color Dim = Color.FromArgb(152, 152, 157);
        public static Color RowBg = Color.FromArgb(246, 246, 247);
        public static readonly Color Accent = Color.FromArgb(74, 140, 255);

        // 首次运行没存过颜色时，静态构造就把整套浅色配色算好，不至于出现白底配深灰卡片
        static Theme()
        {
            Apply(DefaultBg, DefaultText);
        }

        public static bool IsDarkBg
        {
            get { return (Bg.R * 299 + Bg.G * 587 + Bg.B * 114) / 1000 < 128; }
        }

        public static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        // 由“界面颜色 + 文字颜色”推导整套配色
        public static void Apply(Color bg, Color text)
        {
            Bg = bg;
            Color up = IsDarkBg ? Color.White : Color.Black;
            Card = Mix(bg, up, IsDarkBg ? 0.055 : 0.05);
            CardHi = Mix(bg, up, IsDarkBg ? 0.115 : 0.10);
            Line = Mix(bg, up, IsDarkBg ? 0.17 : 0.15);
            TextColor = text;
            Sub = Mix(text, bg, 0.38);
            Dim = Mix(text, bg, 0.58);
            RowBg = IsDarkBg ? Mix(bg, Color.White, 0.035) : Mix(bg, Color.Black, 0.035);
        }

        public static void ResetDefault()
        {
            Apply(DefaultBg, DefaultText);
        }

        public static Font F(float px, FontStyle style)
        {
            return new Font("微软雅黑", px, style, GraphicsUnit.Pixel);
        }

        public static Font FR(float px)
        {
            return F(px, FontStyle.Regular);
        }
    }

    // ============================ 开机启动 ============================
    internal static class Startup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "DesktopNotes";

        public static bool IsOn()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(AppName) != null;
            }
            catch { return false; }
        }

        public static bool Set(bool on)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return false;
                    if (on)
                    {
                        string exe = Application.ExecutablePath;
                        k.SetValue(AppName, "\"" + exe + "\"");
                    }
                    else
                    {
                        if (k.GetValue(AppName) != null) k.DeleteValue(AppName, false);
                    }
                }
                return true;
            }
            catch { return false; }
        }
    }

    // ============================ 绘图工具 ============================
    internal static class Gfx
    {
        public static GraphicsPath Round(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            if (radius <= 0)
            {
                path.AddRectangle(r);
                return path;
            }
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static void FillRound(Graphics g, Color c, Rectangle r, int radius)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Round(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        public static void StrokeRound(Graphics g, Color c, Rectangle r, int radius, float w)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Round(r, radius))
            using (var pen = new Pen(c, w))
                g.DrawPath(pen, p);
        }

        public static Bitmap Circle(Image src, int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (var path = new GraphicsPath())
                {
                    path.AddEllipse(0, 0, size - 1, size - 1);
                    g.SetClip(path);
                    int side = Math.Min(src.Width, src.Height);
                    int sx = (src.Width - side) / 2;
                    int sy = (src.Height - side) / 2;
                    g.DrawImage(src, new Rectangle(0, 0, size, size), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
                }
            }
            return bmp;
        }
    }

    // ============================ 文字精确居中 ============================
    // 按钮里的字要真正落在正中：先量出文字实际像素范围（不是字体行高），再按像素居中
    internal static class TextFit
    {
        private static readonly Dictionary<string, Rectangle> _ink = new Dictionary<string, Rectangle>();

        private static Rectangle Ink(string text, Font font)
        {
            string key = font.Name + "|" + font.Size.ToString("0.###") + "|" + (int)font.Style + "|" + text;
            Rectangle r;
            if (_ink.TryGetValue(key, out r)) return r;

            var sz = TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int w = Math.Max(4, sz.Width + 8);
            int h = Math.Max(4, sz.Height + 8);
            int left = 0, top = 0, right = 0, bottom = 0;
            using (var bmp = new Bitmap(w, h))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    TextRenderer.DrawText(g, text, font, new Point(4, 4), Color.Black,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        var c = bmp.GetPixel(x, y);
                        if (c.R < 200 || c.G < 200 || c.B < 200)
                        {
                            if (left == 0 && top == 0) { left = x; top = y; }
                            if (x < left || left == 0) left = x;
                            if (x > right) right = x;
                            if (y > bottom) bottom = y;
                        }
                    }
                }
            }
            if (right <= left || bottom <= top) r = new Rectangle(0, 0, sz.Width, sz.Height);
            else r = new Rectangle(left - 4, top - 4, right - left + 1, bottom - top + 1);
            _ink[key] = r;
            return r;
        }

        // 把文字的墨迹矩形摆到 bounds 的正中（ink.X/Y 是墨迹相对绘制原点的偏移，必须扣掉）
        // 垂直方向统一用一个满格的汉字「国」做基准，保证所有按钮里的字共享同一条基线，不会这个偏上那个偏下
        public static void Draw(Graphics g, string text, Font font, Color color, Rectangle bounds)
        {
            if (string.IsNullOrEmpty(text)) return;
            var ink = Ink(text, font);
            var refInk = Ink("国", font);
            int x = bounds.X + (bounds.Width - ink.Width) / 2 - ink.X;
            int y = bounds.Y + (bounds.Height - refInk.Height) / 2 - refInk.Y;
            TextRenderer.DrawText(g, text, font, new Point(x, y), color,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        // 左对齐版本：垂直居中，水平从 bounds 左边界起
        public static void DrawLeft(Graphics g, string text, Font font, Color color, Rectangle bounds)
        {
            if (string.IsNullOrEmpty(text)) return;
            var ink = Ink(text, font);
            var refInk = Ink("国", font);
            int x = bounds.X - ink.X;
            int y = bounds.Y + (bounds.Height - refInk.Height) / 2 - refInk.Y;
            TextRenderer.DrawText(g, text, font, new Point(x, y), color,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    // ============================ 数据模型 ============================
    public class TaskItem
    {
        public string Text { get; set; }
        public bool Done { get; set; }
        public string Time { get; set; }
        public string Date { get; set; }
        // 优先级：0=普通 1=中 2=高
        public int Pri { get; set; }
    }

    public class AlarmItem
    {
        public int Hour { get; set; }
        public int Min { get; set; }
        public bool Daily { get; set; }
        public string Text { get; set; }
        public string Date { get; set; }
        // 每周重复：1=周一 … 7=周日，为空表示不是每周闹钟
        public List<int> Weekdays { get; set; }
        // 每月几号重复：0 表示不按月
        public int MonthDay { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public class QuickApp
    {
        // Path 保存的是「程序本身」的路径：拖进来的是 .lnk，就把里面指向的真实程序取出来存这里，
        // 这样桌面上的快捷方式删掉了，框里的东西照样能打开
        public string Path { get; set; }
        public string Name { get; set; }
        // 由 .lnk 解析出来的真实目标、启动参数、起始位置
        public string Target { get; set; }
        public string Args { get; set; }
        public string WorkDir { get; set; }
    }

    public class HistoryItem
    {
        public string Text { get; set; }
        public string Created { get; set; }
        public string DoneAt { get; set; }
        public string Reminder { get; set; }
    }

    public class AppConfig
    {
        public string City { get; set; } = "北京";
        public double Lat { get; set; } = 39.9075;
        public double Lon { get; set; } = 116.39723;
        public int X { get; set; }
        public int Y { get; set; }
        public bool HasPos { get; set; }
        public bool Topmost { get; set; } = true;
        public int Width { get; set; } = 400;
        public int Height { get; set; } = 620;
        public string BgColor { get; set; } = "";
        public string TextColor { get; set; } = "";
        // 计时器时长（秒），右键计时器可改，默认 10 分钟
        public int FocusSec { get; set; } = 600;
        // 桌面贴纸
        public bool Sticker { get; set; }
        public bool StickerHasPos { get; set; }
        public int StickerX { get; set; }
        public int StickerY { get; set; }
        // 桌面宠物
        public bool Pet { get; set; }
        public bool PetHasPos { get; set; }
        public int PetX { get; set; }
        public int PetY { get; set; }
        // 宠物自己是否总在前端（右键菜单可切）
        public bool PetTop { get; set; } = true;
        // 宠物键盘音效
        public bool PetSound { get; set; } = true;
        // 宠物敲键弹的曲子：0 生日快乐 / 1 我是一个粉刷匠 / 2 小星星
        public int PetMelody { get; set; }
        // 局域网互传：自己的昵称
        public string LanNick { get; set; } = "";
    }

    // ============================ 一句话识别时间 ============================
    // 「每周三 9 点早会」「每月15号 10:00 交房租」「每天 8:00 喝水」「明天 8 点交表」
    internal class QuickRemind
    {
        public string Text = "";
        public int Hour;
        public int Min;
        public int Period;   // 0=每天 1=每周 2=每月 3=指定日期
        public int Weekday;  // 1=周一 … 7=周日
        public int MonthDay;
        public string Date;
        // 句子里有没有明说几点；没说就用待办那一行的时间输入框兜底
        public bool HasTime;

        public AlarmItem ToAlarm(string text)
        {
            var a = new AlarmItem { Hour = Hour, Min = Min, Text = text, Enabled = true };
            if (Period == 3) a.Date = Date;
            else if (Period == 2) a.MonthDay = MonthDay;
            else if (Period == 1) a.Weekdays = new List<int> { Weekday };
            else a.Daily = true;
            return a;
        }
    }

    internal static class QuickText
    {
        private static readonly Regex ReTimeColon = new Regex(@"(\d{1,2})\s*[:：]\s*(\d{2})", RegexOptions.Compiled);
        private static readonly Regex ReTimeCn = new Regex(@"(\d{1,2})\s*[点时](?:\s*(\d{1,2})\s*分?|半)?", RegexOptions.Compiled);
        private static readonly Regex ReWeek = new Regex(@"(?:每\s*)?(?:周|星期|礼拜)\s*([一二三四五六日天1-7])", RegexOptions.Compiled);
        private static readonly Regex ReMonthDay = new Regex(@"(?:每\s*个?\s*月|每月)\s*(\d{1,2})\s*[号日]", RegexOptions.Compiled);
        private static readonly Regex ReDate = new Regex(@"(\d{1,2})\s*月\s*(\d{1,2})\s*[号日]", RegexOptions.Compiled);
        private static readonly Regex ReDayWord = new Regex(@"(今天|今日|明天|明日|后天)", RegexOptions.Compiled);
        private static readonly Regex ReEveryDay = new Regex(@"(每天|每日|天天)", RegexOptions.Compiled);

        public static QuickRemind TryParse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string text = raw;
            var q = new QuickRemind();
            var strip = new List<string>();

            // 1) 先认重复方式
            Match m = ReEveryDay.Match(text);
            if (m.Success) { q.Period = 0; strip.Add(m.Value); }
            else if ((m = ReWeek.Match(text)).Success && DayNumber(m.Groups[1].Value) > 0)
            {
                q.Period = 1;
                q.Weekday = DayNumber(m.Groups[1].Value);
                strip.Add(m.Value);
            }
            else if ((m = ReMonthDay.Match(text)).Success)
            {
                int dd;
                if (int.TryParse(m.Groups[1].Value, out dd) && dd >= 1 && dd <= 31)
                {
                    q.Period = 2;
                    q.MonthDay = dd;
                    strip.Add(m.Value);
                }
            }
            else if ((m = ReDayWord.Match(text)).Success)
            {
                int add = m.Value == "后天" ? 2 : (m.Value.StartsWith("明") ? 1 : 0);
                q.Period = 3;
                q.Date = DateTime.Now.Date.AddDays(add).ToString("yyyy-MM-dd");
                strip.Add(m.Value);
            }
            else if ((m = ReDate.Match(text)).Success)
            {
                int mo, dd;
                if (int.TryParse(m.Groups[1].Value, out mo) && int.TryParse(m.Groups[2].Value, out dd))
                {
                    try
                    {
                        var d0 = new DateTime(DateTime.Now.Year, mo, dd);
                        if (d0.Date < DateTime.Now.Date) d0 = d0.AddYears(1);
                        q.Period = 3;
                        q.Date = d0.ToString("yyyy-MM-dd");
                        strip.Add(m.Value);
                    }
                    catch { }
                }
            }
            if (strip.Count == 0) return null;   // 没有重复词就不瞎猜

            // 2) 再认时间
            bool hasTime = false;
            m = ReTimeColon.Match(text);
            if (m.Success)
            {
                int h, mi;
                if (int.TryParse(m.Groups[1].Value, out h) && int.TryParse(m.Groups[2].Value, out mi)
                    && h >= 0 && h <= 23 && mi >= 0 && mi <= 59)
                {
                    q.Hour = h;
                    q.Min = mi;
                    hasTime = true;
                    strip.Add(m.Value);
                }
            }
            if (!hasTime)
            {
                m = ReTimeCn.Match(text);
                if (m.Success)
                {
                    int h, mi = 0;
                    if (int.TryParse(m.Groups[1].Value, out h) && h >= 0 && h <= 23)
                    {
                        if (m.Value.Contains("半")) mi = 30;
                        else if (m.Groups[2].Success) int.TryParse(m.Groups[2].Value, out mi);
                        if (mi >= 0 && mi <= 59)
                        {
                            q.Hour = h;
                            q.Min = mi;
                            hasTime = true;
                            strip.Add(m.Value);
                        }
                    }
                }
            }
            // 没写几点也算数：只要有「每月10号」「每周三」这种重复说法，就先记下来
            q.HasTime = hasTime;
            if (!hasTime) { q.Hour = 0; q.Min = 0; }

            // 3) 剩下的就是事儿
            foreach (var s in strip) text = text.Replace(s, " ");
            text = Regex.Replace(text, @"\s+", " ");
            text = Regex.Replace(text, @"^[\s,，。、:：;；\-—]+|[\s,，。、:：;；\-—]+$", "");
            q.Text = text;
            return q;
        }

        private static int DayNumber(string s)
        {
            switch (s)
            {
                case "一": return 1;
                case "二": return 2;
                case "三": return 3;
                case "四": return 4;
                case "五": return 5;
                case "六": return 6;
                case "日":
                case "天": return 7;
            }
            int n;
            return int.TryParse(s, out n) && n >= 1 && n <= 7 ? n : 0;
        }
    }

    // ============================ 头像按钮 ============================
    internal class AvatarControl : Control
    {
        private Image _avatar;
        private bool _hover;

        // 头像图自带透明留白时，圆圈里会露出一圈白边；这里量出实在画面的范围，
        // 画的时候只取这块并放大铺满圆圈（纯色照片量出来就是整张，等于没裁）
        private Image _srcOwner;
        private RectangleF _srcRect;

        public event EventHandler AvatarClicked;

        public AvatarControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Image Avatar
        {
            get { return _avatar; }
            set { _avatar = value; Invalidate(); }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (AvatarClicked != null) AvatarClicked(this, EventArgs.Empty);
        }

        private RectangleF SourceRect()
        {
            if (_avatar == null) return RectangleF.Empty;
            if (ReferenceEquals(_srcOwner, _avatar)) return _srcRect;
            _srcOwner = _avatar;
            _srcRect = new RectangleF(0, 0, _avatar.Width, _avatar.Height);

            var bmp = _avatar as Bitmap;
            if (bmp == null) return _srcRect;

            int step = Math.Max(1, Math.Max(bmp.Width, bmp.Height) / 160);
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = 0; y < bmp.Height; y += step)
            {
                for (int x = 0; x < bmp.Width; x += step)
                {
                    if (bmp.GetPixel(x, y).A < 24) continue;      // 透明留白不算画面
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return _srcRect;

            float w = maxX - minX + step, h = maxY - minY + step;
            if (w > bmp.Width * 0.995f && h > bmp.Height * 0.995f) return _srcRect;

            float cx = minX + w / 2f, cy = minY + h / 2f;
            float side = (Math.Max(w, h) / Math.Min(w, h) < 1.15f) ? Math.Min(w, h) : Math.Max(w, h);
            side = (float)Math.Round(side);
            float x0 = (float)Math.Round(cx - side / 2f), y0 = (float)Math.Round(cy - side / 2f);
            if (x0 < 0) x0 = 0;
            if (y0 < 0) y0 = 0;
            if (x0 + side > bmp.Width) side = bmp.Width - x0;
            if (y0 + side > bmp.Height) side = bmp.Height - y0;
            _srcRect = new RectangleF(x0, y0, side, side);
            return _srcRect;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            int s = Math.Min(Width, Height);
            var r = new Rectangle((Width - s) / 2, (Height - s) / 2, s - 1, s - 1);
            // 图片铺在底层、按实在画面放大铺满圆圈，边上不会露出白缝；外圈细边最后画在上面
            var fill = new Rectangle(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2);
            using (var clip = Gfx.Round(r, s / 2))
            {
                var old = g.Save();
                g.SetClip(clip);
                if (_avatar != null)
                {
                    // 按“铺满”缩放：画面较窄的那一边也顶到圆边，圆圈里不留白
                    var src = SourceRect();
                    float scale = Math.Max((float)r.Width / src.Width, (float)r.Height / src.Height);
                    float dw = src.Width * scale, dh = src.Height * scale;
                    var dest = new RectangleF(r.X + (r.Width - dw) / 2f, r.Y + (r.Height - dh) / 2f, dw, dh);
                    g.DrawImage(_avatar,
                        new Rectangle((int)Math.Round(dest.X), (int)Math.Round(dest.Y), (int)Math.Round(dest.Width), (int)Math.Round(dest.Height)),
                        new Rectangle((int)Math.Round(src.X), (int)Math.Round(src.Y), (int)Math.Round(src.Width), (int)Math.Round(src.Height)),
                        GraphicsUnit.Pixel);
                }
                else
                {
                    using (var b = new SolidBrush(Theme.CardHi)) g.FillEllipse(b, fill);
                }
                g.Restore(old);
            }
            using (var pen = new Pen(_hover ? Theme.Accent : Theme.Line, _hover ? 2f : 1f))
                g.DrawEllipse(pen, r);
        }
    }

    // ============================ 图标按钮 ============================
    internal class GlyphButton : Control
    {
        public string Glyph = "×";
        public Color GlyphColor = Theme.Sub;
        public Color GlyphHover = Theme.TextColor;
        public float GlyphSize = 15f;
        private bool _hover, _down;

        public GlyphButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hover)
            {
                using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 6))
                using (var b = new SolidBrush(_down ? Theme.Line : Theme.CardHi))
                    g.FillPath(b, p);
            }
            using (var f = Theme.F(GlyphSize, FontStyle.Regular))
            using (var b = new SolidBrush(_hover ? GlyphHover : GlyphColor))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(Glyph, f, b, new RectangleF(0, 0, Width, Height), sf);
        }
    }

    // ============================ 实心按钮 ============================
    internal class FlatButton : Control
    {
        public Color FillColor = Theme.Accent;
        public Color TextColor = Color.White;
        public float TextSize = 15f;
        private bool _hover, _down;

        public FlatButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = FillColor;
            if (_hover) fill = ControlPaint.Light(FillColor, 0.12f);
            if (_down) fill = ControlPaint.Dark(FillColor, 0.08f);
            Gfx.FillRound(g, fill, new Rectangle(0, 0, Width - 1, Height - 1), 10);
            using (var f = Theme.F(TextSize, FontStyle.Regular))
                TextFit.Draw(g, Text, f, TextColor, new Rectangle(0, 0, Width, Height));
        }
    }

    // ============================ 文字按钮 ============================
    internal class TextButton : Control
    {
        public Color TextColor = Theme.Sub;
        public Color TextHover = Theme.TextColor;
        public float TextSize = 13f;
        private bool _hover;

        public TextButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var f = Theme.F(TextSize, FontStyle.Regular))
            using (var b = new SolidBrush(_hover ? TextHover : TextColor))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(Text, f, b, new RectangleF(0, 0, Width, Height), sf);
        }
    }

    // ============================ 开关小胶囊 ============================
    internal class ToggleChip : Control
    {
        public bool Checked;
        public string Caption = "每天";
        private bool _hover;

        public ToggleChip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e)
        {
            Checked = !Checked;
            Invalidate();
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (Checked)
                Gfx.FillRound(g, Color.FromArgb(48, 62, 92), r, 10);
            else
                Gfx.FillRound(g, Theme.Card, r, 10);

            Gfx.StrokeRound(g, Checked ? Theme.Accent : (_hover ? Theme.CardHi : Theme.Line), r, 10, 1f);

            var dot = new Rectangle(11, Height / 2 - 5, 10, 10);
            using (var b = new SolidBrush(Checked ? Theme.Accent : Theme.Dim))
                g.FillEllipse(b, dot);

            using (var f = Theme.F(13f, FontStyle.Regular))
                TextFit.Draw(g, Caption, f, Checked ? Theme.TextColor : Theme.Sub, new Rectangle(28, 0, Math.Max(8, Width - 30), Height));
        }
    }

    // ============================ 三选一模式条 ============================
    internal class SegBar : Control
    {
        public string[] Items = new string[0];
        public int SelectedIndex;
        public event EventHandler Changed;
        private int _hover = -1;

        public SegBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        private Rectangle SegRect(int i)
        {
            int n = Math.Max(1, Items.Length);
            float w = (Width - 2f) / n;
            return new Rectangle((int)Math.Round(1 + w * i), 1, (int)Math.Round(w) - 1, Height - 2);
        }

        private int Hit(Point p)
        {
            for (int i = 0; i < Items.Length; i++) if (SegRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != _hover) { _hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            int h = Hit(PointToClient(Cursor.Position));
            if (h >= 0 && h != SelectedIndex)
            {
                SelectedIndex = h;
                Invalidate();
                if (Changed != null) Changed(this, EventArgs.Empty);
            }
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var all = new Rectangle(0, 0, Width - 1, Height - 1);
            Gfx.FillRound(g, Theme.Card, all, 10);
            Gfx.StrokeRound(g, Theme.Line, all, 10, 1f);

            for (int i = 0; i < Items.Length; i++)
            {
                var r = SegRect(i);
                bool sel = i == SelectedIndex;
                if (sel) Gfx.FillRound(g, Color.FromArgb(48, 62, 92), r, 8);
                else if (i == _hover) Gfx.FillRound(g, Theme.CardHi, r, 8);
                using (var f = Theme.F(12.5f, FontStyle.Regular))
                    TextFit.Draw(g, Items[i], f, sel ? Theme.Accent : Theme.Sub, r);
            }
        }
    }

    // ============================ 星期小方块 ============================
    internal class DayToggle : Control
    {
        public bool On;
        public string Caption = "一";

        public DayToggle()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Height = 26;
        }

        protected override void OnClick(EventArgs e)
        {
            On = !On;
            Invalidate();
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Gfx.FillRound(g, On ? Color.FromArgb(48, 62, 92) : Theme.CardHi, r, 7);
            Gfx.StrokeRound(g, On ? Theme.Accent : Theme.Line, r, 7, 1f);
            using (var f = Theme.F(12.5f, FontStyle.Regular))
                TextFit.Draw(g, Caption, f, On ? Theme.Accent : Theme.Sub, r);
        }
    }

    // ============================ 顶部页签 ============================
    internal class TabStrip : Control
    {
        public string[] Items = { "待办" };
        public int SelectedIndex;
        public event EventHandler SelectionChanged;

        private int _hover = -1;
        private Rectangle[] _rects = new Rectangle[0];
        private float _fsPx = 15f;   // 窄窗口下字体和间距会自适应缩小，别让最后一个页签被切掉

        public TabStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        private void MeasureTabs()
        {
            int n = Items.Length;
            if (n == 0) { _rects = new Rectangle[0]; return; }
            var rects = new Rectangle[n];
            var ws = new int[n];

            // 先按原来的字号 + 16 间距试；放不下就压间距，再放不下才缩字号（最小 11px）
            float fs = 15f;
            int gap = 16;
            for (int round = 0; round < 5; round++)
            {
                using (var f = Theme.F(fs, FontStyle.Regular))
                    for (int i = 0; i < n; i++) ws[i] = TextRenderer.MeasureText(Items[i], f).Width + 4;
                int sum = 0;
                for (int i = 0; i < n; i++) sum += ws[i];
                int spare = Width - 8 - sum;
                int needGap = n > 1 ? 16 : 0;
                if (spare >= needGap * (n - 1)) { gap = needGap; break; }
                if (spare >= 2 * (n - 1)) { gap = Math.Max(2, spare / (n - 1)); break; }
                gap = 2;
                if (fs <= 11f) break;
                fs = Math.Max(11f, fs - 1.5f);
            }
            _fsPx = fs;

            int x = 4;
            for (int i = 0; i < n; i++)
            {
                rects[i] = new Rectangle(x, 0, ws[i], Height);
                x += ws[i] + gap;
            }
            _rects = rects;
        }

        private int Hit(Point p)
        {
            for (int i = 0; i < _rects.Length; i++)
                if (_rects[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = Hit(e.Location);
            if (i != _hover) { _hover = i; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            int i = Hit(PointToClient(Cursor.Position));
            if (i >= 0 && i != SelectedIndex)
            {
                SelectedIndex = i;
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            }
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            MeasureTabs();
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var f = Theme.F(_fsPx, FontStyle.Regular))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                for (int i = 0; i < Items.Length; i++)
                {
                    bool active = i == SelectedIndex;
                    Color c = active ? Theme.TextColor : Theme.Sub;
                    using (var b = new SolidBrush(c))
                        g.DrawString(Items[i], f, b, _rects[i], sf);

                    if (active)
                    {
                        var bar = new Rectangle(_rects[i].X + 2, Height - 4, _rects[i].Width - 4, 3);
                        Gfx.FillRound(g, Theme.Accent, bar, 2);
                    }
                }
            }
        }
    }

    // ============================ 天气卡片 ============================
    internal class WeatherCard : Control
    {
        public string City = "北京";
        public string TempText = "--°";
        public string Icon = "☁";
        public string Desc = "加载中";
        public string Detail = "";
        public string Updated = "";

        public event EventHandler CardClicked;

        public WeatherCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        public void Update_Data(string city, string icon, string temp, string desc, string detail, string updated)
        {
            City = city; Icon = icon; TempText = temp; Desc = desc; Detail = detail; Updated = updated;
            Invalidate();
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (CardClicked != null) CardClicked(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Gfx.FillRound(g, Theme.Card, r, 12);

            using (var f = Theme.F(13f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Sub))
                g.DrawString(City, f, b, 16, 12);

            using (var f = Theme.F(12f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Dim))
            using (var sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(Updated, f, b, new RectangleF(0, 13, Width - 16, 18), sf);

            using (var f = new Font("Segoe UI Emoji", 20f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(Theme.TextColor))
                g.DrawString(Icon, f, b, 14, 34);

            using (var f = Theme.F(32f, FontStyle.Bold))
            using (var b = new SolidBrush(Theme.TextColor))
                g.DrawString(TempText, f, b, 52, 30);

            using (var f = Theme.F(12.5f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Sub))
            {
                var text = string.IsNullOrEmpty(Detail) ? Desc : Desc + "   " + Detail;
                var rr = new RectangleF(16, 68, Width - 32, 20);
                using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(text, f, b, rr, sf);
            }
        }
    }

    // ============================ 圆角输入框 ============================
    internal class RoundInput : Panel
    {
        public RoundInput()
        {
            DoubleBuffered = true;
            BackColor = Theme.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(e.Graphics, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 10);
        }
    }

    // 不可见的焦点接收器：点空白处时把焦点从输入框抢走，让占位提示重新出现
    internal class FocusSink : Panel
    {
        public FocusSink()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = false;
            Size = new Size(1, 1);
            Location = new Point(-100, -100);
            BackColor = Theme.Bg;
        }
    }

    // ============================ 下拉菜单配色 ============================
    internal class MenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
        public override Color MenuBorder { get { return Theme.Line; } }
        public override Color MenuItemBorder { get { return Theme.CardHi; } }
        public override Color MenuItemSelected { get { return Theme.CardHi; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.CardHi; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.CardHi; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
        public override Color SeparatorDark { get { return Theme.Line; } }
        public override Color SeparatorLight { get { return Theme.Card; } }
    }

    // ============================ 下拉菜单选择 ============================
    internal class MenuSelect : Control
    {
        public string Placeholder = "选择";
        public string[] Items = new string[0];
        public int SelectedIndex = -1;
        public event EventHandler Changed;

        private bool _hover;
        private ContextMenuStrip _menu;

        public MenuSelect()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Height = 26;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _menu != null) { try { _menu.Dispose(); } catch { } _menu = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Items == null || Items.Length == 0) return;

            if (_menu == null)
            {
                _menu = new ContextMenuStrip
                {
                    ShowImageMargin = false,
                    ShowCheckMargin = false,
                    Padding = new Padding(4, 4, 4, 4),
                    Renderer = new ToolStripProfessionalRenderer(new MenuColorTable())
                };
            }
            _menu.BackColor = Theme.Card;
            _menu.ForeColor = Theme.TextColor;
            _menu.Font = Theme.F(12.5f, FontStyle.Regular);
            _menu.Items.Clear();

            for (int i = 0; i < Items.Length; i++)
            {
                int idx = i;
                var it = new ToolStripMenuItem(Items[i])
                {
                    ForeColor = Theme.TextColor,
                    BackColor = Theme.Card,
                    Padding = new Padding(6, 5, 6, 5)
                };
                if (i == SelectedIndex) it.Font = Theme.F(12.5f, FontStyle.Bold);
                it.Click += (s2, e2) =>
                {
                    SelectedIndex = idx;
                    Invalidate();
                    if (Changed != null) Changed(this, EventArgs.Empty);
                };
                _menu.Items.Add(it);
            }
            _menu.Show(this, new Point(-2, Height + 2));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Gfx.FillRound(g, _hover ? Theme.CardHi : Theme.Card, r, 8);
            Gfx.StrokeRound(g, Theme.Line, r, 8, 1f);

            bool has = SelectedIndex >= 0 && SelectedIndex < Items.Length;
            string t = has ? Items[SelectedIndex] : Placeholder;

            using (var f = Theme.F(12.5f, FontStyle.Regular))
                TextFit.DrawLeft(g, t, f, has ? Theme.TextColor : Theme.Dim, new Rectangle(9, 0, Math.Max(8, Width - 26), Height));

            using (var f = Theme.F(9f, FontStyle.Regular))
                TextFit.Draw(g, "▼", f, Theme.Sub, new Rectangle(Width - 20, 0, 14, Height));
        }
    }

    // ============================ 时间输入（冒号固定，只填时和分） ============================
    internal class TimeInput : Panel
    {
        private readonly TextBox _hh;
        private readonly TextBox _mm;
        private readonly Label _sep;

        public TimeInput()
        {
            DoubleBuffered = true;
            BackColor = Theme.Bg;

            _hh = MakeBox();
            _mm = MakeBox();
            _sep = new Label
            {
                Text = ":",
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Theme.TextColor,
                BackColor = Theme.Card,
                Font = Theme.F(12.5f, FontStyle.Regular)
            };
            Controls.Add(_hh);
            Controls.Add(_sep);
            Controls.Add(_mm);

            _hh.TextChanged += (s, e) =>
            {
                Clean(_hh);
                if (_hh.Text.Length >= 2) { _mm.Focus(); _mm.SelectAll(); }
            };
            _mm.TextChanged += (s, e) => Clean(_mm);
            _hh.Leave += (s, e) => PadBox(_hh);
            _mm.Leave += (s, e) => PadBox(_mm);
            Click += (s, e) => { _hh.Focus(); _hh.SelectAll(); };
        }

        private TextBox MakeBox()
        {
            var t = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(12.5f, FontStyle.Regular),
                TextAlign = HorizontalAlignment.Center,
                MaxLength = 2
            };
            t.KeyPress += (s, e) =>
            {
                if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true;
            };
            t.Enter += (s, e) => t.SelectAll();
            t.MouseDown += (s, e) => t.SelectAll();
            return t;
        }

        private static void Clean(TextBox t)
        {
            string s = t.Text;
            if (s.Length == 0) return;
            var sb = new StringBuilder();
            foreach (char c in s) if (char.IsDigit(c)) sb.Append(c);
            string d = sb.ToString();
            if (d != s)
            {
                int pos = t.SelectionStart;
                t.Text = d;
                t.SelectionStart = Math.Min(pos, t.Text.Length);
            }
        }

        private static void PadBox(TextBox t)
        {
            int v;
            if (int.TryParse(t.Text, out v)) t.Text = v.ToString("00");
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_hh == null || _mm == null || _sep == null) return;
            int pad = 6;
            int boxW = Math.Max(14, (Width - pad * 2 - 10) / 2);
            int boxH = Math.Min(20, Math.Max(16, Height - 4));
            int y = Math.Max(0, (Height - boxH) / 2);
            _hh.Bounds = new Rectangle(pad, y, boxW, boxH);
            _sep.Bounds = new Rectangle(pad + boxW, y, 10, boxH);
            _mm.Bounds = new Rectangle(pad + boxW + 10, y, boxW, boxH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(e.Graphics, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 8);
        }

        public void SetTime(int h, int m)
        {
            _hh.Text = (h < 0 ? 0 : h).ToString("00");
            _mm.Text = (m < 0 ? 0 : m).ToString("00");
        }

        public bool TryGet(out int h, out int m)
        {
            h = 0; m = 0;
            if (!int.TryParse(_hh.Text, out h)) return false;
            if (!int.TryParse(_mm.Text, out m)) return false;
            return h >= 0 && h <= 23 && m >= 0 && m <= 59;
        }

        public void SetTextColor(Color c)
        {
            _hh.ForeColor = c; _mm.ForeColor = c; _sep.ForeColor = c;
        }
    }

    // ============================ 计算器显示屏 ============================
    internal class CalcDisplay : Control
    {
        public string Expr = "";
        public bool IsError;

        public CalcDisplay()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        public void Update_Data(string expr, bool isError)
        {
            Expr = expr; IsError = isError; Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(g, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 12);

            var text = string.IsNullOrEmpty(Expr) ? "0" : Expr;
            using (var f = Theme.F(28f, FontStyle.Regular))
            using (var b = new SolidBrush(IsError ? Color.FromArgb(255, 110, 110) : Theme.TextColor))
            using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(text, f, b, new RectangleF(16, 0, Width - 32, Height), sf);
        }
    }

    // ============================ 待办行 ============================
    internal class TaskRow : Control
    {
        public TaskItem Item;
        public string Reminder = "";
        public bool ReminderOn = true;
        public event EventHandler Toggled;
        public event EventHandler Deleted;
        public event EventHandler EditRequested;

        private bool _hover;
        private Rectangle _rCheck = new Rectangle(6, 10, 18, 18);
        private Rectangle _rDel = new Rectangle(0, 8, 22, 22);

        // 拖动排序：正在被拖动时高亮；拖完那一次抬手不算“点击”
        public bool Dragging;
        public bool SuppressClick;

        public bool HitDelete(Point p) { return _rDel.Contains(p); }

        public TaskRow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Height = 38;
            Cursor = Cursors.Hand;
        }

        protected override void OnResize(EventArgs e)
        {
            _rDel = new Rectangle(Width - 30, 8, 22, 22);
            base.OnResize(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            if (SuppressClick) { SuppressClick = false; return; }
            var p = PointToClient(Cursor.Position);
            if (_rDel.Contains(p))
            {
                if (Deleted != null) Deleted(this, EventArgs.Empty);
                return;
            }
            if (_rCheck.Contains(p) || p.X < 32)
            {
                if (Toggled != null) Toggled(this, EventArgs.Empty);
                return;
            }
            // 点文字 / 日期 / 提醒区域：没完成的才允许改
            if (Item != null && !Item.Done && EditRequested != null)
            {
                EditRequested(this, EventArgs.Empty);
                return;
            }
            base.OnClick(e);
        }

        private bool HasDate
        {
            get { return Item != null && !string.IsNullOrEmpty(Item.Date) && Item.Date.Length >= 10; }
        }

        // 优先级颜色：0 普通不画、1 中=橙、2 高=红
        public static Color PriColorOf(int p)
        {
            if (p == 2) return Color.FromArgb(214, 78, 66);
            if (p == 1) return Color.FromArgb(230, 150, 40);
            return Color.Empty;
        }

        public static string PriNameOf(int p)
        {
            if (p == 2) return "高";
            if (p == 1) return "中";
            return "普通";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Dragging)
            {
                Gfx.FillRound(g, Theme.CardHi, new Rectangle(0, 0, Width - 1, Height - 1), 8);
                Gfx.StrokeRound(g, Theme.Accent, new Rectangle(0, 0, Width - 2, Height - 2), 8, 1.2f);
            }
            else if (_hover)
                Gfx.FillRound(g, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 8);

            bool done = Item != null && Item.Done;

            // 优先级：行首一根彩色小竖条，中=橙、高=红，普通不显示
            var pc = PriColorOf(Item == null ? 0 : Item.Pri);
            if (pc != Color.Empty && !done)
                Gfx.FillRound(g, pc, new Rectangle(2, 12, 3, Height - 24), 2);

            var chk = new Rectangle(_rCheck.X, _rCheck.Y, _rCheck.Width - 1, _rCheck.Height - 1);
            if (done)
            {
                Gfx.FillRound(g, Theme.Accent, chk, 4);
                using (var pen = new Pen(Color.White, 2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLines(pen, new PointF[]
                    {
                        new PointF(chk.X + 4, chk.Y + 9),
                        new PointF(chk.X + 7.5f, chk.Y + 12.5f),
                        new PointF(chk.X + 14, chk.Y + 5.5f)
                    });
                }
            }
            else
            {
                Gfx.StrokeRound(g, _hover ? Theme.Sub : Theme.Dim, chk, 4, 1.4f);
            }

            // 右侧信息区：从最右边往里排「待办日期 → 提醒时间」，剩下的留给待办内容
            int right = Width - 34;
            if (!string.IsNullOrEmpty(Reminder))
            {
                using (var f = Theme.F(11.5f, FontStyle.Regular))
                using (var b = new SolidBrush(done ? Theme.Dim : (ReminderOn ? Theme.Accent : Theme.Dim)))
                {
                    float w = g.MeasureString(Reminder, f).Width;
                    int iw = (int)Math.Ceiling(w) + 2;
                    if (iw > right - 70) iw = Math.Max(0, right - 70);
                    using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(Reminder, f, b, new RectangleF(right - iw, 0, iw, Height), sf);
                    right -= iw + 10;
                }
            }

            if (HasDate)
            {
                string d = Item.Date.Substring(5, 5).Replace("-", "/");

                // 倒数日单独占一列：固定列宽、左对齐、垂直居中，各行文字起点一致
                const int cdW = 76;
                int cdX = right - cdW;
                string cd = "";
                Color cc = Theme.Sub;
                DateTime dt;
                if (!done && DateTime.TryParse(Item.Date, out dt))
                {
                    int days = (dt.Date - DateTime.Today).Days;
                    cd = days == 0 ? "今天" : (days > 0 ? "还剩 " + days + " 天" : "逾期 " + (-days) + " 天");
                    cc = days <= 0 ? Color.FromArgb(214, 78, 66) : Theme.Sub;
                }
                if (cd.Length > 0)
                {
                    using (var f2 = Theme.F(11.5f, FontStyle.Regular))
                    using (var b2 = new SolidBrush(cc))
                    using (var sf2 = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(cd, f2, b2, new RectangleF(cdX, 0, cdW, Height), sf2);
                }

                using (var f = Theme.F(12f, FontStyle.Regular))
                using (var b = new SolidBrush(done ? Theme.Dim : Theme.Accent))
                using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(d, f, b, new RectangleF(cdX - 52, 0, 46, Height), sf);
                right = cdX - 60;
            }
            int textRight = Math.Max(70, right);

            var text = Item == null ? "" : Item.Text;
            using (var f = Theme.F(15f, done ? FontStyle.Strikeout : FontStyle.Regular))
            using (var b = new SolidBrush(done ? Theme.Dim : Theme.TextColor))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(text, f, b, new RectangleF(32, 0, textRight - 32, Height), sf);

            if (_hover)
            {
                using (var f = Theme.F(15f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Sub))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("×", f, b, _rDel, sf);
            }
        }
    }

    // ============================ 闹钟行 ============================
    internal class AlarmRow : Control
    {
        public AlarmItem Item;
        public event EventHandler ToggledDaily;   // 点重复方式：一次 ⇄ 每天
        public event EventHandler ToggledEnabled; // 点开关：开 / 关
        public event EventHandler Deleted;

        private bool _hover;
        private Rectangle _rChip = new Rectangle(0, 10, 68, 24);
        private Rectangle _rDel = new Rectangle(0, 11, 24, 24);
        private Rectangle _rSw = new Rectangle(10, 13, 34, 18);

        public static readonly string[] DayNames = { "一", "二", "三", "四", "五", "六", "日" };

        public AlarmRow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Height = 44;
            Cursor = Cursors.Hand;
        }

        protected override void OnResize(EventArgs e)
        {
            _rDel = new Rectangle(Width - 32, 11, 24, 24);
            _rChip = new Rectangle(Width - 32 - 8 - 68, 10, 68, 24);
            base.OnResize(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            var p = PointToClient(Cursor.Position);
            if (_rDel.Contains(p))
            {
                if (Deleted != null) Deleted(this, EventArgs.Empty);
                return;
            }
            if (_rSw.Contains(p))
            {
                if (ToggledEnabled != null) ToggledEnabled(this, EventArgs.Empty);
                return;
            }
            if (_rChip.Contains(p))
            {
                if (ToggledDaily != null) ToggledDaily(this, EventArgs.Empty);
                return;
            }
            base.OnClick(e);
        }

        public static string RepeatText(AlarmItem a)
        {
            if (a == null) return "一次";
            if (a.MonthDay > 0) return "每月" + a.MonthDay + "号";
            if (a.Weekdays != null && a.Weekdays.Count > 0)
            {
                if (a.Weekdays.Count == 7) return "每天";
                if (a.Weekdays.Count > 4) return "每周";
                var sb = new StringBuilder("周");
                foreach (var d in a.Weekdays.OrderBy(x => x))
                    if (d >= 1 && d <= 7) sb.Append(DayNames[d - 1]);
                return sb.ToString();
            }
            return a.Daily ? "每天" : "一次";
        }

        // 一行完整描述：每周三 09:00 / 每月15号 07:30 / 每天 08:00 / 12/15 09:00
        public static string DetailText(AlarmItem a)
        {
            if (a == null) return "";
            string time = a.Hour.ToString("00") + ":" + a.Min.ToString("00");
            string rep = RepeatText(a);
            if (rep == "一次")
                return (!string.IsNullOrEmpty(a.Date) && a.Date.Length >= 10)
                    ? a.Date.Substring(5).Replace("-", "/") + " " + time
                    : time;
            if (rep.StartsWith("周")) rep = "每" + rep;
            return rep + " " + time;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool on = Item == null || Item.Enabled;
            if (_hover)
                Gfx.FillRound(g, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 8);
            else
                Gfx.FillRound(g, Theme.RowBg, new Rectangle(0, 0, Width - 1, Height - 1), 8);

            // 开关
            var sw = _rSw;
            Gfx.FillRound(g, on ? Theme.Accent : Theme.CardHi, sw, 9);
            using (var b = new SolidBrush(Color.White))
                g.FillEllipse(b, on ? new Rectangle(sw.Right - 8 - 3, sw.Top + 3, 12, 12) : new Rectangle(sw.Left + 3, sw.Top + 3, 12, 12));

            string time = Item == null ? "00:00" : Item.Hour.ToString("00") + ":" + Item.Min.ToString("00");
            using (var f = Theme.F(17f, FontStyle.Bold))
            using (var b = new SolidBrush(on ? Theme.TextColor : Theme.Dim))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(time, f, b, new RectangleF(52, 0, 62, Height), sf);

            string note = (Item == null || string.IsNullOrEmpty(Item.Text)) ? "" : Item.Text;
            if (!string.IsNullOrEmpty(Item.Date) && Item.Date.Length >= 10)
                note = (note.Length > 0 ? note + "  " : "") + Item.Date.Substring(5).Replace("-", "/");
            if (note.Length == 0) note = "无备注";

            using (var f = Theme.F(12.5f, FontStyle.Regular))
            using (var b = new SolidBrush(string.IsNullOrEmpty(Item.Text) || !on ? Theme.Dim : Theme.Sub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(note, f, b, new RectangleF(116, 0, Math.Max(20, _rChip.X - 122), Height), sf);

            bool repeat = Item != null && RepeatText(Item) != "一次";
            string chip = RepeatText(Item);
            Gfx.FillRound(g, repeat ? Color.FromArgb(48, 62, 92) : Theme.CardHi, _rChip, 12);
            using (var f = Theme.F(11f, FontStyle.Regular))
            using (var b = new SolidBrush(!on ? Theme.Dim : (repeat ? Theme.Accent : Theme.Sub)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(chip, f, b, _rChip, sf);

            if (_hover)
            {
                using (var f = Theme.F(15f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Sub))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("×", f, b, _rDel, sf);
            }
        }
    }

    // ============================ 带空提示的滚动区 ============================
    internal class HintFlow : FlowLayoutPanel
    {
        public string Hint = "";
        public int DropLineY = -1;      // 拖动排序时提示落点的那条线，-1 表示不画

        public HintFlow()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoScroll = true;
            BackColor = Theme.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (DropLineY >= 0)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(Theme.Accent, 3f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    e.Graphics.DrawLine(pen, 8, DropLineY, Width - 12, DropLineY);
                }
            }
            if (Controls.Count == 0 && !string.IsNullOrEmpty(Hint))
            {
                using (var f = Theme.FR(13))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    e.Graphics.DrawString(Hint, f, b, new RectangleF(0, Height * 0.32f, Width, 40), sf);
            }
        }
    }

    // ============================ 快捷应用拖放区 ============================
    internal class AppDropPanel : Panel
    {
        public string Hint = "把桌面上的快捷方式拖进来";
        // 拖着磁贴换位置时，画一条竖线表示会插到哪里；-1 表示不显示
        public int InsertIndex = -1;
        // 固定几等分：3 列，左右两侧贴齐面板（面板宽度与上方天气卡一致）
        public int Columns = 3;
        public const int TileGap = 6;
        public const int TileH = 84;

        private bool _laying;

        public AppDropPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            AutoScroll = true;
            BackColor = Theme.Bg;
            AllowDrop = true;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            TileLayout();
        }

        // 三等分铺满：列间距 6px，第一列贴左、最后一列贴右，和上面天气卡左右对齐
        public void TileLayout()
        {
            if (_laying || Controls.Count == 0) return;
            _laying = true;
            try
            {
                int cols = Math.Max(1, Columns);
                int rows = (Controls.Count + cols - 1) / cols;
                int needH = rows * TileH + (rows - 1) * TileGap;
                int availW = Width;
                // 内容超高要出竖向滚动条时，先把滚动条宽度让出来，避免宽度反复变化
                if (needH > Height) availW -= SystemInformation.VerticalScrollBarWidth;
                availW = Math.Max(60, availW);
                AutoScrollMinSize = new Size(0, needH);

                int cell = (availW - TileGap * (cols - 1)) / cols;
                if (cell < 1) cell = 1;
                // 除不尽的余数补给最后一列，保证右边缘严格贴齐
                int lastExtra = availW - (cols * cell + TileGap * (cols - 1));

                var off = AutoScrollPosition;
                for (int i = 0; i < Controls.Count; i++)
                {
                    int col = i % cols, row = i / cols;
                    int w = cell + (col == cols - 1 ? lastExtra : 0);
                    var r = new Rectangle(col * (cell + TileGap) + off.X, row * (TileH + TileGap) + off.Y, w, TileH);
                    var c = Controls[i];
                    if (c.Bounds != r) c.Bounds = r;
                }
            }
            finally { _laying = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (InsertIndex >= 0 && Controls.Count > 0)
            {
                int x, top, bottom;
                if (InsertIndex < Controls.Count)
                {
                    var c = Controls[InsertIndex];
                    x = Math.Max(1, c.Left - 3); top = c.Top + 4; bottom = c.Bottom - 4;
                }
                else
                {
                    var c = Controls[Controls.Count - 1];
                    x = c.Right + 2; top = c.Top + 4; bottom = c.Bottom - 4;
                }
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(Theme.Accent))
                    e.Graphics.FillRectangle(b, x, top, 3, Math.Max(1, bottom - top));
            }
            if (Controls.Count == 0)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var box = new Rectangle(10, 40, Width - 32, Math.Max(120, Height - 90));
                using (var p = Gfx.Round(box, 12))
                using (var pen = new Pen(Theme.Line, 1.4f) { DashStyle = DashStyle.Dash })
                    g.DrawPath(pen, p);

                using (var f = Theme.FR(13))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(Hint, f, b, new RectangleF(box.X, box.Y, box.Width, box.Height), sf);
            }
        }
    }

    // ============================ 快捷应用磁贴 ============================
    internal class AppTile : Control
    {
        public QuickApp Item;
        public Image Icon;
        public event EventHandler Launch;
        public event EventHandler Removed;
        // 右键：交给主窗口弹「打开文件所在位置 / 更改名称」
        public event EventHandler MenuRequested;

        private bool _hover;
        private bool _skipClick;
        private bool _pressing;
        private MouseButtons _downBtn;
        private Point _down;
        private Rectangle _rDel = new Rectangle(72, 6, 18, 18);

        public AppTile()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Size = new Size(86, 84);
            Margin = new Padding(3);
            Cursor = Cursors.Hand;
        }

        protected override void OnResize(EventArgs e)
        {
            _rDel = new Rectangle(Width - 21, 4, 15, 15);
            base.OnResize(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _downBtn = e.Button;
            if (e.Button != MouseButtons.Left) return;
            _skipClick = false;
            _pressing = true;
            _down = e.Location;
        }

        // 按住左键拖出去就进入排序拖动，松手由外层面板接手换位置
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_pressing || e.Button != MouseButtons.Left) return;
            if (Math.Abs(e.X - _down.X) < 6 && Math.Abs(e.Y - _down.Y) < 6) return;
            _pressing = false;
            _skipClick = true;
            DoDragDrop(this, DragDropEffects.Move);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressing = false;
            if (e.Button == MouseButtons.Right && MenuRequested != null) MenuRequested(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e)
        {
            if (_skipClick) { _skipClick = false; return; }
            // 右键只负责弹菜单（在 OnMouseUp 里），不打开应用
            if (_downBtn != MouseButtons.Left) { base.OnClick(e); return; }

            var p = PointToClient(Cursor.Position);
            if (_rDel.Contains(p))
            {
                if (Removed != null) Removed(this, EventArgs.Empty);
                return;
            }
            if (Launch != null) Launch(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(g, _hover ? Theme.CardHi : Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 10);

            var iconRect = new Rectangle((Width - 30) / 2, 16, 30, 30);
            if (Icon != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(Icon, iconRect);
            }
            else
            {
                using (var b = new SolidBrush(Theme.Dim)) g.FillRectangle(b, iconRect);
            }

            string name = Item == null ? "" : (Item.Name ?? "");
            using (var f = Theme.F(11f, FontStyle.Regular))
            using (var b = new SolidBrush(_hover ? Theme.TextColor : Theme.Sub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(name, f, b, new RectangleF(4, 50, Width - 8, 18), sf);

            if (_hover)
            {
                using (var f = Theme.F(12f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("×", f, b, _rDel, sf);
            }
        }
    }

    // ============================ 待办记录行 ============================
    internal class HistoryRow : Control
    {
        public HistoryItem Item;
        public event EventHandler Removed;

        private bool _hover;
        private Rectangle _rDel = new Rectangle(0, 17, 24, 24);

        public HistoryRow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Height = 58;
            Cursor = Cursors.Default;
        }

        protected override void OnResize(EventArgs e)
        {
            _rDel = new Rectangle(Width - 34, 17, 24, 24);
            base.OnResize(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            var p = PointToClient(Cursor.Position);
            if (_rDel.Contains(p) && _hover)
            {
                if (Removed != null) Removed(this, EventArgs.Empty);
                return;
            }
            base.OnClick(e);
        }

        private static string Short(string stamp)
        {
            if (string.IsNullOrEmpty(stamp)) return "";
            if (stamp.Length >= 16) return stamp.Substring(5, 11);
            return stamp;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(g, _hover ? Theme.Card : Theme.RowBg, new Rectangle(0, 0, Width - 1, Height - 1), 8);

            int textW = Width - 52;
            string rem = Item == null ? "" : (Item.Reminder ?? "");
            if (rem.Length > 0)
            {
                using (var f = Theme.F(11.5f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Accent))
                {
                    float w = g.MeasureString(rem, f).Width;
                    using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(rem, f, b, new RectangleF(Width - 34 - w, 6, w, 22), sf);
                    textW = Math.Max(60, Width - 44 - (int)Math.Ceiling(w) - 12);
                }
            }

            using (var f = Theme.F(14.5f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.TextColor))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(Item == null ? "" : Item.Text, f, b, new RectangleF(12, 6, textW, 24), sf);

            string created = "添加 " + Short(Item == null ? "" : Item.Created);
            string done = (Item == null || string.IsNullOrEmpty(Item.DoneAt)) ? "未完成" : "完成 " + Short(Item.DoneAt);

            float nextX;
            using (var f = Theme.F(12f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Dim))
            {
                g.DrawString(created, f, b, 12, 32);
                nextX = 12 + g.MeasureString(created, f).Width + 10;
            }

            using (var f = Theme.F(12f, FontStyle.Regular))
            using (var b = new SolidBrush((Item != null && !string.IsNullOrEmpty(Item.DoneAt)) ? Color.FromArgb(96, 168, 122) : Theme.Dim))
                g.DrawString(done, f, b, nextX, 32);

            if (_hover)
            {
                using (var f = Theme.F(15f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Sub))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("×", f, b, _rDel, sf);
            }
        }
    }

    // ============================ 导出 Excel ============================
    internal static class XlsxExport
    {
        public static void WriteHistory(string path, List<HistoryItem> items)
        {
            // 记录列表是新加的排在最前，导出时反过来：按添加的先后顺序，最早的在第一行
            var ordered = new List<HistoryItem>(items);
            ordered.Reverse();

            var rows = new List<string[]>();
            for (int i = 0; i < ordered.Count; i++)
            {
                var it = ordered[i];
                bool done = !string.IsNullOrEmpty(it.DoneAt);
                rows.Add(new[]
                {
                    (i + 1).ToString(),
                    it.Text ?? "",
                    string.IsNullOrEmpty(it.Reminder) ? "无" : it.Reminder,
                    string.IsNullOrEmpty(it.Created) ? "" : it.Created,
                    done ? it.DoneAt : "",
                    done ? "已完成" : "未完成"
                });
            }

            WriteSheets(path, new List<SheetSpec>
            {
                new SheetSpec
                {
                    Name = "待办记录",
                    Headers = new[] { "序号", "待办内容", "提醒", "添加时间", "完成时间", "状态" },
                    Rows = rows,
                    Widths = new[] { 6, 46, 24, 20, 20, 10 }
                },
                BuildStatSheet(items)
            });
        }

        // 第二页：完成统计，导出的表里直接能看到本周/连续天数等
        private static SheetSpec BuildStatSheet(List<HistoryItem> items)
        {
            DateTime today = DateTime.Today;
            int dow = ((int)today.DayOfWeek + 6) % 7;
            DateTime weekStart = today.AddDays(-dow);

            int todayCnt = 0, weekCnt = 0, monthCnt = 0, doneTotal = 0, sumN = 0;
            double sumMin = 0;
            var dayCount = new Dictionary<string, int>();

            foreach (var h in items)
            {
                if (string.IsNullOrEmpty(h.DoneAt)) continue;
                DateTime dt;
                if (!DateTime.TryParse(h.DoneAt, out dt)) continue;
                doneTotal++;
                if (dt.Date == today) todayCnt++;
                if (dt.Date >= weekStart && dt.Date <= today) weekCnt++;
                if (dt.Year == today.Year && dt.Month == today.Month) monthCnt++;

                string key = dt.ToString("yyyy-MM-dd");
                if (dayCount.ContainsKey(key)) dayCount[key]++;
                else dayCount[key] = 1;

                DateTime c;
                if (DateTime.TryParse(h.Created, out c))
                {
                    double m = (dt - c).TotalMinutes;
                    if (m > 0) { sumMin += m; sumN++; }
                }
            }

            int streak = 0;
            var cur = today;
            if (!dayCount.ContainsKey(cur.ToString("yyyy-MM-dd"))) cur = cur.AddDays(-1);
            while (dayCount.ContainsKey(cur.ToString("yyyy-MM-dd"))) { streak++; cur = cur.AddDays(-1); }

            string avgText = "还没有数据";
            if (sumN > 0)
            {
                double avg = sumMin / sumN;
                avgText = avg < 60 ? (Math.Round(avg) + " 分钟") : (Math.Floor(avg / 60) + " 小时 " + Math.Round(avg % 60) + " 分");
            }

            var rows = new List<string[]>
            {
                new[] { "今日完成", todayCnt + " 条" },
                new[] { "本周完成", weekCnt + " 条" },
                new[] { "本月完成", monthCnt + " 条" },
                new[] { "累计完成", doneTotal + " 条" },
                new[] { "连续完成天数", streak + " 天" },
                new[] { "平均完成用时", avgText },
                new[] { "导出时间", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                new[] { "", "" },
                new[] { "最近 7 天", "完成数" }
            };

            string[] wk = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
            for (int i = 6; i >= 0; i--)
            {
                var d = today.AddDays(-i);
                int n = 0;
                dayCount.TryGetValue(d.ToString("yyyy-MM-dd"), out n);
                rows.Add(new[] { d.ToString("MM-dd") + "（" + wk[((int)d.DayOfWeek + 6) % 7] + "）", n + " 条" });
            }

            return new SheetSpec { Name = "统计", Headers = new[] { "指标", "数值" }, Rows = rows, Widths = new[] { 20, 22 } };
        }

        public class SheetSpec
        {
            public string Name;
            public string[] Headers;
            public List<string[]> Rows;
            public int[] Widths;
        }

        public static void Write(string path, string sheetName, string[] headers, List<string[]> rows, int[] widths)
        {
            WriteSheets(path, new List<SheetSpec>
            {
                new SheetSpec { Name = sheetName, Headers = headers, Rows = rows, Widths = widths }
            });
        }

        // 支持多页的工作簿写入
        public static void WriteSheets(string path, List<SheetSpec> sheets)
        {
            if (sheets == null || sheets.Count == 0) return;

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var ct = new StringBuilder();
                ct.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                ct.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
                ct.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
                ct.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
                ct.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
                for (int i = 0; i < sheets.Count; i++)
                    ct.Append("<Override PartName=\"/xl/worksheets/sheet" + (i + 1) + ".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                ct.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
                ct.Append("</Types>");
                Put(zip, "[Content_Types].xml", ct.ToString());

                Put(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                    "</Relationships>");

                var wb = new StringBuilder();
                wb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                wb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" ");
                wb.Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
                for (int i = 0; i < sheets.Count; i++)
                    wb.Append("<sheet name=\"" + Esc(sheets[i].Name) + "\" sheetId=\"" + (i + 1) + "\" r:id=\"rId" + (i + 1) + "\"/>");
                wb.Append("</sheets></workbook>");
                Put(zip, "xl/workbook.xml", wb.ToString());

                var rels = new StringBuilder();
                rels.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                rels.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
                for (int i = 0; i < sheets.Count; i++)
                    rels.Append("<Relationship Id=\"rId" + (i + 1) + "\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet" + (i + 1) + ".xml\"/>");
                rels.Append("<Relationship Id=\"rId" + (sheets.Count + 1) + "\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
                rels.Append("</Relationships>");
                Put(zip, "xl/_rels/workbook.xml.rels", rels.ToString());

                Put(zip, "xl/styles.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                    "<fonts count=\"3\">" +
                    "<font><sz val=\"11\"/><name val=\"微软雅黑\"/></font>" +
                    "<font><b/><sz val=\"11\"/><name val=\"微软雅黑\"/></font>" +
                    "<font><sz val=\"11\"/><color rgb=\"FF1F7A4C\"/><name val=\"微软雅黑\"/></font>" +
                    "</fonts>" +
                    "<fills count=\"3\">" +
                    "<fill><patternFill patternType=\"none\"/></fill>" +
                    "<fill><patternFill patternType=\"gray125\"/></fill>" +
                    "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFEDF0F4\"/><bgColor indexed=\"64\"/></patternFill></fill>" +
                    "</fills>" +
                    "<borders count=\"1\"><border/></borders>" +
                    "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                    "<cellXfs count=\"3\">" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                    "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\"/>" +
                    "<xf numFmtId=\"0\" fontId=\"2\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>" +
                    "</cellXfs>" +
                    "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
                    "</styleSheet>");

                for (int i = 0; i < sheets.Count; i++)
                    Put(zip, "xl/worksheets/sheet" + (i + 1) + ".xml", SheetXml(sheets[i]));
            }
        }

        private static string SheetXml(SheetSpec s)
        {
            string[] headers = s.Headers ?? new string[0];
            var rows = s.Rows ?? new List<string[]>();
            int[] widths = s.Widths ?? new int[headers.Length];

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            // 元素顺序必须严格按 schema：dimension → sheetViews → sheetFormatPr → cols → sheetData → autoFilter
            sb.Append("<dimension ref=\"A1:" + ColName(headers.Length - 1) + (rows.Count + 1) + "\"/>");
            sb.Append("<sheetViews><sheetView workbookViewId=\"0\">");
            sb.Append("<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/>");
            sb.Append("<selection pane=\"bottomLeft\" activeCell=\"A2\" sqref=\"A2\"/>");
            sb.Append("</sheetView></sheetViews>");
            sb.Append("<sheetFormatPr defaultRowHeight=\"15\"/>");

            sb.Append("<cols>");
            for (int c = 0; c < widths.Length; c++)
                sb.Append("<col min=\"" + (c + 1) + "\" max=\"" + (c + 1) + "\" width=\"" + widths[c] + "\" customWidth=\"1\"/>");
            sb.Append("</cols><sheetData>");

            sb.Append("<row r=\"1\" ht=\"20\" customHeight=\"1\">");
            for (int c = 0; c < headers.Length; c++)
            {
                sb.Append("<c r=\"" + ColName(c) + "1\" s=\"1\" t=\"inlineStr\"><is><t xml:space=\"preserve\">");
                sb.Append(Esc(headers[c]));
                sb.Append("</t></is></c>");
            }
            sb.Append("</row>");

            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                int rowNo = r + 2;
                sb.Append("<row r=\"" + rowNo + "\">");
                for (int c = 0; c < row.Length; c++)
                {
                    string val = row[c] ?? "";
                    bool doneCell = c == 4 && val == "已完成";
                    int num;
                    if (c == 0 && int.TryParse(val, out num))
                    {
                        // 序号按数字写，避免 Excel 标成「文本存储的数字」
                        sb.Append("<c r=\"" + ColName(c) + rowNo + "\"><v>" + num + "</v></c>");
                        continue;
                    }
                    if (val.Length == 0)
                    {
                        // 空单元格直接留空标签，不写空 inlineStr（Excel 对这种更敏感）
                        sb.Append("<c r=\"" + ColName(c) + rowNo + "\"/>");
                        continue;
                    }
                    sb.Append("<c r=\"" + ColName(c) + rowNo + "\"" + (doneCell ? " s=\"2\"" : "") + " t=\"inlineStr\"><is><t xml:space=\"preserve\">");
                    sb.Append(Esc(val));
                    sb.Append("</t></is></c>");
                }
                sb.Append("</row>");
            }

            sb.Append("</sheetData><autoFilter ref=\"A1:" + ColName(headers.Length - 1) + (rows.Count + 1) + "\"/></worksheet>");
            return sb.ToString();
        }

        private static string ColName(int index)
        {
            string s = "";
            index++;
            while (index > 0)
            {
                int m = (index - 1) % 26;
                s = (char)('A' + m) + s;
                index = (index - 1) / 26;
            }
            return s;
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        private static void Put(ZipArchive zip, string name, string content)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var st = entry.Open())
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                st.Write(bytes, 0, bytes.Length);
            }
        }
    }

    // ============================ 待办记录窗口 ============================
    internal class HistoryDialog : DarkDialog
    {
        private readonly List<HistoryItem> _items;
        private readonly Action _onSave;
        private readonly FlowLayoutPanel _flow;
        private readonly Label _stat;

        public HistoryDialog(List<HistoryItem> items, Action onSave)
        {
            _items = items;
            _onSave = onSave;

            ClientSize = new Size(400, 540);

            var title = new Label
            {
                Text = "待办记录",
                ForeColor = Theme.TextColor,
                Font = Theme.F(17f, FontStyle.Bold),
                Bounds = new Rectangle(20, 16, 200, 26),
                BackColor = Theme.Bg
            };
            var close = new GlyphButton { Glyph = "×", GlyphSize = 16f, Bounds = new Rectangle(360, 14, 26, 26) };
            close.Click += (s, e) => Close();

            _stat = new Label
            {
                ForeColor = Theme.Dim,
                Font = Theme.F(12.5f, FontStyle.Regular),
                Bounds = new Rectangle(20, 44, 360, 20),
                BackColor = Theme.Bg
            };

            _flow = new FlowLayoutPanel
            {
                Bounds = new Rectangle(16, 72, 368, 410),
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Theme.Bg
            };

            var btnExport = new FlatButton { Text = "导出 Excel", Bounds = new Rectangle(134, 492, 132, 34), TextSize = 13f };
            btnExport.Click += (s, e) => ExportExcel();

            Controls.Add(title);
            Controls.Add(close);
            Controls.Add(_stat);
            Controls.Add(_flow);
            Controls.Add(btnExport);

            Render();
        }

        private void ExportExcel()
        {
            if (_items.Count == 0)
            {
                MessageBox.Show(this, "还没有记录可以导出。", "提示");
                return;
            }

            using (var sfd = new SaveFileDialog
            {
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                FileName = "待办记录_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".xlsx",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                OverwritePrompt = true
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    XlsxExport.WriteHistory(sfd.FileName, _items);
                    MessageBox.Show(this, "已导出 " + _items.Count + " 条记录：\n" + sfd.FileName, "提示");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "导出失败：" + ex.Message, "提示");
                }
            }
        }

        private void Render()
        {
            _flow.SuspendLayout();
            _flow.Controls.Clear();
            int rowWidth = 344;

            if (_items.Count == 0)
            {
                var empty = new Label
                {
                    Text = "还没有记录，先去加几条待办吧",
                    ForeColor = Theme.Dim,
                    Font = Theme.F(13f, FontStyle.Regular),
                    Size = new Size(rowWidth, 60),
                    TextAlign = ContentAlignment.MiddleCenter,
                    BackColor = Theme.Bg
                };
                _flow.Controls.Add(empty);
            }
            else
            {
                foreach (var it in _items)
                {
                    var row = new HistoryRow { Item = it, Width = rowWidth, Height = 58 };
                    row.Removed += (s, e) =>
                    {
                        _items.Remove(it);
                        if (_onSave != null) _onSave();
                        Render();
                    };
                    _flow.Controls.Add(row);
                }
            }

            _flow.ResumeLayout();
            _flow.Invalidate();
            _stat.Text = "共 " + _items.Count + " 条，已完成 " + _items.Count(x => !string.IsNullOrEmpty(x.DoneAt)) + " 条";
        }
    }

    // ============================ 日历 ============================
    internal class CalendarView : Control
    {
        public DateTime MonthDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        public HashSet<string> Marks = new HashSet<string>();
        public event Action<DateTime> DayClicked;
        public event Action MonthChanged;

        private int _hoverCell = -1;
        private Rectangle _rPrev = new Rectangle(0, 0, 34, 30);
        private Rectangle _rNext = new Rectangle(0, 0, 34, 30);

        public CalendarView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Cursor = Cursors.Hand;
        }

        protected override void OnResize(EventArgs e)
        {
            _rNext = new Rectangle(Width - 34, 0, 34, 30);
            base.OnResize(e);
        }

        private const int GridTop = 62;

        private Rectangle CellRect(int index)
        {
            int cw = Width / 7;
            int ch = (Height - GridTop) / 6;
            return new Rectangle((index % 7) * cw, GridTop + (index / 7) * ch, cw, ch);
        }

        private int HitCell(Point p)
        {
            if (p.Y < GridTop) return -1;
            int cw = Width / 7;
            int ch = (Height - GridTop) / 6;
            if (cw <= 0 || ch <= 0) return -1;
            int col = p.X / cw;
            int row = (p.Y - GridTop) / ch;
            if (col < 0 || col > 6 || row < 0 || row > 5) return -1;
            return row * 7 + col;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = HitCell(e.Location);
            if (i != _hoverCell) { _hoverCell = i; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hoverCell = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            var p = PointToClient(Cursor.Position);
            if (_rPrev.Contains(p))
            {
                MonthDate = MonthDate.AddMonths(-1);
                Invalidate();
                if (MonthChanged != null) MonthChanged();
                return;
            }
            if (_rNext.Contains(p))
            {
                MonthDate = MonthDate.AddMonths(1);
                Invalidate();
                if (MonthChanged != null) MonthChanged();
                return;
            }

            int idx = HitCell(p);
            if (idx < 0) return;
            int offset = (int)MonthDate.DayOfWeek;
            int day = idx - offset + 1;
            int days = DateTime.DaysInMonth(MonthDate.Year, MonthDate.Month);
            if (day < 1 || day > days) return;

            var date = new DateTime(MonthDate.Year, MonthDate.Month, day);
            if (DayClicked != null) DayClicked(date);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var f = Theme.F(16f, FontStyle.Bold))
            using (var b = new SolidBrush(Theme.TextColor))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(MonthDate.ToString("yyyy年M月"), f, b, new RectangleF(0, 0, Width, 28), sf);

            using (var f = Theme.F(17f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Sub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("‹", f, b, _rPrev, sf);
                g.DrawString("›", f, b, _rNext, sf);
            }

            string[] wd = { "日", "一", "二", "三", "四", "五", "六" };
            int cw = Width / 7;
            for (int i = 0; i < 7; i++)
            {
                var r = new Rectangle(i * cw, 32, cw, 22);
                using (var f = Theme.F(12f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(wd[i], f, b, r, sf);
            }

            int offset = (int)MonthDate.DayOfWeek;
            int days = DateTime.DaysInMonth(MonthDate.Year, MonthDate.Month);
            for (int i = 0; i < 42; i++)
            {
                int day = i - offset + 1;
                if (day < 1 || day > days) continue;
                var date = new DateTime(MonthDate.Year, MonthDate.Month, day);
                var cell = CellRect(i);

                bool isToday = date == DateTime.Today;
                bool marked = Marks.Contains(date.ToString("yyyy-MM-dd"));
                var circle = new Rectangle(cell.X + cell.Width / 2 - 15, cell.Y + cell.Height / 2 - 16, 30, 30);

                if (isToday)
                {
                    using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, circle);
                }
                else if (i == _hoverCell)
                {
                    Gfx.FillRound(g, Theme.Card, circle, 15);
                }

                using (var f = Theme.F(14f, isToday ? FontStyle.Bold : FontStyle.Regular))
                using (var b = new SolidBrush(isToday ? Color.White : Theme.TextColor))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(day.ToString(), f, b, circle, sf);

                if (marked)
                {
                    using (var b = new SolidBrush(isToday ? Color.White : Theme.Accent))
                        g.FillEllipse(b, cell.X + cell.Width / 2 - 2, cell.Y + cell.Height - 12, 4, 4);
                }
            }
        }
    }

    // ============================ 深色对话框基类 ============================
    // ============================ 设置面板 ============================
    internal class SettingsPopup : Form
    {
        private static readonly string[] Labels = { "修改头像", "保持前端", "桌面贴纸", "桌面宠物", "界面颜色", "文字颜色", "开机启动", "备份恢复", "软件更新", "打赏作者" };

        public bool TopmostOn;
        public bool StickerOn;
        public bool PetOn;
        public bool AutoStartOn;
        public bool SuppressClose;
        public string Ver = "";

        public Action OnTopmostToggled;
        public Action OnStickerToggled;
        public Action OnPetToggled;
        public Action OnPickBg;
        public Action OnPickText;
        public Action OnAutoStartToggled;
        public Action OnUpdate;
        public Action OnBackup;
        public Action OnReward;
        public Action OnAvatar;

        private int _hover = -1;

        private Rectangle RowRect(int i)
        {
            return new Rectangle(10, 10 + i * 44, Width - 20, 40);
        }

        public SettingsPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            ClientSize = new Size(250, 500);
            BackColor = Theme.Card;
            Font = Theme.FR(14f);
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (SuppressClose) return;
            Close();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = -1;
            for (int i = 0; i < Labels.Length; i++) if (RowRect(i).Contains(e.Location)) h = i;
            if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int idx = -1;
            for (int i = 0; i < Labels.Length; i++) if (RowRect(i).Contains(e.Location)) idx = i;
            if (idx < 0) return;

            switch (idx)
            {
                case 0:
                    Close();
                    if (OnAvatar != null) OnAvatar();
                    return;
                case 1:
                    TopmostOn = !TopmostOn;
                    if (OnTopmostToggled != null) OnTopmostToggled();
                    break;
                case 2:
                    StickerOn = !StickerOn;
                    if (OnStickerToggled != null) OnStickerToggled();
                    break;
                case 3:
                    PetOn = !PetOn;
                    if (OnPetToggled != null) OnPetToggled();
                    break;
                case 4:
                    if (OnPickBg != null) OnPickBg();
                    break;
                case 5:
                    if (OnPickText != null) OnPickText();
                    break;
                case 6:
                    AutoStartOn = !AutoStartOn;
                    if (OnAutoStartToggled != null) OnAutoStartToggled();
                    break;
                case 7:
                    Close();
                    if (OnBackup != null) OnBackup();
                    return;
                case 8:
                    Close();
                    if (OnUpdate != null) OnUpdate();
                    return;
                case 9:
                    Close();
                    if (OnReward != null) OnReward();
                    return;
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 12))
            using (var b = new SolidBrush(Theme.Card))
                g.FillPath(b, p);
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);

            for (int i = 0; i < Labels.Length; i++)
            {
                var r = RowRect(i);
                if (i == _hover)
                    Gfx.FillRound(g, Theme.CardHi, r, 8);

                using (var f = Theme.FR(14f))
                using (var b = new SolidBrush(Theme.TextColor))
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                    g.DrawString(Labels[i], f, b, new RectangleF(r.X + 12, r.Y, r.Width - 70, r.Height), sf);

                int cy = r.Y + r.Height / 2;
                if (i == 1 || i == 2 || i == 3 || i == 6)
                {
                    bool on = i == 1 ? TopmostOn : (i == 2 ? StickerOn : (i == 3 ? PetOn : AutoStartOn));
                    var sw = new Rectangle(r.Right - 52, cy - 10, 40, 20);
                    using (var p = Gfx.Round(sw, 10))
                    using (var b = new SolidBrush(on ? Theme.Accent : Theme.Mix(Theme.Card, Theme.TextColor, 0.22)))
                        g.FillPath(b, p);
                    int kx = on ? sw.Right - 18 : sw.X + 2;
                    using (var b = new SolidBrush(Color.White))
                        g.FillEllipse(b, new Rectangle(kx, sw.Y + 2, 16, 16));
                }
                else if (i == 4 || i == 5)
                {
                    var sw = new Rectangle(r.Right - 52, cy - 10, 40, 20);
                    using (var p = Gfx.Round(sw, 6))
                    using (var b = new SolidBrush(i == 4 ? Theme.Bg : Theme.TextColor))
                        g.FillPath(b, p);
                    Gfx.StrokeRound(g, Theme.Line, sw, 6, 1f);
                }
                else
                {
                    using (var f = Theme.FR(16f))
                    using (var b = new SolidBrush(Theme.Dim))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("›", f, b, new RectangleF(r.Right - 26, r.Y, 20, r.Height), sf);
                }
            }

            // 底部居中：Deskro + 版本号
            using (var fTitle = Theme.F(14.5f, FontStyle.Bold))
            using (var fVer = Theme.F(11f, FontStyle.Regular))
            using (var bTitle = new SolidBrush(Theme.TextColor))
            using (var bVer = new SolidBrush(Theme.Dim))
            {
                string name = "Deskro";
                string ver = " v" + Ver;
                float w1 = g.MeasureString(name, fTitle).Width;
                float w2 = g.MeasureString(ver, fVer).Width;
                float x0 = (Width - w1 - w2) / 2f;
                g.DrawString(name, fTitle, bTitle, x0, 463);
                g.DrawString(ver, fVer, bVer, x0 + w1, 467);
            }
        }
    }

    // ============================ 备份与恢复 ============================
    internal class BackupDialog : DarkDialog
    {
        public int Action;   // 0=关掉 1=导出 2=导入

        public BackupDialog()
        {
            ClientSize = new Size(340, 258);

            var lbl = new Label
            {
                Text = "备份恢复",
                ForeColor = Theme.TextColor,
                Font = Theme.F(16f, FontStyle.Bold),
                Bounds = new Rectangle(20, 18, 300, 24),
                BackColor = Theme.Bg
            };
            var sub = new Label
            {
                Text = "把待办、闹钟、待办记录和头像打包成一个文件，\r\n换电脑时导进去就能接着用。数据只在本机，不上传。",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 50, 300, 42),
                BackColor = Theme.Bg
            };
            var exp = new FlatButton { Text = "导出备份", Bounds = new Rectangle(20, 104, 140, 40), TextSize = 14f };
            var imp = new FlatButton { Text = "导入备份", Bounds = new Rectangle(180, 104, 140, 40), TextSize = 14f };
            var tip = new Label
            {
                Text = "导入会覆盖当前数据，导入前会先存一份旧的。",
                ForeColor = Theme.Dim,
                Font = Theme.F(11.5f, FontStyle.Regular),
                Bounds = new Rectangle(20, 154, 300, 20),
                BackColor = Theme.Bg
            };
            var close = new TextButton { Text = "关闭", Bounds = new Rectangle(246, 194, 74, 32) };

            exp.Click += (s, e) => { Action = 1; DialogResult = DialogResult.OK; Close(); };
            imp.Click += (s, e) => { Action = 2; DialogResult = DialogResult.OK; Close(); };
            close.Click += (s, e) => { Action = 0; DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(lbl);
            Controls.Add(sub);
            Controls.Add(exp);
            Controls.Add(imp);
            Controls.Add(tip);
            Controls.Add(close);
        }
    }

    // ============================ 完成统计 ============================
    internal class StatsDialog : DarkDialog
    {
        public StatsDialog(int today, int week, int month, int total, int undone, int streak, string avg)
        {
            ClientSize = new Size(360, 400);

            var title = new Label
            {
                Text = "完成统计",
                ForeColor = Theme.TextColor,
                Font = Theme.F(17f, FontStyle.Bold),
                Bounds = new Rectangle(20, 16, 200, 26),
                BackColor = Theme.Bg
            };
            var close = new GlyphButton { Glyph = "×", GlyphSize = 16f, Bounds = new Rectangle(320, 14, 26, 26) };
            close.Click += (s, e) => Close();

            var sub = new Label
            {
                Text = "按「待办记录」里的完成时间算",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 46, 320, 18),
                BackColor = Theme.Bg
            };

            AddRow("今日完成", today + " 条", 78);
            AddRow("本周完成", week + " 条", 116);
            AddRow("本月完成", month + " 条", 154);
            AddRow("累计完成", total + " 条", 192);
            AddRow("当前未完成", undone + " 条", 230);
            AddRow("连续完成天数", streak + " 天", 268);
            AddRow("平均完成用时", avg, 306);

            var ok = new FlatButton { Text = "知道了", Bounds = new Rectangle(130, 350, 100, 32), TextSize = 13.5f };
            ok.Click += (s, e) => Close();

            Controls.Add(title);
            Controls.Add(close);
            Controls.Add(sub);
            Controls.Add(ok);
        }

        private void AddRow(string k, string v, int y)
        {
            var l = new Label
            {
                Text = k,
                ForeColor = Theme.Sub,
                Font = Theme.F(13.5f, FontStyle.Regular),
                Bounds = new Rectangle(24, y, 170, 24),
                BackColor = Theme.Bg
            };
            var r = new Label
            {
                Text = v,
                ForeColor = Theme.TextColor,
                Font = Theme.F(14f, FontStyle.Bold),
                Bounds = new Rectangle(184, y - 1, 152, 26),
                TextAlign = ContentAlignment.MiddleRight,
                BackColor = Theme.Bg
            };
            Controls.Add(l);
            Controls.Add(r);
        }
    }

    // ============================ 桌面贴纸 ============================
    // 半透明小贴纸：把没做完的待办钉在桌面一角，可勾选、可拖动，不占任务栏
    internal class StickerForm : Form
    {
        public Func<List<TaskItem>> GetTasks;
        public Action<TaskItem> OnToggle;
        public Action<int, int> OnMoved;
        public Action OnClosedAction;

        private const int HeadH = 34;
        private const int RowH = 30;
        private const int MaxRows = 8;

        private List<TaskItem> _list = new List<TaskItem>();
        private int _hoverRow = -1;
        private bool _hoverClose;
        private bool _drag;
        private bool _moved;
        private Point _dragStart;
        private Point _winStart;

        public StickerForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.White;
            Opacity = 0.93;
            Width = 250;
            Height = HeadH + RowH + 10;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.SizeAll;
        }

        public void SetTop(bool topmost)
        {
            TopMost = topmost;
        }

        public void Reload()
        {
            var all = GetTasks == null ? new List<TaskItem>() : (GetTasks() ?? new List<TaskItem>());
            _list = all.Where(x => !x.Done).Take(MaxRows + 1).ToList();
            int n = Math.Min(_list.Count, MaxRows);
            Height = HeadH + Math.Max(1, n) * RowH + 10;
            if (!Visible) Show();
            Invalidate();
        }

        private Rectangle RowRect(int i) { return new Rectangle(0, HeadH + i * RowH, Width, RowH); }
        private Rectangle CloseRect { get { return new Rectangle(Width - 26, 6, 20, 20); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(g, Theme.Bg, new Rectangle(0, 0, Width - 1, Height - 1), 12);
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);

            // 标题
            using (var f = Theme.F(12.5f, FontStyle.Bold))
            using (var b = new SolidBrush(Theme.Sub))
                g.DrawString("桌小强 · 待办 " + _list.Count + " 条", f, b, new PointF(12, 10));

            if (_hoverClose)
            {
                Gfx.FillRound(g, Theme.CardHi, CloseRect, 6);
                using (var f = Theme.F(14f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Sub))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("×", f, b, CloseRect, sf);
            }

            if (_list.Count == 0)
            {
                using (var f = Theme.F(13f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("暂时没有待办", f, b, new RectangleF(0, HeadH, Width, RowH), sf);
                return;
            }

            for (int i = 0; i < Math.Min(_list.Count, MaxRows); i++)
            {
                var it = _list[i];
                var r = RowRect(i);
                if (i == _hoverRow) Gfx.FillRound(g, Theme.CardHi, new Rectangle(6, r.Y + 1, Width - 12, RowH - 2), 6);

                var pc = TaskRow.PriColorOf(it.Pri);
                if (pc != Color.Empty) Gfx.FillRound(g, pc, new Rectangle(8, r.Y + 9, 3, 12), 2);

                var chk = new Rectangle(16, r.Y + 8, 14, 14);
                Gfx.StrokeRound(g, Theme.Dim, chk, 3, 1.3f);

                using (var f = Theme.F(13f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.TextColor))
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(it.Text ?? "", f, b, new RectangleF(38, r.Y, Width - 50, RowH), sf);
            }

            if (_list.Count > MaxRows)
            {
                using (var f = Theme.F(11.5f, FontStyle.Regular))
                using (var b = new SolidBrush(Theme.Dim))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("还有 " + (_list.Count - MaxRows) + " 条，回主窗口看", f, b, new RectangleF(0, HeadH + MaxRows * RowH, Width, RowH), sf);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag)
            {
                var d = new Point(Cursor.Position.X - _dragStart.X, Cursor.Position.Y - _dragStart.Y);
                if (Math.Abs(d.X) + Math.Abs(d.Y) > 0)
                {
                    _moved = true;
                    Location = new Point(_winStart.X + d.X, _winStart.Y + d.Y);
                }
                return;
            }

            int h = -1;
            for (int i = 0; i < Math.Min(_list.Count, MaxRows); i++)
                if (RowRect(i).Contains(e.Location)) h = i;
            bool hc = CloseRect.Contains(e.Location);
            if (h != _hoverRow || hc != _hoverClose)
            {
                _hoverRow = h;
                _hoverClose = hc;
                Cursor = hc ? Cursors.Hand : Cursors.SizeAll;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverRow = -1;
            _hoverClose = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            if (CloseRect.Contains(e.Location))
            {
                Close();
                return;
            }

            for (int i = 0; i < Math.Min(_list.Count, MaxRows); i++)
            {
                var r = RowRect(i);
                // 点左边的方框 = 勾完成
                if (r.Contains(e.Location) && e.X >= 8 && e.X <= 36)
                {
                    var it = _list[i];
                    if (OnToggle != null) OnToggle(it);
                    return;
                }
            }

            _drag = true;
            _moved = false;
            _dragStart = Cursor.Position;
            _winStart = Location;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_drag) return;
            _drag = false;
            if (_moved && OnMoved != null) OnMoved(Left, Top);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (OnClosedAction != null) OnClosedAction();
        }
    }

    // ============================ 打赏 ============================
    internal class RewardDialog : DarkDialog
    {
        private readonly Image _img;

        public RewardDialog(Image img)
        {
            _img = img;
            ClientSize = new Size(324, 448);
            KeyPreview = true;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 10))
                Region = new Region(p);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Theme.Bg)) g.FillRectangle(b, ClientRectangle);
            if (_img != null)
            {
                int maxW = Width - 24, maxH = Height - 24;
                double s = Math.Min((double)maxW / _img.Width, (double)maxH / _img.Height);
                int w = (int)(_img.Width * s), h = (int)(_img.Height * s);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_img, new Rectangle((Width - w) / 2, (Height - h) / 2, w, h));
            }
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 10, 1f);
        }
    }

    // ============================ 弹层基类 ============================
    internal class DarkDialog : Form
    {
        public DarkDialog()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Bg;
            ShowInTaskbar = false;
            Font = Theme.FR(15f);
            DoubleBuffered = true;
            TopMost = true;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 10))
                Region = new Region(p);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.StrokeRound(e.Graphics, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 14, 1f);
        }
    }

    // ============================ 输入对话框 ============================
    internal class PromptDialog : DarkDialog
    {
        private readonly TextBox _box;
        public string Value { get { return _box.Text.Trim(); } }

        public PromptDialog(string title, string hint, string defaultValue)
        {
            ClientSize = new Size(320, 150);

            var lbl = new Label
            {
                Text = title,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Bold),
                Bounds = new Rectangle(20, 18, 280, 22),
                BackColor = Theme.Bg
            };
            var sub = new Label
            {
                Text = hint,
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 44, 280, 18),
                BackColor = Theme.Bg
            };
            var box = new RoundInput { Bounds = new Rectangle(20, 68, 280, 38) };
            _box = new TextBox
            {
                Text = defaultValue,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 9, 250, 20)
            };
            box.Controls.Add(_box);

            var ok = new FlatButton { Text = "确定", Bounds = new Rectangle(180, 114, 60, 28), TextSize = 13f };
            var cancel = new TextButton { Text = "取消", Bounds = new Rectangle(246, 114, 54, 28) };
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(lbl);
            Controls.Add(sub);
            Controls.Add(box);
            Controls.Add(ok);
            Controls.Add(cancel);

            _box.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { DialogResult = DialogResult.OK; Close(); }
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
        }

        public new string ShowDialog(IWin32Window owner)
        {
            base.ShowDialog(owner);
            return Value;
        }
    }

    // ============================ 日历加事件对话框 ============================
    internal class EventDialog : DarkDialog
    {
        private readonly TextBox _txt;
        private readonly TextBox _time;
        private readonly ToggleChip _chip;

        public bool AlarmOn { get { return _chip.Checked; } }
        public bool TimeOk { get; private set; }
        public int Hour { get; private set; }
        public int Min { get; private set; }
        public string EventText { get { return _txt.Text.Trim(); } }

        public EventDialog(DateTime date)
        {
            ClientSize = new Size(330, 250);

            var lbl = new Label
            {
                Text = date.ToString("M月d日") + "　加个待办",
                ForeColor = Theme.TextColor,
                Font = Theme.F(16f, FontStyle.Bold),
                Bounds = new Rectangle(20, 18, 290, 24),
                BackColor = Theme.Bg
            };

            var box = new RoundInput { Bounds = new Rectangle(20, 52, 290, 38) };
            _txt = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 9, 260, 20)
            };
            box.Controls.Add(_txt);

            _chip = new ToggleChip
            {
                Caption = "加闹钟提醒",
                Bounds = new Rectangle(20, 102, 150, 36)
            };

            var timeBox = new RoundInput { Bounds = new Rectangle(180, 101, 100, 38) };
            _time = new TextBox
            {
                Text = "08:30",
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 9, 72, 20)
            };
            timeBox.Controls.Add(_time);

            var hint = new Label
            {
                Text = "关掉提醒的话，只加待办，不会响",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 148, 290, 18),
                BackColor = Theme.Bg
            };

            var ok = new FlatButton { Text = "确定", Bounds = new Rectangle(170, 200, 66, 30), TextSize = 13.5f };
            var cancel = new TextButton { Text = "取消", Bounds = new Rectangle(246, 200, 64, 30) };
            ok.Click += (s, e) =>
            {
                if (!ParseTime()) return;
                DialogResult = DialogResult.OK;
                Close();
            };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(lbl);
            Controls.Add(box);
            Controls.Add(_chip);
            Controls.Add(timeBox);
            Controls.Add(hint);
            Controls.Add(ok);
            Controls.Add(cancel);

            _txt.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    if (!ParseTime()) return;
                    DialogResult = DialogResult.OK;
                    Close();
                }
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
        }

        private bool ParseTime()
        {
            if (!_chip.Checked) { Hour = 8; Min = 30; TimeOk = true; return true; }
            var raw = (_time.Text ?? "").Trim().Replace("：", ":");
            TimeSpan ts;
            if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out ts) || ts.Hours < 0 || ts.Hours > 23 || ts.Minutes > 59)
            {
                MessageBox.Show(this, "时间格式不对，请按 08:30 这样填写。", "提示");
                TimeOk = false;
                return false;
            }
            Hour = ts.Hours;
            Min = ts.Minutes;
            TimeOk = true;
            return true;
        }
    }

    // ============================ 编辑待办对话框 ============================
    internal class TaskEditDialog : DarkDialog
    {
        private readonly TextBox _txt;
        private readonly TextBox _date;
        private readonly SegBar _pri;
        private readonly ToggleChip _chip;
        private readonly TimeInput _time;
        private readonly SegBar _mode;
        private readonly MenuSelect _day;

        public string TaskText { get { return (_txt.Text ?? "").Trim(); } }
        public string DateText { get { return (_date.Text ?? "").Trim(); } }
        public bool RemindOn { get { return _chip.Checked; } }
        public int Priority { get { return Math.Max(0, Math.Min(2, _pri.SelectedIndex)); } }
        public int Hour { get; private set; }
        public int Min { get; private set; }
        public int Mode { get { return Math.Max(0, _mode.SelectedIndex); } }
        public int DayIndex { get { return _day.SelectedIndex; } }

        public TaskEditDialog(string text, string date, AlarmItem alarm, int pri)
        {
            ClientSize = new Size(360, 384);

            var lbl = new Label
            {
                Text = "修改这一条",
                ForeColor = Theme.TextColor,
                Font = Theme.F(16f, FontStyle.Bold),
                Bounds = new Rectangle(20, 16, 240, 24),
                BackColor = Theme.Bg
            };

            var box = new RoundInput { Bounds = new Rectangle(20, 50, 320, 38) };
            _txt = new TextBox
            {
                Text = text ?? "",
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 9, 290, 20)
            };
            box.Controls.Add(_txt);

            var dateLbl = new Label
            {
                Text = "日期",
                ForeColor = Theme.Dim,
                Font = Theme.F(12.5f, FontStyle.Regular),
                Bounds = new Rectangle(20, 98, 40, 20),
                BackColor = Theme.Bg
            };
            var dateBox = new RoundInput { Bounds = new Rectangle(62, 94, 150, 34) };
            _date = new TextBox
            {
                Text = date ?? "",
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(13.5f, FontStyle.Regular),
                Bounds = new Rectangle(12, 8, 126, 20)
            };
            dateBox.Controls.Add(_date);
            var dateHint = new Label
            {
                Text = "留空=不限日期",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(220, 102, 120, 18),
                BackColor = Theme.Bg
            };

            _chip = new ToggleChip { Caption = "提醒", Bounds = new Rectangle(20, 176, 92, 34) };
            _time = new TimeInput { Bounds = new Rectangle(120, 176, 96, 34) };
            _time.SetTime(alarm == null ? 9 : alarm.Hour, alarm == null ? 0 : alarm.Min);

            // 优先级：普通 / 中 / 高
            var priLbl = new Label
            {
                Text = "优先级",
                ForeColor = Theme.Dim,
                Font = Theme.F(12.5f, FontStyle.Regular),
                Bounds = new Rectangle(20, 140, 60, 20),
                BackColor = Theme.Bg
            };
            _pri = new SegBar
            {
                Items = new[] { "普通", "中", "高" },
                SelectedIndex = Math.Max(0, Math.Min(2, pri)),
                Bounds = new Rectangle(80, 134, 162, 30)
            };

            _mode = new SegBar
            {
                Items = new[] { "一次", "每天", "每周", "每月" },
                Bounds = new Rectangle(20, 220, 300, 30)
            };
            _day = new MenuSelect { Bounds = new Rectangle(20, 258, 110, 26) };
            _mode.Changed += (s, e) => ResetDayMenu();

            var hint = new Label
            {
                Text = "改完点保存；勾过完成的待办不能再改",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 294, 320, 18),
                BackColor = Theme.Bg
            };

            var ok = new FlatButton { Text = "保存", Bounds = new Rectangle(190, 332, 70, 30), TextSize = 13.5f };
            var cancel = new TextButton { Text = "取消", Bounds = new Rectangle(266, 332, 64, 30) };
            ok.Click += (s, e) => { if (!Save()) return; DialogResult = DialogResult.OK; Close(); };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(lbl);
            Controls.Add(box);
            Controls.Add(dateLbl);
            Controls.Add(dateBox);
            Controls.Add(dateHint);
            Controls.Add(priLbl);
            Controls.Add(_pri);
            Controls.Add(_chip);
            Controls.Add(_time);
            Controls.Add(_mode);
            Controls.Add(_day);
            Controls.Add(hint);
            Controls.Add(ok);
            Controls.Add(cancel);

            // 初始状态：有闹钟就按闹钟的重复方式显示
            if (alarm != null)
            {
                _chip.Checked = true;
                if (alarm.MonthDay > 0) { _mode.SelectedIndex = 3; ResetDayMenu(); _day.SelectedIndex = Math.Min(30, alarm.MonthDay - 1); }
                else if (alarm.Weekdays != null && alarm.Weekdays.Count > 0 && alarm.Weekdays.Count < 7) { _mode.SelectedIndex = 2; ResetDayMenu(); _day.SelectedIndex = Math.Min(6, alarm.Weekdays[0] - 1); }
                else if (alarm.Daily || (alarm.Weekdays != null && alarm.Weekdays.Count == 7)) { _mode.SelectedIndex = 1; ResetDayMenu(); }
                else { _mode.SelectedIndex = 0; ResetDayMenu(); }
            }
            else
            {
                _mode.SelectedIndex = 1;
                ResetDayMenu();
                _chip.Checked = false;
            }

            _txt.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { if (!Save()) return; DialogResult = DialogResult.OK; Close(); }
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
        }

        private void ResetDayMenu()
        {
            int m = _mode.SelectedIndex;
            if (m == 2)
            {
                _day.Items = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
                _day.Placeholder = "周几";
            }
            else if (m == 3)
            {
                var items = new string[31];
                for (int i = 0; i < 31; i++) items[i] = (i + 1) + "号";
                _day.Items = items;
                _day.Placeholder = "几号";
            }
            else
            {
                _day.Items = new string[0];
                _day.Placeholder = "";
            }
            _day.SelectedIndex = -1;
            _day.Visible = m == 2 || m == 3;
            _day.Invalidate();
        }

        private bool Save()
        {
            if (TaskText.Length == 0)
            {
                MessageBox.Show(this, "待办内容不能空着。", "提示");
                return false;
            }

            string d = DateText;
            if (d.Length > 0)
            {
                DateTime parsed;
                if (!DateTime.TryParse(d.Replace("/", "-").Replace(".", "-"), out parsed))
                {
                    MessageBox.Show(this, "日期按 2026-12-15 这样填，留空就是不限日期。", "提示");
                    return false;
                }
                _date.Text = parsed.ToString("yyyy-MM-dd");
            }

            if (_chip.Checked)
            {
                int hh, mm;
                if (!_time.TryGet(out hh, out mm))
                {
                    MessageBox.Show(this, "提醒时间没填好，小时填 0-23、分钟填 0-59。", "提示");
                    return false;
                }
                Hour = hh; Min = mm;
                if (_mode.SelectedIndex == 2 && _day.SelectedIndex < 0)
                {
                    MessageBox.Show(this, "选了「每周」，得先在下拉菜单里选周几。", "提示");
                    return false;
                }
                if (_mode.SelectedIndex == 3 && _day.SelectedIndex < 0)
                {
                    MessageBox.Show(this, "选了「每月」，得先在下拉菜单里选几号。", "提示");
                    return false;
                }
            }
            return true;
        }
    }

    // ============================ 滚动通告条 ============================
    internal class MarqueeBar : Control
    {
        private readonly System.Windows.Forms.Timer _timer;
        private float _x;
        private int _textW;
        private bool _hover;
        private bool _hot;
        private string _url = "";

        public MarqueeBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.Bg;
            Cursor = Cursors.Hand;
            _timer = new System.Windows.Forms.Timer { Interval = 30 };
            _timer.Tick += (s, e) => Step();
        }

        public void SetNotice(string text, bool hot, string url)
        {
            _hot = hot;
            _url = url ?? "";
            Text = text ?? "";
            using (var f = Theme.F(11f, _hot ? FontStyle.Bold : FontStyle.Regular))
                _textW = TextRenderer.MeasureText(Text, f).Width;
            _x = Width;                       // 从右边滚进来
            if (_textW <= Inner) _x = 12;
            _timer.Start();
            Invalidate();
        }

        public void Stop()
        {
            _timer.Stop();
        }

        private int Inner { get { return Math.Max(40, Width - 24); } }

        private void Step()
        {
            if (_hover || Text.Length == 0) return;
            if (_textW <= Inner) return;       // 短文案不滚，静止显示
            _x -= 1.4f;
            if (_x + _textW < -12) _x = Width;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (_url.Length == 0) return;
            try { Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true }); } catch { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bg = _hot ? Theme.Accent : Theme.Card;
            Color fg = _hot ? Color.White : Theme.Sub;
            Gfx.FillRound(g, bg, new Rectangle(0, 0, Width - 1, Height - 1), 7);

            if (Text.Length == 0) return;
            using (var f = Theme.F(11f, _hot ? FontStyle.Bold : FontStyle.Regular))
            using (var b = new SolidBrush(fg))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                if (_textW <= Inner)
                {
                    g.DrawString(Text, f, b, new RectangleF(12, 0, Inner, Height), sf);
                }
                else
                {
                    var old = g.Clip;
                    g.SetClip(new RectangleF(8, 0, Math.Max(10, Width - 16), Height));
                    g.DrawString(Text, f, b, new RectangleF(_x, 0, 4000, Height), sf);
                    g.Clip = old;
                }
            }
        }
    }

    // ============================ 计时器时长设置 ============================
    internal class TimerDialog : DarkDialog
    {
        private readonly TextBox _mi;
        private readonly TextBox _se;
        public int TotalSeconds { get; private set; }

        public TimerDialog(int seconds)
        {
            if (seconds < 1) seconds = 600;
            if (seconds > 10800) seconds = 10800;
            int mi = seconds / 60, se = seconds % 60;

            ClientSize = new Size(320, 194);

            var lbl = new Label
            {
                Text = "计时器时长",
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Bold),
                Bounds = new Rectangle(20, 18, 280, 22),
                BackColor = Theme.Bg
            };
            var sub = new Label
            {
                Text = "到点会响铃并弹出提示，最长 180 分钟",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(20, 44, 284, 18),
                BackColor = Theme.Bg
            };

            var boxMi = new RoundInput { Bounds = new Rectangle(20, 76, 92, 40) };
            _mi = MakeBox(mi.ToString("00"), 3);
            boxMi.Controls.Add(_mi);

            var lbMi = new Label
            {
                Text = "分",
                ForeColor = Theme.Sub,
                Font = Theme.F(13f, FontStyle.Regular),
                Bounds = new Rectangle(118, 86, 20, 20),
                BackColor = Theme.Bg
            };

            var boxSe = new RoundInput { Bounds = new Rectangle(148, 76, 92, 40) };
            _se = MakeBox(se.ToString("00"), 2);
            boxSe.Controls.Add(_se);

            var lbSe = new Label
            {
                Text = "秒",
                ForeColor = Theme.Sub,
                Font = Theme.F(13f, FontStyle.Regular),
                Bounds = new Rectangle(246, 86, 20, 20),
                BackColor = Theme.Bg
            };

            var hint = new Label
            {
                Text = "例：45 分 = 一节课；试半分钟就填 0 分 30 秒",
                ForeColor = Theme.Dim,
                Font = Theme.F(11.5f, FontStyle.Regular),
                Bounds = new Rectangle(20, 124, 284, 18),
                BackColor = Theme.Bg
            };

            var ok = new FlatButton { Text = "确定", Bounds = new Rectangle(180, 148, 60, 28), TextSize = 13f };
            var cancel = new TextButton { Text = "取消", Bounds = new Rectangle(246, 148, 54, 28) };
            ok.Click += (s, e) => Confirm();
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(lbl);
            Controls.Add(sub);
            Controls.Add(boxMi);
            Controls.Add(lbMi);
            Controls.Add(boxSe);
            Controls.Add(lbSe);
            Controls.Add(hint);
            Controls.Add(ok);
            Controls.Add(cancel);

            Shown += (s, e) => { _mi.Focus(); _mi.SelectAll(); };
        }

        private TextBox MakeBox(string text, int max)
        {
            var t = new TextBox
            {
                Text = text,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(17f, FontStyle.Bold),
                TextAlign = HorizontalAlignment.Center,
                Bounds = new Rectangle(14, 10, 64, 22),
                MaxLength = max
            };
            t.KeyPress += (s, e) =>
            {
                if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true;
            };
            t.Enter += (s, e) => t.SelectAll();
            t.MouseDown += (s, e) => t.SelectAll();
            t.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Confirm(); }
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
            return t;
        }

        private void Confirm()
        {
            int mi, se;
            int.TryParse(_mi.Text, out mi);
            int.TryParse(_se.Text, out se);
            if (mi < 0) mi = 0;
            if (se < 0) se = 0;
            if (mi > 180 || se > 59)
            {
                MessageBox.Show(this, "分钟填 0-180，秒填 0-59。", "提示");
                return;
            }
            int total = mi * 60 + se;
            if (total < 1)
            {
                MessageBox.Show(this, "至少设 1 秒。", "提示");
                return;
            }
            TotalSeconds = total;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // ============================ 闹钟弹窗 ============================
    internal class AlarmDialog : DarkDialog
    {
        public AlarmDialog(string timeText, string note) : this(timeText, note, "闹钟时间到了") { }

        public AlarmDialog(string timeText, string note, string title)
        {
            ClientSize = new Size(300, 176);

            var icon = new Label
            {
                Text = "🔔",
                Font = new Font("Segoe UI Emoji", 26f, FontStyle.Regular, GraphicsUnit.Pixel),
                ForeColor = Theme.TextColor,
                Bounds = new Rectangle(24, 22, 48, 40),
                BackColor = Theme.Bg
            };
            var lbl = new Label
            {
                Text = title,
                ForeColor = Theme.Sub,
                Font = Theme.F(13f, FontStyle.Regular),
                Bounds = new Rectangle(74, 22, 200, 20),
                BackColor = Theme.Bg
            };
            var time = new Label
            {
                Text = timeText,
                ForeColor = Theme.TextColor,
                Font = Theme.F(30f, FontStyle.Bold),
                Bounds = new Rectangle(74, 42, 200, 44),
                BackColor = Theme.Bg
            };
            var noteLbl = new Label
            {
                Text = string.IsNullOrEmpty(note) ? "" : note,
                ForeColor = Theme.Sub,
                Font = Theme.F(13f, FontStyle.Regular),
                Bounds = new Rectangle(26, 92, 250, 20),
                BackColor = Theme.Bg
            };
            var ok = new FlatButton { Text = "我知道了", Bounds = new Rectangle(74, 120, 130, 36), TextSize = 14f };
            ok.Click += (s, e) => Close();

            Controls.Add(icon);
            Controls.Add(lbl);
            Controls.Add(time);
            Controls.Add(noteLbl);
            Controls.Add(ok);

            Shown += (s, e) =>
            {
                try
                {
                    _player = Utility.CreateAlarmPlayer();
                    _player.PlayLooping();
                }
                catch
                {
                    try { SystemSounds.Exclamation.Play(); } catch { }
                }
            };
            FormClosed += (s, e) =>
            {
                try { if (_player != null) _player.Stop(); } catch { }
            };
        }

        private SoundPlayer _player;
    }

    internal static class Utility
    {
        // 内存里合成一段三声铃，用 SoundPlayer 播放，比 Console.Beep 可靠（笔记本/无声卡蜂鸣器时后者不出声）
        public static SoundPlayer CreateAlarmPlayer()
        {
            int rate = 44100;
            var pcm = new MemoryStream();

            void Note(double freq, int ms, double vol)
            {
                int n = rate * ms / 1000;
                int fade = Math.Max(1, rate / 250);
                for (int i = 0; i < n; i++)
                {
                    double env = 1.0;
                    if (i < fade) env = (double)i / fade;
                    else if (i > n - fade) env = (double)(n - i) / fade;
                    double v = Math.Sin(2 * Math.PI * freq * i / rate) * env * vol;
                    short s = (short)(v * 32000);
                    pcm.WriteByte((byte)(s & 0xFF));
                    pcm.WriteByte((byte)((s >> 8) & 0xFF));
                }
            }

            void Rest(int ms)
            {
                int n = rate * ms / 1000;
                for (int i = 0; i < n; i++) { pcm.WriteByte(0); pcm.WriteByte(0); }
            }

            for (int round = 0; round < 3; round++)
            {
                Note(988, 200, 0.42);
                Note(1319, 200, 0.42);
                Note(988, 260, 0.42);
                Rest(round == 2 ? 900 : 380);
            }

            byte[] data = pcm.ToArray();
            pcm.Dispose();

            var wav = new MemoryStream();
            var bw = new BinaryWriter(wav);
            bw.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
            bw.Write(36 + data.Length);
            bw.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
            bw.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            bw.Write(16);
            bw.Write((short)1);
            bw.Write((short)1);
            bw.Write(rate);
            bw.Write(rate * 2);
            bw.Write((short)2);
            bw.Write((short)16);
            bw.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
            bw.Write(data.Length);
            bw.Write(data);
            bw.Flush();
            wav.Position = 0;
            return new SoundPlayer(wav);
        }

        public static void BeepLoop()
        {
            var t = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        Console.Beep(880, 160);
                        Console.Beep(660, 160);
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        public static Image LoadIcon(string path, int size)
        {
            try
            {
                using (var ic = Icon.ExtractAssociatedIcon(path))
                {
                    if (ic == null) return null;
                    using (var bmp = ic.ToBitmap())
                        return new Bitmap(bmp, new Size(size, size));
                }
            }
            catch { return null; }
        }
    }

    // ============================ 主窗体 ============================
    public class Form1 : Form
    {
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HTCAPTION = 0x2;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private static readonly JsonSerializerOptions JsonOpt = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly List<TaskItem> _tasks = new List<TaskItem>();
        private readonly List<AlarmItem> _alarms = new List<AlarmItem>();
        private readonly List<QuickApp> _apps = new List<QuickApp>();
        private readonly List<HistoryItem> _history = new List<HistoryItem>();
        private AppConfig _cfg = new AppConfig();
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        private readonly string _dataDir;
        private readonly string _avatarFile;
        private readonly string _recDir;
        private Image _avatarImage;

        private Panel _titleBar;
        private PillButton _recBtn;
        private PillButton _btnLan;
        private PillButton _btnFish;
        // 手机投屏（内置 scrcpy，USB / 无线两种连法）
        private PillButton _btnPhone;
        private PhoneLinkForm _phone;
        private bool _fishBusy;
        private Image _lanIcon;
        private LanPanel _lanPanel;
        private LanService _lan;
        private bool _lanOn;
        private readonly Dictionary<string, ChatForm> _chats = new Dictionary<string, ChatForm>();
        private PillButton _btnSaveAs;
        private string _pendingFile;
        private Image _recIcon, _stopIcon;
        private Recorder _recorder;
        private bool _recording;
        private ToolTip _tip;
        private AvatarControl _avatar;
        private GlyphButton _btnMin, _btnClose, _btnFold;
        private WeatherCard _weather;
        private TabStrip _tabs;
        private Panel _host, _pageTasks, _pageAlarms, _pageCalendar, _pageCalc, _pageApps;

        private RoundInput _taskBox;
        private TextBox _taskInput;
        private Label _taskHint;
        private FocusSink _focusSink;
        private FlatButton _btnAddTask;
        private HintFlow _taskFlow;
        private FlatButton _lblStat;
        private FlatButton _btnHistory;
        private SegBar _taskFilter;
        private FlatButton _btnFocus;
        private System.Windows.Forms.Timer _focusTimer;

        // ---------------- 滚动通告（远程推送） ----------------
        // 程序版本号：发布新版时改这里，同时把 notice.json 里的 ver 也往上加
        private const string AppVer = "1.0.6";
        // 云端最新版 exe 的直链：每次发版往同一个地址覆盖上传即可。
        // 也可以不填这里，改在 notice.json 里加 "exe":"https://…/桌小强.exe" 字段，程序优先用它。
        // GitHub 的 releases/latest/download/ 是永久固定地址：只要每次发版的 asset 名固定为 Deskro.exe，
        // 不管发多少版本，这个 URL 永远指向最新版，不需要每次改地址。
        // 国内直连 GitHub 实测只有 100KB/s 左右，57MB 要八九分钟还容易断，所以加速镜像排前面。
        // 镜像会时好时坏，多留几条，前一条挂了自动退到下一条。
        private static readonly string[] UpdateExeUrls =
        {
            "https://gh-proxy.com/https://github.com/BH1HOE/Deskro/releases/latest/download/Deskro.exe",
            "https://hk.gh-proxy.com/https://github.com/BH1HOE/Deskro/releases/latest/download/Deskro.exe",
            "https://ghfast.top/https://github.com/BH1HOE/Deskro/releases/latest/download/Deskro.exe",
            "https://github.com/BH1HOE/Deskro/releases/latest/download/Deskro.exe"
        };
        private bool _updating;
        // 远程通告地址，按顺序尝试，前面失败就退到下一个
        private static readonly string[] NoticeUrls = new string[]
        {
            "https://raw.githubusercontent.com/BH1HOE/Deskro/main/notice.json",
            "https://cdn.jsdelivr.net/gh/BH1HOE/Deskro@main/notice.json"
        };
        private MarqueeBar _marquee;
        private System.Windows.Forms.Timer _noticeTimer;
        private bool _noticeOn;
        private string _noticeText = "";
        private string _noticeUrl = "";
        private int _focusTotal;
        private int _focusLeft;
        private ToggleChip _remindChip;
        private SegBar _taskPeriod;
        private MenuSelect _taskDayMenu;
        private TimeInput _taskTime;

        // 待办上下拖动排序
        private TaskRow _dragRow;
        private int _dragStartY;
        private int _dragFrom = -1;
        private int _dropAt = -1;
        private bool _dragMoved;

        private TimeInput _alarmTime;
        private RoundInput _alarmTextBox;
        private TextBox _alarmText;
        private SegBar _segMode;
        private MenuSelect _alarmMonthMenu;
        private DayToggle[] _dayToggles;
        private FlatButton _btnAddAlarm;
        private HintFlow _alarmFlow;

        private CalendarView _calendar;
        private Label _calHint;

        private CalcDisplay _calcDisplay;
        private readonly FlatButton[] _calcKeys = new FlatButton[20];
        private string _calcExpr = "";
        private bool _calcFresh = true;

        private AppDropPanel _appFlow;

        private System.Windows.Forms.Timer _clockTimer, _weatherTimer;
        private DateTime _minuteKey = DateTime.MinValue;
        private readonly HashSet<string> _fired = new HashSet<string>();

        private int _expandedHeight = 760;   // 打开就是个瘦高条：窄一点、高一点，一屏装下更多待办
        private bool _collapsed;
        private bool _ready;

        // 胶囊折叠：收起来后仍是「头像 + 上下两排按钮」，只是下面内容全藏起来
        private const int CapH = TitleH + 16;   // 64 顶栏 + 上下各 8 的边框带
        private const int CapPad = 10;    // 左右上下留白，和窗口圆角一致
        private Label _capsuleInfo;

        // 展开时顶栏排成上下两排：24 + 4 + 24 = 52，头像放大到和这两排一样高、上下齐平
        private const int PillH = 24;
        private const int PillRowGap = 4;
        private const int PillBlockH = PillH * 2 + PillRowGap;
        private const int CapTop = 6;
        private const int TitleH = PillBlockH + CapTop * 2;   // 64
        private const int BodyTop = 74;                       // 顶栏下方内容的起始 y

        private static int _pill4W;
        // 胶囊只要放得下四个字就够窄了：按字体量一遍再加左右内边距
        private static int Pill4W()
        {
            if (_pill4W > 0) return _pill4W;
            try
            {
                using (var f = Theme.F(12f, FontStyle.Regular))
                    _pill4W = TextRenderer.MeasureText("快速录音", f).Width + 14;
            }
            catch { _pill4W = 60; }
            if (_pill4W < 52) _pill4W = 52;
            return _pill4W;
        }

        // 窗口最瘦宽度：放得下 头像 + 两列四字胶囊 + 右侧三颗按钮，同时不让待办第二行挤到一起
        private static int MinWinW()
        {
            int need = 2 + PillBlockH + 8 + Pill4W() * 2 + 6 + 12 + 92 + 16;
            return Math.Max(336, need);
        }

        // 桌面贴纸（半透明小窗，把待办钉在桌面）
        private StickerForm _sticker;

        public Form1()
        {
            _dataDir = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(_dataDir);
            _avatarFile = Path.Combine(_dataDir, "avatar.png");
            _recDir = Path.Combine(AppContext.BaseDirectory, "录音");

            BuildUi();
            // 点空白处时把焦点从待办输入框移走，占位提示才会重新出现
            _focusSink = new FocusSink();
            Controls.Add(_focusSink);
            HookFocusClear(this);
            LoadConfig();
            LoadTasks();
            LoadAlarms();
            LoadApps();
            LoadHistory();
            LoadAvatar();
            LoadRecordIcons();
            ApplyGeometry();

            RenderTasks();
            RenderAlarms();
            RenderCalendar();
            RenderApps();
            LayoutUi();
            _ready = true;

            InitNotice();
            ThreadPool.QueueUserWorkItem(_ => CleanupAfterUpdate());
            RefreshFocusLabel();
            if (_cfg.Sticker)
            {
                try { ShowSticker(); } catch { }
            }
            if (_cfg.Pet)
            {
                try { ApplyPet(); } catch { }
            }

            _clockTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _clockTimer.Tick += (s, e) => CheckAlarms();
            _clockTimer.Start();

            _weatherTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };
            _weatherTimer.Tick += (s, e) => { var unused = RefreshWeatherAsync(false); };
            _weatherTimer.Start();

            Shown += (s, e) => { LayoutUi(); var unused = RefreshWeatherAsync(false); };
            FormClosing += (s, e) =>
            {
                // 正在录音时直接关窗口，也先把录音存下来
                if (_recording)
                {
                    try { _pendingFile = _recorder.Stop(_pendingDir); } catch { }
                    _recording = false;
                }
                if (_focusTimer != null) _focusTimer.Stop();
                if (_noticeTimer != null) _noticeTimer.Stop();
                if (_marquee != null) _marquee.Stop();
                if (_lan != null) _lan.Stop();
                CallHub.Shutdown();
                VideoHub.Shutdown();
                foreach (var kv in _chats.ToList())
                {
                    try { if (kv.Value != null && !kv.Value.IsDisposed) kv.Value.Close(); } catch { }
                }
                _chats.Clear();
                if (_sticker != null && !_sticker.IsDisposed) _sticker.Close();
                if (_pet != null && !_pet.IsDisposed) _pet.Close();
                // 投屏窗口没有 Owner，主程序退出时得自己收掉，不然 scrcpy 会留在后台
                try { if (_phone != null && !_phone.IsDisposed) _phone.Close(); } catch { }
                SettlePendingFile();
                // 在线升级换代时 exe 已被改名，运行时再去加载没用到过的程序集会失败，
                // 所以升级路径在上游已经存过盘，这里不再重复保存，也不让保存异常冒到退出流程
                if (!_updating) { try { SaveAll(); } catch { } }
            };
        }

        // ---------------- 界面 ----------------
        private void BuildUi()
        {
            Text = "桌小强";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AppIcon.Apply(this);
            BackColor = Theme.Bg;
            ClientSize = new Size(MinWinW(), _expandedHeight);
            MinimumSize = new Size(MinWinW(), 460);
            DoubleBuffered = true;
            Font = Theme.FR(15f);

            _titleBar = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(8, 8, 384, 40) };
            _titleBar.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
            };
            _titleBar.MouseDoubleClick += (s, e) => ToggleCollapse();
            // 收成胶囊后，点一下标题栏空白处也展开
            _titleBar.Click += (s, e) => { if (_collapsed) ToggleCollapse(); };
            Controls.Add(_titleBar);

            // 左上角还是头像，但点它是「设置」入口
            _avatar = new AvatarControl { Bounds = new Rectangle(2, 2, 28, 28) };
            _tip = new ToolTip { InitialDelay = 200, ReshowDelay = 100 };
            _tip.SetToolTip(_avatar, "设置");
            _avatar.AvatarClicked += (s, e) => OpenSettings();
            _titleBar.Controls.Add(_avatar);

            // 头像右边：文字小胶囊「快速录音」
            _recBtn = new PillButton { Text = "快速录音", Bounds = new Rectangle(44, 12, 62, 24) };
            _tip.SetToolTip(_recBtn, "开始录音");
            _recBtn.Click += (s, e) => ToggleRecord();
            _titleBar.Controls.Add(_recBtn);

            // 录音旁边的「内部通讯」胶囊，点开走局域网互传
            _btnLan = new PillButton { Text = "内部通讯", Bounds = new Rectangle(110, 12, 62, 24) };
            _tip.SetToolTip(_btnLan, "开始通讯");
            _btnLan.Click += (s, e) => ToggleLan();
            _titleBar.Controls.Add(_btnLan);

            // 「内部通讯」右边是「手机连接」：数据线或同一 WiFi 连安卓手机，电脑上看手机画面、鼠标键盘直接控
            _btnPhone = new PillButton { Text = "手机连接", Bounds = new Rectangle(174, 12, 62, 24) };
            _tip.SetToolTip(_btnPhone, "手机连接 · USB / 无线");
            _btnPhone.Click += (s, e) => OpenPhone();
            _titleBar.Controls.Add(_btnPhone);

            // 最右边的「摸鱼时间」胶囊：一键打开 MyDouyin（抖音 / 红果短剧）
            _btnFish = new PillButton { Text = "摸鱼时间", Bounds = new Rectangle(238, 12, 62, 24) };
            _tip.SetToolTip(_btnFish, "抖音 · 红果短剧");
            _btnFish.Click += (s, e) => LaunchFish();
            _titleBar.Controls.Add(_btnFish);

            // 录完之后顶掉「快速录音」那颗胶囊的「保存录音」
            _btnSaveAs = new PillButton { Text = "保存录音", Bounds = new Rectangle(44, 12, 62, 24), Visible = false };
            _btnSaveAs.Click += (s, e) => SaveRecordingAs();
            _tip.SetToolTip(_btnSaveAs, "保存到指定位置");
            _titleBar.Controls.Add(_btnSaveAs);

            // 收成胶囊时显示的一行信息
            _capsuleInfo = new Label
            {
                AutoSize = false,
                BackColor = Color.Transparent,
                ForeColor = Theme.Sub,
                Font = Theme.F(15f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,          // 胶囊被两颗药丸挤窄了，放不下就省略号，不要硬切半个字
                Bounds = new Rectangle(66, CapPad, 190, 28),
                Visible = false,
                Cursor = Cursors.Hand
            };
            _capsuleInfo.Click += (s, e) => { if (_collapsed) ToggleCollapse(); };
            _tip.SetToolTip(_capsuleInfo, "点一下展开");
            _titleBar.Controls.Add(_capsuleInfo);

            _btnFold = new GlyphButton { Glyph = "▾", GlyphSize = 13f, GlyphColor = Theme.Sub, Bounds = new Rectangle(264, 10, 26, 26) };
            _btnMin = new GlyphButton { Glyph = "—", GlyphSize = 13f, Bounds = new Rectangle(328, 10, 26, 26) };
            _btnClose = new GlyphButton { Glyph = "×", GlyphSize = 17f, Bounds = new Rectangle(360, 10, 26, 26) };
            _tip.SetToolTip(_btnFold, "收成胶囊");
            _btnFold.Click += (s, e) => ToggleCollapse();
            _btnMin.Click += (s, e) => { WindowState = FormWindowState.Minimized; };
            _btnClose.Click += (s, e) => Close();
            _titleBar.Controls.Add(_btnFold);
            _titleBar.Controls.Add(_btnMin);
            _titleBar.Controls.Add(_btnClose);

            _weather = new WeatherCard { Bounds = new Rectangle(12, 50, 376, 94) };
            _weather.CardClicked += (s, e) => ChangeCity();
            Controls.Add(_weather);

            // 同一个位置的局域网栏，点「内部通讯」后顶掉天气栏
            _lanPanel = new LanPanel { Bounds = new Rectangle(12, 50, 376, 94), Visible = false };
            _lanPanel.RefreshClicked += () => RefreshLan();
            _lanPanel.PeerClicked += (p) => OpenLanChat(p);
            _tip.SetToolTip(_lanPanel.RefreshButton, "刷新在线列表");
            Controls.Add(_lanPanel);

            _marquee = new MarqueeBar { Bounds = new Rectangle(12, 50, 376, 22), Visible = false };
            Controls.Add(_marquee);

            _tabs = new TabStrip { Bounds = new Rectangle(12, 152, 376, 34) };
            _tabs.Items = new string[] { "待办", "闹钟", "日历", "计算器", "快捷应用" };
            _tabs.SelectionChanged += (s, e) => SwitchPage(_tabs.SelectedIndex);
            Controls.Add(_tabs);

            _host = new Panel { BackColor = Theme.Bg, Bounds = new Rectangle(8, 192, 384, 422) };
            Controls.Add(_host);

            BuildPageTasks();
            BuildPageAlarms();
            BuildPageCalendar();
            BuildPageCalc();
            BuildPageApps();

            _host.Controls.Add(_pageTasks);
            _host.Controls.Add(_pageAlarms);
            _host.Controls.Add(_pageCalendar);
            _host.Controls.Add(_pageCalc);
            _host.Controls.Add(_pageApps);
            SwitchPage(0);
            LayoutUi();
        }

        private void BuildPageTasks()
        {
            _pageTasks = new Panel { BackColor = Theme.Bg, Dock = DockStyle.Fill };

            _taskBox = new RoundInput { Bounds = new Rectangle(12, 2, 328, 38) };
            _taskInput = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 9, 300, 20)
            };
            _taskInput.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) AddTask(); };
            _taskBox.Controls.Add(_taskInput);

            // 空框且没聚焦时显示灰色提示文字，点进来就消失
            _taskHint = new Label
            {
                AutoSize = false,
                Text = "这里输入待办内容。。。",
                ForeColor = Theme.Dim,
                BackColor = Theme.Card,
                Font = Theme.F(15f, FontStyle.Regular),
                Bounds = new Rectangle(14, 10, 300, 20),
                TextAlign = ContentAlignment.MiddleLeft,
                Cursor = Cursors.IBeam
            };
            _taskHint.Click += (s, e) => _taskInput.Focus();
            _taskInput.TextChanged += (s, e) => ApplyTaskHint();
            _taskInput.GotFocus += (s, e) => ApplyTaskHint();
            _taskInput.LostFocus += (s, e) => ApplyTaskHint();
            _taskBox.Controls.Add(_taskHint);
            _taskHint.BringToFront();
            ApplyTaskHint();
            _pageTasks.Controls.Add(_taskBox);

            _btnAddTask = new FlatButton { Text = "＋", Bounds = new Rectangle(348, 2, 40, 38), TextSize = 20f };
            _btnAddTask.Click += (s, e) => AddTask();
            _pageTasks.Controls.Add(_btnAddTask);

            // 第二行：每周 / 每月 → 周几 / 几号（下拉菜单）→ 时间 → 提醒
            _taskPeriod = new SegBar { Items = new[] { "每周", "每月" }, SelectedIndex = 0, Bounds = new Rectangle(12, 44, 96, 26) };
            _pageTasks.Controls.Add(_taskPeriod);

            _taskDayMenu = new MenuSelect { Placeholder = "周几", Bounds = new Rectangle(114, 44, 74, 26) };
            _taskPeriod.Changed += (s, e) => ResetTaskDayMenu();
            ResetTaskDayMenu();
            _pageTasks.Controls.Add(_taskDayMenu);

            _taskTime = new TimeInput { Bounds = new Rectangle(194, 44, 64, 26) };
            _taskTime.SetTime(9, 0);
            _pageTasks.Controls.Add(_taskTime);

            _remindChip = new ToggleChip { Caption = "提醒", Bounds = new Rectangle(268, 44, 60, 26) };
            _pageTasks.Controls.Add(_remindChip);

            _taskFlow = new HintFlow
            {
                Bounds = new Rectangle(8, 108, 384, 276),
                Hint = "输入内容回车即可添加；选好周几/几号和提醒，可顺手设成定时提醒；点一条待办能改内容"
            };
            _pageTasks.Controls.Add(_taskFlow);

            // 筛选：全部 / 未完成 / 已完成 / 重要（高优先级）
            _taskFilter = new SegBar
            {
                Items = new[] { "全部", "未完成", "已完成", "重要" },
                SelectedIndex = 0,
                Bounds = new Rectangle(12, 78, 336, 24)
            };
            _taskFilter.Changed += (s, e) => RenderTasks();
            _pageTasks.Controls.Add(_taskFilter);

            _lblStat = new FlatButton
            {
                Text = "完成 0/0",
                Bounds = new Rectangle(14, 360, 96, 30),
                TextSize = 11f,
                Cursor = Cursors.Hand
            };
            _lblStat.Click += (s, e) => ShowStats();
            _pageTasks.Controls.Add(_lblStat);

            _btnFocus = new FlatButton { Text = "计时器 10:00", Bounds = new Rectangle(140, 356, 92, 30), TextSize = 11f };
            _btnFocus.Click += (s, e) => ToggleFocus();
            _btnFocus.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowTimerSetup(); };
            _btnFocus.Cursor = Cursors.Hand;
            _pageTasks.Controls.Add(_btnFocus);

            _btnHistory = new FlatButton { Text = "待办记录", Bounds = new Rectangle(232, 356, 116, 30), TextSize = 11f };
            _btnHistory.Click += (s, e) => ShowHistory();
            _pageTasks.Controls.Add(_btnHistory);
        }

        // 每周 ⇄ 每月 时切换下拉菜单的选项
        private void ResetTaskDayMenu()
        {
            if (_taskDayMenu == null) return;
            if (_taskPeriod != null && _taskPeriod.SelectedIndex == 1)
            {
                var arr = new string[31];
                for (int i = 0; i < 31; i++) arr[i] = (i + 1) + "号";
                _taskDayMenu.Items = arr;
                _taskDayMenu.Placeholder = "几号";
            }
            else
            {
                var arr = new string[7];
                for (int i = 0; i < 7; i++) arr[i] = "周" + AlarmRow.DayNames[i];
                _taskDayMenu.Items = arr;
                _taskDayMenu.Placeholder = "周几";
            }
            _taskDayMenu.SelectedIndex = -1;
            _taskDayMenu.Invalidate();
        }

        private void BuildPageAlarms()
        {
            _pageAlarms = new Panel { BackColor = Theme.Bg, Dock = DockStyle.Fill, Visible = false };

            _alarmTime = new TimeInput { Bounds = new Rectangle(12, 2, 96, 38) };
            _alarmTime.SetTime(8, 30);
            _pageAlarms.Controls.Add(_alarmTime);

            _alarmTextBox = new RoundInput { Bounds = new Rectangle(112, 2, 128, 38) };
            _alarmText = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.TextColor,
                Font = Theme.F(14f, FontStyle.Regular),
                Bounds = new Rectangle(10, 10, 104, 20)
            };
            _alarmTextBox.Controls.Add(_alarmText);
            _pageAlarms.Controls.Add(_alarmTextBox);

            _segMode = new SegBar
            {
                Items = new[] { "一次", "每天", "每周", "每月" },
                Bounds = new Rectangle(12, 46, 248, 30)
            };
            _segMode.Changed += (s, e) => RelayoutAlarmUi();
            _pageAlarms.Controls.Add(_segMode);

            var monthItems = new string[31];
            for (int i = 0; i < 31; i++) monthItems[i] = (i + 1) + "号";
            _alarmMonthMenu = new MenuSelect
            {
                Items = monthItems,
                Placeholder = "几号",
                Visible = false,
                Bounds = new Rectangle(12, 82, 96, 26)
            };
            _pageAlarms.Controls.Add(_alarmMonthMenu);

            _dayToggles = new DayToggle[7];
            for (int i = 0; i < 7; i++)
            {
                var dt = new DayToggle { Caption = AlarmRow.DayNames[i], Visible = false, Bounds = new Rectangle(12 + i * 44, 82, 40, 26) };
                _dayToggles[i] = dt;
                _pageAlarms.Controls.Add(dt);
            }

            _btnAddAlarm = new FlatButton { Text = "＋", Bounds = new Rectangle(348, 2, 40, 38), TextSize = 20f };
            _btnAddAlarm.Click += (s, e) => AddAlarm();
            _pageAlarms.Controls.Add(_btnAddAlarm);

            _alarmFlow = new HintFlow
            {
                Bounds = new Rectangle(8, 84, 384, 340),
                Hint = "上面填时间和文字，点 ＋ 添加闹钟"
            };
            _pageAlarms.Controls.Add(_alarmFlow);
        }

        // 闹钟输入区：一次 / 每天 / 每周（每周时多一行星期）
        private void RelayoutAlarmUi() { RelayoutAlarmUi(_host.Width, _host.Height); }

        private void RelayoutAlarmUi(int hw, int hh)
        {
            if (_segMode == null || _alarmFlow == null) return;

            _alarmTextBox.Left = 112;
            _alarmTextBox.Width = Math.Max(40, (hw - 52 - 8) - 112);
            _alarmText.Width = Math.Max(10, _alarmTextBox.Width - 20);
            _segMode.Width = Math.Min(248, Math.Max(160, hw - 24));

            bool weekly = _segMode.SelectedIndex == 2;
            bool monthly = _segMode.SelectedIndex == 3;
            if (_alarmMonthMenu != null) _alarmMonthMenu.Visible = monthly;
            int gap = 4;
            int total = Math.Max(140, hw - 24);
            int wEach = (total - gap * 6) / 7;
            for (int i = 0; i < 7; i++)
            {
                _dayToggles[i].Visible = weekly;
                _dayToggles[i].Bounds = new Rectangle(12 + i * (wEach + gap), 82, wEach, 26);
            }

            int top = (weekly || monthly) ? 118 : 84;
            _alarmFlow.Bounds = new Rectangle(8, top, Math.Max(120, hw - 16), Math.Max(60, hh - top - 8));
        }

        private void BuildPageCalendar()
        {
            _pageCalendar = new Panel { BackColor = Theme.Bg, Dock = DockStyle.Fill, Visible = false };

            _calendar = new CalendarView { Bounds = new Rectangle(10, 0, 380, 400) };
            _calendar.DayClicked += (d) => OnDayClicked(d);
            _calendar.MonthChanged += () => RenderCalendar();
            _pageCalendar.Controls.Add(_calendar);

            _calHint = new Label
            {
                Text = "点日期就能加待办，还能顺手设个提醒",
                ForeColor = Theme.Dim,
                Font = Theme.F(12f, FontStyle.Regular),
                Bounds = new Rectangle(12, 396, 376, 18),
                BackColor = Theme.Bg
            };
            _pageCalendar.Controls.Add(_calHint);
        }

        private void BuildPageCalc()
        {
            _pageCalc = new Panel { BackColor = Theme.Bg, Dock = DockStyle.Fill, Visible = false };

            _calcDisplay = new CalcDisplay { Bounds = new Rectangle(12, 2, 376, 68) };
            _pageCalc.Controls.Add(_calcDisplay);

            string[] keys = { "C", "⌫", "%", "÷", "7", "8", "9", "×", "4", "5", "6", "−", "1", "2", "3", "+", "±", "0", ".", "=" };
            for (int i = 0; i < keys.Length; i++)
            {
                int col = i % 4;
                int row = i / 4;
                string k = keys[i];
                var b = new FlatButton
                {
                    Text = k,
                    Bounds = new Rectangle(12 + col * 96, 80 + row * 58, 88, 50),
                    TextSize = 18f
                };
                if (k == "=")
                {
                    b.FillColor = Theme.Accent;
                    b.TextColor = Color.White;
                }
                else if (k == "C" || k == "⌫" || k == "%" || k == "±")
                {
                    b.FillColor = Theme.Card;
                    b.TextColor = Theme.Sub;
                }
                else if (k == "÷" || k == "×" || k == "−" || k == "+")
                {
                    b.FillColor = Theme.CardHi;
                    b.TextColor = Theme.TextColor;
                }
                else
                {
                    b.FillColor = Theme.Card;
                    b.TextColor = Theme.TextColor;
                }
                b.Click += (s, e) => CalcKey(((FlatButton)s).Text);
                _pageCalc.Controls.Add(b);
                _calcKeys[i] = b;
            }
        }

        private void BuildPageApps()
        {
            _pageApps = new Panel { BackColor = Theme.Bg, Dock = DockStyle.Fill, Visible = false };

            _appFlow = new AppDropPanel { Bounds = new Rectangle(8, 2, 384, 396) };
            _appFlow.DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
                else if (e.Data.GetDataPresent(typeof(AppTile))) e.Effect = DragDropEffects.Move;
                else e.Effect = DragDropEffects.None;
            };
            _appFlow.DragOver += (s, e) =>
            {
                if (!e.Data.GetDataPresent(typeof(AppTile))) return;
                e.Effect = DragDropEffects.Move;
                int idx = AppIndexAt(_appFlow.PointToClient(Cursor.Position));
                if (_appFlow.InsertIndex != idx) { _appFlow.InsertIndex = idx; _appFlow.Invalidate(); }
            };
            _appFlow.DragLeave += (s, e) => { _appFlow.InsertIndex = -1; _appFlow.Invalidate(); };
            _appFlow.DragDrop += (s, e) =>
            {
                _appFlow.InsertIndex = -1;
                _appFlow.Invalidate();

                var tile = e.Data.GetData(typeof(AppTile)) as AppTile;
                if (tile != null && tile.Item != null)
                {
                    MoveApp(tile.Item, AppIndexAt(_appFlow.PointToClient(Cursor.Position)));
                    return;
                }

                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                foreach (var f in files) AddApp(f);
            };
            _pageApps.Controls.Add(_appFlow);
        }

        private void SwitchPage(int index)
        {
            _pageTasks.Visible = index == 0;
            _pageAlarms.Visible = index == 1;
            _pageCalendar.Visible = index == 2;
            _pageCalc.Visible = index == 3;
            _pageApps.Visible = index == 4;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x02000000; // WS_EX_COMPOSITED：整窗离屏合成，拖动缩放时不再残留旧画面
                // 无边框窗口默认是 WS_POPUP，任务栏按钮只有「恢复」没有「再点一次最小化」。
                // 补上最小化框与系统菜单样式位，恢复标准窗口的任务栏切换行为（外观仍是自绘无边框）。
                cp.Style |= 0x00020000;   // WS_MINIMIZEBOX
                cp.Style |= 0x00080000;   // WS_SYSMENU
                // 只有带 WS_THICKFRAME，系统才会按 WM_NCHITTEST 返回的边缘码真正拖动缩放；
                // 这个样式会带来 8px 非客户区，配合下面的 WM_NCCALCSIZE 处理让客户区仍铺满整窗。
                cp.Style |= 0x00040000;   // WS_THICKFRAME
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // 为了能拖动缩放，窗口带了 WS_THICKFRAME。副作用是 Windows 偶尔会在
            // 拖边、抢焦点这些时刻把系统的标题栏和粗边框画出来。这里让 DWM 完全不渲染
            // 非客户区，外观只留自绘的那一层。
            try
            {
                int disabled = 1; // DWMNCRP_DISABLED
                DwmSetWindowAttribute(Handle, 2 /*DWMWA_NCRENDERING_POLICY*/, ref disabled, sizeof(int));
            }
            catch { }
        }

        protected override void OnResize(EventArgs e)
        {
            SuspendLayout();
            base.OnResize(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 10))
                Region = new Region(p);
            if (_ready) LayoutUi();
            ResumeLayout(false);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 10, 1f);

            // 右下角拖动提示（收成胶囊时不画）
            if (!_collapsed)
            {
                using (var pen = new Pen(Theme.Dim, 1.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, Width - 14, Height - 6, Width - 6, Height - 14);
                    g.DrawLine(pen, Width - 10, Height - 6, Width - 6, Height - 10);
                }
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84;
            const int WM_NCCALCSIZE = 0x83;
            const int WM_NCPAINT = 0x85;
            const int WM_NCACTIVATE = 0x86;
            // 系统画的非客户区一律丢掉：标题栏、粗边框都不让它出现
            if (m.Msg == WM_NCPAINT)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_NCACTIVATE)
            {
                m.Result = (IntPtr)1;
                return;
            }
            // 加了 WS_THICKFRAME 后系统会算 8px 非客户区，这里直接放行整块矩形，
            // 让客户区依旧铺满整个窗口，界面布局尺寸不变。
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal && !_collapsed)
            {
                base.WndProc(ref m);
                if ((int)m.Result == 1)
                {
                    int lp = m.LParam.ToInt32();
                    var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                    const int g = 8;
                    bool left = p.X < g;
                    bool right = p.X > ClientSize.Width - g;
                    bool top = p.Y < g;
                    bool bottom = p.Y > ClientSize.Height - g;

                    int hit = 0;
                    if (top && left) hit = 13;
                    else if (top && right) hit = 14;
                    else if (bottom && left) hit = 16;
                    else if (bottom && right) hit = 17;
                    else if (left) hit = 10;
                    else if (right) hit = 11;
                    else if (top) hit = 12;
                    else if (bottom) hit = 15;

                    if (hit != 0) m.Result = (IntPtr)hit;
                }
                return;
            }
            base.WndProc(ref m);
        }

        // ---------------- 自适应布局 ----------------
        private void LayoutUi()
        {
            if (_titleBar == null || _weather == null) return;

            int w = ClientSize.Width;
            int h = ClientSize.Height;

            // 四边各留 8px 给窗体的缩放热区，控件都往里缩，避免盖住边框
            const int edge = 8;
            int hw = Math.Max(120, w - edge * 2);

            // 通告条存在时整块内容下移 28px
            const int mqH = 22;
            int mqTop = BodyTop;
            if (_marquee != null) _marquee.Visible = _noticeOn && !_collapsed;
            if (_lanPanel != null) _lanPanel.Visible = _lanOn && !_collapsed;
            bool hasNotice = _noticeOn && _marquee != null;
            int shift = hasNotice ? mqH + 6 : 0;
            int hostTop = BodyTop + 142 + shift;
            int hh = Math.Max(80, h - hostTop - edge);

            // 顶栏：不管是展开还是收成胶囊，都是「头像 + 上下两排按钮」这一套，只是胶囊宽度就是窗口宽度
            int barH = _collapsed ? Math.Max(24, h - edge * 2) : TitleH;
            _titleBar.Bounds = new Rectangle(edge, edge, hw, barH);
            int ax = CapPad - edge;
            int by = (barH - 26) / 2;
            // 头像直径 = 两排按钮的总高，左上角齐平
            _avatar.Bounds = new Rectangle(ax, CapTop, PillBlockH, PillBlockH);
            int bx = ax + PillBlockH + 8;                       // 按钮区左边界
            const int colGap = 6;
            int colW = Pill4W();                                // 胶囊只留四个字的宽度
            int c1 = bx, c2 = bx + colW + colGap;
            int r1 = CapTop, r2 = CapTop + PillH + PillRowGap;
            if (_recBtn != null) { _recBtn.Visible = _btnSaveAs == null || !_btnSaveAs.Visible; _recBtn.Bounds = new Rectangle(c1, r1, colW, PillH); }
            if (_btnLan != null) { _btnLan.Visible = true; _btnLan.Bounds = new Rectangle(c2, r1, colW, PillH); }
            if (_btnPhone != null)
            {
                _btnPhone.Bounds = new Rectangle(c1, r2, colW, PillH);
                _btnPhone.Visible = true;
            }
            if (_btnFish != null) { _btnFish.Bounds = new Rectangle(c2, r2, colW, PillH); _btnFish.Visible = true; }
            // 录完之后「保存录音」顶掉的是第一排「快速录音」的格子，不再占用第二排「手机连接」
            if (_btnSaveAs != null) _btnSaveAs.Bounds = new Rectangle(c1, r1, colW, PillH);
            if (_capsuleInfo != null) _capsuleInfo.Bounds = new Rectangle(c1, CapTop, Math.Max(60, hw - c1 - 136), 28);
            if (_btnFold != null) _btnFold.Location = new Point(hw - 92, by);
            _btnMin.Location = new Point(hw - 60, by);
            _btnClose.Location = new Point(hw - 28, by);

            if (_collapsed) return;   // 收起时其余页面都不可见，不必再算

            if (_marquee != null)
                _marquee.Bounds = new Rectangle(12, mqTop, Math.Max(120, w - 24), mqH);

            _weather.Bounds = new Rectangle(12, BodyTop + shift, Math.Max(120, w - 24), 94);
            if (_lanPanel != null) _lanPanel.Bounds = new Rectangle(12, BodyTop + shift, Math.Max(120, w - 24), 94);
            _tabs.Bounds = new Rectangle(12, BodyTop + 102 + shift, Math.Max(120, w - 24), 34);
            _host.Bounds = new Rectangle(edge, hostTop, hw, hh);

            // 待办
            int boxW = Math.Max(120, hw - 72);
            _taskBox.Width = boxW;
            _taskInput.Width = Math.Max(60, boxW - 28);
            _btnAddTask.Left = hw - 52;
            // 第二行：每周/每月 → 周几/几号 → 时间 → 提醒
            int chipW = 76, timeW = 62, menuW = 72, gapD = 6;
            int rightEdge = hw - 12;
            _remindChip.Bounds = new Rectangle(rightEdge - chipW, 44, chipW, 26);
            _taskTime.Bounds = new Rectangle(_remindChip.Left - gapD - timeW, 44, timeW, 26);
            _taskDayMenu.Bounds = new Rectangle(_taskTime.Left - gapD - menuW, 44, menuW, 26);
            int segW = Math.Max(72, _taskDayMenu.Left - gapD - 12);
            _taskPeriod.Bounds = new Rectangle(12, 44, Math.Min(segW, 100), 26);
            _taskFlow.Bounds = new Rectangle(8, 108, Math.Max(120, hw - 16), Math.Max(60, hh - 170));
            if (_taskFilter != null)
                _taskFilter.Bounds = new Rectangle(12, 78, Math.Max(120, hw - 24), 24);

            // 底部一排三格，三等分：完成次数 / 计时器 / 待办记录，统一蓝底图形
            int statGap = 8;
            int statW = Math.Max(60, (hw - 24 - statGap * 2) / 3);
            int statY = hh - 58;
            _lblStat.Bounds = new Rectangle(12, statY, statW, 30);
            if (_btnFocus != null) _btnFocus.Bounds = new Rectangle(12 + statW + statGap, statY, statW, 30);
            _btnHistory.Bounds = new Rectangle(12 + (statW + statGap) * 2, statY, statW, 30);

            // 闹钟
            _btnAddAlarm.Left = hw - 52;
            RelayoutAlarmUi(hw, hh);

            // 日历
            _calendar.Bounds = new Rectangle(10, 0, Math.Max(160, hw - 20), Math.Max(180, hh - 32));
            _calHint.Top = hh - 26;
            _calHint.Width = Math.Max(120, hw - 24);

            // 计算器
            int cw = Math.Max(200, hw - 24);
            _calcDisplay.Bounds = new Rectangle(12, 2, cw, 68);
            int bw = Math.Max(40, (cw - 24) / 4);
            int bh = Math.Max(32, Math.Min(72, (hh - 88 - 4 * 8) / 5));
            for (int i = 0; i < _calcKeys.Length; i++)
            {
                if (_calcKeys[i] == null) continue;
                int col = i % 4;
                int row = i / 4;
                _calcKeys[i].Bounds = new Rectangle(12 + col * (bw + 8), 80 + row * (bh + 8), bw, bh);
            }

            // 快捷应用：面板左右与上面天气卡对齐（天气卡是 12 ~ w-12）
            _appFlow.Bounds = new Rectangle(4, 2, Math.Max(120, hw - 8), Math.Max(80, hh - 12));
            _appFlow.TileLayout();

            ReflowRows();
        }

        private void ReflowRows()
        {
            if (_taskFlow == null || _alarmFlow == null) return;

            int w1 = Math.Max(140, _taskFlow.ClientSize.Width - 22);
            foreach (Control c in _taskFlow.Controls) c.Width = w1;

            int w2 = Math.Max(140, _alarmFlow.ClientSize.Width - 22);
            foreach (Control c in _alarmFlow.Controls) c.Width = w2;
        }

        // ---------------- 局域网互传 ----------------
        private void ToggleLan()
        {
            if (_lanOn)
            {
                _lanOn = false;
                _weather.Visible = true;
                if (_lanPanel != null) _lanPanel.Visible = false;
                LayoutUi();
                Invalidate(true);
                return;
            }

            // 第一次用先起个名字，同一网段的人看到的就是它
            if (string.IsNullOrWhiteSpace(_cfg.LanNick))
            {
                string def = Environment.MachineName;
                if (def.Length > 12) def = def.Substring(0, 12);
                string nick;
                var dlg = new PromptDialog("设个昵称", "同一局域网内，别人看到的就是这个名字", def);
                try { nick = dlg.ShowDialog(this); }
                finally { try { dlg.Dispose(); } catch { } }

                if (string.IsNullOrWhiteSpace(nick)) return;
                _cfg.LanNick = nick.Trim();
                SaveConfig();
            }

            // 点开内部通讯就把要用的权限一次打通：摄像头、麦克风的隐私开关，防火墙放行
            Perms.EnsureAll();

            if (_lan == null)
            {
                ChatStore.Init(_dataDir);
                _lan = new LanService(_cfg.LanNick, _avatarImage, _dataDir);
                _lan.Changed += () =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(RefreshLanList));
                    }
                    catch { }
                };
                _lan.Incoming += (peer, msg) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => OnLanMessage(peer, msg)));
                    }
                    catch { }
                };
                // 传文件：开始／进度／失败，都直接刷到对应聊天窗里
                _lan.FileStart += (peer, msg) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => OnLanFileStart(peer, msg)));
                    }
                    catch { }
                };
                _lan.FileProgress += (peer, msg) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => OnLanFileTick(peer, msg)));
                    }
                    catch { }
                };
                _lan.FileFailed += (peer, msg, why) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => OnLanFileFail(peer, msg, why)));
                    }
                    catch { }
                };

                _lan.Accepter = (peer, fname, size) =>
                {
                    Func<bool> ask = () => MessageBox.Show(this,
                        "「" + peer.Name + "」想给你发文件：\r\n\r\n" + fname + "\r\n大小 " + ChatView.SizeText(size) +
                        "\r\n\r\n接收吗？", "内部通讯", MessageBoxButtons.OKCancel) == DialogResult.OK;
                    try
                    {
                        if (InvokeRequired) return (bool)Invoke(ask);
                        return ask();
                    }
                    catch { return false; }
                };

                // 语音通话信令（来电 / 接听 / 拒绝 / 挂断）
                _lan.CallSignal += (peer, kind, id) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => CallHub.OnSignal(peer, kind, id)));
                    }
                    catch { }
                };

                CallHub.Svc = _lan;
                CallHub.Owner = this;
                CallHub.Finished += (peer, line) =>
                {
                    try
                    {
                        string k = (peer.Name ?? "") + "@" + (peer.Ip ?? "");
                        var msg = new ChatMsg { Kind = "sys", Text = line, Time = "" };
                        ChatForm f;
                        if (_chats.TryGetValue(k, out f) && f != null && !f.IsDisposed) f.Receive(msg);
                        else ChatStore.Add(k, msg);
                    }
                    catch { }
                };

                // 视频通话信令（来电 / 接听 / 拒绝 / 挂断 / 换画面）
                _lan.VideoSignal += (peer, kind, id, mode) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => VideoHub.OnSignal(peer, kind, id, mode)));
                    }
                    catch { }
                };

                // 画面流（TCP）：对方连过来送画面。必须在这个线程里同步读完，不能扔回 UI 线程
                _lan.VideoStream += (peer, id, ns) =>
                {
                    try { VideoHub.OnVideoStream(peer, id, ns); } catch { }
                };

                VideoHub.Svc = _lan;
                VideoHub.Owner = this;
                VideoHub.Finished += (peer, line) =>
                {
                    try
                    {
                        string k = (peer.Name ?? "") + "@" + (peer.Ip ?? "");
                        var msg = new ChatMsg { Kind = "sys", Text = line, Time = "" };
                        ChatForm f;
                        if (_chats.TryGetValue(k, out f) && f != null && !f.IsDisposed) f.Receive(msg);
                        else ChatStore.Add(k, msg);
                    }
                    catch { }
                };
            }
            else
            {
                _lan.Nick = _cfg.LanNick;
                CallHub.Svc = _lan;
                CallHub.Owner = this;
                _lan.VideoStream += (peer, id, ns) =>
                {
                    try { VideoHub.OnVideoStream(peer, id, ns); } catch { }
                };
                VideoHub.Svc = _lan;
                VideoHub.Owner = this;
            }

            if (!_lan.Running && !_lan.Start())
            {
                MessageBox.Show(this,
                    "局域网功能启动失败：" + (_lan.LastError ?? "") +
                    "\r\n\r\n可能是端口被占用，或者杀毒软件、防火墙拦住了局域网广播。",
                    "内部通讯");
                return;
            }

            _lanOn = true;
            if (_lanPanel != null)
            {
                _lanPanel.MyNick = _cfg.LanNick;
                _lanPanel.Visible = true;
            }
            _weather.Visible = false;
            LayoutUi();
            RefreshLan();
            Invalidate(true);
            Update();
        }

        private void RefreshLan()
        {
            if (_lan != null) _lan.Probe();
            RefreshLanList();
        }

        private void RefreshLanList()
        {
            if (_lan == null || _lanPanel == null) return;
            _lanPanel.MyNick = _cfg.LanNick;
            _lanPanel.SetPeers(_lan.Snapshot(), _lan.Running ? "" : "局域网没启动，点右上角刷新重试");
        }

        private void OpenLanChat(LanPeer p)
        {
            Perms.EnsureAll();          // 顺手把摄像头/麦克风/防火墙权限都打通
            if (p == null) return;
            // 从消息里带进来的 peer 没有头像，换成在线列表里的那一份
            if (_lan != null)
            {
                var fresh = _lan.Resolve(p);
                if (fresh != null) p = fresh;
            }
            string key = (p.Name ?? "") + "@" + (p.Ip ?? "");

            ChatForm f;
            if (_chats.TryGetValue(key, out f) && f != null && !f.IsDisposed)
            {
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                f.Activate();
                return;
            }

            f = new ChatForm(p, _lan, Path.Combine(_dataDir, "语音消息"));
            f.FormClosed += (s, e) => { _chats.Remove(key); };
            _chats[key] = f;

            var r = RectangleToScreen(ClientRectangle);
            // 直接在主程序的位置弹出，避免主窗贴屏幕右侧时还要手动拖动新窗口
            f.Location = new Point(r.Left, r.Top);
            f.Show(this);
        }

        // 找这个人的聊天窗；open=true 时没开就开一个
        private ChatForm LanChatOf(LanPeer peer, bool open)
        {
            if (peer == null) return null;
            var pp = peer;
            if (_lan != null)
            {
                var fresh = _lan.Resolve(peer);
                if (fresh != null) pp = fresh;
            }
            string key = (pp.Name ?? "") + "@" + (pp.Ip ?? "");

            ChatForm f;
            if (!_chats.TryGetValue(key, out f) || f == null || f.IsDisposed)
            {
                if (!open) return null;
                OpenLanChat(pp);
                _chats.TryGetValue(key, out f);
                if (f == null || f.IsDisposed) return null;
            }
            if (!f.Visible) f.Show(this);
            return f;
        }

        // 对方开始发文件：先把气泡放出来，别让界面空着
        private void OnLanFileStart(LanPeer peer, ChatMsg msg)
        {
            if (msg == null) return;
            msg.Time = DateTime.Now.ToString("HH:mm");
            var f = LanChatOf(peer, true);
            if (f != null) f.TransferStart(msg);
            else ChatStore.Add((peer.Name ?? "") + "@" + (peer.Ip ?? ""), msg);
        }

        // 传输进度
        private void OnLanFileTick(LanPeer peer, ChatMsg msg)
        {
            var f = LanChatOf(peer, false);
            if (f != null) f.TransferTick(msg);
        }

        // 传失败了：把原因写在气泡里，不再静默吞掉
        private void OnLanFileFail(LanPeer peer, ChatMsg msg, string why)
        {
            if (msg != null) msg.Error = why;
            var f = LanChatOf(peer, false);
            if (f != null) f.TransferTick(msg);
        }

        // 收到别人发来的消息
        private void OnLanMessage(LanPeer peer, ChatMsg msg)        {
            if (msg == null) return;
            string key = (peer.Name ?? "") + "@" + (peer.Ip ?? "");
            msg.Time = DateTime.Now.ToString("HH:mm");

            ChatForm f;
            if (_chats.TryGetValue(key, out f) && f != null && !f.IsDisposed)
            {
                f.Receive(msg);
                if (!f.Visible) f.Show(this);
                f.Activate();
                return;
            }

            // 窗口没开就先存进记录里，再把窗口开出来（打开时会从记录里读出来）
            ChatStore.Add(key, msg);
            OpenLanChat(peer);
        }

        // ---------------- 滚动通告（远程推送） ----------------
        private void InitNotice()
        {
            // 启动不再先显示本地缓存，直接去网上取最新公告；
            // 万一网络全挂，FetchNotice 会退回缓存兜底，不至于空着
            // 启动取一次，之后每 2 小时取一次，直到关闭程序
            _noticeTimer = new System.Windows.Forms.Timer { Interval = 2 * 60 * 60 * 1000 };
            _noticeTimer.Tick += (s, e) => ThreadPool.QueueUserWorkItem(_ => FetchNotice());
            _noticeTimer.Start();

            ThreadPool.QueueUserWorkItem(_ => FetchNotice());
        }

        private void FetchNotice()
        {
            string body = null;
            foreach (string u in NoticeUrls)
            {
                try
                {
                    using (var hc = new HttpClient())
                    {
                        hc.Timeout = TimeSpan.FromSeconds(4);
                        string url = u + (u.Contains("?") ? "&" : "?") + "t=" + DateTime.Now.Ticks;
                        var task = hc.GetStringAsync(url);
                        if (!task.Wait(4500)) continue;
                        body = task.Result;
                    }
                    if (!string.IsNullOrWhiteSpace(body)) break;
                }
                catch { body = null; }
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                ApplyCachedNotice();   // 网络全挂时退回上次缓存，公告栏不至于空着
                return;
            }

            try { File.WriteAllText(Path.Combine(_dataDir, "notice_cache.json"), body, Encoding.UTF8); } catch { }

            string t, link, v;
            ParseNotice(body, out t, out link, out v);
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() => ApplyNotice(t, link, v)));
            }
            catch { }
        }

        // 网络取不到公告时，退回上次成功拉取的缓存，避免公告栏空白
        private void ApplyCachedNotice()
        {
            try
            {
                string cache = Path.Combine(_dataDir, "notice_cache.json");
                if (!File.Exists(cache)) return;
                string body = File.ReadAllText(cache, Encoding.UTF8);
                string text, url, ver;
                ParseNotice(body, out text, out url, out ver);
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() => ApplyNotice(text, url, ver)));
            }
            catch { }
        }

        private static void ParseNotice(string body, out string text, out string url, out string ver)
        {
            text = ""; url = ""; ver = "";
            if (string.IsNullOrWhiteSpace(body)) return;
            string s = body.Trim();
            if (s.StartsWith("{"))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(s))
                    {
                        JsonElement e;
                        if (doc.RootElement.TryGetProperty("text", out e) && e.ValueKind == JsonValueKind.String) text = e.GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("url", out e) && e.ValueKind == JsonValueKind.String) url = e.GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("ver", out e))
                            ver = e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : e.ToString();
                        return;
                    }
                }
                catch { }
            }
            text = s;   // 服务器上放纯文本也认
        }

        private void ApplyNotice(string text, string url, string ver)
        {
            text = (text ?? "").Trim();
            if (text.Length > 160) text = text.Substring(0, 160);
            if (text.Length == 0)
            {
                _noticeText = ""; _noticeUrl = "";
                SetNoticeVisible(false);
                return;
            }

            bool hot = false;
            Version nv, cv;
            if (Version.TryParse(ver, out nv) && Version.TryParse(AppVer, out cv) && nv > cv) hot = true;
            if (hot && text.IndexOf("新版本") < 0) text = "发现新版本 v" + ver + "　" + text;

            _noticeText = text;
            _noticeUrl = url ?? "";
            if (_marquee != null)
            {
                _marquee.SetNotice(text, hot, _noticeUrl);
                if (_tip != null) _tip.SetToolTip(_marquee, _noticeUrl.Length > 0 ? "点一下打开这条通告的链接" : "通告");
            }
            SetNoticeVisible(true);
        }

        private void SetNoticeVisible(bool on)
        {
            _noticeOn = on;
            if (_marquee != null) _marquee.Visible = on && !_collapsed;
            LayoutUi();
        }

        // ---------------- 窗口行为 ----------------
        private void ToggleCollapse()
        {
            // 收/展时如果本来就贴着屏幕右下角，就继续贴着，别收起来以后悬在半空
            var wa = (Screen.FromHandle(Handle) ?? Screen.PrimaryScreen).WorkingArea;
            bool dockRight = Math.Abs(Location.X + Width - wa.Right) <= 8;
            bool dockBottom = Math.Abs(Location.Y + Height - wa.Bottom) <= 8;
            if (_collapsed)
            {
                MinimumSize = new Size(MinWinW(), 460);
                Height = Math.Max(460, _expandedHeight);
                _weather.Visible = !_lanOn;
                _tabs.Visible = true;
                _host.Visible = true;
                _collapsed = false;
                if (_btnLan != null) _btnLan.Visible = true;
                if (_marquee != null) _marquee.Visible = _noticeText.Length > 0;
                if (_capsuleInfo != null) _capsuleInfo.Visible = false;
                if (_btnFold != null) { _btnFold.Glyph = "▾"; _tip.SetToolTip(_btnFold, "收成胶囊"); }
            }
            else
            {
                _expandedHeight = Math.Max(320, Height);
                MinimumSize = new Size(MinWinW(), CapH);
                Height = CapH;
                _weather.Visible = false;
                _tabs.Visible = false;
                _host.Visible = false;
                if (_btnLan != null) _btnLan.Visible = true;
                if (_marquee != null) _marquee.Visible = false;
                _collapsed = true;
                if (_capsuleInfo != null) _capsuleInfo.Visible = false;
                if (_btnFold != null) { _btnFold.Glyph = "▴"; _tip.SetToolTip(_btnFold, "展开"); }
            }
            if (_btnSaveAs != null) _btnSaveAs.Visible = !_collapsed && !string.IsNullOrEmpty(_pendingFile);
            LayoutUi();
            if (dockBottom && dockRight) SnapBottomRight();
            else if (dockBottom) Location = new Point(Location.X, wa.Bottom - Height);
            Invalidate(true);
            Update();
        }

        // 胶囊上的一行信息：时间 · 待办几条 · 下一个提醒
        private void UpdateCapsuleInfo()
        {
            if (_capsuleInfo == null) return;
            var now = DateTime.Now;
            string s = now.ToString("HH:mm");
            int left = _tasks.Count(t => !t.Done);
            if (left > 0) s += "  ·  待办 " + left;
            string next = NextAlarmText(now);
            if (next.Length > 0) s += "  ·  " + next;
            if (_capsuleInfo.Text != s)
            {
                _capsuleInfo.Text = s;
                _capsuleInfo.Invalidate();
            }
        }

        // 今天接下来最近的一个提醒（一次性的只看今天）
        private string NextAlarmText(DateTime now)
        {
            int dow = ((int)now.DayOfWeek + 6) % 7 + 1;
            int nowMin = now.Hour * 60 + now.Minute;
            string today = now.ToString("yyyy-MM-dd");
            AlarmItem best = null;
            int bestMin = int.MaxValue;

            foreach (var a in _alarms)
            {
                if (a == null || !a.Enabled) continue;
                if (!string.IsNullOrEmpty(a.Date) && a.Date != today) continue;
                if (a.Weekdays != null && a.Weekdays.Count > 0 && !a.Weekdays.Contains(dow)) continue;
                if (a.MonthDay > 0 && now.Day != a.MonthDay) continue;
                int m = a.Hour * 60 + a.Min;
                if (m < nowMin) continue;
                if (m < bestMin) { bestMin = m; best = a; }
            }

            if (best == null) return "";
            string txt = best.Hour.ToString("00") + ":" + best.Min.ToString("00");
            if (!string.IsNullOrEmpty(best.Text)) txt += " " + best.Text;
            return txt;
        }

        // ---------------- 设置面板 ----------------
        private SettingsPopup _popup;
        private DateTime _popupClosedAt = DateTime.MinValue;

        private void SetTopmost(bool on)
        {
            TopMost = on;
            _cfg.Topmost = on;
            if (_sticker != null && !_sticker.IsDisposed) _sticker.SetTop(on);
            // 宠物的置顶由它自己的右键菜单「总在前端」控制，不跟随这里
            SaveConfig();
        }

        // ---------------- 桌面宠物 ----------------
        private PetForm _pet;

        private void ApplyPet()
        {
            if (!_cfg.Pet)
            {
                ClosePet();
                return;
            }
            if (_pet != null && !_pet.IsDisposed) return;

            _pet = new PetForm();
            _pet.OnMoved = (x, y) =>
            {
                _cfg.PetX = x;
                _cfg.PetY = y;
                _cfg.PetHasPos = true;
                SaveConfig();
            };
            _pet.OnHideRequested = () =>
            {
                _cfg.Pet = false;
                SaveConfig();
                ClosePet();
            };
            _pet.OnTopChanged = (on) =>
            {
                _cfg.PetTop = on;
                SaveConfig();
            };
            _pet.OnSoundChanged = (on) =>
            {
                _cfg.PetSound = on;
                SaveConfig();
            };
            _pet.OnMelodyChanged = (idx) =>
            {
                _cfg.PetMelody = idx;
                SaveConfig();
            };
            _pet.SetAlwaysTop(_cfg.PetTop);
            _pet.SetSound(_cfg.PetSound);
            _pet.SetMelody(_cfg.PetMelody);
            _pet.Show();

            var wa = Screen.PrimaryScreen.WorkingArea;
            int x = _cfg.PetHasPos ? _cfg.PetX : wa.Right - _pet.Width - 40;
            int y = _cfg.PetHasPos ? _cfg.PetY : wa.Bottom - _pet.Height - 10;
            _pet.MoveTo(x, y);
        }

        private void ClosePet()
        {
            if (_pet != null && !_pet.IsDisposed) _pet.Close();
            _pet = null;
        }

        // ---------------- 桌面贴纸 ----------------
        private void ApplySticker()
        {
            _cfg.Sticker = !_cfg.Sticker;
            if (_cfg.Sticker) ShowSticker();
            else CloseSticker();
            SaveConfig();
        }

        private void ShowSticker()
        {
            if (_sticker == null || _sticker.IsDisposed)
            {
                _sticker = new StickerForm();
                _sticker.GetTasks = () => _tasks;
                _sticker.OnToggle = (it) =>
                {
                    if (it == null) return;
                    it.Done = true;
                    LogDone(it.Text);
                    SaveTasks();
                    RenderTasks();
                };
                _sticker.OnMoved = (x, y) =>
                {
                    _cfg.StickerX = x;
                    _cfg.StickerY = y;
                    _cfg.StickerHasPos = true;
                    SaveConfig();
                };
                _sticker.OnClosedAction = () =>
                {
                    if (_cfg.Sticker) { _cfg.Sticker = false; SaveConfig(); }
                    _sticker = null;
                };
            }

            _sticker.SetTop(TopMost);
            var wa = Screen.PrimaryScreen.WorkingArea;
            _sticker.Location = _cfg.StickerHasPos
                ? new Point(_cfg.StickerX, _cfg.StickerY)
                : new Point(wa.Right - _sticker.Width - 24, wa.Top + 24);
            _sticker.Reload();
            _sticker.BringToFront();
        }

        private void CloseSticker()
        {
            if (_sticker != null && !_sticker.IsDisposed)
            {
                _sticker.Close();
            }
            _sticker = null;
        }

        private void SyncSticker()
        {
            if (_sticker != null && !_sticker.IsDisposed && _sticker.Visible) _sticker.Reload();
        }

        private void OpenSettings()
        {
            if (_popup != null && !_popup.IsDisposed && _popup.Visible)
            {
                _popup.Close();
                return;
            }
            if ((DateTime.Now - _popupClosedAt).TotalMilliseconds < 250) return;

            var p = new SettingsPopup { TopmostOn = TopMost, StickerOn = _cfg.Sticker, PetOn = _cfg.Pet, AutoStartOn = Startup.IsOn(), TopMost = true, Ver = AppVer };
            p.OnPetToggled = () =>
            {
                _cfg.Pet = p.PetOn;
                SaveConfig();
                ApplyPet();
                p.SuppressClose = true;
                p.TopMost = true;
                p.Activate();
                var t3 = new System.Windows.Forms.Timer { Interval = 500 };
                t3.Tick += (s2, e2) =>
                {
                    t3.Stop();
                    t3.Dispose();
                    if (p != null && !p.IsDisposed) p.SuppressClose = false;
                };
                t3.Start();
            };
            p.OnStickerToggled = () =>
            {
                ApplySticker();
                p.SuppressClose = true;
                p.TopMost = true;
                p.Activate();
                var t2 = new System.Windows.Forms.Timer { Interval = 500 };
                t2.Tick += (s2, e2) =>
                {
                    t2.Stop();
                    t2.Dispose();
                    if (p != null && !p.IsDisposed) p.SuppressClose = false;
                };
                t2.Start();
            };
            p.OnTopmostToggled = () =>
            {
                p.SuppressClose = true;
                SetTopmost(p.TopmostOn);
                p.TopMost = true;
                p.Activate();
                var t = new System.Windows.Forms.Timer { Interval = 500 };
                t.Tick += (s2, e2) =>
                {
                    t.Stop();
                    t.Dispose();
                    if (p != null && !p.IsDisposed) p.SuppressClose = false;
                };
                t.Start();
            };
            p.OnAutoStartToggled = () =>
            {
                if (!Startup.Set(p.AutoStartOn))
                {
                    p.AutoStartOn = !p.AutoStartOn;
                    p.Invalidate();
                }
            };
            p.OnPickBg = () => PickColor(true, p);
            p.OnPickText = () => PickColor(false, p);
            p.OnUpdate = () => StartOnlineUpdate();
            p.OnBackup = () => ShowBackupDialog();
            p.OnReward = () => ShowReward();
            p.OnAvatar = () => ChangeAvatar();
            p.FormClosed += (s, e) =>
            {
                _popupClosedAt = DateTime.Now;
                if (_popup == p) _popup = null;
            };
            _popup = p;

            var anchor = PointToScreen(new Point(ClientSize.Width - 10, 8));
            var wa = Screen.FromPoint(anchor).WorkingArea;
            int x = anchor.X - p.Width;
            int y = anchor.Y + 42;
            if (x < wa.Left + 4) x = wa.Left + 4;
            if (y + p.Height > wa.Bottom - 4) y = wa.Bottom - p.Height - 4;
            p.Location = new Point(x, y);
            p.Show();
        }

        private void OpenUpdatePage()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://github.com/BH1HOE/Deskro/releases",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开更新页面失败：" + ex.Message, "提示");
            }
        }

        // ---------------- 在线升级 ----------------
        // 网络类失败的专用异常：弹窗只给一句"网络繁忙"，不暴露技术细节
        private class UpdateNetException : Exception
        {
            public UpdateNetException(string m) : base(m) { }
        }

        // 排障用：只有 %TEMP%\deskro_updlog_on 存在时才写日志，正式使用不落盘
        private static void UL(string s)
        {
            try
            {
                string dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "deskro_updlog_on"))) return;
                File.AppendAllText(Path.Combine(dir, "updlog.txt"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\r\n");
            }
            catch { }
        }

        // 点「检查更新」后：读云端版本号 → 有新版就下载 exe → 校验 → 替换自身 → 自动重启
        private void StartOnlineUpdate()
        {
            if (_updating) return;
            _updating = true;

            var dlg = new UpdateProgressDialog();
            dlg.Show(this);
            ThreadPool.QueueUserWorkItem(_ => RunUpdate(dlg));
        }

        private void RunUpdate(UpdateProgressDialog dlg)
        {
            string pkg = Path.Combine(Path.GetTempPath(), "DeskroUpdate", "Deskro_new.exe");
            string err = null;
            bool netErr = false;
            try
            {
                UL("== RunUpdate 开始, AppVer=" + AppVer);
                dlg.Report("正在检查新版本…", 3);

                string body = null, ver = "", exeUrl = "";
                foreach (string u in NoticeUrls)
                {
                    try
                    {
                        using (var hc = new HttpClient())
                        {
                            hc.Timeout = TimeSpan.FromSeconds(6);
                            string url = u + (u.Contains("?") ? "&" : "?") + "t=" + DateTime.Now.Ticks;
                            var t = hc.GetStringAsync(url);
                            if (!t.Wait(6000)) continue;
                            body = t.Result;
                        }
                        if (!string.IsNullOrWhiteSpace(body)) break;
                    }
                    catch { body = null; }
                }

                if (!string.IsNullOrWhiteSpace(body))
                {
                    string t1, u1;
                    ParseNotice(body, out t1, out u1, out ver);
                    try
                    {
                        using (var doc = JsonDocument.Parse(body))
                        {
                            JsonElement e;
                            if (doc.RootElement.TryGetProperty("exe", out e) && e.ValueKind == JsonValueKind.String)
                                exeUrl = (e.GetString() ?? "").Trim();
                        }
                    }
                    catch { }
                }

                // 两个版本通道都拿不到内容，说明是网络问题，不该让用户看到技术报错
                if (string.IsNullOrWhiteSpace(body))
                    throw new UpdateNetException("拿不到版本信息");

                // 下载候选：notice.json 里给的 exe 优先，其次是内置的固定地址（GitHub latest + 国内镜像）
                var targets = new List<string>();
                if (!string.IsNullOrWhiteSpace(exeUrl)) targets.Add(exeUrl);
                targets.AddRange(UpdateExeUrls);
                UL("notice ver=[" + ver + "] exe=[" + exeUrl + "] 候选=" + string.Join(" | ", targets));

                Version nv, cv;
                if (Version.TryParse(ver, out nv) && Version.TryParse(AppVer, out cv) && nv <= cv)
                {
                    ReportLatest(dlg);
                    return;
                }

                if (targets.Count == 0)
                {
                    // 还没配下载地址：退回原来的「打开发布页」方式
                    dlg.CloseSafe();
                    BeginInvoke(new Action(() =>
                    {
                        _updating = false;
                        OpenUpdatePage();
                    }));
                    return;
                }

                dlg.Report("正在下载新版本…", 6);
                string dir = Path.GetDirectoryName(pkg);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(pkg)) File.Delete(pkg);
                DownloadUpdate(targets, pkg, dlg);

                dlg.Report("正在校验安装包…", 92);

                string newVer = "";
                try { newVer = FileVersionInfo.GetVersionInfo(pkg).FileVersion ?? ""; } catch { }
                Version a1, b1;
                if (Version.TryParse(newVer, out a1) && Version.TryParse(AppVer, out b1) && a1 <= b1)
                {
                    ReportLatest(dlg);
                    return;
                }

                dlg.Report("正在重启以完成更新…", 97);
                ApplyUpdate(pkg);
            }
            catch (UpdateNetException nex)
            {
                netErr = true;
                UL("网络类失败：" + nex.Message);
            }
            catch (Exception ex)
            {
                err = ex.Message;
                UL("RunUpdate 失败 " + ex.GetType().Name + " : " + ex.Message + " || " + ex.StackTrace);
            }

            if (netErr || err != null)
            {
                dlg.CloseSafe();
                BeginInvoke(new Action(() =>
                {
                    _updating = false;
                    if (netErr)
                    {
                        MessageBox.Show(this,
                            "网络繁忙，请稍后再试。\r\n\r\n如果多次失败，可以点击通知栏手动下载。",
                            "软件更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else
                    {
                        MessageBox.Show(this,
                            "更新失败：" + err + "\r\n\r\n可以稍后再试，或到发布页手动下载。",
                            "软件更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }));
            }
        }

        private void ReportLatest(UpdateProgressDialog dlg)
        {
            dlg.CloseSafe();
            BeginInvoke(new Action(() =>
            {
                _updating = false;
                MessageBox.Show(this, "当前已是最新版本 v" + AppVer, "软件更新",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }));
        }

        // 多个候选地址依次尝试，每个地址失败再重试一次；任意一个拿到完整 exe 就停
        private void DownloadUpdate(IEnumerable<string> urls, string path, UpdateProgressDialog dlg)
        {
            string lastErr = "未知原因";
            foreach (string url in urls)
            {
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        UL("尝试 " + url.Substring(0, Math.Min(60, url.Length)) + " 第" + attempt + "次");
                        if (File.Exists(path)) File.Delete(path);
                        DownloadOne(url, path, dlg, attempt);
                        bool ok = IsValidExe(path);
                        UL("下载完成 有效=" + ok + " 大小=" + (File.Exists(path) ? new FileInfo(path).Length : -1));
                        if (ok) return;
                        lastErr = "下载到的文件不完整";
                    }
                    catch (Exception ex)
                    {
                        UL("异常 " + ex.GetType().Name + " : " + ex.Message);
                        lastErr = ex.Message;
                        try { if (File.Exists(path)) File.Delete(path); } catch { }
                    }
                    try { Thread.Sleep(1200); } catch { }
                }
            }
            throw new UpdateNetException("下载失败：" + lastErr);
        }

        private void DownloadOne(string url, string path, UpdateProgressDialog dlg, int attempt)
        {
            using (var hc = new HttpClient())
            {
                // 单个线路给 6 分钟：57MB 走镜像一般 2 分钟内，直连慢时也不至于无限等
                hc.Timeout = TimeSpan.FromMinutes(6);
                hc.DefaultRequestHeaders.UserAgent.ParseAdd("Deskro-Updater/1.0");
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
                            int pct = total > 0 ? (int)(6 + got * 84 / total) : 50;
                            if (pct != last)
                            {
                                last = pct;
                                string mb = (got / 1048576.0).ToString("0.0");
                                string head = attempt > 1 ? "正在重新下载… " : "正在下载新版本… ";
                                string txt = total > 0
                                    ? head + (got * 100 / total) + "%（" + mb + " MB）"
                                    : head + mb + " MB";
                                dlg.Report(txt, pct);
                            }
                        }
                    }
                }
            }
        }

        private static bool IsValidExe(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 5 * 1024 * 1024) return false;
                using (var fs = File.OpenRead(path))
                {
                    int a = fs.ReadByte(), b = fs.ReadByte();
                    return a == 'M' && b == 'Z';
                }
            }
            catch { return false; }
        }

        // 替换正在运行的自己：先把自身改名 .old，再放入新版，最后拉起新进程退出自己。
        // 运行中的 exe 允许改名，这是 Windows 上最稳的自更新方式，不需要外部脚本。
        private void ApplyUpdate(string pkg)
        {
            string self = Application.ExecutablePath;
            string dir = Path.GetDirectoryName(self);
            string staged = Path.Combine(dir, "update_new.exe");
            string old = self + ".old";

            // 先把数据存盘：下面一要改 exe 的名字，single-file 运行时就可能再也加载不到新程序集
            try { SaveAll(); UL("A0 数据已保存"); } catch (Exception ex) { UL("A0 保存失败 " + ex.Message); }

            // 留个记号：新版本起来后看到它就弹一句「升级完成」给自己和用户一个交代
            try
            {
                string markDir = Path.Combine(dir, "data");
                Directory.CreateDirectory(markDir);
                string nv = "";
                try { nv = FileVersionInfo.GetVersionInfo(pkg).FileVersion ?? ""; } catch { }
                File.WriteAllText(Path.Combine(markDir, "updated.ok"), nv);
                UL("A0 已写升级完成标记 " + nv);
            }
            catch (Exception ex) { UL("A0 标记写入失败 " + ex.Message); }

            UL("A1 ApplyUpdate self=" + self);

            try
            {
                if (File.Exists(staged)) File.Delete(staged);
            }
            catch (Exception ex)
            {
                throw new Exception("程序目录里有旧的临时文件删不掉，" + ex.Message);
            }

            try
            {
                File.Copy(pkg, staged, true);
                UL("A2 已写入 staged");
            }
            catch (Exception ex)
            {
                throw new Exception("新版本写入程序目录失败，" + ex.Message);
            }

            try { if (File.Exists(old)) File.Delete(old); } catch { }

            if (File.Exists(old))
            {
                // 上一版的 .old 还被占用（通常是刚退出的进程没释放），换个名字避让
                old = self + "." + DateTime.Now.ToString("HHmmss") + ".old";
                try { if (File.Exists(old)) File.Delete(old); } catch { }
            }

            try
            {
                File.Move(self, old);
                UL("A3 旧版改名完成 -> " + old);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                UL("A3 改名失败 " + ex.Message);
                throw new Exception("旧版本改名失败（可能被杀毒软件锁定），" + ex.Message);
            }

            try
            {
                File.Move(staged, self);
                UL("A4 新版已就位");
            }
            catch (Exception ex)
            {
                try { File.Move(old, self); } catch { }
                try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                UL("A4 就位失败 " + ex.Message);
                throw new Exception("新版本就位失败（可能被杀毒软件锁定），" + ex.Message);
            }

            Process np = null;
            try
            {
                np = Process.Start(new ProcessStartInfo(self) { UseShellExecute = true, WorkingDirectory = dir });
                UL("A5 新进程已启动 pid=" + (np != null ? np.Id.ToString() : "null"));
            }
            catch (Exception ex) { UL("A5 启动异常 " + ex.Message); }

            if (np == null)
            {
                // 新版本没能起来，把旧版放回去，别让用户手里没有程序
                try
                {
                    if (File.Exists(self)) File.Delete(self);
                    File.Move(old, self);
                }
                catch { }
                throw new Exception("新版本启动失败，已恢复原版本");
            }

            // 等新进程把窗口建起来再退出自己，避免两个进程抢同一个解压目录
            try { np.WaitForInputIdle(8000); } catch { }
            Thread.Sleep(500);

            // 退出旧进程：Environment.Exit 在线程池线程上会等 CLR 收尾，可能卡住不退，
            // 留下一个占着旧文件的实例。这里直接 Kill 自己，保证干净退出。
            try { Application.Exit(); } catch (Exception ex) { UL("A6 退出时异常（已忽略）" + ex.GetType().Name); }
            try { Process.GetCurrentProcess().Kill(); } catch { }
            Environment.Exit(0);
        }

        // 新版本启动后清掉上一版的 .old 和临时安装包
        private void CleanupAfterUpdate()
        {
            try
            {
                string self = Application.ExecutablePath;
                string dir = Path.GetDirectoryName(self);
                string pat = Path.GetFileName(self) + "*.old";
                for (int i = 0; i < 20; i++)
                {
                    bool left = false;
                    foreach (string f in Directory.GetFiles(dir, pat))
                    {
                        try { File.Delete(f); }
                        catch { left = true; }
                    }
                    if (!left) break;
                    Thread.Sleep(500);
                }
            }
            catch { }
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "DeskroUpdate");
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            }
            catch { }

            // 上一版 ApplyUpdate 写下的记号还在 → 说明这次是升级后第一次启动，报一句「升级完成」
            try
            {
                string mark = Path.Combine(_dataDir, "updated.ok");
                if (File.Exists(mark))
                {
                    string nv = "";
                    try { nv = File.ReadAllText(mark).Trim(); } catch { }
                    try { File.Delete(mark); } catch { }
                    string body = "桌小强已更新到最新版本" +
                                  (string.IsNullOrWhiteSpace(nv) ? "。" : "（" + nv + "）。");
                    BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            MessageBox.Show(this, body, "升级完成",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        catch { }
                    }));
                }
            }
            catch { }
        }

        // ---------------- 备份与恢复 ----------------
        private void ShowBackupDialog()
        {
            using (var dlg = new BackupDialog())
            {
                dlg.ShowDialog(this);
                if (dlg.Action == 1) ExportBackup();
                else if (dlg.Action == 2) ImportBackup();
            }
        }

        private void ExportBackup()
        {
            using (var dlg = new SaveFileDialog
            {
                Title = "导出备份",
                Filter = "桌小强备份|*.zip",
                FileName = "桌小强备份_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".zip",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string full = Path.GetFullPath(dlg.FileName);
                    if (full.StartsWith(Path.GetFullPath(_dataDir), StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show(this, "备份文件不能存在 data 文件夹里，换个地方吧。", "提示");
                        return;
                    }
                    SaveAll();   // 先把内存里的写下去，备份才是最新的
                    if (File.Exists(full)) File.Delete(full);
                    ZipFile.CreateFromDirectory(_dataDir, full, CompressionLevel.Optimal, false);
                    MessageBox.Show(this, "备份好了：\n" + full + "\n\n换电脑时装上桌小强，用「导入备份」把这个文件导进去就行。", "备份成功");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "备份没成功：" + ex.Message, "提示");
                }
            }
        }

        private void ImportBackup()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "导入备份",
                Filter = "桌小强备份|*.zip",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (MessageBox.Show(this, "导入会覆盖现在的待办、闹钟和记录。导入前会先把当前数据另存一份，继续吗？",
                        "导入备份", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

                string temp = Path.Combine(Path.GetTempPath(), "zq_import_" + DateTime.Now.ToString("HHmmss"));
                try
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                    ZipFile.ExtractToDirectory(dlg.FileName, temp);

                    if (!File.Exists(Path.Combine(temp, "tasks.json")) && !File.Exists(Path.Combine(temp, "config.json")))
                    {
                        MessageBox.Show(this, "这个文件里没有桌小强的数据，可能选错了。", "提示");
                        return;
                    }

                    // 先把现有 data 整个另存一份，导错了还能捡回来
                    string safety = Path.Combine(Path.GetTempPath(), "data_before_import_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                    CopyDir(_dataDir, safety);

                    foreach (var f in Directory.GetFiles(temp, "*", SearchOption.AllDirectories))
                    {
                        string rel = f.Substring(temp.Length).TrimStart(Path.DirectorySeparatorChar);
                        string dst = Path.Combine(_dataDir, rel);
                        string dir = Path.GetDirectoryName(dst);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.Copy(f, dst, true);
                    }

                    LoadConfig();
                    LoadTasks();
                    LoadAlarms();
                    LoadApps();
                    LoadHistory();
                    LoadAvatar();
                    RenderTasks();
                    RenderAlarms();
                    RenderCalendar();
                    RenderApps();
                    UpdateCapsuleInfo();

                    MessageBox.Show(this, "导入完成：" + _tasks.Count + " 条待办、" + _alarms.Count + " 个闹钟、" + _history.Count + " 条记录。", "导入成功");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "导入没成功：" + ex.Message, "提示");
                }
                finally
                {
                    try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
                }
            }
        }

        private static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from))
                File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(from))
                CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        private void PickColor(bool isBg, SettingsPopup p)
        {
            using (var dlg = new ColorDialog
            {
                FullOpen = true,
                AnyColor = true,
                Color = isBg ? Theme.Bg : Theme.TextColor
            })
            {
                p.SuppressClose = true;
                try
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                }
                finally
                {
                    p.SuppressClose = false;
                }
                if (isBg) ApplyTheme(dlg.Color, Theme.TextColor);
                else ApplyTheme(Theme.Bg, dlg.Color);
                p.Invalidate();
            }
        }

        private void ApplyTheme(Color bg, Color text, bool save = true)
        {
            Color oBg = Theme.Bg, oCard = Theme.Card, oCardHi = Theme.CardHi, oLine = Theme.Line;
            Color oText = Theme.TextColor;

            Theme.Apply(bg, text);

            if (save)
            {
                _cfg.BgColor = ColorTranslator.ToHtml(bg);
                _cfg.TextColor = ColorTranslator.ToHtml(text);
                SaveConfig();
            }

            RecolorTree(this, oBg, oCard, oCardHi, oLine, oText);

                if (_btnMin != null) _btnMin.GlyphColor = Theme.Sub;
            if (_btnClose != null) _btnClose.GlyphColor = Theme.Sub;
                if (_btnMin != null) _btnMin.GlyphHover = Theme.TextColor;
            if (_btnClose != null) _btnClose.GlyphHover = Theme.TextColor;

            BackColor = Theme.Bg;
            Invalidate(true);
            Update();
        }

        private static void RecolorTree(Control root, Color oBg, Color oCard, Color oCardHi, Color oLine, Color oText)
        {
            foreach (Control c in root.Controls)
            {
                if (c.BackColor == oBg) c.BackColor = Theme.Bg;
                else if (c.BackColor == oCard) c.BackColor = Theme.Card;
                else if (c.BackColor == oCardHi) c.BackColor = Theme.CardHi;
                else if (c.BackColor == oLine) c.BackColor = Theme.Line;

                if (c.ForeColor == oText) c.ForeColor = Theme.TextColor;

                RecolorTree(c, oBg, oCard, oCardHi, oLine, oText);
            }
        }

        private void ShowReward()
        {
            var img = LoadEmbeddedImage("reward.png");
            if (img == null)
            {
                MessageBox.Show(this, "打赏图片读取失败", "提示");
                return;
            }
            using (var dlg = new RewardDialog(img))
                dlg.ShowDialog(this);
        }

        private static Image LoadEmbeddedImage(string suffix)
        {
            try
            {
                var asm = typeof(Form1).Assembly;
                var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) return null;
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        ms.Position = 0;
                        using (var tmp = Image.FromStream(ms))
                            return new Bitmap(tmp);
                    }
                }
            }
            catch { return null; }
        }

        private void ApplyGeometry()
        {
            TopMost = _cfg.Topmost;

            // 打开就贴在鼠标所在那块桌面的左下角
            var sc = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            var wa = sc.WorkingArea;
            // 老配置里记的是以前的默认宽度（392/400），一律换成新的最瘦宽度；高度也抬到瘦高比例
            if (_cfg.Width <= 400)
            {
                _cfg.Width = MinWinW();
                if (_cfg.Height < 720) _cfg.Height = 720;
            }
            int w = Math.Max(MinimumSize.Width, Math.Min(_cfg.Width, wa.Width - 20));
            int h = Math.Max(MinimumSize.Height, Math.Min(_cfg.Height, wa.Height - 20));
            ClientSize = new Size(w, h);
            _expandedHeight = h;

            // 紧贴左下角：左边贴屏幕边、底边贴任务栏上沿
            SnapBottomRight();

            // 布局跑完窗口的实际高度才定下来，再贴两次底边，确保严丝合缝
            try
            {
                BeginInvoke(new Action(SnapBottomRight));
                var t = new System.Windows.Forms.Timer { Interval = 400 };
                t.Tick += (s2, e2) => { t.Stop(); t.Dispose(); SnapBottomRight(); };
                t.Start();
            }
            catch { }
        }

        // 贴到当前桌面的右下角（用真实窗口矩形定位，不跟 WinForms 的 Height 较劲）
        private void SnapBottomRight()
        {
            try
            {
                var scr = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen;
                var wa = (scr ?? Screen.PrimaryScreen).WorkingArea;
                RECTW r;
                int ww, wh;
                if (GetWindowRect(Handle, out r)) { ww = r.Right - r.Left; wh = r.Bottom - r.Top; }
                else { ww = Width; wh = Height; }
                Location = new Point(wa.Right - ww, wa.Bottom - wh);
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECTW { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECTW r);

        // ---------------- 头像 ----------------
        private void LoadAvatar()
        {
            try
            {
                if (!File.Exists(_avatarFile)) ExtractDefaultAvatar();
                if (File.Exists(_avatarFile))
                {
                    var bytes = File.ReadAllBytes(_avatarFile);
                    using (var ms = new MemoryStream(bytes))
                    using (var img = Image.FromStream(ms))
                    {
                        _avatarImage = new Bitmap(img);
                    }
                }
            }
            catch { _avatarImage = null; }

            _avatar.Avatar = _avatarImage;
            if (_lan != null) _lan.RefreshAvatar(_avatarImage);
        }

        private void ExtractDefaultAvatar()
        {
            try
            {
                var asm = typeof(Form1).Assembly;
                var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("avatar_default.png", StringComparison.OrdinalIgnoreCase));
                if (name == null) return;
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) return;
                    using (var fs = new FileStream(_avatarFile, FileMode.Create, FileAccess.Write))
                        s.CopyTo(fs);
                }
            }
            catch { }
        }

        private void ChangeAvatar()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "选择头像图片",
                Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif"
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (var img = Image.FromFile(dlg.FileName))
                    using (var small = Gfx.Circle(img, 160))
                    {
                        small.Save(_avatarFile, ImageFormat.Png);
                    }
                    LoadAvatar();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "头像修改失败：" + ex.Message, "提示");
                }
            }
        }

        // ---------------- 摸鱼时间（MyDouyin：抖音 / 红果短剧） ----------------
        // 用户只装桌小强就够了：第一次点先去网上取一份客户端放进 data\tools，之后直接拉起
        private static readonly string[] FishUrls =
        {
            "https://gh-proxy.com/https://github.com/margbug01/MyDouyin/releases/latest/download/MyDouyin.exe",
            "https://hk.gh-proxy.com/https://github.com/margbug01/MyDouyin/releases/latest/download/MyDouyin.exe",
            "https://ghfast.top/https://github.com/margbug01/MyDouyin/releases/latest/download/MyDouyin.exe",
            "https://github.com/margbug01/MyDouyin/releases/latest/download/MyDouyin.exe",
        };

        private string FishExePath()
        {
            return Path.Combine(Path.Combine(_dataDir, "tools"), "MyDouyin.exe");
        }

        private void LaunchFish()
        {
            if (_fishBusy) return;
            string exe = FishExePath();
            long local = 0;
            try
            {
                var fi = new FileInfo(exe);
                if (fi.Exists && fi.Length > 10 * 1024 * 1024) local = fi.Length;
            }
            catch { }

            _fishBusy = true;
            long len0 = local;
            ThreadPool.QueueUserWorkItem(_ => FetchFish(exe, len0));
        }

        // 只问线上文件多大，不下正文；问不到返回 -1
        private static long RemoteFishLength(string url)
        {
            try
            {
                using (var hc = new HttpClient())
                {
                    hc.Timeout = TimeSpan.FromSeconds(8);
                    hc.DefaultRequestHeaders.UserAgent.ParseAdd("Deskro-Fish/1.0");
                    try
                    {
                        using (var req = new HttpRequestMessage(HttpMethod.Head, url))
                        using (var resp = hc.SendAsync(req).Result)
                        {
                            if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength > 0)
                                return resp.Content.Headers.ContentLength.Value;
                        }
                    }
                    catch { }
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                        using (var resp = hc.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).Result)
                        {
                            var cr = resp.Content.Headers.ContentRange;
                            if (cr != null && cr.HasLength) return cr.Length.Value;
                            if (resp.Content.Headers.ContentLength > 0) return resp.Content.Headers.ContentLength.Value;
                        }
                    }
                }
            }
            catch { }
            return -1;
        }

        // 顶部「投屏」胶囊：打开手机投屏模块（手机互联）
        private void OpenPhone()
        {
            try
            {
                if (_phone != null && !_phone.IsDisposed) { _phone.Activate(); return; }
                _phone = new PhoneLinkForm(_dataDir);
                _phone.FormClosed += (s, e) => _phone = null;
                // 不给 Owner：投屏窗口独立，主程序最小化时不跟着收下去
                _phone.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开手机投屏：" + ex.Message, "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void StartFish(string exe)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开摸鱼时间：" + ex.Message, "摸鱼时间", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static bool IsValidTool(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 10 * 1024 * 1024) return false;
                using (var fs = File.OpenRead(path))
                {
                    int a = fs.ReadByte(), b = fs.ReadByte();
                    return a == 'M' && b == 'Z';
                }
            }
            catch { return false; }
        }

        private void FetchFish(string exe, long localLen)
        {
            // 本地已有版本：先只问线上多大。问不到、或者大小一致（同一版本）就直接开旧的，不打扰用户。
            bool isUpdate = localLen > 0;
            if (isUpdate)
            {
                long remote = -1;
                foreach (string u in FishUrls)
                {
                    remote = RemoteFishLength(u);
                    if (remote > 10 * 1024 * 1024) break;
                }
                if (remote <= 0 || Math.Abs(remote - localLen) < 1024 * 1024)
                {
                    _fishBusy = false;
                    try { Invoke(new Action(() => StartFish(exe))); } catch { }
                    return;
                }
            }
            string tip = isUpdate ? "发现新版本，正在更新…" : "正在首次准备，约 50 MB…";

            string dir = Path.GetDirectoryName(exe);
            string tmp = exe + ".part";
            UpdateProgressDialog dlg = null;
            try { Directory.CreateDirectory(dir); } catch { }

            try
            {
                Invoke(new Action(() =>
                {
                    dlg = new UpdateProgressDialog("摸鱼时间", "桌小强 · 摸鱼时间");
                    // 明确按主窗口居中，避免落到屏幕左上角
                    dlg.StartPosition = FormStartPosition.Manual;
                    dlg.Location = new Point(
                        Left + (Width - dlg.Width) / 2,
                        Top + (Height - dlg.Height) / 2);
                    dlg.Show(this);
                }));
            }
            catch
            {
                _fishBusy = false;
                return;
            }

            bool ok = false;
            foreach (string u in FishUrls)
            {
                try
                {
                    if (dlg != null) dlg.Report(tip, 2);
                    DownloadFish(u, tmp, dlg);
                    if (IsValidTool(tmp))
                    {
                        try { if (File.Exists(exe)) File.Delete(exe); } catch { }
                        File.Move(tmp, exe);
                        ok = true;
                        break;
                    }
                }
                catch { }
            }

            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            if (dlg != null) dlg.CloseSafe();
            _fishBusy = false;

            if (ok)
            {
                try { Invoke(new Action(() => StartFish(exe))); } catch { }
            }
            else if (isUpdate)
            {
                // 更新失败不能把人挡在门外：照样开本地这份
                try { Invoke(new Action(() => StartFish(exe))); } catch { }
            }
            else
            {
                try
                {
                    Invoke(new Action(() =>
                    {
                        MessageBox.Show(this,
                            "网络繁忙，请稍后再试。\r\n\r\n首次点开需要联网下载一次摸鱼客户端（约 50 MB），下好以后就不用再下了。",
                            "摸鱼时间", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }));
                }
                catch { }
            }
        }

        private void DownloadFish(string url, string path, UpdateProgressDialog dlg)
        {
            using (var hc = new HttpClient())
            {
                hc.Timeout = TimeSpan.FromMinutes(6);
                hc.DefaultRequestHeaders.UserAgent.ParseAdd("Deskro-Fish/1.0");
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
                            int pct = total > 0 ? (int)(got * 96 / total) : 50;
                            if (pct != last)
                            {
                                last = pct;
                                string mb = (got / 1048576.0).ToString("0.0");
                                string txt = total > 0
                                    ? "正在下载摸鱼客户端… " + (got * 100 / total) + "%（" + mb + " MB）"
                                    : "正在下载摸鱼客户端… " + mb + " MB";
                                if (dlg != null) dlg.Report(txt, pct);
                            }
                        }
                    }
                }
            }
        }

        // ---------------- 快速录音 ----------------
        private void LoadRecordIcons()
        {
            _recIcon = LoadResImage("rec_start.png", 28);
            _stopIcon = LoadResImage("rec_stop.png", 28);
            _lanIcon = LoadResImage("lan.png", 28);
        }

        private static Image LoadResImage(string suffix, int size)
        {
            try
            {
                var asm = typeof(Form1).Assembly;
                var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) return null;
                    using (var img = Image.FromStream(s))
                    {
                        var bmp = new Bitmap(size, size);
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.DrawImage(img, new Rectangle(0, 0, size, size));
                        }
                        return bmp;
                    }
                }
            }
            catch { return null; }
        }

        private void ToggleRecord()
        {
            if (!_recording)
            {
                SettlePendingFile();   // 上一段还没另存，就先收进「录音」文件夹，别丢

                try
                {
                    if (_recorder == null) _recorder = new Recorder();
                    _recorder.Start();
                }
                catch (Exception ex)
                {
                    try { if (_recorder != null) _recorder.Dispose(); } catch { }
                    _recorder = null;
                    MessageBox.Show(this, "开始录音失败：" + ex.Message, "提示");
                    return;
                }

                _recording = true;
                if (_recBtn != null) { _recBtn.Text = "停止录音"; _recBtn.Active = true; _recBtn.Invalidate(); }
                _tip.SetToolTip(_recBtn, "停止录音");
            }
            else
            {
                string file = null;
                try { file = _recorder.Stop(_pendingDir); }
                catch (Exception ex) { MessageBox.Show(this, "保存录音失败：" + ex.Message, "提示"); }

                _recording = false;
                if (_recBtn != null) { _recBtn.Text = "快速录音"; _recBtn.Active = false; _recBtn.Invalidate(); }
                _tip.SetToolTip(_recBtn, "开始录音");

                if (!string.IsNullOrEmpty(file) && File.Exists(file))
                {
                    _pendingFile = file;
                    if (_btnSaveAs != null) _btnSaveAs.Visible = !_collapsed;
                    LayoutUi();     // 让「保存录音」顶到第一排「快速录音」的位置上
                }
                else
                {
                    MessageBox.Show(this, "这次没有录到声音，检查一下麦克风是否被静音或占用了。", "提示");
                }
            }
        }

        // 录完的临时文件：等用户点「另存为」选位置
        private string _pendingDir
        {
            get { return Path.Combine(Path.GetTempPath(), "zxb_pending"); }
        }

        private void SaveRecordingAs()
        {
            if (string.IsNullOrEmpty(_pendingFile) || !File.Exists(_pendingFile))
            {
                _pendingFile = null;
                if (_btnSaveAs != null) _btnSaveAs.Visible = false;
                LayoutUi();
                return;
            }

            string name = Path.GetFileName(_pendingFile);
            string ext = Path.GetExtension(_pendingFile);
            string extName = ext.TrimStart('.').ToUpperInvariant();

            using (var dlg = new SaveFileDialog
            {
                Title = "录音另存为",
                FileName = name,
                Filter = extName + " 音频|*" + ext + "|所有文件|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                OverwritePrompt = true,
                AddExtension = true
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string target = dlg.FileName;
                    if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(_pendingFile), StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(target)) File.Delete(target);
                        File.Move(_pendingFile, target);
                    }
                    _pendingFile = null;
                    if (_btnSaveAs != null) _btnSaveAs.Visible = false;
                    LayoutUi();      // 存完了，「快速录音」回到原位
                    ShowRecordToast(target);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "保存失败：" + ex.Message, "提示");
                }
            }
        }

        // 没点「另存为」就接着录 / 关程序：把这段录音挪到「录音」文件夹，不能丢
        private void SettlePendingFile()
        {
            if (string.IsNullOrEmpty(_pendingFile)) return;
            try
            {
                if (File.Exists(_pendingFile))
                {
                    Directory.CreateDirectory(_recDir);
                    string target = Path.Combine(_recDir, Path.GetFileName(_pendingFile));
                    if (File.Exists(target))
                        target = Path.Combine(_recDir, Path.GetFileNameWithoutExtension(_pendingFile) + "_" + DateTime.Now.ToString("HHmmss") + Path.GetExtension(_pendingFile));
                    File.Move(_pendingFile, target);
                }
            }
            catch { }
            _pendingFile = null;
            if (_btnSaveAs != null) _btnSaveAs.Visible = false;
            LayoutUi();
        }

        private void ShowRecordToast(string file)
        {
            string size = "";
            try
            {
                double kb = new FileInfo(file).Length / 1024.0;
                size = kb >= 1024 ? (kb / 1024.0).ToString("0.0") + " MB" : Math.Max(1, (int)Math.Round(kb)) + " KB";
            }
            catch { }

            var t = new RecordToast("录音已保存" + (size.Length > 0 ? "  " + size : ""), file, file);
            var wa = Screen.FromControl(this).WorkingArea;
            int x = Right - t.Width - 12;
            int y = Bottom - t.Height - 12;
            if (x < wa.Left + 8) x = wa.Left + 8;
            if (y < wa.Top + 8) y = wa.Top + 8;
            if (x + t.Width > wa.Right - 8) x = wa.Right - t.Width - 8;
            if (y + t.Height > wa.Bottom - 8) y = wa.Bottom - t.Height - 8;
            t.Location = new Point(x, y);
            t.Show();
        }

        // ---------------- 待办 ----------------
        // 输入框为空且未聚焦时露出提示文字
        private void ApplyTaskHint()
        {
            if (_taskHint == null || _taskInput == null) return;
            bool empty = string.IsNullOrEmpty(_taskInput.Text);
            _taskHint.Visible = empty && !_taskInput.Focused;
        }

        // 点击除输入框以外的任何地方，都把焦点移给隐藏的焦点接收器
        private void HookFocusClear(Control root)
        {
            foreach (Control c in root.Controls)
            {
                if (c == _taskBox || c == _taskInput || c == _taskHint || c == _focusSink) continue;
                c.MouseDown += (s, e) =>
                {
                    if (_taskInput != null && _taskInput.Focused && _focusSink != null) _focusSink.Focus();
                };
                HookFocusClear(c);
            }
        }

        private void AddTask()
        {
            var text = (_taskInput.Text ?? "").Trim();
            if (text.Length == 0) return;

            // 一句话加待办：没手动勾「提醒」时，先看这句话里有没有「每周三 9 点」这类时间
            if (_remindChip == null || !_remindChip.Checked)
            {
                var q = QuickText.TryParse(text);
                if (q != null)
                {
                    // 只说了「每月10号」没说几点 → 用上面那行时间框里的时间（默认 09:00）
                    if (!q.HasTime)
                    {
                        int fh = 9, fm = 0;
                        if (_taskTime != null && !_taskTime.TryGet(out fh, out fm)) { fh = 9; fm = 0; }
                        q.Hour = fh;
                        q.Min = fm;
                        q.HasTime = true;
                    }
                    AddQuickTask(q);
                    return;
                }
            }

            bool remind = _remindChip != null && _remindChip.Checked;

            // 下面在下拉菜单里选了「周几 / 几号」，本身就是想设提醒，不用再单独点「提醒」开关
            if (!remind && _taskDayMenu != null && _taskDayMenu.SelectedIndex >= 0)
            {
                remind = true;
                if (_remindChip != null) { _remindChip.Checked = true; _remindChip.Invalidate(); }
            }
            int hh = 0, mm = 0;
            List<int> days = null;
            int monthDay = 0;

            if (remind)
            {
                if (!_taskTime.TryGet(out hh, out mm))
                {
                    MessageBox.Show(this, "提醒时间没填好，小时填 0-23、分钟填 0-59。", "提示");
                    return;
                }

                bool monthly = _taskPeriod.SelectedIndex == 1;
                if (monthly)
                {
                    if (_taskDayMenu.SelectedIndex < 0)
                    {
                        MessageBox.Show(this, "选了「每月」，得先在下拉菜单里选几号。", "提示");
                        return;
                    }
                    monthDay = _taskDayMenu.SelectedIndex + 1;
                }
                else if (_taskDayMenu.SelectedIndex >= 0)
                {
                    days = new List<int> { _taskDayMenu.SelectedIndex + 1 }; // 周一=1 … 周日=7
                }
                // 每周但没选周几 → 按「每天」提醒
            }

            _tasks.Add(new TaskItem { Text = text, Done = false, Time = DateTime.Now.ToString("MM-dd HH:mm") });
            string remLabel = "";
            if (remind)
                remLabel = AlarmRow.DetailText(new AlarmItem
                {
                    Hour = hh,
                    Min = mm,
                    Daily = days == null && monthDay == 0,
                    Weekdays = days,
                    MonthDay = monthDay
                });
            LogCreated(text, remLabel);

            if (remind)
            {
                bool dup = _alarms.Any(a => a.Hour == hh && a.Min == mm && string.IsNullOrEmpty(a.Date) &&
                                            (a.Text ?? "") == text && SameWeekdays(a.Weekdays, days) && a.MonthDay == monthDay);
                if (!dup)
                {
                    _alarms.Add(new AlarmItem
                    {
                        Hour = hh,
                        Min = mm,
                        Daily = days == null && monthDay == 0,
                        Weekdays = days,
                        MonthDay = monthDay,
                        Enabled = true,
                        Text = text
                    });
                    _alarms.Sort((a, b) => (a.Hour * 60 + a.Min).CompareTo(b.Hour * 60 + b.Min));
                    SaveAlarms();
                    RenderAlarms();
                    RenderCalendar();
                }
            }

            _taskInput.Clear();
            SaveTasks();
            RenderTasks();
        }

        // 一句话加待办：解析出来的时间直接建成闹钟，不用再去下面选周几
        private void AddQuickTask(QuickRemind q)
        {
            string text = q.Text;
            if (text.Length == 0)
            {
                MessageBox.Show(this, "时间看懂了，事儿还没写。", "提示");
                return;
            }

            var al = q.ToAlarm(text);
            _tasks.Add(new TaskItem
            {
                Text = text,
                Done = false,
                Time = DateTime.Now.ToString("MM-dd HH:mm"),
                Date = q.Period == 3 ? q.Date : null
            });
            LogCreated(text, AlarmRow.DetailText(al));

            bool dup = _alarms.Any(a => a.Hour == al.Hour && a.Min == al.Min && (a.Text ?? "") == text
                                        && SameWeekdays(a.Weekdays, al.Weekdays) && a.MonthDay == al.MonthDay
                                        && (a.Date ?? "") == (al.Date ?? ""));
            if (!dup)
            {
                _alarms.Add(al);
                _alarms.Sort((a, b) => (a.Hour * 60 + a.Min).CompareTo(b.Hour * 60 + b.Min));
                SaveAlarms();
                RenderAlarms();
                RenderCalendar();
            }

            _taskInput.Clear();
            SaveTasks();
            RenderTasks();
            if (_collapsed) UpdateCapsuleInfo();
        }

        private static bool SameWeekdays(List<int> a, List<int> b)
        {
            if (a == null || a.Count == 0) return b == null || b.Count == 0;
            if (b == null || b.Count == 0) return false;
            return a.Count == b.Count && a.All(b.Contains);
        }

        private void LogCreated(string text, string reminder = null)
        {
            _history.Insert(0, new HistoryItem { Text = text, Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Reminder = reminder ?? "" });
            SaveHistory();
        }

        private void LogDone(string text)
        {
            // 找到最近一条同名、还没记完成时间的记录
            var rec = _history.FirstOrDefault(x => x.Text == text && string.IsNullOrEmpty(x.DoneAt));
            if (rec == null)
            {
                rec = new HistoryItem { Text = text, Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
                _history.Insert(0, rec);
            }
            rec.DoneAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            SaveHistory();
        }

        private void LogUndone(string text)
        {
            var rec = _history.FirstOrDefault(x => x.Text == text && !string.IsNullOrEmpty(x.DoneAt));
            if (rec == null) return;
            rec.DoneAt = null;
            SaveHistory();
        }

        private void ShowHistory()
        {
            // 老记录没有提醒信息，按同名闹钟补上，导出时也能带上
            foreach (var h in _history)
            {
                if (!string.IsNullOrEmpty(h.Reminder)) continue;
                var a = _alarms.FirstOrDefault(x => !string.IsNullOrEmpty(x.Text) && x.Text == h.Text);
                if (a != null) h.Reminder = AlarmRow.DetailText(a);
            }

            using (var dlg = new HistoryDialog(_history, SaveHistory))
                dlg.ShowDialog(this);
        }

        // ---------------- 完成统计 ----------------
        private void ShowStats()
        {
            DateTime today = DateTime.Today;
            int dow = ((int)today.DayOfWeek + 6) % 7;             // 周一=0
            DateTime weekStart = today.AddDays(-dow);

            var doneList = _history.Where(x => !string.IsNullOrEmpty(x.DoneAt)).ToList();
            var dates = new List<DateTime>();
            int todayCnt = 0, weekCnt = 0, monthCnt = 0;
            double sumMin = 0; int sumN = 0;

            foreach (var h in doneList)
            {
                DateTime dt;
                if (!DateTime.TryParse(h.DoneAt, out dt)) continue;
                dates.Add(dt.Date);
                if (dt.Date == today) todayCnt++;
                if (dt.Date >= weekStart && dt.Date <= today) weekCnt++;
                if (dt.Year == today.Year && dt.Month == today.Month) monthCnt++;

                DateTime c;
                if (DateTime.TryParse(h.Created, out c))
                {
                    double m = (dt - c).TotalMinutes;
                    if (m > 0) { sumMin += m; sumN++; }
                }
            }

            // 连续完成天数：今天还没完成就从昨天往前数
            var set = new HashSet<string>(dates.Select(d => d.ToString("yyyy-MM-dd")));
            int streak = 0;
            var cur = today;
            if (!set.Contains(cur.ToString("yyyy-MM-dd"))) cur = cur.AddDays(-1);
            while (set.Contains(cur.ToString("yyyy-MM-dd"))) { streak++; cur = cur.AddDays(-1); }

            string avgText = "还没有数据";
            if (sumN > 0)
            {
                double avg = sumMin / sumN;
                avgText = avg < 60 ? (Math.Round(avg) + " 分钟") : (Math.Floor(avg / 60) + " 小时 " + Math.Round(avg % 60) + " 分");
            }

            int undone = _tasks.Count(x => !x.Done);
            using (var dlg = new StatsDialog(todayCnt, weekCnt, monthCnt, doneList.Count, undone, streak, avgText))
                dlg.ShowDialog(this);
        }

        // ---------------- 计时器（右键设时长，到点响铃 + 文字提示） ----------------
        private int FocusSeconds
        {
            get
            {
                if (_cfg.FocusSec < 1) return 600;
                return Math.Min(10800, _cfg.FocusSec);
            }
        }

        private static string DurText(int sec)
        {
            if (sec < 0) sec = 0;
            int h = sec / 3600;
            int m = (sec % 3600) / 60;
            int s = sec % 60;
            if (h > 0) return h + ":" + m.ToString("00") + ":" + s.ToString("00");
            return m.ToString("00") + ":" + s.ToString("00");
        }

        private void ToggleFocus()
        {
            if (_focusTimer != null && _focusTimer.Enabled)
            {
                _focusTimer.Stop();
                _focusLeft = 0;
                RefreshFocusLabel();
                return;
            }

            _focusTotal = FocusSeconds;
            _focusLeft = _focusTotal;
            if (_focusTimer == null)
            {
                _focusTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                _focusTimer.Tick += (s, e) => FocusTick();
            }
            _focusTimer.Start();
            RefreshFocusLabel();
        }

        private void ShowTimerSetup()
        {
            int cur = (_focusTimer != null && _focusTimer.Enabled) ? _focusLeft : FocusSeconds;
            using (var dlg = new TimerDialog(cur))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (_focusTimer != null && _focusTimer.Enabled) _focusTimer.Stop();
                _cfg.FocusSec = dlg.TotalSeconds;
                SaveConfig();
                _focusLeft = 0;
                RefreshFocusLabel();
            }
        }

        private void FocusTick()
        {
            _focusLeft--;
            if (_focusLeft <= 0)
            {
                _focusLeft = 0;
                if (_focusTimer != null) _focusTimer.Stop();
                RefreshFocusLabel();
                string dur = DurText(_focusTotal);
                try
                {
                    using (var dlg = new AlarmDialog(dur, "设定的时间到了，休息一下吧", "计时结束"))
                        dlg.ShowDialog(this);
                }
                catch
                {
                    try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
                }
                return;
            }
            RefreshFocusLabel();
        }

        private void RefreshFocusLabel()
        {
            if (_btnFocus == null) return;
            bool run = _focusTimer != null && _focusTimer.Enabled;
            if (run)
            {
                _btnFocus.TextSize = 12f;
                _btnFocus.Text = (_focusLeft / 60).ToString("00") + ":" + (_focusLeft % 60).ToString("00");
            }
            else
            {
                _btnFocus.TextSize = 11f;
                _btnFocus.Text = "计时器 " + DurText(FocusSeconds);
            }
            if (_tip != null)
                _tip.SetToolTip(_btnFocus, run
                    ? "点一下停止计时"
                    : "左键开始计时，右键设置时长（现在 " + DurText(FocusSeconds) + "）");
            _btnFocus.Invalidate();
        }

        private void RenderTasks()
        {
            _taskFlow.SuspendLayout();
            _taskFlow.Controls.Clear();
            int rowWidth = Math.Max(140, _taskFlow.ClientSize.Width - 22);
            int view = _taskFilter == null ? 0 : _taskFilter.SelectedIndex;
            var shown = new List<TaskItem>();
            foreach (var t in _tasks)
            {
                if (view == 1 && t.Done) continue;                    // 未完成
                if (view == 2 && !t.Done) continue;                   // 已完成
                if (view == 3 && (t.Done || t.Pri != 2)) continue;    // 重要
                shown.Add(t);
            }
            foreach (var t in shown)
            {
                var row = new TaskRow { Item = t, Width = rowWidth, Height = 38 };
                var al = _alarms.FirstOrDefault(a => a.Enabled && !string.IsNullOrEmpty(a.Text) && (a.Text ?? "") == (t.Text ?? ""));
                if (al == null) al = _alarms.FirstOrDefault(a => !string.IsNullOrEmpty(a.Text) && (a.Text ?? "") == (t.Text ?? ""));
                if (al != null)
                {
                    row.ReminderOn = al.Enabled;
                    // 自身带日期的待办只显示提醒的几点几分，日期已经在右边显示过了
                    row.Reminder = !string.IsNullOrEmpty(al.Date) && !string.IsNullOrEmpty(t.Date)
                        ? al.Hour.ToString("00") + ":" + al.Min.ToString("00") + " 提醒"
                        : AlarmRow.DetailText(al);
                }
                row.Toggled += (s, e) =>
                {
                    t.Done = !t.Done;
                    if (t.Done) LogDone(t.Text);
                    else LogUndone(t.Text);
                    SaveTasks();
                    RenderTasks();
                };
                row.Deleted += (s, e) =>
                {
                    _tasks.Remove(t);
                    SaveTasks();
                    RenderTasks();
                };
                row.EditRequested += (s, e) => EditTask(t);
                row.MouseDown += TaskRow_MouseDown;
                row.MouseMove += TaskRow_MouseMove;
                row.MouseUp += TaskRow_MouseUp;
                _taskFlow.Controls.Add(row);
            }
            _taskFlow.ResumeLayout();
            _taskFlow.Invalidate();

            int done = _tasks.Count(x => x.Done);
            _lblStat.Text = "完成 " + done + "/" + _tasks.Count;
            if (_tip != null && _lblStat != null) _tip.SetToolTip(_lblStat, "点一下看完成统计");
            SyncSticker();
        }

        // ---------------- 待办：鼠标上下拖动调整顺序 ----------------
        private void TaskRow_MouseDown(object sender, MouseEventArgs e)
        {
            var row = sender as TaskRow;
            if (row == null || e.Button != MouseButtons.Left) return;
            if (row.HitDelete(e.Location)) return;   // 删除按钮不参与拖动
            if (_taskFilter != null && _taskFilter.SelectedIndex != 0) return;   // 筛选视图里先不拖，顺序按全部视图调
            _dragRow = row;
            _dragFrom = _tasks.IndexOf(row.Item);
            _dropAt = -1;
            _dragStartY = Cursor.Position.Y;
            _dragMoved = false;
        }

        private void TaskRow_MouseMove(object sender, MouseEventArgs e)
        {
            var row = sender as TaskRow;
            if (row == null || _dragRow != row) return;
            if ((Control.MouseButtons & MouseButtons.Left) == 0) return;
            if (!_dragMoved)
            {
                if (Math.Abs(Cursor.Position.Y - _dragStartY) < 5) return;   // 小抖动不算拖动
                _dragMoved = true;
                row.Dragging = true;
                row.Cursor = Cursors.SizeNS;
                row.Invalidate();
            }
            int lineY;
            int at = DropInsertIndexAt(_taskFlow.PointToClient(Cursor.Position), out lineY);
            if (at < 0) return;
            _dropAt = at;
            if (_taskFlow.DropLineY != lineY)
            {
                _taskFlow.DropLineY = lineY;
                _taskFlow.Invalidate();
            }
        }

        private void TaskRow_MouseUp(object sender, MouseEventArgs e)
        {
            var row = sender as TaskRow;
            if (row == null || _dragRow != row) return;
            _dragRow = null;
            if (!_dragMoved) return;
            _dragMoved = false;
            row.Dragging = false;
            row.SuppressClick = true;              // 拖完抬手别当成点击去改内容
            row.Cursor = Cursors.Hand;
            row.Invalidate();
            _taskFlow.DropLineY = -1;
            _taskFlow.Invalidate();

            int at = _dropAt;
            _dropAt = -1;
            if (at < 0 || _dragFrom < 0) return;
            int to = at > _dragFrom ? at - 1 : at;   // 先摘掉自己再插入
            MoveTask(_dragFrom, to);
            _dragFrom = -1;
        }

        // 光标处应该插到第几位（返回插入位置，lineY 给界面画一条落点提示线）
        private int DropInsertIndexAt(Point p, out int lineY)
        {
            lineY = -1;
            var rows = new List<TaskRow>();
            foreach (Control c in _taskFlow.Controls)
            {
                var r = c as TaskRow;
                if (r != null) rows.Add(r);
            }
            if (rows.Count == 0) return -1;

            for (int i = 0; i < rows.Count; i++)
            {
                var b = rows[i].Bounds;
                if (p.Y < b.Top + b.Height / 2) { lineY = b.Top - 2; return i; }        // 插到这行前面
                if (p.Y < b.Bottom) { lineY = b.Bottom + 1; return i + 1; }             // 插到这行后面
            }
            lineY = rows[rows.Count - 1].Bounds.Bottom + 1;
            return rows.Count;
        }

        // 把第 from 条移动到第 to 位
        private void MoveTask(int from, int to)
        {
            if (from < 0 || from >= _tasks.Count) return;
            if (to < 0) to = 0;
            if (to > _tasks.Count - 1) to = _tasks.Count - 1;
            if (to == from) return;
            var item = _tasks[from];
            _tasks.RemoveAt(from);
            _tasks.Insert(to, item);
            SaveTasks();
            RenderTasks();
        }

        // ---------------- 编辑待办 ----------------
        private void EditTask(TaskItem t)
        {
            if (t == null || t.Done) return;

            var al = _alarms.FirstOrDefault(a => a.Enabled && !string.IsNullOrEmpty(a.Text) && a.Text == t.Text);
            if (al == null) al = _alarms.FirstOrDefault(a => !string.IsNullOrEmpty(a.Text) && a.Text == t.Text);

            using (var dlg = new TaskEditDialog(t.Text, t.Date ?? "", al, t.Pri))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string oldText = t.Text;
                t.Text = dlg.TaskText;
                t.Date = dlg.DateText.Length > 0 ? dlg.DateText : null;
                t.Pri = dlg.Priority;

                if (dlg.RemindOn)
                {
                    List<int> days = null;
                    int monthDay = 0;
                    if (dlg.Mode == 2) days = new List<int> { dlg.DayIndex + 1 };
                    if (dlg.Mode == 3) monthDay = dlg.DayIndex + 1;

                    if (al == null)
                    {
                        al = new AlarmItem();
                        _alarms.Add(al);
                    }
                    al.Hour = dlg.Hour;
                    al.Min = dlg.Min;
                    al.Text = t.Text;
                    al.Date = null;
                    al.Daily = dlg.Mode == 1;
                    al.Weekdays = days;
                    al.MonthDay = monthDay;
                    al.Enabled = true;
                    _alarms.Sort((a, b) => (a.Hour * 60 + a.Min).CompareTo(b.Hour * 60 + b.Min));
                    SaveAlarms();
                    RenderAlarms();
                    RenderCalendar();
                }
                else if (al != null)
                {
                    _alarms.Remove(al);
                    al = null;
                    SaveAlarms();
                    RenderAlarms();
                    RenderCalendar();
                }

                string label = al == null ? "" : AlarmRow.DetailText(al);
                if (oldText != t.Text)
                {
                    var rec = _history.FirstOrDefault(x => x.Text == oldText);
                    if (rec != null) { rec.Text = t.Text; rec.Reminder = label; }
                }
                else
                {
                    var rec = _history.FirstOrDefault(x => x.Text == t.Text);
                    if (rec != null) rec.Reminder = label;
                }
                SaveHistory();

                SaveTasks();
                RenderTasks();
            }
        }

        // ---------------- 闹钟 ----------------
        private void AddAlarm()
        {
            int hh, mm;
            if (!_alarmTime.TryGet(out hh, out mm))
            {
                MessageBox.Show(this, "时间没填好，小时填 0-23、分钟填 0-59。", "提示");
                return;
            }
            string note = (_alarmText.Text ?? "").Trim();
            if (note.Length == 0) note = "";

            int mode = _segMode.SelectedIndex; // 0=一次 1=每天 2=每周 3=每月
            List<int> days = null;
            int monthDay = 0;
            if (mode == 2)
            {
                days = new List<int>();
                for (int i = 0; i < 7; i++) if (_dayToggles[i].On) days.Add(i + 1);
                if (days.Count == 0)
                {
                    MessageBox.Show(this, "选了「每周」，得先点出星期几（可以多选）。", "提示");
                    return;
                }
            }
            if (mode == 3)
            {
                if (_alarmMonthMenu.SelectedIndex < 0)
                {
                    MessageBox.Show(this, "选了「每月」，得先在下拉菜单里选几号。", "提示");
                    return;
                }
                monthDay = _alarmMonthMenu.SelectedIndex + 1;
            }

            foreach (var a in _alarms)
            {
                bool sameDays = (a.Weekdays == null && days == null) ||
                                (a.Weekdays != null && days != null && a.Weekdays.Count == days.Count && a.Weekdays.All(days.Contains));
                if (a.Hour == hh && a.Min == mm && string.IsNullOrEmpty(a.Date) && (a.Text ?? "") == note && sameDays && a.MonthDay == monthDay)
                {
                    MessageBox.Show(this, "这个时间的闹钟已经存在了。", "提示");
                    return;
                }
            }
            _alarms.Add(new AlarmItem { Hour = hh, Min = mm, Daily = mode == 1, Weekdays = days, MonthDay = monthDay, Enabled = true, Text = note });
            _alarms.Sort((a, b) => (a.Hour * 60 + a.Min).CompareTo(b.Hour * 60 + b.Min));
            _alarmText.Clear();
            SaveAlarms();
            RenderAlarms();
            RenderCalendar();
        }

        private void RenderAlarms()
        {
            _alarmFlow.SuspendLayout();
            _alarmFlow.Controls.Clear();
            int rowWidth = Math.Max(140, _alarmFlow.ClientSize.Width - 22);
            foreach (var a in _alarms)
            {
                var row = new AlarmRow { Item = a, Width = rowWidth, Height = 44 };
                row.ToggledDaily += (s, e) =>
                {
                    if (a.MonthDay > 0) { a.MonthDay = 0; a.Daily = false; }
                    else if (a.Weekdays != null && a.Weekdays.Count > 0) { a.Weekdays = null; a.Daily = false; }
                    else a.Daily = !a.Daily;
                    SaveAlarms();
                    RenderAlarms();
                };
                row.ToggledEnabled += (s, e) =>
                {
                    a.Enabled = !a.Enabled;
                    SaveAlarms();
                    RenderAlarms();
                };
                row.Deleted += (s, e) =>
                {
                    _alarms.Remove(a);
                    SaveAlarms();
                    RenderAlarms();
                    RenderCalendar();
                };
                _alarmFlow.Controls.Add(row);
            }
            _alarmFlow.ResumeLayout();
            _alarmFlow.Invalidate();
        }

        private void CheckAlarms()
        {
            var now = DateTime.Now;
            if (_collapsed) UpdateCapsuleInfo();
            if (now.Year != _minuteKey.Year || now.Month != _minuteKey.Month || now.Day != _minuteKey.Day || now.Hour != _minuteKey.Hour || now.Minute != _minuteKey.Minute)
            {
                _minuteKey = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
                _fired.Clear();
            }

            // 过期的定期提醒清掉
            string today = now.ToString("yyyy-MM-dd");
            int removed = _alarms.RemoveAll(a => !string.IsNullOrEmpty(a.Date) && string.CompareOrdinal(a.Date, today) < 0 && !a.Daily && a.MonthDay == 0 && (a.Weekdays == null || a.Weekdays.Count == 0));
            if (removed > 0)
            {
                SaveAlarms();
                RenderAlarms();
            }

            if (_alarms.Count == 0) return;

            int dow = ((int)now.DayOfWeek + 6) % 7 + 1; // 周一=1 … 周日=7
            foreach (var a in _alarms.ToList())
            {
                if (!a.Enabled) continue;
                if (!string.IsNullOrEmpty(a.Date) && a.Date != today) continue;

                bool weekly = a.Weekdays != null && a.Weekdays.Count > 0;
                if (weekly && !a.Weekdays.Contains(dow)) continue;

                bool monthly = a.MonthDay > 0;
                if (monthly && now.Day != a.MonthDay) continue;

                if (now.Hour == a.Hour && now.Minute == a.Min && now.Second <= 3)
                {
                    string key = a.Hour + ":" + a.Min + ":" + (weekly ? string.Join(",", a.Weekdays.OrderBy(x => x)) : (monthly ? "m" + a.MonthDay : (a.Daily ? "1" : "0"))) + ":" + (a.Date ?? "");
                    if (_fired.Contains(key)) continue;
                    _fired.Add(key);

                    string txt = a.Hour.ToString("00") + ":" + a.Min.ToString("00");
                    using (var dlg = new AlarmDialog(txt, a.Text))
                        dlg.ShowDialog(this);

                    if (!a.Daily && !weekly && !monthly)
                    {
                        _alarms.Remove(a);
                        SaveAlarms();
                        RenderAlarms();
                        RenderCalendar();
                    }
                    break;
                }
            }
        }

        // ---------------- 日历 ----------------
        private void RenderCalendar()
        {
            _calendar.Marks.Clear();
            foreach (var t in _tasks)
                if (!string.IsNullOrEmpty(t.Date)) _calendar.Marks.Add(t.Date);
            foreach (var a in _alarms)
                if (!string.IsNullOrEmpty(a.Date)) _calendar.Marks.Add(a.Date);
            _calendar.Invalidate();
        }

        private void OnDayClicked(DateTime date)
        {
            using (var dlg = new EventDialog(date))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string text = dlg.EventText;
                if (text.Length == 0) text = date.ToString("M月d日 ") + "待办";

                _tasks.Add(new TaskItem
                {
                    Text = text,
                    Done = false,
                    Time = DateTime.Now.ToString("MM-dd HH:mm"),
                    Date = date.ToString("yyyy-MM-dd")
                });
                LogCreated(text, dlg.AlarmOn ? dlg.Hour.ToString("00") + ":" + dlg.Min.ToString("00") + " 提醒" : "");
                SaveTasks();
                RenderTasks();

                if (dlg.AlarmOn)
                {
                    _alarms.Add(new AlarmItem
                    {
                        Hour = dlg.Hour,
                        Min = dlg.Min,
                        Daily = false,
                        Text = text,
                        Date = date.ToString("yyyy-MM-dd")
                    });
                    _alarms.Sort((a, b) => (a.Hour * 60 + a.Min).CompareTo(b.Hour * 60 + b.Min));
                    SaveAlarms();
                    RenderAlarms();
                }

                RenderCalendar();
            }
        }

        // ---------------- 计算器 ----------------
        private static string Pretty(string s)
        {
            return s.Replace("*", "×").Replace("/", "÷").Replace("-", "−");
        }

        private void CalcKey(string k)
        {
            if (_calcExpr == "错误") { _calcExpr = ""; _calcFresh = true; }

            switch (k)
            {
                case "C":
                    _calcExpr = "";
                    _calcFresh = true;
                    break;
                case "⌫":
                    if (_calcExpr.Length > 0) _calcExpr = _calcExpr.Substring(0, _calcExpr.Length - 1);
                    break;
                case "=":
                    CalcEquals();
                    break;
                case "±":
                    {
                        var m = Regex.Match(_calcExpr, @"(\d+\.?\d*)$");
                        if (m.Success)
                        {
                            double v = double.Parse(m.Value, CultureInfo.InvariantCulture);
                            _calcExpr = _calcExpr.Substring(0, m.Index) + (-v).ToString("0.########", CultureInfo.InvariantCulture);
                        }
                        break;
                    }
                case "%":
                    {
                        var m = Regex.Match(_calcExpr, @"(\d+\.?\d*)$");
                        if (m.Success)
                        {
                            double v = double.Parse(m.Value, CultureInfo.InvariantCulture);
                            _calcExpr = _calcExpr.Substring(0, m.Index) + (v / 100.0).ToString("0.########", CultureInfo.InvariantCulture);
                        }
                        break;
                    }
                case "÷":
                case "×":
                case "−":
                case "+":
                    {
                        string op = k == "÷" ? "/" : k == "×" ? "*" : k == "−" ? "-" : "+";
                        if (_calcExpr.Length == 0) return;
                        char last = _calcExpr[_calcExpr.Length - 1];
                        if (last == '+' || last == '-' || last == '*' || last == '/')
                            _calcExpr = _calcExpr.Substring(0, _calcExpr.Length - 1) + op;
                        else
                            _calcExpr += op;
                        _calcFresh = false;
                        break;
                    }
                default:
                    if (_calcFresh) { _calcExpr = ""; _calcFresh = false; }
                    _calcExpr += k;
                    break;
            }
            _calcDisplay.Update_Data(Pretty(_calcExpr), _calcExpr == "错误");
        }

        private void CalcEquals()
        {
            if (string.IsNullOrWhiteSpace(_calcExpr)) return;
            try
            {
                var v = Convert.ToDouble(new System.Data.DataTable().Compute(_calcExpr, ""), CultureInfo.InvariantCulture);
                string s = Math.Abs(v) < 1e15 ? v.ToString("0.########", CultureInfo.InvariantCulture) : v.ToString("G6", CultureInfo.InvariantCulture);
                _calcExpr = s;
                _calcFresh = true;
                _calcDisplay.Update_Data(Pretty(_calcExpr), false);
            }
            catch
            {
                _calcExpr = "错误";
                _calcFresh = true;
                _calcDisplay.Update_Data("错误", true);
            }
        }

        // ---------------- 快捷应用 ----------------
        // 解析 .lnk，拿到它真正指向的程序、启动参数和起始位置。
        // 桌面上的快捷方式只是层壳，壳删了里面还在，所以框里存壳里面的东西，不存壳。
        private static bool TryResolveLnk(string lnk, out string target, out string args, out string workDir)
        {
            target = ""; args = ""; workDir = "";
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return false;
                dynamic sh = Activator.CreateInstance(t);
                dynamic sc = sh.CreateShortcut(lnk);
                target = ((string)sc.TargetPath ?? "").Trim();
                args = ((string)sc.Arguments ?? "").Trim();
                workDir = ((string)sc.WorkingDirectory ?? "").Trim();
                if (target.Length == 0) return false;
                return File.Exists(target) || Directory.Exists(target);
            }
            catch { return false; }
        }

        private static string AppKey(QuickApp a)
        {
            return (!string.IsNullOrEmpty(a.Target) ? a.Target : a.Path) ?? "";
        }

        private void AddApp(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".lnk" && ext != ".exe" && ext != ".bat" && ext != ".cmd" && ext != ".url" && ext != ".msc")
            {
                MessageBox.Show(this, "只能拖入快捷方式或可执行文件。", "提示");
                return;
            }

            string name = Path.GetFileNameWithoutExtension(path);
            var app = new QuickApp { Path = path, Name = name };

            if (ext == ".lnk")
            {
                string t, a, w;
                if (TryResolveLnk(path, out t, out a, out w))
                {
                    // 存真实目标：桌面上的 .lnk 删了也不影响
                    app.Target = t;
                    app.Args = a;
                    app.WorkDir = w;
                }
                else
                {
                    // 解析不出来（应用商店应用、目标不是本地文件等）：把快捷方式本身复制一份到
                    // data\shortcuts，框里指向这份副本，桌面上的删掉也不影响
                    try
                    {
                        string dir = Path.Combine(_dataDir, "shortcuts");
                        Directory.CreateDirectory(dir);
                        string copy = Path.Combine(dir, name + ".lnk");
                        File.Copy(path, copy, true);
                        app.Path = copy;
                    }
                    catch { }
                }
            }

            string key = AppKey(app);
            if (_apps.Any(x => string.Equals(AppKey(x), key, StringComparison.OrdinalIgnoreCase))) return;

            _apps.Add(app);
            SaveApps();
            RenderApps();
        }

        private void RenderApps()
        {
            _appFlow.SuspendLayout();
            _appFlow.Controls.Clear();
            foreach (var app in _apps)
            {
                // 图标也从真实目标上取，不取桌面那个壳
                Image icon = Utility.LoadIcon(AppKey(app), 32);
                if (icon == null && !string.Equals(AppKey(app), app.Path, StringComparison.OrdinalIgnoreCase))
                    icon = Utility.LoadIcon(app.Path, 32);

                var tile = new AppTile { Item = app, Icon = icon };
                tile.Launch += (s, e) => LaunchApp(app);
                tile.MenuRequested += (s, e) => ShowAppMenu(app);
                tile.Removed += (s, e) =>
                {
                    _apps.Remove(app);
                    SaveApps();
                    RenderApps();
                };
                _appFlow.Controls.Add(tile);
            }
            _appFlow.ResumeLayout();
            _appFlow.Invalidate();
        }

        // 鼠标落在第几个磁贴上（左半算前面，右半算后面）
        private int AppIndexAt(Point p)
        {
            var cs = _appFlow.Controls;
            for (int i = 0; i < cs.Count; i++)
            {
                var c = cs[i];
                if (p.Y < c.Top) return i;
                if (p.Y <= c.Bottom && p.X < c.Left + c.Width / 2) return i;
            }
            return cs.Count;
        }

        private void MoveApp(QuickApp app, int index)
        {
            int from = _apps.IndexOf(app);
            if (from < 0) return;
            if (index > from) index--;
            if (index < 0) index = 0;
            if (index > _apps.Count - 1) index = _apps.Count - 1;
            if (index == from) return;

            _apps.RemoveAt(from);
            _apps.Insert(index, app);
            SaveApps();
            RenderApps();
        }

        private void ShowAppMenu(QuickApp app)
        {
            var menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                ShowCheckMargin = false,
                Padding = new Padding(4, 4, 4, 4),
                Renderer = new ToolStripProfessionalRenderer(new MenuColorTable())
            };
            menu.BackColor = Theme.Card;
            menu.ForeColor = Theme.TextColor;
            menu.Font = Theme.FR(13f);

            var miOpen = new ToolStripMenuItem("打开文件所在位置");
            miOpen.Click += (s, e) => OpenAppFolder(app);
            var miRename = new ToolStripMenuItem("更改名称");
            miRename.Click += (s, e) => RenameApp(app);

            menu.Items.Add(miOpen);
            menu.Items.Add(miRename);
            menu.Closed += (s, e) => BeginInvoke(new Action(() => { try { menu.Dispose(); } catch { } }));
            menu.Show(Cursor.Position);
        }

        private void OpenAppFolder(QuickApp app)
        {
            try
            {
                string target = AppKey(app);
                if (Directory.Exists(target))
                {
                    Process.Start("explorer.exe", "\"" + target + "\"");
                    return;
                }
                if (!File.Exists(target))
                {
                    MessageBox.Show(this, "找不到这个文件了：\n" + target, "提示");
                    return;
                }
                Process.Start("explorer.exe", "/select,\"" + target + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开所在位置：" + ex.Message, "提示");
            }
        }

        private void RenameApp(QuickApp app)
        {
            using (var dlg = new PromptDialog("更改名称", "显示在磁贴下面的名字", app.Name))
            {
                string v = dlg.ShowDialog(this);
                if (string.IsNullOrWhiteSpace(v)) return;
                app.Name = v.Trim();
                SaveApps();
                RenderApps();
            }
        }

        private void LaunchApp(QuickApp app)
        {
            try
            {
                string target = AppKey(app);
                if (!File.Exists(target) && !Directory.Exists(target))
                {
                    MessageBox.Show(this,
                        "找不到这个程序了：\n" + target + "\n\n它可能被移动、改名或卸载了，把它重新拖进框里就行。",
                        "提示");
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true,
                    WorkingDirectory = (!string.IsNullOrEmpty(app.WorkDir) && Directory.Exists(app.WorkDir))
                        ? app.WorkDir
                        : (Path.GetDirectoryName(target) ?? "")
                };
                if (!string.IsNullOrEmpty(app.Args)) psi.Arguments = app.Args;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开这个应用：" + ex.Message, "提示");
            }
        }

        // ---------------- 天气 ----------------
        private static string Fmt(double d)
        {
            return Math.Round(d, 0).ToString("0", CultureInfo.InvariantCulture);
        }

        private static void DescribeWeather(int code, out string icon, out string text)
        {
            if (code == 0) { icon = "☀"; text = "晴"; return; }
            if (code == 1) { icon = "🌤"; text = "晴间多云"; return; }
            if (code == 2) { icon = "⛅"; text = "多云"; return; }
            if (code == 3) { icon = "☁"; text = "阴"; return; }
            if (code == 45 || code == 48) { icon = "≡"; text = "雾"; return; }
            if (code >= 51 && code <= 57) { icon = "🌦"; text = "毛毛雨"; return; }
            if (code >= 61 && code <= 65) { icon = "🌧"; text = "雨"; return; }
            if (code == 66 || code == 67) { icon = "🌧"; text = "冻雨"; return; }
            if (code >= 71 && code <= 77) { icon = "❄"; text = "雪"; return; }
            if (code >= 80 && code <= 82) { icon = "🌧"; text = "阵雨"; return; }
            if (code == 85 || code == 86) { icon = "❄"; text = "阵雪"; return; }
            if (code >= 95) { icon = "⛈"; text = "雷阵雨"; return; }
            icon = "☁"; text = "未知";
        }

        private async Task RefreshWeatherAsync(bool loud)
        {
            try
            {
                var ci = CultureInfo.InvariantCulture;
                string url = "https://api.open-meteo.com/v1/forecast?latitude=" + _cfg.Lat.ToString(ci) +
                             "&longitude=" + _cfg.Lon.ToString(ci) +
                             "&current=temperature_2m,apparent_temperature,weather_code" +
                             "&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1";
                string json = await _http.GetStringAsync(url);

                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    var cur = root.GetProperty("current");
                    double temp = cur.GetProperty("temperature_2m").GetDouble();
                    double feels = cur.GetProperty("apparent_temperature").GetDouble();
                    int code = cur.GetProperty("weather_code").GetInt32();

                    var daily = root.GetProperty("daily");
                    double max = daily.GetProperty("temperature_2m_max")[0].GetDouble();
                    double min = daily.GetProperty("temperature_2m_min")[0].GetDouble();

                    string icon, text;
                    DescribeWeather(code, out icon, out text);

                    string detail = "最高 " + Fmt(max) + "°  最低 " + Fmt(min) + "°  体感 " + Fmt(feels) + "°";
                    string updated = "更新于 " + DateTime.Now.ToString("HH:mm");
                    _weather.Update_Data(_cfg.City, icon, Fmt(temp) + "°", text, detail, updated);
                }
            }
            catch
            {
                _weather.Update_Data(_cfg.City, "☁", "--°", "离线", "点这里换城市或重试", "获取失败");
                if (loud) MessageBox.Show(this, "天气获取失败，检查一下网络。", "提示");
            }
        }

        private async void ChangeCity()
        {
            string city;
            using (var dlg = new PromptDialog("换一座城市", "填城市名，比如 北京 / 上海 / 深圳", _cfg.City))
            {
                city = dlg.ShowDialog(this);
            }
            if (string.IsNullOrWhiteSpace(city)) return;

            try
            {
                string url = "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(city) + "&count=1&language=zh&format=json";
                string json = await _http.GetStringAsync(url);
                using (var doc = JsonDocument.Parse(json))
                {
                    if (!doc.RootElement.TryGetProperty("results", out var res) || res.GetArrayLength() == 0)
                    {
                        MessageBox.Show(this, "没找到这个城市，换个写法试试。", "提示");
                        return;
                    }
                    var r = res[0];
                    _cfg.City = r.TryGetProperty("name", out var n) ? n.GetString() : city;
                    _cfg.Lat = r.GetProperty("latitude").GetDouble();
                    _cfg.Lon = r.GetProperty("longitude").GetDouble();
                }
                SaveConfig();
                var unused = RefreshWeatherAsync(true);
            }
            catch
            {
                MessageBox.Show(this, "网络不太通，城市没换成。", "提示");
            }
        }

        // ---------------- 读写数据 ----------------
        // 原子写：先写 .tmp 并落盘，再整体换掉正式文件，换下来的旧内容留成 .bak
        // 这样就算写到一半断电 / 被占用，正式文件也不会变成空白
        private static void WriteJsonAtomic(string file, string text)
        {
            string tmp = file + ".tmp";
            string bak = file + ".bak";
            byte[] bytes = new UTF8Encoding(false).GetBytes(text ?? "");
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(file))
            {
                try { File.Replace(tmp, file, bak, true); return; }
                catch { }
                try { File.Copy(file, bak, true); } catch { }
                File.Copy(tmp, file, true);
                try { File.Delete(tmp); } catch { }
            }
            else
            {
                File.Move(tmp, file);
            }
        }

        private void SaveJson(string name, string json)
        {
            try { WriteJsonAtomic(Path.Combine(_dataDir, name), json); } catch { }
        }

        // 读列表：正式文件解析不出来（空文件 / 写到一半 / 手工改坏）就自动退回 .bak，并把备份内容写回正式文件
        // 两边都读不出来返回 null，内存里的数据保持不动，不会把人家的待办清空
        private List<T> LoadList<T>(string name, Func<T, bool> valid)
        {
            string file = Path.Combine(_dataDir, name);
            foreach (string path in new[] { file, file + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    string raw = File.ReadAllText(path);
                    if (raw.Trim().Length == 0) continue;
                    var list = JsonSerializer.Deserialize<List<T>>(raw, JsonOpt);
                    if (list == null) continue;
                    var clean = list.Where(x => x != null && valid(x)).ToList();
                    if (path != file) { try { WriteJsonAtomic(file, raw); } catch { } }
                    return clean;
                }
                catch { }
            }
            return null;
        }

        private void SaveConfig()
        {
            try
            {
                // 最小化到任务栏时（录音中关窗口就会这样）窗口坐标是 -32000、尺寸是 0，
                // 这种状态存下去下次启动会跑到屏幕外面，所以只在正常状态下记位置
                if (WindowState == FormWindowState.Normal && Width > 100 && Height > 100)
                {
                    _cfg.X = Location.X;
                    _cfg.Y = Location.Y;
                    _cfg.HasPos = true;
                    _cfg.Width = ClientSize.Width;
                    _cfg.Height = _collapsed ? _expandedHeight : ClientSize.Height;
                }
                WriteJsonAtomic(Path.Combine(_dataDir, "config.json"), JsonSerializer.Serialize(_cfg, JsonOpt));
            }
            catch { }
        }

        private void LoadConfig()
        {
            string file = Path.Combine(_dataDir, "config.json");
            bool ok = false;
            foreach (string path in new[] { file, file + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    string raw = File.ReadAllText(path);
                    if (raw.Trim().Length == 0) continue;
                    var c = JsonSerializer.Deserialize<AppConfig>(raw, JsonOpt);
                    if (c == null) continue;
                    _cfg = c;
                    ok = true;
                    if (path != file) { try { WriteJsonAtomic(file, raw); } catch { } }
                    break;
                }
                catch { }
            }
            if (!ok) _cfg = new AppConfig();

            ApplySavedTheme();
        }

        private static Color ParseColor(string s, Color def)
        {
            if (string.IsNullOrWhiteSpace(s)) return def;
            try { return ColorTranslator.FromHtml(s); }
            catch { return def; }
        }

        private void ApplySavedTheme()
        {
            Color bg = ParseColor(_cfg.BgColor, Theme.DefaultBg);
            Color tx = ParseColor(_cfg.TextColor, Theme.DefaultText);
            if (bg.ToArgb() == Theme.Bg.ToArgb() && tx.ToArgb() == Theme.TextColor.ToArgb()) return;
            ApplyTheme(bg, tx, false);
        }

        private void SaveTasks()
        {
            SaveJson("tasks.json", JsonSerializer.Serialize(_tasks, JsonOpt));
        }

        private void LoadTasks()
        {
            var list = LoadList<TaskItem>("tasks.json", x => !string.IsNullOrEmpty(x.Text));
            if (list == null) return;
            _tasks.Clear();
            _tasks.AddRange(list);
        }

        private void SaveAlarms()
        {
            SaveJson("alarms.json", JsonSerializer.Serialize(_alarms, JsonOpt));
        }

        private void LoadAlarms()
        {
            var list = LoadList<AlarmItem>("alarms.json", x => x.Hour >= 0 && x.Hour <= 23 && x.Min >= 0 && x.Min <= 59);
            if (list == null) return;
            _alarms.Clear();
            _alarms.AddRange(list);
        }

        private void SaveApps()
        {
            SaveJson("quickapps.json", JsonSerializer.Serialize(_apps, JsonOpt));
        }

        private void LoadApps()
        {
            var list = LoadList<QuickApp>("quickapps.json", x => !string.IsNullOrEmpty(x.Path));
            if (list == null) return;
            _apps.Clear();

            bool changed = false;
            foreach (var a in list)
            {
                // 老版本直接存的是桌面 .lnk 的路径，桌面上一删就成了死链；
                // 这里顺手补一次解析，换成真实目标并写回
                if (string.IsNullOrEmpty(a.Target) && string.IsNullOrEmpty(a.Args) &&
                    string.Equals(Path.GetExtension(a.Path), ".lnk", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(a.Path))
                {
                    string t, ar, w;
                    if (TryResolveLnk(a.Path, out t, out ar, out w))
                    {
                        a.Target = t; a.Args = ar; a.WorkDir = w; changed = true;
                    }
                }
                _apps.Add(a);
            }
            if (changed) SaveApps();
        }

        private void SaveAll()
        {
            SaveConfig();
            SaveTasks();
            SaveAlarms();
            SaveApps();
            SaveHistory();
        }

        private void SaveHistory()
        {
            SaveJson("history.json", JsonSerializer.Serialize(_history, JsonOpt));
        }

        private void LoadHistory()
        {
            var list = LoadList<HistoryItem>("history.json", x => !string.IsNullOrEmpty(x.Text));
            if (list == null) return;
            _history.Clear();
            _history.AddRange(list);
        }
    }

    // ============================ 在线升级进度框 ============================
    internal class UpdateProgressDialog : Form
    {
        private readonly Label _title;
        private readonly Label _msg;
        private readonly ProgressBar _bar;

        public UpdateProgressDialog() : this("软件更新", "桌小强 · 更新") { }

        public UpdateProgressDialog(string caption, string heading)
        {
            Text = caption;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(366, 134);
            BackColor = Theme.Bg;
            Font = Theme.F(12f, FontStyle.Regular);

            _title = new Label
            {
                Text = heading,
                Bounds = new Rectangle(20, 16, 326, 26),
                ForeColor = Theme.TextColor,
                Font = Theme.F(13f, FontStyle.Bold)
            };
            _msg = new Label
            {
                Text = "准备中…",
                Bounds = new Rectangle(20, 48, 326, 22),
                ForeColor = Theme.Sub
            };
            _bar = new ProgressBar
            {
                Bounds = new Rectangle(20, 80, 326, 8),
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Style = ProgressBarStyle.Continuous
            };

            Controls.Add(_title);
            Controls.Add(_msg);
            Controls.Add(_bar);
        }

        public void Report(string msg, int pct)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    _msg.Text = msg;
                    _bar.Value = Math.Max(0, Math.Min(100, pct));
                }));
            }
            catch { }
        }

        public void CloseSafe()
        {
            try
            {
                if (IsDisposed) return;
                if (!IsHandleCreated) { Close(); return; }
                BeginInvoke(new Action(() => { try { Close(); } catch { } }));
            }
            catch { }
        }
    }
}















