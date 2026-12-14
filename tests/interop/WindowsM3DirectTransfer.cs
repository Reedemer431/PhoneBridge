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
                        Require(initial.Expect("PROGRESS").Size("offset") == Prefix, "recorded prefix before manual disconnect");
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
                    Require(resumed.Expect("PROGRESS").Size("offset") == Size, "resumed data reaches final offset");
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
        dispatcher.Invoke(() => direct = new DesktopDirect(dispatcher, binding, receiver.QueueDirect, (socket, active) =>
        { Interlocked.CompareExchange(ref lease, active, null); receiver.Run(socket, server, pin, active); }, () => { }, platform: platform));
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
                using (var normal = new Peer(IPAddress.Loopback, Port(lan), client, server.Fingerprint, binding, epoch, false, Lan.Capabilities))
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
                        Require(normal.Expect("PROGRESS").Size("offset") == Prefix, "verified prefix on original LAN");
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
                using (var high = new Peer(address, DirectLanLease.ListenPort, client, server.Fingerprint, binding, epoch, false, Lan.Capabilities))
                {
                    Wait(() => dispatcher.Invoke(() => direct.Snapshot()).Phase == WifiDirectPhase.READY, "authenticated direct ready");
                    Require(lease.LocalAddress.Equals(address) && !lease.LocalAddress.Equals(IPAddress.Any), "GO listener bound only to the supplied interface address");
                    high.Send("TRANSFER_QUERY", batch, id);
                    Require(high.Expect("TRANSFER_STATUS").Text("status") == "PENDING", "same batch and transfer query through direct");
                    high.SendOffer(batch, id);
                    var continuation = high.Expect("ACCEPT");
                    Require(continuation.Size("offset") == Prefix && continuation.Text("prefixSha256") == Hash(bytes, Prefix), "verified resume prefix on direct");
                    using (var data = high.Data(high.Expect("DATA_GRANT"), batch, id)) WriteRange(data, id, bytes, Prefix, Size);
                    Require(high.Expect("PROGRESS").Size("offset") == Size, "resumed final offset");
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
                    using (var data = high.Data(high.Expect("DATA_GRANT"), outgoingBatch, outgoingId))
                    using (var sink = File.Create(Path.Combine(folder, "controlled-peer-received.bin")))
                    {
                        var buffer = new byte[TransferMessage.BlockSize];
                        var header = new byte[29];
                        var guid = TransferMessage.UuidBytes(outgoingId);
                        while (sink.Length < Size)
                        {
                            int count = TransferMessage.ReadBlock(data, header, guid, sink.Length, buffer);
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

        internal void Send(string type, string batch, string id, params (string, object)[] fields) =>
            _stream.WriteFrame(TransferMessage.Frame(type, _binding, _epoch, _remote, batch, id, fields));

        internal void SendOffer(string batch, string id) => Send("OFFER", batch, id,
            ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"), ("displayName", "pb-direct-inbound.bin"),
            ("mimeType", "application/octet-stream"), ("seekable", true), ("totalBytes", Size), ("batchTotalBytes", Size));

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

        internal Stream Data(TransferMessage grant, string batch, string id)
        {
            var data = TryTls(_address, (int)grant.Size("port").Value, _certificate, _pin) ?? throw new AuthenticationException("fixture DATA_OPEN TLS");
            data.WriteFrame(TransferMessage.Frame("DATA_OPEN", _binding, _epoch, _remote, batch, id, ("token", grant.Text("token"))));
            var response = TransferMessage.Read(LanControlFrame.Read(data) ?? throw new EndOfStreamException("DATA_OPEN_OK"));
            Require(response.Text("type") == "DATA_OPEN_OK", "data authorization");
            return data;
        }

        public void Dispose() => _stream.Dispose();
    }

    private static void WriteFrame(this Stream stream, byte[] bytes) => stream.Write(bytes, 0, bytes.Length);
}
