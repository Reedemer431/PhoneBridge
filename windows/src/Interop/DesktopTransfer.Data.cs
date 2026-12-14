using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    internal sealed partial class DesktopTransfer
    {
        private void Grant(Item item)
        {
            var token = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(token);
            item.Token = PairFrame.Hex(token);
            item.Expires = Stopwatch.GetTimestamp() + 30L * Stopwatch.Frequency;
            Send(item, "DATA_GRANT", ("port", item.Link.Port), ("token", item.Token), ("ttlSeconds", 30));
        }

        public void RunData(TcpClient socket, Stream stream, byte[] first)
        {
            Item item;
            Link path;
            try
            {
                var msg = TransferMessage.Read(first);
                lock (_gate)
                {
                    if (_closed || msg.Size("v") != 1 || msg.Text("bindingId") != _binding) return;
                    item = new[] { _inbound, _outbound }.FirstOrDefault(x => x != null &&
                        x.Id == msg.Text("transferId") && x.Batch == msg.Text("batchId") && x.Token != null &&
                        Stopwatch.GetTimestamp() < x.Expires && SameToken(x.Token, msg.Text("token")));
                    path = item?.Link;
                    if (path?.Capable != true || path.Small || !_links.ContainsKey(path.Id) ||
                        path.Port != ((System.Net.IPEndPoint)socket.Client.LocalEndPoint).Port ||
                        msg.Text("senderEpoch") != path.Phone || msg.Text("receiverEpoch") != path.Pc) return;
                    item.Token = null; item.Socket = socket; item.Busy = true;
                }
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is IOException) { return; }
            try
            {
                stream.ReadTimeout = stream.WriteTimeout = 30000;
                var ack = Envelope(path, item, "DATA_OPEN_OK");
                stream.Write(ack, 0, ack.Length);
                if (item.Inbound) ReadData(path, item, stream);
                else WriteData(path, item, stream);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is InvalidOperationException || error is SocketException)
            {
                lock (_gate)
                {
                    if (Current(path, item)) {
                        if (error is SocketException || error is EndOfStreamException || error is ObjectDisposedException ||
                            error is IOException io && io.InnerException is SocketException) path.Drop?.Invoke();
                        else Fail(item, FileError(error));
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    item.Busy = false; item.Socket = null;
                    if (_closed || item.Terminal) Cleanup(item);
                    Pump();
                }
            }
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
                var guid = TransferMessage.UuidBytes(item.Id);
                int headerSize = TransferMessage.BlockHeaderSize;
                var frame = new byte[headerSize + (path.Small ? 8192 : TransferMessage.BlockSize)];
                while (true)
                {
                    // Wait only between complete blocks. Never hold the transfer lock during a write.
                    while (true)
                    {
                        bool heartbeat;
                        lock (_gate)
                        {
                            if (!Current(path, item) || item.CancelRequested) return;
                            if (!item.UserPaused || !(path.Small || path.SupportsPause)) break;
                            heartbeat = !path.Small;
                        }
                        if (heartbeat)
                        {
                            TransferMessage.WriteBlockHeader(frame, guid, offset, 0);
                            wire.Write(frame, 0, headerSize);
                        }
                        lock (_gate)
                            if (Current(path, item) && item.UserPaused && !item.CancelRequested)
                                System.Threading.Monitor.Wait(_gate, 2500);
                    }
                    int count = input.Read(frame, headerSize, frame.Length - headerSize);
                    if (count == 0) break;
                    lock (_gate)
                    {
                        if (!Current(path, item) || item.CancelRequested) return;
                        item.Written = checked(offset + count);
                        if (item.Written > item.Size) { Fail(item, UiErrorCode.SOURCE_CHANGED); return; }
                    }
                    TransferMessage.WriteBlockHeader(frame, guid, offset, count);
                    int frameSize = headerSize + count;
                    if (path.Small)
                    {
                        var pendingBlock = new byte[frameSize];
                        Buffer.BlockCopy(frame, 0, pendingBlock, 0, frameSize);
                        if (!path.WriteBlock(pendingBlock)) return;
                        lock (_gate)
                        {
                            long deadline = Stopwatch.GetTimestamp() + 15L * Stopwatch.Frequency;
                            while (Current(path, item) && !item.CancelRequested && item.Offset < item.Written)
                            {
                                if (Stopwatch.GetTimestamp() >= deadline) { path.Drop(); return; }
                                System.Threading.Monitor.Wait(_gate, 100);
                            }
                            if (!Current(path, item) || item.CancelRequested) return;
                        }
                        if (AudioActive?.Invoke() != false) System.Threading.Thread.Sleep(12);
                    }
                    else wire.Write(frame, 0, frameSize);
                    sha.TransformBlock(frame, headerSize, count, null, 0);
                    offset += count;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                string digest = PairFrame.Hex(sha.Hash);
                lock (_gate) if (!Current(path, item) || item.CancelRequested) return;
                // An editor may still write through its existing handle. Verify the streamed bytes before asking the peer to publish.
                bool unchanged = offset == item.Size && (!sharedWrite || MatchesSharedSource(item, input, offset, digest));
                lock (_gate)
                {
                    if (!Current(path, item) || item.CancelRequested) return;
                    if (!unchanged) { Fail(item, UiErrorCode.SOURCE_CHANGED); return; }
                    item.Written = offset;
                    Finish(item, digest);
                }
            }
        }

        private static Stream OpenTransferSource(Item item, out bool sharedWrite)
        {
            sharedWrite = false;
            if (item.Clipboard) return new MemoryStream(item.Content, false);
            const int sharingViolation = unchecked((int)0x80070020);
            try { return new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (IOException error) when (error.HResult == sharingViolation)
            {
                sharedWrite = true;
                return new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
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
                var item = _items.FirstOrDefault(x => x.Link == link && x.Inbound && x.SmallAccepted && !x.Terminal && !x.Publishing &&
                    TransferMessage.UuidBytes(x.Id).SequenceEqual(frame.Skip(5).Take(16)));
                if (item == null || (_inbound != null && _inbound != item)) { link.Drop(); return; }
                _inbound = item;
                try
                {
                    var bytes = new byte[8192];
                    int count = TransferMessage.ReadBlock(new MemoryStream(frame, false), new byte[29],
                        TransferMessage.UuidBytes(item.Id), item.Written, bytes);
                    if (item.Written > item.Size.Value - count) { Fail(item, UiErrorCode.INVALID_FRAME); return; }
                    if (item.Clipboard) item.ClipSink.Write(bytes, 0, count);
                    else item.Stage.Write(item.Written, bytes, 0, count);
                    item.Written += count;
                    item.Offset = item.Written;
                    item.DataFinished = item.Written == item.Size;
                    Send(item, "PROGRESS", ("offset", item.Written));
                    _changed();
                    CompleteReceive(item);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
                { Fail(item, FileError(error)); }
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
                int count = TransferMessage.ReadBlock(wire, header, guid, offset, buffer, path.SupportsPause);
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
                    else item.Stage.Write(offset, buffer, 0, count);
                    offset += count;
                    item.Written = offset;
                    if (offset - item.Offset >= 4 * 1024 * 1024)
                    {
                        item.Offset = offset;
                        Send(item, "PROGRESS", ("offset", offset));
                        _changed();
                    }
                    if (item.Size == offset) break;
                }
            }
            lock (_gate)
            {
                if (!Current(path, item)) return;
                item.Offset = offset;
                item.DataFinished = true;
                Send(item, "PROGRESS", ("offset", offset));
                CompleteReceive(item);
            }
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
            item.Phase = phase; item.Error = code;
            if (phase == TransferPhase.COMPLETED) item.Offset = item.Written;
            Revoke(item);
            if (!item.Busy && !item.Publishing) Cleanup(item);
            if (_inbound == item) _inbound = null;
            if (_outbound == item) _outbound = null;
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
            var old = _items.FirstOrDefault(x => x.Terminal && !x.Inbound && _items.All(y => y.Batch != x.Batch || y.Terminal));
            if (old != null) _items.Remove(old);
        }

        private static void Revoke(Item item) { item.Token = null; item.Socket?.Close(); }
        private static void Cleanup(Item item)
        {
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
            internal bool DirectSupported, Direct, SupportsPause;
            internal string Phone, Pc;
            internal bool Capable;
            internal bool Small => WriteBlock != null;
            internal Func<byte[], bool> WriteBlock;
            internal readonly List<(TransferMessage Message, Item Key, Item Existing)> SmallOffers = new List<(TransferMessage, Item, Item)>();
            internal Func<byte[], int> Queue;
            internal Action Drop;
        }

        private sealed class Item
        {
            internal Link Link;
            internal string Id, Batch, Name, Mime, Source, Prefix, Token, Digest, Published;
            internal IDisposable TemporarySource;
            internal int Count, Index;
            internal bool Inbound, Clipboard, Seekable, Offered, Busy, DataFinished, Publishing, CancelRequested;
            internal long? Size, BatchSize, FinishSize;
            internal long Offset, Written, Expires;
            internal long SmallOfferPath;
            internal bool SmallAccepted;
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
                bool checking = active != null && active == CheckingOn;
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
