using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PhoneBridge.Desktop;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Controls;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Desktop.Views;
using PhoneBridge.Interop;
using Forms = System.Windows.Forms;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

internal static partial class WindowsLiveDesktop
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private const string Otp = "002718";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        string mode = args[0];
        bool crashScenario = mode.StartsWith("crash-") || mode.StartsWith("recover-");
        string name = "PhoneBridge Desktop UI fixture " + (crashScenario ? args[1] : Guid.NewGuid().ToString("D"));
        try
        {
            bool fresh = args[0] == "restart";
            string binding = args[1];
            string journal = args[2];
            string marker = args[3];
            using (var identity = LanIdentity.Load())
            using (var key = CngKey.Exists(name, provider) ? CngKey.Open(name, provider) : CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = provider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing
            }))
            using (var signer = new ECDsaCng(key))
            {
                var request = new CertificateRequest("CN=PhoneBridge Loopback Fixture", signer, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
                using (var peer = request.CreateSelfSigned(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddHours(1)))
                {
                    if (mode == "crash-before" || !fresh && !crashScenario)
                        SeedBinding(journal, binding, identity.Fingerprint, LanIdentity.PublicKeyFingerprint(peer));
                    return RunDesktop(fresh, binding, marker, peer, identity.Fingerprint, mode, journal);
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if ((!crashScenario || mode == "recover-after") && CngKey.Exists(name, provider))
                using (var key = CngKey.Open(name, provider))
                    key.Delete();
        }
    }

    private static void SeedBinding(string journal, string binding, byte[] server, byte[] peer)
    {
        var committed = new
        {
            SessionId = Guid.NewGuid().ToString("D"), TxId = Guid.NewGuid().ToString("D"), BindingId = binding,
            PcPin = BitConverter.ToString(server).Replace("-", "").ToLowerInvariant(),
            AndroidPin = BitConverter.ToString(peer).Replace("-", "").ToLowerInvariant(),
            State = "COMMITTED", Confirmed = true,
            PreparedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        Directory.CreateDirectory(Path.GetDirectoryName(journal));
        using (var file = new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
            writer.Write(Json.Serialize(new { ActiveId = binding, Decisions = new[] { committed } }));
    }

    private static int RunDesktop(bool fresh, string binding, string marker, X509Certificate2 peer, byte[] pin, string mode,
        string journal)
    {
        // The fixture process hosts the signed payload assembly, which owns the WPF pack resources.
        typeof(Application).GetField("_resourceAssembly", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, typeof(App).Assembly);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var cardHost = new NativeCardHost();
        // The packaged LIVE gateway uses a fixture journal instead of the current user's binding.
        var gatewayType = typeof(App).Assembly.GetType("PhoneBridge.Interop.DesktopLiveGateway", true);
        var factory = gatewayType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(constructor => constructor.GetParameters().Length == 5);
        App.InjectedCardHost = cardHost;
        App.InjectedClipboardHost = cardHost;
        App.InjectedLiveGateway = (IPhoneBridgeUiGateway)factory.Invoke(new object[] { dispatcher, cardHost, journal, null, null });
        var app = new App();
        app.InitializeComponent();
        Exception failure = null;
        var driver = new Thread(() =>
        {
            try
            {
                WaitFor(() => dispatcher.Invoke(() => Application.Current?.MainWindow?.IsVisible == true), "WPF startup");
                if (mode == "transfer") CheckTransfer(dispatcher, binding, marker, peer, pin);
                else if (mode == "tray-switch" || mode == "tray-control")
                {
                    dispatcher.Invoke(() => Application.Current.MainWindow.Hide());
                    CheckTrayPathSwitch(dispatcher, binding, marker, peer, pin, mode == "tray-switch");
                }
                else if (mode.StartsWith("crash-") || mode.StartsWith("recover-")) CheckPublication(dispatcher, binding, marker, peer, pin, mode);
                else Check(dispatcher, fresh, binding, marker, peer, pin);
            }
            catch (Exception error) { failure = error; }
            finally { dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown())); }
        }) { IsBackground = true };
        driver.SetApartmentState(ApartmentState.STA);
        driver.Start();
        int exit = app.Run();
        driver.Join();
        if (failure != null) throw new InvalidOperationException("LIVE desktop check failed.", failure);
        return exit;
    }

    private static void Check(Dispatcher dispatcher, bool fresh, string binding, string marker,
        X509Certificate2 peerCert, byte[] pcPin)
    {
        var gateway = App.InjectedLiveGateway;
        Func<UiStateSnapshot> snapshot = () => dispatcher.Invoke(gateway.GetSnapshot);
        var initial = snapshot();
        Require(initial.HostConnected && initial.SourceMode == DataSourceMode.LIVE &&
            initial.Binding.BindingId == binding, "Production LIVE gateway with committed fixture binding");
        Require(initial.Windows.HistorySummaries.Count == 0, "empty process history");
        Console.WriteLine("pid={0} source=LIVE binding=committed initialHistory=0 restart={1}",
            Process.GetCurrentProcess().Id, fresh);
        if (fresh)
        {
            Require(initial.Transfers.Count == 0, "no previous clipboard jobs on restart");
            Console.WriteLine("restartTransferQueue=0");
            return;
        }

        var screen = dispatcher.Invoke(() => (MainViewModel)Application.Current.MainWindow.DataContext);
        var tray = dispatcher.Invoke(() =>
        {
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var controller = typeof(App).GetField("_trayController", privateInstance).GetValue(Application.Current);
            return (Forms.ToolStripMenuItem)controller.GetType().GetField("_dndItem", privateInstance).GetValue(controller);
        });
        var panel = dispatcher.Invoke(() =>
        {
            var bell = Descendant<BellToggleControl>(Application.Current.MainWindow);
            return (Button)bell.FindName("PillButton");
        });
        Func<bool> visible = () => dispatcher.Invoke(() =>
            Application.Current.Windows.OfType<FloatingCardWindow>().Any(card => card.IsVisible));

        using (var phone = new TlsPhone(binding, marker, peerCert, pcPin))
        {
            WaitFor(() => snapshot().Link.Mode == LinkMode.LAN_FULL, "LIVE HELLO ready");
            phone.Notify("BeforeHistoryLimit");
            WaitFor(visible, "visible card before panel DND");
            dispatcher.Invoke(() => panel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            Require(!visible() && snapshot().Windows.DoNotDisturb && dispatcher.Invoke(() => screen.DoNotDisturb && tray.Checked),
                "panel DND immediately dismissed card and synced tray");
            int? displayed = snapshot().Link.DisplayedNotificationCount;
            phone.Notify();
            WaitFor(() => snapshot().Windows.HistorySummaries.Count == 2, "RAM summary during DND");
            var summary = snapshot().Windows.HistorySummaries[0];
            Require(!visible() && snapshot().Link.DisplayedNotificationCount == displayed &&
                !summary.RedactedSummary.Contains(Otp) && !summary.RedactedSummary.Contains(marker) &&
                summary.RedactedSummary.Contains("••••"), "DND only retains redacted summary");
            dispatcher.Invoke(tray.PerformClick);
            phone.Notify();
            WaitFor(visible, "new card after tray turns DND off");
            Require(dispatcher.Invoke(() => !screen.DoNotDisturb && !tray.Checked), "tray DND-off sync");
            dispatcher.Invoke(tray.PerformClick);
            Require(!visible() && snapshot().Windows.DoNotDisturb && dispatcher.Invoke(() => screen.DoNotDisturb && tray.Checked),
                "tray DND immediately dismissed card and synced panel");
            for (int i = 0; i < 45; i++) phone.Notify();
            WaitFor(() => snapshot().Link.ReceivedFrameCount == 48, "48 TLS notifications");
            var capped = snapshot().Windows.HistorySummaries;
            Require(capped.Count == 40 && !capped.Any(item => item.AppName == "BeforeHistoryLimit") &&
                !visible(), "only the latest 40 summaries remain");
            Console.WriteLine("DND panelDismiss=immediate trayDismiss=immediate sync=true resume=true suppressedSummary=redacted history=40/48");
            dispatcher.Invoke(() => panel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));

            uint pid = (uint)Process.GetCurrentProcess().Id;
            foreach (bool fullscreen in new[] { false, true })
            {
                string messageId = null;
                WindowsFocusProbe.InIndependentEditorWithOtp(pid, () => messageId = phone.Notify(), fullscreen);
                Require(messageId != null && !visible() &&
                    dispatcher.Invoke(() => screen.CopyOtpFromCard(messageId)).ErrorCode == UiErrorCode.CARD_EXPIRED,
                    "copy through view model after the physical card closed");
                Console.WriteLine("scenario={0} copyAfterClose=CARD_EXPIRED", fullscreen ? "borderless" : "editor");
            }
        }
    }

    private static T Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Descendant<T>(VisualTreeHelper.GetChild(root, i));
            if (child != null) return child;
        }
        return null;
    }

    private static void WaitFor(Func<bool> condition, string label)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < 10000)
        {
            if (condition()) return;
            Thread.Sleep(20);
        }
        throw new TimeoutException(label);
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidDataException(label);
    }

    private sealed partial class TlsPhone : IDisposable
    {
        private readonly TcpClient socket = new TcpClient(AddressFamily.InterNetwork);
        private readonly SslStream tls;
        private readonly string binding, marker, receiver;
        private readonly string sender = Guid.NewGuid().ToString("D");
        private int sequence;

        internal TlsPhone(string binding, string marker, X509Certificate2 certificate, byte[] pin, bool transfers = false,
            int port = 42735, bool small = false)
        {
            this.binding = binding;
            this.marker = marker;
            socket.Connect(IPAddress.Loopback, port);
            socket.NoDelay = true;
            socket.ReceiveTimeout = 5000;
            socket.SendTimeout = 5000;
            tls = new SslStream(socket.GetStream(), false, (source, remote, chain, errors) =>
            {
                if (remote == null) return false;
                using (var cert = new X509Certificate2(remote))
                    return pin.SequenceEqual(LanIdentity.PublicKeyFingerprint(cert) ?? Array.Empty<byte>());
            });
            try
            {
                tls.AuthenticateAsClient("PhoneBridge Windows", new X509CertificateCollection { certificate },
                    SslProtocols.None, false);
                Require(tls.IsMutuallyAuthenticated, "loopback mTLS");
                Send(new { v = 1, type = "HELLO", bindingId = binding, senderEpoch = sender, minor = transfers ? 1 : 0,
                    capabilities = transfers ? new[] { "NOTIFICATION_ACK", small ? "RFCOMM_SMALL_TRANSFER" : "LAN_TRANSFER" } : new[] { "NOTIFICATION_ACK" } });
                var response = Read();
                Require((string)response["type"] == "HELLO_ACK", "HELLO_ACK");
                receiver = (string)response["receiverEpoch"];
                transferCertificate = certificate;
                transferPin = pin;
                Console.WriteLine("loopback=127.0.0.1 tls={0} mutuallyAuthenticated={1} HELLO_ACK=verified", tls.SslProtocol,
                    tls.IsMutuallyAuthenticated);
            }
            catch { Dispose(); throw; }
        }

        internal string Notify(string appName = "Fixture messages")
        {
            string id = Guid.NewGuid().ToString("D");
            Send(new { v = 1, type = "NOTIFICATION", bindingId = binding, senderEpoch = sender,
                receiverEpoch = receiver, messageId = id, seq = ++sequence,
                body = new { appId = "org.phonebridge.fixture", appName, sender = "Synthetic " + Otp,
                    preview = marker + " " + Otp, otp = Otp, suppressPopup = false } });
            var ack = Read();
            Require((string)ack["type"] == "ACK" && (string)ack["messageId"] == id &&
                (int)ack["seq"] == sequence, "notification ACK id and sequence");
            return id;
        }

        private void Send(object value)
        {
            byte[] payload = Encoding.UTF8.GetBytes(Json.Serialize(value));
            byte[] frame = new byte[5 + payload.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(payload.Length + 1)), 0, frame, 0, 4);
            frame[4] = 1;
            Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);
            tls.Write(frame);
        }

        private Dictionary<string, object> Read()
        {
            byte[] response = LanControlFrame.Read(tls);
            Require(response != null, "framed response");
            return Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(response, 5, response.Length - 5));
        }

        public void Dispose()
        {
            tls.Dispose();
            socket.Dispose();
        }
    }
}
