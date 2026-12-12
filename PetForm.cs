using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopNotes
{
    /// <summary>
    /// 桌面宠物：一只小强，一手敲键盘、一手握鼠标。
    /// 敲键时左爪按下、敲下的字母显示在气泡里；眼睛跟着鼠标方向看；点它脑袋时触角跟着晃；长时间无操作打盹。
    /// </summary>
    internal class PetForm : Form
    {
        private const int W = 190;          // 窗口宽
        private const int H = 150;          // 窗口高
        private const int CW = 380;         // 内部画布宽
        private const int CH = 300;         // 内部画布高

        // 眼睛贴片在画布上的位置（与素材一一对齐）
        private const int EYE_X = 112;
        private const int EYE_Y = 104;

        private Bitmap _base, _sleep, _eyeL, _eyeR, _eyeU, _eyeD, _eyeUL, _eyeUR, _eyeDL, _eyeDR, _eyeB;
        private Bitmap _pawL, _pawR, _armR;
        private const int PAW_LX = 108, PAW_LY = 188;   // 左手（键盘）贴图位置
        private const int PAW_RX = 191, PAW_RY = 199;   // 右手（鼠标）贴图位置
        private const float WRIST_X = 40f, WRIST_Y = 18f; // 右手腕的转动支点（贴图内坐标）
        private float _pawRrot, _pawRrotT;              // 右手当前/目标转角（度）
        private static readonly Random _rnd = new Random();
        private readonly Bitmap _canvas = new Bitmap(CW, CH, PixelFormat.Format32bppPArgb);
        private readonly Bitmap _win = new Bitmap(W, H, PixelFormat.Format32bppPArgb);

        private bool _sleeping;
        private DateTime _tapAt = DateTime.MinValue;
        private string _letter = "";
        private DateTime _letterAt = DateTime.MinValue;
        private DateTime _bumpAt = DateTime.MinValue;
        private const double BUMP_MS = 620;

        private int _eyeDir, _eyeDirShown = -1, _eyePending = -1;
        private DateTime _eyePendingAt = DateTime.MinValue;
        private DateTime _blinkAt = DateTime.MinValue, _nextBlinkAt = DateTime.MaxValue;
        private bool _blinking, _blinkingShown;
        private const double BLINK_MS = 110;
        private Point _cursor;
        private Point _pawCursor = new Point(-9999, -9999);
        private Point _lastCursor = new Point(-9999, -9999);
        private DateTime _lastInput = DateTime.Now;

        private int _posX, _posY;
        private bool _dragging, _movedWhileDown;
        private Point _dragOrigin, _dragStart;
        private byte[] _mask;                          // 逐像素可点表：1=能点，0=穿透
        private DateTime _maskAt;
        private bool _regionCleared;
        private int _clickCount;

        private readonly Timer _anim = new Timer { Interval = 33 };

        public Action<int, int> OnMoved;
        public Action OnHideRequested;
        public Action<bool> OnTopChanged;
        public Action<bool> OnSoundChanged;
        public Action<int> OnMelodyChanged;

        private bool _alwaysTop = true;
        private PetMenu _menu;

        // 键盘机械音效
        private bool _soundOn = true;
        private MelodyKeys _keys;
        private int _melody;                       // 当前曲子：0 生日快乐 / 1 我是一个粉刷匠 / 2 小星星
        private readonly HashSet<int> _down = new HashSet<int>();   // 正按着没抬起的键，用来过滤连发
        private NAudio.Wave.WaveOutEvent _waveOut;

        // ---------------- 原生 ----------------
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

        private struct RECT { public int Left, Top, Right, Bottom; }

        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private static IntPtr _kHook = IntPtr.Zero;
        private static HookProc _kProc;
        private static IntPtr _mHook = IntPtr.Zero;
        private static HookProc _mProc;
        private static PetForm _live;

        public PetForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(1, 1, 1);
            ClientSize = new Size(W, H);
            DoubleBuffered = true;

            LoadFrames();

            _anim.Tick += (s, e) => Tick();
            BuildMenu();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        private void LoadFrames()
        {
            _base = LoadAsset("pet_base.png");
            _pawL = LoadAsset("pet_paw_l.png");
            _pawR = LoadAsset("pet_paw_r.png");
            _armR = LoadAsset("pet_arm_r.png");
            _sleep = LoadAsset("pet_sleep.png");
            _eyeL = LoadAsset("pet_eye_l.png");
            _eyeR = LoadAsset("pet_eye_r.png");
            _eyeU = LoadAsset("pet_eye_u.png");
            _eyeD = LoadAsset("pet_eye_d.png");
            _eyeUL = LoadAsset("pet_eye_ul.png");
            _eyeUR = LoadAsset("pet_eye_ur.png");
            _eyeDL = LoadAsset("pet_eye_dl.png");
            _eyeDR = LoadAsset("pet_eye_dr.png");
            _eyeB = LoadAsset("pet_eye_b.png");
        }

        private static Bitmap LoadAsset(string suffix)
        {
            try
            {
                var asm = typeof(PetForm).Assembly;
                var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                using var s = asm.GetManifestResourceStream(name);
                if (s == null) return null;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                ms.Position = 0;
                using var tmp = Image.FromStream(ms);
                return new Bitmap(tmp);
            }
            catch { return null; }
        }

        private void BuildMenu()
        {
            _menu = new PetMenu();
            _menu.OnTopToggled = () =>
            {
                _alwaysTop = !_alwaysTop;
                TopMost = _alwaysTop;
                if (_menu != null) _menu.TopOn = _alwaysTop;
                if (OnTopChanged != null) OnTopChanged(_alwaysTop);
            };
            _menu.OnSoundToggled = () =>
            {
                _soundOn = !_soundOn;
                if (_soundOn) EnsureAudio();
                if (_menu != null) _menu.SoundOn = _soundOn;
                if (OnSoundChanged != null) OnSoundChanged(_soundOn);
            };
            _menu.OnMelodyPicked = (idx) =>
            {
                _melody = idx;
                if (_keys != null) _keys.SetSong(idx);
                if (OnMelodyChanged != null) OnMelodyChanged(idx);
            };
        }
        private void ShowPetMenu()
        {
            // 每次新开一个面板：关掉的窗口已释放，不能复用
            if (_menu != null && !_menu.IsDisposed) { try { _menu.Close(); } catch { } }
            BuildMenu();
            _menu.TopOn = _alwaysTop;
            _menu.SoundOn = _soundOn;
            _menu.MelodyIndex = _melody;

            var wa = Screen.FromPoint(new Point(Left + W / 2, Top + H / 2)).WorkingArea;
            int x = Left + (W - _menu.Width) / 2;
            int y = Top - _menu.Height - 8;
            if (y < wa.Top + 4) y = Top + H + 8;
            x = Math.Max(wa.Left + 4, Math.Min(wa.Right - _menu.Width - 4, x));
            y = Math.Max(wa.Top + 4, Math.Min(wa.Bottom - _menu.Height - 4, y));
            _menu.ShowAt(new Point(x, y));
        }

        // ---------------- 键盘音效：弹奏《生日快乐》 ----------------
        private void EnsureAudio()
        {
            if (_waveOut != null) return;
            try
            {
                if (_keys == null) _keys = new MelodyKeys(_melody);
                // 缓冲给足：以前 40ms/2 个缓冲区太紧，声卡来不及取数据就会"噼啪"爆音（小音量也一样）
                var wo = new NAudio.Wave.WaveOutEvent { DesiredLatency = 160, NumberOfBuffers = 4 };
                wo.Init(_keys);
                wo.Play();
                _waveOut = wo;
            }
            catch
            {
                _waveOut = null;
            }
        }

        /// <summary>敲一下键：弹出旋律的下一个音（抬键不再发声）。</summary>
        private void PlayKey()
        {
            if (!_soundOn) return;
            EnsureAudio();
            if (_waveOut == null) return;
            if (_keys != null) _keys.Push();
        }

        public void SetSound(bool on)
        {
            _soundOn = on;
            if (_menu != null) _menu.SoundOn = on;
            if (on) EnsureAudio();
        }

        /// <summary>切换当前弹奏的曲子。</summary>
        public void SetMelody(int idx)
        {
            if (idx < 0 || idx >= MelodyKeys.SongNames.Length) idx = 0;
            _melody = idx;
            if (_keys != null) _keys.SetSong(idx);
            if (_menu != null) _menu.MelodyIndex = idx;
        }

        public void MoveTo(int x, int y)
        {
            _posX = x;
            _posY = y;
            Location = new Point(x, y);
            Render();
        }

        public void SetTop(bool on) { TopMost = on; }

        // 宠物自己的置顶开关（右键菜单「总在前端」）
        public void SetAlwaysTop(bool on)
        {
            _alwaysTop = on;
            TopMost = on;
            if (_menu != null) _menu.TopOn = on;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _live = this;
            _lastInput = DateTime.Now;
            POINT p; if (GetCursorPos(out p)) _cursor = new Point(p.x, p.y);
            _eyeDir = ComputeEye();
            _eyeDirShown = _eyeDir;
            _nextBlinkAt = DateTime.Now.AddMilliseconds(2200 + _rnd.Next(3000));
            if (_soundOn) EnsureAudio();
            Render();
            _anim.Start();
            InstallHooks();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            UninstallHooks();
            _anim.Stop();
            try
            {
                if (_waveOut != null) { _waveOut.Stop(); _waveOut.Dispose(); _waveOut = null; }
            }
            catch { }
            if (_live == this) _live = null;
        }

        private void InstallHooks()
        {
            if (_kHook == IntPtr.Zero)
            {
                _kProc = KeyCallback;
                _kHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kProc, GetModuleHandle(null), 0);
            }
            if (_mHook == IntPtr.Zero)
            {
                _mProc = MouseCallback;
                _mHook = SetWindowsHookEx(WH_MOUSE_LL, _mProc, GetModuleHandle(null), 0);
            }
            // 鼠标交互：100% 缩放用窗口原生点击；缩放机器改由全局钩子，避免命中区错位
            if (_mHook == IntPtr.Zero)
            {
                _mProc = MouseCallback;
                _mHook = SetWindowsHookEx(WH_MOUSE_LL, _mProc, GetModuleHandle(null), 0);
            }
            RefreshInputMode();
        }

        private void SetClickThrough(bool on)
        {
            try
            {
                int ex = GetWindowLong(Handle, -20);
                int nv = on ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
                if (nv != ex) SetWindowLong(Handle, -20, nv);
            }
            catch { }
        }

        private void UninstallHooks()
        {
            if (_kHook != IntPtr.Zero) { UnhookWindowsHookEx(_kHook); _kHook = IntPtr.Zero; }
            _kProc = null;
            if (_mHook != IntPtr.Zero) { UnhookWindowsHookEx(_mHook); _mHook = IntPtr.Zero; }
            _mProc = null;
        }

        private static IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == 0x0201 || msg == 0x0202 || msg == 0x0200 || msg == 0x0204 || msg == 0x0205)
                {
                    var f = _live;
                    if (f != null && !f.IsDisposed && f.IsHandleCreated)
                    {
                        int mx = Marshal.ReadInt32(lParam);
                        int my = Marshal.ReadInt32(lParam, 4);
                        // 钩子里只做搬运，立刻返回：在这里画图/移动窗口会拖慢整个系统的鼠标输入，
                        // 表现成「按住拖动时鼠标像卡住，松手才动」。真正的处理交给消息循环。
                        f._pendMsg = msg;
                        f._pendPt = new Point(mx, my);
                        try { PostMessage(f.Handle, WM_PETMOUSE, IntPtr.Zero, IntPtr.Zero); } catch { }

                        // 落在小强身上的点击不往下传，免得顺带点到桌面/下面的窗口。
                        // 按下这一下必须当场判定：靠每帧刷新的 _hoverPet，光标刚移过来就点右键时，
                        // 标记还是上一帧的（笔记本高缩放机器上就是这个坑：自己的面板和桌面菜单同时弹）。
                        if (f._globalInput && (msg == 0x0201 || msg == 0x0204))
                        {
                            var pt = new Point(mx, my);
                            bool hover;
                            try { hover = f.InPet(pt) && f.IsOnTopAt(pt); }
                            catch { hover = f._hoverPet; }
                            f._hoverPet = hover;
                            if (hover) return (IntPtr)1;
                        }
                        else if (msg == 0x0202 && f._globalInput && f._hoverPet)
                        {
                            return (IntPtr)1;
                        }
                    }
                }
            }
            return CallNextHookEx(_mHook, nCode, wParam, lParam);
        }

        // ---------------- 全局鼠标交互（不经过窗口命中，不受 DPI 缩放影响） ----------------
        private Point _dragOriginPhys;
        private bool _globalInput;              // 是否由全局钩子接管鼠标（非 100% 缩放时）
        private const int WM_PETMOUSE = 0x8001;
        private int _pendMsg;
        private Point _pendPt;
        private bool _hoverPet;                 // 光标此刻是否落在小强身上（钩子判是否吞点击用）
        private DateTime _dragRenderAt = DateTime.MinValue;

        private static readonly bool _dbg = Environment.GetEnvironmentVariable("DESKRO_DEBUG") == "1";
        private static void Log(string s)
        {
            if (!_dbg) return;
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "petdbg.txt"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n");
            }
            catch { }
        }
        private DateTime _inputModeAt;
        private IntPtr _zSelf;
        private Point _zPoint;
        private bool _zHit;

        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);

        private bool OnGlobalMouse(int msg, Point phys)
        {
            Log("msg=" + msg.ToString("X4") + " phys=" + phys.X + "," + phys.Y + " g=" + _globalInput + " drag=" + _dragging);
            if (!_globalInput) return false;    // 100% 缩放时走窗口原生点击，不重复处理
            // 右键面板开着时不抢：面板自己的点击交给它
            if (_menu != null && !_menu.IsDisposed && _menu.Visible) { Log("  menu open -> skip"); return false; }

            if (msg == 0x0201)                 // 左键按下
            {
                bool inPet = InPet(phys);
                bool top = inPet && IsOnTopAt(phys);
                Log("  L-DOWN inPet=" + inPet + " onTop=" + top);
                if (!inPet || !top) return false;
                BeginDragGlobal(phys);
                return true;
            }
            if (msg == 0x0200)                 // 鼠标移动
            {
                if (!_dragging) return false;
                DragGlobal(phys);
                return true;
            }
            if (msg == 0x0202)                 // 左键抬起
            {
                if (!_dragging) return false;
                EndDragGlobal();
                return true;
            }
            if (msg == 0x0204)                 // 右键按下
            {
                if (!InPet(phys) || !IsOnTopAt(phys)) return false;
                ShowPetMenu();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 点是否落在小强的可见像素上（逐像素判定）。为了兼容各种缩放机器，
        /// 同时按「系统把画面整体放大到窗口矩形」和「画面 1:1 贴窗口左上角」两种
        /// 坐标换算试一遍，任意一种命中就算点到小强，点起来更宽松、不会点空。
        /// </summary>
        private bool InPet(Point phys)
        {
            RECT r = PhysRect();
            double f = (r.Right - r.Left) / (double)W;
            if (f <= 0.1 || f > 4) f = 1.0;
            // ① 画面被整体缩放到窗口物理矩形
            if (OpaqueAt(new Point((int)Math.Round((phys.X - r.Left) / f),
                                   (int)Math.Round((phys.Y - r.Top) / f)))) return true;
            // ② 画面按 1:1 物理像素贴在窗口左上角
            if (OpaqueAt(new Point(phys.X - r.Left, phys.Y - r.Top))) return true;
            // ③ 窗口矩形拿到的是虚拟坐标
            if (OpaqueAt(new Point(phys.X - Location.X, phys.Y - Location.Y))) return true;
            // ④ 最后兜底：实在换算不上（某些机器的缩放行为很怪），只要落在小强这块窗口里就算，
            //    宁可点空白处也能拖，也别出现「只有右下角能点」。
            return phys.X >= r.Left && phys.X < r.Right && phys.Y >= r.Top && phys.Y < r.Bottom;
        }

        /// <summary>小强此刻是否在最上层（被别的窗口盖住时不抢点击）。</summary>
        private bool IsOnTopAt(Point phys)
        {
            _zSelf = Handle;
            _zPoint = phys;
            _zHit = false;
            EnumWindows(ZOrderProc, IntPtr.Zero);
            return _zHit;
        }

        private bool ZOrderProc(IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            if (h == _zSelf) { _zHit = true; return false; }
            int ex = GetWindowLong(h, -20);
            if ((ex & WS_EX_TRANSPARENT) != 0) return true;      // 穿透窗口不算遮挡
            RECT r;
            if (!GetWindowRect(h, out r)) return true;
            if (_zPoint.X >= r.Left && _zPoint.X < r.Right && _zPoint.Y >= r.Top && _zPoint.Y < r.Bottom)
                return false;                                    // 有别的窗口压在上面
            return true;
        }

        /// <summary>把物理像素坐标换算成窗口客户坐标（自己量窗口真实尺寸，不猜 DPI）。</summary>
        private Point ToClient(Point phys)
        {
            RECT r = PhysRect();
            double f = (r.Right - r.Left) / (double)W;
            if (f <= 0.1 || f > 4) f = 1.0;
            return new Point((int)Math.Round((phys.X - r.Left) / f), (int)Math.Round((phys.Y - r.Top) / f));
        }

        /// <summary>取窗口的真实矩形（物理像素）——临时切到 Per-Monitor V2 让系统不做虚拟化。</summary>
        private RECT PhysRect()
        {
            RECT r = new RECT();
            try
            {
                IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-4));
                try { GetWindowRect(Handle, out r); }
                finally { SetThreadDpiAwarenessContext(old); }
            }
            catch { }
            if (r.Right - r.Left <= 0)
            {
                r.Left = Location.X; r.Top = Location.Y;
                r.Right = r.Left + W; r.Bottom = r.Top + H;
            }
            return r;
        }

        private double ScaleFactor()
        {
            RECT r = PhysRect();
            double f = (r.Right - r.Left) / (double)W;
            return (f <= 0.1 || f > 4) ? 1.0 : f;
        }

        /// <summary>系统显示缩放（1.0 = 100%）。临时切到 Per-Monitor V2 问，拿到的是真实值。</summary>
        private double SystemScale()
        {
            try
            {
                IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-4));
                try
                {
                    uint dpi = GetDpiForSystem();
                    if (dpi >= 48 && dpi <= 480) return dpi / 96.0;
                }
                finally { SetThreadDpiAwarenessContext(old); }
            }
            catch { }
            return 1.0;
        }

        private void BeginDragGlobal(Point phys)
        {
            _dragOriginPhys = phys;
            _dragStart = new Point(_posX, _posY);
            _dragging = true;
            _movedWhileDown = false;
            _lastInput = DateTime.Now;
            _sleeping = false;
            var c = ToClient(phys);
            if (c.Y < H * 0.55) _bumpAt = DateTime.Now;   // 拍到脑袋：触角晃一下
            _tapAt = (_clickCount++ % 2 == 0) ? DateTime.Now : DateTime.MinValue;
            Render();
        }

        private void DragGlobal(Point phys)
        {
            double f = ScaleFactor();
            int dx = (int)Math.Round((phys.X - _dragOriginPhys.X) / f);
            int dy = (int)Math.Round((phys.Y - _dragOriginPhys.Y) / f);
            if (!_movedWhileDown && (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)) _movedWhileDown = true;
            if (!_movedWhileDown) return;
            _posX = _dragStart.X + dx;
            _posY = _dragStart.Y + dy;
            Location = new Point(_posX, _posY);
            // 拖动时画面最多刷 30 帧，别把消息循环堵住（堵住会连带鼠标发飘）
            if ((DateTime.Now - _dragRenderAt).TotalMilliseconds >= 33)
            {
                _dragRenderAt = DateTime.Now;
                Render();
            }
        }

        private void EndDragGlobal()
        {
            _dragging = false;
            if (_movedWhileDown && OnMoved != null) OnMoved(_posX, _posY);
            _dragRenderAt = DateTime.MinValue;
            Render();
        }

        /// <summary>
        /// 非 100% 缩放时才启用「整窗穿透 + 全局鼠标接管」：
        /// 缩放机器上系统按物理像素判定分层窗口的透明区，判定会错位，
        /// 所以干脆不让窗口参与命中，改由钩子自己算。
        /// 100% 缩放保持原来的原生点击方式，行为完全不变。
        /// </summary>
        private void RefreshInputMode()
        {
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                bool need;
                try
                {
                    // 窗口矩形被放大 或 系统本身不是 100%：任一成立就改用钩子接管
                    need = Math.Abs(ScaleFactor() - 1.0) > 0.02 || Math.Abs(SystemScale() - 1.0) > 0.02;
                }
                catch { need = false; }
                if (Environment.GetEnvironmentVariable("DESKRO_FORCE_GLOBAL") == "1") need = true;   // 测试用
                if (need != _globalInput)
                {
                    _globalInput = need;
                    SetClickThrough(need);
                }
            }
            catch { }
        }

        private static IntPtr KeyCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == 0x0100 || msg == 0x0104)
                {
                    int vk = Marshal.ReadInt32(lParam);
                    var f = _live;
                    if (f != null && !f.IsDisposed)
                    {
                        try { f.OnKeyDown(vk); } catch { }
                    }
                }
                else if (msg == 0x0101 || msg == 0x0105)
                {
                    int vk = Marshal.ReadInt32(lParam);
                    var f = _live;
                    if (f != null && !f.IsDisposed)
                    {
                        try { f.OnKeyUpHook(vk); } catch { }
                    }
                }
            }
            return CallNextHookEx(_kHook, nCode, wParam, lParam);
        }

        private void OnKeyDown(int vk)
        {
            // Esc：把开着的小面板收起来
            if (vk == 0x1B && _menu != null && !_menu.IsDisposed && _menu.Visible)
            {
                try { _menu.Dismiss(); } catch { }
            }
            // 按住不放时系统会不停发"重复按下"，这里只认第一次按下，避免瞬间刷完一首曲子
            if (!_down.Add(vk)) return;

            _lastInput = DateTime.Now;
            _sleeping = false;
            _tapAt = DateTime.Now;

            PlayKey();

            string ch = KeyChar(vk);
            if (!string.IsNullOrEmpty(ch))
            {
                _letter = ch;
                _letterAt = DateTime.Now;
            }
        }

        // 抬键：只是把按键从"按下中"里去掉，旋律不在这里推进
        private void OnKeyUpHook(int vk)
        {
            _down.Remove(vk);
        }

        // 兜底：万一某个键的抬起事件没收到（比如钩子装上时正按着），定期把"其实已经松开"的键清掉
        private DateTime _sweepAt = DateTime.MinValue;
        private void SweepStuckKeys()
        {
            if (_down.Count == 0) return;
            if ((DateTime.Now - _sweepAt).TotalMilliseconds < 800) return;
            _sweepAt = DateTime.Now;
            try
            {
                var del = new List<int>();
                foreach (int vk in _down)
                    if ((GetAsyncKeyState(vk) & 0x8000) == 0) del.Add(vk);
                foreach (int vk in del) _down.Remove(vk);
            }
            catch { }
        }

        private static string KeyChar(int vk)
        {
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return ((char)('0' + (vk - 0x60))).ToString();
            switch (vk)
            {
                case 0x20: return "空格";
                case 0x0D: return "回车";
                case 0x08: return "退格";
                case 0x09: return "Tab";
                case 0x1B: return "Esc";
                case 0xBA: return ";";
                case 0xBB: return "=";
                case 0xBC: return ",";
                case 0xBD: return "-";
                case 0xBE: return ".";
                case 0xBF: return "/";
                case 0xC0: return "`";
                case 0xDB: return "[";
                case 0xDC: return "\\";
                case 0xDD: return "]";
                case 0xDE: return "'";
            }
            return "";
        }

        // 0 中间 / 1 看左 / 2 看右 / 3 看上
        private int ComputeEye()
        {
            if (_sleeping) return 0;
            int cx = _posX + W / 2;              // 窗口中心
            int cy = _posY + EYE_Y / 2 + 20;     // 眼睛所在的屏幕高度
            int dx = _cursor.X - cx;
            int dy = _cursor.Y - cy;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            if (dist < 46) return 0;             // 光标就贴在它眼前：看正中

            // 8 个方向：0=右 1=右上 2=上 3=左上 4=左 5=左下 6=下 7=右下
            double ang = Math.Atan2(-dy, dx) * 180.0 / Math.PI;
            int sector = (int)Math.Round(ang / 45.0);
            if (sector < 0) sector += 8;
            if (sector > 7) sector -= 8;
            return new[] { 2, 6, 3, 5, 1, 7, 4, 8 }[sector];
        }

        private Bitmap EyePatch(int dir)
        {
            switch (dir)
            {
                case 1: return _eyeL;
                case 2: return _eyeR;
                case 3: return _eyeU;
                case 4: return _eyeD;
                case 5: return _eyeUL;
                case 6: return _eyeUR;
                case 7: return _eyeDL;
                case 8: return _eyeDR;
                default: return null;
            }
        }

        private void Tick()
        {
            if (IsDisposed) return;

            // 每秒复核一次缩放进制：小强被拖到另一块不同缩放的屏幕上也能自动切换
            if ((DateTime.Now - _inputModeAt).TotalMilliseconds > 1200)
            {
                _inputModeAt = DateTime.Now;
                RefreshInputMode();
            }

            SweepStuckKeys();

            // 左键其实早就松开了、收尾事件却丢了：强制结束拖动，别让小强一直跟着光标乱跑
            // （只在窗口原生点击模式检查；钩子模式会吞掉按下事件，按键状态查不到）
            if (!_globalInput && _dragging && (GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                _dragging = false;
                if (Capture) Capture = false;
                if (_movedWhileDown && OnMoved != null) OnMoved(_posX, _posY);
            }

            POINT cp;
            if (GetCursorPos(out cp)) _cursor = new Point(cp.x, cp.y);
            // 记一下光标是否压在小强身上：钩子里据此决定要不要吞掉这次点击
            try { _hoverPet = _globalInput && InPet(_cursor); } catch { _hoverPet = false; }
            int cdx = _cursor.X - _pawCursor.X;
            int cdy = _cursor.Y - _pawCursor.Y;
            _pawCursor = _cursor;

            // 鼠标在动也算“有操作”，不然只滑鼠标不敲键盘它会误睡
            if (Math.Abs(_cursor.X - _lastCursor.X) > 6 || Math.Abs(_cursor.Y - _lastCursor.Y) > 6)
            {
                _lastCursor = _cursor;
                _lastInput = DateTime.Now;
                _sleeping = false;
            }

            bool tapOn = (DateTime.Now - _tapAt).TotalMilliseconds < 120;
            bool letterOn = (DateTime.Now - _letterAt).TotalMilliseconds < 900;
            bool bumping = (DateTime.Now - _bumpAt).TotalMilliseconds < BUMP_MS;
            bool wasSleeping = _sleeping;
            if (!_sleeping && (DateTime.Now - _lastInput).TotalSeconds >= 45) _sleeping = true;

            // 眼睛方向：先跟目标，稳定 60 毫秒再切过去，避免边界抖动
            int want = ComputeEye();
            if (want == _eyeDir) _eyePending = want;
            else if (want != _eyePending) { _eyePending = want; _eyePendingAt = DateTime.Now; }
            else if ((DateTime.Now - _eyePendingAt).TotalMilliseconds >= 60) _eyeDir = want;

            // 眨眼
            bool wasBlinking = _blinking;
            if (!_sleeping)
            {
                if (DateTime.Now >= _nextBlinkAt)
                {
                    _blinkAt = DateTime.Now;
                    _nextBlinkAt = DateTime.Now.AddMilliseconds(2600 + _rnd.Next(4400));
                }
                _blinking = (DateTime.Now - _blinkAt).TotalMilliseconds < BLINK_MS;
            }
            else
            {
                _blinking = false;
                _nextBlinkAt = DateTime.Now.AddMilliseconds(2000);
            }

            bool eyeChanged = _eyeDir != _eyeDirShown || _blinking != _blinkingShown;

            // 两手：左手跟着敲键左右挪，右手跟着鼠标方向轻推（幅度小，能看出动作即可）
            // 右手只动手腕：按光标横向速度让手绕腕转一点，胳膊完全不动；左手固定在键盘上不动
            if (_sleeping) _pawRrotT = 0f;
            else _pawRrotT = Math.Max(-4.5f, Math.Min(4.5f, cdx * 0.7f));

            float oRot = _pawRrot;
            _pawRrot += (_pawRrotT - _pawRrot) * 0.32f;
            if (Math.Abs(_pawRrot - _pawRrotT) < 0.05f) _pawRrot = _pawRrotT;
            bool pawMoved = Math.Abs(_pawRrot - oRot) > 0.02f;

            if (eyeChanged || wasSleeping != _sleeping || wasBlinking != _blinking || tapOn || letterOn || bumping || pawMoved)
                Render();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                if (_globalInput) return;       // 缩放机器上由鼠标钩子统一弹面板，这里再来一次就会弹两个
                ShowPetMenu();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                Capture = true;                 // 抓住鼠标：拖到窗口外面也不会丢松手事件
                _movedWhileDown = false;
                _dragOrigin = Cursor.Position;
                _dragStart = new Point(_posX, _posY);
                _lastInput = DateTime.Now;
                _sleeping = false;
                if (e.Y < H * 0.55) _bumpAt = DateTime.Now;   // 拍到脑袋：触角晃一下
                _tapAt = (_clickCount++ % 2 == 0) ? DateTime.Now : DateTime.MinValue;
                Render();
            }
        }

        /// <summary>
        /// 可点范围由自己判定：不透明区域返回 HTCLIENT（能接拖动），透明区域返回
        /// HTTRANSPARENT（点击穿透到下面的窗口）。不再依赖 Region / 分层窗口 alpha 判定——
        /// 那套判定按物理像素缩放，高 DPI（125%/150%）机器上会和画面错位，
        /// 表现成「只有右下角一小块能点」。
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84;
            if (m.Msg == WM_PETMOUSE)
            {
                // 钩子线程搬过来的鼠标事件，在这里（正常消息循环里）处理
                try { OnGlobalMouse(_pendMsg, _pendPt); } catch { }
                return;
            }
            if (m.Msg == WM_NCHITTEST)
            {
                base.WndProc(ref m);
                int lp = m.LParam.ToInt32();
                var sp = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                bool hit = OpaqueAt(PointToClient(sp));
                if (!hit)
                {
                    // 兜底：万一系统传的是物理像素坐标，再按窗口自身坐标算一遍
                    hit = OpaqueAt(new Point(sp.X - Location.X, sp.Y - Location.Y));
                }
                m.Result = (IntPtr)(hit ? 1 : -1);
                return;
            }
            base.WndProc(ref m);
        }

        private bool OpaqueAt(Point p)
        {
            if (p.X < 0 || p.Y < 0 || p.X >= W || p.Y >= H)
            {
                var full = new Rectangle(0, 0, W, H);
                return full.Contains(p);
            }
            EnsureMask();
            var mask = _mask;
            if (mask == null) return true;
            return mask[p.Y * W + p.X] != 0;
        }

        /// <summary>按当前画面刷新逐像素可点表（画面动得慢，150ms 刷一次足够）。</summary>
        private void EnsureMask()
        {
            if (_mask != null && (DateTime.Now - _maskAt).TotalMilliseconds < 150) return;
            try
            {
                var data = _win.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, _win.PixelFormat);
                var line = new byte[data.Stride];
                var mask = new byte[W * H];
                try
                {
                    for (int y = 0; y < H; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), line, 0, data.Stride);
                        for (int x = 0; x < W; x++)
                            mask[y * W + x] = line[x * 4 + 3] > 24 ? (byte)1 : (byte)0;
                    }
                }
                finally { _win.UnlockBits(data); }
                _mask = mask;
                _maskAt = DateTime.Now;
            }
            catch { _mask = null; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            var cur = Cursor.Position;
            int dx = cur.X - _dragOrigin.X;
            int dy = cur.Y - _dragOrigin.Y;
            if (!_movedWhileDown && (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)) _movedWhileDown = true;
            if (_movedWhileDown)
            {
                _posX = _dragStart.X + dx;
                _posY = _dragStart.Y + dy;
                Location = new Point(_posX, _posY);
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = false;
            if (Capture) Capture = false;
            if (_movedWhileDown && OnMoved != null) OnMoved(_posX, _posY);
        }

        // ---------------- 绘制 ----------------
        private void Render()
        {
            if (!IsHandleCreated || IsDisposed) return;

            bool tapOn = (DateTime.Now - _tapAt).TotalMilliseconds < 120;
            bool letterOn = (DateTime.Now - _letterAt).TotalMilliseconds < 900;
            _eyeDirShown = _eyeDir;
            _blinkingShown = _blinking;

            double bt = (DateTime.Now - _bumpAt).TotalMilliseconds;
            bool bumping = bt >= 0 && bt < BUMP_MS;
            double ph = bumping ? bt / BUMP_MS : 0;
            double bumpAng = bumping ? 5.2 * Math.Sin(ph * Math.PI * 5) * (1 - ph) : 0;
            double bumpX = bumping ? 4.5 * Math.Sin(ph * Math.PI * 5) * (1 - ph) : 0;

            using (var g = Graphics.FromImage(_canvas))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                if (bumping)
                {
                    g.TranslateTransform((float)(CW / 2.0 + bumpX), CH);
                    g.RotateTransform((float)bumpAng);
                    g.TranslateTransform((float)(-CW / 2.0), -CH);
                }

                var body = _sleeping ? _sleep : _base;
                if (body != null) g.DrawImage(body, new Rectangle(0, 0, CW, CH));

                // 两只手：干净底图上的独立图层，可小幅位移
                if (!_sleeping)
                {
                    if (_pawL != null)
                        g.DrawImage(_pawL, new RectangleF(PAW_LX, PAW_LY, _pawL.Width, _pawL.Height));
                    if (_armR != null)
                        g.DrawImage(_armR, new RectangleF(PAW_RX, PAW_RY, _armR.Width, _armR.Height));
                    if (_pawR != null)
                    {
                        // 绕手腕转：胳膊留在原地，只有手和鼠标跟着动
                        var st = g.Save();
                        g.TranslateTransform(PAW_RX + WRIST_X, PAW_RY + WRIST_Y);
                        g.RotateTransform(_pawRrot);
                        g.DrawImage(_pawR, new RectangleF(-WRIST_X, -WRIST_Y, _pawR.Width, _pawR.Height));
                        g.Restore(st);
                    }

                    Bitmap eye = _blinking ? _eyeB : EyePatch(_eyeDir);
                    if (eye != null) g.DrawImage(eye, new Rectangle(EYE_X, EYE_Y, eye.Width, eye.Height));
                }

                if (bumping) g.ResetTransform();

                if (!_sleeping && letterOn && _letter.Length > 0) DrawKeycap(g, (DateTime.Now - _letterAt).TotalMilliseconds);
            }

            using (var g2 = Graphics.FromImage(_win))
            {
                g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g2.Clear(Color.Transparent);
                g2.DrawImage(_canvas, new Rectangle(0, 0, W, H));
            }

            UpdateHitArea();
            PushToScreen();
        }

        /// <summary>
        /// 清掉历史上的 Region 限制：Region 在高 DPI 缩放时坐标系会错位，
        /// 可点范围会被压成一小块。可点范围改由逐像素 mask + WM_NCHITTEST 判定。
        /// </summary>
        private void UpdateHitArea()
        {
            if (_regionCleared) return;
            _regionCleared = true;
            try
            {
                if (Region != null)
                {
                    var old = Region;
                    Region = null;
                    old.Dispose();
                }
            }
            catch { }
        }

        private void DrawKeycap(Graphics g, double ageMs)
        {
            // 最后 250 毫秒淡出
            int alpha = 255;
            if (ageMs > 650) alpha = (int)(255 * (1 - (ageMs - 650) / 250.0));
            if (alpha <= 0) return;
            alpha = Math.Max(0, Math.Min(255, alpha));

            bool wideWord = _letter.Length > 1;
            int bw = wideWord ? 96 : 66;
            int bh = 66;
            int x = 4, y = 138;

            var fill = Color.FromArgb(alpha, 255, 253, 248);
            var ink = Color.FromArgb(alpha, 96, 60, 36);
            var edge = Color.FromArgb(alpha, 110, 70, 42);

            // 底部投影，让键帽浮起来
            using (var path = Gfx.Round(new Rectangle(x + 3, y + 5, bw, bh), 14))
            using (var b = new SolidBrush(Color.FromArgb((int)(alpha * 0.16), 60, 40, 26)))
                g.FillPath(b, path);

            using (var path = Gfx.Round(new Rectangle(x, y, bw, bh), 14))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, path);
            using (var pen = new Pen(edge, 4f))
            using (var path = Gfx.Round(new Rectangle(x + 2, y + 2, bw - 4, bh - 4), 12))
                g.DrawPath(pen, path);

            using (var f = new Font("Microsoft YaHei UI", wideWord ? 22f : 34f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(ink))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(_letter, f, b, new RectangleF(x, y - 2, bw, bh), sf);
        }

        private void PushToScreen()
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = _win.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(memDc, hBmp);

            var size = new SIZE { cx = W, cy = H };
            var srcPt = new POINT { x = 0, y = 0 };
            var topPos = new POINT { x = _posX, y = _posY };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };

            UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref srcPt, 0, ref blend, 2);

            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// 宠物右键小面板：和设置菜单同一套卡片 + 胶囊开关的样式，只有「总在前端」「键盘音效」两项。
    /// </summary>
    internal class PetMenu : Form
    {
        private const int PadX = 6;
        private const int RowH = 40;
        private const int RowW = 168;

        private readonly string[] _labels = { "总在前端", "键盘音效" };
        private int _hover = -1;

        public bool TopOn = true;
        public bool SoundOn = true;
        public int MelodyIndex;
        public Action OnTopToggled;
        public Action OnSoundToggled;
        public Action<int> OnMelodyPicked;

        private MelodyPicker _picker;
        private bool _pickerOpen;
        private bool _closing;
        private DateTime _keepOpenUntil = DateTime.MinValue;   // 刚点过开关，别因为失焦就收回去
        private System.Windows.Forms.Timer _watch;
        private bool _leftPrev;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

        private void BringToFrontNoActivate()
        {
            try { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE); } catch { }
        }

        public PetMenu()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(PadX * 2 + RowW, PadX * 2 + RowH * 2);
            BackColor = Theme.Card;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        private Rectangle RowRect(int i)
        {
            return new Rectangle(PadX, PadX + i * RowH, RowW, RowH);
        }

        // 开关本体（只有点这里才切换），右侧 40×20 的胶囊
        private Rectangle SwitchRect(int i)
        {
            var r = RowRect(i);
            return new Rectangle(r.Right - 52, r.Y + r.Height / 2 - 10, 40, 20);
        }

        // 文字区（第 1 行的文字点了会弹出曲子菜单，第 0 行文字点了什么都不做）
        private Rectangle TextRect(int i)
        {
            var r = RowRect(i);
            return new Rectangle(r.X, r.Y, r.Width - 58, r.Height);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);
            Activate();

            // 面板不一定抢得到焦点（宠物窗口是无激活的），失焦关闭不可靠，
            // 这里自己盯左键：点到面板和曲子菜单外面就收起。
            if (_watch == null)
            {
                _watch = new System.Windows.Forms.Timer { Interval = 70 };
                _watch.Tick += (s, a) => WatchOutside();
            }
            _watch.Start();
        }

        private void WatchOutside()
        {
            if (!Visible) { if (_watch != null) _watch.Stop(); return; }
            bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (down && !_leftPrev)
            {
                var p = Cursor.Position;
                bool inMenu = Bounds.Contains(p);
                bool inPicker = _picker != null && !_picker.IsDisposed && _picker.Visible && _picker.Bounds.Contains(p);
                if (!inMenu && !inPicker) CloseAll();
            }
            _leftPrev = down;
        }

        /// <summary>外部（Esc 键、宠物那边）收面板用。</summary>
        public void Dismiss()
        {
            if (IsDisposed) return;
            CloseAll();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { if (_watch != null) { _watch.Stop(); _watch.Dispose(); _watch = null; } } catch { }
            base.OnFormClosed(e);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_pickerOpen) return;                    // 弹出曲子菜单时先别关掉自己
            if (DateTime.Now < _keepOpenUntil) return;  // 刚点了开关，这次失焦忽略
            CloseAll();
        }

        private void CloseAll()
        {
            if (_closing) return;
            _closing = true;
            try { if (_picker != null && !_picker.IsDisposed) _picker.Close(); } catch { }
            try { Close(); } catch { }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { CloseAll(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        public void ShowAt(Point p)
        {
            if (Visible) Close();
            Location = p;
            Show();
        }

        private void ShowPicker()
        {
            if (_picker != null && !_picker.IsDisposed) { _picker.Close(); return; }

            _pickerOpen = true;
            var pk = new MelodyPicker(MelodyKeys.SongNames, MelodyIndex);
            _picker = pk;
            pk.OnPick = (idx) =>
            {
                MelodyIndex = idx;
                if (OnMelodyPicked != null) OnMelodyPicked(idx);
                CloseAll();
            };
            pk.FormClosed += (s, e) =>
            {
                if (!_closing) { _closing = false; CloseAll(); }
            };

            var wa = Screen.FromPoint(new Point(Left, Top)).WorkingArea;
            int x = Right + 4;
            if (x + pk.Width > wa.Right - 4) x = Left - pk.Width - 4;
            int y = Top + RowRect(1).Y;
            y = Math.Max(wa.Top + 4, Math.Min(wa.Bottom - pk.Height - 4, y));
            x = Math.Max(wa.Left + 4, x);
            pk.ShowAt(new Point(x, y));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = -1;
            bool hand = false;
            for (int i = 0; i < _labels.Length; i++)
            {
                if (SwitchRect(i).Contains(e.Location)) { h = i; hand = true; break; }
                if (i == 1 && TextRect(i).Contains(e.Location)) { h = i; hand = true; break; }
            }
            if (h != _hover) { _hover = h; Invalidate(); }
            Cursor = hand ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            // 只有点到开关本体才改设置；第 1 行点文字是弹出曲子菜单
            if (SwitchRect(0).Contains(e.Location))
            {
                _keepOpenUntil = DateTime.Now.AddMilliseconds(800);
                TopOn = !TopOn;
                if (OnTopToggled != null) OnTopToggled();
                // 宠物会跟着置顶/取消置顶，面板得重新压回最上面，并且不随这次失焦关闭
                BringToFrontNoActivate();
                Activate();
                Invalidate();
                return;
            }
            if (SwitchRect(1).Contains(e.Location))
            {
                _keepOpenUntil = DateTime.Now.AddMilliseconds(500);
                SoundOn = !SoundOn;
                if (OnSoundToggled != null) OnSoundToggled();
                Invalidate();
                return;
            }
            if (TextRect(1).Contains(e.Location))
            {
                ShowPicker();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (var b = new SolidBrush(Theme.Card))
                g.FillRectangle(b, ClientRectangle);
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);

            for (int i = 0; i < _labels.Length; i++)
            {
                var r = RowRect(i);
                if (i == _hover) Gfx.FillRound(g, Theme.CardHi, r, 8);

                bool on = i == 0 ? TopOn : SoundOn;

                using (var f = Theme.FR(13.5f))
                using (var b = new SolidBrush(Theme.TextColor))
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                    g.DrawString(_labels[i], f, b, new RectangleF(r.X + 10, r.Y, r.Width - 68, r.Height), sf);

                int cy = r.Y + r.Height / 2;
                var sw = new Rectangle(r.Right - 52, cy - 10, 40, 20);
                using (var p = Gfx.Round(sw, 10))
                using (var b = new SolidBrush(on ? Theme.Accent : Theme.Mix(Theme.Card, Theme.TextColor, 0.22)))
                    g.FillPath(b, p);
                int kx = on ? sw.Right - 18 : sw.X + 2;
                using (var b = new SolidBrush(Color.White))
                    g.FillEllipse(b, new Rectangle(kx, sw.Y + 2, 16, 16));
            }
        }
    }

    /// <summary>
    /// 曲子选择小菜单：点「键盘音效」的文字弹出来，列出所有曲子，当前的在前面打个勾。
    /// </summary>
    internal class MelodyPicker : Form
    {
        private const int PadX = 6;
        private const int RowH = 38;
        private const int RowW = 132;

        private readonly string[] _items;
        private readonly int _current;
        private int _hover = -1;

        public Action<int> OnPick;

        public MelodyPicker(string[] items, int current)
        {
            _items = items;
            _current = current;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(PadX * 2 + RowW, PadX * 2 + RowH * items.Length);
            BackColor = Theme.Card;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        private Rectangle RowRect(int i)
        {
            return new Rectangle(PadX, PadX + i * RowH, RowW, RowH);
        }

        public void ShowAt(Point p)
        {
            Location = p;
            Show();
            Activate();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), 12))
                Region = new Region(p);
            Activate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = -1;
            for (int i = 0; i < _items.Length; i++) if (RowRect(i).Contains(e.Location)) h = i;
            if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < _items.Length; i++)
            {
                if (!RowRect(i).Contains(e.Location)) continue;
                if (OnPick != null) OnPick(i);
                return;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (var b = new SolidBrush(Theme.Card))
                g.FillRectangle(b, ClientRectangle);
            Gfx.StrokeRound(g, Theme.Line, new Rectangle(0, 0, Width - 1, Height - 1), 12, 1f);

            for (int i = 0; i < _items.Length; i++)
            {
                var r = RowRect(i);
                bool sel = i == _current;
                if (i == _hover) Gfx.FillRound(g, Theme.CardHi, r, 8);

                if (sel)
                {
                    using (var f = Theme.FR(13f))
                    using (var b = new SolidBrush(Theme.Accent))
                    using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                        g.DrawString("✓", f, b, new RectangleF(r.X + 10, r.Y, 16, r.Height), sf);
                }

                using (var f = Theme.FR(13f))
                using (var b = new SolidBrush(sel ? Theme.Accent : Theme.TextColor))
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                    g.DrawString(_items[i], f, b, new RectangleF(r.X + 30, r.Y, r.Width - 36, r.Height), sf);
            }
        }
    }
}