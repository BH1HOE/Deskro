using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Wave;

namespace DesktopNotes
{
    // ============================ 语音通话：声音通道 ============================
    // 信令走原来的 TCP 聊天通道（call / callacc / callrej / callbye），
    // 声音走 UDP 47823：16kHz 单声道 16bit，20ms 一个包，局域网里延迟大概 0.2~0.4 秒。
    internal class VoiceCall : IDisposable
    {
        public const int AudioPort = 47823;

        private const int Rate = 16000;
        private const byte Magic = 0x5A;
        private const int Head = 9;          // 1 字节魔数 + 8 字节会话标记

        public readonly string Id;
        public readonly LanPeer Peer;
        public readonly bool Outgoing;

        private UdpClient _udp;
        private WaveInEvent _mic;
        private WaveOutEvent _spk;
        private BufferedWaveProvider _buf;
        private IPEndPoint _dst;
        private readonly byte[] _tag = new byte[8];
        private volatile bool _run;
        private long _rx;
        private long _tx;

        public volatile bool Muted;      // 静音：只停发，不停收
        public volatile bool Sending;    // 接通后才开始发，呼叫中不往外送
        public bool Connected;
        public DateTime StartedAt = DateTime.MinValue;
        public string LastError = "";

        public long RxBytes { get { return Interlocked.Read(ref _rx); } }
        public long TxBytes { get { return Interlocked.Read(ref _tx); } }

        public VoiceCall(LanPeer peer, bool outgoing, string id)
        {
            Peer = peer;
            Outgoing = outgoing;
            Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id;

            // 双方都用通话 ID 的前 8 字节做包标记，能把别的会话、上次通话的残留包直接丢掉
            byte[] raw = Encoding.UTF8.GetBytes(Id);
            for (int i = 0; i < 8; i++) _tag[i] = i < raw.Length ? raw[i] : (byte)0;
        }

        public void SetTarget(string ip, int port)
        {
            try { _dst = new IPEndPoint(IPAddress.Parse(ip), port); } catch { _dst = null; }
        }

        // 打开麦克风和扬声器。失败就抛异常，由上层告诉用户
        public void OpenAudio()
        {
            if (_run) return;

            var u = new UdpClient();
            u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            u.Client.Bind(new IPEndPoint(IPAddress.Any, AudioPort));
            _udp = u;
            _run = true;

            // 收：抖动缓冲 200ms，缓冲满了丢最旧的，宁可短断也不能越积越延迟
            _buf = new BufferedWaveProvider(new WaveFormat(Rate, 16, 1));
            _buf.BufferDuration = TimeSpan.FromMilliseconds(200);
            _buf.DiscardOnBufferOverflow = true;

            _spk = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
            try
            {
                _spk.Init(_buf);
                _spk.Play();
            }
            catch (Exception ex)
            {
                _spk = null;
                CleanUp();
                LastError = "扬声器打不开：" + ex.Message;
                throw new InvalidOperationException(LastError);
            }

            // 发：设备可能有多个，第 0 个不行就往后找
            var fmt = new WaveFormat(Rate, 16, 1);
            Exception last = null;
            int count = 0;
            try { count = WaveInEvent.DeviceCount; } catch { count = 1; }
            if (count <= 0)
            {
                CleanUp();
                LastError = "没有找到可用的麦克风";
                throw new InvalidOperationException(LastError);
            }

            for (int i = 0; i < count; i++)
            {
                WaveInEvent mic = null;
                try
                {
                    mic = new WaveInEvent { WaveFormat = fmt, BufferMilliseconds = 20, NumberOfBuffers = 4, DeviceNumber = i };
                    mic.DataAvailable += OnMic;
                    mic.StartRecording();
                    _mic = mic;
                    break;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { if (mic != null) { mic.DataAvailable -= OnMic; mic.Dispose(); } } catch { }
                }
            }

            if (_mic == null)
            {
                CleanUp();
                LastError = "麦克风打不开：" + (last != null ? last.Message : "未知原因");
                throw new InvalidOperationException(LastError);
            }

            new Thread(RecvLoop) { IsBackground = true, Name = "zxb-call-rx" }.Start();
        }

        private void OnMic(object sender, WaveInEventArgs e)
        {
            if (!_run || !Sending || Muted || e.BytesRecorded <= 0) return;
            var udp = _udp;
            var dst = _dst;
            if (udp == null || dst == null) return;

            var pkt = new byte[Head + e.BytesRecorded];
            pkt[0] = Magic;
            Buffer.BlockCopy(_tag, 0, pkt, 1, 8);
            Buffer.BlockCopy(e.Buffer, 0, pkt, Head, e.BytesRecorded);
            try
            {
                udp.Send(pkt, pkt.Length, dst);
                Interlocked.Add(ref _tx, e.BytesRecorded);
            }
            catch { }
        }

        private void RecvLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            string peerIp = Peer != null ? (Peer.Ip ?? "") : "";

            while (_run)
            {
                try
                {
                    byte[] d = _udp.Receive(ref ep);
                    if (d == null || d.Length <= Head) continue;
                    if (d[0] != Magic) continue;
                    if (peerIp.Length > 0 && ep.Address.ToString() != peerIp) continue;

                    bool same = true;
                    for (int i = 0; i < 8; i++) { if (d[1 + i] != _tag[i]) { same = false; break; } }
                    if (!same) continue;

                    _buf.AddSamples(d, Head, d.Length - Head);
                    Interlocked.Add(ref _rx, d.Length - Head);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { }
                catch { }
            }
        }

        private void CleanUp()
        {
            _run = false;
            Sending = false;
            try { if (_mic != null) { _mic.DataAvailable -= OnMic; _mic.StopRecording(); } } catch { }
            try { if (_mic != null) _mic.Dispose(); } catch { }
            _mic = null;
            try { if (_spk != null) { _spk.Stop(); _spk.Dispose(); } } catch { }
            _spk = null;
            try { if (_udp != null) _udp.Close(); } catch { }
            _udp = null;
        }

        public void Dispose() { CleanUp(); }
    }

    // ============================ 语音通话：全局调度 ============================
    internal static class CallHub
    {
        public static LanService Svc;
        public static Form Owner;
        public static VoiceCall Current;

        private static CallForm _win;

        // 通话结束：附带一句可以直接写进聊天记录的说明
        public static event Action<LanPeer, string> Finished;

        public static bool Busy { get { return Current != null; } }

        // 主叫：先开音频但不发，等对方接听再开口
        public static void Start(LanPeer peer)
        {
            if (peer == null) return;
            if (Current != null)
            {
                MessageBox.Show("正在通话中，先挂断再打给下一个人。", "内部通讯");
                return;
            }
            if (VideoHub.Busy)
            {
                MessageBox.Show("正在视频通话中，先挂断再打电话。", "内部通讯");
                return;
            }

            peer = Fresh(peer);
            var vc = new VoiceCall(peer, true, null);
            vc.SetTarget(peer.Ip, VoiceCall.AudioPort);
            try { vc.OpenAudio(); }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "内部通讯");
                return;
            }

            Current = vc;
            ShowWindow(vc, CallForm.Mode.Calling);
            Signal(peer, "call", vc.Id);
        }

        public static void OnSignal(LanPeer peer, string kind, string id)
        {
            if (peer == null || string.IsNullOrEmpty(kind)) return;

            if (kind == "call")
            {
                if (Current != null || VideoHub.Busy)
                {
                    Signal(peer, "callrej", id);
                    return;
                }
                var vc = new VoiceCall(Fresh(peer), false, id);
                Current = vc;
                ShowWindow(vc, CallForm.Mode.Ringing);
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                return;
            }

            var cur = Current;
            if (cur == null) return;
            if (!string.IsNullOrEmpty(id) && cur.Id != id) return;

            if (kind == "callacc")
            {
                if (!cur.Outgoing || cur.Connected) return;
                cur.Connected = true;
                cur.StartedAt = DateTime.Now;
                cur.Sending = true;
                if (_win != null) _win.SetMode(CallForm.Mode.Talk);
                return;
            }

            if (kind == "callrej") { End(false, "对方拒绝了通话"); return; }
            if (kind == "callbye") { End(false, "对方已挂断"); return; }
        }

        // 接听（被叫）
        public static void Accept()
        {
            var vc = Current;
            if (vc == null) return;
            vc.SetTarget(vc.Peer.Ip, VoiceCall.AudioPort);
            try { vc.OpenAudio(); }
            catch (Exception ex)
            {
                Signal(vc.Peer, "callbye", vc.Id);
                End(false, ex.Message);
                return;
            }
            vc.Connected = true;
            vc.StartedAt = DateTime.Now;
            vc.Sending = true;
            Signal(vc.Peer, "callacc", vc.Id);
            if (_win != null) _win.SetMode(CallForm.Mode.Talk);
        }

        public static void ToggleMute()
        {
            var vc = Current;
            if (vc == null) return;
            vc.Muted = !vc.Muted;
            if (_win != null) _win.RefreshMute();
        }

        // notify=true 时告诉对方挂断；对方挂断/拒绝时不能再回一个 bye
        public static void Hangup()
        {
            var vc = Current;
            if (vc != null && vc.Connected) End(true, "已挂断");
            else if (vc != null) End(vc.Outgoing, "已取消");
        }

        public static void End(bool notify, string reason)
        {
            var vc = Current;
            Current = null;

            string line = null;
            if (vc != null)
            {
                if (vc.Connected && vc.StartedAt != DateTime.MinValue)
                {
                    var d = DateTime.Now - vc.StartedAt;
                    if (d.TotalSeconds < 0) d = TimeSpan.Zero;
                    line = "语音通话 " + ((int)d.TotalMinutes).ToString("00") + ":" + d.Seconds.ToString("00") + "（" + reason + "）";
                }
                else if (!string.IsNullOrEmpty(reason))
                {
                    line = "语音通话：" + reason;
                }

                if (notify) Signal(vc.Peer, "callbye", vc.Id);
                try { vc.Dispose(); } catch { }

                var fin = Finished;
                if (fin != null && !string.IsNullOrEmpty(line)) { try { fin(vc.Peer, line); } catch { } }
            }

            if (_win != null)
            {
                var w = _win;
                _win = null;
                try
                {
                    w.Ending = true;
                    w.CloseReason = reason;
                    w.Close();
                }
                catch { }
            }
        }

        // 主窗口关掉时兜底，别让麦克风一直开着
        public static void Shutdown()
        {
            var vc = Current;
            Current = null;
            if (vc != null) { try { vc.Dispose(); } catch { } }
            if (_win != null) { try { var w = _win; _win = null; w.Ending = true; w.Close(); } catch { } }
        }

        // 信令里带来的 peer 只有 IP 和昵称，去在线列表换一份带头像的
        private static LanPeer Fresh(LanPeer p)
        {
            if (p == null) return null;
            var svc = Svc;
            if (svc == null) return p;
            var r = svc.Resolve(p);
            return r ?? p;
        }

        private static void Signal(LanPeer peer, string kind, string callId)
        {
            var svc = Svc;
            if (svc == null || peer == null) return;
            var msg = new ChatMsg { Kind = kind, Text = callId ?? "" };
            Task.Run(() => { try { svc.SendTo(peer, msg); } catch { } });
        }

        private static void ShowWindow(VoiceCall vc, CallForm.Mode mode)
        {
            if (_win != null) { try { var w = _win; _win = null; w.Ending = true; w.Close(); } catch { } }
            var f = new CallForm(vc);
            _win = f;
            f.SetMode(mode);
            f.Show();
            f.Activate();
        }
    }

    // ============================ 语音通话：圆形按钮 ============================
    internal class CallBtn : Control
    {
        private bool _hover;
        public Color Fill = Theme.Accent;
        public Color TextColor = Color.White;

        public CallBtn()
        {
            Size = new Size(84, 34);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = Theme.F(13f, FontStyle.Regular);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, Width, Height);
            Color c = _hover ? Theme.Mix(Fill, Color.Black, 0.12) : Fill;
            Gfx.FillRound(g, c, rect, Height / 2);
            TextFit.Draw(g, Text ?? "", Font, TextColor, rect);
        }
    }

    // ============================ 语音通话：通话窗口 ============================
    internal class CallForm : Form
    {
        public enum Mode { Calling, Ringing, Talk }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);

        private const int W = 272;
        private const int H = 192;

        public bool Ending;
        public string CloseReason = "";

        private readonly VoiceCall _call;
        private readonly PictureBox _avatar;
        private readonly Label _name;
        private readonly Label _status;
        private readonly CallBtn _bLeft;
        private readonly CallBtn _bRight;
        private readonly System.Windows.Forms.Timer _tick;
        private int _ringSec;
        private bool _hasAvatar;

        private Mode _mode = Mode.Calling;

        public CallForm(VoiceCall call)
        {
            _call = call;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            ClientSize = new Size(W, H);
            KeyPreview = true;

            MouseDown += Drag;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) CallHub.Hangup(); };

            _avatar = new PictureBox
            {
                Bounds = new Rectangle((W - 48) / 2, 20, 48, 48),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Theme.Bg
            };
            ApplyAvatar();
            using (var p = new GraphicsPath())
            {
                p.AddEllipse(0, 0, 48, 48);
                _avatar.Region = new Region(p);
            }
            _avatar.MouseDown += Drag;
            Controls.Add(_avatar);

            _name = new Label
            {
                Text = call.Peer != null ? (call.Peer.Name ?? "") : "",
                Font = Theme.F(15f, FontStyle.Bold),
                ForeColor = Theme.TextColor,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleCenter,
                Bounds = new Rectangle(12, 76, W - 24, 22),
                AutoEllipsis = true
            };
            _name.MouseDown += Drag;
            Controls.Add(_name);

            _status = new Label
            {
                Text = "",
                Font = Theme.F(12.5f, FontStyle.Regular),
                ForeColor = Theme.Sub,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleCenter,
                Bounds = new Rectangle(10, 100, W - 20, 18)
            };
            _status.MouseDown += Drag;
            Controls.Add(_status);

            _bLeft = new CallBtn { Bounds = new Rectangle(44, 132, 84, 34) };
            _bLeft.Click += (s, e) => OnLeft();
            Controls.Add(_bLeft);

            _bRight = new CallBtn { Bounds = new Rectangle(144, 132, 84, 34) };
            _bRight.Click += (s, e) => OnRight();
            Controls.Add(_bRight);

            _tick = new System.Windows.Forms.Timer { Interval = 1000 };
            _tick.Tick += (s, e) => RefreshStatus();
            _tick.Start();

            Deactivate += (s, e) => { if (_mode == Mode.Ringing) { try { Activate(); } catch { } } };
        }

        private void Drag(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        // 有头像就画头像；暂时没有先显示首字，之后心跳把头像带回来会自己换上
        private void ApplyAvatar()
        {
            if (_avatar == null || _call == null || _call.Peer == null) return;

            var peer = _call.Peer;
            if (peer.Avatar == null && CallHub.Svc != null)
            {
                var fresh = CallHub.Svc.Resolve(peer);
                if (fresh != null) peer = fresh;
            }

            if (peer.Avatar == null && _hasAvatar) return;
            _avatar.Image = RoundAvatar(peer.Avatar, 48, peer.Name);
            _hasAvatar = peer.Avatar != null;
        }

        private static Image RoundAvatar(Image src, int size, string name)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                if (src != null)
                {
                    g.DrawImage(src, new Rectangle(0, 0, size, size));
                }
                else
                {
                    using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, 0, 0, size - 1, size - 1);
                    string ch = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1);
                    using (var f = Theme.F(20f, FontStyle.Bold))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(ch, f, Brushes.White, new RectangleF(0, 0, size, size), sf);
                }
            }
            return bmp;
        }

        public void SetMode(Mode m)
        {
            _mode = m;
            TopMost = (m == Mode.Ringing);
            switch (m)
            {
                case Mode.Calling:
                    _bLeft.Text = "取消";
                    _bLeft.Fill = Theme.Card;
                    _bLeft.TextColor = Theme.Sub;
                    _bLeft.Bounds = new Rectangle((W - 84) / 2, 132, 84, 34);
                    _bLeft.Visible = true;
                    _bRight.Visible = false;
                    break;

                case Mode.Ringing:
                    _ringSec = 0;
                    _bLeft.Text = "拒绝";
                    _bLeft.Fill = Color.FromArgb(242, 84, 75);
                    _bLeft.TextColor = Color.White;
                    _bLeft.Bounds = new Rectangle(44, 132, 84, 34);
                    _bLeft.Visible = true;
                    _bRight.Text = "接听";
                    _bRight.Fill = Color.FromArgb(34, 197, 94);
                    _bRight.TextColor = Color.White;
                    _bRight.Visible = true;
                    break;

                case Mode.Talk:
                    _bLeft.Text = "静音";
                    _bLeft.Fill = Theme.Card;
                    _bLeft.TextColor = Theme.Sub;
                    _bLeft.Bounds = new Rectangle(44, 132, 84, 34);
                    _bLeft.Visible = true;
                    _bRight.Text = "挂断";
                    _bRight.Fill = Color.FromArgb(242, 84, 75);
                    _bRight.TextColor = Color.White;
                    _bRight.Visible = true;
                    RefreshMute();
                    break;
            }
            RefreshStatus();
            PositionSelf();
        }

        public void RefreshMute()
        {
            if (_mode != Mode.Talk || _call == null) return;
            bool m = _call.Muted;
            _bLeft.Text = "麦克风";                       // 固定三个字，开/关靠底色区分
            _bLeft.Fill = m ? Color.FromArgb(96, 102, 112) : Theme.Card;
            _bLeft.TextColor = m ? Color.White : Theme.Sub;
            _bLeft.Invalidate();
        }

        public void RefreshStatus()
        {
            if (_call == null) return;
            if (!_hasAvatar) ApplyAvatar();
            switch (_mode)
            {
                case Mode.Calling:
                    _status.Text = "正在呼叫…";
                    if (_ringSec++ > 32) { CallHub.End(true, "对方没有接听"); }
                    break;

                case Mode.Ringing:
                    _status.Text = "邀请你语音通话";
                    _ringSec++;
                    if (_ringSec % 3 == 0) { try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
                    if (_ringSec > 40) CallHub.End(true, "未接听");
                    break;

                case Mode.Talk:
                    {
                        var t = DateTime.Now - _call.StartedAt;
                        if (t.TotalSeconds < 0) t = TimeSpan.Zero;
                        string clock = ((int)t.TotalMinutes).ToString("00") + ":" + t.Seconds.ToString("00");
                        string s = "通话中 " + clock;
                        if (t.TotalSeconds > 6 && _call.RxBytes == 0) s = "通话中 " + clock + " · 没收到声音";
                        _status.Text = s;
                        break;
                    }
            }
        }

        private void OnLeft()
        {
            if (_mode == Mode.Ringing)
            {
                var vc = CallHub.Current;
                if (vc != null) CallHub.End(false, "已拒绝");
                return;
            }
            if (_mode == Mode.Talk) { CallHub.ToggleMute(); return; }
            CallHub.Hangup();
        }

        private void OnRight()
        {
            if (_mode == Mode.Ringing) CallHub.Accept();
            else if (_mode == Mode.Talk) CallHub.Hangup();
        }

        private void PositionSelf()
        {
            var owner = CallHub.Owner;
            Rectangle r;
            if (owner != null && !owner.IsDisposed && owner.WindowState != FormWindowState.Minimized)
                r = owner.RectangleToScreen(owner.ClientRectangle);
            else
                r = Screen.PrimaryScreen.WorkingArea;

            int x = r.Right + 8;
            int y = Math.Max(0, r.Top + 40);
            var scr = Screen.FromRectangle(r).WorkingArea;
            if (x + Width > scr.Right) x = Math.Max(scr.Left, r.Left - Width - 8);
            if (y + Height > scr.Bottom) y = Math.Max(scr.Top, scr.Bottom - Height - 8);
            Location = new Point(x, y);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 14))
                Region = new Region(p);
            RefreshStatus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg);
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 14, 1f);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _tick.Stop();
            _tick.Dispose();
            base.OnFormClosed(e);
            if (!Ending) CallHub.End(true, "已挂断");
        }
    }
}