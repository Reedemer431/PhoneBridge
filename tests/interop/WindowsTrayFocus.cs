using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static partial class WindowsFocusProbe
{
    internal static void InIndependentEditor(string scenario, Action operation)
    {
        InIndependentEditor(scenario, _ => operation(), false);
    }

    internal static void InIndependentEditorWithOtp(uint pid, Action trigger, bool fullScreen)
    {
        InIndependentEditor(fullScreen ? "m1-borderless" : "m1-editor", pointer =>
        {
            trigger();
            var card = Await(() => FindCard(pid), 4800, "live OTP card");
            System.Windows.Point target = card.Copy.GetClickablePoint();
            var point = new Point { X = (int)Math.Round(target.X), Y = (int)Math.Round(target.Y) };
            if (GetAncestor(WindowFromPoint(point), 2) != card.Window)
                throw new InvalidDataException("copy button is not the hit target");
            uint before = GetClipboardSequenceNumber();
            Click(point.X, point.Y);
            var clipboard = Await(() => GetClipboardSequenceNumber() == before ? null : ReadClipboard(true), 1600, "copied OTP");
            if (!clipboard.ExactOtp || clipboard.History != 0 || clipboard.Cloud != 0 || clipboard.Exclude != 0)
                throw new InvalidDataException("leading zero or clipboard exclusions");
            SetCursorPos(pointer.X, pointer.Y);
            Await(() => IsWindow(card.Window) && IsWindowVisible(card.Window) ? null : new object(), 8000, "OTP card dismissal");
            Console.WriteLine("m1LeadingZero=002718 historyFlag=0 cloudFlag=0 monitorExclusionFlag=0");
        }, fullScreen);
    }

    private static void InIndependentEditor(string scenario, Action<Point> operation, bool fullScreen)
    {
        var launch = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WindowsIndependentEditor.exe"),
            fullScreen ? "full" : "normal")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        using (var editor = Process.Start(launch))
        {
            try
            {
                var line = editor.StandardOutput.ReadLineAsync();
                if (!line.Wait(6000) || line.Result == null) throw new TimeoutException("independent editor startup");
                var args = line.Result.Split(' ').Select(Int64.Parse).ToArray();
                var window = new IntPtr(args[0]);
                var field = new IntPtr(args[1]);
                var pointer = new Point { X = (int)args[2], Y = (int)args[3] };
                GetWindowThreadProcessId(field, out uint owner);
                if (owner != editor.Id) throw new InvalidOperationException("wrong independent editor");
                const uint orderOnly = 0x13; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
                if (!SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, orderOnly))
                    throw new InvalidOperationException("could not raise independent editor");
                SetForegroundWindow(window);
                if (GetForegroundWindow() != window)
                {
                    Await(() => GetAncestor(WindowFromPoint(pointer), 2) == window ? editor : null, 3000, "visible independent editor");
                    Click(pointer.X, pointer.Y);
                }
                Await(() => GetForegroundWindow() == window ? editor : null, 6000, "foreground independent editor");
                if (!SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, orderOnly))
                    throw new InvalidOperationException("independent editor window order");
                var trace = new Trace(window);
                var typer = new Thread(trace.Sample) { IsBackground = true };
                typer.Start();
                try { operation(pointer); Pump(900); }
                finally { trace.Stopped = true; typer.Join(); }
                Pump(150);
                var text = new StringBuilder(8192);
                ReadWindowText(field, 0x000D, new IntPtr(text.Capacity), text);
                bool stable = trace.Handles.Count == 1 && trace.Handles.Contains(window);
                bool complete = trace.Typed.Length >= 15 && trace.Typed.ToString() == text.ToString();
                Console.WriteLine("tray={0} independentEditorPid={1} Hwnd=0x{2:X} samples={3} stable={4} typed={5} received={6}",
                    scenario, editor.Id, window.ToInt64(), trace.Samples, stable, trace.Typed.Length, text.Length);
                if (!stable || !complete) throw new InvalidDataException("independent editor lost foreground or input");
            }
            finally
            {
                if (!editor.HasExited) { editor.CloseMainWindow(); if (!editor.WaitForExit(3000)) editor.Kill(); }
            }
        }
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr ReadWindowText(IntPtr window, int message, IntPtr capacity, StringBuilder text);
}
