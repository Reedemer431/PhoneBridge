using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace PhoneBridge.Interop
{
    internal sealed class AudioSessionAttribution
    {
        internal const string FileName = "audio-session-attribution-v1.txt";
        internal string OutputId { get; }
        internal string InstanceId { get; }
        internal uint ProcessId { get; }
        internal long ProcessStartTicks { get; }

        private AudioSessionAttribution(string outputId, string instanceId, uint processId, long processStartTicks)
        { OutputId = outputId; InstanceId = instanceId; ProcessId = processId; ProcessStartTicks = processStartTicks; }

        internal static AudioSessionAttribution Load(string path, string binding, string address, string endpoint)
        {
            try
            {
                // Qualification identifies one live session after source isolation on this host. WinRT does not expose a WASAPI session ID.
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > 16384) return null;
                var rows = File.ReadAllLines(path);
                if (rows.Length != 8 || rows[0] != "1" || rows[1] != binding || rows[2] != address || rows[3] != endpoint ||
                    String.IsNullOrEmpty(rows[4]) || String.IsNullOrEmpty(rows[5]) ||
                    !UInt32.TryParse(rows[6], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0 ||
                    !Int64.TryParse(rows[7], NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start <= 0) return null;
                return new AudioSessionAttribution(rows[4], rows[5], pid, start);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
        }
    }

    internal interface IDesktopAudioOutput : IDisposable
    {
        string Id { get; }
        bool IsCurrent { get; }
        IEnumerable<IDesktopAudioSessionVolume> Sessions();
    }

    internal interface IDesktopAudioSessionVolume : IDisposable
    {
        string InstanceId { get; }
        uint ProcessId { get; }
        long ProcessStartTicks { get; }
        bool CanControl { get; }
        float Volume { get; set; }
        bool Muted { get; set; }
    }

    internal sealed class DesktopAudioMixer
    {
        private readonly Func<IDesktopAudioOutput> _currentOutput;

        internal DesktopAudioMixer(Func<IDesktopAudioOutput> currentOutput = null)
        { _currentOutput = currentOutput ?? CoreAudioOutput.Open; }

        internal bool Use(AudioSessionAttribution attribution, Action<IDesktopAudioSessionVolume> use)
        {
            if (attribution == null) return false;
            try
            {
                using (var output = _currentOutput())
                {
                    if (output == null || output.Id != attribution.OutputId) return false;
                    IDesktopAudioSessionVolume selected = null;
                    try
                    {
                        foreach (var session in output.Sessions())
                        {
                            bool keep = false;
                            try
                            {
                                if (session.InstanceId != attribution.InstanceId) continue;
                                if (selected != null || session.ProcessId != attribution.ProcessId ||
                                    session.ProcessStartTicks != attribution.ProcessStartTicks || !session.CanControl) return false;
                                selected = session;
                                keep = true;
                            }
                            finally { if (!keep) session.Dispose(); }
                        }
                        if (selected == null || !output.IsCurrent || !selected.CanControl) return false;
                        use(selected);
                        return true;
                    }
                    finally { selected?.Dispose(); }
                }
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error) || error is InvalidCastException ||
                error is System.ComponentModel.Win32Exception) { return false; }
        }
    }

    internal sealed class CoreAudioOutput : IDesktopAudioOutput
    {
        private readonly IMMDeviceEnumerator _devices;
        private readonly IMMDevice _endpoint;
        public string Id { get; }

        private CoreAudioOutput(IMMDeviceEnumerator devices, IMMDevice endpoint, string id)
        { _devices = devices; _endpoint = endpoint; Id = id; }

        internal static IDesktopAudioOutput Open()
        {
            var devices = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true));
            IMMDevice endpoint = null;
            try
            {
                devices.GetDefaultAudioEndpoint(0, 1, out endpoint); // eRender, eMultimedia
                endpoint.GetId(out var id);
                return new CoreAudioOutput(devices, endpoint, id);
            }
            catch
            {
                Release(endpoint);
                Release(devices);
                throw;
            }
        }

        public bool IsCurrent
        {
            get
            {
                _devices.GetDefaultAudioEndpoint(0, 1, out var endpoint);
                try { endpoint.GetId(out var scope); return scope == Id; }
                finally { Release(endpoint); }
            }
        }

        public IEnumerable<IDesktopAudioSessionVolume> Sessions()
        {
            var iid = typeof(IAudioSessionManager2).GUID;
            _endpoint.Activate(ref iid, 1, IntPtr.Zero, out var manager);
            try
            {
                ((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions);
                try
                {
                    sessions.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        sessions.GetSession(i, out var control);
                        if (control is IAudioSessionControl2 session && control is ISimpleAudioVolume volume)
                            yield return new Session(session, volume);
                        else Release(control);
                    }
                }
                finally { Release(sessions); }
            }
            finally { Release(manager); }
        }

        public void Dispose()
        {
            Release(_endpoint);
            Release(_devices);
        }

        private static void Release(object instance)
        { if (instance != null) Marshal.ReleaseComObject(instance); }

        internal static bool IsActive(IDesktopAudioSessionVolume session) =>
            session is Session selected && selected.IsActive;

        private sealed class Session : IDesktopAudioSessionVolume
        {
            private readonly IAudioSessionControl2 _session;
            private readonly ISimpleAudioVolume _volume;

            internal Session(IAudioSessionControl2 session, ISimpleAudioVolume volume)
            { _session = session; _volume = volume; }

            public string InstanceId { get { _session.GetSessionInstanceIdentifier(out var id); return id; } }
            internal bool IsActive { get { _session.GetState(out var state); return state == 1; } }
            public uint ProcessId => _session.GetProcessId(out var pid) == 0 ? pid : 0;
            public long ProcessStartTicks
            {
                get
                {
                    var pid = ProcessId;
                    if (pid == 0 || pid > Int32.MaxValue) return 0;
                    using (var process = Process.GetProcessById((int)pid)) return process.StartTime.ToUniversalTime().Ticks;
                }
            }
            public bool CanControl
            {
                get
                {
                    _session.GetState(out var state);
                    return (state == 0 || state == 1) && _session.IsSystemSoundsSession() == 1; // S_FALSE
                }
            }
            public float Volume
            {
                get { _volume.GetMasterVolume(out var value); return value; }
                set { _volume.SetMasterVolume(value, IntPtr.Zero); }
            }
            public bool Muted
            {
                get { _volume.GetMute(out var muted); return muted; }
                set { _volume.SetMute(value, IntPtr.Zero); }
            }

            public void Dispose() => Release(_session); // Both interfaces share the GetSession RCW.
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(int flow, uint mask, out IntPtr collection);
            void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
            void OpenPropertyStore(uint access, out IntPtr properties);
            void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            void GetAudioSessionControl(IntPtr session, uint flags, out IntPtr control);
            void GetSimpleAudioVolume(IntPtr session, uint flags, out IntPtr volume);
            void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            void GetCount(out int count);
            void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object control);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            void GetState(out int state);
            void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr context);
            void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr context);
            void GetGroupingParam(out Guid grouping);
            void SetGroupingParam(ref Guid grouping, IntPtr context);
            void RegisterAudioSessionNotification(IntPtr events);
            void UnregisterAudioSessionNotification(IntPtr events);
            void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            void SetMasterVolume(float value, IntPtr context);
            void GetMasterVolume(out float value);
            void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
            void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
        }
    }
}
