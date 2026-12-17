using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace PhoneBridge.Interop
{
    internal sealed class DesktopBluetooth : IDisposable
    {
        private static readonly Guid ServiceId = new Guid("daf0cab0-cf17-48d4-8666-133bddfc5305");
        internal static readonly Guid PairingServiceId = new Guid("dd3b8a9a-1cf5-4782-985f-55f4abdb730e");
        private readonly Action<Stream, string, string> _accept;
        private readonly Guid _serviceId;
        private readonly Action _changed;
        private readonly TaskCompletionSource<bool> _firstAttempt = new TaskCompletionSource<bool>();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly object _gate = new object();
        private readonly System.Collections.Generic.HashSet<Carrier> _streams = new System.Collections.Generic.HashSet<Carrier>();
        private volatile bool _advertising;
        private TaskCompletionSource<bool> _refresh;

        // A radio transition can invalidate a WinRT advertisement without failing
        // the listener. Re-register only a stale, idle business listener. Never
        // tear down the selected LAN stream or an incoming RFCOMM handshake.
        internal void Lost(long path, Func<bool> stillOffline)
        {
            if (path == 0 || _serviceId != ServiceId) return;
            var current = Volatile.Read(ref _refresh);
            if (current == null) return;
            _ = CheckAdvertisement(current, stillOffline);
        }

        private async Task CheckAdvertisement(TaskCompletionSource<bool> current, Func<bool> stillOffline)
        {
            try { await Task.Delay(6_000, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
            if (_lifetime.IsCancellationRequested || !stillOffline()) return;
            lock (_gate)
                if (_streams.Count == 0 && ReferenceEquals(current, _refresh)) current.TrySetResult(true);
        }

        internal DesktopBluetooth(Action<Stream, string, string> accept, Guid? serviceId = null, Action changed = null)
        {
            _accept = accept;
            _serviceId = serviceId ?? ServiceId;
            _changed = changed;
            _ = Task.Run(() => Listen(_lifetime.Token));
        }

        internal bool Advertising => _advertising;
        internal bool WaitForAdvertising() => Advertising || (_firstAttempt.Task.Wait(3500) && Advertising);

        private void SetAdvertising(bool value)
        {
            bool changed = _advertising != value;
            _advertising = value;
            _firstAttempt.TrySetResult(value);
            if (changed) _changed?.Invoke();
        }

        private async Task Listen(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                RfcommServiceProvider provider = null;
                try
                {
                    provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(_serviceId)).AsTask(stop);
                    if (provider == null) throw new InvalidOperationException("Bluetooth service provider is not ready.");
                    using (var listener = new StreamSocketListener())
                    {
                        listener.ConnectionReceived += Connected;
                        try
                        {
                            await listener.BindServiceNameAsync(provider.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionWithAuthentication).AsTask(stop);
                            provider.StartAdvertising(listener, false);
                            var refresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            Volatile.Write(ref _refresh, refresh);
                            SetAdvertising(true);
                            using (stop.Register(() => refresh.TrySetCanceled()))
                                await refresh.Task.ConfigureAwait(false);
                            continue;
                        }
                        finally { listener.ConnectionReceived -= Connected; provider.StopAdvertising(); }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception e) when (IsRadioFailure(e)) { }
                finally
                {
                    Volatile.Write(ref _refresh, null);
                    SetAdvertising(false);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void Connected(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = args.Socket;
            _ = Task.Run(async () =>
            {
                using (socket)
                {
                    try
                    {
                        using (var device = await BluetoothDevice.FromHostNameAsync(socket.Information.RemoteHostName).AsTask(_lifetime.Token))
                        {
                            if (device?.DeviceInformation.Pairing.IsPaired != true) return;
                            using (var carrier = new Carrier(socket))
                            {
                                lock (_gate)
                                {
                                    if (_lifetime.IsCancellationRequested || _streams.Count >= 4) return;
                                    _streams.Add(carrier);
                                }
                                try
                                {
                                    string name = null;
                                    try { name = device.Name; }
                                    catch (Exception error) when (IsRadioFailure(error)) { }
                                    _accept(carrier, device.BluetoothAddress.ToString("x12"), name);
                                }
                                finally { lock (_gate) _streams.Remove(carrier); }
                            }
                        }
                    }
                    catch (Exception e) when (IsRadioFailure(e)) { }
                }
            });
        }

        // Some WinRT Bluetooth operations project an unmapped HRESULT as exactly
        // System.Exception. Do not blanket-catch unexpected derived exceptions.
        internal static bool IsRadioFailure(Exception e) =>
            e.GetType() == typeof(Exception) || e is OperationCanceledException || IsUnavailable(e);

        internal static bool IsUnavailable(Exception e) => e is IOException || e is UnauthorizedAccessException ||
            e is InvalidOperationException || e is NotSupportedException || e is System.Runtime.InteropServices.COMException ||
            e is ArgumentException || e is TypeLoadException;

        public void Dispose()
        {
            _lifetime.Cancel();
            lock (_gate) foreach (var stream in _streams.ToArray()) stream.Dispose();
        }

        private sealed class Carrier : Stream
        {
            private readonly StreamSocket _socket;
            private readonly Stream _input, _output;
            private int _closed;

            internal Carrier(StreamSocket socket)
            {
                _socket = socket;
                _input = socket.InputStream.AsStreamForRead(32768);
                _output = socket.OutputStream.AsStreamForWrite(32768);
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override bool CanTimeout => true;
            public override int ReadTimeout { get; set; } = 5000;
            public override int WriteTimeout { get; set; } = 5000;
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override long Length => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                using (var timeout = new CancellationTokenSource(ReadTimeout))
                {
                    try { return _input.ReadAsync(buffer, offset, count, timeout.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException e) { throw new IOException("Bluetooth read timeout", e); }
                }
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                using (var timeout = new CancellationTokenSource(WriteTimeout))
                {
                    try
                    {
                        _output.WriteAsync(buffer, offset, count, timeout.Token).GetAwaiter().GetResult();
                        _output.FlushAsync(timeout.Token).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException e) { throw new IOException("Bluetooth write timeout", e); }
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
                {
                    _socket.Dispose();
                    _input.Dispose();
                    _output.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
