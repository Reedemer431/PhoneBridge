using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace PhoneBridge.Desktop.Services
{
    internal sealed class ClipboardHotKey : IDisposable
    {
        private const int HotKeyMessage = 0x0312;
        private const uint NoRepeat = 0x4000;
        private readonly string _path;
        private readonly HwndSource _window;
        private readonly Action _send;
        private int _activeId;
        internal int KeyCode { get; private set; }
        internal ModifierKeys Modifiers { get; private set; }
        internal string Status { get; private set; } = "尚未启用。";

        internal ClipboardHotKey(Action send, string path)
        {
            _path = path;
            _send = send;
            _window = new HwndSource(new HwndSourceParameters("PhoneBridge.ClipboardHotKey") {
                ParentWindow = new IntPtr(-3), WindowStyle = 0
            });
            _window.AddHook(OnMessage);
            try {
                int value;
                if (!int.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
                    !Valid((ModifierKeys)(value >> 8), value & 255)) {
                    Status = "已保存的快捷键无效，请重新设置。";
                    return;
                }
                KeyCode = value & 255;
                Modifiers = (ModifierKeys)(value >> 8);
                Apply(Modifiers, KeyCode, false);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { Status = "无法读取快捷键设置。"; }
            catch (UnauthorizedAccessException) { Status = "无法读取快捷键设置。"; }
        }

        internal static bool Valid(ModifierKeys mods, int key)
        {
            const ModifierKeys supported = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
            bool function = key >= 0x70 && key <= 0x87 && key != 0x7b; // F12 is reserved for the debugger.
            bool letterOrDigit = (key >= 'A' && key <= 'Z') || (key >= '0' && key <= '9');
            return (mods & ~supported) == 0 && (function || (letterOrDigit && mods != ModifierKeys.None));
        }

        internal static string KeyName(int key) =>
            key >= 0x70 ? "F" + (key - 0x6f).ToString(CultureInfo.InvariantCulture) : ((char)key).ToString();

        internal void Apply(ModifierKeys mods, int key, bool save = true)
        {
            if (key != 0 && !Valid(mods, key)) {
                Status = "字母和数字需要搭配 Ctrl、Alt 或 Shift；功能键也可单独使用。";
                return;
            }
            bool unchanged = key != 0 && _activeId != 0 && KeyCode == key && Modifiers == mods;
            int next = key == 0 ? 0 : _activeId == 1 ? 2 : 1;
            if (unchanged) next = _activeId;
            if (next != 0 && !unchanged && !RegisterHotKey(_window.Handle, next, (uint)mods | NoRepeat, (uint)key)) {
                int error = Marshal.GetLastWin32Error();
                Status = error == 1409 ? "这组快捷键已被占用，请换一组。" : "无法注册快捷键：" + new Win32Exception(error).Message;
                return;
            }
            // Keep the existing registration until the replacement has been registered and saved.
            try {
                if (save) Save(mods, key);
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                if (next != 0 && !unchanged) UnregisterHotKey(_window.Handle, next);
                Status = "无法保存快捷键设置。";
                return;
            }
            if (_activeId != 0 && !unchanged) UnregisterHotKey(_window.Handle, _activeId);
            _activeId = next;
            Modifiers = mods;
            KeyCode = key;
            Status = next == 0 ? "已停用。" : "已启用 " +
                (mods.HasFlag(ModifierKeys.Control) ? "Ctrl + " : "") +
                (mods.HasFlag(ModifierKeys.Alt) ? "Alt + " : "") +
                (mods.HasFlag(ModifierKeys.Shift) ? "Shift + " : "") + KeyName(key) + "。";
        }

        private void Save(ModifierKeys mods, int key)
        {
            if (key == 0) {
                if (Directory.Exists(Path.GetDirectoryName(_path))) File.Delete(_path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, (((int)mods << 8) | key).ToString(CultureInfo.InvariantCulture));
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr id, IntPtr keys, ref bool handled)
        {
            if (message == HotKeyMessage && _activeId != 0 && id == new IntPtr(_activeId) &&
                (keys.ToInt64() & ~(long)NoRepeat) == ((KeyCode << 16) | (int)Modifiers)) {
                handled = true;
                _send();
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_activeId != 0) UnregisterHotKey(_window.Handle, _activeId);
            _activeId = 0;
            _window.Dispose();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    }
}
