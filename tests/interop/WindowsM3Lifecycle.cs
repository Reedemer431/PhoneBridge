using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Interop;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

internal static class WindowsM3Lifecycle
{
    internal static readonly WireHeader Legacy = new WireHeader { Capabilities = new[] { "NOTIFICATION_ACK", "RFCOMM_SMALL_TRANSFER" } };
    internal static readonly WireHeader DirectHello = new WireHeader { Capabilities = new[] { "NOTIFICATION_ACK", "RFCOMM_SMALL_TRANSFER", DesktopDirect.Capability } };
    internal static readonly WireHeader Lan = new WireHeader { Capabilities = new[] { "NOTIFICATION_ACK", "LAN_TRANSFER" } };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            CheckPolicyAndTriggers();
            CheckAuthenticationAndClock();
            CheckFailureMapping();
            CheckDualPathTransferSelection(Path.Combine(args[0], "dual-path"));
            WindowsM3Audio.Run(Path.Combine(args[0], "audio"));
            WindowsM3DirectTransfer.Run(Path.Combine(args[0], "transfer"));
            return 0;
        }
        catch (Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
                Console.Error.WriteLine("{0}: {1}\n{2}", current.GetType().FullName, current.Message, current.StackTrace);
            return 1;
        }
    }

    private static void CheckDualPathTransferSelection(string folder)
    {
        Directory.CreateDirectory(folder);
        const int limit = 5242880;
        foreach (int size in new[] { limit - 1, limit, limit + 1 })
        {
            foreach (bool lanReady in new[] { false, true })
            {
                var lan = new List<byte[]>();
                var radio = new List<byte[]>();
                using (var transfer = new DesktopTransfer(Guid.NewGuid().ToString("D"), 42735, () => folder,
                    (_, __) => UiErrorCode.NONE, () => { }, (_, __) => { }, _ => { }))
                {
                    if (lanReady) transfer.Ready(1, Lan, bytes => { lan.Add(bytes); return 0; }, () => { });
                    transfer.Ready(2, Legacy, bytes => { radio.Add(bytes); return 0; }, () => { }, _ => true);
                    var result = transfer.Clipboard("text/plain", new byte[size]);
                    Require(radio.Count == (size <= limit ? 1 : 0), "RFCOMM OFFER size boundary");
                    Require(lan.Count == (size > limit && lanReady ? 1 : 0), "large batch selects LAN");
                    Require(result.Accepted == (size <= limit || lanReady), "boundary result");
                }
            }
        }
        Console.WriteLine("RFCOMM/LAN transfer selection verified at 5,242,879 / 5,242,880 / 5,242,881 bytes.");
    }

    private static void CheckPolicyAndTriggers()
    {
        using (var fixture = new Coordinator())
        {
            Require(fixture.State.Supported && fixture.State.Phase == WifiDirectPhase.OFF, "local support independent of RFCOMM");
            Require(fixture.Direct.Enable(true).ErrorCode == UiErrorCode.LINK_UNAVAILABLE, "offline command");
            fixture.Direct.Path(new LanPathUpdate { Ready = Lan });
            Require(fixture.Direct.Enable(true).Accepted && fixture.Platform.Starts == 0, "ordinary LAN needs no GO");
            fixture.Direct.Path(new LanPathUpdate { Ready = Legacy, SmallTransferPath = true });
            fixture.Path(Legacy);
            Require(fixture.Direct.Enable(true).ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE, "old RFCOMM peer");
            fixture.Request();
            Require(fixture.Messages.Count == 0 && fixture.Platform.Starts == 0, "old peer received zero extension frames");
            fixture.Platform.Hardware = "NO_ADAPTER";
            Require(fixture.Direct.Enable(true).ErrorCode == UiErrorCode.DIRECT_NO_ADAPTER && !fixture.State.Supported &&
                fixture.State.Phase == WifiDirectPhase.FAILED, "hardware error takes precedence");
            Require(fixture.Direct.Enable(false).Accepted && fixture.State.Phase == WifiDirectPhase.OFF, "idempotent close");
        }
        foreach (string trigger in new[] { "known", "unknown", "paused", "manual" })
        {
            using (var fixture = new Coordinator())
            {
                fixture.Path(DirectHello);
                if (trigger == "known") fixture.Direct.RequestLarge();
                else if (trigger == "unknown") fixture.Request(); // From the Android bounded stream preflight.
                else if (trigger == "paused") fixture.Direct.Tick(false, true);
                else Require(fixture.Direct.Enable(true).Accepted, "manual request");
                var group = fixture.Platform.Current;
                fixture.Request();
                fixture.Request();
                Require(fixture.Platform.Starts == 1, "one GO for concurrent triggers");
                fixture.Direct.Enable(false);
                fixture.Direct.Enable(false);
                group.AddressResult.TrySetResult(IPAddress.Loopback);
                group.Failed("WIFI_OFF");
                Pump();
                Require(group.Disposals == 1 && fixture.State.Phase == WifiDirectPhase.OFF &&
                    fixture.Messages.Count(message => message == "DIRECT_OFFER") == 0, "late callbacks ignored after close");
                Console.WriteLine("Windows coordinator trigger={0} goStarts=1 disposed=1 staleCallbacksIgnored", trigger);
            }
        }
        Console.WriteLine("Windows coordinator policy: LAN creates no GO, old peer receives zero extension frames, local hardware/error independent of link.");
    }

    private static void CheckAuthenticationAndClock()
    {
        using (var fixture = new Coordinator())
        {
            fixture.Path(DirectHello);
            fixture.Request();
            fixture.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => fixture.State.Phase == WifiDirectPhase.JOINING, "offer");
            using (var client = new TcpClient("127.0.0.1", DirectLanLease.ListenPort))
                Await(() => fixture.State.Phase == WifiDirectPhase.AUTHENTICATING, "physical association");
            Require(fixture.Lease.LocalAddress.Equals(IPAddress.Loopback) && !fixture.Lease.IsReady, "only selected address and no premature readiness");
            fixture.Now = 119999;
            fixture.Direct.Tick(false, false);
            Require(fixture.Lease.IsActive, "invitation still active");
            fixture.Now = 120000;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.ErrorCode == UiErrorCode.DIRECT_EXPIRED && !fixture.Lease.IsActive, "exact invitation expiry");
        }
        using (var fixture = new Coordinator())
        {
            fixture.Path(DirectHello);
            fixture.Direct.Enable(true);
            fixture.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => fixture.State.Phase == WifiDirectPhase.JOINING, "ready case offer");
            using (var client = new TcpClient("127.0.0.1", DirectLanLease.ListenPort))
                Await(() => fixture.State.Phase == WifiDirectPhase.AUTHENTICATING, "ready case association");
            Require(fixture.Lease.TryAuthenticate() && !fixture.Lease.TryAuthenticate(), "authenticated lease has one owner");
            fixture.Direct.Path(new LanPathUpdate { Ready = Lan, Direct = fixture.Lease });
            Require(fixture.State.Phase == WifiDirectPhase.READY, "authenticated LAN_TRANSFER route ready");
            fixture.Now = 180000;
            fixture.Direct.Tick(true, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY, "queued and active business keeps GO");
            fixture.Direct.Tick(false, false);
            fixture.Now = 239999;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY, "59999ms idle");
            fixture.Now = 240000;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.OFF && !fixture.Lease.IsReady, "60000ms idle releases lease");
        }
        Console.WriteLine("Windows coordinator: 120000ms offer, association held before READY, one authenticated owner, pending holds lease, 60000ms idle releases it.");
    }

    private static void CheckFailureMapping()
    {
        foreach (var pair in new Dictionary<string, UiErrorCode> {
            ["NO_ADAPTER"] = UiErrorCode.DIRECT_NO_ADAPTER, ["WIFI_OFF"] = UiErrorCode.DIRECT_WIFI_OFF,
            ["LEGACY_UNSUPPORTED"] = UiErrorCode.DIRECT_LEGACY_UNSUPPORTED, ["BUSY"] = UiErrorCode.DIRECT_BUSY,
            ["EXPIRED"] = UiErrorCode.DIRECT_EXPIRED, ["JOIN_DECLINED"] = UiErrorCode.DIRECT_JOIN_DECLINED,
            ["JOIN_UNAVAILABLE"] = UiErrorCode.DIRECT_JOIN_UNAVAILABLE, ["PERMISSION_REQUIRED"] = UiErrorCode.PERMISSION_REQUIRED,
            ["AUTH_FAILED"] = UiErrorCode.SESSION_MISMATCH, ["LINK_LOST"] = UiErrorCode.LINK_UNAVAILABLE })
        {
            using (var fixture = new Coordinator())
            {
                fixture.Path(DirectHello);
                fixture.Request();
                fixture.Platform.Current.Failed(pair.Key);
                Await(() => fixture.State.Phase == WifiDirectPhase.FAILED, "failed GO");
                Require(fixture.State.ErrorCode == pair.Value && fixture.Platform.Current.Disposals == 1, "platform error mapping and release");
                Console.WriteLine("Windows coordinator platform={0} ui={1} released=1", pair.Key, pair.Value);
            }
        }
    }

    internal sealed class Coordinator : IDisposable
    {
        internal long Now;
        internal DirectLanLease Lease;
        internal readonly Platform Platform = new Platform();
        internal readonly DesktopDirect Direct;
        internal readonly List<string> Messages = new List<string>();
        internal WifiDirectState State => Direct.Snapshot();

        internal Coordinator()
        {
            Direct = new DesktopDirect(Dispatcher.CurrentDispatcher, "fixture", (path, frame) =>
            { Messages.Add(WireHeader.Read(frame).Type); return 0; }, (client, lease) => Lease = lease, () => { }, () => Now, Platform);
        }

        internal void Path(WireHeader hello) => Direct.Path(new LanPathUpdate { RfcommHello = hello, PathId = 1 });
        internal void Request() => Direct.Receive(1, new Dictionary<string, object> { ["type"] = "DIRECT_REQUEST", ["requestId"] = Guid.NewGuid().ToString("D") });
        public void Dispose() => Direct.Dispose();
    }

    internal sealed class Platform : IDesktopDirectPlatform
    {
        internal string Hardware;
        internal int Starts;
        internal Group Current;
        public string HardwareError() => Hardware;
        public IDesktopDirectGroup Start(string ssid, string password, Action<string> failed)
        {
            Require(ssid.StartsWith("DIRECT-PB-") && ssid.Length == 22 && password.Length == 32, "synthetic credential shape");
            Starts++;
            return Current = new Group(failed);
        }
    }

    internal sealed class Group : IDesktopDirectGroup
    {
        internal readonly Action<string> Failed;
        internal readonly TaskCompletionSource<IPAddress> AddressResult = new TaskCompletionSource<IPAddress>();
        internal int Disposals;
        internal Group(Action<string> failed) { Failed = failed; }
        public Task<IPAddress> Address => AddressResult.Task;
        public void Dispose() { Disposals++; }
    }

    internal static void Await(Func<bool> predicate, string reason, int timeout = 5000)
    {
        var time = Stopwatch.StartNew();
        while (!predicate())
        {
            if (time.ElapsedMilliseconds > timeout) throw new TimeoutException(reason);
            Pump();
            Thread.Sleep(1);
        }
    }

    internal static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    internal static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
