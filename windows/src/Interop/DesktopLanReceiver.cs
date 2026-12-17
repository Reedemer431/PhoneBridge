using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace PhoneBridge.Interop
{
    // Owns one binding. Replacing the binding disposes its native session and paths.
    internal sealed class DesktopLanReceiver : IDisposable
    {
        private const uint Lan = 1;
        private const uint Rfcomm = 2;
        private const uint SendFrame = 1;
        private const uint FirstNotification = 2;
        private readonly object _gate = new object();
        private readonly DesktopSession _session;
        private readonly Action<LanPathUpdate> _publish;
        private readonly ILanTransfers _transfers;
        private readonly Action<long, byte[]> _direct;
        private readonly Path[] _paths = new Path[2];
        private readonly HashSet<IDisposable> _carriers = new HashSet<IDisposable>();
        private Path _active;
        private string _peerEpoch;
        private long _nextPath;
        private bool _closed;
        private bool _paused;
        private long _connectionEpoch;
        internal long ConnectionEpoch => Interlocked.Read(ref _connectionEpoch);

        internal bool IsCurrentRfcomm(long path)
        {
            lock (_gate) return !_closed && !_paused && _paths[Rfcomm - 1]?.Id == path;
        }

        internal DesktopLanReceiver(string bindingId, Action<LanPathUpdate> publish, ILanTransfers transfers = null,
            Action<long, byte[]> direct = null)
        {
            _publish = publish;
            _direct = direct;
            int status = direct == null ? -7 : DesktopSession.OpenDirect(bindingId, OnEvent, out _session);
            if (status == -7 && transfers != null) status = DesktopSession.OpenTransfer(bindingId, OnEvent, Lan | Rfcomm, out _session);
            if (status == -7) status = DesktopSession.Open(bindingId, OnEvent, out _session);
            else _transfers = transfers;
            if (status != 0) throw new InvalidOperationException("Native session failed to start (" + status + ").");
        }

        // The caller owns socket acceptance, peer pin selection and handshake cancellation.
        internal void Run(TcpClient socket, LanIdentity identity, byte[] peerFingerprint, DirectLanLease direct = null) =>
            Run(socket, identity, peerFingerprint, Lan, direct);

        // A controlled carrier can supply a connected socket for the RFCOMM wire path.
        // Both carriers use the same binding authentication and native HELLO validation.
        internal void RunSmallTransfer(TcpClient socket, LanIdentity identity, byte[] peerFingerprint) =>
            Run(socket, identity, peerFingerprint, Rfcomm);

        internal void RunRfcomm(Stream socket, LanIdentity identity, byte[] peerFingerprint, Action verified)
        {
            using (socket)
            {
                if (!Admit(socket, out long epoch)) return;
                try
                {
                    using (var tls = identity.Accept(socket, peerFingerprint))
                    {
                        var first = LanControlFrame.Read(tls, true);
                        if (first != null) RunAuthenticated(socket.Dispose, tls, first, Rfcomm, null, verified, epoch);
                    }
                }
                catch (Exception error) when (PathError(error)) { }
                finally { lock (_gate) _carriers.Remove(socket); }
            }
        }

        private void Run(TcpClient socket, LanIdentity identity, byte[] peerFingerprint, uint link, DirectLanLease direct = null)
        {
            using (socket)
            {
                if (!Admit(socket, out long epoch)) return;
                try
                {
                    using (var stream = identity.Accept(socket, peerFingerprint))
                    {
                        byte[] first = LanControlFrame.Read(stream, link == Rfcomm);
                        if (first == null) return;
                        if (link == Lan && WireHeader.Read(first).Type == "DATA_OPEN")
                        {
                            if (epoch == ConnectionEpoch && (direct == null || direct.IsReady))
                                _transfers?.RunData(socket, stream, first);
                            return;
                        }
                        if (direct != null) EnableControlKeepAlive(socket);
                        RunAuthenticated(socket.Close, stream, first, link, direct, null, epoch);
                    }
                }
                catch (Exception error) when (PathError(error))
                {
                    // A refused peer or socket disconnect only invalidates this path.
                }
                finally { lock (_gate) _carriers.Remove(socket); }
            }
        }

        private static void EnableControlKeepAlive(TcpClient socket)
        {
            // Only TCP probes, no additional wire messages or activity timer resets.
            // Keep the control stream alive while the separate data socket is busy.
            var values = new byte[12];
            BitConverter.GetBytes(1u).CopyTo(values, 0);
            BitConverter.GetBytes(12_000u).CopyTo(values, 4);
            BitConverter.GetBytes(3_000u).CopyTo(values, 8);
            try { socket.Client.IOControl(IOControlCode.KeepAliveValues, values, null); }
            catch (SocketException) { } // The driver's default remains in effect.
        }

        private bool Admit(IDisposable carrier, out long epoch)
        {
            lock (_gate)
            {
                epoch = _connectionEpoch;
                return !_closed && !_paused && _carriers.Add(carrier);
            }
        }

        private static bool PathError(Exception error) => error is IOException || error is InvalidDataException || error is SocketException ||
            error is ObjectDisposedException || error is AuthenticationException || error is SerializationException;

        private void RunAuthenticated(Action close, SslStream stream, byte[] first, uint link,
            DirectLanLease direct, Action verified, long epoch)
        {
            Path path;
            lock (_gate)
            {
                if (_closed || _paused || epoch != _connectionEpoch ||
                    (direct != null && (!direct.IsActive || _paths[1]?.Hello == null || _paths[0]?.Direct != null)) ||
                    (link == Lan && direct == null && _paths[0]?.Direct?.IsActive == true))
                {
                    if (link == Rfcomm) Array.Clear(first, 0, first.Length);
                    return;
                }
                path = new Path(++_nextPath, link, close, direct, verified);
                if (_session.Authenticated(link, path.Id) != 0)
                {
                    path.Dispose();
                    if (link == Rfcomm) Array.Clear(first, 0, first.Length);
                    return;
                }
                var replaced = _paths[link - 1];
                replaced?.Stop();
                if (replaced != null) _transfers?.Disconnected(replaced.Id);
                if (link == Rfcomm && replaced != null)
                    PublishRoute(new LanPathUpdate { PathId = replaced.Id, RfcommLost = true });
                _paths[link - 1] = path;
                SelectRoute();
            }

            var writer = Task.Run(() => Write(path, stream));
            try
            {
                if (stream.CanTimeout) stream.ReadTimeout = 5000;
                for (var frame = first; frame != null; frame = LanControlFrame.Read(stream, link == Rfcomm))
                {
                    try
                    {
                        var status = _session.Receive(link, path.Id, frame);
                        if (status != 0)
                        {
                            if (status == -7) path.ErrorSent.Wait(500);
                            break;
                        }
                        if (frame[4] == 1 && WireHeader.Read(frame).Type == "NOTIFICATION")
                        {
                            lock (_gate)
                            {
                                if (!_closed) _publish(new LanPathUpdate { PathId = path.Id, NotificationFrame = true });
                            }
                        }
                        if (stream.CanTimeout) stream.ReadTimeout = Timeout.Infinite;
                    }
                    finally { if (link == Rfcomm) Array.Clear(frame, 0, frame.Length); }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(path, _paths[link - 1]))
                    {
                        _session.Disconnect(link, path.Id);
                        _paths[link - 1] = null;
                        _transfers?.Disconnected(path.Id);
                        if (link == Rfcomm) PublishRoute(new LanPathUpdate { PathId = path.Id, RfcommLost = true });
                        if (path.Direct?.IsReady == true && path.Hello == null)
                            PublishRoute(new LanPathUpdate { IncompleteDirect = path.Direct });
                        SelectRoute();
                    }
                    path.Stop();
                }
                try { writer.GetAwaiter().GetResult(); }
                finally { path.Dispose(); }
            }
        }

        private void SelectRoute()
        {
            // Replacing the bootstrap path must not demote an authenticated direct session.
            var lan = _paths[Lan - 1];
            var radio = _paths[Rfcomm - 1];
            var next = lan?.Hello != null ? lan : radio?.Hello != null ? radio : null;
            if (ReferenceEquals(next, _active)) return;
            _active = next;
            PublishRoute(new LanPathUpdate { PathId = next?.Id ?? 0, Ready = next?.Hello,
                SmallTransferPath = next?.Link == Rfcomm, Direct = next?.Direct });
        }

        private void PublishRoute(LanPathUpdate update)
        {
            update.ConnectionEpoch = _connectionEpoch;
            _publish(update);
        }

        internal int QueueDirect(long id, byte[] payload) => _session.QueueDirectFrame(id, payload);

        internal void ReplyToNotification(long pathId, byte[] frame)
        {
            lock (_gate) {
                foreach (var path in _paths)
                    if (path?.Id == pathId) { path.Enqueue(frame); return; }
            }
        }

        private void OnEvent(uint kind, uint link, long id, byte[] payload)
        {
            if (kind == 6)
            {
                try { _direct?.Invoke(id, payload); }
                finally { Array.Clear(payload, 0, payload.Length); }
                return;
            }
            if (kind == 4 || kind == 5)
            {
                try
                {
                    if (kind == 4) _transfers?.Receive(id, payload);
                    else if (link == Rfcomm) _transfers?.ReceiveSmallBlock(id, payload);
                }
                finally { if (link == Rfcomm) Array.Clear(payload, 0, payload.Length); }
                return;
            }
            if (kind == SendFrame)
            {
                // A transfer callback may already own DesktopTransfer's lock. Never take
                // the receiver lock here: path replacement takes those locks in reverse.
                // Stop atomically invalidates this path's queue, including racing enqueues.
                var path = Volatile.Read(ref _paths[link - 1]);
                if (path?.Id == id && path.Enqueue(payload)) return;
                if (link == Rfcomm) Array.Clear(payload, 0, payload.Length);
                if (path?.Id == id) path.Stop();
                return;
            }
            lock (_gate)
            {
                if (_closed) { if (link == Rfcomm) Array.Clear(payload, 0, payload.Length); return; }
                if (kind == FirstNotification)
                {
                    // The core has already accepted this receipt for the current binding.
                    // A disconnect or failed ACK write cannot undo it.
                    _publish(new LanPathUpdate { PathId = id, FirstReceipt = payload });
                    return;
                }
                if (link == Rfcomm) Array.Clear(payload, 0, payload.Length);
            }
        }

        private void Write(Path path, SslStream stream)
        {
            try
            {
                while (path.Take(out var frame, out var data))
                {
                    if (data != null)
                    {
                        try { stream.Write(frame, 0, frame.Length); data.TrySetResult(true); }
                        finally { data.TrySetResult(false); }
                        continue;
                    }
                    try
                    {
                        // Parse the first control only. Later DIRECT_OFFER frames contain credentials.
                        var header = path.Hello == null ? WireHeader.Read(frame) : null;
                        if (header?.Type == "HELLO_ACK" && path.Direct != null &&
                            (!Array.Exists(header.Capabilities ?? Array.Empty<string>(), c => c == "LAN_TRANSFER") ||
                             !path.Direct.TryAuthenticate())) return;
                        stream.Write(frame, 0, frame.Length);
                        lock (_gate)
                        {
                            if (!ReferenceEquals(path, _paths[path.Link - 1])) return;
                            if (header?.Type == "HELLO_ACK")
                            {
                                if (_peerEpoch != null && _peerEpoch != header.SenderEpoch)
                                {
                                    var old = _paths[path.Link == Lan ? 1 : 0];
                                    if (old != null)
                                    {
                                        _paths[old.Link - 1] = null;
                                        old.Stop();
                                        _transfers?.Disconnected(old.Id);
                                        if (old.Link == Rfcomm) PublishRoute(new LanPathUpdate { PathId = old.Id, RfcommLost = true });
                                    }
                                }
                                _peerEpoch = header.SenderEpoch;
                                path.Hello = header;
                                Func<byte[], CancellationToken, bool> block = path.Link == Rfcomm ?
                                    new Func<byte[], CancellationToken, bool>(path.WriteBlock) : null;
                                _transfers?.Ready(path.Id, header, output => _session.QueueTransferFrame(path.Link, path.Id, output),
                                    path.Stop, block, path.Direct?.Port);
                                path.Verified?.Invoke();
                                if (path.Link == Rfcomm)
                                    PublishRoute(new LanPathUpdate { PathId = path.Id, RfcommHello = header });
                                SelectRoute();
                            }
                            else if (header?.Type == "ERROR") path.ErrorSent.Set();
                        }
                    }
                    finally { if (path.Link == Rfcomm) Array.Clear(frame, 0, frame.Length); }
                }
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is SocketException)
            {
                path.Stop();
            }
            finally { path.Stop(); }
        }

        public void Dispose()
        {
            IDisposable[] carriers;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                carriers = new List<IDisposable>(_carriers).ToArray();
                _carriers.Clear();
                foreach (var path in _paths) path?.Stop();
                Array.Clear(_paths, 0, _paths.Length);
                _active = null;
            }
            foreach (var carrier in carriers) CloseCarrier(carrier);
            _session.Dispose();
        }

        internal void SetPaused(bool paused)
        {
            Path[] toStop;
            IDisposable[] carriers;
            lock (_gate)
            {
                if (_closed || _paused == paused) return;
                _paused = paused;
                if (!paused) return;
                Interlocked.Increment(ref _connectionEpoch);
                carriers = new List<IDisposable>(_carriers).ToArray();
                _carriers.Clear();
                toStop = new Path[_paths.Length];
                for (int i = 0; i < _paths.Length; i++)
                {
                    var path = _paths[i];
                    if (path != null)
                    {
                        _paths[i] = null;
                        _session.Disconnect(path.Link, path.Id);
                        _transfers?.Disconnected(path.Id);
                        if (path.Link == Rfcomm) PublishRoute(new LanPathUpdate { PathId = path.Id, RfcommLost = true });
                        toStop[i] = path;
                    }
                }
                SelectRoute();
            }
            foreach (var path in toStop) path?.Stop();
            foreach (var carrier in carriers) CloseCarrier(carrier);
        }

        private static void CloseCarrier(IDisposable carrier)
        {
            try { carrier.Dispose(); }
            catch (Exception error) when (PathError(error)) { }
        }

        internal sealed class Path : IDisposable
        {
            private readonly Action _close;
            private readonly object _queueGate = new object();
            private readonly Queue<byte[]> _controls = new Queue<byte[]>();
            private byte[] _block;
            private TaskCompletionSource<bool> _blockResult;
            private bool _stopped;
            internal readonly long Id;
            internal readonly uint Link;
            internal readonly DirectLanLease Direct;
            internal readonly Action Verified;
            internal WireHeader Hello;
            internal readonly ManualResetEventSlim ErrorSent = new ManualResetEventSlim();

            internal Path(long id, uint link, Action close, DirectLanLease direct, Action verified)
            {
                Id = id;
                Link = link;
                _close = close;
                Direct = direct;
                Verified = verified;
            }

            internal bool Enqueue(byte[] output)
            {
                lock (_queueGate)
                {
                    if (_stopped || _controls.Count == 64) return false;
                    _controls.Enqueue(output);
                    Monitor.Pulse(_queueGate);
                    return true;
                }
            }

#if PHONEBRIDGE_TEST_FEATURES
            internal bool HasPendingBlock { get { lock (_queueGate) return _block != null; } }
#endif
            // Exactly one block may be waiting for the writer. Once taken it must be written
            // completely, even if a cancellation arrives before the next TLS record.
            internal bool WriteBlock(byte[] block, CancellationToken cancellation = default)
            {
                var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellation.Register(() =>
                {
                    lock (_queueGate)
                        if (_blockResult == result) DiscardBlock();
                }))
                {
                    lock (_queueGate)
                    {
                        if (_stopped || _block != null || cancellation.IsCancellationRequested) return false;
                        _block = block;
                        _blockResult = result;
                        Monitor.Pulse(_queueGate);
                    }
                    return result.Task.GetAwaiter().GetResult();
                }
            }

            private void DiscardBlock()
            {
                _block = null;
                _blockResult?.TrySetResult(false);
                _blockResult = null;
            }

            internal bool Take(out byte[] frame, out TaskCompletionSource<bool> result)
            {
                lock (_queueGate)
                {
                    while (!_stopped && _controls.Count == 0 && _block == null) Monitor.Wait(_queueGate);
                    frame = null;
                    result = null;
                    if (_stopped) return false;
                    if (_controls.Count > 0) frame = _controls.Dequeue();
                    else
                    {
                        frame = _block;
                        result = _blockResult;
                        _block = null;
                        _blockResult = null;
                    }
                    return true;
                }
            }

            internal void Stop()
            {
                lock (_queueGate)
                {
                    if (_stopped) return;
                    _stopped = true;
                    if (Link == Rfcomm)
                        foreach (var control in _controls) Array.Clear(control, 0, control.Length);
                    _controls.Clear();
                    DiscardBlock();
                    Monitor.PulseAll(_queueGate);
                }
                _close();
            }

            public void Dispose()
            {
                ErrorSent.Dispose();
            }
        }
    }

    internal interface ILanTransfers
    {
        void Ready(long path, WireHeader hello, Func<byte[], int> queue, Action drop, Func<byte[], CancellationToken, bool> writeBlock, int? port = null);
        void Disconnected(long path);
        void Receive(long path, byte[] frame);
        void ReceiveSmallBlock(long path, byte[] frame);
        void RunData(TcpClient socket, Stream stream, byte[] first);
    }

    internal sealed class LanPathUpdate
    {
        internal long ConnectionEpoch;
        internal long PathId;
        internal WireHeader Ready;
        internal byte[] FirstReceipt;
        internal bool NotificationFrame;
        internal bool SmallTransferPath;
        internal WireHeader RfcommHello;
        internal bool RfcommLost;
        internal DirectLanLease Direct;
        internal DirectLanLease IncompleteDirect;
    }

    [DataContract]
    internal sealed class WireHeader
    {
        [DataMember(Name = "type", IsRequired = true)] public string Type { get; set; }
        [DataMember(Name = "senderEpoch")] public string SenderEpoch { get; set; }
        [DataMember(Name = "receiverEpoch")] public string ReceiverEpoch { get; set; }
        [DataMember(Name = "capabilities")] public string[] Capabilities { get; set; }

        internal static WireHeader Read(byte[] frame)
        {
            using (var json = new MemoryStream(frame, 5, frame.Length - 5, false))
                return (WireHeader)new DataContractJsonSerializer(typeof(WireHeader)).ReadObject(json);
        }
    }
}
