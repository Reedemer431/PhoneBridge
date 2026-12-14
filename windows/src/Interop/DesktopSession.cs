using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace PhoneBridge.Interop
{
    internal sealed class DesktopSession : IDisposable
    {
        internal const uint RequiredAbiVersion = 0x00010000;
        private const int InvalidArgument = -1;
        private const int PlatformError = -2;
        private const int InvalidHandle = -4;
        private const int UnsupportedVersion = -7;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly SessionHandle _handle;

        private DesktopSession(SessionHandle handle)
        {
            _handle = handle;
        }

        internal static uint AbiVersion { get { return NativeMethods.pb_abi_version_v1(); } }
        internal static bool SupportsRequiredAbi
        {
            get
            {
                uint version = AbiVersion;
                return (version >> 16) == (RequiredAbiVersion >> 16) && version >= RequiredAbiVersion;
            }
        }

        // The consumer receives owned bytes on the native worker and may post them to Dispatcher.
        internal static int Open(string bindingId, Action<uint, uint, long, byte[]> onEvent, out DesktopSession session)
        {
            return Open(bindingId, onEvent, 0, false, out session);
        }

        internal static int OpenTransfer(string bindingId, Action<uint, uint, long, byte[]> onEvent, uint links, out DesktopSession session)
        {
            if (links == 0) { session = null; return InvalidArgument; }
            try { return Open(bindingId, onEvent, links, false, out session); }
            catch (EntryPointNotFoundException) { session = null; return UnsupportedVersion; }
        }

        internal static int OpenDirect(string bindingId, Action<uint, uint, long, byte[]> onEvent, out DesktopSession session)
        {
            try { return Open(bindingId, onEvent, 3, true, out session); }
            catch (EntryPointNotFoundException) { session = null; return UnsupportedVersion; }
        }

        private static int Open(string bindingId, Action<uint, uint, long, byte[]> onEvent, uint transferLinks, bool direct, out DesktopSession session)
        {
            session = null;
            if (String.IsNullOrEmpty(bindingId) || onEvent == null)
            {
                return InvalidArgument;
            }
            if (!SupportsRequiredAbi)
            {
                return UnsupportedVersion;
            }
            byte[] binding;
            try
            {
                binding = StrictUtf8.GetBytes(bindingId);
            }
            catch (EncoderFallbackException)
            {
                return InvalidArgument;
            }
            IntPtr token;
            var length = (UIntPtr)(uint)binding.Length;
            int status = direct ? NativeMethods.pb_session_create_direct_v1(binding, length, transferLinks, out token) : transferLinks == 0
                ? NativeMethods.pb_session_create_v1(binding, length, out token)
                : NativeMethods.pb_session_create_transfer_v1(binding, length, transferLinks, out token);
            if (status != 0)
            {
                return status;
            }
            var handle = new SessionHandle(token, onEvent);
            status = NativeMethods.pb_session_register_v1(handle, handle.Callback, IntPtr.Zero);
            if (status != 0)
            {
                handle.Dispose();
                return status;
            }
            session = new DesktopSession(handle);
            return 0;
        }

        internal int Authenticated(uint link, long pathId)
        {
            return Invoke(() => NativeMethods.pb_session_authenticated_v1(_handle, link, pathId));
        }

        internal int Disconnect(uint link, long pathId)
        {
            return Invoke(() => NativeMethods.pb_session_disconnect_v1(_handle, link, pathId));
        }

        internal int Receive(uint link, long pathId, byte[] frame)
        {
            if (frame == null)
            {
                return InvalidArgument;
            }
            return Invoke(() => NativeMethods.pb_session_receive_v1(_handle, link, pathId, frame, (UIntPtr)(uint)frame.Length));
        }

        internal int QueueTransferFrame(uint link, long pathId, byte[] frame)
        {
            if (frame == null) return InvalidArgument;
            return Invoke(() => NativeMethods.pb_session_queue_transfer_frame_v1(_handle, link, pathId, frame, (UIntPtr)(uint)frame.Length));
        }

        internal int QueueDirectFrame(long pathId, byte[] frame)
        {
            if (frame == null) return InvalidArgument;
            try { return Invoke(() => NativeMethods.pb_session_queue_direct_frame_v1(_handle, pathId, frame, (UIntPtr)(uint)frame.Length)); }
            catch (EntryPointNotFoundException) { return -12; }
        }

        internal int Unregister()
        {
            return _handle.IsInCallback ? InvalidArgument : Invoke(() => NativeMethods.pb_session_unregister_v1(_handle), false);
        }

        public void Dispose()
        {
            if (_handle.IsInCallback)
            {
                throw new InvalidOperationException("Dispose the session from its control thread.");
            }
            // Keep the SafeHandle pinned on this control thread until callbacks have finished.
            int status = Unregister();
            if (status != 0 && status != InvalidHandle)
            {
                throw new InvalidOperationException("Native session unregister failed (" + status + ").");
            }
            _handle.Dispose();
        }

        private int Invoke(Func<int> call, bool checkCallback = true)
        {
            if (_handle.IsClosed)
            {
                return InvalidHandle;
            }
            if (checkCallback && _handle.CallbackFailed)
            {
                return PlatformError;
            }
            try
            {
                return call();
            }
            catch (ObjectDisposedException)
            {
                return InvalidHandle;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void EventCallback(IntPtr user, uint kind, uint link, long path, IntPtr bytes, UIntPtr length);

        private sealed class SessionHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            [ThreadStatic]
            private static SessionHandle _callbackHandle;
            private readonly Action<uint, uint, long, byte[]> _onEvent;
            private int _callbackFailed;

            internal SessionHandle(IntPtr token, Action<uint, uint, long, byte[]> onEvent) : base(true)
            {
                SetHandle(token);
                _onEvent = onEvent;
                Callback = OnEvent;
            }

            internal EventCallback Callback { get; private set; }
            internal bool IsInCallback { get { return _callbackHandle == this; } }
            internal bool CallbackFailed { get { return Volatile.Read(ref _callbackFailed) != 0; } }

            private void OnEvent(IntPtr user, uint kind, uint link, long path, IntPtr bytes, UIntPtr length)
            {
                if (CallbackFailed)
                {
                    return;
                }
                SessionHandle previous = _callbackHandle;
                _callbackHandle = this;
                byte[] payload = null;
                try
                {
                    payload = new byte[checked((int)length.ToUInt64())];
                    Marshal.Copy(bytes, payload, 0, payload.Length);
                    _onEvent(kind, link, path, payload);
                }
                catch (Exception)
                {
                    if (link == 2 && payload != null) Array.Clear(payload, 0, payload.Length);
                    Interlocked.Exchange(ref _callbackFailed, 1);
                }
                finally
                {
                    _callbackHandle = previous;
                }
            }

            protected override bool ReleaseHandle()
            {
                int status = NativeMethods.pb_session_destroy_v1(handle);
                GC.KeepAlive(Callback);
                return status == 0 || status == InvalidHandle;
            }
        }

        private static class NativeMethods
        {
            private const string Library = "phonebridge_windows.dll";
            private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern uint pb_abi_version_v1();

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_create_v1(byte[] binding, UIntPtr length, out IntPtr handle);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_create_transfer_v1(byte[] binding, UIntPtr length, uint links, out IntPtr handle);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_create_direct_v1(byte[] binding, UIntPtr length, uint links, out IntPtr handle);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_register_v1(SessionHandle handle, EventCallback callback, IntPtr user);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_authenticated_v1(SessionHandle handle, uint link, long path);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_receive_v1(SessionHandle handle, uint link, long path, byte[] frame, UIntPtr length);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_queue_transfer_frame_v1(SessionHandle handle, uint link, long path, byte[] frame, UIntPtr length);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_queue_direct_frame_v1(SessionHandle handle, long path, byte[] frame, UIntPtr length);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_disconnect_v1(SessionHandle handle, uint link, long path);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_unregister_v1(SessionHandle handle);

            [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
            [DefaultDllImportSearchPaths(Search)]
            internal static extern int pb_session_destroy_v1(IntPtr handle);
        }
    }
}
