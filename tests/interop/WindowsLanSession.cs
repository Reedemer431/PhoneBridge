using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.Versioning;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Interop;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

internal static class WindowsLanSession
{
    private static int Main(string[] args)
    {
        var keyName = "PhoneBridge fixture " + Guid.NewGuid();
        try
        {
            DesktopLanReceiver peer = null;
            var testInbox = new NotificationInbox(null);
            int popupReports = 0;
            using (var serverIdentity = LanIdentity.Load(keyName))
            using (var reloaded = LanIdentity.Load(keyName))
            using (var peerIdentity = new LanIdentity(new X509Certificate2(args[0])))
            using (var events = new BlockingCollection<LanPathUpdate>())
            using (var receiver = peer = new DesktopLanReceiver("b-47", update => {
                if (update.FirstReceipt != null) {
                    testInbox.SetDoNotDisturb(popupReports == 2);
                    testInbox.Record(update.FirstReceipt, out var report);
                    if (report != null) {
                        popupReports++;
                        peer.ReplyToNotification(update.PathId, TransferMessage.Encode(report));
                        return;
                    }
                }
                events.Add(update);
            }))
            {
                Require(Convert.ToBase64String(serverIdentity.Fingerprint) ==
                    Convert.ToBase64String(reloaded.Fingerprint), "public identity remains stable across reopen");
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(1);
                try
                {
                    Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port + " " + Convert.ToBase64String(serverIdentity.Fingerprint));
                    RunConnection(listener, receiver, serverIdentity, peerIdentity.Fingerprint); // no client cert
                    RunConnection(listener, receiver, serverIdentity, peerIdentity.Fingerprint);
                    if (args.Length > 1 && args[1] == "--move-address")
                    {
                        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        listener.Stop();
                        var newIp = IPAddress.Parse("127.0.0.2");
                        var relocated = new TcpListener(newIp, port);
                        relocated.Start(1);
                        try
                        {
                            using (var udp = new UdpLanDiscovery(new IPEndPoint(newIp, 0),
                                IPAddress.IsLoopback, 42736, (ushort)port))
                            {
                                Console.WriteLine(udp.Endpoint.Port);
                                RunConnection(relocated, receiver, serverIdentity, peerIdentity.Fingerprint);
                            }
                        }
                        finally { relocated.Stop(); }
                    }
                    else RunConnection(listener, receiver, serverIdentity, peerIdentity.Fingerprint);
                }
                finally
                {
                    listener.Stop();
                }

                var clipboard = new ClipboardFixture();
                var inbox = new NotificationInbox(clipboard);
                byte[] firstReceipt = null;
                int ready = 0;
                while (events.TryTake(out var update))
                {
                    if (update.Ready != null) ready++;
                    if (update.FirstReceipt == null) continue;
                    Require(firstReceipt == null, "one receipt across two TLS connections");
                    firstReceipt = update.FirstReceipt;
                }
                Require(firstReceipt != null && ready == 2, "two HELLO_ACKs and one registered receipt");
                Require(popupReports == 3, "one presentation report per test notification");
                var first = inbox.Record(firstReceipt);
                Require(first != null && first.OtpDisplayText == "002718", "leading zero preserved");
                Require(inbox.Copy(first.MessageId).Accepted && clipboard.Copied == "002718", "live OTP copied");
                inbox.Close(first.MessageId);
                Require(inbox.Copy(first.MessageId).ErrorCode == UiErrorCode.CARD_EXPIRED, "closed OTP unavailable");
                Require(inbox.Record(firstReceipt) != null, "active card before DND");
                inbox.SetDoNotDisturb(true);
                Require(inbox.Copy(first.MessageId).ErrorCode == UiErrorCode.CARD_EXPIRED, "DND revokes existing card");
                for (int i = 0; i < 45; i++) Require(inbox.Record(firstReceipt) == null, "DND keeps only summary");
                var snapshot = inbox.Snapshot();
                Require(snapshot.DoNotDisturb && snapshot.HistorySummaries.Count == 40, "history capped at 40");
                foreach (var item in snapshot.HistorySummaries)
                    Require(!item.RedactedSummary.Contains("002718") && !item.Sender.Contains("002718"), "history redacts digits");
                inbox.SetDoNotDisturb(false);
                var suppressed = Encoding.UTF8.GetString(firstReceipt).Replace("\"suppressPopup\":false", "\"suppressPopup\":true");
                Require(inbox.Record(Encoding.UTF8.GetBytes(suppressed)) == null, "phone suppression keeps only summary");
                Require(inbox.Record(firstReceipt) != null, "new card after DND off");
                inbox.Clear();
                Require(inbox.Snapshot().HistorySummaries.Count == 0, "history removed on clear");
                Require(inbox.Copy(first.MessageId).ErrorCode == UiErrorCode.CARD_EXPIRED, "clear revokes cards");
                Console.WriteLine("READY=2 FIRST_NOTIFICATION=1 DND=verified HISTORY=40 CLEARED=verified COPY=verified");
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

    private static void RunConnection(TcpListener listener, DesktopLanReceiver receiver, LanIdentity identity, byte[] clientPin)
    {
        var accept = listener.AcceptTcpClientAsync();
        Require(accept.Wait(TimeSpan.FromSeconds(15)), "loopback accept timeout");
        using (var socket = accept.GetAwaiter().GetResult())
        {
            var run = Task.Run(() => receiver.Run(socket, identity, clientPin));
            Require(run.Wait(TimeSpan.FromSeconds(15)), "loopback connection timeout");
        }
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidDataException(label);
    }

    private sealed class ClipboardFixture : IClipboardHost
    {
        internal string Copied;

        public bool TryCopySensitiveOtp(string digits, out string error)
        {
            Copied = digits;
            error = String.Empty;
            return true;
        }
    }
}
