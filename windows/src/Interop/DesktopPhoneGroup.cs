using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PhoneBridge.Interop
{
    // One disconnected physical station, a temporary WPA2 profile and no saved WLAN changes.
    // Never switch an associated station, alter IP configuration, or disconnect a different SSID.
    internal sealed class DesktopPhoneGroup : IDesktopDirectGroup
    {
        private static string _reserved;
        private readonly string _adapter, _ssid;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> _prepared =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid _id;
        private IntPtr _client;
        private int _disposed;
        public Task<IPAddress> Address { get; }

        internal static bool Reserved(NetworkInterface nic) => nic.Id == Volatile.Read(ref _reserved);

        internal static string IdleStation()
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            if (!adapters.Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet &&
                n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)) return null;
            var stations = adapters.Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                n.OperationalStatus != OperationalStatus.Unknown &&
                !DesktopDirectPlatform.IsDirectInterface(n)).ToArray();
            return stations.Length == 1 && stations[0].OperationalStatus == OperationalStatus.Down &&
                Volatile.Read(ref _reserved) == null ? stations[0].Id : null;
        }

        internal DesktopPhoneGroup(string adapter, string ssid, string password)
        {
            _id = Guid.Parse(adapter);
            _adapter = adapter;
            _ssid = ssid;
            if (Interlocked.CompareExchange(ref _reserved, adapter, null) != null) throw new InvalidOperationException();
            Address = Join(password, _stop.Token);
        }

        internal void Prepared(bool ready) => _prepared.TrySetResult(ready);

        private async Task<IPAddress> Join(string password, CancellationToken stop)
        {
            await Task.WhenAny(_prepared.Task, Task.Delay(3200, stop)).ConfigureAwait(false);
            if (!_prepared.Task.IsCompleted || !_prepared.Task.Result || stop.IsCancellationRequested) return null;
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out _client) != 0) return null;
            // wlan_intf_opcode_interface_state = 6, wlan_interface_state_disconnected = 4.
            if (QueryInt(6) != 4 || stop.IsCancellationRequested) return null;
            var profile = "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><name>" +
                _ssid + "</name><SSIDConfig><SSID><name>" + _ssid + "</name></SSID></SSIDConfig>" +
                "<connectionType>ESS</connectionType><connectionMode>manual</connectionMode><MSM><security>" +
                "<authEncryption><authentication>WPA2PSK</authentication><encryption>AES</encryption>" +
                "<useOneX>false</useOneX></authEncryption><sharedKey><keyType>passPhrase</keyType>" +
                "<protected>false</protected><keyMaterial>" + password + "</keyMaterial></sharedKey></security></MSM></WLANProfile>";
            bool Associate()
            {
                if (stop.IsCancellationRequested || QueryInt(6) != 4) return false;
                var request = new Parameters { Mode = 1, Profile = Marshal.StringToHGlobalUni(profile), BssType = 1 };
                try { return WlanConnect(_client, ref _id, ref request, IntPtr.Zero) == 0; }
                finally { Marshal.ZeroFreeGlobalAllocUnicode(request.Profile); }
            }
            if (!Associate()) return null;
            bool retried = false, associated = false;
            for (int i = 0; i < 90; ++i)
            {
                await Task.Delay(80, stop).ConfigureAwait(false);
                int state = QueryInt(6);
                // Group ownership can precede the first beacon. A driver may finish
                // discovery with "network unavailable". Retry once within the same
                // deadline and only if the station is still completely disconnected.
                if (state == 4 && !associated && !retried && i >= 6)
                {
                    retried = true;
                    if (!Associate()) return null;
                    continue;
                }
                if (state != 1) continue;
                associated = true;
                if (!OwnConnection() || QueryInt(8) <= 14) return null;
                var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == _adapter);
                if (nic == null) return null;
                var address = nic.GetIPProperties().UnicastAddresses.FirstOrDefault(item =>
                    item.Address.AddressFamily == AddressFamily.InterNetwork && item.IPv4Mask != null &&
                    item.Address.GetAddressBytes()[0] != 169 && !IPAddress.IsLoopback(item.Address) &&
                    item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred);
                if (address != null)
                {
                    // Route lookup only. A local-only group must not take the wired Internet route.
                    if (GetBestInterface(0x01010101, out uint best) != 0 ||
                        best == nic.GetIPProperties().GetIPv4Properties().Index) return null;
                    return address.Address;
                }
            }
            return null;
        }

        private int QueryInt(uint opcode)
        {
            if (WlanQueryInterface(_client, ref _id, opcode, IntPtr.Zero, out uint size, out var data, IntPtr.Zero) != 0)
                return -1;
            try { return size < 4 ? -1 : Marshal.ReadInt32(data); }
            finally { WlanFreeMemory(data); }
        }

        private bool OwnConnection()
        {
            if (WlanQueryInterface(_client, ref _id, 7, IntPtr.Zero, out uint size, out var data, IntPtr.Zero) != 0)
                return false;
            try
            {
                // WLAN_CONNECTION_ATTRIBUTES: state, mode, WCHAR profile[256], DOT11_SSID.
                if (size < 556 || Marshal.ReadInt32(data, 4) != 1 || Marshal.ReadInt32(data, 520) != _ssid.Length)
                    return false;
                for (int i = 0; i < _ssid.Length; ++i)
                    if (Marshal.ReadByte(data, 524 + i) != _ssid[i]) return false;
                return true;
            }
            finally { WlanFreeMemory(data); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Cancel();
            _prepared.TrySetResult(false);
            _ = Address.ContinueWith(_ =>
            {
                try
                {
                    if (_client != IntPtr.Zero && OwnConnection()) WlanDisconnect(_client, ref _id, IntPtr.Zero);
                }
                finally
                {
                    if (_client != IntPtr.Zero) WlanCloseHandle(_client, IntPtr.Zero);
                    _stop.Dispose();
                    Interlocked.CompareExchange(ref _reserved, null, _adapter);
                }
            }, TaskScheduler.Default);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Parameters
        {
            internal uint Mode;
            internal IntPtr Profile, Ssid, Bssids;
            internal uint BssType, Flags;
        }
        [DllImport("iphlpapi.dll")] private static extern uint GetBestInterface(uint destination, out uint index);
        [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint actual, out IntPtr client);
        [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);
        [DllImport("wlanapi.dll")] private static extern uint WlanConnect(IntPtr client, ref Guid id, ref Parameters parameters, IntPtr reserved);
        [DllImport("wlanapi.dll")] private static extern uint WlanDisconnect(IntPtr client, ref Guid id, IntPtr reserved);
        [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr client, ref Guid id, uint opcode,
            IntPtr reserved, out uint size, out IntPtr data, IntPtr type);
        [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr data);
    }
}
