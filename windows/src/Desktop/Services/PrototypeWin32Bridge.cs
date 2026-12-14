using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// M0-G standalone prototype fallback for INonActivatingCardHost and IClipboardHost.
    /// In production / M0-S integration, Sol's windows/src/Interop/ injects the Rust-backed
    /// implementation via the same interfaces.
    /// </summary>
    public sealed class PrototypeWin32Bridge : INonActivatingCardHost, IClipboardHost
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        private const int SW_SHOWNOACTIVATE = 4;

        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        public void AttachNonActivatingBehavior(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            long exStyle = GetWindowExStyle(hwnd);
            exStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            SetWindowExStyle(hwnd, exStyle);

            HwndSource source = HwndSource.FromHwnd(hwnd);
            if (source != null)
            {
                source.AddHook(WndProcHook);
            }
        }

        public void ShowNoActivate(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }

        public void MoveNoActivate(IntPtr hwnd, int x, int y, int width, int height)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        public IntPtr GetForegroundWindowHandle()
        {
            return GetForegroundWindow();
        }

        public string DescribeHostImplementation()
        {
            return "M0-G 原型 Win32 宿主回退（待 M0-S Rust Interop 注入接管）";
        }

        /// <summary>
        /// Writes OTP text on STA thread with Windows Clipboard History & Cloud Sync
        /// exclusion flags in a single clipboard transaction (§5.2).
        /// </summary>
        public bool TryCopySensitiveOtp(string otpText, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrEmpty(otpText))
            {
                errorMessage = "验证码为空，未写入剪贴板。";
                return false;
            }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    DataObject dataObj = new DataObject();
                    dataObj.SetData(DataFormats.UnicodeText, otpText, true);

                    // Standard Windows clipboard privacy exclusion formats (§5.2)
                    byte[] zeroDword = new byte[] { 0, 0, 0, 0 };
                    dataObj.SetData("CanIncludeInClipboardHistory", new MemoryStream(zeroDword));
                    dataObj.SetData("CanUploadClipboardDataToCloud", new MemoryStream(zeroDword));
                    dataObj.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(zeroDword));

                    Clipboard.SetDataObject(dataObj, true);
                    return true;
                }
                catch (COMException)
                {
                    Thread.Sleep(25);
                }
                catch (Exception ex)
                {
                    errorMessage = string.Format("剪贴板写入失败：{0}", ex.Message);
                    return false;
                }
            }

            errorMessage = "系统剪贴板正被其他应用占用，请重试。";
            return false;
        }

        private static IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            return IntPtr.Zero;
        }

        private static long GetWindowExStyle(IntPtr hwnd)
        {
            if (IntPtr.Size == 8)
            {
                return GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
            }
            return GetWindowLong32(hwnd, GWL_EXSTYLE);
        }

        private static void SetWindowExStyle(IntPtr hwnd, long exStyle)
        {
            if (IntPtr.Size == 8)
            {
                SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            }
            else
            {
                SetWindowLong32(hwnd, GWL_EXSTYLE, (int)exStyle);
            }
        }
    }
}
