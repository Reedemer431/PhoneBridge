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
    internal sealed partial class DesktopTransfer : ILanTransfers, IDisposable
    {
        private const long ClipLimit = 64L * 1024 * 1024;
        private const long SmallTransferLimit = 5L * 1024 * 1024;
        private const int TurboDirectThreshold = 256 * 1024;
        private const int TurboWaitMs = DesktopDirect.TurboWaitMs;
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

        internal Action DirectUsed { get; set; }
        internal Action LargeBatch { get; set; }
        internal Func<int> TurboBudget { get; set; }
        internal Action<long> TurboBatch { get; set; }
        internal Func<bool> AudioActive { get; set; }
        private readonly List<Item> _items = new List<Item>();
        private readonly Dictionary<long, Link> _links = new Dictionary<long, Link>();
        private Link HighSpeed => _links.Values.FirstOrDefault(link => !link.Small && link.Capable);
        private Link Bluetooth => _links.Values.FirstOrDefault(link => link.Small && link.Capable);
        private Link RouteFor(long? size) => HighSpeed ?? (size.HasValue && size.Value <= SmallTransferLimit ? Bluetooth : null);
        // Guarded by _gate. Slots are occupied from OFFER/QUERY through the terminal receipt.
        private readonly HashSet<Item> _inbound = new HashSet<Item>();
        private readonly HashSet<Item> _outbound = new HashSet<Item>();

        internal static int Priority(bool clipboard, long? total) =>
            clipboard || total < TurboDirectThreshold ? 1 : total <= SmallTransferLimit ? 2 : 3;

        private static bool CanShare(Item active, Link link, string batch, int rank) =>
            link.Priority && active.Link == link && active.Batch != batch &&
            (Priority(active.Clipboard, active.BatchSize) == 3) != (rank == 3);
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
            lock (_gate)
            {
                var groups = _items.Where(x => !x.Omitted).ToLookup(x => (x.Inbound, x.Batch));
                return _items.Where(x => !x.RecordDeleted).Select(item =>
                {
                    var view = item.View();
                    if (item.Count < 2 || item.Omitted) return view;
                    var parts = groups[(item.Inbound, item.Batch)];
                    bool done = parts.Count() == item.Count && parts.All(x => x.Terminal);
                    if (!done && item.Phase != TransferPhase.IN_PROGRESS ||
                        done && parts.OrderByDescending(x => x.Ended).First() != item) return view;
                    view.BatchCount = item.Count;
                    view.BatchCompleted = parts.Count(x => x.Phase == TransferPhase.COMPLETED);
                    view.BatchBytes = parts.Aggregate(0L, (n, x) => n + Math.Min(long.MaxValue - n, x.Offset));
                    view.BatchTotal = item.BatchSize;
                    if (done) view.BatchElapsedMs = (long)((parts.Max(x => x.Ended) - parts.Min(x => x.Created))
                        * 1000.0 / Stopwatch.Frequency);
                    return view;
                }).ToList();
            }
        }

        internal bool HasPending()
        { lock (_gate) return _items.Any(item => !item.Terminal); }

        internal bool HasDirectWork()
        { lock (_gate) return _items.Any(item => !item.Terminal && item.Link?.Direct == true); }

        internal bool HasPaused()
        {
            // Keep the recovery window while both radios are down. The coordinator
            // still needs a freshly negotiated RFCOMM path before it can invite.
            lock (_gate) return HighSpeed == null && _items.Any(item => !item.CancelRequested &&
                !item.UserPaused && !item.Terminal && !item.Publishing && !SmallEligible(item) &&
                (item.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY || item.Phase == TransferPhase.PAUSED_DISCONNECTED));
        }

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
            long turboPath = 0;
            bool paused;
            string batch;
            lock (_gate)
            {
                var blocked = CanSend();
                if (blocked != null) return blocked;
                if (_items.Count(x => !x.Inbound && !x.Terminal) + items.Count > 128) return Failure(UiErrorCode.QUEUE_FULL);
                long total;
                try { total = items.Sum(x => x.Size.Value); }
                catch (OverflowException) { return Failure(UiErrorCode.INVALID_ARGUMENT); }
                paused = RouteFor(total) == null;
                if (paused && (Bluetooth?.DirectSupported != true || LargeBatch == null)) return Failure(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED);
                if (items[0].Clipboard && total > ClipLimit) return Failure(UiErrorCode.INVALID_ARGUMENT);
                if (HighSpeed == null && total >= TurboDirectThreshold && total <= SmallTransferLimit &&
                    Bluetooth?.DirectSupported == true && TurboBatch != null)
                    turboPath = Bluetooth.Id;
                batch = Guid.NewGuid().ToString("D");
                for (int i = 0; i < items.Count; i++) {
                    var item = items[i];
                    item.Id = Guid.NewGuid().ToString("D"); item.Batch = batch; item.BatchSize = total;
                    item.Index = i; item.Count = items.Count;
                    item.TurboPath = turboPath;
                    if (paused) { item.Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY; item.Error = UiErrorCode.LAN_REQUIRED; }
                    Add(item);
                }
                Pump();
                _changed();
            }
            if (paused) LargeBatch();
            if (turboPath != 0)
            {
                int remaining = TurboBudget?.Invoke() ?? TurboWaitMs;
                TurboBatch(turboPath);
                _ = ExpireTurbo(turboPath, batch, remaining);
            }
            return UiCommandResult.Ok(batch, "正在发送");
        }

        private async Task ExpireTurbo(long path, string batch, int remaining)
        {
            await Task.Delay(remaining).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed || !_links.ContainsKey(path)) return;
                ReleaseTurbo(path, batch);
            }
        }

        internal bool WaitingForTurbo(long path)
        {
            lock (_gate) return !_closed && _items.Any(item => !item.Terminal && item.TurboPath == path);
        }

        internal void FallBack(long path)
        {
            lock (_gate)
                if (!_closed && path != 0) ReleaseTurbo(path, null);
        }

        private void ReleaseTurbo(long path, string batch)
        {
            bool released = false;
            foreach (var item in _items)
                if (item.TurboPath == path && (batch == null || batch == item.Batch))
                {
                    item.TurboPath = 0;
                    released = true;
                }
            if (!released) return;
            Pump();
            _changed();
        }

        internal void Ready(long path, WireHeader hello, Func<byte[], int> queue, Action drop, Func<byte[], bool> writeBlock = null, int? port = null) =>
            Ready(path, hello, queue, drop, writeBlock == null ? null :
                new Func<byte[], CancellationToken, bool>((block, token) => !token.IsCancellationRequested && writeBlock(block)), port);

        public void Ready(long path, WireHeader hello, Func<byte[], int> queue, Action drop,
            Func<byte[], CancellationToken, bool> writeBlock, int? port = null)
        {
            lock (_gate)
            {
                if (_closed || _links.ContainsKey(path)) return;
                _links.Add(path, new Link { Id = path, Phone = hello.SenderEpoch, Pc = hello.ReceiverEpoch, Queue = queue, Drop = drop,
                    WriteBlock = writeBlock, Direct = port.HasValue, Port = port ?? _port,
                    BatchStream = writeBlock == null && hello.Capabilities?.Contains("LAN_BATCH_STREAM_V1") == true,
                    Priority = writeBlock == null && hello.Capabilities?.Contains("LAN_PRIORITY_V1") == true,
                    SupportsPause = hello.Capabilities?.Contains("LAN_PAUSE_V1") == true,
                    Pipeline = writeBlock != null && hello.Capabilities?.Contains("RFCOMM_PIPELINE_V1") == true,
                    DirectSupported = hello.Capabilities?.Contains(DesktopDirect.Capability) == true,
                    Capable = hello.Capabilities?.Contains(writeBlock == null ?
                        "LAN_TRANSFER" : "RFCOMM_SMALL_TRANSFER") == true });
                if (HighSpeed != null)
                    foreach (var item in _items) item.TurboPath = 0;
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
                foreach (var pending in _items.Where(x => x.TurboPath == path))
                    pending.TurboPath = 0;
                CloseIdle(x => x.Link?.Id == path);
                _inbound.RemoveWhere(x => x.Link?.Id == path);
                _outbound.RemoveWhere(x => x.Link?.Id == path);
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
                            item.Resume = null;
                            if (item.Stage != null) Checkpoint(item);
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
            while (!_closed && _outbound.Count < 2)
            {
                // Drain a declared RFCOMM batch before considering any independent batch.
                // A reconnect must also wait for the previous writer of this batch to exit.
                var item = _items.Where(x => !x.Inbound && !x.Terminal && !x.Busy && x.TurboPath == 0 &&
                        !_outbound.Contains(x) && (x.Link == null ? RouteFor(x.BatchSize) != null : _links.ContainsKey(x.Link.Id)) &&
                        !_items.Any(peer => peer.Batch == x.Batch && peer.Busy && !peer.Terminal) &&
                        _outbound.All(active => CanShare(active, x.Link ?? RouteFor(x.BatchSize),
                            x.Batch, Priority(x.Clipboard, x.BatchSize))))
                    .OrderBy(x => x.SmallOfferPath != 0 || _idle.Values.Any(prev => !prev.Inbound && prev.Batch == x.Batch)
                        ? 0 : Priority(x.Clipboard, x.BatchSize))
                    .FirstOrDefault();
                if (item == null) return;
                var link = item.Link ?? RouteFor(item.BatchSize);
                item.Link = link;
                if (link.Direct) DirectUsed?.Invoke();
                if (link.BatchStream) CloseIdle(x => !x.Inbound && x.Batch != item.Batch &&
                    !CanShare(x, link, item.Batch, Priority(item.Clipboard, item.BatchSize)));
                _outbound.Add(item);
                item.Phase = TransferPhase.IN_PROGRESS;
                item.Error = UiErrorCode.NONE;
                if (item.CancelRequested && item.SmallOfferPath == link.Id) return;
                if (link.Small && item.SmallAccepted) StartSmallSend(item);
                else if (item.Offered && item.SmallOfferPath != link.Id) Send(item, "TRANSFER_QUERY");
                else if (item.SmallOfferPath != link.Id) Offer(item);
            }
        }

        private void Offer(Item item)
        {
            var link = item.Link;
            // User cancellation during the speculative wait can remove a queued item before
            // any metadata was sent. Never reduce the admission size of an oversized batch.
            if (SmallEligible(item) && !item.Offered && item.Count > 1)
            {
                var batch = _items.Where(x => !x.Inbound && x.Batch == item.Batch).ToList();
                if (batch.Any(x => x.Terminal) && !batch.Any(x => x.Offered))
                {
                    foreach (var part in batch) part.Omitted = part.Terminal;
                    var pending = batch.Where(x => !x.Omitted).ToList();
                    long total = pending.Sum(x => x.Size.Value);
                    for (int i = 0; i < pending.Count; i++)
                    {
                        pending[i].Index = i;
                        pending[i].Count = pending.Count;
                        pending[i].BatchSize = total;
                    }
                }
            }
            if (!link.Small) { SendOffer(item); return; }
            // After any OFFER the receiver checks immutable count, indices and batch size
            // against its checkpoint. Replay the declarations in full, even on LAN -> RFCOMM.
            foreach (var part in _items.Where(x => !x.Inbound && x.Batch == item.Batch && !x.Omitted && x.SmallOfferPath != link.Id))
            {
                part.Link = link;
                part.SmallOfferPath = link.Id;
                SendOffer(part);
            }
        }

        private static bool SmallEligible(Item item) => item.BatchSize.HasValue && item.BatchSize <= SmallTransferLimit;

        private void SendOffer(Item item)
        {
            item.Offered = item.WaitingAccept = true;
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
                            // A canceled sibling can still be part of the original declaration.
                            // Retire its remote staging record without ever reopening its source.
                            if (link.Small && item?.SmallOfferPath == path && !item.Inbound &&
                                (item.Phase == TransferPhase.CANCELED || item.Phase == TransferPhase.FAILED))
                            {
                                Send(item, "CANCEL", ("body", Body(item.Error)));
                                break;
                            }
                            if (item == null || item.Inbound || item.Terminal || item.CancelRequested || item.Busy || item.Token != null || !item.WaitingAccept ||
                                (link.Small ? item.SmallOfferPath != path || item.SmallAccepted : !_outbound.Contains(item))) break;
                            item.WaitingAccept = false;
                            long offset = msg.Size("offset").Value;
                            if (offset < 0 || offset > item.Size || offset > 0 && !item.Seekable) throw new InvalidDataException();
                            item.Written = item.Offset = offset;
                            item.PeerAudioActive = link.Pipeline && msg.Size("windowBlocks") == 2;
                            item.Prefix = msg.Text("prefixSha256");
                            if (link.Small) { item.SmallAccepted = true; if (_outbound.Contains(item)) StartSmallSend(item); }
                            else if (item.Size == 0 && !link.BatchStream) Finish(item, TransferMessage.Hash(Stream.Null, 0));
                            else Grant(item);
                            break;
                        case "PROGRESS":
                            if (item != null && _outbound.Contains(item) && msg.Size("offset") is long n &&
                                n > item.Offset && n <= item.Written && (!link.Small || link.Pipeline || n == item.Written)) {
                                item.Offset = n;
                                item.PeerAudioActive = link.Pipeline && msg.Size("windowBlocks") == 2;
                                System.Threading.Monitor.PulseAll(_gate);
                                _changed();
                            }
                            break;
                        case "FINISH":
                            if (item?.Inbound != true) break;
                            if (item.Phase == TransferPhase.COMPLETED) { Committed(item); break; }
                            if (item.Terminal) break;
                            if (_inbound.Contains(item) || (link.Small && item.SmallAccepted && _inbound.Count == 0))
                            {
                                _inbound.Add(item);
                                item.FinishSize = msg.Size("sizeBytes"); item.Digest = msg.Text("sha256"); CompleteReceive(item);
                            }
                            break;
                        case "COMMITTED":
                            if (item != null && _outbound.Contains(item)) {
                                bool match = item.Digest != null && msg.Size("sizeBytes") == item.Written && msg.Text("sha256") == item.Digest;
                                End(item, match ? TransferPhase.COMPLETED : TransferPhase.FAILED, match ? UiErrorCode.NONE : UiErrorCode.HASH_MISMATCH);
                            }
                            break;
                        case "TRANSFER_QUERY":
                            AnswerQuery(item, key);
                            break;
                        case "TRANSFER_STATUS":
                            // All items are offered together on RFCOMM. Cancellation can be
                            // confirmed for a queued sibling before it becomes the active sender.
                            if (item?.CancelRequested == true && !item.Inbound && !item.Terminal &&
                                item.Link == link && item.Offered &&
                                (msg.Text("status") == "CANCELED" || msg.Text("status") == "UNKNOWN"))
                            {
                                End(item, TransferPhase.CANCELED, UiErrorCode.CANCELED);
                                break;
                            }
                            if (item == null || !_outbound.Contains(item)) break;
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
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException || e is ArgumentException || e is OverflowException)
                {
                    if (item != null && !item.Terminal) Fail(item, FileError(e));
                    else if (msg.Text("type") == "OFFER") Send(key, "REJECT", ("body", Body(FileError(e))));
                }
            }
        }

        private void Checkpoint(Item item)
        {
            if (item.Checkpointing) return;
            item.Checkpointing = true;
            var stage = item.Stage;
            _ = Task.Run(() =>
            {
                string prefix = null;
                long length = 0;
                try
                {
                    lock (stage) { length = stage.Length; prefix = stage.Prefix(); }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException) { }
                lock (_gate)
                {
                    item.Checkpointing = false;
                    if (_closed || item.Terminal) { if (!item.Busy) Cleanup(item); return; }
                    if (prefix == null) { Fail(item, UiErrorCode.PLATFORM_ERROR); return; }
                    item.Written = item.Offset = length;
                    item.Prefix = prefix;
                    ResumeAfterWrite(item);
                }
            });
        }

        private void ResumeAfterWrite(Item item)
        {
            if (item.Busy || item.Checkpointing || item.Terminal || _closed) return;
            var resume = item.Resume;
            item.Resume = null;
            resume?.Invoke();
        }

        private void AcceptOffer(TransferMessage msg, Item key, Item item, bool small = false)
        {
            if (item != null && !item.Inbound) throw new InvalidDataException();
            if (item?.Phase == TransferPhase.COMPLETED) { Committed(item); return; }
            if (item == null && RestoreReceipt(key)) return;
            if (msg.Size("itemCount") > 64 || _items.Any(x => x.Inbound && x.Batch == key.Batch && x != item &&
                (x.Count != msg.Size("itemCount") || x.Index == msg.Size("itemIndex") ||
                 x.BatchSize != msg.Size("batchTotalBytes")))) throw new InvalidDataException();
            bool clip = msg.Text("kind") == "CLIPBOARD";
            int rank = Priority(clip, msg.Size("batchTotalBytes"));
            if ((item == null && _items.Count(x => x.Inbound && !x.Terminal) >= 128) ||
                _inbound.Any(active => !(active == item && msg.Flag("restart")) &&
                    !CanShare(active, key.Link, key.Batch, rank)) ||
                _items.Any(x => x.Inbound && !x.Terminal && x.SmallAccepted && x.Link != key.Link) ||
                item?.Terminal == true || (item?.Busy == true && item.Link != null) || item?.Publishing == true || item?.Resume != null) {
                Send(key, "REJECT", ("body", Body(item?.Phase == TransferPhase.CANCELED ? UiErrorCode.CANCELED : UiErrorCode.QUEUE_FULL)));
                return;
            }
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
            else if (item.Clipboard != clip || item.Name != name || item.Mime != mime || item.Size != size || item.Seekable != msg.Flag("seekable") ||
                item.Index != msg.Size("itemIndex") || item.Count != msg.Size("itemCount") || item.BatchSize != msg.Size("batchTotalBytes"))
                throw new InvalidDataException();
            item.Link = key.Link;
            if (key.Link.Direct) DirectUsed?.Invoke();
            item.FinishSize = null;
            item.DataFinished = false;
            item.Phase = TransferPhase.IN_PROGRESS; item.Error = UiErrorCode.NONE;
            if (!small) _inbound.Add(item);
            var path = key.Link;
            item.Resume = () =>
            {
                if (!Current(path, item)) return;
                try
                {
                    if (msg.Flag("restart") && item.Stage != null) { item.Stage.Restart(); item.Offset = 0; }
                    item.Written = item.Offset;
                    item.DataFinished = size == item.Offset && !path.BatchStream;
                    item.SmallAccepted = small;
                    if (item.Offset == 0) Send(item, "ACCEPT", ("offset", 0));
                    else Send(item, "ACCEPT", ("offset", item.Offset), ("prefixSha256", item.Prefix));
                    if (!small && (size != 0 || path.BatchStream)) Grant(item);
                    _changed();
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Fail(item, FileError(e)); }
            };
            if (item.Offset > 0 && item.Prefix == null) Checkpoint(item);
            ResumeAfterWrite(item);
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
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException)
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
