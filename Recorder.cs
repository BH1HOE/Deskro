using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using NAudio.Wave;

namespace DesktopNotes
{
    // ============================ 录音引擎 ============================
    // 16kHz 单声道 16bit 采集 → 停止后转成体积最小的 MP3（失败退 AAC，再失败留 WAV）
    internal class Recorder : IDisposable
    {
        private WaveInEvent _wave;
        private WaveFileWriter _writer;
        private string _tempWav;
        private bool _recording;
        private readonly object _gate = new object();
        private readonly ManualResetEvent _stopped = new ManualResetEvent(false);

        public bool IsRecording { get { return _recording; } }

        // 有几种录音设备就试几种，第 0 个不行就往后找（默认麦克风一般排在最前）
        public void Start()
        {
            Exception last = null;
            int count = 0;
            try { count = WaveInEvent.DeviceCount; } catch { count = 1; }
            if (count <= 0) throw new InvalidOperationException("没有找到可用的麦克风");

            for (int i = 0; i < count; i++)
            {
                try
                {
                    Begin(i);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    CleanUp();
                }
            }
            throw last ?? new InvalidOperationException("麦克风打开失败");
        }

        private void Begin(int device)
        {
            _tempWav = Path.Combine(Path.GetTempPath(), "zxb_rec_" + DateTime.Now.ToString("yyyyMMddHHmmssfff") + ".wav");
            var fmt = new WaveFormat(16000, 16, 1);

            _writer = new WaveFileWriter(_tempWav, fmt);
            _stopped.Reset();

            _wave = new WaveInEvent { WaveFormat = fmt, BufferMilliseconds = 100, DeviceNumber = device };
            _wave.DataAvailable += OnData;
            _wave.RecordingStopped += OnStopped;
            _wave.StartRecording();
            _recording = true;
        }

        private void OnData(object sender, WaveInEventArgs e)
        {
            lock (_gate)
            {
                if (_writer == null) return;
                try { _writer.Write(e.Buffer, 0, e.BytesRecorded); } catch { }
            }
        }

        private void OnStopped(object sender, StoppedEventArgs e)
        {
            lock (_gate)
            {
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch { }
                    _writer = null;
                }
            }
            _stopped.Set();
        }

        private void CleanUp()
        {
            try { if (_wave != null) _wave.Dispose(); } catch { }
            _wave = null;
            lock (_gate)
            {
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch { }
                    _writer = null;
                }
            }
        }

        public string Stop(string dir)
        {
            if (!_recording) return null;
            _recording = false;

            try { _wave.StopRecording(); } catch { }
            _stopped.WaitOne(4000);

            lock (_gate)
            {
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch { }
                    _writer = null;
                }
            }
            try { if (_wave != null) _wave.Dispose(); } catch { }
            _wave = null;

            if (string.IsNullOrEmpty(_tempWav) || !File.Exists(_tempWav)) return null;
            if (new FileInfo(_tempWav).Length < 1024)
            {
                try { File.Delete(_tempWav); } catch { }
                return null;
            }

            Directory.CreateDirectory(dir);
            string name = "录音_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

            string f = TryEncode(_tempWav, Path.Combine(dir, name + ".mp3"), 64000, true);
            if (f == null) f = TryEncode(_tempWav, Path.Combine(dir, name + ".m4a"), 48000, false);
            if (f == null)
            {
                f = Path.Combine(dir, name + ".wav");
                try { File.Move(_tempWav, f); _tempWav = null; }
                catch { f = _tempWav; }
            }

            try { if (_tempWav != null && File.Exists(_tempWav)) File.Delete(_tempWav); } catch { }
            _tempWav = null;
            return f;
        }

        // 用系统自带的 Media Foundation 编码器压一遍，压不动就返回 null 让上层降级
        private static string TryEncode(string wav, string outFile, int bitRate, bool mp3)
        {
            try
            {
                using (var reader = new WaveFileReader(wav))
                {
                    if (mp3) MediaFoundationEncoder.EncodeToMp3(reader, outFile, bitRate);
                    else MediaFoundationEncoder.EncodeToAac(reader, outFile, bitRate);
                }
                if (File.Exists(outFile) && new FileInfo(outFile).Length > 1024) return outFile;
            }
            catch { }
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
            return null;
        }

        public void Dispose()
        {
            if (_recording) { try { _wave.StopRecording(); } catch { } }
            CleanUp();
        }
    }

    // ============================ 录音按钮 ============================
    internal class RecButton : Control
    {
        private Image _image;
        private bool _hover;

        // 图标自带的白色描边/留白会让圆环看着“套歪”，这里先把可见主体量出来，
        // 画的时候只取主体那块方形区域铺满按钮，圆环才能正好套住主体
        private Image _srcOwner;
        private RectangleF _srcRect;

        // 鼠标移上来那圈圆环的颜色，每个按钮各配一种
        public Color RingColor = Theme.Accent;

        public RecButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Image ButtonImage
        {
            get { return _image; }
            set { _image = value; _srcOwner = null; Invalidate(); }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        private RectangleF SourceRect()
        {
            if (_image == null) return RectangleF.Empty;
            if (ReferenceEquals(_srcOwner, _image)) return _srcRect;
            _srcOwner = _image;
            _srcRect = new RectangleF(0, 0, _image.Width, _image.Height);

            var bmp = _image as Bitmap;
            if (bmp == null) return _srcRect;

            int step = Math.Max(1, Math.Max(bmp.Width, bmp.Height) / 160);
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = 0; y < bmp.Height; y += step)
            {
                for (int x = 0; x < bmp.Width; x += step)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.A < 200) continue;
                    if ((c.R + c.G + c.B) / 3 >= 110) continue;   // 只认深色实体，白边和浅影子都不算
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return _srcRect;

            float w = maxX - minX + step, h = maxY - minY + step;
            float area = w * h / ((float)bmp.Width * bmp.Height);
            if (area < 0.45f || area > 0.995f) return _srcRect;    // 主体太小或本来就满画布，按原图用

            float cx = minX + w / 2f, cy = minY + h / 2f;
            // 主体接近方形时按短边取，进一步把残余白边挤出去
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
            int ox = (Width - s) / 2, oy = (Height - s) / 2;

            // 图片铺在底层、比圆再放大 1px，圆边上不会露出白缝；外圈细边最后画在上面
            if (_image != null)
            {
                var src = SourceRect();
                var ring = new Rectangle(ox, oy, s - 1, s - 1);
                var fill = new Rectangle(ox - 1, oy - 1, s + 1, s + 1);
                using (var clip = Gfx.Round(ring, s / 2))
                {
                    var old = g.Save();
                    g.SetClip(clip);
                    g.DrawImage(_image, fill, src, GraphicsUnit.Pixel);
                    g.Restore(old);
                }
            }

            if (_hover)
            {
                // 圆环以控件正中为圆心，半径留 1px，2px 粗细完整落在控件内
                float c = s / 2f;
                float rad = c - 1f;
                using (var pen = new Pen(RingColor, 2f))
                    g.DrawEllipse(pen, ox + c - rad, oy + c - rad, rad * 2f, rad * 2f);
            }
        }
    }

    // ============================ 保存提示条 ============================
    // 录完后在窗口右下角浮一小条，4 秒自动消失，点一下打开文件所在位置
    internal class RecordToast : Form
    {
        private readonly string _file;
        private readonly string _line1;
        private readonly string _line2;
        private readonly System.Windows.Forms.Timer _timer;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080;  // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        public RecordToast(string line1, string line2, string file)
        {
            _file = file;
            _line1 = line1 ?? "";
            _line2 = line2 ?? "";

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Theme.Card;
            Size = new Size(292, 64);
            Cursor = Cursors.Hand;
            try { Region = new Region(Gfx.Round(new Rectangle(0, 0, Width, Height), 10)); } catch { }

            _timer = new System.Windows.Forms.Timer { Interval = 4200 };
            _timer.Tick += (s, e) => { _timer.Stop(); Close(); };
            _timer.Start();

            Click += (s, e) => { try { Process.Start("explorer.exe", "/select,\"" + _file + "\""); } catch { } Close(); };
            MouseEnter += (s, e) => _timer.Stop();
            MouseLeave += (s, e) => { _timer.Stop(); _timer.Start(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (var b = new SolidBrush(Theme.Card))
                g.FillPath(b, p);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (var pen = new Pen(Theme.Line, 1f))
                g.DrawPath(pen, p);

            // 左边一个小红点，和录音按钮呼应
            using (var b = new SolidBrush(Color.FromArgb(226, 60, 60)))
                g.FillEllipse(b, new Rectangle(16, 27, 10, 10));

            using (var f = Theme.F(14f, FontStyle.Bold))
            using (var b = new SolidBrush(Theme.TextColor))
                g.DrawString(_line1, f, b, new PointF(34, 12));

            using (var f = Theme.F(11.5f, FontStyle.Regular))
            using (var b = new SolidBrush(Theme.Sub))
            {
                var rect = new RectangleF(34, 35, Width - 48, 18);
                using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(_line2, f, b, rect, sf);
            }
        }
    }
}