using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using PhoneBridge.Desktop.Contracts;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;
using Windows.Media.Devices;

namespace PhoneBridge.Interop
{
    internal interface IDesktopAudioPlatform : IDisposable
    {
        event Action<bool> PowerChanged;
        event Action OutputChanged;
        IDesktopAudioWatcher Watch(string verifiedAddress, Action<string, string> available, Action<string> removed);
        IDesktopAudioConnection Connect(string endpoint);
        Task<string> OutputName();
    }

    internal interface IDesktopAudioWatcher : IDisposable
    {
        void Start();
    }

    internal interface IDesktopAudioConnection : IDisposable
    {
        event Action StateChanged;
        bool IsOpen { get; }
        Task Start();
        Task<UiErrorCode> Open();
    }

    internal sealed class DesktopAudioPlatform : IDesktopAudioPlatform
    {
        private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
        private const string AudioContainerProperty = "System.Devices.ContainerId";
        private const string BluetoothContainerProperty = "System.Devices.Aep.ContainerId";
        public event Action<bool> PowerChanged;
        public event Action OutputChanged;

        internal DesktopAudioPlatform()
        {
            SystemEvents.PowerModeChanged += OnPower;
            try { MediaDevice.DefaultAudioRenderDeviceChanged += OnOutput; }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
        }

        public IDesktopAudioWatcher Watch(string verifiedAddress, Action<string, string> available, Action<string> removed) =>
            new Watcher(verifiedAddress, available, removed);

        internal static bool MatchesEndpoint(string verifiedAddress, string endpointAddress, Guid audioContainer, Guid pairedContainer)
        {
            var address = DesktopAudio.NormalizeAddress(endpointAddress);
            if (address != null) return address == verifiedAddress;
            return audioContainer != Guid.Empty && audioContainer == pairedContainer;
        }

        public IDesktopAudioConnection Connect(string endpoint)
        {
            var connection = AudioPlaybackConnection.TryCreateFromId(endpoint);
            return connection == null ? null : new Connection(connection);
        }

        public async Task<string> OutputName()
        {
            var id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            if (String.IsNullOrEmpty(id)) return String.Empty;
            var device = await DeviceInformation.CreateFromIdAsync(id);
            return device?.Name ?? String.Empty;
        }

        private void OnPower(object sender, PowerModeChangedEventArgs args)
        {
            if (args.Mode == PowerModes.Suspend || args.Mode == PowerModes.Resume)
                PowerChanged?.Invoke(args.Mode == PowerModes.Suspend);
        }

        private void OnOutput(object sender, DefaultAudioRenderDeviceChangedEventArgs args) => OutputChanged?.Invoke();

        public void Dispose()
        {
            SystemEvents.PowerModeChanged -= OnPower;
            try { MediaDevice.DefaultAudioRenderDeviceChanged -= OnOutput; }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
        }

        private sealed class Watcher : IDesktopAudioWatcher
        {
            private readonly object _gate = new object();
            private readonly Dictionary<string, Endpoint> _endpoints = new Dictionary<string, Endpoint>();
            private readonly DeviceWatcher _watcher;
            private readonly string _verifiedAddress;
            private readonly Action<string, string> _available;
            private readonly Action<string> _removed;
            private bool _disposed;

            internal Watcher(string verifiedAddress, Action<string, string> available, Action<string> removed)
            {
                _verifiedAddress = verifiedAddress;
                _available = available;
                _removed = removed;
                _watcher = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector(),
                    new[] { AddressProperty, AudioContainerProperty });
                _watcher.Added += Added;
                _watcher.Updated += Updated;
                _watcher.Removed += Removed;
            }

            public void Start() => _watcher.Start();

            private void Added(DeviceWatcher sender, DeviceInformation device)
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    var endpoint = new Endpoint(device);
                    _endpoints[device.Id] = endpoint;
                    CheckIdentity(endpoint);
                }
            }

            private void Updated(DeviceWatcher sender, DeviceInformationUpdate change)
            {
                if (!change.Properties.ContainsKey(AddressProperty) && !change.Properties.ContainsKey(AudioContainerProperty))
                    return;
                lock (_gate)
                {
                    if (!_endpoints.TryGetValue(change.Id, out var endpoint)) return;
                    endpoint.Device.Update(change);
                    CheckIdentity(endpoint);
                }
            }

            private void CheckIdentity(Endpoint endpoint)
            {
                var properties = endpoint.Device.Properties;
                properties.TryGetValue(AddressProperty, out var addressValue);
                var address = DesktopAudio.NormalizeAddress(addressValue as string);
                var check = new object();
                endpoint.Check = check;
                if (address != null)
                {
                    Publish(endpoint, MatchesEndpoint(_verifiedAddress, address, Guid.Empty, Guid.Empty));
                    return;
                }
                if (properties.TryGetValue(AudioContainerProperty, out var value) && value is Guid container && container != Guid.Empty)
                    _ = CheckContainer(endpoint, check, container);
                else Publish(endpoint, false);
            }

            private async Task CheckContainer(Endpoint endpoint, object check, Guid container)
            {
                Guid pairedContainer = Guid.Empty;
                try
                {
                    // A2DP is advertised as a device interface. Its address may only exist on the paired Classic Bluetooth endpoint.
                    var peers = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                        new[] { AddressProperty, BluetoothContainerProperty }, DeviceInformationKind.AssociationEndpoint);
                    var containers = peers
                        .Where(peer => peer.Pairing.IsPaired && peer.Properties.TryGetValue(AddressProperty, out var address) &&
                            DesktopAudio.NormalizeAddress(address as string) == _verifiedAddress)
                        .Select(peer => peer.Properties.TryGetValue(BluetoothContainerProperty, out var value) && value is Guid id
                            ? id : Guid.Empty)
                        .Where(id => id != Guid.Empty).Distinct().Take(2).ToArray();
                    if (containers.Length == 1) pairedContainer = containers[0];
                }
                catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
                lock (_gate)
                {
                    if (_endpoints.TryGetValue(endpoint.Device.Id, out var current) && current == endpoint && endpoint.Check == check)
                        Publish(endpoint, MatchesEndpoint(_verifiedAddress, null, container, pairedContainer));
                }
            }

            private void Publish(Endpoint endpoint, bool matched)
            {
                if (matched) _available(endpoint.Device.Id, _verifiedAddress);
                else if (endpoint.Matched) _removed(endpoint.Device.Id);
                endpoint.Matched = matched;
            }

            private void Removed(DeviceWatcher sender, DeviceInformationUpdate device)
            {
                lock (_gate)
                {
                    if (_endpoints.Remove(device.Id)) _removed(device.Id);
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                    _endpoints.Clear();
                }
                _watcher.Added -= Added;
                _watcher.Updated -= Updated;
                _watcher.Removed -= Removed;
                if (_watcher.Status == DeviceWatcherStatus.Started || _watcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    _watcher.Stop();
            }

            private sealed class Endpoint
            {
                internal readonly DeviceInformation Device;
                internal object Check;
                internal bool Matched;

                internal Endpoint(DeviceInformation device) { Device = device; }
            }
        }

        private sealed class Connection : IDesktopAudioConnection
        {
            private readonly AudioPlaybackConnection _connection;
            public event Action StateChanged;

            internal Connection(AudioPlaybackConnection connection)
            {
                _connection = connection;
                _connection.StateChanged += Changed;
            }

            public bool IsOpen => _connection.State == AudioPlaybackConnectionState.Opened;
            public async Task Start() => await _connection.StartAsync();

            public async Task<UiErrorCode> Open()
            {
                var result = await _connection.OpenAsync();
                switch (result.Status)
                {
                    case AudioPlaybackConnectionOpenResultStatus.Success: return UiErrorCode.NONE;
                    case AudioPlaybackConnectionOpenResultStatus.RequestTimedOut: return UiErrorCode.LINK_UNAVAILABLE;
                    case AudioPlaybackConnectionOpenResultStatus.DeniedBySystem: return UiErrorCode.PERMISSION_REQUIRED;
                    default:
                        var error = result.ExtendedError;
                        Trace.TraceWarning("A2DP open failed: status={0} HRESULT=0x{1:X8}", result.Status, error?.HResult ?? 0);
                        return error == null ? UiErrorCode.PLATFORM_ERROR : DesktopAudio.OpenErrorCode(error);
                }
            }

            private void Changed(AudioPlaybackConnection sender, object args) => StateChanged?.Invoke();

            public void Dispose()
            {
                _connection.StateChanged -= Changed;
                _connection.Dispose();
            }
        }
    }
}
