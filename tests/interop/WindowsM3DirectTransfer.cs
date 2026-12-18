using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Interop;
using static WindowsM3Lifecycle;

internal static class WindowsM3DirectTransfer
{
    private const int Prefix = 4 * 1024 * 1024;
    private const int Size = 5 * 1024 * 1024 + 17;

    internal static void Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses).Select(item => item.Address)
            .First(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) && ip.GetAddressBytes()[0] < 224);
        string keyName = "PhoneBridge M3 direct fixture " + Guid.NewGuid().ToString("N");
        var dispatcher = Dispatcher.CurrentDispatcher;
        var driver = Task.Run(() =>
        {
            try
            {
                using (var server = LanIdentity.Load(keyName))
                using (var client = MakeCertificate(keyName + "-peer"))
                using (var wrong = MakeCertificate(keyName + "-wrong"))
                {
                    DiscoverOrdinaryLan(dispatcher, server, client, wrong, "manual-hotspot", "wlan-fixture", "192.0.2.22", "192.0.2.1", "255.255.255.0", 24);
                    DiscoverOrdinaryLan(dispatcher, server, client, wrong, "usb-rndis", "rndis-fixture", "198.51.100.6", "198.51.100.1", "255.255.255.240", 28);
                    CheckManualPause(Path.Combine(folder, "manual-pause"), server, client);
                    CheckPipeline(Path.Combine(folder, "pipeline"), server, client);
                    CheckBatchStreams(Path.Combine(folder, "batch"), server, client);
                    RunScenario(dispatcher, folder, address, server, client, wrong);
                }
            }
            finally
            {
                foreach (string name in new[] { keyName, keyName + "-peer", keyName + "-wrong" })
                    if (CngKey.Exists(name)) using (var key = CngKey.Open(name)) key.Delete();
            }
        });
        Await(() => driver.IsCompleted, "direct fixture driver", 45000);
        driver.GetAwaiter().GetResult();
    }

    private static void DiscoverOrdinaryLan(Dispatcher dispatcher, LanIdentity server, X509Certificate2 client, X509Certificate2 wrong,
        string topology, string nic, string pcIp, string phoneIp, string mask, int prefix)
    {
        var pc = IPAddress.Parse(pcIp);
        var phone = IPAddress.Parse(phoneIp);
        var subnet = IPAddress.Parse(mask);
        Require(!DesktopLiveGateway.OnSubnet(pc, subnet, IPAddress.Parse("203.0.113.4")), "off-subnet discovery rejected");
        var binding = Guid.NewGuid().ToString("D");
        var pin = LanIdentity.PublicKeyFingerprint(client);
        using (var coordinator = dispatcher.Invoke(() => new Coordinator()))
        using (var receiver = new DesktopLanReceiver(binding, update => dispatcher.BeginInvoke(new Action(() => coordinator.Direct.Path(update)))))
        {
            var business = new TcpListener(IPAddress.Loopback, 0);
            business.Start();
            var listener = Accept(business, socket => receiver.Run(socket, server, pin));
            try
            {
                using (var discover = new UdpLanDiscovery(new IPEndPoint(IPAddress.Loopback, 0), source =>
                    IPAddress.IsLoopback(source) && DesktopLiveGateway.OnSubnet(pc, subnet, phone), 42736, (ushort)Port(business)))
                using (var query = new UdpClient(AddressFamily.InterNetwork))
                {
                    query.Client.ReceiveTimeout = 3000;
                    var bytes = new byte[UdpLanDiscovery.DatagramSize];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                    bytes[0] = (byte)'P'; bytes[1] = (byte)'B'; bytes[2] = (byte)'D'; bytes[3] = (byte)'Q'; bytes[4] = 1;
                    Array.Clear(bytes, 5, 3);
                    Array.Clear(bytes, 24, 8);
                    query.Send(bytes, bytes.Length, discover.Endpoint);
                    var sender = new IPEndPoint(IPAddress.Any, 0);
                    var reply = query.Receive(ref sender);
                    Require(reply.Length == bytes.Length && reply[3] == 'R' && sender.Equals(discover.Endpoint) &&
                        reply.Skip(8).Take(16).SequenceEqual(bytes.Skip(8).Take(16)), "production UDP discovery echoes the current nonce");
                    int businessPort = (reply[30] << 8) | reply[31];
                    Require(businessPort == Port(business) && ((reply[28] << 8) | reply[29]) == 42736, "correct advertised ordinary ports");
                    using (var rejected = Peer.TryTls(sender.Address, businessPort, wrong, server.Fingerprint))
                    {
                        if (rejected != null)
                        {
                            try
                            {
                                Peer.Hello(rejected, binding, Guid.NewGuid().ToString("D"), Lan.Capabilities, false);
                                Require(LanControlFrame.Read(rejected) == null, "unbound identity receives no HELLO_ACK");
                            }
                            catch (IOException) { } // The listener may close as soon as it rejects the pin.
                        }
                    }
                    using (var authenticated = new Peer(sender.Address, businessPort, client, server.Fingerprint, binding,
                        Guid.NewGuid().ToString("D"), false, Lan.Capabilities))
                    {
                        Wait(() => dispatcher.Invoke(() => coordinator.Direct.Enable(true).Accepted), "discovered authenticated LAN is preferred");
                        Require(dispatcher.Invoke(() => coordinator.Platform.Starts) == 0, "ordinary LAN starts no GO");
                    }
                    Console.WriteLine("R5 topology={0} interface={1} pc={2}/{3} downstream={4} carrier=loopback udp=nonce-verified tls=mutual-pin rejectedPeer=true hello=LAN_TRANSFER selected=LAN_FULL go=0",
                        topology, nic, pc, prefix, phone);
                }
            }
            finally { business.Stop(); listener.GetAwaiter().GetResult(); }
        }
    }

    private static void CheckManualPause(string folder, LanIdentity server, X509Certificate2 client)
    {
        Directory.CreateDirectory(folder);
        var binding = Guid.NewGuid().ToString("D");
        var epoch = Guid.NewGuid().ToString("D");
        var batch = Guid.NewGuid().ToString("D");
        var id = Guid.NewGuid().ToString("D");
        byte[] pin = LanIdentity.PublicKeyFingerprint(client), bytes = new byte[Size];
        new Random(15).NextBytes(bytes);
        var digest = Hash(bytes, Size);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = Port(listener);
        var preferences = new DesktopPreferences(Path.Combine(folder, "settings"));
        preferences.SetDirectory(folder);
        using (var transfers = new DesktopTransfer(binding, port, () => preferences.DirectoryPath, (_, __) => UiErrorCode.NONE,
            () => { }, (_, __) => { }, _ => { }))
        using (var receiver = new DesktopLanReceiver(binding, _ => { }, transfers))
        {
            transfers.Preferences = preferences;
            var accept = Accept(listener, socket => receiver.Run(socket, server, pin));
            try
            {
                using (var initial = new Peer(IPAddress.Loopback, port, client, server.Fingerprint, binding, epoch, false, Lan.Capabilities))
                {
                    initial.SendOffer(batch, id);
                    Require(initial.Expect("ACCEPT").Size("offset") == 0, "initial transfer starts at zero");
                    using (var data = initial.Data(initial.Expect("DATA_GRANT"), batch, id))
                    using (var pending = Peer.TryTls(IPAddress.Loopback, port, client, server.Fingerprint))
                    {
                        Require(pending != null, "pending connection reached TLS before manual disconnect");
                        WriteRange(data, id, bytes, 0, Prefix);
                        initial.ExpectProgress(batch, id, 0, Prefix);
                        receiver.SetPaused(true);
                        Wait(() => transfers.Snapshot().Any(it => it.Id == id && it.OperationId == batch &&
                            it.Phase == TransferPhase.PAUSED_DISCONNECTED && it.Reason == UiErrorCode.LINK_UNAVAILABLE &&
                            it.BytesTransferred == Prefix), "manual disconnect retains the same item and checkpoint");
                        preferences.SetDirectory(Directory.CreateDirectory(Path.Combine(folder, "next")).FullName);
                        Require(transfers.DeleteRecord(id).ErrorCode == UiErrorCode.INVALID_ARGUMENT,
                            "paused transfers must remain available to resume");
                        using (var rejected = Peer.TryTls(IPAddress.Loopback, port, client, server.Fingerprint))
                            Require(rejected == null, "new inbound TLS is rejected while paused");
                        receiver.SetPaused(false);
                        try
                        {
                            Peer.Hello(pending, binding, epoch, Lan.Capabilities, false);
                            Require(LanControlFrame.Read(pending) == null, "old TLS candidate must not receive HELLO_ACK after reconnect");
                        }
                        catch (IOException error) when (!(error.InnerException is SocketException socket &&
                            socket.SocketErrorCode == SocketError.TimedOut)) { }
                    }
                }
                using (var resumed = new Peer(IPAddress.Loopback, port, client, server.Fingerprint, binding, epoch, false, Lan.Capabilities))
                {
                    resumed.SendOffer(batch, id);
                    var continuation = resumed.Expect("ACCEPT");
                    Require(continuation.Size("offset") == Prefix && continuation.Text("prefixSha256") == Hash(bytes, Prefix),
                        "reconnect resumes original verified prefix");
                    using (var data = resumed.Data(resumed.Expect("DATA_GRANT"), batch, id))
                        WriteRange(data, id, bytes, Prefix, Size);
                    resumed.ExpectProgress(batch, id, Prefix, Size);
                    resumed.Send("FINISH", batch, id, ("sizeBytes", Size), ("sha256", digest));
                    Require(resumed.Expect("COMMITTED").Text("sha256") == digest &&
                        File.ReadAllBytes(Path.Combine(folder, "pb-direct-inbound.bin")).SequenceEqual(bytes),
                        "manual reconnection commits identical file contents");
                    Require(transfers.Resolve(id) == Path.Combine(folder, "pb-direct-inbound.bin") &&
                        !Directory.EnumerateFiles(preferences.DirectoryPath).Any(), "resume and file action retain original directory");
                    Console.WriteLine("Receive directory changed while paused; original checkpoint, final file and record lookup verified.");
                    Require(transfers.DeleteRecord(id).Accepted && transfers.Snapshot().All(it => it.Id != id),
                        "deleting a finished record takes it out of the queue");
                    Require(transfers.DeleteRecord(id).Accepted, "repeat deletion is idempotent");
                    resumed.Send("TRANSFER_QUERY", batch, id);
                    Require(resumed.Expect("COMMITTED").Text("sha256") == digest && transfers.Snapshot().All(it => it.Id != id),
                        "peer still receives the same receipt without restoring the record");
                    Require(File.ReadAllBytes(Path.Combine(folder, "pb-direct-inbound.bin")).SequenceEqual(bytes),
                        "deleting a record preserves the received file");
                    Console.WriteLine("Terminal transfer history removed; received file and retry receipt preserved.");
                }
                Console.WriteLine("Manual connection LAN host: paused at {0}, rejected fresh and stale connections, resumed and committed {1} bytes.", Prefix, Size);
            }
            finally
            {
                listener.Stop();
                accept.Wait(5000);
            }
        }
    }

    internal static void RunBenchmark(string folder)
    {
        string keyName = "PhoneBridge batch " + Guid.NewGuid().ToString("N");
        try
        {
            using (var server = LanIdentity.Load(keyName))
            using (var client = MakeCertificate(keyName + "-peer"))
                CheckBatchStreams(folder, server, client, typeof(DesktopTransfer).Assembly.GetName().Version.Minor >= 3);
        }
        finally
        {
            foreach (string name in new[] { keyName, keyName + "-peer" })
                if (CngKey.Exists(name)) using (var key = CngKey.Open(name)) key.Delete();
        }
    }

    private static void CheckBatchStreams(string folder, LanIdentity server, X509Certificate2 client, bool? mode = null)
    {
        Directory.CreateDirectory(folder);
        foreach (bool reuse in mode.HasValue ? new[] { mode.Value } : new[] { false, true })
        foreach (int count in new[] { 1, 10, 50, 64 })
        {
            var binding = Guid.NewGuid().ToString("D");
            var lan = new TcpListener(IPAddress.Loopback, 0);
            lan.Start();
            int connections = 0;
            var pin = LanIdentity.PublicKeyFingerprint(client);
            using (var transfers = new DesktopTransfer(binding, Port(lan), () => folder, (_, __) => UiErrorCode.NONE,
                () => { }, (_, __) => { }, _ => { }))
            using (var receiver = new DesktopLanReceiver(binding, _ => { }, transfers, (_, __) => { }))
            {
                var listener = Accept(lan, socket => {
                    Interlocked.Increment(ref connections);
                    receiver.Run(socket, server, pin);
                });
                try
                {
                    var caps = reuse ? Lan.Capabilities.Concat(new[] { "LAN_BATCH_STREAM_V1", "LAN_PRIORITY_V1" }).ToArray() : Lan.Capabilities;
                    using (var peer = new Peer(IPAddress.Loopback, Port(lan), client, server.Fingerprint, binding,
                        Guid.NewGuid().ToString("D"), false, caps))
                    {
                        Wait(() => transfers.CanSend() == null, "batch negotiation");
                        var jpeg = mode.HasValue && count == 50 ? CreateJpeg() : null;
                        var process = System.Diagnostics.Process.GetCurrentProcess();
                        var cpu = process.TotalProcessorTime;
                        int handles = process.HandleCount;
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        int tls = peer.SendBatch(count, reuse, jpeg: jpeg);
                        watch.Stop();
                        process.Refresh();
                        Console.WriteLine("CPUms={0:F0} peakWorkingSet={1} handleDelta={2}",
                            (process.TotalProcessorTime - cpu).TotalMilliseconds, process.PeakWorkingSet64,
                            process.HandleCount - handles);
                        process.Dispose();
                        Require(connections - 1 == tls && tls == (reuse ? 1 : count), "data TCP/TLS count");
                        Require(transfers.Snapshot().Count(x => x.Phase == TransferPhase.COMPLETED) == count, "batch receipts");
                        Console.WriteLine("batch reuse={0} files={1} dataTCP={2} dataTLS={3} elapsedMs={4}",
                            reuse, count, connections - 1, tls, watch.ElapsedMilliseconds);
                        if (reuse && count == 10 && mode == null)
                        {
                            Require(peer.SendBatch(4, true, true) == 1, "zero and unknown length items share TLS");
                            Require(peer.SendBatch(3, true, cancelMiddle: true) == 1, "canceled sibling preserves healthy TLS");
                            peer.CheckConcurrentCancel(transfers, folder, cancelFast: true);
                            peer.CheckConcurrentCancel(transfers, folder, cancelFast: false);
                            Console.WriteLine("Batch cancel, wrong authorization, replay and independent lane cancellation verified.");
                        }
                        if (jpeg != null)
                        {
                            int checkedFiles = 0;
                            foreach (var file in Directory.EnumerateFiles(folder, "*.jpg"))
                            using (var check = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                            {
                                Require(check.Length == jpeg.Length, "released JPG length");
                                checkedFiles++;
                            }
                            Require(checkedFiles == 50, "all JPEG files released");
                            Console.WriteLine("jpegBytes={0} exclusiveReopen={1}", jpeg.Length, checkedFiles);
                        }
                        if (mode != null && count == 64)
                        {
                            peer.MeasureLatency(transfers, folder, reuse, false);
                            peer.MeasureLatency(transfers, folder, reuse, true);
                        }
                    }
                }
                finally { lan.Stop(); listener.GetAwaiter().GetResult(); }
            }
        }
    }

    // Encode one deterministic, synthetic JPEG outside the timer. Reuse the input bytes
    // under different names, so the sender's image generation does not bias either build.
    private static byte[] CreateJpeg()
    {
        const int width = 640, height = 480;
        var pixels = new byte[width * height * 3];
        new Random(230).NextBytes(pixels);
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgr24, null, pixels, width * 3)));
        using (var output = new MemoryStream())
        {
            encoder.Save(output);
            output.Position = 0;
            var decoded = new JpegBitmapDecoder(output, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Require(decoded.Frames.Single().PixelWidth == width, "valid JPEG source");
            return output.ToArray();
        }
    }

    private static void CheckPipeline(string folder, LanIdentity server, X509Certificate2 client)
    {
        Directory.CreateDirectory(folder);
        var binding = Guid.NewGuid().ToString("D");
        var marker = "PB-CLIP-" + Guid.NewGuid().ToString("N");
        var bytes = System.Text.Encoding.UTF8.GetBytes(marker + new string('x', 12 * 16384 + 9));
        var digest = Hash(bytes, bytes.Length);
        var pin = LanIdentity.PublicKeyFingerprint(client);
        var radio = new TcpListener(IPAddress.Loopback, 0);
        radio.Start();
        int copies = 0;
        using (var transfers = new DesktopTransfer(binding, Port(radio), () => folder, (mime, value) => {
            Require(bytes.SequenceEqual(value), "in-memory clipboard payload mismatch");
            Interlocked.Increment(ref copies);
            return UiErrorCode.NONE;
        }, () => { }, (_, __) => { }, _ => { }))
        using (var receiver = new DesktopLanReceiver(binding, _ => { }, transfers, (_, __) => { }))
        {
            var listener = Accept(radio, socket => receiver.RunSmallTransfer(socket, server, pin));
            try
            {
                var caps = DirectHello.Capabilities.Concat(new[] { "RFCOMM_PIPELINE_V1" }).ToArray();
                using (var phone = new Peer(IPAddress.Loopback, Port(radio), client, server.Fingerprint,
                    binding, Guid.NewGuid().ToString("D"), true, caps))
                {
                    Wait(() => transfers.CanSend() == null, "pipeline handshake");
                    phone.ExchangeClipboard(bytes, digest, transfers);
                    Wait(() => !transfers.HasPending(), "pipeline commit");
                    Require(copies == 1 && transfers.Snapshot().All(t => t.Phase == TransferPhase.COMPLETED),
                        "clipboard delivered exactly once in each direction");
                }
            }
            finally { radio.Stop(); listener.GetAwaiter().GetResult(); }
        }
        var binary = System.Text.Encoding.GetEncoding(28591);
        var encodings = new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode };
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            var contents = binary.GetString(File.ReadAllBytes(file));
            Require(!encodings.Any(enc => contents.Contains(binary.GetString(enc.GetBytes(marker)))), "plaintext clipboard on disk");
        }
        Console.WriteLine("RFCOMM_PIPELINE_V1 over loopback mTLS: both SHA-256 verified, 16 KiB blocks, 2/8 credit, 32 KiB ACK + tail, plaintextMatches=0.");
    }

    private static void RunScenario(Dispatcher dispatcher, string folder, IPAddress address, LanIdentity server,
        X509Certificate2 client, X509Certificate2 wrong)
    {
        var binding = Guid.NewGuid().ToString("D");
        var epoch = Guid.NewGuid().ToString("D");
        var pin = LanIdentity.PublicKeyFingerprint(client);
        var platform = new Platform();
        var lan = new TcpListener(IPAddress.Loopback, 0);
        var rfcomm = new TcpListener(IPAddress.Loopback, 0);
        lan.Start(); rfcomm.Start();
        var transfers = new DesktopTransfer(binding, Port(lan), () => folder, (_, __) => UiErrorCode.NONE,
            () => { }, (_, __) => { }, _ => { });
        DesktopDirect direct = null;
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int selected = 0;
        bool regularReady = false;
        var receiver = new DesktopLanReceiver(binding, state => dispatcher.BeginInvoke(new Action(() =>
            {
                direct?.Path(state);
                if (state.Ready != null)
                {
                    selected = state.SmallTransferPath ? 2 : 1;
                    if (!state.SmallTransferPath && state.Direct == null) regularReady = true;
                }
                if (state.Ready != null || state.RfcommLost) paths.Enqueue(state.RfcommLost ? "RFCOMM_LOST" : state.SmallTransferPath ? "RFCOMM" : "LAN");
            })),
            transfers, (path, frame) =>
            {
                var message = TransferMessage.Read(frame);
                var fields = new System.Collections.Generic.Dictionary<string, object> {
                    ["type"] = message.Text("type"), ["requestId"] = message.Text("requestId"), ["code"] = message.Text("code") };
                dispatcher.BeginInvoke(new Action(() => direct?.Receive(path, fields)));
            });
        DirectLanLease lease = null;
        long now = 0;
        dispatcher.Invoke(() => direct = new DesktopDirect(dispatcher, binding, receiver.QueueDirect, (socket, active) =>
        { Interlocked.CompareExchange(ref lease, active, null); receiver.Run(socket, server, pin, active); }, () => { }, () => now, platform));
        var ordinary = Accept(lan, socket => receiver.Run(socket, server, pin));
        var radio = Accept(rfcomm, socket => receiver.RunSmallTransfer(socket, server, pin));
        try
        {
            byte[] bytes = new byte[Size];
            new Random(12).NextBytes(bytes);
            string digest = Hash(bytes, bytes.Length), batch = Guid.NewGuid().ToString("D"), id = Guid.NewGuid().ToString("D");
            using (var blue = new Peer(IPAddress.Loopback, Port(rfcomm), client, server.Fingerprint, binding, epoch, true, DirectHello.Capabilities))
            {
                Wait(() => transfers.CanSend() == null, "Bluetooth small transfer available");
                CheckSharedSourceFiles(blue, transfers, folder);
                using (var normal = new Peer(IPAddress.Loopback, Port(lan), client, server.Fingerprint, binding, epoch, false,
                    Lan.Capabilities.Concat(new[] { "LAN_PRIORITY_V1" }).ToArray()))
                {
                    Wait(() => dispatcher.Invoke(() => regularReady), "normal LAN ready");
                    // Since 2.0 an explicit user request can start Direct even on LAN.
                    dispatcher.Invoke(() => direct.RequestLarge());
                    Require(platform.Starts == 0, "automatic transfer must prefer LAN without GO");
                    normal.SendOffer(batch, id);
                    Require(normal.Expect("ACCEPT").Size("offset") == 0, "initial offer");
                    using (var data = normal.Data(normal.Expect("DATA_GRANT"), batch, id))
                    {
                        WriteRange(data, id, bytes, 0, Prefix);
                        normal.ExpectProgress(batch, id, 0, Prefix);
                        normal.CheckFastInbound(transfers, id, folder);
                        normal.Dispose();
                    }
                }
                try { Wait(() => transfers.Snapshot().Any(it => it.Id == id && it.OperationId == batch &&
                    it.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY && it.Reason == UiErrorCode.LAN_REQUIRED), "original item suspended on RFCOMM"); }
                catch (TimeoutException) {
                    Console.Error.WriteLine("Routes={0} transfers={1}", string.Join(",", paths),
                        string.Join(",", transfers.Snapshot().Select(it => it.Phase + "/" + it.Reason + "/" + it.BytesTransferred)));
                    throw;
                }
                Wait(() => dispatcher.Invoke(() => selected == 2), "coordinator observed RFCOMM fallback");
                dispatcher.Invoke(() => direct.Tick(true, true));
                Require(platform.Starts == 1, "paused transfer starts one GO");
                platform.Current.AddressResult.SetResult(address);
                var offer = blue.Expect("DIRECT_OFFER");
                Require(offer.Text("requestId") != null, "direct invitation on original authenticated RFCOMM");
                using (var rejected = Peer.TryTls(address, DirectLanLease.ListenPort, wrong, server.Fingerprint))
                {
                    if (rejected != null)
                    {
                        try { Require(LanControlFrame.Read(rejected) == null, "unbound pin returned a frame"); }
                        catch (IOException) { }
                    }
                }
                Require(dispatcher.Invoke(() => direct.Snapshot()).Phase != WifiDirectPhase.READY, "wrong pin never ready");
                using (var denied = Peer.TryTls(address, DirectLanLease.ListenPort, client, server.Fingerprint))
                {
                    Require(denied != null, "valid pin can reach direct control endpoint");
                    Peer.Hello(denied, binding, epoch, new[] { "NOTIFICATION_ACK" }, false);
                    try { Require(LanControlFrame.Read(denied) == null, "missing LAN_TRANSFER must close"); }
                    catch (IOException) { }
                }
                Require(dispatcher.Invoke(() => direct.Snapshot()).Phase != WifiDirectPhase.READY, "missing LAN_TRANSFER never ready");
                using (var high = new Peer(address, DirectLanLease.ListenPort, client, server.Fingerprint, binding, epoch, false,
                    Lan.Capabilities.Concat(new[] { "LAN_PRIORITY_V1", "LAN_PAUSE_V1" }).ToArray()))
                {
                    Wait(() => dispatcher.Invoke(() => direct.Snapshot()).Phase == WifiDirectPhase.READY, "authenticated direct ready");
                    Require(lease.LocalAddress.Equals(address) && !lease.LocalAddress.Equals(IPAddress.Any), "GO listener bound only to the supplied interface address");
                    high.Send("TRANSFER_QUERY", batch, id);
                    Require(high.Expect("TRANSFER_STATUS").Text("status") == "PENDING", "same batch and transfer query through direct");
                    high.SendOffer(batch, id);
                    var continuation = high.Expect("ACCEPT");
                    Require(continuation.Size("offset") == Prefix && continuation.Text("prefixSha256") == Hash(bytes, Prefix), "verified resume prefix on direct");
                    using (var data = high.Data(high.Expect("DATA_GRANT"), batch, id)) WriteRange(data, id, bytes, Prefix, Size);
                    high.ExpectProgress(batch, id, Prefix, Size);
                    high.Send("FINISH", batch, id, ("sizeBytes", Size), ("sha256", digest));
                    Require(high.Expect("COMMITTED").Text("sha256") == digest, "inbound final receipt");
                    high.Send("TRANSFER_QUERY", batch, id);
                    Require(high.Expect("COMMITTED").Text("sha256") == digest, "idempotent receipt");
                    Require(Directory.GetFiles(folder, "pb-direct-inbound*.bin").Length == 1 &&
                        File.ReadAllBytes(Path.Combine(folder, "pb-direct-inbound.bin")).SequenceEqual(bytes), "one inbound publication byte-exact");

                    var source = Path.Combine(folder, "synthetic-outbound.bin");
                    File.WriteAllBytes(source, bytes);
                    Require(transfers.Files(new[] { source }).Accepted, "direct accepts > 5 MiB outbound source");
                    var outbound = high.Expect("OFFER");
                    string outgoingBatch = outbound.Text("batchId"), outgoingId = outbound.Text("transferId");
                    high.Send("ACCEPT", outgoingBatch, outgoingId, ("offset", 0));
                    var regularGrant = high.Expect("DATA_GRANT");
                    Require(transfers.Pause(outgoingId, true).Accepted, "pause only regular lane");
                    using (var data = high.Data(regularGrant, outgoingBatch, outgoingId))
                    using (var sink = File.Create(Path.Combine(folder, "controlled-peer-received.bin")))
                    {
                        var buffer = new byte[TransferMessage.BlockSize];
                        var header = new byte[29];
                        var guid = TransferMessage.UuidBytes(outgoingId);
                        Require(TransferMessage.ReadBlock(data, header, guid, 0, buffer, true) == -1, "regular pause heartbeat");
                        high.CheckFastClipboard(transfers, outgoingId, "text/plain;charset=utf-8", new byte[] { 65, 66 });
                        high.CheckFastClipboard(transfers, outgoingId, "image/png", bytes.Take(310000).ToArray());
                        Require(transfers.Pause(outgoingId, false).Accepted, "resume regular lane");
                        while (sink.Length < Size)
                        {
                            int count = TransferMessage.ReadBlock(data, header, guid, sink.Length, buffer, true);
                            if (count < 0) continue;
                            Require(count > 0, "outbound complete");
                            sink.Write(buffer, 0, count);
                        }
                    }
                    var finish = high.Expect("FINISH");
                    Require(finish.Text("sha256") == digest && File.ReadAllBytes(Path.Combine(folder, "controlled-peer-received.bin")).SequenceEqual(bytes),
                        "outbound landed byte-exact");
                    high.Send("COMMITTED", outgoingBatch, outgoingId, ("sizeBytes", Size), ("sha256", digest));
                    Wait(() => transfers.Snapshot().Any(it => it.Id == outgoingId && it.Phase == TransferPhase.COMPLETED), "outbound receipt updates UI");
                    Console.WriteLine("Windows controlled direct: incompatible HELLO and wrong pin never READY; selected-interface-only listener; both ways bytes={0}; same batch/item prefixBytes={1}, COMMITTED once, sha256={2}.", Size, Prefix, digest);

                    // Drop the PC-to-phone path after the original invitation has expired.
                    // Only the ordinary coordinator tick may start the replacement.
                    dispatcher.Invoke(() => { now = 180000; });
                    Require(transfers.Files(new[] { source }).Accepted, "second outbound batch");
                    var interrupted = high.Expect("OFFER");
                    var batch2 = interrupted.Text("batchId");
                    var id2 = interrupted.Text("transferId");
                    high.Send("ACCEPT", batch2, id2, ("offset", 0));
                    var grant = high.Expect("DATA_GRANT");
                    var received = new byte[Size];
                    int offset = 0;
                    void ReadUntil(Stream stream, int end)
                    {
                        var buffer = new byte[TransferMessage.BlockSize];
                        var header = new byte[29];
                        var uuid = TransferMessage.UuidBytes(id2);
                        while (offset < end)
                        {
                            int count = TransferMessage.ReadBlock(stream, header, uuid, offset, buffer);
                            Require(count > 0 && offset + count <= end, "correct resumed block boundary");
                            Buffer.BlockCopy(buffer, 0, received, offset, count);
                            offset += count;
                        }
                    }
                    using (var data = high.Data(grant, batch2, id2))
                    {
                        ReadUntil(data, Prefix);
                        high.Send("PROGRESS", batch2, id2, ("offset", Prefix));
                        Wait(() => transfers.Snapshot().Any(it => it.Id == id2 && it.BytesTransferred == Prefix), "prefix acknowledged");
                        high.Dispose();
                    }
                    Wait(() => transfers.HasPaused() && dispatcher.Invoke(() => direct.Snapshot().Phase == WifiDirectPhase.FAILED),
                        "direct loss pauses original PC batch");
                    Require(blue.Expect("DIRECT_END").Text("code") == "LINK_LOST", "retire original invitation");
                    dispatcher.Invoke(() => { now += 4999; direct.Tick(transfers.HasDirectWork(), transfers.HasPaused()); });
                    Require(platform.Starts == 1, "no premature or Bluetooth transfer");
                    dispatcher.Invoke(() => { now++; direct.Tick(transfers.HasDirectWork(), transfers.HasPaused()); });
                    Require(platform.Starts == 2, "automatic reconnect without user command");
                    platform.Current.AddressResult.SetResult(address);
                    Require(blue.Expect("DIRECT_OFFER").Text("requestId") != offer.Text("requestId"), "fresh invitation");
                    using (var next = new Peer(address, DirectLanLease.ListenPort, client, server.Fingerprint,
                        binding, epoch, false, Lan.Capabilities.Concat(new[] { "LAN_PRIORITY_V1" }).ToArray()))
                    {
                        var query = next.Expect("TRANSFER_QUERY");
                        Require(query.Text("batchId") == batch2 && query.Text("transferId") == id2, "same outbound checkpoint");
                        next.Send("TRANSFER_STATUS", batch2, id2, ("status", "PENDING"));
                        Require(next.Expect("OFFER").Text("transferId") == id2, "resume original item");
                        next.Send("ACCEPT", batch2, id2, ("offset", Prefix), ("prefixSha256", Hash(received, Prefix)));
                        var renewed = next.Expect("DATA_GRANT");
                        Require(renewed.Text("token") != grant.Text("token"), "replacement data authorization");
                        using (var data = next.Data(renewed, batch2, id2)) ReadUntil(data, Size);
                        Require(next.Expect("FINISH").Text("sha256") == digest && received.SequenceEqual(bytes), "resumed bytes");
                        next.Send("COMMITTED", batch2, id2, ("sizeBytes", Size), ("sha256", digest));
                        Wait(() => transfers.Snapshot().Any(it => it.Id == id2 && it.Phase == TransferPhase.COMPLETED), "resumed commit");
                        Console.WriteLine("PC outbound auto-reconnect: 5000ms, fresh TLS and grant, original IDs, prefix={0}, bytes={1} verified.", Prefix, Size);
                    }
                }
            }
        }
        finally
        {
            dispatcher.Invoke(direct.Dispose);
            receiver.Dispose(); transfers.Dispose(); lan.Stop(); rfcomm.Stop();
            Task.WaitAll(new[] { ordinary, radio }, 5000);
        }
    }

    private static void CheckSharedSourceFiles(Peer phone, DesktopTransfer transfers, string folder)
    {
        var source = Path.Combine(folder, "shared-document.docx");
        var bytes = new byte[732046];
        new Random(18).NextBytes(bytes);
        foreach (string mode in new[] { "open", "modified", "exclusive" })
        {
            File.WriteAllBytes(source, bytes);
            using (var editor = new FileStream(source, FileMode.Open, FileAccess.ReadWrite,
                mode == "exclusive" ? FileShare.None : FileShare.Read))
            {
                Require(transfers.Files(new[] { source }).Accepted, "open document enqueued");
                var offer = phone.Expect("OFFER");
                string batch = offer.Text("batchId"), id = offer.Text("transferId");
                phone.Send("ACCEPT", batch, id, ("offset", 0));
                if (mode == "exclusive")
                {
                    Require(phone.Expect("CANCEL").Error == "SOURCE_RESELECT_REQUIRED", "exclusive source reported as unreadable");
                    continue;
                }

                Action afterFirstBlock = null;
                if (mode == "modified") afterFirstBlock = () =>
                {
                    editor.WriteByte((byte)(bytes[0] ^ 0xff));
                    editor.Flush(true);
                };
                var received = phone.ReceiveSmallFile(batch, id, bytes.Length, afterFirstBlock);
                Require(received.SequenceEqual(bytes), "peer received the original content before publication");
                if (mode == "modified")
                {
                    Require(phone.Expect("CANCEL").Error == "SOURCE_CHANGED", "shared source changes prevent FINISH");
                    continue;
                }
                var finish = phone.Expect("FINISH");
                string digest = Hash(bytes, bytes.Length);
                Require(finish.Text("sha256") == digest, "unchanged open file reaches FINISH with the original hash");
                phone.Send("COMMITTED", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
                Wait(() => transfers.Snapshot().Any(item => item.Id == id && item.Phase == TransferPhase.COMPLETED),
                    "open file commit reached Windows");
            }
        }
        Console.WriteLine("RFCOMM source sharing: open document committed byte-for-byte, modified document canceled before FINISH, exclusive lock reported as unreadable.");
    }

    private static X509Certificate2 MakeCertificate(string keyName)
    {
        using (var key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName))
        using (var signer = new ECDsaCng(key))
        {
            var request = new CertificateRequest("CN=PhoneBridge Direct fixture", signer, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        }
    }

    private static Task Accept(TcpListener listener, Action<TcpClient> receive) => Task.Run(async () =>
    {
        try { while (true) { var socket = await listener.AcceptTcpClientAsync(); _ = Task.Run(() => receive(socket)); } }
        catch (Exception error) when (error is ObjectDisposedException || error is InvalidOperationException || error is SocketException) { }
    });

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static string Hash(byte[] bytes, int count) => TransferMessage.Hash(new MemoryStream(bytes, false), count);
    private static void Wait(Func<bool> predicate, string reason)
    {
        var expires = Environment.TickCount + 5000;
        while (!predicate()) { if (Environment.TickCount - expires >= 0) throw new TimeoutException(reason); Thread.Sleep(10); }
    }

    private static void WriteRange(Stream stream, string id, byte[] bytes, int start, int end)
    {
        var header = new byte[29];
        var uuid = TransferMessage.UuidBytes(id);
        var block = new byte[TransferMessage.BlockSize];
        while (start < end)
        {
            int count = Math.Min(block.Length, end - start);
            Buffer.BlockCopy(bytes, start, block, 0, count);
            TransferMessage.SendBlock(stream, header, uuid, start, block, count);
            start += count;
        }
    }

    private sealed class Peer : IDisposable
    {
        private readonly IPAddress _address;
        private readonly X509Certificate2 _certificate;
        private readonly byte[] _pin;
        private readonly string _binding, _epoch, _remote;
        private readonly bool _small;
        private readonly SslStream _stream;

        internal Peer(IPAddress address, int port, X509Certificate2 certificate, byte[] pin, string binding,
            string epoch, bool small, string[] capabilities)
        {
            _address = address; _certificate = certificate; _pin = pin; _binding = binding; _epoch = epoch; _small = small;
            _stream = TryTls(address, port, certificate, pin) ?? throw new AuthenticationException("fixture TLS");
            Hello(_stream, binding, epoch, capabilities, small);
            _remote = Expect("HELLO_ACK").Text("receiverEpoch");
        }

        internal static SslStream TryTls(IPAddress address, int port, X509Certificate2 certificate, byte[] pin)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork) { ReceiveTimeout = 5000, SendTimeout = 5000 };
            try
            {
                tcp.Connect(address, port);
                var tls = new SslStream(tcp.GetStream(), false, (_, remote, __, ___) => {
                    if (remote == null) return false;
                    using (var cert = new X509Certificate2(remote)) return (LanIdentity.PublicKeyFingerprint(cert) ?? new byte[0]).SequenceEqual(pin);
                });
                tls.AuthenticateAsClient("PhoneBridge", new X509CertificateCollection { certificate }, SslProtocols.Tls12, false);
                return tls;
            }
            catch (Exception e) when (e is AuthenticationException || e is IOException) { tcp.Dispose(); return null; }
        }

        internal static void Hello(Stream stream, string id, string epoch, string[] caps, bool small) => stream.WriteFrame(TransferMessage.Encode(
            new System.Collections.Generic.Dictionary<string, object> { ["v"] = 1, ["type"] = "HELLO", ["bindingId"] = id,
                ["senderEpoch"] = epoch, ["minor"] = small ? 2 : 1, ["capabilities"] = caps }));

        internal TransferMessage Expect(string type)
        {
            var message = TransferMessage.Read(LanControlFrame.Read(_stream, _small) ?? throw new EndOfStreamException(type));
            Require(message.Text("type") == type, "wanted " + type + " received " + message.Text("type"));
            return message;
        }

        // High-speed receivers can report several adaptive steps before a durable checkpoint.
        internal void ExpectProgress(string batch, string id, long offset, long end)
        {
            while (offset < end)
            {
                var progress = Expect("PROGRESS");
                var next = progress.Size("offset").Value;
                Require(progress.Text("batchId") == batch && progress.Text("transferId") == id &&
                    next > offset && next <= end, "monotone progress within the current transfer");
                offset = next;
            }
        }

        internal void Send(string type, string batch, string id, params (string, object)[] fields) =>
            _stream.WriteFrame(TransferMessage.Frame(type, _binding, _epoch, _remote, batch, id, fields));

        internal void SendOffer(string batch, string id) => Send("OFFER", batch, id,
            ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"), ("displayName", "pb-direct-inbound.bin"),
            ("mimeType", "application/octet-stream"), ("seekable", true), ("totalBytes", Size), ("batchTotalBytes", Size));

        internal void CheckFastClipboard(DesktopTransfer transfers, string regularId, string mime, byte[] bytes)
        {
            var digest = Hash(bytes, bytes.Length);
            Require(transfers.Clipboard(mime, bytes.ToArray()).Accepted, "priority clipboard");
            var offer = Expect("OFFER");
            var batch = offer.Text("batchId");
            var id = offer.Text("transferId");
            Send("ACCEPT", batch, id, ("offset", 0));
            using (var data = Data(Expect("DATA_GRANT"), batch, id))
            {
                var buffer = new byte[TransferMessage.BlockSize];
                var header = new byte[29];
                var guid = TransferMessage.UuidBytes(id);
                for (int offset = 0; offset < bytes.Length;)
                {
                    int count = TransferMessage.ReadBlock(data, header, guid, offset, buffer);
                    Require(count > 0 && buffer.Take(count).SequenceEqual(bytes.Skip(offset).Take(count)), "fast payload");
                    offset += count;
                }
            }
            var finish = Expect("FINISH");
            Require(finish.Text("transferId") == id && finish.Text("sha256") == digest, "fast FINISH");
            Send("COMMITTED", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
            Wait(() => transfers.Snapshot().Any(x => x.Id == id && x.Phase == TransferPhase.COMPLETED), "fast receipt");
            Require(transfers.Snapshot().Any(x => x.Id == regularId && x.UserPaused), "regular pause preserved");
            Console.WriteLine("LAN_PRIORITY_V1: {0} committed independently during regular pause.", mime);
        }

        internal void CheckFastInbound(DesktopTransfer transfers, string regularId, string folder)
        {
            // Leave the regular socket open at its durable prefix until fast COMMITTED.
            var bytes = new byte[2 * 1024 * 1024 + 17];
            new Random(77).NextBytes(bytes);
            var batch = Guid.NewGuid().ToString("D");
            var id = Guid.NewGuid().ToString("D");
            var digest = Hash(bytes, bytes.Length);
            Send("OFFER", batch, id, ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"),
                ("displayName", "fast.bin"), ("mimeType", "application/octet-stream"), ("seekable", true),
                ("totalBytes", bytes.Length), ("batchTotalBytes", bytes.Length));
            Require(Expect("ACCEPT").Text("transferId") == id, "fast slot accepted");
            using (var data = Data(Expect("DATA_GRANT"), batch, id))
                WriteRange(data, id, bytes, 0, bytes.Length);
            ExpectProgress(batch, id, 0, bytes.Length);
            Send("FINISH", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
            var receipt = Expect("COMMITTED");
            Require(receipt.Text("transferId") == id && receipt.Text("sha256") == digest &&
                File.ReadAllBytes(Path.Combine(folder, "fast.bin")).SequenceEqual(bytes), "fast independent commit");
            Require(transfers.Snapshot().Any(x => x.Id == regularId && x.Phase == TransferPhase.IN_PROGRESS &&
                x.BytesTransferred == Prefix), "regular stream unaffected by fast commit");
            Console.WriteLine("LAN_PRIORITY_V1: fast file committed while regular TLS stream remained open at verified prefix.");
        }

        internal void ExchangeClipboard(byte[] bytes, string digest, DesktopTransfer transfers)
        {
            const int block = 16384;
            const string mime = "text/plain;charset=utf-8";
            var batch = Guid.NewGuid().ToString("D");
            var id = Guid.NewGuid().ToString("D");
            Send("OFFER", batch, id, ("itemIndex", 0), ("itemCount", 1), ("kind", "CLIPBOARD"),
                ("mimeType", mime), ("seekable", false), ("totalBytes", bytes.Length), ("batchTotalBytes", bytes.Length));
            Require(Expect("ACCEPT").Size("offset") == 0, "no clipboard resume");
            var header = new byte[29];
            var guid = TransferMessage.UuidBytes(id);
            for (int i = 0; i < bytes.Length; i += block)
            {
                int n = Math.Min(block, bytes.Length - i);
                TransferMessage.SendBlock(_stream, header, guid, i, bytes.Skip(i).Take(n).ToArray(), n);
                if ((i + n) % (2 * block) == 0 || i + n == bytes.Length)
                    Require(Expect("PROGRESS").Size("offset") == i + n, "coalesced RFCOMM progress");
            }
            Send("FINISH", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
            Require(Expect("COMMITTED").Text("sha256") == digest, "incoming clipboard hash");

            Require(transfers.Clipboard(mime, bytes.ToArray()).Accepted, "outgoing clipboard");
            var offer = Expect("OFFER");
            batch = offer.Text("batchId");
            id = offer.Text("transferId");
            guid = TransferMessage.UuidBytes(id);
            Send("ACCEPT", batch, id, ("offset", 0), ("windowBlocks", 2));
            var payload = new byte[block];
            for (int offset = 0; offset < bytes.Length;)
            {
                int count = TransferMessage.ReadBlock(_stream, header, guid, offset, payload);
                Require(count == Math.Min(block, bytes.Length - offset) &&
                    payload.Take(count).SequenceEqual(bytes.Skip(offset).Take(count)), "pipeline bytes or block length");
                offset += count;
                if (offset % (2 * block) == 0 || offset == bytes.Length)
                    Send("PROGRESS", batch, id, ("offset", offset), ("windowBlocks", 8));
            }
            Require(Expect("FINISH").Text("sha256") == digest, "outgoing clipboard hash");
            Send("COMMITTED", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
        }

        internal byte[] ReceiveSmallFile(string batch, string id, int size, Action afterFirstBlock)
        {
            var guid = TransferMessage.UuidBytes(id);
            var header = new byte[29];
            var block = new byte[TransferMessage.BlockSize];
            using (var output = new MemoryStream(size))
            {
                while (output.Length < size)
                {
                    int count = TransferMessage.ReadBlock(_stream, header, guid, output.Length, block);
                    Require(count > 0, "expected RFCOMM data block");
                    if (output.Length == 0) afterFirstBlock?.Invoke();
                    output.Write(block, 0, count);
                    Send("PROGRESS", batch, id, ("offset", output.Length));
                }
                return output.ToArray();
            }
        }

        internal void MeasureLatency(DesktopTransfer host, string folder, bool modern, bool concurrent)
        {
            var path = Path.Combine(folder, "synthetic-source.bin");
            var bytes = new byte[16 * 1024 * 1024 + 17];
            new Random(230).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            var digest = Hash(bytes, bytes.Length);
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            {
                var cpu = process.TotalProcessorTime;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                Require(host.Files(new[] { path }).Accepted, "benchmark source");
                var offer = Expect("OFFER");
                var prepared = elapsed.Elapsed.TotalMilliseconds;
                var batch = offer.Text("batchId");
                var id = offer.Text("transferId");
                Send("ACCEPT", batch, id, ("offset", 0));
                var clip = new byte[] { 65, 66 };
                double latency = 0;
                System.Diagnostics.Stopwatch wait;
                using (var stream = Data(Expect("DATA_GRANT"), batch, id))
                {
                    var block = new byte[TransferMessage.BlockSize];
                    var header = new byte[29];
                    var uuid = TransferMessage.UuidBytes(id);
                    int offset = ReadPayload(stream, header, uuid, bytes, block, 0);
                    wait = System.Diagnostics.Stopwatch.StartNew();
                    if (concurrent) Require(host.Clipboard("text/plain;charset=utf-8", clip.ToArray()).Accepted, "queued fast input");
                    if (concurrent && modern) { CompleteClip(clip, modern); latency = wait.Elapsed.TotalMilliseconds; }
                    while (offset < bytes.Length) offset += ReadPayload(stream, header, uuid, bytes, block, offset);
                    if (modern) ExpectEnd(stream, uuid, offset);
                }
                Require(Expect("FINISH").Text("sha256") == digest, "benchmark digest");
                Send("COMMITTED", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
                double total = elapsed.Elapsed.TotalMilliseconds;
                if (concurrent && !modern) { CompleteClip(clip, modern); latency = wait.Elapsed.TotalMilliseconds; }
                Wait(() => !host.HasPending(), "all benchmark receipts");
                process.Refresh();
                Console.WriteLine("concurrent={0} sourceToOfferMs={1:F2} largeBytes={2} largeMs={3:F2} clipToCommitMs={4:F2} cpuMs={5:F0} peakWorkingSet={6}",
                    concurrent, prepared, bytes.Length, total, latency, (process.TotalProcessorTime - cpu).TotalMilliseconds, process.PeakWorkingSet64);
            }
        }

        private static int ReadPayload(Stream stream, byte[] header, byte[] uuid, byte[] expected, byte[] block, int offset)
        {
            int n = 0;
            while (n < header.Length)
            {
                int count = stream.Read(header, n, header.Length - n);
                if (count <= 0) throw new EndOfStreamException();
                n += count;
            }
            var declared = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header, 0)) - 25;
            Require(declared > 0 && declared <= block.Length && header[4] == 2 &&
                header.Skip(5).Take(16).SequenceEqual(uuid) &&
                IPAddress.NetworkToHostOrder(BitConverter.ToInt64(header, 21)) == offset, "data frame");
            n = 0;
            while (n < declared)
            {
                int count = stream.Read(block, n, declared - n);
                if (count <= 0) throw new EndOfStreamException();
                n += count;
            }
            for (int i = 0; i < declared; i++) if (expected[i + offset] != block[i]) throw new InvalidDataException();
            return declared;
        }

        private static void ExpectEnd(Stream stream, byte[] uuid, long offset)
        {
            var end = new byte[29];
            TransferMessage.WriteBlockHeader(end, uuid, offset, 0);
            end[4] = 4;
            foreach (var b in end) Require(stream.ReadByte() == b, "explicit end");
        }

        private void CompleteClip(byte[] bytes, bool modern)
        {
            var offer = Expect("OFFER");
            var batch = offer.Text("batchId");
            var id = offer.Text("transferId");
            Send("ACCEPT", batch, id, ("offset", 0));
            using (var stream = Data(Expect("DATA_GRANT"), batch, id))
            {
                var guid = TransferMessage.UuidBytes(id);
                Require(ReadPayload(stream, new byte[29], guid, bytes, new byte[bytes.Length], 0) == bytes.Length, "fast bytes");
                if (modern) ExpectEnd(stream, guid, bytes.Length);
            }
            var digest = Hash(bytes, bytes.Length);
            Require(Expect("FINISH").Text("sha256") == digest, "fast benchmark digest");
            Send("COMMITTED", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
        }

        private void CancelIncoming(string batch, string id)
        {
            Send("CANCEL", batch, id, ("body", new { code = "CANCELED", retryable = false }));
            var status = Expect("TRANSFER_STATUS");
            Require(status.Text("transferId") == id && status.Text("status") == "CANCELED", "cancel receipt");
        }

        private void RejectOpen(TransferMessage grant, string batch, string id)
        {
            using (var data = TryTls(_address, (int)grant.Size("port").Value, _certificate, _pin)
                ?? throw new AuthenticationException("negative fixture TLS"))
            {
                data.WriteFrame(TransferMessage.Frame("DATA_OPEN", _binding, _epoch, _remote, batch, id, ("token", grant.Text("token"))));
                try { Require(data.ReadByte() < 0, "invalid OPEN received a response"); }
                catch (IOException ex) when (ex.InnerException is SocketException error &&
                    (error.SocketErrorCode == SocketError.ConnectionReset || error.SocketErrorCode == SocketError.ConnectionAborted)) { }
            }
        }

        internal void CheckConcurrentCancel(DesktopTransfer host, string folder, bool cancelFast)
        {
            var large = Guid.NewGuid().ToString("D");
            var fast = Guid.NewGuid().ToString("D");
            var payload = new byte[cancelFast ? Size : 131072];
            new Random(2026).NextBytes(payload);
            TransferMessage regular = null, quick = null;
            foreach (string key in new[] { large, fast })
            {
                int size = key == large ? Size : 131072;
                Send("OFFER", key, key, ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"),
                    ("displayName", key + ".bin"), ("mimeType", "application/octet-stream"), ("seekable", true),
                    ("totalBytes", size), ("batchTotalBytes", size));
                Require(Expect("ACCEPT").Text("transferId") == key, "parallel acceptance");
                var grant = Expect("DATA_GRANT");
                RejectOpen(grant, Guid.NewGuid().ToString("D"), key);
                RejectOpen(grant, key, Guid.NewGuid().ToString("D"));
                if (key == large) regular = grant;
                else quick = grant;
            }
            using (var normal = Data(regular, large, large))
            using (var priority = Data(quick, fast, fast))
            {
                RejectOpen(regular, large, large);
                if (cancelFast) ExerciseDuplex(host, folder);
                var canceled = cancelFast ? fast : large;
                var survivor = cancelFast ? large : fast;
                var stream = cancelFast ? normal : priority;
                CancelIncoming(canceled, canceled);
                WriteRange(stream, survivor, payload, 0, payload.Length);
                var end = new byte[29];
                TransferMessage.WriteBlockHeader(end, TransferMessage.UuidBytes(survivor), payload.Length, 0);
                end[4] = 4;
                stream.WriteFrame(end);
                ExpectProgress(survivor, survivor, 0, payload.Length);
                var digest = Hash(payload, payload.Length);
                Send("FINISH", survivor, survivor, ("sizeBytes", payload.Length), ("sha256", digest));
                var receipt = Expect("COMMITTED");
                Require(receipt.Text("transferId") == survivor && receipt.Text("sha256") == digest &&
                    File.ReadAllBytes(Path.Combine(folder, survivor + ".bin")).SequenceEqual(payload), "surviving lane");
                Require(host.Snapshot().Any(x => x.Id == canceled && x.Phase == TransferPhase.CANCELED) &&
                    !File.Exists(Path.Combine(folder, canceled + ".bin")), "canceled file unpublished");
            }
        }

        // Two authorized uploads are still open. Send in the other direction on both
        // lanes, advancing the regular stream between the short clipboard transfers.
        private void ExerciseDuplex(DesktopTransfer host, string folder)
        {
            var source = new byte[16 * 1024 * 1024 + 17];
            new Random(230).NextBytes(source);
            var path = Path.Combine(folder, "duplex-source.bin");
            File.WriteAllBytes(path, source);
            Require(host.Files(new[] { path }).Accepted, "duplex source");
            var offer = Expect("OFFER");
            var batch = offer.Text("batchId");
            var id = offer.Text("transferId");
            Send("ACCEPT", batch, id, ("offset", 0));
            using (var stream = Data(Expect("DATA_GRANT"), batch, id))
            {
                var block = new byte[TransferMessage.BlockSize];
                var header = new byte[29];
                var uuid = TransferMessage.UuidBytes(id);
                int offset = 0;
                for (int i = 0; i < 12; i++)
                {
                    offset += ReadPayload(stream, header, uuid, source, block, offset);
                    var clip = new byte[] { 65, (byte)(65 + i) };
                    Require(host.Clipboard("text/plain;charset=utf-8", clip.ToArray()).Accepted, "duplex fast");
                    CompleteClip(clip, true);
                }
                while (offset < source.Length) offset += ReadPayload(stream, header, uuid, source, block, offset);
                ExpectEnd(stream, uuid, offset);
            }
            var digest = Hash(source, source.Length);
            Require(Expect("FINISH").Text("sha256") == digest, "duplex digest");
            Send("COMMITTED", batch, id, ("sizeBytes", source.Length), ("sha256", digest));
            Wait(() => host.Snapshot().Any(x => x.Id == id && x.Phase == TransferPhase.COMPLETED), "duplex receipt");
            Console.WriteLine("Four authorized streams, 12 priority commits interleaved with regular forward progress.");
        }

        internal int SendBatch(int count, bool reuse, bool mixed = false, byte[] jpeg = null, bool cancelMiddle = false)
        {
            string batch = Guid.NewGuid().ToString("D");
            int handshakes = 0;
            Stream data = null;
            var tokens = new System.Collections.Generic.HashSet<string>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    string id = Guid.NewGuid().ToString("D");
                    var bytes = jpeg ?? new byte[mixed && i == 0 ? 0 : 65536 + i];
                    if (jpeg == null) new Random(i).NextBytes(bytes);
                    string digest = Hash(bytes, bytes.Length);
                    Send("OFFER", batch, id, ("itemIndex", i), ("itemCount", count), ("kind", "FILE"),
                        ("displayName", id + (jpeg == null ? ".bin" : ".jpg")),
                        ("mimeType", jpeg == null ? "application/octet-stream" : "image/jpeg"), ("seekable", true),
                        ("totalBytes", mixed && i == 1 ? (object)null : bytes.Length),
                        ("batchTotalBytes", mixed ? (object)null : jpeg != null ? count * jpeg.Length : count * 65536 + count * (count - 1) / 2));
                    Require(Expect("ACCEPT").Text("transferId") == id, "item acceptance");
                    var grant = Expect("DATA_GRANT");
                    Require(tokens.Add(grant.Text("token")), "fresh grant");
                    if (cancelMiddle && i == 1)
                    {
                        CancelIncoming(batch, id);
                        RejectOpen(grant, batch, id);
                        continue;
                    }
                    if (data == null) { data = Data(grant, batch, id); handshakes++; }
                    else Authorize(data, grant, batch, id);
                    WriteRange(data, id, bytes, 0, bytes.Length);
                    if (reuse)
                    {
                        var end = new byte[29];
                        TransferMessage.WriteBlockHeader(end, TransferMessage.UuidBytes(id), bytes.Length, 0);
                        end[4] = 4;
                        data.WriteFrame(end);
                    }
                    else { data.Dispose(); data = null; }
                    if (bytes.Length == 0) Require(Expect("PROGRESS").Size("offset") == 0, "zero boundary");
                    else ExpectProgress(batch, id, 0, bytes.Length);
                    Send("FINISH", batch, id, ("sizeBytes", bytes.Length), ("sha256", digest));
                    var receipt = Expect("COMMITTED");
                    Require(receipt.Text("transferId") == id && receipt.Text("sha256") == digest, "individual receipt");
                }
                return handshakes;
            }
            finally { data?.Dispose(); }
        }

        internal Stream Data(TransferMessage grant, string batch, string id)
        {
            var data = TryTls(_address, (int)grant.Size("port").Value, _certificate, _pin) ?? throw new AuthenticationException("fixture DATA_OPEN TLS");
            Authorize(data, grant, batch, id);
            return data;
        }

        private void Authorize(Stream data, TransferMessage grant, string batch, string id)
        {
            data.WriteFrame(TransferMessage.Frame("DATA_OPEN", _binding, _epoch, _remote, batch, id, ("token", grant.Text("token"))));
            var response = TransferMessage.Read(LanControlFrame.Read(data) ?? throw new EndOfStreamException("DATA_OPEN_OK"));
            Require(response.Text("type") == "DATA_OPEN_OK" && response.Text("transferId") == id &&
                response.Text("batchId") == batch, "data authorization");
        }

        public void Dispose() => _stream.Dispose();
    }

    private static void WriteFrame(this Stream stream, byte[] bytes) => stream.Write(bytes, 0, bytes.Length);
}
