using System.Runtime.InteropServices;
using System.Text;

namespace OpticalBench.Updater;

/// <summary>
/// 失败提示窗口：直接调用系统 user32!MessageBoxW，不引入 WinForms/WPF/WinUI 等任何 UI 框架，
/// 不给自包含单文件更新器增加程序集或体积，成功路径也完全不触碰它。
/// 更新器由 App 以隐藏窗口方式启动，所以另起一个后台线程找到本进程的 #32770 对话框并强制显示/置前，
/// 避免继承的 SW_HIDE 让提示框“弹了但看不见”。
/// </summary>
internal static class PromptWindow
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopmost = 0x00040000;
    private const int SwShow = 5;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>弹出模态提示（用户关闭后返回）。返回 false 表示窗口未能显示，<paramref name="error"/> 给出原因。</summary>
    public static bool Show(string caption, string text, out string error)
    {
        error = string.Empty;
        try
        {
            var helper = new Thread(() =>
            {
                try
                {
                    uint me = (uint)Environment.ProcessId;
                    for (int i = 0; i < 250; i++)
                    {
                        IntPtr dlg = FindDialog(me);
                        if (dlg != IntPtr.Zero)
                        {
                            // 继承的启动信息可能是 SW_HIDE：显式显示并置前（提示必须“可见”）。
                            ShowWindow(dlg, SwShow);
                            SetForegroundWindow(dlg);
                            return;
                        }
                        Thread.Sleep(20);
                    }
                }
                catch
                {
                    // 只是尽力保证可见；失败不影响 MessageBox 本身
                }
            })
            {
                IsBackground = true,
                Name = "UpdatePromptShow",
            };
            helper.Start();

            int r = MessageBoxW(IntPtr.Zero, text, caption, MbOk | MbIconWarning | MbSetForeground | MbTopmost);
            if (r == 0)
            {
                int err = Marshal.GetLastWin32Error();
                error = "MessageBoxW 返回 0（Win32 错误 " + err + "）";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>找本进程的对话框窗口（MessageBox 的窗口类固定为 #32770）。</summary>
    private static IntPtr FindDialog(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            GetWindowThreadProcessId(h, out uint wpid);
            if (wpid != pid) return true;
            var cls = new StringBuilder(64);
            int n = GetClassNameW(h, cls, cls.Capacity);
            if (n > 0 && cls.ToString() == "#32770")
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
