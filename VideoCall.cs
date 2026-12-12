using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Vortice.MediaFoundation;

namespace DesktopNotes
{
    // ============================ 视频通话：画面源 ============================
    // 摄像头走 Windows 自带的 Media Foundation，不额外带 native 库
    internal class CamSource
    {
        public int W = 480, H = 360;          // 发出去的尺寸
        public bool Flip;                      // 个别摄像头方向反了，右鍵菜单可翻
        public string Error = "";

        private IMFMediaSource _src;
        private IMFSourceReader _reader;
        private Thread _th;
        private volatile bool _run;
        private Bitmap _raw;
        private Bitmap _frame;
        private readonly object _lk = new object();
        private int _rawW = 640, _rawH = 480;

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        private static extern void CopyMemory(IntPtr d, IntPtr s, int n);

        private static bool _mfUp;

        private enum Fmt { Rgb32, Nv12, Yuy2, Mjpg, Rgb24, I420 }
        private Fmt _fmt = Fmt.Rgb32;
        private byte[] _buf;

        // 标准 FOURCC 格式：
        // NV12 摄像头最常见；YUY2 老摄像头；MJPG 每帧就是一张 JPEG
        private static readonly Guid G_NV12 = new Guid("3231564E-0000-0010-8000-00AA00389B71");
        private static readonly Guid G_YUY2 = new Guid("32595559-0000-0010-8000-00AA00389B71");
        private static readonly Guid G_MJPG = new Guid("47504A4D-0000-0010-8000-00AA00389B71");
        private static readonly Guid G_I420 = new Guid("30323449-0000-0010-8000-00AA00389B71");

        // 摄像头在独立 MTA 线程里打开和读帧：MediaFoundation 的对象不能在 UI 线程（STA）建完再跨套间读，
        // 那样在很多笔记本上会直接打不开或读一帧就断
        public bool Open()
        {
            var done = new ManualResetEventSlim(false);
            bool ok = false;

            _th = new Thread(() =>
            {
                try { ok = OpenCore(); }
                catch (Exception ex) { Error = "摄像头打不开：" + ex.Message; }
                finally { done.Set(); }
                if (ok) Loop();
            }) { IsBackground = true, Name = "zxb-cam" };
            _run = true;
            _th.Start();

            if (!done.Wait(15000)) { Error = "摄像头打不开：设备没有响应"; _run = false; return false; }
            if (!ok) _run = false;
            Log((ok ? "打开成功" : "打开失败") + " " + _rawW + "x" + _rawH + " " + _fmt + (string.IsNullOrEmpty(Error) ? "" : " 原因：" + Error));
            return ok;
        }

        private bool OpenCore()
        {
            if (!_mfUp) { MediaFactory.MFStartup(false); _mfUp = true; }
            Log("=== 打开摄像头 ===");

            using (var attrs = MediaFactory.MFCreateAttributes(2))
            {
                attrs.SourceType = CaptureDeviceAttributeKeys.SourceTypeVidcap;
                var found = MediaFactory.MFEnumDeviceSources(attrs);
                var devs = new List<IMFActivate>();
                if (found != null) foreach (var d in found) devs.Add(d);
                if (devs.Count == 0)
                {
                    Error = "这台电脑没找到摄像头（系统设置 → 隐私和安全性 → 摄像头 里要允许桌面应用使用）";
                    Log("没枚举到设备");
                    return false;
                }
                Log("枚举到 " + devs.Count + " 个设备");

                // 三种源读取器配置，从最保守试到最激进：
                // 有的系统/驱动不认那两个“视频处理”开关，写进去就回 E_INVALIDARG
                for (int kk = 0; kk < 2; kk++)
                {
                    int k = kk == 0 ? 1 : 0;   // 先“只开视频处理”（能借 MF 转 RGB32），再退回不设任何开关
                    for (int i = 0; i < devs.Count; i++)
                    {
                        try { _src = devs[i].ActivateObject<IMFMediaSource>(); }
                        catch (Exception ex)
                        {
                            Error = FriendlyCam(ex);
                            Log("设备" + (i + 1) + " 激活失败：" + Short(ex));
                            break;
                        }

                        try
                        {
                            using (var ra = MediaFactory.MFCreateAttributes(3))
                            {
                                if (k >= 1) ra.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u);
                                if (k >= 2) ra.Set(SourceReaderAttributeKeys.EnableAdvancedVideoProcessing, 1u);
                                _reader = MediaFactory.MFCreateSourceReaderFromMediaSource(_src, ra);
                            }
                        }
                        catch (Exception ex)
                        {
                            Error = "建读取器失败（配置" + (k + 1) + "）：" + FriendlyCam(ex);
                            Log("设备" + (i + 1) + " 配置" + (k + 1) + " 建读取器失败：" + Short(ex));
                            CleanUp();
                            try { devs[i].ShutdownObject(); } catch { }
                            continue;
                        }

                        bool ok = PickRgb32Size();
                        if (ok) Log("设备" + (i + 1) + " 配置" + (k + 1) + " 由 MF 转成 RGB32 " + _rawW + "x" + _rawH);
                        if (!ok) ok = PickNative();
                        if (!ok) { Log("设备" + (i + 1) + " 配置" + (k + 1) + " 原生格式没选中，试固定组合"); ok = PickFormat(); }
                        if (ok)
                        {
                            Log("成功：设备" + (i + 1) + " 配置" + (k + 1) + " " + _rawW + "x" + _rawH + " " + _fmt);
                            return true;
                        }
                        Log("设备" + (i + 1) + " 配置" + (k + 1) + " 不可用，换下一个");
                        CleanUp();
                        try { devs[i].ShutdownObject(); } catch { }
                    }
                }
            }

            if (string.IsNullOrEmpty(Error)) Error = "摄像头打不开：这台摄像头的画面格式转换不了";
            return false;
        }

        private static string Short(Exception ex)
        {
            string m = ex.Message ?? "";
            m = m.Replace("\r", " ").Replace("\n", " ");
            return m.Length > 160 ? m.Substring(0, 160) : m;
        }

        // 先请 MF 自己转成 RGB32（转换器最靠得住），尺寸用摄像头自报的
        private bool PickRgb32Size()
        {
            var sizes = new List<long>();
            for (int idx = 0; idx < 40; idx++)
            {
                IMFMediaType mt = null;
                try
                {
                    mt = _reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, idx);
                    if (mt == null) break;
                    sizes.Add((long)mt.GetUInt64(MediaTypeAttributeKeys.FrameSize));
                }
                catch { break; }
                finally { if (mt != null) { try { mt.Dispose(); } catch { } } }
            }

            foreach (var fs in sizes)
            {
                int w = (int)(fs >> 32), h = (int)(fs & 0xFFFFFFFF);
                if (w <= 0 || h <= 0) continue;
                if (TryType(VideoFormatGuids.Rgb32, w, h, Fmt.Rgb32)) return true;
            }
            return false;
        }

        // 直接用摄像头自报的原生格式，比硬猜分辨率靠谱
        private bool PickNative()
        {
            for (int idx = 0; idx < 40; idx++)
            {
                IMFMediaType mt = null;
                try
                {
                    mt = _reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, idx);
                    if (mt == null) break;

                    var sub = mt.GetGUID(MediaTypeAttributeKeys.Subtype);
                    ulong fs = mt.GetUInt64(MediaTypeAttributeKeys.FrameSize);
                    int w = (int)(fs >> 32), h = (int)(fs & 0xFFFFFFFF);   // 高32位=宽，低32位=高

                    Fmt f;
                    if (sub == VideoFormatGuids.Rgb32) f = Fmt.Rgb32;
                    else if (sub == G_NV12) f = Fmt.Nv12;
                    else if (sub == G_YUY2) f = Fmt.Yuy2;
                    else if (sub == G_MJPG) f = Fmt.Mjpg;
                    else if (sub == VideoFormatGuids.Rgb24) f = Fmt.Rgb24;
                    else if (sub == G_I420) f = Fmt.I420;
                    else { Log("原生格式" + idx + " 跳过 " + sub); continue; }

                    if (w <= 0 || h <= 0) continue;
                    _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, mt);
                    _rawW = w; _rawH = h; _fmt = f;
                    Log("原生格式" + idx + " 采用 " + f + " " + w + "x" + h);
                    return true;
                }
                catch (Exception ex)
                {
                    Log("原生格式" + idx + " 失败：" + Short(ex));
                }
                finally { if (mt != null) { try { mt.Dispose(); } catch { } } }
            }
            return false;
        }

        private static string FriendlyCam(Exception ex)
        {
            string m = ex.Message ?? "";
            if (m.Contains("0x80070005") || m.Contains("拒绝访问")) return "没有摄像头权限（系统设置 → 隐私和安全性 → 摄像头 里允许桌面应用）";
            if (m.Contains("0xC00D3704") || m.Contains("0xc00d3704")) return "摄像头被别的软件占用了（先关掉会议软件/相机）";
            if (m.Contains("0xC00D36B4") || m.Contains("0xc00d36b4")) return "摄像头不支持这种画面格式";
            return m;
        }

        private static void Log(string line)
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "cam.log"), DateTime.Now.ToString("MM-dd HH:mm:ss ") + line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        private bool PickFormat()
        {
            if (TryType(VideoFormatGuids.Rgb32, 640, 480, Fmt.Rgb32)) return true;
            if (TryType(VideoFormatGuids.Rgb32, 1280, 720, Fmt.Rgb32)) return true;
            if (TryType(G_NV12, 640, 480, Fmt.Nv12)) return true;
            if (TryType(G_NV12, 1280, 720, Fmt.Nv12)) return true;
            if (TryType(G_YUY2, 640, 480, Fmt.Yuy2)) return true;
            if (TryType(G_YUY2, 1280, 720, Fmt.Yuy2)) return true;
            if (TryType(G_MJPG, 640, 480, Fmt.Mjpg)) return true;
            if (TryType(G_MJPG, 1280, 720, Fmt.Mjpg)) return true;
            if (TryType(VideoFormatGuids.Rgb24, 640, 480, Fmt.Rgb24)) return true;
            if (TryType(VideoFormatGuids.Rgb24, 1280, 720, Fmt.Rgb24)) return true;
            if (TryType(G_I420, 640, 480, Fmt.I420)) return true;
            if (TryType(G_I420, 1280, 720, Fmt.I420)) return true;
            return false;
        }

        private bool TryType(Guid sub, int w, int h, Fmt fmt)
        {
            try
            {
                using (var mt = MediaFactory.MFCreateMediaType())
                {
                    mt.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mt.Set(MediaTypeAttributeKeys.Subtype, sub);
                    mt.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)h) | (((ulong)(uint)w) << 32));   // 高32位=宽，低32位=高
                    mt.Set(MediaTypeAttributeKeys.FrameRate, (ulong)((15UL << 32) | 1UL));
                    if (fmt == Fmt.Rgb32) mt.Set(MediaTypeAttributeKeys.DefaultStride, (uint)(w * 4));   // UINT32
                    if (fmt == Fmt.Rgb24) mt.Set(MediaTypeAttributeKeys.DefaultStride, (uint)(w * 3));
                    _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, mt);
                }
                _rawW = w;
                _rawH = h;
                _fmt = fmt;
                return true;
            }
            catch { return false; }
        }

        private void Loop()
        {
            while (_run)
            {
                try
                {
                    using (var sample = _reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None,
                                                           out int _, out SourceReaderFlag flags, out long _))
                    {
                        if (sample == null)
                        {
                            if ((flags & SourceReaderFlag.EndOfStream) != 0) break;
                            Thread.Sleep(20);
                            continue;
                        }
                        using (var buf = sample.ConvertToContiguousBuffer())
                        {
                            buf.Lock(out IntPtr p, out int max, out int cur);
                            try { Feed(p, cur); }
                            finally { buf.Unlock(); }
                        }
                    }
                }
                catch { Thread.Sleep(30); }
            }
        }

        private void Feed(IntPtr p, int len)
        {
            if (len <= 0) return;
            if (_fmt == Fmt.Rgb32)
            {
                int st = len / Math.Max(1, _rawH);
                if (st < _rawW * 4) st = _rawW * 4;
                StoreRgb(p, _rawW, _rawH, st);
                LogFirst(len, st);
                return;
            }

            if (_buf == null || _buf.Length < len) _buf = new byte[Math.Max(len, _rawW * _rawH * 2)];
            Marshal.Copy(p, _buf, 0, len);

            if (_fmt == Fmt.Mjpg) { StoreMjpg(_buf, len); LogFirst(len, 0); }
            else if (_fmt == Fmt.Nv12)
            {
                int st = Math.Max(_rawW, (int)((long)len * 2 / 3 / Math.Max(1, _rawH)));
                StoreNv12(_buf, _rawW, _rawH, st); LogFirst(len, st);
            }
            else if (_fmt == Fmt.Rgb24)
            {
                int st = Math.Max(_rawW * 3, len / Math.Max(1, _rawH));
                StoreRgb24(_buf, _rawW, _rawH, st); LogFirst(len, st);
            }
            else if (_fmt == Fmt.I420)
            {
                int st = Math.Max(_rawW, (int)((long)len * 2 / 3 / Math.Max(1, _rawH)));
                StoreI420(_buf, _rawW, _rawH, st); LogFirst(len, st);
            }
            else
            {
                int st = Math.Max(_rawW * 2, len / Math.Max(1, _rawH));
                StoreYuy2(_buf, _rawW, _rawH, st); LogFirst(len, st);
            }
        }

        private bool _loggedFirstS;

        // 首帧的格式/尺寸/字节数/行跨度写进日志，花屏能一眼看出是不是 stride 对不上
        private void LogFirst(int len, int stride)
        {
            if (_loggedFirstS) return;
            _loggedFirstS = true;
            Log("首帧 " + _fmt + " " + _rawW + "x" + _rawH + " 字节=" + len + " 行跨度=" + stride);
        }

        private void StoreRgb(IntPtr p, int w, int h, int stride)
        {
            EnsureRaw(w, h);
            var bd = _raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int sy = Flip ? (h - 1 - y) : y;
                    CopyMemory(IntPtr.Add(bd.Scan0, y * bd.Stride), IntPtr.Add(p, sy * stride), w * 4);
                }
            }
            finally { _raw.UnlockBits(bd); }
            ScaleInto(_raw);
        }

        // NV12：先一整片 Y，再交错的一片 UV
        private void StoreNv12(byte[] b, int w, int h, int stride)
        {
            EnsureRaw(w, h);
            int ySize = stride * h;
            if (b.Length < ySize + ySize / 2) return;

            var row = new byte[w * 4];
            var bd = _raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int sy = Flip ? (h - 1 - y) : y;
                    int yRow = sy * stride;
                    int uvRow = ySize + (sy / 2) * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int Y = b[yRow + x] - 16; if (Y < 0) Y = 0;
                        int uv = uvRow + (x & ~1);
                        int U = b[uv] - 128, V = b[uv + 1] - 128;
                        int r = (298 * Y + 409 * V + 128) >> 8;
                        int g = (298 * Y - 100 * U - 208 * V + 128) >> 8;
                        int bl = (298 * Y + 516 * U + 128) >> 8;
                        int o = x * 4;
                        row[o] = (byte)(bl < 0 ? 0 : bl > 255 ? 255 : bl);
                        row[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                        row[o + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        row[o + 3] = 255;
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), w * 4);
                }
            }
            finally { _raw.UnlockBits(bd); }
            ScaleInto(_raw);
        }

        // RGB24：每像素 3 字节
        private void StoreRgb24(byte[] b, int w, int h, int stride)
        {
            EnsureRaw(w, h);
            if (b.Length < stride * h) return;
            var row = new byte[w * 4];
            var bd = _raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int sy = Flip ? (h - 1 - y) : y;
                    int src = sy * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int o = x * 4, i2 = src + x * 3;
                        row[o] = b[i2 + 2];
                        row[o + 1] = b[i2 + 1];
                        row[o + 2] = b[i2];
                        row[o + 3] = 255;
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), w * 4);
                }
            }
            finally { _raw.UnlockBits(bd); }
            ScaleInto(_raw);
        }

        // I420：Y 平面 + U 平面 + V 平面（各占 1/4）
        private void StoreI420(byte[] b, int w, int h, int stride)
        {
            EnsureRaw(w, h);
            int ySize = stride * h;
            if (b.Length < ySize * 3 / 2) return;
            int uPlan = ySize, vPlan = ySize + ySize / 4;
            var row = new byte[w * 4];
            var bd = _raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int sy = Flip ? (h - 1 - y) : y;
                    int yRow = sy * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int Y = b[yRow + x] - 16; if (Y < 0) Y = 0;
                        int c = (sy / 2) * (stride / 2) + (x / 2);
                        int U = b[uPlan + c] - 128, V = b[vPlan + c] - 128;
                        int r = (298 * Y + 409 * V + 128) >> 8;
                        int g = (298 * Y - 100 * U - 208 * V + 128) >> 8;
                        int bl = (298 * Y + 516 * U + 128) >> 8;
                        int o = x * 4;
                        row[o] = (byte)(bl < 0 ? 0 : bl > 255 ? 255 : bl);
                        row[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                        row[o + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        row[o + 3] = 255;
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), w * 4);
                }
            }
            finally { _raw.UnlockBits(bd); }
            ScaleInto(_raw);
        }

        // YUY2：每 4 字节两个像素，共用一组 UV
        private void StoreYuy2(byte[] b, int w, int h, int stride)
        {
            EnsureRaw(w, h);
            if (b.Length < stride * h) return;

            var row = new byte[w * 4];
            var bd = _raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int sy = Flip ? (h - 1 - y) : y;
                    int src = sy * stride;
                    for (int x = 0; x < w; x += 2)
                    {
                        int Y0 = b[src] - 16, U = b[src + 1] - 128, Y1 = b[src + 2] - 16, V = b[src + 3] - 128;
                        src += 4;
                        for (int k = 0; k < 2; k++)
                        {
                            int Y = (k == 0 ? Y0 : Y1); if (Y < 0) Y = 0;
                            int r = (298 * Y + 409 * V + 128) >> 8;
                            int g = (298 * Y - 100 * U - 208 * V + 128) >> 8;
                            int bl = (298 * Y + 516 * U + 128) >> 8;
                            int o = (x + k) * 4;
                            if (o + 3 >= row.Length) break;
                            row[o] = (byte)(bl < 0 ? 0 : bl > 255 ? 255 : bl);
                            row[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                            row[o + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                            row[o + 3] = 255;
                        }
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), w * 4);
                }
            }
            finally { _raw.UnlockBits(bd); }
            ScaleInto(_raw);
        }

        // MJPG：一帧就是一张 JPEG，直接交给 GDI+ 解
        private void StoreMjpg(byte[] b, int len)
        {
            try
            {
                using (var ms = new MemoryStream(b, 0, len))
                using (var tmp = Image.FromStream(ms))
                using (var src = new Bitmap(tmp))
                    ScaleInto(src);
            }
            catch { }
        }

        private void EnsureRaw(int w, int h)
        {
            if (_raw == null || _raw.Width != w || _raw.Height != h)
            {
                if (_raw != null) _raw.Dispose();
                _raw = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            }
        }

        private void ScaleInto(Bitmap src)
        {
            lock (_lk)
            {
                if (_frame == null)
                    _frame = new Bitmap(W, H, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(_frame))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                    g.DrawImage(src, new Rectangle(0, 0, W, H));
                }
            }
        }

        // 取一帧（拿不到返回 null），调用方负责释放
        public Bitmap Grab()
        {
            lock (_lk)
            {
                if (_frame == null) return null;
                try { return (Bitmap)_frame.Clone(); } catch { return null; }
            }
        }

        private void CleanUp()
        {
            // 注意：不能在这里把 _run 置 false，否则一次失败的重试会把后面的读帧线程一起停掉
            try { if (_reader != null) { _reader.Dispose(); } } catch { }
            _reader = null;
            try { if (_src != null) { _src.Shutdown(); } } catch { }
            try { if (_src != null) { _src.Dispose(); } } catch { }
            _src = null;
        }

        public void Close()
        {
            _run = false;
            try { if (_th != null) _th.Join(300); } catch { }
            _th = null;
            CleanUp();
            lock (_lk)
            {
                if (_frame != null) { _frame.Dispose(); _frame = null; }
                if (_raw != null) { _raw.Dispose(); _raw = null; }
            }
        }
    }

    // 屏幕共享：直接截屏，比摄像头还简单
    internal class ScreenSource
    {
        public int W = 800, H = 450;

        private Bitmap _full;
        private Bitmap _small;
        private Rectangle _bounds = SystemInformation.VirtualScreen;

        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

        public string Error = "";

        public Bitmap Grab()
        {
            // 笔记本常常是 125%/150% 缩放：必须按“物理像素”截屏，否则只截到左上角一小块，对方看到的就是残缺桌面
            IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-4));   // PER_MONITOR_AWARE_V2
            try
            {
                int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                if (vw > 0 && vh > 0) _bounds = new Rectangle(vx, vy, vw, vh);

                if (_bounds.Width <= 0 || _bounds.Height <= 0) { Error = "读不到屏幕尺寸"; return null; }
                if (_full == null || _full.Width != _bounds.Width || _full.Height != _bounds.Height)
                {
                    if (_full != null) _full.Dispose();
                    _full = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format24bppRgb);
                }

                using (var g = Graphics.FromImage(_full))
                {
                    g.CopyFromScreen(_bounds.Left, _bounds.Top, 0, 0, _bounds.Size, CopyPixelOperation.SourceCopy);
                    DrawCursor(g);
                }

                if (_small == null) _small = new Bitmap(W, H, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(_small))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                    g.DrawImage(_full, new Rectangle(0, 0, W, H));
                }
                return (Bitmap)_small.Clone();
            }
            catch (Exception ex) { Error = "截屏失败：" + ex.Message; return null; }
            finally { try { SetThreadDpiAwarenessContext(old); } catch { } }
        }

        // 截屏不含鼠标，这里把鼠标补上，对方才知道你在点哪
        private void DrawCursor(Graphics g)
        {
            try
            {
                // 正在被别人远程操作时不画：这时小强自己的指针在跟着对方跑，
                // 画出来就成了一颗跟着乱窜的蓝点，反而看不清
                if (VideoHub.BeingControlledNow) return;

                POINT p;
                if (!GetCursorPos(out p)) return;
                float sx = (float)W / _bounds.Width;
                float sy = (float)H / _bounds.Height;
                int x = (int)((p.X - _bounds.Left) * sx);
                int y = (int)((p.Y - _bounds.Top) * sy);

                // 自己画一个缩到画面比例的小箭头（系统的 32px 光标直接塞进 800×450 会糊成一团色块）
                var arrow = new[]
                {
                    new Point(x, y),
                    new Point(x, y + 13),
                    new Point(x + 3, y + 10),
                    new Point(x + 6, y + 16),
                    new Point(x + 9, y + 14),
                    new Point(x + 6, y + 8),
                    new Point(x + 10, y + 8)
                };
                using (var b = new SolidBrush(Color.White))
                using (var pen = new Pen(Color.FromArgb(210, 20, 24, 30), 1.4f))
                {
                    g.FillPolygon(b, arrow);
                    g.DrawPolygon(pen, arrow);
                }
            }
            catch { }
        }

        public void Close()
        {
            if (_full != null) { _full.Dispose(); _full = null; }
            if (_small != null) { _small.Dispose(); _small = null; }
        }
    }

    // ============================ 视频通话：画面通道 ============================
    // 一帧 JPEG 切成 1150 字节的小包走 UDP，收端按帧号拼，拼不齐就整帧丢掉
    internal class VideoChannel : IDisposable
    {
        public const int Port = 47824;

        private const byte Magic = 0x56;
        private const int Head = 21;          // 1 魔数 + 8 会话 + 4 帧号 + 2 序号 + 2 总数 + 4 总长
        private const int Payload = 1150;

        public event Action<Bitmap> Frame;

        // 远程控制指令也走 47824 这个已经放行的端口，不再另开端口
        public event Action<int, int, int, int> Cmd;
        private const byte CtlMagic = 0x52;

        public void SendCtl(int type, int x, int y, int extra)
        {
            var udp = _udp;
            var dst = _dst;
            if (udp == null || dst == null) return;
            var p = new byte[16];
            p[0] = CtlMagic;
            Buffer.BlockCopy(_tag, 0, p, 1, 8);
            p[9] = (byte)type;
            p[10] = (byte)(x & 0xFF); p[11] = (byte)((x >> 8) & 0xFF);
            p[12] = (byte)(y & 0xFF); p[13] = (byte)((y >> 8) & 0xFF);
            p[14] = (byte)(extra & 0xFF); p[15] = (byte)((extra >> 8) & 0xFF);
            try { udp.Send(p, 16, dst); } catch { }
        }

        private UdpClient _udp;
        private IPEndPoint _dst;
        private readonly byte[] _tag = new byte[8];
        private volatile bool _run;
        private long _rx, _tx;

        private readonly object _lk = new object();
        private readonly Dictionary<uint, byte[][]> _parts = new Dictionary<uint, byte[][]>();
        private readonly Dictionary<uint, int> _got = new Dictionary<uint, int>();
        private uint _cur = 0;

        public long RxBytes { get { return Interlocked.Read(ref _rx); } }
        public long TxBytes { get { return Interlocked.Read(ref _tx); } }

        public VideoChannel(string id, int localPort = Port)
        {
            _localPort = localPort <= 0 ? Port : localPort;
            byte[] raw = Encoding.UTF8.GetBytes(id ?? "");
            for (int i = 0; i < 8; i++) _tag[i] = i < raw.Length ? raw[i] : (byte)0;
        }

        private readonly int _localPort;

        public void SetTarget(string ip)
        {
            try { _dst = new IPEndPoint(IPAddress.Parse(ip), Port); } catch { _dst = null; }
        }

        public void SetTarget(string ip, int port)
        {
            try { _dst = new IPEndPoint(IPAddress.Parse(ip), port); } catch { _dst = null; }
        }

        public bool Start()
        {
            try
            {
                var u = new UdpClient();
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.Client.Bind(new IPEndPoint(IPAddress.Any, _localPort));
                u.Client.ReceiveBufferSize = 1 << 20;
                _udp = u;
                _run = true;
                new Thread(RecvLoop) { IsBackground = true, Name = "zxb-video-rx" }.Start();
                return true;
            }
            catch { return false; }
        }

        public void Send(byte[] jpeg)
        {
            var udp = _udp;
            var dst = _dst;
            if (udp == null || dst == null || jpeg == null || jpeg.Length == 0) return;

            int total = (jpeg.Length + Payload - 1) / Payload;
            if (total > 65535) return;
            uint no = (uint)Interlocked.Increment(ref _frameNo);
            var pkt = new byte[Head + Payload];
            try
            {
                for (int i = 0; i < total; i++)
                {
                    int off = i * Payload;
                    int n = Math.Min(Payload, jpeg.Length - off);
                    pkt[0] = Magic;
                    Buffer.BlockCopy(_tag, 0, pkt, 1, 8);
                    Buffer.BlockCopy(BitConverter.GetBytes(no), 0, pkt, 9, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((ushort)i), 0, pkt, 13, 2);
                    Buffer.BlockCopy(BitConverter.GetBytes((ushort)total), 0, pkt, 15, 2);
                    Buffer.BlockCopy(BitConverter.GetBytes(jpeg.Length), 0, pkt, 17, 4);
                    Buffer.BlockCopy(jpeg, off, pkt, Head, n);
                    udp.Send(pkt, Head + n, dst);
                }
                Interlocked.Add(ref _tx, jpeg.Length);
            }
            catch { }
        }

        private int _frameNo;

        private void RecvLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                byte[] d;
                try { d = _udp.Receive(ref ep); }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }
                catch { continue; }

                if (d == null) continue;

                if (d[0] == CtlMagic)
                {
                    if (d.Length < 16) continue;
                    bool okc = true;
                    for (int i = 0; i < 8; i++) if (d[1 + i] != _tag[i]) { okc = false; break; }
                    if (!okc) continue;
                    int ct = d[9];
                    int cx = d[10] | (d[11] << 8);
                    int cy = d[12] | (d[13] << 8);
                    int ce = (short)(d[14] | (d[15] << 8));
                    var hc = Cmd;
                    if (hc != null) { try { hc(ct, cx, cy, ce); } catch { } }
                    continue;
                }

                if (d.Length <= Head || d[0] != Magic) continue;
                bool same = true;
                for (int i = 0; i < 8; i++) if (d[1 + i] != _tag[i]) { same = false; break; }
                if (!same) continue;

                uint no = BitConverter.ToUInt32(d, 9);
                int idx = BitConverter.ToUInt16(d, 13);
                int cnt = BitConverter.ToUInt16(d, 15);
                int total = BitConverter.ToInt32(d, 17);
                if (cnt <= 0 || idx < 0 || idx >= cnt || total <= 0 || total > 4 * 1024 * 1024) continue;

                byte[] whole = null;
                lock (_lk)
                {
                    if (no < _cur) continue;                       // 旧帧，直接扔
                    if (no > _cur)
                    {
                        _cur = no;
                        foreach (var k in new List<uint>(_parts.Keys)) if (k < no) { _parts.Remove(k); _got.Remove(k); }
                    }
                    byte[][] arr;
                    if (!_parts.TryGetValue(no, out arr)) { arr = new byte[cnt][]; _parts[no] = arr; _got[no] = 0; }
                    if (arr[idx] == null)
                    {
                        var body = new byte[d.Length - Head];
                        Buffer.BlockCopy(d, Head, body, 0, body.Length);
                        arr[idx] = body;
                        _got[no] = _got[no] + 1;
                    }
                    if (_got[no] == cnt)
                    {
                        whole = new byte[total];
                        int pos = 0;
                        bool ok = true;
                        for (int i = 0; i < cnt; i++)
                        {
                            var b = arr[i];
                            if (b == null || pos + b.Length > total) { ok = false; break; }
                            Buffer.BlockCopy(b, 0, whole, pos, b.Length);
                            pos += b.Length;
                        }
                        _parts.Remove(no);
                        _got.Remove(no);
                        if (!ok || pos != total) whole = null;
                    }
                }

                if (whole == null) continue;
                try
                {
                    Bitmap bmp;
                    using (var ms = new MemoryStream(whole))
                    using (var tmp = Image.FromStream(ms))
                        bmp = new Bitmap(tmp);
                    Interlocked.Add(ref _rx, whole.Length);
                    var h = Frame;
                    if (h != null) h(bmp);
                    else bmp.Dispose();
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _run = false;
            try { if (_udp != null) _udp.Close(); } catch { }
            _udp = null;
            lock (_lk) { _parts.Clear(); _got.Clear(); }
        }
    }

    // ============================ 视频通话：远程控制通道 ============================
    // 只传“鼠标在哪、按了哪个键”，一包 16 字节，走 UDP 47825
    internal class ControlChannel : IDisposable
    {
        public const int Port = 47825;

        private const byte Magic = 0x52;

        public const int Move = 1, LDown = 2, LUp = 3, RDown = 4, RUp = 5, Wheel = 6, KDown = 7, KUp = 8, KChar = 9;

        private UdpClient _udp;
        private IPEndPoint _dst;
        private readonly byte[] _tag = new byte[8];
        private volatile bool _run;

        public event Action<int, int, int, int> Cmd;   // type, x, y, extra

        public ControlChannel(string id)
        {
            byte[] raw = Encoding.UTF8.GetBytes(id ?? "");
            for (int i = 0; i < 8; i++) _tag[i] = i < raw.Length ? raw[i] : (byte)0;
        }

        public void SetTarget(string ip)
        {
            try { _dst = new IPEndPoint(IPAddress.Parse(ip), Port); } catch { _dst = null; }
        }

        public bool Start()
        {
            try
            {
                var u = new UdpClient();
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
                _udp = u;
                _run = true;
                new Thread(RecvLoop) { IsBackground = true, Name = "zxb-ctrl" }.Start();
                return true;
            }
            catch { return false; }
        }

        public void Send(int type, int x, int y, int extra)
        {
            var udp = _udp;
            var dst = _dst;
            if (udp == null || dst == null) return;

            var p = new byte[16];
            p[0] = Magic;
            Buffer.BlockCopy(_tag, 0, p, 1, 8);
            p[9] = (byte)type;
            p[10] = (byte)(x & 0xFF); p[11] = (byte)((x >> 8) & 0xFF);
            p[12] = (byte)(y & 0xFF); p[13] = (byte)((y >> 8) & 0xFF);
            p[14] = (byte)(extra & 0xFF); p[15] = (byte)((extra >> 8) & 0xFF);
            try { udp.Send(p, p.Length, dst); } catch { }
        }

        private void RecvLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                byte[] d;
                try { d = _udp.Receive(ref ep); }
                catch (ObjectDisposedException) { break; }
                catch { continue; }
                if (d == null || d.Length < 14 || d[0] != Magic) continue;

                bool same = true;
                for (int i = 0; i < 8; i++) if (d[1 + i] != _tag[i]) { same = false; break; }
                if (!same) continue;

                int type = d[9];
                int x = d[10] | (d[11] << 8);
                int y = d[12] | (d[13] << 8);
                int extra = d.Length >= 16 ? (short)(d[14] | (d[15] << 8)) : 0;
                var h = Cmd;
                if (h != null) { try { h(type, x, y, extra); } catch { } }
            }
        }

        public void Dispose()
        {
            _run = false;
            try { if (_udp != null) _udp.Close(); } catch { }
            _udp = null;
        }
    }

    // ============================ 视频通话：全局调度 ============================
    internal static class VideoHub
    {
        public static LanService Svc;
        public static Form Owner;

        public static event Action<LanPeer, string> Finished;

        internal class Session
        {
            public LanPeer Peer;
            public string Id;
            public bool Outgoing;
            public bool Connected;
            public bool Talking;
            public string Mode = "cam";        // 自己发什么：cam / screen
            public string RemoteMode = "cam";
            public VideoChannel Ch;
            public VoiceCall Audio;
            public CamSource Cam;
            public ScreenSource Screen;
            public Thread Sender;
            public volatile bool Run;
            public DateTime StartedAt;
            public string Hint = "";
            public Bitmap Local;               // 自己画面（给小窗预览）
            public readonly object Lk = new object();

            public ControlChannel Ctrl;        // 远程鼠标通道
            public string CtrlState = "none";  // 我控制对方：none / waiting / granted
            public bool CtrlAsk;               // 对方请求控制我，等我同意
            public bool CtrlIn;                // 对方正在控制我的鼠标
            public DateTime CtrlAt;            // 控制开始时间
            public DateTime FrameAt;           // 最近一次收到对方画面的时间
        }

        private static Session _s;
        private static VideoForm _win;

        // 两端必须是同一版才能互通画面，窗口状态栏和 vid.log 里都带上它
        public static readonly string Build = BuildStamp();

        private static string BuildStamp()
        {
            try
            {
                var f = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(f) && File.Exists(f))
                    return File.GetLastWriteTime(f).ToString("MMdd-HHmm");
            }
            catch { }
            return "?";
        }

        internal static void VLog(string line)
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "vid.log"),
                    DateTime.Now.ToString("MM-dd HH:mm:ss ") + (line ?? "") + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        public static bool Busy { get { return _s != null; } }

        public static void Start(LanPeer peer, string mode)
        {
            if (peer == null) return;
            if (_s != null) { MessageBox.Show("正在视频通话中，先挂断。", "内部通讯"); return; }
            if (CallHub.Busy) { MessageBox.Show("正在语音通话中，先挂断再开视频。", "内部通讯"); return; }

            var s = new Session { Peer = Fresh(peer), Outgoing = true, Id = Guid.NewGuid().ToString("N"), Mode = mode };
            var ch = new VideoChannel(s.Id);
            if (!ch.Start()) { MessageBox.Show("视频通道打不开（端口 47824 可能被占用）。", "内部通讯"); return; }
            ch.SetTarget(s.Peer.Ip);
            s.Ch = ch;

            _s = s;
            ShowWindow(s, VideoForm.Mode.Calling);
            Signal(s.Peer, "vcall", s.Id, s.Mode);
        }

        private static DateTime _lastNeed;

        // 收不到画面时，隔一会儿请对方重开一次采集（只在“只看对方”的那一端发）
        public static void RequestFrame()
        {
            var s = _s;
            if (s == null || !s.Connected || !s.Talking || s.Mode != "none") return;
            if (s.FrameAt != default(DateTime) && (DateTime.Now - s.FrameAt).TotalMilliseconds < 2500) return;
            if ((DateTime.Now - _lastNeed).TotalMilliseconds < 2500) return;
            _lastNeed = DateTime.Now;
            Signal(s.Peer, "vneed", s.Id, "screen");
        }

        public static void OnSignal(LanPeer peer, string kind, string id, string mode)
        {
            if (peer == null || string.IsNullOrEmpty(kind)) return;

            if (kind == "vcall")
            {
                if (_s != null) { Signal(peer, "vrej", id, "cam"); return; }
                // 远程协助：对方共享他的桌面，我只收不发；视频通话：双方互发摄像头
                var mm = string.IsNullOrEmpty(mode) ? "cam" : mode;
                var s = new Session { Peer = Fresh(peer), Outgoing = false, Id = id, Mode = mm == "screen" ? "none" : "cam", RemoteMode = mm };
                _s = s;
                ShowWindow(s, VideoForm.Mode.Ringing);
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                return;
            }

            var cur = _s;
            if (cur == null) return;
            if (!string.IsNullOrEmpty(id) && cur.Id != id) return;

            if (kind == "vcacc")
            {
                if (!cur.Outgoing || cur.Connected) return;
                if (!Connect(cur)) return;
                return;
            }
            if (kind == "vneed")
            {
                // 对方一直没收到画面：把他的采集源重建一次，通常能把卡死的截屏线程救回来
                if (cur.Mode == "screen")
                {
                    try { if (cur.Screen != null) cur.Screen.Close(); } catch { }
                    try { cur.Screen = new ScreenSource(); } catch { }
                }
                return;
            }
            if (kind == "vrej") { End(false, "对方拒绝了视频通话"); return; }
            if (kind == "vbye") { End(false, "对方已挂断"); return; }
            if (kind == "vmode")
            {
                cur.RemoteMode = string.IsNullOrEmpty(mode) ? "cam" : mode;
                if (_win != null) _win.RefreshStatus();
                return;
            }

            // 对方请我接管他的电脑（他在共享桌面，想让我帮他操作）
            if (kind == "rcreq")
            {
                if (cur.CtrlState == "granted") { Signal(cur.Peer, "rcacc", cur.Id, "screen"); return; }
                cur.CtrlAsk = true;
                if (_win != null) _win.RefreshStatus();
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                return;
            }
            // 对方同意我来操作他的电脑
            if (kind == "rcacc")
            {
                if (cur.CtrlState != "asked") return;
                cur.CtrlState = "none";
                cur.CtrlIn = true;              // 现在我被对方操作
                FocusUnderCursor();             // 别让键盘事件都落进我们自己的窗口
                if (_win != null) _win.RefreshStatus();
                return;
            }
            if (kind == "rcrej")
            {
                cur.CtrlState = "none";
                FlashHint(cur, "对方没有同意这次协助");
                return;
            }
            if (kind == "rcstop")
            {
                cur.CtrlState = "none";
                cur.CtrlIn = false;
                if (cur.Ctrl != null) { try { cur.Ctrl.Dispose(); } catch { } cur.Ctrl = null; }
                if (_win != null) _win.RefreshStatus();
                return;
            }
        }

        public static void Accept()
        {
            var s = _s;
            if (s == null) return;
            if (!Connect(s))
            {
                Signal(s.Peer, "vbye", s.Id, s.Mode);
                End(false, string.IsNullOrEmpty(s.Hint) ? "接不通" : s.Hint);
                return;
            }
            Signal(s.Peer, "vcacc", s.Id, s.Mode);
        }

        // 打通：开画面源、开声音、开收包
        private static bool Connect(Session s)
        {
            if (s.Connected) return true;

            if (s.Mode == "cam")
            {
                var cam = new CamSource();
                if (cam.Open()) s.Cam = cam;
                else
                {
                    s.Hint = cam.Error + "（本次只开语音）";
                    s.Mode = "none";
                }
            }
            else if (s.Mode == "screen")
            {
                s.Screen = new ScreenSource();
            }
            // Mode == "none"：我只收画面、不采集（远程协助里被邀请的那一端）

            if (s.Ch == null)
            {
                var ch = new VideoChannel(s.Id);
                if (!ch.Start()) { s.Hint = "视频通道打不开（端口 47824）"; return false; }
                ch.SetTarget(s.Peer.Ip);
                ch.Frame += bmp => PushRemote(bmp);
                s.Ch = ch;
            }
            else
            {
                s.Ch.Frame += bmp => PushRemote(bmp);
            }

            // 远程控制指令和画面共用这条通道（47824 本来就已放行）
            s.Ch.Cmd += (t, x, y, e) => ApplyRemote(t, x, y, e);

            // 声音：顺带把语音通道也开上，开不起来就只发画面
            try
            {
                var vc = new VoiceCall(s.Peer, s.Outgoing, s.Id + "a");
                vc.SetTarget(s.Peer.Ip, VoiceCall.AudioPort);
                vc.OpenAudio();
                vc.Connected = true;
                vc.StartedAt = DateTime.Now;
                vc.Sending = true;
                s.Audio = vc;
            }
            catch { s.Audio = null; }

            s.Connected = true;
            s.Talking = true;
            s.StartedAt = DateTime.Now;
            s.Run = true;
            s.Sender = new Thread(SendLoop) { IsBackground = true, Name = "zxb-video-tx" };
            s.Sender.Start();

            if (_win != null) _win.SetMode(VideoForm.Mode.Talk);
            return true;
        }

        // 画面走 TCP 47822（和聊天同一个已放行的端口）：Wi-Fi 下 UDP 分包丢一片整帧就废，对方永远“等画面”
        private static DateTime _lastNullBmp;

        private static string Short(Exception ex)
        {
            string m = (ex == null ? "" : ex.Message) ?? "";
            m = m.Replace("\r", " ").Replace("\n", " ");
            return m.Length > 160 ? m.Substring(0, 160) : m;
        }

        private static void SendLoop()
        {
            var s = _s;
            if (s == null) return;

            TcpClient tc = null;
            NetworkStream ns = null;
            int tcpFails = 0;

            while (s.Run)
            {
                if (s.Mode == "none") { Thread.Sleep(200); continue; }

                int fps = s.Mode == "cam" ? 12 : 8;
                int q = s.Mode == "cam" ? 55 : 50;
                Bitmap bmp = null;
                try
                {
                    // 先确保到对方的 TCP 流是通的（断了自己重连）
                    if (ns == null && tcpFails < 3)
                    {
                        try
                        {
                            tc = new TcpClient { NoDelay = true };
                            var ar = tc.BeginConnect(s.Peer.Ip, 47822, null, null);
                            if (!ar.AsyncWaitHandle.WaitOne(2000) || !tc.Connected) throw new IOException("连接超时");
                            tc.EndConnect(ar);
                            ns = tc.GetStream();
                            var head = Encoding.UTF8.GetBytes("{\"t\":\"vs\",\"callid\":\"" + s.Id + "\",\"name\":\"" + JsonEsc(NickName()) + "\",\"id\":\"" + JsonEsc(MyId()) + "\",\"bv\":\"" + Build + "\"}");
                            ns.Write(BitConverter.GetBytes(head.Length), 0, 4);
                            ns.Write(head, 0, head.Length);
                            tcpFails = 0;
                            VLog("发出画面流 → " + s.Peer.Ip + ":" + 47822 + " mode=" + s.Mode + " build=" + Build);
                        }
                        catch (Exception ex)
                        {
                            try { tc?.Close(); } catch { }
                            tc = null; ns = null; tcpFails++;
                            VLog("画面流连不上 " + s.Peer.Ip + ":" + 47822 + "（第" + tcpFails + "次）" + Short(ex));
                        }
                    }

                    bmp = s.Mode == "cam" ? (s.Cam != null ? s.Cam.Grab() : null) : (s.Screen != null ? s.Screen.Grab() : null);
                    if (bmp == null && (DateTime.Now - _lastNullBmp).TotalSeconds > 5)
                    {
                        _lastNullBmp = DateTime.Now;
                        VLog("取不到画面 mode=" + s.Mode + " cam=" + (s.Cam != null) + " screen=" + (s.Screen != null) +
                             (s.Cam != null && !string.IsNullOrEmpty(s.Cam.Error) ? " camErr=" + s.Cam.Error : ""));
                    }
                    if (bmp != null)
                    {
                        lock (s.Lk)
                        {
                            if (s.Local != null) s.Local.Dispose();
                            try { s.Local = (Bitmap)bmp.Clone(); } catch { s.Local = null; }
                        }
                        var jpeg = Jpeg(bmp, q);
                        if (jpeg != null)
                        {
                            if (ns != null)
                            {
                                var len = BitConverter.GetBytes(jpeg.Length);
                                ns.Write(len, 0, 4);
                                ns.Write(jpeg, 0, jpeg.Length);
                                ns.Flush();
                            }
                            else s.Ch.Send(jpeg);      // TCP 实在连不上才退回 UDP
                        }
                    }
                }
                catch
                {
                    try { ns?.Dispose(); } catch { }
                    try { tc?.Close(); } catch { }
                    ns = null; tc = null;
                }
                finally { if (bmp != null) bmp.Dispose(); }
                Thread.Sleep(1000 / Math.Max(4, fps));
            }

            try { ns?.Dispose(); } catch { }
            try { tc?.Close(); } catch { }
        }

        private static string NickName()
        {
            var svc = Svc;
            return svc != null && !string.IsNullOrEmpty(svc.Nick) ? svc.Nick : Environment.MachineName;
        }

        private static string MyId() { return Environment.MachineName; }

        private static string JsonEsc(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            return v.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        // 接收方：把 TCP 流里的画面一帧帧解出来
        public static void OnVideoStream(LanPeer peer, string callId, NetworkStream ns)
        {
            var s = _s;
            bool matched = s != null && !string.IsNullOrEmpty(callId) && s.Id == callId;
            bool loose = s != null && s.Connected && s.Mode != "screen";   // 正在收画面的一端（视频通话的 cam / 远程协助的 none）
            if (!matched && !loose)
            {
                VLog("收到画面流但会话对不上：来了 callId=" + callId + " 本机=" + (_s == null ? "无会话" : _s.Id + " mode=" + _s.Mode));
                try { ns?.Dispose(); } catch { }
                return;
            }
            if (!matched) VLog("画面流 callId 不匹配但当前在收画面，按宽松匹配接收");
            VLog("收到对方的画面流（" + (peer == null ? "?" : peer.Ip) + "），开始解码");
            var lb = new byte[4];
            int got = 0;
            while (s.Run)
            {
                try
                {
                    if (!ReadFull(ns, lb, 4)) break;
                    int n = BitConverter.ToInt32(lb, 0);
                    if (n <= 0 || n > 8 * 1024 * 1024) { VLog("画面流帧长度异常：" + n + "，断开"); break; }
                    var buf = new byte[n];
                    if (!ReadFull(ns, buf, n)) break;
                    using (var ms = new MemoryStream(buf))
                    using (var img = Image.FromStream(ms))
                    {
                        var bmp = new Bitmap(img);
                        PushRemote(bmp);
                    }
                    got++;
                    if (got == 1) VLog("解码出第一帧，大小 " + n + " 字节");
                }
                catch (Exception ex)
                {
                    VLog("画面流读取中断：" + Short(ex));
                    break;
                }
            }
            VLog("画面流结束，共 " + got + " 帧");
        }

        private static bool ReadFull(NetworkStream ns, byte[] b, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = ns.Read(b, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }

        // 切换画面来源（摄像头 ⇄ 屏幕），中途切换通知对方
        public static void SwitchMode()
        {
            var s = _s;
            if (s == null || !s.Connected) return;
            if (s.Mode == "cam")
            {
                s.Mode = "screen";
                if (s.Cam != null) { try { s.Cam.Close(); } catch { } s.Cam = null; }
                if (s.Screen == null) s.Screen = new ScreenSource();
            }
            else
            {
                if (s.Cam == null) s.Cam = new CamSource();
                if (s.Cam.Open())
                {
                    s.Mode = "cam";
                    if (s.Screen != null) { try { s.Screen.Close(); } catch { } s.Screen = null; }
                }
                else
                {
                    MessageBox.Show(s.Cam.Error + "，继续共享屏幕。", "内部通讯");
                    if (s.Screen == null) s.Screen = new ScreenSource();
                }
            }
            Signal(s.Peer, "vmode", s.Id, s.Mode);
            if (_win != null) _win.RefreshStatus();
        }

        public static void ToggleMute()
        {
            var s = _s;
            if (s == null) return;
            if (s.Audio != null) s.Audio.Muted = !s.Audio.Muted;
            if (_win != null) _win.RefreshMute();
        }

        // ---------- 远程协助控制：共享方请对方来操作自己 ----------
        public static bool SharingScreen { get { return _s != null && _s.Mode == "screen"; } }
        public static bool Controlling { get { return _s != null && _s.CtrlState == "granted"; } }   // 我在操作对方电脑
        public static bool CtrlWaiting { get { return _s != null && _s.CtrlState == "asked"; } }     // 我请对方操作我
        public static bool BeingControlled { get { return _s != null && _s.CtrlIn; } }               // 对方正在操作我
        public static bool CtrlAsked { get { return _s != null && _s.CtrlAsk; } }                     // 对方请我操作他
        public static bool BeingControlledNow { get { return _s != null && _s.CtrlIn; } }

        // ---------- 键盘注入 ----------
        // 被控方这时前台常常是桌小强自己的通话窗口，键盘事件会全落进这个窗口里，
        // 表现成“鼠标能控、键盘没反应”。所以敲键前先把光标底下的窗口顶到前台。
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern IntPtr PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        private const int WM_CHAR = 0x0102;

        // 光标底下的顶层窗口（真正要接收按键的那个窗口）
        private static IntPtr TargetRoot()
        {
            POINT c;
            if (!GetCursorPos(out c)) return IntPtr.Zero;
            IntPtr h = WindowFromPoint(c);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(h, 2);        // GA_ROOT
            return root == IntPtr.Zero ? h : root;
        }

        private static bool IsFront(IntPtr root)
        {
            return root != IntPtr.Zero && GetForegroundWindow() == root;
        }

        // 抢前台：后台进程直接 SetForegroundWindow 常常失败，挂到前台线程上就能成
        private static void BringToFront(IntPtr root)
        {
            if (root == IntPtr.Zero) return;
            try
            {
                IntPtr fg = GetForegroundWindow();
                uint tid = GetWindowThreadProcessId(fg, out uint _);
                uint my = GetCurrentThreadId();
                bool att = tid != 0 && tid != my && AttachThreadInput(my, tid, true);
                try { SetForegroundWindow(root); } catch { }
                if (att) AttachThreadInput(my, tid, false);
            }
            catch { }
        }

        private static void FocusUnderCursor()
        {
            try
            {
                IntPtr root = TargetRoot();
                if (IsFront(root)) return;
                BringToFront(root);
            }
            catch { }
        }

        // 字符直塞：不依赖前台、不依赖键盘注入，直接把字符送进光标底下的控件
        private static void PostChar(int ch)
        {
            if (ch < 32) return;
            try
            {
                POINT c;
                if (!GetCursorPos(out c)) return;
                IntPtr h = WindowFromPoint(c);
                if (h == IntPtr.Zero) return;
                PostMessage(h, WM_CHAR, (IntPtr)ch, (IntPtr)1);
            }
            catch { }
        }

        // 这些键的“字”由 KChar 直塞，真注入那条路就别再发一遍，否则会打两遍
        private static bool IsCharKey(int vk)
        {
            if (vk >= 0x30 && vk <= 0x39) return true;   // 0-9
            if (vk >= 0x41 && vk <= 0x5A) return true;   // A-Z
            if (vk >= 0x60 && vk <= 0x6F) return true;   // 小键盘
            if (vk >= 0xBA && vk <= 0xC0) return true;   // ; = , - . /
            if (vk >= 0xDB && vk <= 0xDE) return true;   // [ \ ] 单引号
            return vk == 0x20;                            // 空格
        }

        // 非字符键（退格/回车/Tab/Esc）没人给 KChar，这里直接塞对应的控制字符
        private static void PostCtrlChar(int vk)
        {
            int mc = vk == 0x08 ? 8 : vk == 0x0D ? 13 : vk == 0x09 ? 9 : vk == 0x1B ? 27 : -1;
            if (mc < 0) return;
            try
            {
                POINT c;
                if (!GetCursorPos(out c)) return;
                IntPtr h = WindowFromPoint(c);
                if (h == IntPtr.Zero) return;
                PostMessage(h, WM_CHAR, (IntPtr)mc, (IntPtr)1);
            }
            catch { }
        }

        // 共享方：请对方接管我这台电脑
        public static void RequestControl()
        {
            var s = _s;
            if (s == null) return;
            if (s.Mode != "screen")
            {
                MessageBox.Show("你现在没在共享桌面。先点「远程」让对方看到你的桌面，再请他帮你操作。", "内部通讯");
                return;
            }
            if (s.CtrlState != "none" || s.CtrlIn || s.CtrlAsk) return;
            s.CtrlState = "asked";
            Signal(s.Peer, "rcreq", s.Id, "screen");
            if (_win != null) _win.RefreshStatus();
        }

        // 协助方：同意接管对方电脑
        public static void AcceptControl()
        {
            var s = _s;
            if (s == null || !s.CtrlAsk) return;
            s.CtrlAsk = false;
            s.CtrlState = "granted";
            s.CtrlAt = DateTime.Now;
            Signal(s.Peer, "rcacc", s.Id, "screen");
            // 接管开始：把画面窗口顶到前台拿焦点，键盘才有地方落
            try { if (_win != null && !_win.IsDisposed) { _win.Activate(); _win.Focus(); } } catch { }
            if (_win != null) _win.RefreshStatus();
        }

        public static void RejectControl()
        {
            var s = _s;
            if (s == null) return;
            s.CtrlAsk = false;
            Signal(s.Peer, "rcrej", s.Id, "screen");
            if (_win != null) _win.RefreshStatus();
        }

        // 停止：notify=true 时告诉对方（我放弃操作 / 我收回控制权）
        public static void StopControl(bool notify)
        {
            var s = _s;
            if (s == null) return;
            bool had = s.CtrlState == "granted" || s.CtrlState == "asked" || s.CtrlIn;
            s.CtrlState = "none";
            s.CtrlIn = false;
            s.CtrlAsk = false;
            if (s.Ctrl != null) { try { s.Ctrl.Dispose(); } catch { } s.Ctrl = null; }
            if (notify && had) Signal(s.Peer, "rcstop", s.Id, "screen");
            if (_win != null) _win.RefreshStatus();
        }

        // 临时提示，4 秒后自己消失
        private static void FlashHint(Session s, string text)
        {
            s.Hint = text;
            if (_win != null) _win.RefreshStatus();
            var th = new Thread(() =>
            {
                Thread.Sleep(4000);
                if (_s == s && s.Hint == text)
                {
                    s.Hint = "";
                    try { if (_win != null) _win.BeginInvoke(new Action(() => _win.RefreshStatus())); } catch { }
                }
            }) { IsBackground = true };
            th.Start();
        }

        public static void SendControl(int type, int x, int y, int extra)
        {
            var s = _s;
            if (s == null || s.CtrlState != "granted" || s.Ch == null) return;
            s.Ch.SendCtl(type, x, y, extra);
        }

        // 键盘：直接送虚拟键码，不参与坐标归一化
        // 字符直送：x 字段装 Unicode 码位
        public static void SendChar(char c)
        {
            var s = _s;
            if (s == null || s.CtrlState != "granted" || s.Ch == null) return;
            s.Ch.SendCtl(ControlChannel.KChar, c, 0, 0);
        }

        public static void SendKey(int vk, bool up, bool force = false)
        {
            var s = _s;
            if (s == null || s.CtrlState != "granted" || s.Ch == null) return;
            s.Ch.SendCtl(up ? ControlChannel.KUp : ControlChannel.KDown, vk & 0xFF, 0, force ? 1 : 0);
        }
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll", EntryPoint = "mouse_event")]
        private static extern void MouseEvent(uint flags, int dx, int dy, int data, UIntPtr extra);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        private const uint KEYEVENTF_KEYUP = 0x0002;

        private const uint ME_LDOWN = 0x0002, ME_LUP = 0x0004, ME_RDOWN = 0x0008, ME_RUP = 0x0010, ME_WHEEL = 0x0800;

        private static void ApplyRemote(int type, int x, int y, int extra)
        {
            var s = _s;
            if (s == null || !s.CtrlIn) return;

            var vs = SystemInformation.VirtualScreen;
            int px = vs.Left + (int)Math.Round(x / 65535.0 * Math.Max(1, vs.Width - 1));
            int py = vs.Top + (int)Math.Round(y / 65535.0 * Math.Max(1, vs.Height - 1));

            try
            {
                switch (type)
                {
                    case ControlChannel.Move: SetCursorPos(px, py); break;
                    case ControlChannel.LDown: SetCursorPos(px, py); MouseEvent(ME_LDOWN, 0, 0, 0, UIntPtr.Zero); break;
                    case ControlChannel.LUp: MouseEvent(ME_LUP, 0, 0, 0, UIntPtr.Zero); break;
                    case ControlChannel.RDown: SetCursorPos(px, py); MouseEvent(ME_RDOWN, 0, 0, 0, UIntPtr.Zero); break;
                    case ControlChannel.RUp: MouseEvent(ME_RUP, 0, 0, 0, UIntPtr.Zero); break;
                    case ControlChannel.Wheel: MouseEvent(ME_WHEEL, 0, 0, extra, UIntPtr.Zero); break;
                    case ControlChannel.KDown:
                        {
                            int vk = x & 0xFF;
                            if (extra != 1 && IsCharKey(vk)) break;      // 普通字符由 KChar 直塞，这里不再注入
                            var root = TargetRoot();
                            if (!IsFront(root)) { BringToFront(root); Thread.Sleep(40); }
                            bool front = IsFront(root);
                            if (front) { keybd_event((byte)vk, 0, 0, UIntPtr.Zero); Thread.Sleep(14); }
                            else PostCtrlChar(vk);                        // 抢不到前台：退格/回车/Tab 直接塞控制字符
                            break;
                        }
                    case ControlChannel.KChar: PostChar(x); break;
                    case ControlChannel.KUp:
                        {
                            int vk = x & 0xFF;
                            if (extra != 1 && IsCharKey(vk)) break;
                            if (extra == 1 || IsFront(TargetRoot())) keybd_event((byte)vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                            break;
                        }
                }
            }
            catch { }
        }

        public static string LocalModeName { get { return _s == null ? "" : (_s.Mode == "cam" ? "摄像头" : (_s.Mode == "screen" ? "屏幕" : "")); } }
        public static string RemoteModeName { get { return _s == null ? "" : (_s.RemoteMode == "cam" ? "摄像头" : "屏幕"); } }
        public static bool HasAudio { get { return _s != null && _s.Audio != null; } }
        public static bool Muted { get { return _s != null && _s.Audio != null && _s.Audio.Muted; } }
        public static string Hint { get { return _s == null ? "" : _s.Hint; } }

        public static DateTime StartedAt { get { return _s == null ? DateTime.MinValue : _s.StartedAt; } }
        public static long RxBytes { get { return _s == null || _s.Ch == null ? 0 : _s.Ch.RxBytes; } }

        public static void Hangup()
        {
            var s = _s;
            if (s == null) return;
            End(s.Connected, s.Connected ? "已挂断" : "已取消");
        }

        public static void End(bool notify, string reason)
        {
            var s = _s;
            _s = null;

            string line = null;
            if (s != null)
            {
                if (s.Connected && s.StartedAt != DateTime.MinValue)
                {
                    var d = DateTime.Now - s.StartedAt;
                    if (d.TotalSeconds < 0) d = TimeSpan.Zero;
                    line = "视频通话 " + ((int)d.TotalMinutes).ToString("00") + ":" + d.Seconds.ToString("00") + "（" + reason + "）";
                }
                else if (!string.IsNullOrEmpty(reason))
                {
                    line = "视频通话：" + reason;
                }

                if (notify) Signal(s.Peer, "vbye", s.Id, s.Mode);

                s.Run = false;
                try { if (s.Audio != null) s.Audio.Dispose(); } catch { }
                try { if (s.Ch != null) s.Ch.Dispose(); } catch { }
                try { if (s.Ctrl != null) s.Ctrl.Dispose(); } catch { }
                try { if (s.Cam != null) s.Cam.Close(); } catch { }
                try { if (s.Screen != null) s.Screen.Close(); } catch { }
                lock (s.Lk) { if (s.Local != null) { s.Local.Dispose(); s.Local = null; } }

                var fin = Finished;
                if (fin != null && !string.IsNullOrEmpty(line)) { try { fin(s.Peer, line); } catch { } }
            }

            if (_win != null)
            {
                var w = _win;
                _win = null;
                try { w.Ending = true; w.CloseReason = reason; w.Close(); } catch { }
            }
        }

        public static void Shutdown()
        {
            var s = _s;
            _s = null;
            if (s != null)
            {
                s.Run = false;
                try { if (s.Audio != null) s.Audio.Dispose(); } catch { }
                try { if (s.Ch != null) s.Ch.Dispose(); } catch { }
                try { if (s.Ctrl != null) s.Ctrl.Dispose(); } catch { }
                try { if (s.Cam != null) s.Cam.Close(); } catch { }
                try { if (s.Screen != null) s.Screen.Close(); } catch { }
            }
            if (_win != null) { try { var w = _win; _win = null; w.Ending = true; w.Close(); } catch { } }
        }

        // 收到对方画面：丢给窗口显示（后台线程来，切到 UI 线程）
        private static void PushRemote(Bitmap bmp)
        {
            var cur = _s;
            if (cur != null) cur.FrameAt = DateTime.Now;
            var w = _win;
            if (w == null || w.IsDisposed) { bmp.Dispose(); return; }
            try { w.SetRemote(bmp); }
            catch { bmp.Dispose(); }
        }

        private static LanPeer Fresh(LanPeer p)
        {
            if (p == null) return null;
            var svc = Svc;
            if (svc == null) return p;
            var r = svc.Resolve(p);
            return r ?? p;
        }

        private static void Signal(LanPeer peer, string kind, string callId, string mode)
        {
            var svc = Svc;
            if (svc == null || peer == null) return;
            var msg = new ChatMsg { Kind = kind, Text = callId ?? "", Mode = mode ?? "cam" };
            Task.Run(() => { try { svc.SendTo(peer, msg); } catch { } });
        }

        private static void ShowWindow(Session s, VideoForm.Mode mode)
        {
            if (_win != null) { try { var w = _win; _win = null; w.Ending = true; w.Close(); } catch { } }
            var f = new VideoForm(s);
            _win = f;
            f.SetMode(mode);
            f.Show();
            f.Activate();
        }

        // ---------- 小工具 ----------
        private static ImageCodecInfo _jpegCodec;

        internal static byte[] Jpeg(Bitmap bmp, long quality)
        {
            try
            {
                if (_jpegCodec == null)
                {
                    foreach (var c in ImageCodecInfo.GetImageEncoders())
                        if (c.FormatID == ImageFormat.Jpeg.Guid) { _jpegCodec = c; break; }
                }
                if (_jpegCodec == null) return null;
                using (var ps = new EncoderParameters(1))
                {
                    ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, _jpegCodec, ps);
                        return ms.ToArray();
                    }
                }
            }
            catch { return null; }
        }
    }

    // ============================ 视频通话：窗口 ============================
    internal class VideoForm : Form
    {
        public enum Mode { Calling, Ringing, Talk }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);

        private const int W = 760;
        private const int H = 560;
        private const int BarH = 62;

        public bool Ending;
        public string CloseReason = "";

        private readonly VideoHub.Session _s;
        private readonly CallBtn _bLeft;
        private readonly CallBtn _bMid;
        private readonly CallBtn _bRight;
        private readonly CallBtn _bCtrl;
        private readonly CallBtn _rcYes;
        private readonly CallBtn _rcNo;
        private readonly System.Windows.Forms.Timer _tick;
        private string _statusText = "";
        private string _compactHint = "";
        private Mode _mode = Mode.Calling;
        private int _ringSec;

        private Bitmap _remote;
        private readonly object _rLk = new object();
        private readonly Rectangle _video = new Rectangle(0, 0, W, H - BarH);
        private Rectangle _remoteRect = new Rectangle(0, 0, W, H - BarH);   // 对方画面实际画到的区域
        private bool _ctrlHold;                                             // 我正按住左键在控制对方

        public VideoForm(VideoHub.Session s)
        {
            _s = s;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            TopMost = false;
            BackColor = Color.FromArgb(26, 30, 36);
            DoubleBuffered = true;
            ClientSize = new Size(W, H);
            KeyPreview = true;

            MouseDown += OnMouseDown;
            MouseUp += OnMouseUp;
            MouseMove += OnMouseMove;
            MouseWheel += OnMouseWheel;
            KeyDown += OnKeyDown2;
            KeyUp += OnKeyUp2;
            KeyPress += (s2, e) =>
            {
                if (_mode != Mode.Talk || !VideoHub.Controlling) return;
                // 把真正的字符一起送过去：对方那边如果抢不到前台，就直接往控件里塞字符，保证能打字
                if (e.KeyChar >= 32 && e.KeyChar != 127) VideoHub.SendChar(e.KeyChar);
                e.Handled = true;
            };

            _bLeft = new CallBtn { Bounds = new Rectangle(W / 2 - 142, H - BarH + 14, 92, 34) };
            _bLeft.Click += (s2, e) => OnLeft();
            Controls.Add(_bLeft);

            _bMid = new CallBtn { Bounds = new Rectangle(W / 2 - 38, H - BarH + 14, 84, 34) };
            _bMid.Click += (s2, e) => OnMid();
            Controls.Add(_bMid);

            _bRight = new CallBtn { Bounds = new Rectangle(W / 2 + 58, H - BarH + 14, 84, 34) };
            _bRight.Click += (s2, e) => OnRight();
            Controls.Add(_bRight);

            _bCtrl = new CallBtn { Bounds = new Rectangle(W - 150, 12, 136, 30), Visible = false };
            _bCtrl.Click += (s2, e) => OnControl();
            Controls.Add(_bCtrl);

            // 对方请求控制鼠标时的两个按钮
            _rcYes = new CallBtn { Bounds = new Rectangle(W / 2 - 92, 118, 84, 32), Text = "同意", Visible = false };
            _rcYes.Fill = Color.FromArgb(34, 197, 94);
            _rcYes.Click += (s2, e) => VideoHub.AcceptControl();
            Controls.Add(_rcYes);

            _rcNo = new CallBtn { Bounds = new Rectangle(W / 2 + 8, 118, 84, 32), Text = "拒绝", Visible = false };
            _rcNo.Fill = Color.FromArgb(242, 84, 75);
            _rcNo.Click += (s2, e) => VideoHub.RejectControl();
            Controls.Add(_rcNo);

            _tick = new System.Windows.Forms.Timer { Interval = 1000 };
            _tick.Tick += (s2, e) => RefreshStatus();
            _tick.Start();

            Deactivate += (s2, e) => { if (_mode == Mode.Ringing) { try { Activate(); } catch { } } };
        }

        private void DragWindow(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (!_compact && e.Y > 40 && e.Y < H - BarH) return;      // 只在顶栏和底栏拖动
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        // 共享方没有画面框，窗口收成一张小卡片：静音 / 挂断 / 申请协助
        private const int CW = 520;
        private const int CH = 152;
        private bool _compact;

        private void GoCompact()
        {
            if (_compact) return;
            _compact = true;

            ClientSize = new Size(CW, CH);
            _bLeft.Visible = false;
            _bMid.Bounds = new Rectangle(CW / 2 - 146, CH - 50, 84, 34);
            _bMid.Visible = true;
            _bMid.TabStop = false;
            _bRight.Bounds = new Rectangle(CW / 2 - 50, CH - 50, 84, 34);
            _bRight.Visible = true;
            _bRight.TabStop = false;
            _bCtrl.Bounds = new Rectangle(CW / 2 + 46, CH - 50, 100, 34);
            _bCtrl.Visible = true;
            _bCtrl.TabStop = false;
            _rcYes.Visible = false;
            _rcNo.Visible = false;

            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);
            Invalidate();
        }

        // ---------- 鼠标：正在控制对方时，把动作转给对方 ----------
        private void OnMouseDown(object sender, MouseEventArgs e)
        {
            if (_mode == Mode.Talk && VideoHub.Controlling)
            {
                // 保证本窗口拿到键盘焦点，不然打字根本进不来
                try { if (!Focused) Activate(); } catch { }
                if (e.Button == MouseButtons.Left && _remoteRect.Contains(e.Location))
                {
                    _ctrlHold = true;
                    SendCtrl(ControlChannel.LDown, e.Location, 0);
                    return;
                }
                if (e.Button == MouseButtons.Right && _remoteRect.Contains(e.Location))
                {
                    SendCtrl(ControlChannel.RDown, e.Location, 0);
                    return;
                }
            }
            DragWindow(sender, e);
        }

        private void OnMouseUp(object sender, MouseEventArgs e)
        {
            if (_mode == Mode.Talk && VideoHub.Controlling)
            {
                if (e.Button == MouseButtons.Left && _ctrlHold)
                {
                    _ctrlHold = false;
                    SendCtrl(ControlChannel.LUp, e.Location, 0);
                    return;
                }
                if (e.Button == MouseButtons.Right)
                {
                    SendCtrl(ControlChannel.RUp, e.Location, 0);
                    return;
                }
            }
        }

        private int _lastMove;

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_mode != Mode.Talk || !VideoHub.Controlling) return;
            if (!_remoteRect.Contains(e.Location)) return;

            int now = Environment.TickCount;
            if (now - _lastMove < 16) return;              // 大约每秒 60 次就够顺了
            _lastMove = now;
            SendCtrl(ControlChannel.Move, e.Location, 0);
        }

        private void OnMouseWheel(object sender, MouseEventArgs e)
        {
            if (_mode != Mode.Talk || !VideoHub.Controlling) return;
            if (!_remoteRect.Contains(e.Location)) return;
            SendCtrl(ControlChannel.Wheel, e.Location, e.Delta);
        }

        // 窗口坐标 → 0..65535 的归一化坐标
        private void SendCtrl(int type, Point p, int extra)
        {
            var r = _remoteRect;
            if (r.Width <= 0 || r.Height <= 0) return;
            int nx = (int)Math.Max(0, Math.Min(65535, (p.X - r.Left) * 65535.0 / Math.Max(1, r.Width)));
            int ny = (int)Math.Max(0, Math.Min(65535, (p.Y - r.Top) * 65535.0 / Math.Max(1, r.Height)));
            VideoHub.SendControl(type, nx, ny, extra);
        }

        private void OnControl()
        {
            if (_s.Mode == "none") { VideoHub.StopControl(true); return; }   // 协助方：结束操作
            if (VideoHub.BeingControlled || VideoHub.CtrlWaiting) VideoHub.StopControl(true);
            else VideoHub.RequestControl();
            try { Focus(); } catch { }
        }

        // 正在控制对方时，键盘也送过去
        private void OnKeyDown2(object sender, KeyEventArgs e)
        {
            if (_mode != Mode.Talk || !VideoHub.Controlling) return;

            if (e.KeyCode == Keys.Escape) { VideoHub.StopControl(true); e.Handled = true; e.SuppressKeyPress = true; return; }

            // 这里不能吞掉按键：一吞 KeyPress 就不会触发，字符也就发不过去了
            VideoHub.SendKey((int)e.KeyCode, false, e.Control || e.Alt);   // Ctrl/Alt 组合键必须真注入
        }

        private void OnKeyUp2(object sender, KeyEventArgs e)
        {
            if (_mode != Mode.Talk || !VideoHub.Controlling) return;
            VideoHub.SendKey((int)e.KeyCode, true, e.Control || e.Alt);
        }

        // Esc 全局停止协助：被控方鼠标被对方占住时，点不到窗口上的按钮，只能靠这个键退出
        private const int WH_KEYBOARD_LL = 13;

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern IntPtr GetModuleHandle(string name);

        private IntPtr _escHook = IntPtr.Zero;
        private HookProc _escProc;

        private void HookEsc(bool on)
        {
            if (on)
            {
                if (_escHook != IntPtr.Zero) return;
                _escProc = EscProc;
                _escHook = SetWindowsHookEx(WH_KEYBOARD_LL, _escProc, GetModuleHandle(null), 0);
            }
            else
            {
                if (_escHook == IntPtr.Zero) return;
                try { UnhookWindowsHookEx(_escHook); } catch { }
                _escHook = IntPtr.Zero;
                _escProc = null;
            }
        }

        private IntPtr EscProc(int code, IntPtr wp, IntPtr lp)
        {
            if (code >= 0)
            {
                int msg = wp.ToInt32();
                if (msg == 0x0100 || msg == 0x0104)          // 按下 / 长按
                {
                    int vk = Marshal.ReadInt32(lp);
                    if (vk == 0x1B)                          // Esc
                    {
                        try { VideoHub.StopControl(true); } catch { }
                        return (IntPtr)1;                     // 这一下不给别的程序
                    }
                }
            }
            return CallNextHookEx(_escHook, code, wp, lp);
        }

        // 底栏：通话中只有「静音」「挂断」两个，整体居中；控制按钮在画面里
        private void ArrangeBar(bool withCtrl)
        {
            _bMid.Bounds = new Rectangle(W / 2 - 92, H - BarH + 14, 84, 34);
            _bRight.Bounds = new Rectangle(W / 2 + 8, H - BarH + 14, 84, 34);
        }

        public void SetMode(Mode m)
        {
            _mode = m;
            TopMost = (m == Mode.Ringing);
            if (m != Mode.Talk)
            {
                _bCtrl.Visible = false;
                _rcYes.Visible = false;
                _rcNo.Visible = false;
            }
            switch (m)
            {
                case Mode.Calling:
                    _bLeft.Text = "取消";
                    _bLeft.Fill = Theme.Card;
                    _bLeft.TextColor = Theme.Sub;
                    _bLeft.Bounds = new Rectangle(W / 2 - 42, H - BarH + 14, 84, 34);
                    _bLeft.Visible = true;
                    _bMid.Visible = false;
                    _bRight.Visible = false;
                    break;

                case Mode.Ringing:
                    _ringSec = 0;
                    _bLeft.Text = "拒绝";
                    _bLeft.Fill = Color.FromArgb(242, 84, 75);
                    _bLeft.TextColor = Color.White;
                    _bLeft.Bounds = new Rectangle(W / 2 - 138, H - BarH + 14, 84, 34);
                    _bLeft.Visible = true;
                    _bMid.Visible = false;
                    _bRight.Text = "接听";
                    _bRight.Fill = Color.FromArgb(34, 197, 94);
                    _bRight.TextColor = Color.White;
                    _bRight.Bounds = new Rectangle(W / 2 + 54, H - BarH + 14, 84, 34);
                    _bRight.Visible = true;
                    break;

                case Mode.Talk:
                    _bLeft.Visible = false;
                    ArrangeBar(false);
                    _bMid.Text = "麦克风";
                    _bMid.Fill = Theme.Card;
                    _bMid.TextColor = Theme.Sub;
                    _bMid.Visible = true;
                    _bMid.TabStop = false;
                    _bRight.Text = "挂断";
                    _bRight.Fill = Color.FromArgb(242, 84, 75);
                    _bRight.TextColor = Color.White;
                    _bRight.Visible = true;
                    _bRight.TabStop = false;
                    RefreshMute();
                    try { Focus(); } catch { }
                    break;
            }
            RefreshStatus();
            Invalidate();
        }

        public void RefreshMute()
        {
            if (_mode != Mode.Talk) return;
            if (!VideoHub.HasAudio)
            {
                _bMid.Text = "麦克风";
                _bMid.Fill = Theme.Card;
                _bMid.TextColor = Theme.Dim;
                _bMid.Invalidate();
                return;
            }
            bool m = VideoHub.Muted;
            _bMid.Text = "麦克风";                       // 固定三个字，开/关靠底色区分
            _bMid.Fill = m ? Color.FromArgb(96, 102, 112) : Theme.Card;
            _bMid.TextColor = m ? Color.White : Theme.Sub;
            _bMid.Invalidate();
        }

        public void RefreshStatus()
        {
            if (_mode == Mode.Talk && _s.Mode == "screen" && !_compact) GoCompact();
            if (_mode == Mode.Talk) VideoHub.RequestFrame();   // 光收不发的那一端：长时间没画面就请对方重开采集

            if (_mode == Mode.Calling) { _statusText = ""; if (_ringSec++ > 32) VideoHub.End(true, "对方没有接听"); }
            else if (_mode == Mode.Ringing) { _statusText = ""; _ringSec++; if (_ringSec > 40) VideoHub.End(true, "未接听"); }
            else
            {
                var t = DateTime.Now - VideoHub.StartedAt;
                if (t.TotalSeconds < 0) t = TimeSpan.Zero;
                string clock = ((int)t.TotalMinutes).ToString("00") + ":" + t.Seconds.ToString("00") + " · 版本 " + VideoHub.Build;
                string title = VideoHub.LocalModeName == "摄像头" ? "视频通话"
                    : (_s.Mode == "screen" ? "远程协助 · 你的桌面正给对方看" : "远程协助 · 你正在看对方桌面");
                string s = title + " " + clock;
                if (t.TotalSeconds > 4 && _s.Mode != "screen")
                {
                    if (_s.FrameAt == default(DateTime)) s += " · 还没收到画面（对方那边可能没在发）";
                    else if ((DateTime.Now - _s.FrameAt).TotalSeconds > 3) s += " · 画面卡住了，正在重连";
                }
                if (!string.IsNullOrEmpty(VideoHub.Hint)) s = VideoHub.Hint;

                if (VideoHub.BeingControlled) s += " · 对方正在操作";
                else if (VideoHub.Controlling) s += " · 你正在操作对方电脑";
                else if (VideoHub.CtrlWaiting) s += " · 等对方接受";

                _statusText = s;

                if (_compact)
                {
                    if (VideoHub.BeingControlled) _compactHint = "对方正在操作你的鼠标和键盘，按 Esc 随时停止协助。";
                    else if (VideoHub.CtrlWaiting) _compactHint = "已发出申请，等对方点同意。";
                    else _compactHint = "桌面和声音都已连通，需要对方帮忙时点「申请协助」。";
                }
            }

            // 画面右上角：共享方「申请控制」，协助方「停止控制」
            if (_bCtrl != null)
            {
                bool sharer = _mode == Mode.Talk && _s.Mode == "screen";
                bool helper = _mode == Mode.Talk && _s.Mode == "none" && VideoHub.Controlling;

                _bCtrl.Visible = sharer || helper;
                if (_bCtrl.Visible)
                {
                    _bCtrl.Bounds = _compact ? new Rectangle(CW / 2 + 46, CH - 50, 100, 34)
                                             : new Rectangle(W - 150, 12, 136, 30);
                    if (helper) { _bCtrl.Text = "停止控制"; _bCtrl.Fill = Color.FromArgb(242, 84, 75); _bCtrl.TextColor = Color.White; }
                    else if (VideoHub.BeingControlled) { _bCtrl.Text = "对方操作中"; _bCtrl.Fill = Color.FromArgb(58, 64, 74); _bCtrl.TextColor = Color.FromArgb(170, 180, 192); }
                    else if (VideoHub.CtrlWaiting) { _bCtrl.Text = "请求中…"; _bCtrl.Fill = Color.FromArgb(58, 64, 74); _bCtrl.TextColor = Color.FromArgb(170, 180, 192); }
                    else { _bCtrl.Text = "申请协助"; _bCtrl.Fill = Color.FromArgb(58, 64, 74); _bCtrl.TextColor = Color.White; }
                    _bCtrl.TabStop = false;
                    _bCtrl.BringToFront();
                    _bCtrl.Invalidate();
                }
            }

            // 对方请求控制鼠标：浮层 + 同意/拒绝
            bool ask = _mode == Mode.Talk && VideoHub.CtrlAsked;
            if (_rcYes != null)
            {
                _rcYes.Visible = ask;
                _rcNo.Visible = ask;
                if (ask)
                {
                    _rcYes.Bounds = new Rectangle(W / 2 - 92, 126, 84, 32);
                    _rcNo.Bounds = new Rectangle(W / 2 + 8, 126, 84, 32);
                    _rcYes.BringToFront();
                    _rcNo.BringToFront();
                }
            }

            Cursor = (_mode == Mode.Talk && VideoHub.Controlling) ? Cursors.Cross : Cursors.Default;

            // 正在操作别人 / 被别人操作时挂 Esc 钩子，保证随时能停
            bool needEsc = _mode == Mode.Talk && (VideoHub.Controlling || VideoHub.BeingControlled);
            try { HookEsc(needEsc); } catch { }

            Invalidate();
        }

        // 后台线程调进来：换掉对方画面
        public void SetRemote(Bitmap bmp)
        {
            if (IsDisposed || !IsHandleCreated) { bmp.Dispose(); return; }
            lock (_rLk)
            {
                if (_remote != null) _remote.Dispose();
                _remote = bmp;
            }
            try { BeginInvoke(new Action(() => Invalidate(_video))); } catch { }
        }

        private void OnLeft()
        {
            if (_mode == Mode.Ringing) { VideoHub.End(false, "已拒绝"); return; }
            if (_mode == Mode.Talk) { VideoHub.SwitchMode(); return; }
            VideoHub.Hangup();
        }

        private void OnMid()
        {
            if (_mode == Mode.Talk) VideoHub.ToggleMute();
        }

        private void OnRight()
        {
            if (_mode == Mode.Ringing) VideoHub.Accept();
            else if (_mode == Mode.Talk) VideoHub.Hangup();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);
            RefreshStatus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(26, 30, 36));

            if (_compact) { PaintCompact(g); return; }

            // 对方画面
            Bitmap shot = null;
            lock (_rLk) { if (_remote != null) { try { shot = (Bitmap)_remote.Clone(); } catch { } } }

            if (shot != null)
            {
                using (shot)
                {
                    _remoteRect = FitRect(shot, _video);
                    DrawFit(g, shot, _video);
                }
            }
            else if (_s.Mode == "screen")
            {
                // 我在共享桌面：画面里显示自己正在共享的内容
                Bitmap own = null;
                lock (_s.Lk) { if (_s.Local != null) { try { own = (Bitmap)_s.Local.Clone(); } catch { } } }
                if (own != null)
                {
                    using (own)
                    {
                        _remoteRect = Rectangle.Empty;      // 自己这边不接收控制指令
                        DrawFit(g, own, _video);
                    }
                }
                else DrawWaiting(g);
            }
            else
            {
                _remoteRect = Rectangle.Empty;
                DrawWaiting(g);
            }

            // 底栏
            using (var b = new SolidBrush(Color.FromArgb(34, 39, 47)))
                g.FillRectangle(b, new Rectangle(0, H - BarH, W, BarH));
            using (var p = new Pen(Color.FromArgb(52, 58, 68)))
                g.DrawLine(p, 0, H - BarH, W, H - BarH);

            // 自己的小窗
            DrawLocal(g);

            // 通话信息：放在画面左上角，避开底栏按钮
            if (_mode == Mode.Talk && !string.IsNullOrEmpty(_statusText))
            {
                using (var f = Theme.F(11.5f, FontStyle.Regular))
                {
                    var sz = g.MeasureString(_statusText, f);
                    int pw = Math.Min((int)Math.Ceiling(sz.Width) + 22, W - 210);
                    var plate = new Rectangle(14, 14, pw, 26);
                    Gfx.FillRound(g, Color.FromArgb(168, 20, 24, 30), plate, 8);
                    using (var b = new SolidBrush(Color.FromArgb(198, 206, 216)))
                        g.DrawString(_statusText, f, b, new RectangleF(plate.X + 11, plate.Y + 4, pw - 16, 20));
                }
            }

            // 对方请求控制鼠标：中间提示条
            if (_mode == Mode.Talk && VideoHub.CtrlAsked)
            {
                var card = new Rectangle(W / 2 - 150, 62, 300, 104);
                Gfx.FillRound(g, Color.FromArgb(235, 20, 24, 30), card, 12);
                Gfx.StrokeRound(g, Color.FromArgb(90, 255, 255, 255), card, 12, 1f);
                using (var f = Theme.F(13f, FontStyle.Regular))
                using (var b = new SolidBrush(Color.FromArgb(235, 240, 245)))
                    g.DrawString("对方请你接管他的电脑", f, b, new RectangleF(card.X + 22, card.Y + 16, card.Width - 44, 24));
                using (var f = Theme.F(11f, FontStyle.Regular))
                using (var b = new SolidBrush(Color.FromArgb(160, 172, 186)))
                    g.DrawString("同意后你可以操作他的鼠标和键盘", f, b, new RectangleF(card.X + 22, card.Y + 42, card.Width - 44, 20));
            }

            Gfx.StrokeRound(g, Color.FromArgb(64, 72, 84), new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);
        }

        // 共享方的小卡片：只留文字和三个按钮
        private void PaintCompact(Graphics g)
        {
            g.Clear(Color.FromArgb(26, 30, 36));

            using (var f = Theme.F(12f, FontStyle.Regular))
            using (var b = new SolidBrush(Color.FromArgb(226, 232, 240)))
                g.DrawString(_statusText, f, b, new RectangleF(20, 20, CW - 40, 46));

            using (var f = Theme.F(10.5f, FontStyle.Regular))
            using (var b = new SolidBrush(Color.FromArgb(148, 160, 174)))
                g.DrawString(_compactHint, f, b, new RectangleF(20, 64, CW - 40, 22));

            Gfx.StrokeRound(g, Color.FromArgb(64, 72, 84), new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);
        }

        // 等比缩放后画面实际占的矩形
        private static Rectangle FitRect(Image img, Rectangle box)
        {
            if (img == null || img.Width < 1 || img.Height < 1) return box;
            float r = Math.Min((float)box.Width / img.Width, (float)box.Height / img.Height);
            int w = Math.Max(1, (int)(img.Width * r));
            int h = Math.Max(1, (int)(img.Height * r));
            return new Rectangle(box.Left + (box.Width - w) / 2, box.Top + (box.Height - h) / 2, w, h);
        }

        private void DrawWaiting(Graphics g)
        {
            string name = _s.Peer != null ? (_s.Peer.Name ?? "") : "";
            Image av = _s.Peer != null ? _s.Peer.Avatar : null;
            int size = 96;
            int cx = W / 2, cy = (H - BarH) / 2 - 20;

            if (av != null)
            {
                using (var path = new GraphicsPath())
                {
                    path.AddEllipse(cx - size / 2, cy - size / 2, size, size);
                    var old = g.Clip;
                    g.SetClip(path);
                    g.DrawImage(av, new Rectangle(cx - size / 2, cy - size / 2, size, size));
                    g.Clip = old;
                }
            }
            else
            {
                using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, cx - size / 2, cy - size / 2, size, size);
                using (var f = Theme.F(34f, FontStyle.Bold))
                using (var b = new SolidBrush(Color.White))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1), f, b, new RectangleF(cx - size / 2, cy - size / 2, size, size), sf);
            }

            using (var f = Theme.F(15f, FontStyle.Bold))
            using (var b = new SolidBrush(Color.FromArgb(226, 232, 240)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
                g.DrawString(name, f, b, new RectangleF(0, cy + size / 2 + 14, W, 24), sf);

            string tip = _mode == Mode.Ringing ? (_s.RemoteMode == "cam" ? "邀请你视频通话 · 双方互看摄像头" : "邀请你远程协助 · 对方把桌面共享给你") : (_mode == Mode.Calling ? (_s.Mode == "screen" ? "正在请对方看你的桌面…" : "正在呼叫…") : "等待对方画面…");
            using (var f = Theme.F(12.5f, FontStyle.Regular))
            using (var b = new SolidBrush(Color.FromArgb(150, 160, 172)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
                g.DrawString(tip, f, b, new RectangleF(0, cy + size / 2 + 40, W, 22), sf);
        }

        private void DrawLocal(Graphics g)
        {
            if (_mode != Mode.Talk || _s == null) return;
            if (_s.Mode == "screen") return;                 // 共享方大画面就是自己的桌面，不用再叠小窗
            Bitmap mine = null;
            lock (_s.Lk) { if (_s.Local != null) { try { mine = (Bitmap)_s.Local.Clone(); } catch { } } }
            if (mine == null) return;

            int lw = 168, lh = 126;
            var dst = new Rectangle(W - lw - 14, H - BarH - lh - 14, lw, lh);
            using (mine)
            {
                if (_s.Mode == "cam")
                {
                    // 摄像头预览按镜像看更自然
                    g.TranslateTransform(dst.Right, dst.Top);
                    g.ScaleTransform(-1, 1);
                    DrawFit(g, mine, new Rectangle(0, 0, lw, lh));
                    g.ResetTransform();
                }
                else
                {
                    DrawFit(g, mine, dst);
                }
            }
            Gfx.StrokeRound(g, Color.FromArgb(140, 150, 164), dst, 6, 1f);
        }

        // 等比放进矩形，多余的地方留黑边
        private static void DrawFit(Graphics g, Image img, Rectangle box)
        {
            if (img == null || box.Width <= 0 || box.Height <= 0) return;
            float rw = (float)box.Width / img.Width;
            float rh = (float)box.Height / img.Height;
            float r = Math.Min(rw, rh);
            int w = Math.Max(1, (int)(img.Width * r));
            int h = Math.Max(1, (int)(img.Height * r));
            int x = box.Left + (box.Width - w) / 2;
            int y = box.Top + (box.Height - h) / 2;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(img, new Rectangle(x, y, w, h));
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _tick.Stop();
            _tick.Dispose();
            lock (_rLk) { if (_remote != null) { _remote.Dispose(); _remote = null; } }
            base.OnFormClosed(e);
            if (!Ending) VideoHub.End(true, "已挂断");
        }
    }
}










































