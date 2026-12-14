using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PhoneBridge.Desktop.Services
{
    // Explorer activates this one-shot local server only when the verb is invoked.
    // IShellItemArray is the selection at click time, including mixed files and folders.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None), Guid("22C9CBF5-28F0-4CFA-AB27-3C592A09E724")]
    public sealed class ExplorerCommand : IExecuteCommand, IObjectWithSelection
    {
        internal const string Switch = "--explorer-selection";
        internal static string ClassId => typeof(ExplorerCommand).GUID.ToString("B");
        private static Action<string[]> _complete;
        private IShellItemArray _selection;

        internal static string[] Receive()
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            string[] result = null;
            _complete = args => dispatcher.BeginInvoke(new Action(() => {
                result = args;
                frame.Continue = false;
            }));
            var registration = new RegistrationServices();
            int cookie = registration.RegisterTypeForComClients(typeof(ExplorerCommand),
                RegistrationClassContext.LocalServer, RegistrationConnectionType.SingleUse);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timer.Tick += delegate { frame.Continue = false; };
            try {
                timer.Start();
                Dispatcher.PushFrame(frame);
            } finally {
                timer.Stop();
                registration.UnregisterTypeForComClients(cookie);
                _complete = null;
            }
            return result;
        }

        public void Execute()
        {
            string[] args = null;
            try {
                uint count = _selection?.GetCount() ?? 0;
                if (count == 0 || count > 64) return;
                var selection = new string[count + 1];
                selection[0] = ExplorerSend.Files;
                for (uint i = 0; i < count; i++) {
                    var item = _selection.GetItemAt(i);
                    selection[i + 1] = item.GetDisplayName(0x80058000); // SIGDN_FILESYSPATH
                }
                if (ExplorerSend.Valid(selection)) args = selection;
            } catch (COMException) {
                // Never send a partial selection if a virtual item has no filesystem path.
            } finally {
                _complete?.Invoke(args);
            }
        }

        public void SetSelection(IShellItemArray selection) { _selection = selection; }
        public void GetSelection(ref Guid iid, out IntPtr result) { throw new NotImplementedException(); }
        public void SetKeyState(uint state) { }
        public void SetParameters(string parameters) { }
        public void SetPosition(System.Drawing.Point point) { }
        public void SetShowWindow(int show) { }
        public void SetNoShowUI(bool silent) { }
        public void SetDirectory(string directory) { }
    }

    [ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("7F9185B0-CB92-43C5-80A9-92277A4F7B54")]
    public interface IExecuteCommand
    {
        void SetKeyState(uint state);
        void SetParameters([MarshalAs(UnmanagedType.LPWStr)] string parameters);
        void SetPosition(System.Drawing.Point point);
        void SetShowWindow(int show);
        void SetNoShowUI([MarshalAs(UnmanagedType.Bool)] bool silent);
        void SetDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void Execute();
    }

    [ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1C9CD5BB-98E9-4491-A60F-31AACC72B83C")]
    public interface IObjectWithSelection
    {
        void SetSelection(IShellItemArray selection);
        void GetSelection(ref Guid iid, out IntPtr result);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    public interface IShellItemArray
    {
        void BindToHandler();
        void GetPropertyStore();
        void GetPropertyDescriptionList();
        void GetAttributes();
        uint GetCount();
        IShellItem GetItemAt(uint index);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    public interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint form);
    }
}
