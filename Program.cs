using System;
using System.Windows.Forms;

namespace DesktopNotes
{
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
            Application.Run(new Form1());
        }
    }
}