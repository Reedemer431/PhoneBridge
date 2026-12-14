using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PhoneBridge.Desktop.Services
{
    internal static class ExplorerSend
    {
        internal const string Files = "--send-files";
        internal const string Clipboard = "--send-clipboard";
        private const string ClipboardVerb = @"Software\Classes\Directory\Background\shell\PhoneBridge.SendClipboard";
        private const string LegacyFileVerb = @"Software\Classes\*\shell\PhoneBridge.SendFiles";
        private const string FileVerb = @"Software\Classes\AllFilesystemObjects\shell\PhoneBridge.SendFiles";
        private static string Server => @"Software\Classes\CLSID\" + ExplorerCommand.ClassId;
        private const string FileLabel = "PhoneBridge - 发送到手机";
        private static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo),
            "PhoneBridge - 发送文件到手机.lnk");
        private static string Exe => typeof(ExplorerSend).Assembly.Location;
        private static string ClipboardCommand => "\"" + Exe + "\" " + Clipboard;
        private static string ServerCommand => "\"" + Exe + "\" " + ExplorerCommand.Switch;

        private static bool MatchesCommand(string verb, string expected)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(verb + @"\command"))
                return String.Equals(key?.GetValue(null) as string, expected, StringComparison.OrdinalIgnoreCase);
        }

        private static bool SendToShortcut(bool create)
        {
            if (!create && !File.Exists(Shortcut)) return false;
            var link = (IShellLinkW)new ShellLink();
            try {
                var file = (IPersistFile)link;
                if (create) {
                    link.SetPath(Exe);
                    link.SetArguments(Files);
                    link.SetWorkingDirectory(Path.GetDirectoryName(Exe));
                    link.SetIconLocation(Exe, 0);
                    file.Save(Shortcut, true);
                    return true;
                }
                file.Load(Shortcut, 0);
                var target = new StringBuilder(32768);
                var args = new StringBuilder(256);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                link.GetArguments(args, args.Capacity);
                return String.Equals(target.ToString(), Exe, StringComparison.OrdinalIgnoreCase)
                    && args.ToString() == Files;
            } finally { Marshal.FinalReleaseComObject(link); }
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr data, uint flags);
            void GetIDList(out IntPtr id);
            void SetIDList(IntPtr id);
            void GetDescription(IntPtr text, int count);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetWorkingDirectory(IntPtr text, int count);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int count);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int show);
            void SetShowCmd(int show);
            void GetIconLocation(IntPtr text, int count, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr window, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }

        private static void RegisterFileVerb()
        {
            using (var server = Registry.CurrentUser.CreateSubKey(Server + @"\LocalServer32"))
                server.SetValue(null, ServerCommand);
            using (var key = Registry.CurrentUser.CreateSubKey(FileVerb)) {
                key.SetValue(null, FileLabel);
                key.SetValue("Icon", "\"" + Exe + "\",0");
                key.SetValue("MUIVerb", FileLabel);
                key.SetValue("Position", "Top");
                key.SetValue("NeverDefault", "");
                key.SetValue("MultiSelectModel", "Player");
                using (var command = key.CreateSubKey("command"))
                    command.SetValue("DelegateExecute", ExplorerCommand.ClassId);
            }
            Registry.CurrentUser.DeleteSubKeyTree(LegacyFileVerb, false);
        }

        private static bool FileVerbCurrent()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(FileVerb))
            using (var command = key?.OpenSubKey("command"))
            using (var server = Registry.CurrentUser.OpenSubKey(Server + @"\LocalServer32"))
                return key != null && key.GetValue("MUIVerb") as string == FileLabel
                    && key.GetValue("Position") as string == "Top"
                    && key.GetValue("NeverDefault") != null
                    && key.GetValue("MultiSelectModel") as string == "Player"
                    && command?.GetValue("DelegateExecute") as string == ExplorerCommand.ClassId
                    && String.Equals(server?.GetValue(null) as string, ServerCommand, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasLegacyEntries() =>
            MatchesCommand(ClipboardVerb, ClipboardCommand) && SendToShortcut(false);

        internal static bool Installed() => HasLegacyEntries() && FileVerbCurrent();

        internal static void UpgradeIfEnabled()
        {
            // Only migrate an opt-in belonging to this portable copy, including tray launches.
            if (!FileVerbCurrent() && HasLegacyEntries()) {
                RegisterFileVerb();
                NotifyExplorer();
            }
        }

        internal static void Configure(bool enable)
        {
            if (enable)
            {
                try {
                    SendToShortcut(true);
                    using (var key = Registry.CurrentUser.CreateSubKey(ClipboardVerb)) {
                        key.SetValue(null, "发送剪贴板到手机（PhoneBridge）");
                        key.SetValue("Icon", "\"" + Exe + "\",0");
                        using (var command = key.CreateSubKey("command")) command.SetValue(null, ClipboardCommand);
                    }
                    RegisterFileVerb();
                    if (!Installed()) throw new IOException("无法验证资源管理器菜单。");
                } catch { Configure(false); throw; }
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(FileVerb, false);
                Registry.CurrentUser.DeleteSubKeyTree(LegacyFileVerb, false);
                Registry.CurrentUser.DeleteSubKeyTree(Server, false);
                Registry.CurrentUser.DeleteSubKeyTree(ClipboardVerb, false);
                File.Delete(Shortcut);
            }
            NotifyExplorer();
        }

        private static void NotifyExplorer() =>
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        internal static bool IsSend(string[] args) =>
            args.Length > 0 && (args[0] == Files || args[0] == Clipboard);

        internal static bool Valid(string[] args) =>
            IsSend(args) && (args[0] == Clipboard ? args.Length == 1 :
                args.Length >= 2 && args.Length <= 65 && args.Skip(1).All(p =>
                    !String.IsNullOrWhiteSpace(p) && p.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
                    (p.StartsWith(@"\\", StringComparison.Ordinal) ||
                     (p.Length > 2 && Char.IsLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/')))) &&
                args.Sum(p => p.Length + 1L) <= 32769);

        // A message-only window receives requests in the resident user's desktop session.
        // WM_COPYDATA copies this bounded payload before the short-lived launcher exits.
        private const string WindowName = "PhoneBridge.ExplorerSend.v1";
        private static readonly IntPtr MessageOnly = new IntPtr(-3);
        private const int CopyData = 0x004a;
        private const int Protocol = 0x50425331;

        internal static HwndSource Listen(Action<string[]> dispatch)
        {
            var source = new HwndSource(new HwndSourceParameters(WindowName) { ParentWindow = MessageOnly, WindowStyle = 0 });
            source.AddHook(delegate(IntPtr hwnd, int msg, IntPtr sender, IntPtr data, ref bool handled) {
                if (msg != CopyData || data == IntPtr.Zero) return IntPtr.Zero;
                handled = true;
                var packet = (Packet)Marshal.PtrToStructure(data, typeof(Packet));
                if (packet.Tag != new IntPtr(Protocol) || packet.Size < 2 || packet.Size > 65536 ||
                    packet.Size % 2 != 0 || packet.Data == IntPtr.Zero) return IntPtr.Zero;
                var args = Marshal.PtrToStringUni(packet.Data, packet.Size / 2).Split('\0');
                if (!Valid(args)) return IntPtr.Zero;
                source.Dispatcher.BeginInvoke(new Action(() => dispatch(args)));
                return new IntPtr(1);
            });
            return source;
        }

        internal static bool Forward(string[] args)
        {
            if (!Valid(args)) return false;
            var timer = Stopwatch.StartNew();
            IntPtr target;
            while ((target = FindWindowEx(MessageOnly, IntPtr.Zero, null, WindowName)) == IntPtr.Zero) {
                if (timer.ElapsedMilliseconds >= 5000) return false;
                Thread.Sleep(50);
            }
            string payload = String.Join("\0", args);
            var bytes = Marshal.StringToHGlobalUni(payload);
            try {
                var packet = new Packet { Tag = new IntPtr(Protocol), Size = payload.Length * 2, Data = bytes };
                IntPtr result;
                return SendMessageTimeout(target, CopyData, IntPtr.Zero, ref packet, 2, 5000, out result) != IntPtr.Zero
                    && result == new IntPtr(1);
            } finally { Marshal.FreeHGlobal(bytes); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Packet { internal IntPtr Tag; internal int Size; internal IntPtr Data; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr sender, ref Packet data,
            int flags, int timeout, out IntPtr result);
    }
}
