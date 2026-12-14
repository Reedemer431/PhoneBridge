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
    internal sealed partial class DesktopTransfer : ILanTransfers, IDisposable
    {
        private const long ClipLimit = 64L * 1024 * 1024;
        private const long SmallTransferLimit = 5L * 1024 * 1024;
        private readonly object _gate = new object();
        private readonly string _binding;
        private readonly int _port;
        private readonly Func<string> _receiveDirectory;
        private readonly Func<string, byte[], UiErrorCode> _clipboard;
        private readonly Action _changed;
        private readonly Action<string, UiCommandResult> _terminal;
        private readonly Action<TransferState> _receivedFile;
        internal DesktopPreferences Preferences { get; set; }
        private string Destination(Item key, bool pin = false) =>
            Preferences?.Route(_binding, key.Batch, key.Id, pin) ?? _receiveDirectory();

        internal Action LargeBatch { get; set; }
        internal Func<bool> AudioActive { get; set; }
        private readonly List<Item> _items = new List<Item>();
        private readonly Dictionary<long, Link> _links = new Dictionary<long, Link>();
        private Link HighSpeed => _links.Values.FirstOrDefault(link => !link.Small && link.Capable);
        private Link Bluetooth => _links.Values.FirstOrDefault(link => link.Small && link.Capable);
        private Link RouteFor(long? size) => size.HasValue && size <= SmallTransferLimit
            ? Bluetooth ?? HighSpeed : HighSpeed;
        private Item _inbound, _outbound;
        private bool _closed;

        internal Action<bool> PublicationBoundary { get; set; }

        internal DesktopTransfer(string binding, int port, Func<string> receiveDirectory, Func<string, byte[], UiErrorCode> clipboard,
            Action changed, Action<string, UiCommandResult> terminal, Action<TransferState> receivedFile)
        {
            _binding = binding; _port = port; _receiveDirectory = receiveDirectory; _clipboard = clipboard; _changed = changed;
            _terminal = terminal; _receivedFile = receivedFile;
            try { DesktopReceiveFile.SweepExpired(_receiveDirectory(), _binding); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal IList<TransferState> Snapshot()
        {
            lock (_gate) return _items.Where(x => !x.RecordDeleted).Select(x => x.View()).ToList();
        }

        internal bool HasPending()
        { lock (_gate) return _items.Any(item => !item.Terminal); }

        internal bool HasPaused()
        { lock (_gate) return _items.Any(item => item.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY); }

        internal UiCommandResult CanSend()
        {
            lock (_gate) return _closed ? Failure(UiErrorCode.SESSION_MISMATCH) : _links.Count == 0
                ? Failure(UiErrorCode.LINK_UNAVAILABLE) : HighSpeed == null && Bluetooth == null ? Failure(UiErrorCode.UNSUPPORTED_FEATURE) : null;
        }

        internal UiCommandResult Files(string[] paths, IDisposable temporarySource = null)
        {
            var blocked = CanSend();
            if (blocked != null) return blocked;
            if (paths == null || paths.Length == 0 || paths.Length > 64) return Failure(UiErrorCode.INVALID_ARGUMENT);
            try {
                var items = paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => {
                    var file = new FileInfo(path);
                    return new Item { Name = DesktopReceiveFile.SafeName(file.Name), Mime = MimeFor(file.Extension),
                        Source = file.FullName, Size = file.Length, Stamp = file.LastWriteTimeUtc, Seekable = true };
                }).ToList();
                if (temporarySource != null) items.Single().TemporarySource = temporarySource;
                return Enqueue(items);
            } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) {
                return Failure(UiErrorCode.SOURCE_RESELECT_REQUIRED);
            }
        }

        internal UiCommandResult Clipboard(string mime, byte[] data)
        {
            if (data.Length == 0) return Failure(UiErrorCode.CLIPBOARD_EMPTY);
            return Enqueue(new List<Item> { new Item { Clipboard = true, Content = data, Size = data.Length,
                Name = mime == "image/png" ? "图片" : "文本", Mime = mime } });
        }

        private UiCommandResult Enqueue(List<Item> items)
        {
            lock (_gate)
            {
                var blocked = CanSend();
                if (blocked != null) return blocked;
                if (_items.Count(x => !x.Terminal) + items.Count > 64) return Failure(UiErrorCode.QUEUE_FULL);
                long total;
                try { total = items.Sum(x => x.Size.Value); }
                catch (OverflowException) { return Failure(UiErrorCode.INVALID_ARGUMENT); }
                bool paused = RouteFor(total) == null;
                if (paused && (Bluetooth?.DirectSupported != true || LargeBatch == null)) return Failure(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED);
                if (items[0].Clipboard && total > ClipLimit) return Failure(UiErrorCode.INVALID_ARGUMENT);
                string batch = Guid.NewGuid().ToString("D");
                for (int i = 0; i < items.Count; i++) {
                    var item = items[i];
                    item.Id = Guid.NewGuid().ToString("D"); item.Batch = batch; item.BatchSize = total;
                    item.Index = i; item.Count = items.Count;
                    if (paused) { item.Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY; item.Error = UiErrorCode.LAN_REQUIRED; }
                    Add(item);
                }
                Pump();
                _changed();
                if (paused) LargeBatch();
                return UiCommandResult.Ok(batch, "正在发送");
            }
        }

        public void Ready(long path, WireHeader hello, Func<byte[], int> queue, Action drop, Func<byte[], bool> writeBlock = null, int? port = null)
        {
            lock (_gate)
            {
                if (_closed || _links.ContainsKey(path)) return;
                _links.Add(path, new Link { Id = path, Phone = hello.SenderEpoch, Pc = hello.ReceiverEpoch, Queue = queue, Drop = drop,
                    WriteBlock = writeBlock, Direct = port.HasValue, Port = port ?? _port,
                    SupportsPause = hello.Capabilities?.Contains("LAN_PAUSE_V1") == true,
                    DirectSupported = hello.Capabilities?.Contains(DesktopDirect.Capability) == true,
                    Capable = hello.Capabilities?.Contains(writeBlock == null ?
                        "LAN_TRANSFER" : "RFCOMM_SMALL_TRANSFER") == true });
                MarkLargeBatchesPaused();
                Pump();
                _changed();
            }
        }

        public void Disconnected(long path)
        {
            lock (_gate)
            {
                if (!_links.Remove(path)) return;
                if (_inbound?.Link?.Id == path) _inbound = null;
                if (_outbound?.Link?.Id == path) _outbound = null;
                foreach (var item in _items.Where(x => !x.Terminal && x.Link?.Id == path).ToList())
                {
                    item.Link = null;
                    Revoke(item);
                    item.SmallAccepted = false;
                    item.SmallOfferPath = 0;
                    if (item.Publishing) continue;
                    if (item.Clipboard && item.Phase == TransferPhase.IN_PROGRESS) End(item, TransferPhase.FAILED, UiErrorCode.LINK_UNAVAILABLE);
                    else if (item.Phase == TransferPhase.IN_PROGRESS || item.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY) {
                        item.Phase = TransferPhase.PAUSED_DISCONNECTED;
                        item.Error = UiErrorCode.LINK_UNAVAILABLE;
                        if (item.Inbound) {
                            item.Offset = item.Written;
                            try { item.Stage?.Prefix(); }
                            catch (IOException) { End(item, TransferPhase.FAILED, UiErrorCode.PLATFORM_ERROR); }
                        }
                    }
                }
                MarkLargeBatchesPaused();
                Pump();
                System.Threading.Monitor.PulseAll(_gate);
                _changed();
            }
        }

        private void MarkLargeBatchesPaused()
        {
            if (HighSpeed != null || Bluetooth == null) return;
            foreach (var item in _items.Where(x => x.Link == null && !x.Terminal && !x.Publishing && !SmallEligible(x)))
            {
                item.Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY;
                item.Error = UiErrorCode.LAN_REQUIRED;
            }
        }

        private void Pump()
        {
            if (_closed || _outbound != null) return;
            var item = _items.FirstOrDefault(x => !x.Inbound && !x.Terminal && !x.Busy && RouteFor(x.BatchSize) != null);
            if (item == null) return;
            var link = item.Link ?? RouteFor(item.BatchSize);
            item.Link = link;
            _outbound = item; item.Phase = TransferPhase.IN_PROGRESS; item.Error = UiErrorCode.NONE;
            if (link.Small && item.SmallAccepted) StartSmallSend(item);
            else if (item.Offered && item.SmallOfferPath != link.Id) Send(item, "TRANSFER_QUERY");
            else if (item.SmallOfferPath != link.Id) Offer(item);
        }

        private void Offer(Item item)
        {
            var link = item.Link;
            if (!link.Small) { SendOffer(item); return; }
            foreach (var part in _items.Where(x => !x.Inbound && x.Batch == item.Batch && x.SmallOfferPath != link.Id))
            {
                part.Link = link;
                part.SmallOfferPath = link.Id;
                SendOffer(part);
            }
        }

        private static bool SmallEligible(Item item) => item.BatchSize.HasValue && item.BatchSize <= SmallTransferLimit;

        private void SendOffer(Item item)
        {
            item.Offered = true;
            var fields = new List<(string, object)> { ("itemIndex", item.Index), ("itemCount", item.Count),
                ("kind", item.Clipboard ? "CLIPBOARD" : "FILE"), ("mimeType", item.Mime), ("totalBytes", item.Size),
                ("batchTotalBytes", item.BatchSize), ("seekable", item.Seekable) };
            if (!item.Clipboard) fields.Add(("displayName", item.Name));
            Send(item, "OFFER", fields.ToArray());
        }

        public void Receive(long path, byte[] frame)
        {
            lock (_gate)
            {
                if (!_links.TryGetValue(path, out var link) || !link.Capable || _closed) return;
                var msg = TransferMessage.Read(frame);
                var key = new Item { Id = msg.Text("transferId"), Batch = msg.Text("batchId"), Link = link };
                var item = _items.FirstOrDefault(x => x.Id == key.Id && x.Batch == key.Batch);
                if (item?.Link != null && item.Link != link && !item.Terminal) return;
                if (item?.Terminal == true) item.Link = link;
                try
                {
                    switch (msg.Text("type"))
                    {
                        case "OFFER":
                            if (link.Small) CollectSmallOffer(msg, key, item);
                            else AcceptOffer(msg, key, item);
                            break;
                        case "ACCEPT":
                            if (item == null || item.Inbound || item.Terminal || item.Busy || item.Token != null ||
                                (link.Small ? item.SmallOfferPath != path || item.SmallAccepted : item != _outbound)) break;
                            long offset = msg.Size("offset").Value;
                            if (offset < 0 || offset > item.Size || offset > 0 && !item.Seekable) throw new InvalidDataException();
                            item.Offset = offset;
                            item.Prefix = msg.Text("prefixSha256");
                            if (link.Small) { item.SmallAccepted = true; if (item == _outbound) StartSmallSend(item); }
                            else if (item.Size == 0) Finish(item, TransferMessage.Hash(Stream.Null, 0));
                            else Grant(item);
                            break;
                        case "PROGRESS":
                            if (item != null && item == _outbound && msg.Size("offset") is long n &&
                                n > item.Offset && n <= item.Written && (!link.Small || n == item.Written)) {
                                item.Offset = n;
                                System.Threading.Monitor.PulseAll(_gate);
                                _changed();
                            }
                            break;
                        case "FINISH":
                            if (item?.Inbound != true) break;
                            if (item.Phase == TransferPhase.COMPLETED) { Committed(item); break; }
                            if (item == _inbound || (link.Small && item.SmallAccepted && _inbound == null))
                            {
                                _inbound = item;
                                item.FinishSize = msg.Size("sizeBytes"); item.Digest = msg.Text("sha256"); CompleteReceive(item);
                            }
                            break;
                        case "COMMITTED":
                            if (item != null && item == _outbound) {
                                bool match = item.Digest != null && msg.Size("sizeBytes") == item.Written && msg.Text("sha256") == item.Digest;
                                End(item, match ? TransferPhase.COMPLETED : TransferPhase.FAILED, match ? UiErrorCode.NONE : UiErrorCode.HASH_MISMATCH);
                            }
                            break;
                        case "TRANSFER_QUERY":
                            AnswerQuery(item, key);
                            break;
                        case "TRANSFER_STATUS":
                            if (item == null || item != _outbound) break;
                            if (item.CancelRequested && msg.Text("status") != "CANCELED") { Send(item, "CANCEL", ("body", Body(UiErrorCode.CANCELED))); break; }
                            switch (msg.Text("status")) {
                                case "PENDING": case "UNKNOWN": Offer(item); break;
                                case "CANCELED": End(item, TransferPhase.CANCELED, UiErrorCode.CANCELED); break;
                                case "FAILED": End(item, TransferPhase.FAILED, Parse(msg.Error)); break;
                            }
                            break;
                        case "REJECT": case "CANCEL":
                            if (msg.Text("type") == "CANCEL" && item == null && key.Id != null &&
                                Parse(msg.Error) == UiErrorCode.CANCELED)
                            {
                                if (!RestoreReceipt(key))
                                {
                                    DesktopReceiveFile.DiscardPending(Destination(key), _binding, key.Batch, key.Id);
                                    Send(key, "TRANSFER_STATUS", ("status", "CANCELED"));
                                }
                                break;
                            }
                            foreach (var affected in _items.Where(x => x.Batch == key.Batch && (key.Id == null || x.Id == key.Id) &&
                                (x.Link == null || x.Link == link || x.Terminal)).ToList())
                            {
                                affected.Link = link;
                                if (affected.Inbound && affected.Phase == TransferPhase.COMPLETED) { Committed(affected); continue; }
                                if (affected.Terminal || affected.Publishing) continue;
                                var error = Parse(msg.Error);
                                End(affected, error == UiErrorCode.CANCELED ? TransferPhase.CANCELED : TransferPhase.FAILED, error);
                                if (affected.Inbound && error == UiErrorCode.CANCELED) Send(affected, "TRANSFER_STATUS", ("status", "CANCELED"));
                            }
                            break;
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is OverflowException)
                {
                    if (item != null && !item.Terminal) Fail(item, FileError(e));
                    else if (msg.Text("type") == "OFFER") Send(key, "REJECT", ("body", Body(FileError(e))));
                }
            }
        }

        private void AcceptOffer(TransferMessage msg, Item key, Item item, bool small = false)
        {
            if (item != null && !item.Inbound) throw new InvalidDataException();
            if (item?.Phase == TransferPhase.COMPLETED) { Committed(item); return; }
            if (item == null && RestoreReceipt(key)) return;
            if ((_inbound != null && (_inbound != item || !msg.Flag("restart"))) ||
                _items.Any(x => x.Inbound && !x.Terminal && x.SmallAccepted && x.Link != key.Link) ||
                item?.Terminal == true || item?.Busy == true || item?.Publishing == true) {
                Send(key, "REJECT", ("body", Body(item?.Phase == TransferPhase.CANCELED ? UiErrorCode.CANCELED : UiErrorCode.QUEUE_FULL)));
                return;
            }
            bool clip = msg.Text("kind") == "CLIPBOARD";
            long? size = msg.Size("totalBytes");
            if (size < 0 || (clip && size > ClipLimit)) throw new InvalidDataException();
            string directory = clip ? null : item?.DirectoryPath ?? Destination(key, true);
            if (!clip && size.HasValue) DesktopReceiveFile.CheckSpace(directory, Math.Max(0, size.Value - (item?.Offset ?? 0)));
            var mime = msg.Text("mimeType");
            var name = clip ? (mime == "image/png" ? "图片" : "文本") : DesktopReceiveFile.SafeName(msg.Text("displayName"));
            if (item == null)
            {
                item = key; item.Inbound = true; item.Clipboard = clip; item.Name = name; item.Mime = mime; item.Size = size;
                item.Index = checked((int)msg.Size("itemIndex").Value); item.Count = checked((int)msg.Size("itemCount").Value);
                item.BatchSize = msg.Size("batchTotalBytes"); item.Seekable = msg.Flag("seekable");
                if (clip) item.ClipSink = new MemoryStream();
                else {
                    item.DirectoryPath = directory;
                    item.Stage = new DesktopReceiveFile(directory, Guid.Parse(item.Id), name, _binding, item.Batch);
                    item.Offset = item.Stage.Length;
                }
                Add(item);
            }
            else if (item.Name != name || item.Mime != mime || item.Size != size || item.Seekable != msg.Flag("seekable") ||
                item.Index != msg.Size("itemIndex") || item.Count != msg.Size("itemCount") || item.BatchSize != msg.Size("batchTotalBytes"))
                throw new InvalidDataException();
            if (msg.Flag("restart") && item.Stage != null) { item.Stage.Restart(); item.Offset = 0; }
            item.Link = key.Link;
            item.Written = item.Offset; item.FinishSize = null; item.DataFinished = size == item.Offset;
            item.Phase = TransferPhase.IN_PROGRESS; item.Error = UiErrorCode.NONE;
            if (small) item.SmallAccepted = true;
            else _inbound = item;
            if (item.Offset == 0) Send(item, "ACCEPT", ("offset", 0));
            else Send(item, "ACCEPT", ("offset", item.Offset), ("prefixSha256", item.Stage.Prefix()));
            if (!small && size != 0) Grant(item);
            _changed();
        }

        private void AnswerQuery(Item item, Item key)
        {
            if (item?.Inbound == true && item.Phase == TransferPhase.COMPLETED) { Committed(item); return; }
            if (item == null && RestoreReceipt(key)) return;
            if (item?.Phase == TransferPhase.FAILED) Send(key, "TRANSFER_STATUS", ("status", "FAILED"), ("body", Body(item.Error)));
            else Send(key, "TRANSFER_STATUS", ("status", item == null ?
                (DesktopReceiveFile.HasCheckpoint(Destination(key), _binding, key.Batch, key.Id) ? "PENDING" : "UNKNOWN") :
                item.Phase == TransferPhase.CANCELED ? "CANCELED" : "PENDING"));
        }

        private void CollectSmallOffer(TransferMessage message, Item key, Item existing)
        {
            var count = message.Size("itemCount");
            var index = message.Size("itemIndex");
            var size = message.Size("totalBytes");
            var total = message.Size("batchTotalBytes");
            var link = key.Link;
            var pending = link.SmallOffers;
            bool overLimit = size > SmallTransferLimit || total > SmallTransferLimit;
            if (overLimit || size == null || total == null || size > total || count < 1 || count > 64 || index < 0 || index >= count)
            {
                pending.Clear();
                RejectSmallBatch(key, overLimit ? UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED : UiErrorCode.INVALID_FRAME);
                return;
            }
            if (pending.Count > 0 && pending[0].Key.Batch != key.Batch ||
                _items.Any(x => x.Inbound && !x.Terminal && x.SmallAccepted && x.Batch != key.Batch))
            {
                RejectSmallBatch(key, UiErrorCode.QUEUE_FULL);
                return;
            }
            if (pending.Any(x => x.Message.Size("itemCount") != count || x.Message.Size("batchTotalBytes") != total ||
                x.Key.Id == key.Id || x.Message.Size("itemIndex") == index))
            {
                pending.Clear();
                RejectSmallBatch(key, UiErrorCode.INVALID_FRAME);
                return;
            }
            pending.Add((message, key, existing));
            if (pending.Count != count) return;
            var offers = pending.ToArray();
            pending.Clear();
            if (offers.Sum(x => x.Message.Size("totalBytes").Value) != total)
            {
                RejectSmallBatch(key, UiErrorCode.INVALID_FRAME);
                return;
            }
            try
            {
                foreach (var offer in offers.OrderBy(x => x.Message.Size("itemIndex")))
                    AcceptOffer(offer.Message, offer.Key, offer.Existing, small: true);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            {
                var reason = FileError(error);
                RejectSmallBatch(key, reason);
                foreach (var part in _items.Where(x => x.Inbound && x.Batch == key.Batch && !x.Terminal).ToList())
                    End(part, TransferPhase.FAILED, reason);
            }
        }

        private void RejectSmallBatch(Item key, UiErrorCode error) =>
            Send(new Item { Batch = key.Batch, Link = key.Link }, "REJECT", ("body", Body(error)));

        private bool RestoreReceipt(Item key)
        {
            if (!DesktopReceiveFile.TryReceipt(Destination(key), _binding, key.Batch, key.Id, out var result)) return false;
            key.Inbound = true; key.Name = Path.GetFileName(result.Path); key.Published = result.Path;
            key.PublishedIdentity = DesktopReceiveFile.Identity(result.Path);
            key.Size = key.Offset = key.Written = result.Size; key.Digest = result.Digest;
            key.Phase = TransferPhase.COMPLETED;
            Add(key); _changed(); Committed(key);
            return true;
        }
    }
}
