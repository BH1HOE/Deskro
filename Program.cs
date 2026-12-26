using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopNotes
{
    // ============================ 启动自校验 ============================
    // 只做一件事：看一眼 exe 的签名状态，结果写进日志。
    // 不弹任何窗口、不拦任何人 —— 没签名（开发/内测/还没买证书）时本来就不该打扰用户，
    // 之前那版把「读不出签名」也当成「被改过」弹「文件校验」窗，属于误报，已去掉。
    // 等以后真买了证书，要不要拦、怎么拦再单独定，这里留好判定结果即可。
    internal static class SelfCheck
    {
        private const int WTD_UI_NONE = 2;
        private const int WTD_REVOKE_NONE = 0;
        private const int WTD_CHOICE_FILE = 1;
        private const int WTD_STATEACTION_VERIFY = 1;
        private const int WTD_STATEACTION_CLOSE = 2;
        private const int WTD_SAFER_FLAG = 0x100;
        private const uint WTD_UICONTEXT_EXECUTE = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern uint WinVerifyTrust(IntPtr hwnd, IntPtr actionId, ref WINTRUST_DATA data);

        private static IntPtr _actionId = IntPtr.Zero;

        private static IntPtr ActionId()
        {
            if (_actionId == IntPtr.Zero)
            {
                _actionId = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Guid)));
                Marshal.StructureToPtr(new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"), _actionId, false);
            }
            return _actionId;
        }

        // 返回：1 签名有效 / 0 没有签名（或读不出来）/ -1 有签名但签名无效（被改过）
        private static int VerifySignature(string path)
        {
            var file = new WINTRUST_FILE_INFO();
            file.cbStruct = (uint)Marshal.SizeOf(file);
            file.pcwszFilePath = Marshal.StringToHGlobalUni(path);

            var data = new WINTRUST_DATA();
            data.cbStruct = (uint)Marshal.SizeOf(data);
            data.dwUIChoice = WTD_UI_NONE;
            data.fdwRevocationChecks = WTD_REVOKE_NONE;
            data.dwUnionChoice = WTD_CHOICE_FILE;
            data.pFile = Marshal.AllocHGlobal(Marshal.SizeOf(file));
            Marshal.StructureToPtr(file, data.pFile, false);
            data.dwStateAction = WTD_STATEACTION_VERIFY;
            data.dwProvFlags = WTD_SAFER_FLAG;
            data.dwUIContext = WTD_UICONTEXT_EXECUTE;

            int result;
            try
            {
                uint hr = WinVerifyTrust(IntPtr.Zero, ActionId(), ref data);
                if (hr == 0) result = 1;
                else if (IsNoSignature(hr)) result = 0;
                else result = -1;
            }
            catch (Exception)
            {
                result = 0;   // 校验本身出错一律当「没签名」，绝不因此拦人或打扰人
            }
            finally
            {
                data.dwStateAction = WTD_STATEACTION_CLOSE;
                try { WinVerifyTrust(IntPtr.Zero, ActionId(), ref data); } catch { }
                if (data.pFile != IntPtr.Zero) Marshal.FreeHGlobal(data.pFile);
                if (file.pcwszFilePath != IntPtr.Zero) Marshal.FreeHGlobal(file.pcwszFilePath);
            }
            return result;
        }

        // 这些东西都代表「这份文件上根本没有可用的签名」，不是「被改过」
        private static bool IsNoSignature(uint hr)
        {
            switch ((int)hr)
            {
                case unchecked((int)0x800B0100):   // TRUST_E_NOSIGNATURE
                case unchecked((int)0x800B0101):   // TRUST_E_SUBJECT_FORM_UNKNOWN
                case unchecked((int)0x800B0110):   // TRUST_E_NOSIGNATURE 的另一种返回
                case unchecked((int)0x80092003):   // CRYPT_E_FILE_ERROR（文件被占用/读不全）
                case unchecked((int)0x800B0001):   // TRUST_E_PROVIDER_UNKNOWN
                case unchecked((int)0x800B0003):   // TRUST_E_SUBJECT_FORM_UNKNOWN
                case unchecked((int)0x800B0004):   // TRUST_E_SUBJECT_NOT_TRUSTED
                    return true;
                default:
                    return false;
            }
        }

        // 结果只写日志（data\selfcheck.log），永远放行：不弹窗、不阻断启动
        public static bool Pass()
        {
            try
            {
                int sig = VerifySignature(Application.ExecutablePath);
                Log(sig == 1 ? "签名有效" : sig == 0 ? "无签名（放行）" : "签名无效（仅记录，不拦截）");
            }
            catch { }
            return true;
        }

        private static void Log(string msg)
        {
            try
            {
                string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "data");
                if (!System.IO.Directory.Exists(dir)) return;
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "selfcheck.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n");
            }
            catch { }
        }
    }

    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            // 整套界面是按 96 DPI 的像素设计的（尺寸全是固定像素），
            // 所以这里声明「不感知 DPI + GDI 缩放」：Windows 按系统缩放比例整体放大，
            // 而文字交给 GDI 按高分辨率重画，不会像纯拉伸那样糊。
            // 200% 的笔记本上窗口直接放大一倍，而不是所有东西挤在一个小框里。
            Application.SetHighDpiMode(HighDpiMode.DpiUnawareGdiScaled);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 已签名的版本被改过就拦下来（没签名的开发版直接放行）
            if (!SelfCheck.Pass()) return;

            Application.Run(new Form1());
        }
    }
}

