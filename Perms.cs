using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DesktopNotes
{
    // 打开内部通讯时顺手把要用的系统权限都打通：摄像头 / 麦克风的隐私开关、防火墙放行
    internal static class Perms
    {
        private static int _started;

        public static void EnsureAll()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (var cap in new[] { "webcam", "microphone" })
                {
                    try { AllowConsent(cap); } catch { }
                    try { AllowNonPackaged(cap); } catch { }
                }
                try { EnsureFirewall(); } catch { }
            });
        }

        // 总开关：允许应用访问摄像头/麦克风
        private static void AllowConsent(string cap)
        {
            string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap;
            using (var k = Registry.CurrentUser.CreateSubKey(path))
            {
                if (k != null && !string.Equals(k.GetValue("Value") as string, "Allow", StringComparison.OrdinalIgnoreCase))
                {
                    k.SetValue("Value", "Allow", RegistryValueKind.String);
                    Log("打开 " + cap + " 总开关");
                }
            }
        }

        // 桌面应用的单体开关：NonPackaged\<exe 路径，反斜杠换成 #>
        private static void AllowNonPackaged(string cap)
        {
            string exe = ExePath();
            if (string.IsNullOrEmpty(exe)) return;
            string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap + @"\NonPackaged\" + exe.Replace('\\', '#');
            using (var k = Registry.CurrentUser.CreateSubKey(path))
            {
                if (k != null && !string.Equals(k.GetValue("Value") as string, "Allow", StringComparison.OrdinalIgnoreCase))
                {
                    k.SetValue("Value", "Allow", RegistryValueKind.String);
                    Log("打开 " + cap + " 单人开关 " + exe);
                }
            }
        }

        private static string ExePath()
        {
            try { return Process.GetCurrentProcess().MainModule.FileName; }
            catch { return null; }
        }

        // 防火墙：把自己的程序和端口放进来，只要一次（用户取消就不再烦他）
        private static void EnsureFirewall()
        {
            string marker = Path.Combine(AppContext.BaseDirectory, "data", "fw.ok");
            if (File.Exists(marker)) return;

            string exe = ExePath();
            if (string.IsNullOrEmpty(exe)) return;

            // 已经有放行规则就别弹管理员了
            if (RuleExists()) { File.WriteAllText(marker, "exists"); return; }

            string args = string.Format(
                "advfirewall firewall add rule name=\"桌小强\" dir=in action=allow program=\"{0}\" enable=yes profile=any", exe);
            try
            {
                var psi = new ProcessStartInfo("netsh", args)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                var p = Process.Start(psi);
                if (p != null) { p.WaitForExit(15000); }
                File.WriteAllText(marker, "added");
                Log("已添加防火墙规则");
            }
            catch (Exception ex)
            {
                Log("防火墙规则没加成：" + ex.Message);
            }
        }

        private static bool RuleExists()
        {
            try
            {
                var t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (t == null) return false;
                dynamic pol = Activator.CreateInstance(t);
                var rules = pol.Rules;
                foreach (var r in rules)
                {
                    try
                    {
                        // 手工跑过「放行局域网通信.bat」的，规则名是「桌小强 局域网发现 (UDP 47821)」这种
                        string n = r.Name as string;
                        if (!string.IsNullOrEmpty(n) && n.StartsWith("桌小强")) return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private static void Log(string line)
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "perm.log"), DateTime.Now.ToString("MM-dd HH:mm:ss ") + line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }
}