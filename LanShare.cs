using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;

namespace DesktopNotes
{
    // ============================ 局域网：在线设备 ============================
    internal class LanPeer
    {
        public string Id = "";
        public string Name = "";
        public string Ip = "";
        public int Port;
        public Image Avatar;
        public DateTime Seen = DateTime.Now;
    }

    // ============================ 局域网：发现服务 ============================
    // UDP 广播找同一网段的人，不需要服务器；两者之间后面用 TCP 直连聊天/传文件
    internal class LanService : IDisposable
    {
        public const int DiscoverPort = 47821;   // UDP 发现
        public const int ChatPort = 47822;       // TCP 聊天、传文件

        private readonly object _lk = new object();
        private readonly Dictionary<string, LanPeer> _peers = new Dictionary<string, LanPeer>();
        private UdpClient _udp;
        private Thread _th;
        private volatile bool _run;
        private DateTime _lastBeat = DateTime.MinValue;
        private byte[] _avBytes;
        private List<IPAddress> _casts = new List<IPAddress>();
        private DateTime _castAt = DateTime.MinValue;

        public readonly string MyId;
        public string Nick;
        public string LastError = "";

        private TcpListener _tcp;
        private Thread _acc;
        private string _recvDir = "";

        public bool Running { get { return _run; } }

        public event Action Changed;
        public event Action<LanPeer, ChatMsg> Incoming;
        public event Action<LanPeer, ChatMsg> FileStart;              // 对方开始发文件，先把气泡放出来
        public event Action<LanPeer, ChatMsg> FileProgress;           // 传输进度（收完那一次也走这里）
        public event Action<LanPeer, ChatMsg, string> FileFailed;     // 没传成，带原因
        // 语音通话信令：kind = call / callacc / callrej / callbye，附带通话 ID
        public event Action<LanPeer, string, string> CallSignal;
        // 视频通话信令：kind = vcall / vcacc / vrej / vbye / vmode，附带通话 ID 和画面来源（cam / screen）
        public event Action<LanPeer, string, string, string> VideoSignal;
        public event Action<LanPeer, string, System.Net.Sockets.NetworkStream> VideoStream;   // 画面走 TCP 流
        // 收文件前问一句，返回 false 就不收
        public Func<LanPeer, string, long, bool> Accepter;

        public LanService(string nick, Image avatar, string dataDir)
        {
            MyId = Guid.NewGuid().ToString("N");
            Nick = nick ?? "";
            _avBytes = PackAvatar(avatar);
            _recvDir = dataDir ?? "";
        }

        // 换了头像就重新打包，下一轮心跳广播出去
        public void RefreshAvatar(Image avatar)
        {
            _avBytes = PackAvatar(avatar);
        }

        // 把自己的头像压成 24×24 的小图带上，别人的列表里就能显示真头像
        private static byte[] PackAvatar(Image img)
        {
            if (img == null) return null;
            try
            {
                using (var bmp = new Bitmap(24, 24))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, new Rectangle(0, 0, 24, 24));
                    }
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            catch { return null; }
        }

        private static Image UnpackAvatar(string b64)
        {
            try
            {
                byte[] raw = Convert.FromBase64String(b64);
                using (var ms = new MemoryStream(raw))
                using (var tmp = Image.FromStream(ms))
                    return new Bitmap(tmp);
            }
            catch { return null; }
        }

        public bool Start()
        {
            if (_run) return true;
            try
            {
                var u = new UdpClient();
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.ExclusiveAddressUse = false;
                u.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoverPort));
                u.EnableBroadcast = true;
                _udp = u;
                _run = true;
                _th = new Thread(Loop) { IsBackground = true, Name = "zxb-lan" };
                _th.Start();
                Probe();
                StartChatServer();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _run = false;
                try { if (_udp != null) _udp.Close(); } catch { }
                _udp = null;
                return false;
            }
        }

        public void Stop()
        {
            if (!_run) return;
            try { SendPacket(BuildPacket(false, true)); } catch { }
            _run = false;
            try { if (_tcp != null) _tcp.Stop(); } catch { }
            try { if (_udp != null) _udp.Close(); } catch { }
            try { if (_th != null) _th.Join(600); } catch { }
            try { if (_acc != null) _acc.Join(600); } catch { }
            _tcp = null;
            lock (_lk) _peers.Clear();
            _udp = null;
        }

        public void Dispose() { Stop(); }

        public LanPeer[] Snapshot()
        {
            lock (_lk)
            {
                var now = DateTime.Now;
                return _peers.Values.Where(p => (now - p.Seen).TotalSeconds < 9)
                                    .OrderBy(p => p.Name, StringComparer.CurrentCulture)
                                    .ToArray();
            }
        }

        // 收消息、接来电时手里的 peer 只有 IP 和昵称，头像要去在线列表里按 ID / IP 找回来
        public LanPeer Resolve(LanPeer p)
        {
            if (p == null) return null;
            lock (_lk)
            {
                LanPeer hit;
                if (!string.IsNullOrEmpty(p.Id) && _peers.TryGetValue(p.Id, out hit)) return hit;
                foreach (var kv in _peers)
                    if (kv.Value.Ip == p.Ip) return kv.Value;
            }
            return p;
        }

        // ---------------- 收发 ----------------
        private void Loop()
        {
            try { _udp.Client.ReceiveTimeout = 400; } catch { }
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                try
                {
                    byte[] data = _udp.Receive(ref ep);
                    if (data != null && data.Length > 0) Handle(data, ep);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch { }

                if ((DateTime.Now - _lastBeat).TotalSeconds >= 2)
                {
                    _lastBeat = DateTime.Now;
                    try { SendPacket(BuildPacket(false, false)); } catch { }
                    DropStale();
                }
            }
        }

        private void Handle(byte[] data, IPEndPoint from)
        {
            string t = null, id = null, name = null, av = null;
            int port = ChatPort;
            try
            {
                using (var doc = JsonDocument.Parse(Encoding.UTF8.GetString(data)))
                {
                    var r = doc.RootElement;
                    JsonElement e;
                    if (r.TryGetProperty("t", out e) && e.ValueKind == JsonValueKind.String) t = e.GetString();
                    if (r.TryGetProperty("id", out e) && e.ValueKind == JsonValueKind.String) id = e.GetString();
                    if (r.TryGetProperty("name", out e) && e.ValueKind == JsonValueKind.String) name = e.GetString();
                    if (r.TryGetProperty("port", out e) && e.ValueKind == JsonValueKind.Number) port = e.GetInt32();
                    if (r.TryGetProperty("av", out e) && e.ValueKind == JsonValueKind.String) av = e.GetString();
                }
            }
            catch { return; }

            if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(id)) return;
            if (id == MyId) return;

            if (t == "who")
            {
                // 有人点了刷新，马上回一声，不用等下一轮心跳
                try { SendOne(BuildPacket(false, false), new IPEndPoint(from.Address, DiscoverPort)); } catch { }
                return;
            }
            if (t == "bye") { RemovePeer(id); return; }
            if (t != "hi") return;

            bool isNew = false, changed = false;
            lock (_lk)
            {
                LanPeer p;
                if (!_peers.TryGetValue(id, out p))
                {
                    p = new LanPeer { Id = id };
                    _peers[id] = p;
                    isNew = true;
                }
                string nm = name ?? "";
                string ip = from.Address.ToString();
                if (p.Name != nm) { p.Name = nm; changed = true; }
                if (p.Ip != ip) { p.Ip = ip; changed = true; }
                if (p.Port != port) { p.Port = port; changed = true; }
                if (av != null && p.Avatar == null)
                {
                    p.Avatar = UnpackAvatar(av);
                    if (p.Avatar != null) changed = true;
                }
                p.Seen = DateTime.Now;
            }
            if (isNew || changed) Fire();
        }

        private void DropStale()
        {
            bool any = false;
            lock (_lk)
            {
                var now = DateTime.Now;
                var dead = _peers.Where(kv => (now - kv.Value.Seen).TotalSeconds >= 9).Select(kv => kv.Key).ToArray();
                foreach (var k in dead) { _peers.Remove(k); any = true; }
            }
            if (any) Fire();
        }

        private void RemovePeer(string id)
        {
            bool any = false;
            lock (_lk) { any = _peers.Remove(id); }
            if (any) Fire();
        }

        private void Fire()
        {
            var h = Changed;
            if (h != null) { try { h(); } catch { } }
        }

        // ---------------- 聊天 / 传文件（TCP 直连，一条消息一个短连接） ----------------
        private void StartChatServer()
        {
            try
            {
                _tcp = new TcpListener(IPAddress.Any, ChatPort);
                _tcp.Start();
                _acc = new Thread(AcceptLoop) { IsBackground = true, Name = "zxb-chat" };
                _acc.Start();
            }
            catch (Exception ex) { LastError = "聊天端口打不开：" + ex.Message; }
        }

        private void AcceptLoop()
        {
            while (_run)
            {
                TcpClient c = null;
                try { c = _tcp.AcceptTcpClient(); }
                catch { if (!_run) break; Thread.Sleep(150); continue; }
                var cc = c;
                ThreadPool.QueueUserWorkItem(_ => HandleConn(cc));
            }
        }

        private void HandleConn(TcpClient c)
        {
            try
            {
                using (c)
                {
                    c.ReceiveTimeout = 10000;
                    var s = c.GetStream();
                    byte[] lb = new byte[4];
                    if (!ReadFull(s, lb, 4)) return;
                    int hl = BitConverter.ToInt32(lb, 0);
                    if (hl <= 0 || hl > 65536) return;
                    byte[] hb = new byte[hl];
                    if (!ReadFull(s, hb, hl)) return;

                    string t = "", fname = "", text = "", nick = "", pid = "", callid = "", mode = "";
                    int dur = 0;
                    long size = 0, resume = 0;
                    try
                    {
                        using (var doc = JsonDocument.Parse(Encoding.UTF8.GetString(hb)))
                        {
                            var r = doc.RootElement;
                            t = Str(r, "t"); fname = Str(r, "fname"); text = Str(r, "text");
                            nick = Str(r, "name"); pid = Str(r, "id");
                            callid = Str(r, "callid"); mode = Str(r, "mode");
                            dur = (int)Long(r, "dur"); size = Long(r, "size");
                            resume = Long(r, "resume");
                        }
                    }
                    catch { return; }

                    string ip = "";
                    try { ip = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString(); } catch { }
                    var peer = new LanPeer { Id = pid, Name = string.IsNullOrEmpty(nick) ? ip : nick, Ip = ip, Port = ChatPort };

                    // 画面流：这条连接接下来就是连续的画面数据，不能当普通消息处理
                    if (t == "vs")
                    {
                        try { c.ReceiveTimeout = 0; } catch { }   // 画面流是长连接，不能带 10 秒超时
                        var vst = VideoStream;
                        if (vst != null) { try { vst(peer, callid, s); } catch { } }
                        return;
                    }

                    // 语音通话信令：只是通知一句，不带音频数据
                    if (t == "call" || t == "callacc" || t == "callrej" || t == "callbye")
                    {
                        var cs = CallSignal;
                        if (cs != null) { try { cs(peer, t, callid); } catch { } }
                        return;
                    }

                    // 视频通话信令：vcall 里还带着画面来源；远程控制用 rcreq/rcacc/rcrej/rcstop
                    if (t == "vcall" || t == "vcacc" || t == "vrej" || t == "vbye" || t == "vmode" || t == "vneed"
                        || t == "rcreq" || t == "rcacc" || t == "rcrej" || t == "rcstop")
                    {
                        var vs = VideoSignal;
                        if (vs != null) { try { vs(peer, t, callid, mode); } catch { } }
                        return;
                    }

                    if (t == "text")
                    {
                        FireMsg(peer, new ChatMsg { Kind = "text", Text = text, Mine = false });
                        return;
                    }

                    if ((t == "file" || t == "voice") && size > 0)
                    {
                        if (t == "voice")
                        {
                            // 语音消息就几十 KB，一次收完，保持原来的样子
                            ReceiveVoice(s, peer, fname, size, dur);
                            return;
                        }
                        ReceiveFile(c, s, peer, fname, size, resume == 1);
                        return;
                    }
                }
            }
            catch { }
        }

        // ---------------- 收语音：几十 KB，一次收完 ----------------
        private void ReceiveVoice(NetworkStream s, LanPeer peer, string fname, long size, int dur)
        {
            try
            {
                string dir = Path.Combine(_recvDir, "语音消息");
                Directory.CreateDirectory(dir);
                string path = UniquePath(dir, SafeName(string.IsNullOrEmpty(fname) ? "未命名" : fname));

                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                {
                    var buf = new byte[64 * 1024];
                    long left = size;
                    while (left > 0)
                    {
                        int got = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
                        if (got <= 0) break;
                        fs.Write(buf, 0, got);
                        left -= got;
                    }
                }

                long real = 0;
                try { real = new FileInfo(path).Length; } catch { }
                if (real <= 0) { try { File.Delete(path); } catch { } return; }

                FireMsg(peer, new ChatMsg { Kind = "voice", FilePath = path, FileSize = real, Dur = dur, Mine = false });
            }
            catch { }
        }

        // 就用对方发来的原名；重名才在末尾加 (2)(3)，不加时间前缀
        private static string UniquePath(string dir, string safe)
        {
            string path = Path.Combine(dir, safe);
            if (!File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(safe);
            string ext = Path.GetExtension(safe);
            int n = 2;
            do
            {
                path = Path.Combine(dir, stem + " (" + n + ")" + ext);
                n++;
            }
            while (File.Exists(path));
            return path;
        }

        // ---------------- 收文件：先落 .part，断了能接着传 ----------------
        private void ReceiveFile(TcpClient c, NetworkStream s, LanPeer peer, string fname, long size, bool canResume)
        {
            string dir = Path.Combine(_recvDir, "接收文件");
            Directory.CreateDirectory(dir);
            string path = UniquePath(dir, SafeName(string.IsNullOrEmpty(fname) ? "未命名" : fname));
            string part = path + ".part";

            // 上次中断留下的半截文件，长度对得上就接着传
            long have = 0;
            try
            {
                if (File.Exists(part))
                {
                    long len = new FileInfo(part).Length;
                    if (len > 0 && len < size) have = len;
                    else if (len >= size) { try { File.Delete(part); } catch { } }
                }
            }
            catch { have = 0; }

            var msg = new ChatMsg
            {
                Kind = "file",
                Mine = false,
                FilePath = path,
                FileSize = size,
                Time = DateTime.Now.ToString("HH:mm"),
                Transferred = have,
                StartAt = DateTime.Now
            };

            // 先把气泡放出来，别让人对着空白界面等几个钟头
            var fst = FileStart;
            if (fst != null) { try { fst(peer, msg); } catch { } }

            // 新版发送端会等我一句「从哪开始」。这一步必须赶在问用户之前回，
            // 不然对方等不及会退回从 0 开始，两边就对不上了
            if (canResume) { if (!WriteLong(s, have)) return; }

            bool ok = true;
            var acc = Accepter;
            if (acc != null) { try { ok = acc(peer, fname, size); } catch { ok = false; } }
            if (!ok) { Fail(peer, msg, "已拒绝接收"); return; }

            if (canResume)
            {
                // 对方会把它实际要用的起点再发一遍，对不上就立刻停，绝不写坏文件
                long start;
                try
                {
                    c.ReceiveTimeout = 30000;
                    byte[] ob = new byte[8];
                    if (!ReadFull(s, ob, 8)) { Fail(peer, msg, "对方中断了连接"); return; }
                    start = BitConverter.ToInt64(ob, 0);
                }
                catch (Exception ex) { Fail(peer, msg, "和对方失去联系：" + ex.Message); return; }
                if (start != have) { Fail(peer, msg, "两边续传位置对不上，这次先取消了，请重新发一次"); return; }
            }

            try { c.ReceiveTimeout = 0; } catch { }   // 大文件传几小时都正常，不能有超时

            try
            {
                using (var fs = new FileStream(part, have > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (have > 0) fs.Seek(have, SeekOrigin.Begin);
                    var buf = new byte[256 * 1024];
                    long got = have;
                    int lastPct = -1;
                    var lastAt = DateTime.Now;
                    while (got < size)
                    {
                        int n = s.Read(buf, 0, (int)Math.Min(buf.Length, size - got));
                        if (n <= 0)
                        {
                            Fail(peer, msg, "连接断了，已收到 " + ChatView.SizeText(got) + "，再发一次会接着传");
                            return;
                        }
                        fs.Write(buf, 0, n);
                        got += n;
                        msg.Transferred = got;
                        var now = DateTime.Now;
                        int pct = (int)(got * 100 / size);
                        if (pct != lastPct || (now - lastAt).TotalMilliseconds > 250)
                        {
                            lastPct = pct; lastAt = now;
                            var fp = FileProgress;
                            if (fp != null) { try { fp(peer, msg); } catch { } }
                        }
                    }
                    fs.Flush();
                }
            }
            catch (Exception ex)
            {
                Fail(peer, msg, "传输中断：" + ex.Message);
                return;
            }

            try
            {
                if (File.Exists(path)) File.Delete(path);
                File.Move(part, path);
            }
            catch (Exception ex) { Fail(peer, msg, "收完了但改名失败：" + ex.Message); return; }

            msg.Transferred = size;
            var done = FileProgress;
            if (done != null) { try { done(peer, msg); } catch { } }
            FireMsg(peer, msg);
        }

        private void Fail(LanPeer peer, ChatMsg msg, string why)
        {
            msg.Error = why;
            var ff = FileFailed;
            if (ff != null) { try { ff(peer, msg, why); } catch { } }
        }

        private static bool WriteLong(NetworkStream s, long v)
        {
            try { s.Write(BitConverter.GetBytes(v), 0, 8); s.Flush(); return true; }
            catch { return false; }
        }

        private static string SafeName(string s)
        {
            foreach (char bad in Path.GetInvalidFileNameChars()) s = s.Replace(bad, '_');
            return s;
        }

        private static bool ReadFull(Stream s, byte[] buf, int len)
        {
            int off = 0;
            while (off < len)
            {
                int n = s.Read(buf, off, len - off);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        private static string Str(JsonElement r, string k)
        {
            JsonElement e;
            return r.TryGetProperty(k, out e) && e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : "";
        }

        private static long Long(JsonElement r, string k)
        {
            JsonElement e;
            if (r.TryGetProperty(k, out e))
            {
                if (e.ValueKind == JsonValueKind.Number) { long v; if (e.TryGetInt64(out v)) return v; }
                if (e.ValueKind == JsonValueKind.String) { long v; if (long.TryParse(e.GetString(), out v)) return v; }
            }
            return 0;
        }

        private void FireMsg(LanPeer p, ChatMsg m)
        {
            var h = Incoming;
            if (h != null) { try { h(p, m); } catch { } }
        }

        public bool SendTo(LanPeer p, ChatMsg m) { return SendTo(p, m, null); }

        public bool SendTo(LanPeer p, ChatMsg m, Action<long> onProgress)
        {
            LastError = "";
            if (p == null) { LastError = "找不到对方"; return false; }
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(p.Ip, p.Port <= 0 ? ChatPort : p.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(4000))
                    {
                        LastError = "对方没有响应（可能没开内部通讯，或被防火墙拦了）";
                        return false;
                    }
                    c.EndConnect(ar);

                    using (var s = c.GetStream())
                    {
                        long size = 0;
                        byte[] inline = null;
                        string fname = "";

                        if (m.Kind == "voice" && m.FilePath != null && File.Exists(m.FilePath))
                        {
                            inline = File.ReadAllBytes(m.FilePath);
                            size = inline.Length;
                            fname = Path.GetFileName(m.FilePath);
                        }
                        else if (m.Kind == "file" && m.FilePath != null && File.Exists(m.FilePath))
                        {
                            size = new FileInfo(m.FilePath).Length;
                            fname = Path.GetFileName(m.FilePath);
                        }

                        var h = new Dictionary<string, object>
                        {
                            ["t"] = m.Kind,
                            ["id"] = MyId,
                            ["name"] = Nick ?? "",
                            ["ts"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        };
                        if (m.Kind == "text") h["text"] = m.Text ?? "";
                        if (m.Kind == "call" || m.Kind == "callacc" || m.Kind == "callrej" || m.Kind == "callbye")
                            h["callid"] = m.Text ?? "";
                        if (m.Kind == "vcall" || m.Kind == "vcacc" || m.Kind == "vrej" || m.Kind == "vbye" || m.Kind == "vmode" || m.Kind == "vneed"
                            || m.Kind == "rcreq" || m.Kind == "rcacc" || m.Kind == "rcrej" || m.Kind == "rcstop")
                        {
                            h["callid"] = m.Text ?? "";
                            h["mode"] = m.Mode ?? "cam";
                        }
                        if (m.Kind == "file" || m.Kind == "voice")
                        {
                            h["fname"] = fname;
                            h["size"] = size;
                            if (m.Kind == "voice") h["dur"] = m.Dur;
                            if (m.Kind == "file") h["resume"] = 1;   // 告诉对方：我会等你给的断点
                        }

                        byte[] hb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(h));
                        s.Write(BitConverter.GetBytes(hb.Length), 0, 4);
                        s.Write(hb, 0, hb.Length);

                        if (size > 0)
                        {
                            if (inline != null)
                            {
                                s.Write(inline, 0, inline.Length);
                            }
                            else
                            {
                                long start = 0;
                                // 新版接收端会先给一句「从哪开始」；老版本不回话，等 6 秒就当从头传
                                try
                                {
                                    c.ReceiveTimeout = 6000;
                                    byte[] ab = new byte[8];
                                    if (ReadFull(s, ab, 8))
                                    {
                                        start = BitConverter.ToInt64(ab, 0);
                                        if (start < 0) { LastError = "对方拒收了这个文件"; return false; }
                                        if (start > size) start = 0;
                                        // 把我实际要用的起点回给对面，两边对不上对方会中止，绝不写坏文件
                                        s.Write(BitConverter.GetBytes(start), 0, 8);
                                        s.Flush();
                                    }
                                }
                                catch { start = 0; }
                                try { c.ReceiveTimeout = 0; } catch { }

                                using (var fs = File.OpenRead(m.FilePath))
                                {
                                    if (start > 0) fs.Seek(start, SeekOrigin.Begin);
                                    var buf = new byte[256 * 1024];
                                    long left = size - start;
                                    long sent = start;
                                    var lastAt = DateTime.Now;
                                    while (left > 0)
                                    {
                                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                                        if (n <= 0) break;
                                        s.Write(buf, 0, n);
                                        left -= n;
                                        sent += n;
                                        if (onProgress != null && (DateTime.Now - lastAt).TotalMilliseconds > 250)
                                        {
                                            lastAt = DateTime.Now;
                                            try { onProgress(sent); } catch { }
                                        }
                                    }
                                    if (left > 0) { LastError = "文件没读完，可能正被别的程序占用或已经被改动"; return false; }
                                    if (onProgress != null) { try { onProgress(sent); } catch { } }
                                }
                            }
                        }
                        s.Flush();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                LastError = "发送失败：" + ex.Message;
                return false;
            }
        }

        // ---------------- 组包 ----------------
        private byte[] BuildPacket(bool who, bool bye)
        {
            var d = new Dictionary<string, object>
            {
                ["t"] = bye ? "bye" : (who ? "who" : "hi"),
                ["id"] = MyId,
                ["name"] = Nick ?? "",
                ["port"] = ChatPort
            };
            if (!who && !bye && _avBytes != null && _avBytes.Length > 0)
                d["av"] = Convert.ToBase64String(_avBytes);
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(d));
        }

        public void Probe()
        {
            if (!_run) return;
            try { SendPacket(BuildPacket(true, false)); } catch { }
        }

        private void SendPacket(byte[] pkt)
        {
            SendOne(pkt, new IPEndPoint(IPAddress.Broadcast, DiscoverPort));
            foreach (var ip in SubnetCasts()) SendOne(pkt, new IPEndPoint(ip, DiscoverPort));
        }

        private void SendOne(byte[] pkt, IPEndPoint ep)
        {
            try { if (_udp != null) _udp.Send(pkt, pkt.Length, ep); } catch { }
        }

        // 有些路由器不放行 255.255.255.255，就再往各网段的广播地址发一份
        private List<IPAddress> SubnetCasts()
        {
            if ((DateTime.Now - _castAt).TotalSeconds < 20 && _casts.Count > 0) return _casts;
            var list = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] m = ua.IPv4Mask.GetAddressBytes();
                        if (ip.Length != 4 || m.Length != 4) continue;
                        var b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | (~m[i] & 0xFF));
                        var addr = new IPAddress(b);
                        if (!list.Any(x => x.Equals(addr))) list.Add(addr);
                    }
                }
            }
            catch { }
            _casts = list;
            _castAt = DateTime.Now;
            return list;
        }
    }

    // ============================ 局域网：一个人一块 ============================
    internal class PeerTile : Control
    {
        private readonly LanPeer _peer;
        private bool _hover;

        public LanPeer Peer { get { return _peer; } }

        public PeerTile(LanPeer peer)
        {
            _peer = peer;
            Width = 58;
            Height = 58;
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
            int s = 36;
            int ax = (Width - s) / 2;

            if (_hover)
            {
                using (var p = Gfx.Round(new Rectangle(ax - 4, -2, s + 8, s + 20), 8))
                using (var b = new SolidBrush(Theme.CardHi))
                    g.FillPath(b, p);
            }

            if (_peer != null && _peer.Avatar != null)
            {
                g.DrawImage(_peer.Avatar, new Rectangle(ax, 2, s, s));
            }
            else
            {
                using (var b = new SolidBrush(Theme.Accent))
                    g.FillEllipse(b, ax, 2, s, s);
                string ch = "?";
                if (_peer != null && !string.IsNullOrEmpty(_peer.Name)) ch = _peer.Name.Substring(0, 1);
                using (var f = Theme.F(16f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(ch, f, Brushes.White, new RectangleF(ax, 2, s, s), sf);
            }

            string nm = (_peer != null ? _peer.Name : "") ?? "";
            using (var f2 = Theme.F(12f, FontStyle.Regular))
                TextRenderer.DrawText(g, nm, f2, new Rectangle(0, 41, Width, 16), Theme.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // ============================ 局域网：刷新按钮 ============================
    internal class RefreshIcon : Control
    {
        private bool _hover;

        public RefreshIcon()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hover)
            {
                using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 6))
                using (var b = new SolidBrush(Theme.CardHi))
                    g.FillPath(b, p);
            }

            float s = Math.Min(Width, Height) - 10f;
            float cx = Width / 2f, cy = Height / 2f;
            var rect = new RectangleF(cx - s / 2f, cy - s / 2f, s, s);
            using (var pen = new Pen(Theme.Sub, 1.7f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, rect, 40f, 285f);
            }

            double a = 325 * Math.PI / 180;
            float px = cx + (float)(s / 2 * Math.Cos(a));
            float py = cy + (float)(s / 2 * Math.Sin(a));
            double ta = a + Math.PI / 2;
            float dx = (float)Math.Cos(ta), dy = (float)Math.Sin(ta);
            var pts = new PointF[]
            {
                new PointF(px + dx * 4.4f, py + dy * 4.4f),
                new PointF(px - dx * 1.0f - dy * 3.4f, py - dy * 1.0f + dx * 3.4f),
                new PointF(px - dx * 1.0f + dy * 3.4f, py - dy * 1.0f - dx * 3.4f)
            };
            using (var b = new SolidBrush(Theme.Sub))
                g.FillPolygon(b, pts);
        }
    }

    // ============================ 局域网栏（原天气栏的位置） ============================
    internal class LanPanel : Control
    {
        private readonly List<PeerTile> _tiles = new List<PeerTile>();
        private readonly RefreshIcon _refresh;
        private LanPeer[] _peers = new LanPeer[0];
        private int _scroll;
        private string _status = "";

        public string MyNick = "";

        public event Action RefreshClicked;
        public event Action<LanPeer> PeerClicked;

        public LanPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint, true);
            BackColor = Theme.Bg;

            _refresh = new RefreshIcon { Bounds = new Rectangle(0, 0, 24, 24) };
            _refresh.Click += (s, e) => { var h = RefreshClicked; if (h != null) h(); };
            Controls.Add(_refresh);
        }

        public Control RefreshButton { get { return _refresh; } }

        public void SetPeers(LanPeer[] peers, string status)
        {
            _peers = peers ?? new LanPeer[0];
            _status = status ?? "";

            foreach (var t in _tiles)
            {
                Controls.Remove(t);
                t.Dispose();
            }
            _tiles.Clear();

            foreach (var p in _peers)
            {
                var pr = p;
                var tile = new PeerTile(p);
                tile.Click += (s, e) => { var h = PeerClicked; if (h != null) h(pr); };
                _tiles.Add(tile);
                Controls.Add(tile);
            }

            int inner = Math.Max(60, Width - 28);
            int total = _tiles.Count * 64;
            int max = Math.Max(0, total - inner);
            if (_scroll > max) _scroll = max;
            if (_scroll < 0) _scroll = 0;

            LayoutTiles();
            Invalidate();
        }

        private void LayoutTiles()
        {
            int x = 14 - _scroll;
            foreach (var t in _tiles)
            {
                t.Location = new Point(x, 34);
                x += 64;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            try
            {
                using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                    Region = new Region(p);
            }
            catch { }
            if (_refresh != null) _refresh.Location = new Point(Math.Max(8, Width - 14 - 24), 7);
            LayoutTiles();
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int inner = Math.Max(60, Width - 28);
            int total = _tiles.Count * 64;
            int max = Math.Max(0, total - inner);
            if (max > 0)
            {
                _scroll -= Math.Sign(e.Delta) * 40;
                if (_scroll < 0) _scroll = 0;
                if (_scroll > max) _scroll = max;
                LayoutTiles();
            }
            base.OnMouseWheel(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Gfx.FillRound(g, Theme.Card, new Rectangle(0, 0, Width - 1, Height - 1), 12);

            using (var f = Theme.F(15f, FontStyle.Bold))
                TextRenderer.DrawText(g, "局域网互传", f, new Rectangle(14, 9, 92, 20), Theme.TextColor, TextFormatFlags.NoPrefix);

            if (!string.IsNullOrEmpty(MyNick))
            {
                using (var f2 = Theme.F(12f, FontStyle.Regular))
                    TextRenderer.DrawText(g, "我：" + MyNick, f2,
                        new Rectangle(104, 12, Math.Max(30, Width - 104 - 112), 18), Theme.Dim,
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }

            string cnt = "在线 " + _peers.Length + " 人";
            using (var f3 = Theme.F(12f, FontStyle.Regular))
                TextRenderer.DrawText(g, cnt, f3, new Rectangle(Width - 44 - 62, 12, 62, 18), Theme.Sub,
                    TextFormatFlags.Right | TextFormatFlags.NoPrefix);

            if (_peers.Length == 0)
            {
                string hint = string.IsNullOrEmpty(_status) ? "点右上角刷新，找找同一网络里的人" : _status;
                using (var f4 = Theme.F(12f, FontStyle.Regular))
                    TextRenderer.DrawText(g, hint, f4, new Rectangle(14, 40, Width - 28, 44), Theme.Dim,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }
    }
}

