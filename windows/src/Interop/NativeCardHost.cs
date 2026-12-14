using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    public sealed class NativeCardHost : INonActivatingCardHost, IClipboardHost
    {
        private const string Library = "phonebridge_windows.dll";
        private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
        private const int MouseActivate = 0x0021;
        private const int DestroyWindow = 0x0082;
        private const int NoActivate = 3;
        private const int ClipboardBusy = -3;
        private readonly HashSet<IntPtr> _cards = new HashSet<IntPtr>();

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(Search)]
        private static extern int pb_card_prepare_v1(IntPtr hwnd);

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(Search)]
        private static extern int pb_card_show_v1(IntPtr hwnd);

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(Search)]
        private static extern int pb_card_move_v1(IntPtr hwnd, int x, int y, int width, int height);

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(Search)]
        private static extern IntPtr pb_card_foreground_v1();

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(Search)]
        private static extern int pb_card_copy_otp_v1(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string digits, UIntPtr length);

        public void AttachNonActivatingBehavior(IntPtr hwnd)
        {
            HwndSource source = HwndSource.FromHwnd(hwnd);
            if (source == null)
            {
                throw new InvalidOperationException("The notification card does not have a WPF HWND source.");
            }
            Check(pb_card_prepare_v1(hwnd));
            if (_cards.Add(hwnd))
            {
                source.AddHook(CardWndProc);
            }
        }

        public void ShowNoActivate(IntPtr hwnd)
        {
            Check(pb_card_show_v1(hwnd));
        }

        public void MoveNoActivate(IntPtr hwnd, int x, int y, int width, int height)
        {
            Check(pb_card_move_v1(hwnd, x, y, width, height));
        }

        public IntPtr GetForegroundWindowHandle()
        {
            return pb_card_foreground_v1();
        }

        public string DescribeHostImplementation()
        {
            return "Rust Windows 原生窗口与剪贴板适配";
        }

        public bool TryCopySensitiveOtp(string otpText, out string errorMessage)
        {
            if (String.IsNullOrEmpty(otpText) || !Application.Current.Dispatcher.CheckAccess())
            {
                errorMessage = "当前无法将验证码写入剪贴板。";
                return false;
            }
            IntPtr owner = FindClipboardOwner();
            int status = pb_card_copy_otp_v1(owner, otpText, (UIntPtr)(uint)otpText.Length);
            errorMessage = status == ClipboardBusy ? "系统剪贴板正被其他应用占用，请重试。" :
                status == 0 ? String.Empty : "验证码写入剪贴板失败。";
            return status == 0;
        }

        private IntPtr FindClipboardOwner()
        {
            foreach (IntPtr card in _cards)
            {
                return card;
            }
            var mainWindow = Application.Current.MainWindow;
            return mainWindow == null ? IntPtr.Zero : new WindowInteropHelper(mainWindow).Handle;
        }

        private IntPtr CardWndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == MouseActivate)
            {
                handled = true;
                return new IntPtr(NoActivate);
            }
            if (message == DestroyWindow)
            {
                _cards.Remove(hwnd);
            }
            return IntPtr.Zero;
        }

        private static void Check(int status)
        {
            if (status != 0)
            {
                throw new InvalidOperationException("Windows notification card setup failed (" + status + ").");
            }
        }
    }
}
