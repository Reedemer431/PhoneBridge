using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace PhoneBridge.Interop
{
    internal sealed class UdpLanDiscovery : IDisposable
    {
        internal const int DatagramSize = 32;
        private readonly UdpClient _socket;
        private readonly Func<IPAddress, bool> _isLocal;
        private readonly ushort _pairPort, _businessPort;
        private readonly byte[] _instance = new byte[4];
        private readonly Dictionary<IPAddress, long> _recent = new Dictionary<IPAddress, long>();
        private long _budgetStart;
        private int _replies;

        internal UdpLanDiscovery(IPEndPoint listen, Func<IPAddress, bool> isLocal, ushort pairPort, ushort businessPort)
        {
            _isLocal = isLocal;
            _pairPort = pairPort;
            _businessPort = businessPort;
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(_instance);
            _socket = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                _socket.ExclusiveAddressUse = true;
                _socket.Client.Bind(listen);
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
            _ = Serve();
        }

        internal IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint;

        private async Task Serve()
        {
            while (true)
            {
                UdpReceiveResult packet;
                try { packet = await _socket.ReceiveAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is SocketException || error is ObjectDisposedException) { return; }
                if (!IsRequest(packet.Buffer) || !_isLocal(packet.RemoteEndPoint.Address) ||
                    !Permit(packet.RemoteEndPoint.Address)) continue;
                var reply = packet.Buffer;
                reply[3] = (byte)'R';
                Buffer.BlockCopy(_instance, 0, reply, 24, _instance.Length);
                reply[28] = (byte)(_pairPort >> 8);
                reply[29] = (byte)_pairPort;
                reply[30] = (byte)(_businessPort >> 8);
                reply[31] = (byte)_businessPort;
                try { await _socket.SendAsync(reply, reply.Length, packet.RemoteEndPoint).ConfigureAwait(false); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
        }

        private static bool IsRequest(byte[] bytes)
        {
            if (bytes.Length != DatagramSize || bytes[0] != 'P' || bytes[1] != 'B' ||
                bytes[2] != 'D' || bytes[3] != 'Q' || bytes[4] != 1) return false;
            for (int index = 5; index < 8; index++) if (bytes[index] != 0) return false;
            for (int index = 24; index < DatagramSize; index++) if (bytes[index] != 0) return false;
            return true;
        }

        private bool Permit(IPAddress address)
        {
            var now = Stopwatch.GetTimestamp();
            if (now - _budgetStart >= Stopwatch.Frequency)
            {
                _replies = 0;
                _budgetStart = now;
            }
            if (_replies >= 8) return false;
            long previous;
            if (_recent.TryGetValue(address, out previous) && now - previous < Stopwatch.Frequency) return false;
            if (_recent.Count >= 32)
            {
                foreach (var entry in _recent.Where(item => now - item.Value >= Stopwatch.Frequency).ToArray())
                    _recent.Remove(entry.Key);
            }
            _recent[address] = now;
            _replies++;
            return true;
        }

        public void Dispose() => _socket.Dispose();
    }
}
