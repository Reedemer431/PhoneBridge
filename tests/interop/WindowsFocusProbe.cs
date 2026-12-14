using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

internal static partial class WindowsFocusProbe
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 1) throw new ArgumentException("Supply the installed PhoneBridge AUMID.");
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            var activation = (IApplicationActivationManager)new ApplicationActivationManager();
            uint pid;
            activation.ActivateApplication(args[0], null, 0, out pid);
            using (var app = Process.GetProcessById((int)pid))
            {
                int length = 0;
                if (GetPackageFullName(app.Handle, ref length, null) != 122)
                    throw new InvalidOperationException("Activated process has no package identity.");
                var package = new StringBuilder(length);
                if (GetPackageFullName(app.Handle, ref length, package) != 0)
                    throw new InvalidOperationException("Could not read package identity.");
                Console.WriteLine("package={0}", package);
                AutomationElement delayed = OpenLabAndFindDelayedButton(pid);
                app.Refresh();
                bool nativeLoaded = false;
                foreach (ProcessModule module in app.Modules)
                {
                    if (String.Equals(module.ModuleName, "phonebridge_windows.dll", StringComparison.OrdinalIgnoreCase)
                        && module.FileName.IndexOf(package.ToString(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        nativeLoaded = true;
                        break;
                    }
                }
                Console.WriteLine("installedNativeDllLoaded={0}", nativeLoaded);
                if (!nativeLoaded) throw new InvalidOperationException("Installed process did not load its packaged Rust DLL.");
                Action trigger = () => ((InvokePattern)delayed.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                bool editor = RunScenario(pid, trigger, false);
                bool fullScreen = RunScenario(pid, trigger, true);
                return editor && fullScreen ? 0 : 1;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }

    internal static bool RunScenario(uint pid, Action trigger, bool fullScreen, bool live = false)
    {
        using (var form = new Form())
        using (var field = new TextBox { Multiline = true, Dock = DockStyle.Fill, MaxLength = 0 })
        {
            form.Text = "PhoneBridge AC-3 " + (fullScreen ? "Borderless" : "Editor");
            form.StartPosition = FormStartPosition.Manual;
            form.FormBorderStyle = fullScreen ? FormBorderStyle.None : FormBorderStyle.Sizable;
            var screen = Screen.PrimaryScreen.Bounds;
            form.Bounds = fullScreen ? screen : new System.Drawing.Rectangle(screen.Left + 30, screen.Top + 30, 500, 300);
            form.Controls.Add(field);
            form.Show();
            form.Activate();
            SetForegroundWindow(form.Handle);
            field.Focus();
            IntPtr expected = form.Handle;
            Await(() => GetForegroundWindow() == expected && field.Focused ? form : null, 3000, "foreground test editor");

            var trace = new Trace(expected);
            var worker = new Thread(trace.Sample) { IsBackground = true };
            worker.Start();
            IntPtr before = GetForegroundWindow();
            IntPtr appeared = IntPtr.Zero;
            IntPtr clicked = IntPtr.Zero;
            IntPtr disappeared = IntPtr.Zero;
            ClipboardResult clipboard = null;
            string failure = null;
            try
            {
                trigger();
                Card card = Await(() => FindCard(pid), 4800, "installed notification card");
                appeared = GetForegroundWindow();
                Pump(260);
                System.Windows.Point point = card.Copy.GetClickablePoint();
                var click = new Point { X = (int)Math.Round(point.X), Y = (int)Math.Round(point.Y) };
                if (GetAncestor(WindowFromPoint(click), 2) != card.Window)
                    throw new InvalidOperationException("Copy button is not the topmost hit target.");
                clicked = GetForegroundWindow();
                uint foregroundOwner;
                GetWindowThreadProcessId(clicked, out foregroundOwner);
                if (clicked != expected && foregroundOwner != pid)
                    throw new InvalidOperationException("Foreground changed to an unrelated window before copy.");
                uint prior = GetClipboardSequenceNumber();
                Click(click.X, click.Y);
                clicked = GetForegroundWindow();
                clipboard = Await(() => GetClipboardSequenceNumber() == prior ? null : ReadClipboard(live), 1200, "clipboard update");
                // The card pauses its dismissal timer while hovered.
                var editorPoint = field.PointToScreen(new System.Drawing.Point(12, 12));
                if (!SetCursorPos(editorPoint.X, editorPoint.Y))
                    throw new InvalidOperationException("Could not move the cursor back to the editor after copying.");
                Await(() => IsWindow(card.Window) && IsWindowVisible(card.Window) ? null : form, 8000, "card dismissal");
                disappeared = GetForegroundWindow();
            }
            catch (Exception error)
            {
                failure = error.GetType().Name + ": " + error.Message;
            }
            finally
            {
                trace.Stopped = true;
                worker.Join();
                Pump(150);
            }

            bool inputMatches = trace.Typed.Length >= 20 && field.Text == trace.Typed.ToString();
            bool foregroundStable = trace.Handles.Count == 1 && trace.Handles.Contains(expected)
                && before == expected && appeared == expected && clicked == expected && disappeared == expected;
            Console.WriteLine("scenario={0} hwnd=0x{1:X} before=0x{2:X} appear=0x{3:X} click=0x{4:X} disappear=0x{5:X} samples={6} unique={7} foregroundStable={8} typed={9} received={10} inputContinuous={11} leadingZero={12} historyFlag={13} cloudFlag={14}",
                fullScreen ? "borderless-fullscreen" : "editor", expected.ToInt64(), before.ToInt64(), appeared.ToInt64(),
                clicked.ToInt64(), disappeared.ToInt64(), trace.Samples, trace.Handles.Count, foregroundStable,
                trace.Typed.Length, field.Text.Length, inputMatches, clipboard != null && clipboard.ExactOtp,
                clipboard == null ? -1 : clipboard.History, clipboard == null ? -1 : clipboard.Cloud);
            if (failure != null || !foregroundStable)
                Console.WriteLine("detail={0} transitions={1}", failure ?? "unexpected foreground", String.Join(",", trace.Transitions));
            if (live) Console.WriteLine("ExcludeClipboardContentFromMonitorProcessing={0} CanUploadToCloudClipboard={1}",
                clipboard == null ? -1 : clipboard.Exclude, clipboard == null ? -1 : clipboard.Cloud);
            return failure == null && inputMatches && foregroundStable && clipboard != null && clipboard.ExactOtp
                && clipboard.History == 0 && clipboard.Cloud == 0 && (!live || clipboard.Exclude == 0);
        }
    }

    private static AutomationElement OpenLabAndFindDelayedButton(uint pid)
    {
        var labToggle = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(
                new PropertyCondition(AutomationElement.NameProperty, "实验室"),
                new PropertyCondition(AutomationElement.HelpTextProperty, "开发者实验室 (Ctrl+Shift+D)")));
        AutomationElement toggle = null;
        var root = Await(() =>
        {
            foreach (IntPtr hwnd in VisibleWindows(pid))
            {
                var window = AutomationElement.FromHandle(hwnd);
                toggle = window.FindFirst(TreeScope.Descendants, labToggle);
                if (toggle != null && !toggle.Current.IsOffscreen) return window;
            }
            return null;
        }, 12000, "installed WPF lab drawer toggle");

        var drawerTitle = new PropertyCondition(AutomationElement.NameProperty, "开发者实验室");
        var title = root.FindFirst(TreeScope.Descendants, drawerTitle);
        if (title == null || title.Current.IsOffscreen)
            ((InvokePattern)toggle.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

        var delayedButton = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "2 秒后弹出 002718"));
        return Await(() =>
        {
            var heading = root.FindFirst(TreeScope.Descendants, drawerTitle);
            if (heading == null || heading.Current.IsOffscreen) return null;
            // InvokePattern can reach the command even when the drawer scrolls it out of view.
            return root.FindFirst(TreeScope.Descendants, delayedButton);
        }, 5000, "delayed OTP command inside the lab drawer");
    }

    private static Card FindCard(uint pid)
    {
        foreach (IntPtr hwnd in VisibleWindows(pid))
        {
            var root = AutomationElement.FromHandle(hwnd);
            var copy = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "CopyOtpButton"));
            if (copy != null && !copy.Current.IsOffscreen) return new Card { Window = hwnd, Copy = copy };
        }
        return null;
    }

    private static List<IntPtr> VisibleWindows(uint pid)
    {
        var windows = new List<IntPtr>();
        EnumWindows((hwnd, unused) => {
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (owner == pid && IsWindowVisible(hwnd)) windows.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static ClipboardResult ReadClipboard(bool live)
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var result = new ClipboardResult();
            IntPtr text = GetClipboardData(13);
            if (text != IntPtr.Zero && GlobalSize(text).ToUInt64() >= 14)
            {
                IntPtr data = GlobalLock(text);
                if (data != IntPtr.Zero)
                {
                    try { result.ExactOtp = Marshal.PtrToStringUni(data, 6) == "002718" && Marshal.ReadInt16(data, 12) == 0; }
                    finally { GlobalUnlock(text); }
                }
            }
            result.History = ReadDword("CanIncludeInClipboardHistory");
            result.Cloud = ReadDword(live ? "CanUploadToCloudClipboard" : "CanUploadClipboardDataToCloud");
            result.Exclude = ReadDword("ExcludeClipboardContentFromMonitorProcessing");
            return result;
        }
        finally { CloseClipboard(); }
    }

    private static int ReadDword(string name)
    {
        IntPtr handle = GetClipboardData(RegisterClipboardFormat(name));
        if (handle == IntPtr.Zero || GlobalSize(handle).ToUInt64() < 4) return -1;
        IntPtr data = GlobalLock(handle);
        if (data == IntPtr.Zero) return -1;
        try { return Marshal.ReadInt32(data); }
        finally { GlobalUnlock(handle); }
    }

    private static T Await<T>(Func<T> operation, int milliseconds, string description) where T : class
    {
        var timer = Stopwatch.StartNew();
        do
        {
            T result = null;
            try { result = operation(); }
            catch (ElementNotAvailableException) { }
            if (result != null) return result;
            Pump(20);
        } while (timer.ElapsedMilliseconds < milliseconds);
        throw new TimeoutException(description);
    }

    private static void Pump(int milliseconds)
    {
        var timer = Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(5); } while (timer.ElapsedMilliseconds < milliseconds);
    }

    private static void Click(int x, int y)
    {
        if (!SetCursorPos(x, y)) throw new InvalidOperationException("Could not position test cursor.");
        var actions = new[] { Input.Mouse(2), Input.Mouse(4) };
        if (SendInput(2, actions, Marshal.SizeOf(typeof(Input))) != 2)
            throw new InvalidOperationException("Could not send real test mouse click.");
    }

    private sealed class Trace
    {
        private readonly IntPtr _editor;
        internal readonly HashSet<IntPtr> Handles = new HashSet<IntPtr>();
        internal readonly StringBuilder Typed = new StringBuilder();
        internal readonly List<string> Transitions = new List<string>();
        internal volatile bool Stopped;
        internal int Samples;

        internal Trace(IntPtr editor) { _editor = editor; }

        internal void Sample()
        {
            var elapsed = Stopwatch.StartNew();
            long next = 0;
            IntPtr previous = new IntPtr(-1);
            while (!Stopped)
            {
                IntPtr foreground = GetForegroundWindow();
                Handles.Add(foreground);
                if (foreground != previous)
                {
                    uint owner;
                    GetWindowThreadProcessId(foreground, out owner);
                    Transitions.Add(String.Format("{0}ms:0x{1:X}:pid{2}", elapsed.ElapsedMilliseconds, foreground.ToInt64(), owner));
                    previous = foreground;
                }
                Samples++;
                if (foreground == _editor && elapsed.ElapsedMilliseconds >= next)
                {
                    char value = (char)('a' + Typed.Length % 26);
                    var pair = new[] { Input.Key(value, 4), Input.Key(value, 6) };
                    if (GetForegroundWindow() == _editor && SendInput(2, pair, Marshal.SizeOf(typeof(Input))) == 2) Typed.Append(value);
                    next = elapsed.ElapsedMilliseconds + 35;
                }
                Thread.Sleep(6);
            }
        }
    }

    private sealed class Card { internal IntPtr Window; internal AutomationElement Copy; }
    private sealed class ClipboardResult { internal bool ExactOtp; internal int History; internal int Cloud; internal int Exclude; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal InputData Data;
        internal static Input Mouse(uint flags) { return new Input { Data = new InputData { Mouse = new MouseInput { Flags = flags } } }; }
        internal static Input Key(char value, uint flags) { return new Input { Type = 1, Data = new InputData { Key = new KeyInput { Scan = value, Flags = flags } } }; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { internal int X, Y; internal uint MouseData, Flags, Time; internal UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { internal ushort Key, Scan; internal uint Flags, Time; internal UIntPtr Extra; }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    private interface IApplicationActivationManager
    {
        void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
    }

    private delegate bool WindowEnumerator(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetPackageFullName(IntPtr process, ref int length, StringBuilder name);
}
