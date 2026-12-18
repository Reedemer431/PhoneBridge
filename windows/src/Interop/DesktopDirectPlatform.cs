using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Radios;
using Windows.Devices.WiFiDirect;
using Windows.Foundation.Metadata;
using Windows.Security.Credentials;

namespace PhoneBridge.Interop
{
    internal interface IDesktopDirectPlatform
    {
        string HardwareError();
        IDesktopDirectGroup Start(string ssid, string password, Action<string> failed);
    }

    internal interface IDesktopDirectGroup : IDisposable
    {
        Task<IPAddress> Address { get; }
    }

    internal sealed class DesktopDirectPlatform : IDesktopDirectPlatform
    {
        public string HardwareError()
        {
            try
            {
                if (!NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                    nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && !IsDirectInterface(nic))) return "NO_ADAPTER";
                return ApiInformation.IsTypePresent("Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher") &&
                    ApiInformation.IsPropertyPresent("Windows.Devices.WiFiDirect.WiFiDirectAdvertisement", "LegacySettings")
                    ? null : "LEGACY_UNSUPPORTED";
            }
            catch (NetworkInformationException) { return null; }
            catch (Exception e) when (e is TypeLoadException || e is PlatformNotSupportedException) { return "LEGACY_UNSUPPORTED"; }
        }

        public IDesktopDirectGroup Start(string ssid, string password, Action<string> failed) => new Group(ssid, password, failed);

        // Request access on the dispatcher. A picker alone must never switch a radio on.
        internal static async Task<bool> EnsureWifiEnabledAsync(Func<bool> current, Func<bool> confirmed)
        {
            var radios = (await Radio.GetRadiosAsync()).Where(r => r.Kind == RadioKind.WiFi).ToArray();
            if (radios.Any(r => r.State == RadioState.On)) return true;
            if (!current() || !confirmed() || radios.Length == 0) return false;
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed || !current()) return false;
            foreach (var radio in radios)
            {
                if (!current()) return false;
                if (radio.State == RadioState.On) return true;
                if (radio.State != RadioState.Off ||
                    await radio.SetStateAsync(RadioState.On) != RadioAccessStatus.Allowed) continue;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    if (!current()) return false;
                    if (radio.State == RadioState.On) return true;
                    await Task.Delay(50);
                } while (timer.ElapsedMilliseconds < 2500);
                return radio.State == RadioState.On;
            }
            return false;
        }

        internal static bool IsDirectInterface(NetworkInterface nic) =>
            nic.Description.IndexOf("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase) >= 0;

        private sealed class Group : IDesktopDirectGroup
        {
            private readonly WiFiDirectAdvertisementPublisher _publisher;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly Action<string> _failed;
            private bool _disposed;

            internal Group(string ssid, string password, Action<string> failed)
            {
                var previous = new HashSet<IPAddress>(Addresses());
                _publisher = new WiFiDirectAdvertisementPublisher();
                _failed = failed;
                try
                {
                    var advertisement = _publisher.Advertisement;
                    advertisement.IsAutonomousGroupOwnerEnabled = true;
                    var legacy = advertisement.LegacySettings;
                    legacy.IsEnabled = true;
                    legacy.Ssid = ssid;
                    legacy.Passphrase = new PasswordCredential { Password = password };
                    _publisher.StatusChanged += StatusChanged;
                    _publisher.Start();
                    Address = FindAddress(previous, _stop.Token);
                }
                catch { Dispose(); throw; }
            }

            public Task<IPAddress> Address { get; }

            private async Task<IPAddress> FindAddress(HashSet<IPAddress> previous, CancellationToken token)
            {
                for (int i = 0; i < 500; i++)
                {
                    token.ThrowIfCancellationRequested();
                    // The virtual interface can be UP before IPv4 address validation
                    // finishes. Binding that tentative address tears down the new GO.
                    var addresses = Addresses(preferredOnly: true).Where(address => !previous.Contains(address)).Distinct().ToArray();
                    if (_publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started && addresses.Length == 1) return addresses[0];
                    await Task.Delay(40, token).ConfigureAwait(false);
                }
                return null;
            }

            private void StatusChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
            {
                if (args.Status != WiFiDirectAdvertisementPublisherStatus.Aborted) return;
                _failed(args.Error == WiFiDirectError.RadioNotAvailable ? "WIFI_OFF" :
                    args.Error == WiFiDirectError.ResourceInUse ? "BUSY" : "LEGACY_UNSUPPORTED");
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _stop.Cancel();
                _stop.Dispose();
                _publisher.StatusChanged -= StatusChanged;
                try
                {
                    _publisher.Stop();
                    var legacy = _publisher.Advertisement.LegacySettings;
                    legacy.IsEnabled = false;
                    legacy.Passphrase = new PasswordCredential();
                }
                catch (Exception e) when (DesktopBluetooth.IsUnavailable(e)) { }
            }

            private static IEnumerable<IPAddress> Addresses(bool preferredOnly = false) => NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => IsDirectInterface(nic) && nic.OperationalStatus == OperationalStatus.Up)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork && item.IPv4Mask != null &&
                    (!preferredOnly || item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred) &&
                    !IPAddress.IsLoopback(item.Address) && !item.Address.Equals(IPAddress.Any) && !item.Address.Equals(IPAddress.Broadcast))
                .Select(item => item.Address);
        }
    }
}
