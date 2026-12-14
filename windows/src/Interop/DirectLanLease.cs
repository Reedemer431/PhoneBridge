using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace PhoneBridge.Interop
{
    internal sealed class DirectLanLease : IDisposable
    {
        internal const int ListenPort = 42737;
        private readonly object _gate = new object();
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
        private readonly Func<long> _clock;
        private long _expires = long.MaxValue;
        private bool _authenticated, _closed;
        private readonly TcpListener _listener;

        internal DirectLanLease(IPAddress address, Func<long> clock)
        {
            _clock = clock;
            _listener = new TcpListener(address, ListenPort);
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start(8);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        internal int Port { get; }
        internal IPAddress LocalAddress => ((IPEndPoint)_listener.LocalEndpoint).Address;
        internal bool IsActive { get { lock (_gate) return !_closed && (_authenticated || _clock() < _expires); } }
        internal bool IsReady { get { lock (_gate) return !_closed && _authenticated; } }
        internal void Arm(long expires) { lock (_gate) _expires = expires; }

        internal bool TryAuthenticate()
        {
            lock (_gate)
            {
                if (_closed || _authenticated || _clock() >= _expires) return false;
                _authenticated = true;
                return true;
            }
        }

        internal async Task Listen(Action<TcpClient> accept)
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception e) when (e is ObjectDisposedException || e is SocketException || e is InvalidOperationException) { return; }
                lock (_gate)
                {
                    if (!IsActive || _clients.Count >= 8) { client.Dispose(); continue; }
                    _clients.Add(client);
                }
                _ = Task.Run(() =>
                {
                    try { accept(client); }
                    finally { client.Dispose(); lock (_gate) _clients.Remove(client); }
                });
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _listener.Stop();
                foreach (var client in _clients) client.Dispose();
                _clients.Clear();
            }
        }
    }
}
