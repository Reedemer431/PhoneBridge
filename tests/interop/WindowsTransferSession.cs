using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web.Script.Serialization;
using PhoneBridge.Interop;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

internal sealed class WindowsTransferSession
{
    private const int BlockSize = 262144;
    private const string Binding = "synthetic-m2-transfer";
    private readonly BlockingCollection<Tuple<uint, byte[]>> _events = new BlockingCollection<Tuple<uint, byte[]>>();
    private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
    private DesktopSession _native;
    private string _androidEpoch;
    private string _windowsEpoch;

    private static int Main(string[] args)
    {
        var keyName = "PhoneBridge transfer fixture " + Guid.NewGuid();
        try
        {
            using (var server = LanIdentity.Load(keyName))
            using (var peer = new LanIdentity(new X509Certificate2(args[0])))
            {
                var fixture = new WindowsTransferSession();
                fixture.Run(server, peer.Fingerprint, Int64.Parse(args[1], CultureInfo.InvariantCulture),
                    args.Length > 2 ? args[2] : null);
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
        finally
        {
            var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            if (CngKey.Exists(keyName, provider))
                using (var key = CngKey.Open(keyName, provider)) key.Delete();
        }
    }

    private void Run(LanIdentity identity, byte[] peerPin, long size, string receiveRoot)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(2);
        try
        {
            Require(DesktopSession.OpenTransfer(Binding, (kind, link, path, bytes) =>
            {
                Require(link == 1 && path == 1, "native callback path");
                _events.Add(Tuple.Create(kind, bytes));
            }, 1, out _native) == 0, "open Windows native transfer host");
            Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port + " " + Convert.ToBase64String(identity.Fingerprint));
            using (_native)
            using (var socket = Accept(listener))
            using (var control = identity.Accept(socket, peerPin))
            {
                control.ReadTimeout = receiveRoot == null ? 15000 : 120000;
                Require(_native.Authenticated(1, 1) == 0, "register authenticated control");
                Require(_native.Receive(1, 1, LanControlFrame.Read(control)) == 0, "native HELLO");
                var helloAck = Take(1);
                var hello = Decode(helloAck);
                _androidEpoch = (string)hello["senderEpoch"];
                _windowsEpoch = (string)hello["receiverEpoch"];
                var transferReady = false;
                foreach (var capability in (IEnumerable)hello["capabilities"])
                    if (Object.Equals(capability, "LAN_TRANSFER")) transferReady = true;
                Require(transferReady, "transfer capability");
                control.Write(helloAck, 0, helloAck.Length);

                var inbound = Read(control, "OFFER");
                Require(Convert.ToInt64(inbound["totalBytes"], CultureInfo.InvariantCulture) == size, "offered size");
                var batch = (string)inbound["batchId"];
                var item = (string)inbound["transferId"];
                Send(control, "ACCEPT", batch, item, ("offset", 0));
                if (size <= 33554432 || receiveRoot != null)
                {
                    var directory = Path.Combine(receiveRoot ?? AppDomain.CurrentDomain.BaseDirectory, "receive-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    string sentinel = Path.Combine(directory, "synthetic.bin");
                    try
                    {
                        File.WriteAllBytes(sentinel, new byte[] { 0xfe });
                        using (var target = new DesktopReceiveFile(directory, Guid.Parse(item), "synthetic.bin"))
                            ReceiveAndFinish(control, listener, identity, peerPin, size, batch, item, target);
                        Require(File.ReadAllBytes(sentinel)[0] == 0xfe, "same name was not overwritten");
                    }
                    finally
                    {
                        File.Delete(sentinel);
                        File.Delete(Path.Combine(directory, "synthetic (1).bin"));
                        string staging = Path.Combine(directory, ".phonebridge-incoming");
                        if (Directory.Exists(staging)) Directory.Delete(staging);
                        Directory.Delete(directory);
                    }
                }
                else ReceiveAndFinish(control, listener, identity, peerPin, size, batch, item, null);

                batch = Guid.NewGuid().ToString();
                item = Guid.NewGuid().ToString();
                Send(control, "OFFER", batch, item, ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"),
                    ("displayName", "synthetic.bin"), ("mimeType", "application/octet-stream"),
                    ("totalBytes", size), ("batchTotalBytes", size), ("seekable", true));
                Require(Convert.ToInt64(Read(control, "ACCEPT")["offset"], CultureInfo.InvariantCulture) == 0, "new receiver offset");
                string outgoingHash;
                using (var data = OpenData(control, listener, identity, peerPin, batch, item))
                    outgoingHash = TransferBlocks(data, item, size, true);
                Require(Convert.ToInt64(Read(control, "PROGRESS")["offset"], CultureInfo.InvariantCulture) == size, "64-bit progress");
                Send(control, "FINISH", batch, item, ("sizeBytes", size), ("sha256", outgoingHash));
                Require(CheckReceipt(Read(control, "COMMITTED"), size, outgoingHash), "desktop digest matches phone bytes");
                Console.WriteLine("WINDOWS_TO_ANDROID bytes={0} sha256={1} peakWorkingSetBytes={2}",
                    size, outgoingHash, Process.GetCurrentProcess().PeakWorkingSet64);
            }
        }
        finally { listener.Stop(); }
    }

    private void ReceiveAndFinish(Stream control, TcpListener listener, LanIdentity identity, byte[] peerPin,
        long size, string batch, string item, DesktopReceiveFile target)
    {
        string incomingHash;
        using (var data = OpenData(control, listener, identity, peerPin, batch, item))
            incomingHash = TransferBlocks(data, item, size, false, target);
        Send(control, "PROGRESS", batch, item, ("offset", size));
        Require(CheckReceipt(Read(control, "FINISH"), size, incomingHash), "phone digest matches desktop bytes");
        string published = null;
        if (target != null)
        {
            published = target.Publish(size, incomingHash);
            Require(Path.GetFileName(published) == "synthetic (1).bin" && new FileInfo(published).Length == size,
                "safe Windows publication with no overwrite");
            Require(target.Publish(size, incomingHash) == published, "repeat publication uses the same object");
            Console.WriteLine("WINDOWS_PUBLICATION size={0} verified=sha256 sameName=preserved repeat=one-object", size);
        }
        Send(control, "COMMITTED", batch, item, ("sizeBytes", size), ("sha256", incomingHash));
        Console.WriteLine("ANDROID_TO_WINDOWS bytes={0} sha256={1}", size, incomingHash);
    }

    private Stream OpenData(Stream control, TcpListener listener, LanIdentity identity, byte[] peerPin, string batch, string item)
    {
        var random = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
        var token = Hex(random);
        var issued = Stopwatch.StartNew();
        Send(control, "DATA_GRANT", batch, item, ("port", ((IPEndPoint)listener.LocalEndpoint).Port), ("token", token), ("ttlSeconds", 30));
        var socket = Accept(listener);
        try
        {
            var data = identity.Accept(socket, peerPin);
            data.ReadTimeout = 15000;
            var open = Decode(LanControlFrame.Read(data));
            Require(issued.Elapsed < TimeSpan.FromSeconds(30) && (string)open["type"] == "DATA_OPEN" &&
                (string)open["bindingId"] == Binding && (string)open["batchId"] == batch && (string)open["transferId"] == item &&
                (string)open["senderEpoch"] == _androidEpoch && (string)open["receiverEpoch"] == _windowsEpoch &&
                (string)open["token"] == token, "scoped single-use DATA_OPEN after second mutual TLS");
            var reply = Frame("DATA_OPEN_OK", batch, item);
            data.Write(reply, 0, reply.Length);
            return data;
        }
        catch { socket.Dispose(); throw; }
    }

    private static string TransferBlocks(Stream stream, string item, long size, bool sending, DesktopReceiveFile target = null)
    {
        var id = Unhex(item.Replace("-", ""));
        var buffer = new byte[BlockSize + 29];
        using (var digest = SHA256.Create())
        {
            for (long offset = 0; offset < size;)
            {
                var length = (int)Math.Min(BlockSize, size - offset);
                if (sending)
                {
                    Put(buffer, 0, 25 + length, 4);
                    buffer[4] = 2;
                    Buffer.BlockCopy(id, 0, buffer, 5, 16);
                    Put(buffer, 21, offset, 8);
                    for (var i = 29; i < length + 29; i++) buffer[i] = 0x5a;
                    stream.Write(buffer, 0, length + 29);
                }
                else
                {
                    ReadExactly(stream, buffer, length + 29);
                    Require(Integer(buffer, 0, 4) == 25 + length && buffer[4] == 2 && Integer(buffer, 21, 8) == offset,
                        "data frame length, kind and offset");
                    for (var i = 0; i < id.Length; i++) Require(buffer[5 + i] == id[i], "RFC UUID bytes");
                }
                digest.TransformBlock(buffer, 29, length, null, 0);
                target?.Write(offset, buffer, 29, length);
                offset += length;
            }
            digest.TransformFinalBlock(new byte[0], 0, 0);
            return Hex(digest.Hash);
        }
    }

    private void Send(Stream control, string type, string batch, string item, params (string Key, object Value)[] fields)
    {
        var frame = Frame(type, batch, item, fields);
        Require(_native.QueueTransferFrame(1, 1, frame) == 0, "native outbound " + type);
        var queued = Take(1);
        control.Write(queued, 0, queued.Length);
    }

    private Dictionary<string, object> Read(Stream control, string type)
    {
        Require(_native.Receive(1, 1, LanControlFrame.Read(control)) == 0, "native inbound " + type);
        var frame = Decode(Take(4));
        Require((string)frame["type"] == type, "expected " + type);
        return frame;
    }

    private byte[] Frame(string type, string batch, string item, params (string Key, object Value)[] fields)
    {
        var payload = new Dictionary<string, object> { ["v"] = 1, ["type"] = type, ["bindingId"] = Binding,
            ["senderEpoch"] = _windowsEpoch, ["receiverEpoch"] = _androidEpoch, ["batchId"] = batch, ["transferId"] = item };
        foreach (var field in fields) payload.Add(field.Key, field.Value);
        var bytes = Encoding.UTF8.GetBytes(_json.Serialize(payload));
        var frame = new byte[bytes.Length + 5];
        Put(frame, 0, bytes.Length + 1, 4);
        frame[4] = 1;
        Buffer.BlockCopy(bytes, 0, frame, 5, bytes.Length);
        return frame;
    }

    private Dictionary<string, object> Decode(byte[] frame) =>
        _json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(frame, 5, frame.Length - 5));

    private byte[] Take(uint expected)
    {
        Require(_events.TryTake(out var current, 5000) && current.Item1 == expected, "native callback kind " + expected);
        return current.Item2;
    }

    private static TcpClient Accept(TcpListener listener)
    {
        var pending = listener.AcceptTcpClientAsync();
        Require(pending.Wait(TimeSpan.FromSeconds(30)), "loopback accept timeout");
        return pending.GetAwaiter().GetResult();
    }

    private static bool CheckReceipt(Dictionary<string, object> receipt, long size, string sha) =>
        Convert.ToInt64(receipt["sizeBytes"], CultureInfo.InvariantCulture) == size && (string)receipt["sha256"] == sha;

    private static void ReadExactly(Stream stream, byte[] bytes, int length)
    {
        for (var read = 0; read < length;)
        {
            var count = stream.Read(bytes, read, length - read);
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }
    }

    private static long Integer(byte[] bytes, int offset, int length)
    {
        long result = 0;
        for (var i = 0; i < length; i++) result = (result << 8) | bytes[offset + i];
        return result;
    }

    private static void Put(byte[] bytes, int offset, long number, int length)
    {
        for (var i = length - 1; i >= 0; i--) { bytes[offset + i] = (byte)number; number >>= 8; }
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    private static byte[] Unhex(string text)
    {
        var result = new byte[text.Length / 2];
        for (var i = 0; i < result.Length; i++) result[i] = Convert.ToByte(text.Substring(2 * i, 2), 16);
        return result;
    }

    private static void Require(bool test, string label)
    {
        if (!test) throw new InvalidDataException(label);
    }
}
