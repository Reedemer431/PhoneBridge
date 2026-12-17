using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    internal sealed partial class DesktopTransfer
    {
        private void Grant(Item item)
        {
            if (item.Link.BatchStream)
                CloseIdle(x => x.Inbound == item.Inbound && x.Batch != item.Batch &&
                    !CanShare(x, item.Link, item.Batch, Priority(item.Clipboard, item.BatchSize)));
            var token = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(token);
            item.Token = PairFrame.Hex(token);
            item.Expires = Stopwatch.GetTimestamp() + 30L * Stopwatch.Frequency;
            _ = ExpireGrant(item, item.Link, item.Expires);
            Send(item, "DATA_GRANT", ("port", item.Link.Port), ("token", item.Token), ("ttlSeconds", 30));
        }

        private async Task ExpireGrant(Item item, Link path, long deadline)
        {
            // No token is captured by the timer. A reissued grant has a different deadline.
            await Task.Delay(30000).ConfigureAwait(false);
            lock (_gate)
            {
                if (Current(path, item) && item.Token != null && item.Expires == deadline)
                    Fail(item, UiErrorCode.LINK_UNAVAILABLE);
            }
        }

        private async Task LostStream(Item item, Link path)
        {
            // Give control-path loss priority over a racing data TCP reset. Disconnected
            // detaches the route and preserves the resume checkpoint for a new HELLO.
            await Task.Delay(1500).ConfigureAwait(false);
            lock (_gate)
            {
                if (Current(path, item) && !item.CancelRequested && !item.Publishing &&
                    !item.Busy && !item.Boundary) Fail(item, UiErrorCode.LINK_UNAVAILABLE);
            }
        }

        public void RunData(TcpClient socket, Stream stream, byte[] first)
        {
            Item previous = null;
            try
            {
                while (first != null)
                {
                    var next = ServeItem(socket, stream, first, previous);
                    if (next == null) return;
                    previous = next;
                    stream.ReadTimeout = 60000;
                    first = LanControlFrame.Read(stream);
                }
            }
            finally { lock (_gate) _idle.Remove(socket); }
        }

        // A parked socket is still owned by the authenticated listener. It may only
        // accept a fresh OPEN for a later item after a verified frame boundary.
        private readonly Dictionary<TcpClient, Item> _idle = new Dictionary<TcpClient, Item>();

        private void CloseIdle(Func<Item, bool> match)
        {
            foreach (var socket in _idle.Where(pair => match(pair.Value)).Select(pair => pair.Key).ToArray())
            {
                _idle.Remove(socket);
                socket.Close();
            }
        }

        private void Boundary(Item item)
        {
            item.Boundary = true;
            if (item.Index + 1 < item.Count)
            {
                _idle[item.Socket] = item;
                item.Socket = null;
            }
        }

        private Item ServeItem(TcpClient socket, Stream stream, byte[] first, Item previous)
        {
            Item item;
            Link path;
            try
            {
                var msg = TransferMessage.Read(first);
                lock (_gate)
                {
                    if (_closed || msg.Text("type") != "DATA_OPEN" || msg.Size("v") != 1 || msg.Text("bindingId") != _binding) return null;
                    item = _inbound.Concat(_outbound).FirstOrDefault(x =>
                        x.Id == msg.Text("transferId") && x.Batch == msg.Text("batchId") && x.Token != null &&
                        Stopwatch.GetTimestamp() < x.Expires && SameToken(x.Token, msg.Text("token")));
                    path = item?.Link;
                    if (path?.Capable != true || path.Small || !_links.ContainsKey(path.Id) ||
                        path.Port != ((System.Net.IPEndPoint)socket.Client.LocalEndPoint).Port ||
                        msg.Text("senderEpoch") != path.Phone || msg.Text("receiverEpoch") != path.Pc) return null;
                    if (previous != null)
                    {
                        if (!_idle.Remove(socket) || previous.Link != path || previous.Inbound != item.Inbound ||
                            previous.Batch != item.Batch || previous.Count != item.Count || previous.Index >= item.Index ||
                            previous.BatchSize != item.BatchSize || previous.Phase != TransferPhase.COMPLETED) return null;
                    }
                    item.Boundary = false;
                    item.Token = null; item.Socket = socket; item.Busy = true;
                }
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is IOException) { return null; }
            try
            {
                stream.ReadTimeout = stream.WriteTimeout = 30000;
                var ack = Envelope(path, item, "DATA_OPEN_OK");
                stream.Write(ack, 0, ack.Length);
                if (item.Inbound) ReadData(path, item, stream);
                else WriteData(path, item, stream);
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                error is InvalidOperationException || error is SocketException)
            {
                lock (_gate)
                {
                    if (Current(path, item)) {
                        if (item.CancelRequested) return null;
                        if (error is SocketException || error is EndOfStreamException || error is ObjectDisposedException ||
                            error is IOException io && io.InnerException is SocketException)
                        {
                            if (path.Priority) _ = LostStream(item, path);
                            else path.Drop?.Invoke();
                        }
                        else Fail(item, FileError(error));
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    item.Busy = false; item.Socket = null;
                    ResumeAfterWrite(item);
                    if (_closed || item.Terminal) Cleanup(item);
                    Pump();
                }
            }
            lock (_gate) return item.Boundary && _idle.ContainsKey(socket) ? item : null;
        }

        private void WriteData(Link path, Item item, Stream wire)
        {
            Stream source;
            bool sharedWrite;
            try { source = OpenTransferSource(item, out sharedWrite); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                lock (_gate) if (Current(path, item)) Fail(item, UiErrorCode.SOURCE_RESELECT_REQUIRED);
                return;
            }
            using (var input = source)
            using (var sha = SHA256.Create())
            {
                if (!item.Clipboard && !MatchesSourceMetadata(item, input))
                {
                    lock (_gate) if (Current(path, item)) Fail(item, UiErrorCode.SOURCE_CHANGED);
                    return;
                }
                long offset = item.Offset;
                if (offset > 0)
                {
                    lock (_gate) {
                        if (!Current(path, item)) return;
                        item.CheckingOn = path;
                        _changed();
                    }
                    try {
                        if (TransferMessage.Hash(input, offset) != item.Prefix) {
                            lock (_gate) if (Current(path, item)) Fail(item, UiErrorCode.SOURCE_CHANGED);
                            return;
                        }
                        input.Position = 0;
                        TransferMessage.HashInto(input, offset, sha);
                    } finally {
                        lock (_gate) { item.CheckingOn = null; _changed(); }
                    }
                }
                var frame = new byte[TransferMessage.BlockHeaderSize + path.BlockSize];
                try
                {
                    if (!WriteBlocks(path, item, wire, input, sha, frame, ref offset)) return;
                }
                finally { Array.Clear(frame, 0, frame.Length); }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                string digest = PairFrame.Hex(sha.Hash);
                lock (_gate) if (!Current(path, item) || item.CancelRequested) return;
                // An editor may still write through its existing handle. Verify the streamed bytes before asking the peer to publish.
                bool unchanged = offset == item.Size && (!sharedWrite || MatchesSharedSource(item, input, offset, digest));
                if (unchanged && path.BatchStream)
                {
                    TransferMessage.WriteBlockHeader(frame, TransferMessage.UuidBytes(item.Id), offset, 0);
                    frame[4] = 4;
                    wire.Write(frame, 0, TransferMessage.BlockHeaderSize);
                }
                lock (_gate)
                {
                    if (!Current(path, item) || item.CancelRequested) return;
                    if (!unchanged) { Fail(item, UiErrorCode.SOURCE_CHANGED); return; }
                    item.Written = offset;
                    if (path.BatchStream) Boundary(item);
                    Finish(item, digest);
                }
            }
        }

        private bool WriteBlocks(Link path, Item item, Stream wire, Stream input, HashAlgorithm sha, byte[] frame, ref long offset)
        {
            var guid = TransferMessage.UuidBytes(item.Id);
            const int header = TransferMessage.BlockHeaderSize;
            // One producer per transfer reads and hashes N+1 while the only writer emits N.
            // No worker can outlive its buffers, even when the source changes or TLS fails.
            var spare = path.Small ? null : new byte[frame.Length];
            Task pendingWrite = null;
            try
            {
                while (true)
                {
                    lock (_gate) if (!Current(path, item) || item.CancelRequested) return false;
                    if (path.Small && !WaitForCredit(path, item)) return false;
                    int count = input.Read(frame, header, path.BlockSize);
                    while (path.Small && count > 0 && count < path.BlockSize)
                    {
                        int more = input.Read(frame, header + count, path.BlockSize - count);
                        if (more == 0) break;
                        count += more;
                    }
                    if (count > 0) sha.TransformBlock(frame, header, count, null, 0);
                    pendingWrite?.GetAwaiter().GetResult();
                    pendingWrite = null;
                    if (count == 0) return true;
                    // Commit exactly one block at a pause boundary. Heartbeats never race a TLS write.
                    while (true)
                    {
                        lock (_gate)
                        {
                            if (!Current(path, item) || item.CancelRequested) return false;
                            if (!item.UserPaused || !(path.Small || path.SupportsPause))
                            {
                                item.Written = checked(offset + count);
                                if (item.Written > item.Size) { Fail(item, UiErrorCode.SOURCE_CHANGED); return false; }
                                break;
                            }
                        }
                        if (!path.Small)
                        {
                            TransferMessage.WriteBlockHeader(frame, guid, offset, 0);
                            wire.Write(frame, 0, header);
                        }
                        lock (_gate)
                            if (Current(path, item) && item.UserPaused && !item.CancelRequested)
                                Monitor.Wait(_gate, 2500);
                    }
                    TransferMessage.WriteBlockHeader(frame, guid, offset, count);
                    int length = header + count;
                    if (path.Small)
                    {
                        var pending = length == frame.Length ? frame : new byte[length];
                        if (pending != frame) Buffer.BlockCopy(frame, 0, pending, 0, length);
                        try
                        {
                            if (!path.WriteBlock(pending, item.SmallWriter.Token)) return false;
                        }
                        finally { if (pending != frame) Array.Clear(pending, 0, pending.Length); }
                        if (PlayingAudio(item) && item.SmallWriter.Token.WaitHandle.WaitOne(10)) return false;
                    }
                    else
                    {
                        var outgoing = frame;
                        frame = spare;
                        spare = outgoing;
                        pendingWrite = Task.Run(() => wire.Write(outgoing, 0, length));
                    }
                    offset += count;
                }
            }
            finally
            {
                try { pendingWrite?.GetAwaiter().GetResult(); }
                finally
                {
                    Array.Clear(frame, 0, frame.Length);
                    if (spare != null) Array.Clear(spare, 0, spare.Length);
                }
            }
        }

        // The bound phone observes A2DP even when Windows cannot identify a mixer
        // session. Its negotiated hint can only reduce, never increase, local credit.
        private bool PlayingAudio(Item item) => item.PeerAudioActive || AudioActive?.Invoke() == true;

        private bool WaitForCredit(Link path, Item item)
        {
            long deadline = Stopwatch.GetTimestamp() + 15L * Stopwatch.Frequency;
            lock (_gate)
            {
                while (Current(path, item) && !item.CancelRequested)
                {
                    int blocks = !path.Pipeline ? 1 : PlayingAudio(item) ? 2 : 8;
                    // Drain the final ACK before FINISH. Legacy transfers also drain every block.
                    long outstanding = item.Written - item.Offset;
                    if (outstanding == 0 || (item.Written < item.Size && outstanding <= (blocks - 1) * path.BlockSize))
                        return true;
                    if (Stopwatch.GetTimestamp() >= deadline) break;
                    Monitor.Wait(_gate, 100);
                }
                if (!Current(path, item) || item.CancelRequested) return false;
            }
            path.Drop();
            return false;
        }

        private static Stream OpenTransferSource(Item item, out bool sharedWrite)
        {
            sharedWrite = false;
            if (item.Clipboard) return new MemoryStream(item.Content, false);
            const int sharingViolation = unchecked((int)0x80070020);
            try { return new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan); }
            catch (IOException error) when (error.HResult == sharingViolation)
            {
                sharedWrite = true;
                return new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, FileOptions.SequentialScan);
            }
        }

        private static bool MatchesSourceMetadata(Item item, Stream source) =>
            source.Length == item.Size && File.GetLastWriteTimeUtc(item.Source) == item.Stamp;

        private static bool MatchesSharedSource(Item item, Stream source, long size, string digest)
        {
            try
            {
                if (!MatchesSourceMetadata(item, source)) return false;
                source.Position = 0;
                return TransferMessage.Hash(source, size) == digest && MatchesSourceMetadata(item, source);
            }
            catch (EndOfStreamException) { return false; }
        }

        private void StartSmallSend(Item item)
        {
            var link = item.Link;
            item.Busy = true;
            item.SmallWriter = new CancellationTokenSource();
            _ = Task.Run(() =>
            {
                try { WriteData(link, item, null); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
                {
                    lock (_gate) if (Current(link, item)) Fail(item, FileError(error));
                }
                finally
                {
                    lock (_gate)
                    {
                        item.SmallWriter.Dispose();
                        item.SmallWriter = null;
                        item.Busy = false;
                        if (_closed || item.Terminal) Cleanup(item);
                        Pump();
                    }
                }
            });
        }

        public void ReceiveSmallBlock(long path, byte[] frame)
        {
            lock (_gate)
            {
                if (_closed || !_links.TryGetValue(path, out var link) || !link.Small || !link.Capable) return;
                var item = _items.FirstOrDefault(x => x.Link == link && x.Inbound && x.SmallAccepted && !x.Publishing &&
                    TransferMessage.UuidBytes(x.Id).SequenceEqual(frame.Skip(5).Take(16)));
                // Frames already in flight when we sent CANCEL cannot be recalled.
                if (item?.Phase == TransferPhase.CANCELED) return;
                if (item == null || item.Terminal || (_inbound.Count != 0 && !_inbound.Contains(item))) { link.Drop(); return; }
                _inbound.Add(item);
                var bytes = new byte[link.BlockSize];
                try
                {
                    int count = TransferMessage.ReadBlock(new MemoryStream(frame, false), new byte[29],
                        TransferMessage.UuidBytes(item.Id), item.Written, bytes);
                    if (item.Written > item.Size.Value - count) { Fail(item, UiErrorCode.INVALID_FRAME); return; }
                    if (item.Clipboard) item.ClipSink.Write(bytes, 0, count);
                    else item.Stage.Write(item.Written, bytes, 0, count);
                    item.Written += count;
                    item.DataFinished = item.Written == item.Size;
                    if (!link.Pipeline || item.Written - item.Offset >= 32 * 1024 || item.DataFinished)
                    {
                        item.Offset = item.Written;
                        Send(item, "PROGRESS", ("offset", item.Written));
                        _changed();
                    }
                    CompleteReceive(item);
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException)
                { Fail(item, FileError(error)); }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
        }

        private void ReadData(Link path, Item item, Stream wire)
        {
            var guid = TransferMessage.UuidBytes(item.Id);
            var buffer = new byte[TransferMessage.BlockSize];
            var header = new byte[29];
            long offset = item.Offset;
            while (true)
            {
                int count = TransferMessage.ReadBlock(wire, header, guid, offset, buffer, path.SupportsPause, path.BatchStream);
                if (count == -2) break;
                if (count == 0 && path.BatchStream) throw new EndOfStreamException();
                if (count < 0) {
                    lock (_gate) {
                        if (!Current(path, item)) return;
                        if (!item.UserPaused) { item.UserPaused = true; item.Offset = offset; _changed(); }
                    }
                    continue;
                }
                if (count == 0) break;
                lock (_gate)
                {
                    if (!Current(path, item)) return;
                    if (item.UserPaused) { item.UserPaused = false; _changed(); }
                    long limit = Math.Min(item.Size ?? long.MaxValue, item.FinishSize ?? long.MaxValue);
                    if (offset > limit - count) { Fail(item, UiErrorCode.INVALID_FRAME); return; }
                    if (item.Clipboard) item.ClipSink.Write(buffer, 0, count);
                }
                // Busy pins the stage through this worker's finally. Never take _gate
                // inside the stage lock: disconnect fences this write before checkpointing.
                if (!item.Clipboard)
                {
                    lock (item.Stage)
                    {
                        if (item.Link != path) return;
                        item.Stage.Write(offset, buffer, 0, count);
                    }
                }
                lock (_gate)
                {
                    if (!Current(path, item)) return;
                    offset += count;
                    item.Written = offset;
                    if (offset != item.Size && offset - item.Offset >= ProgressStepBytes(item.Size))
                    {
                        item.Offset = offset;
                        Send(item, "PROGRESS", ("offset", offset));
                        _changed();
                    }
                    if (!path.BatchStream && item.Size == offset) break;
                }
            }
            lock (_gate)
            {
                if (!Current(path, item)) return;
                item.Offset = offset;
                if (path.BatchStream) Boundary(item);
                item.DataFinished = true;
                Send(item, "PROGRESS", ("offset", offset));
                CompleteReceive(item);
            }
        }

        internal static long ProgressStepBytes(long? totalBytes)
        {
            const long minStep = 256L * 1024L;
            const long maxStep = 2L * 1024L * 1024L;
            const long unknownStep = 512L * 1024L;
            if (!totalBytes.HasValue || totalBytes.Value <= 0L) return unknownStep;
            long scaled = totalBytes.Value / 50L;
            return scaled < minStep ? minStep : (scaled > maxStep ? maxStep : scaled);
        }

        private void Finish(Item item, string digest)
        {
            item.Digest = digest;
            Send(item, "FINISH", ("sizeBytes", item.Written), ("sha256", digest));
        }

        private void CompleteReceive(Item item)
        {
            if (!item.FinishSize.HasValue || !item.DataFinished || item.Publishing || item.Terminal) return;
            if (item.FinishSize != item.Written || item.Size.HasValue && item.Size != item.Written)
            { Fail(item, UiErrorCode.HASH_MISMATCH); return; }
            item.Publishing = true;
            _ = Task.Run(() =>
            {
                UiErrorCode error = UiErrorCode.NONE;
                string destination = null;
                try
                {
                    if (item.Clipboard) {
                        byte[] bytes = item.ClipSink.ToArray();
                        using (var sha = SHA256.Create())
                            if (PairFrame.Hex(sha.ComputeHash(bytes)) != item.Digest) throw new InvalidDataException();
                        error = _clipboard(item.Mime, bytes);
                    }
                    else destination = item.Stage.Publish(item.Written, item.Digest, PublicationBoundary);
                }
                catch (InvalidDataException) { error = UiErrorCode.HASH_MISMATCH; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
                { error = FileError(e); }
                lock (_gate)
                {
                    item.Publishing = false;
                    if (_closed || item.Terminal) { Cleanup(item); return; }
                    if (error != UiErrorCode.NONE) { Fail(item, error); return; }
                    item.Published = destination;
                    item.PublishedIdentity = item.Stage?.PublishedIdentity;
                    End(item, TransferPhase.COMPLETED, UiErrorCode.NONE);
                    Committed(item);
                    if (!item.Clipboard) _receivedFile(item.View());
                }
            });
        }

        internal UiCommandResult Pause(string id, bool paused)
        {
            lock (_gate)
            {
                var item = _items.FirstOrDefault(x => x.Id == id && !x.Terminal);
                if (_closed || item == null || !item.CanPause) return Failure(UiErrorCode.LINK_UNAVAILABLE);
                item.UserPaused = paused;
                System.Threading.Monitor.PulseAll(_gate);
                _changed();
                return UiCommandResult.Ok(item.Batch, paused ? "已暂停发送" : "已继续发送");
            }
        }

        internal UiCommandResult Cancel(string id)
        {
            lock (_gate)
            {
                var item = _items.FirstOrDefault(x => x.Id == id && !x.Terminal);
                if (item == null) return Failure(UiErrorCode.CARD_EXPIRED);
                if (item.Publishing) return UiCommandResult.Ok(item.Batch, "正在提交收件结果");
                item.CancelRequested = true;
                var socket = item.Socket;
                if (socket != null) _ = Task.Run(() => socket.Close());
                item.SmallWriter?.Cancel();
                System.Threading.Monitor.PulseAll(_gate);
                Send(item, "CANCEL", ("body", Body(UiErrorCode.CANCELED)));
                if (item.Inbound || !item.Offered)
                    End(item, TransferPhase.CANCELED, UiErrorCode.CANCELED);
                return UiCommandResult.Ok(item.Batch, "已请求取消");
            }
        }

        internal UiCommandResult DeleteRecord(string id)
        {
            lock (_gate)
            {
                var item = _closed ? null : _items.FirstOrDefault(x => x.Id == id);
                if (item == null) return Failure(UiErrorCode.CARD_EXPIRED);
                if (!item.Terminal) return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "只能删除已结束的传输记录。");
                if (!item.RecordDeleted)
                {
                    // Keep the outcome for wire retries and for the rest of the batch.
                    item.RecordDeleted = true;
                    _changed();
                }
                return UiCommandResult.Ok(item.Batch, "已删除传输记录");
            }
        }

        internal string Resolve(string id)
        {
            if (!Guid.TryParseExact(id, "D", out _)) return null;
            lock (_gate)
            {
                if (_closed) return null;
                var item = _items.FirstOrDefault(x => x.Id == id && x.Inbound && !x.Clipboard && x.Phase == TransferPhase.COMPLETED);
                return item?.Published != null && DesktopReceiveFile.IsPublished(item.Published, item.PublishedIdentity, item.Written)
                    ? item.Published : null;
            }
        }

        private void Committed(Item item) => Send(item, "COMMITTED", ("sizeBytes", item.Written), ("sha256", item.Digest));

        private void Fail(Item item, UiErrorCode reason)
        {
            Send(item, "CANCEL", ("body", Body(reason)));
            End(item, TransferPhase.FAILED, reason);
        }

        private bool Current(Link path, Item item) => !_closed && item.Link == path && _links.ContainsKey(path.Id) && !item.Terminal;

        private void End(Item item, TransferPhase phase, UiErrorCode code)
        {
            if (item.Terminal) return;
            item.Ended = Stopwatch.GetTimestamp();
            item.Phase = phase; item.Error = code;
            Monitor.PulseAll(_gate);
            if (phase == TransferPhase.COMPLETED) item.Offset = item.Written;
            if (phase != TransferPhase.COMPLETED) CloseIdle(x => x == item);
            if (!item.Inbound && !_items.Any(x => x.Batch == item.Batch && !x.Terminal))
                CloseIdle(x => x.Batch == item.Batch && !x.Inbound);
            Revoke(item);
            if (!item.Busy && !item.Publishing) Cleanup(item);
            _inbound.Remove(item);
            _outbound.Remove(item);
            _changed();
            if (!item.Inbound)
            {
                var batch = _items.Where(x => !x.Inbound && x.Batch == item.Batch).ToList();
                if (batch.All(x => x.Terminal))
                {
                    var failed = batch.FirstOrDefault(x => x.Phase != TransferPhase.COMPLETED);
                    _terminal(item.Batch, failed == null ? UiCommandResult.Ok(item.Batch, "已发送到手机") : Failure(failed.Error));
                }
            }
            else
            {
                string receiptId = "inbound-" + item.Id;
                _terminal(receiptId, phase == TransferPhase.COMPLETED
                    ? UiCommandResult.Ok(receiptId, "已接收") : Failure(code));
            }
            Pump();
        }

        private void Send(Item item, string type, params (string, object)[] fields)
        {
            var link = item.Link;
            if (link?.Capable == true && _links.ContainsKey(link.Id) && link.Queue(Envelope(link, item, type, fields)) != 0) link.Drop();
        }

        private byte[] Envelope(Link link, Item item, string type, params (string, object)[] fields) =>
            TransferMessage.Frame(type, _binding, link.Pc, link.Phone, item.Batch, item.Id, fields);

        private void Add(Item item)
        {
            _items.Add(item);
            if (_items.Count <= 128) return;
            var old = _items.FirstOrDefault(x => x.Terminal && x.Batch != item.Batch &&
                !_idle.Values.Any(y => y.Batch == x.Batch) &&
                _items.All(y => y.Batch != x.Batch || y.Terminal && !y.Busy && !y.Publishing));
            if (old != null) _items.RemoveAll(x => x.Batch == old.Batch && x.Inbound == old.Inbound);
        }

        private static void Revoke(Item item) { item.Token = null; item.SmallWriter?.Cancel(); item.Socket?.Close(); }
        private static void Cleanup(Item item)
        {
            if (item.Checkpointing) return;
            item.Resume = null;
            item.TemporarySource?.Dispose();
            item.TemporarySource = null;
            try { item.Stage?.Dispose(); } catch (IOException) { }
            item.Stage = null;
            item.ClipSink?.Dispose(); item.ClipSink = null;
            if (item.Content != null) Array.Clear(item.Content, 0, item.Content.Length);
            item.Content = null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true; _links.Clear();
                CloseIdle(x => true);
                Monitor.PulseAll(_gate);
                foreach (var item in _items) {
                    Revoke(item);
                    if (!item.Busy && !item.Publishing) Cleanup(item);
                }
            }
        }

        internal static UiCommandResult Failure(UiErrorCode error)
        {
            string message;
            switch (error)
            {
                case UiErrorCode.DEVICE_UNBOUND: message = "请先绑定手机"; break;
                case UiErrorCode.LINK_UNAVAILABLE: message = "连接已断开"; break;
                case UiErrorCode.UNSUPPORTED_FEATURE: message = "对端未协商传输能力"; break;
                case UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED: message = "本次发送超过 5 MiB，需局域网连接"; break;
                case UiErrorCode.CLIPBOARD_EMPTY: message = "剪贴板为空"; break;
                case UiErrorCode.CLIPBOARD_BUSY: message = "剪贴板被占用，请重试"; break;
                case UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT: message = "剪贴板格式不支持"; break;
                case UiErrorCode.SOURCE_RESELECT_REQUIRED: message = "请重新选择源文件"; break;
                case UiErrorCode.SOURCE_CHANGED: message = "源文件已变化"; break;
                case UiErrorCode.HASH_MISMATCH: message = "文件校验失败"; break;
                case UiErrorCode.NO_SPACE: message = "接收设备空间不足"; break;
                case UiErrorCode.CANCELED: message = "已取消传输"; break;
                case UiErrorCode.CARD_EXPIRED: message = "收件结果已失效"; break;
                case UiErrorCode.QUEUE_FULL: message = "传输队列已满"; break;
                default: message = "传输未完成"; break;
            }
            return UiCommandResult.Fail(error, message);
        }

        private static UiErrorCode Parse(string code) =>
            Enum.TryParse(code, out UiErrorCode error) && Enum.IsDefined(typeof(UiErrorCode), error) && error != UiErrorCode.NONE
                ? error : UiErrorCode.PLATFORM_ERROR;
        private static object Body(UiErrorCode error) => new { code = error.ToString(), retryable = false };
        private static UiErrorCode FileError(Exception error) =>
            (error.HResult & 0xffff) == 112 || (error.HResult & 0xffff) == 39 ? UiErrorCode.NO_SPACE :
                error is InvalidDataException || error is OverflowException ? UiErrorCode.INVALID_FRAME : UiErrorCode.PLATFORM_ERROR;

        private static bool SameToken(string expected, string token)
        {
            if (token?.Length != expected.Length) return false;
            int difference = 0;
            for (int i = 0; i < token.Length; i++) difference |= token[i] ^ expected[i];
            return difference == 0;
        }

        private static string MimeFor(string extension)
        {
            switch (extension.ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".mp4": return "video/mp4";
                case ".pdf": return "application/pdf";
                case ".zip": return "application/zip";
                case ".txt": return "text/plain";
                default: return "application/octet-stream";
            }
        }

        private sealed class Link
        {
            internal long Id;
            internal int Port;
            internal bool DirectSupported, Direct, SupportsPause, Pipeline, Priority, BatchStream;
            internal string Phone, Pc;
            internal bool Capable;
            internal bool Small => WriteBlock != null;
            internal int BlockSize => !Small ? TransferMessage.BlockSize : Pipeline ? 16 * 1024 : 8 * 1024;
            internal Func<byte[], CancellationToken, bool> WriteBlock;
            internal readonly List<(TransferMessage Message, Item Key, Item Existing)> SmallOffers = new List<(TransferMessage, Item, Item)>();
            internal Func<byte[], int> Queue;
            internal Action Drop;
        }

        private sealed class Item
        {
            internal Link Link;
            internal bool Boundary, WaitingAccept, Checkpointing;
            internal Action Resume;
            internal string Id, Batch, Name, Mime, Source, Prefix, Token, Digest, Published;
            internal IDisposable TemporarySource;
            internal int Count, Index;
            internal bool Inbound, Clipboard, Seekable, Offered, Busy, DataFinished, Publishing, CancelRequested;
            internal long? Size, BatchSize, FinishSize;
            internal readonly long Created = Stopwatch.GetTimestamp();
            internal long Offset, Written, Expires, Ended;
            internal long SmallOfferPath, TurboPath;
            internal CancellationTokenSource SmallWriter;
            internal bool SmallAccepted, Omitted;
            internal volatile bool PeerAudioActive;
            internal TransferPhase Phase;
            internal UiErrorCode Error;
            internal DateTime Stamp;
            internal byte[] Content;
            internal MemoryStream ClipSink;
            internal string DirectoryPath, PublishedIdentity;
            internal DesktopReceiveFile Stage;
            internal TcpClient Socket;
            internal bool RecordDeleted, UserPaused;
            internal bool CanPause => !Inbound && !Clipboard && !CancelRequested && Phase == TransferPhase.IN_PROGRESS
                && Link != null && (Link.Small || Link.SupportsPause) && (Size == null || Written < Size);
            internal bool Terminal => TransferState.IsTerminalPhase(Phase);
            internal Link CheckingOn;
            private Link _sampledLink;
            private long _sampleTime, _sampleBytes, _rate;

            internal TransferState View()
            {
                var active = Phase == TransferPhase.IN_PROGRESS ? Link : null;
                bool checking = active != null && (active == CheckingOn || Checkpointing);
                var sampleLink = checking || UserPaused ? null : active;
                long now = Stopwatch.GetTimestamp();
                if (sampleLink == null || sampleLink != _sampledLink || Offset < _sampleBytes) {
                    _rate = 0;
                    _sampleBytes = Offset;
                    _sampleTime = now;
                    _sampledLink = sampleLink;
                } else if (now - _sampleTime >= Stopwatch.Frequency) {
                    _rate = (long)((Offset - _sampleBytes) * (double)Stopwatch.Frequency / (now - _sampleTime));
                    _sampleBytes = Offset;
                    _sampleTime = now;
                }
                return new TransferState {
                    TransportLabel = active == null ? null : active.Small ? "蓝牙" : active.Direct ? "无线直连" : "局域网",
                    Establishing = TurboPath != 0 && !Terminal, Verifying = Publishing,
                    BytesPerSecond = _rate, CheckingPrefix = checking, CanPause = CanPause,
                    UserPaused = UserPaused && active != null && (Inbound || CanPause),
                    Id = Id, OperationId = Batch, DisplayName = Name, IsClipboard = Clipboard,
                    Direction = Inbound ? TransferDirection.INBOUND : TransferDirection.OUTBOUND,
                    BytesTransferred = Offset, TotalBytes = Size, Phase = Phase, Reason = Error, CanCancel = !Terminal && !Publishing
                };
            }
        }
    }
}
