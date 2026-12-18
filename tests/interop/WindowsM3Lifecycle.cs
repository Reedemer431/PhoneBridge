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
            if (args.Length == 2 && args[1] == "--batch-only")
            {
                WindowsM3DirectTransfer.RunBenchmark(args[0]);
                return 0;
            }
            Require(DesktopBluetooth.IsRadioFailure(new Exception()) &&
                DesktopBluetooth.IsRadioFailure(new OperationCanceledException()) &&
                !DesktopBluetooth.IsRadioFailure(new NullReferenceException()),
                "A WinRT name lookup failure must be isolated without hiding application bugs");
            CheckPolicyAndTriggers();
            CheckPhoneManualReopen();
            CheckInterruptedBootstrap();
            CheckPendingRecovery(Path.Combine(args[0], "recovery"));
            CheckAuthenticationAndClock();
            CheckCredentialsAndCooldowns(Path.Combine(args[0], "direct-stability"));
            CheckListenerFailure(Path.Combine(args[0], "direct-stability"));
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

    private static void CheckPhoneManualReopen()
    {
        foreach (bool declined in new[] { false, true })
        using (var f = new Coordinator())
        {
            var hello = new WireHeader { Capabilities = DirectHello.Capabilities.Concat(
                new[] { "DIRECT_PREPARE_V1", "DIRECT_ANDROID_GO_5G_V1" }).ToArray() };
            string Request(long path, string reason)
            {
                string id = Guid.NewGuid().ToString("D");
                f.Direct.Receive(path, new Dictionary<string, object> {
                    ["type"] = "DIRECT_REQUEST", ["requestId"] = id, ["reason"] = reason });
                return id;
            }
            f.Path(hello);
            string first = Request(1, "USER");
            var old = f.Platform.Current;
            if (declined)
                f.Direct.Receive(1, new Dictionary<string, object> {
                    ["type"] = "DIRECT_END", ["requestId"] = first, ["code"] = "JOIN_DECLINED" });
            else f.Direct.Enable(false);
            Require(old.Disposals == 1, "close releases original group");
            f.Direct.Path(new LanPathUpdate { RfcommHello = hello, PathId = 2 });
            Request(1, "USER");
            Request(2, "PREPARE");
            foreach (string reason in new[] { "LARGE_BATCH", "PAUSED_BATCH", "WARM_BATCH" })
            {
                string blocked = Request(2, reason);
                Require(f.EndId == blocked && f.EndCode == "CLOSED", "automatic request suppressed: " + reason);
            }
            Require(!f.Direct.TryTurbo(2) && f.Platform.Starts == 1, "stale USER cannot re-enable automatic work");
            string retry = Request(2, "USER");
            Require(f.Platform.Starts == 2 && f.State.Phase == WifiDirectPhase.NEGOTIATING,
                "current phone USER must reopen after " + (declined ? "JOIN_DECLINED" : "desktop close"));
            old.AddressResult.TrySetResult(IPAddress.Loopback);
            f.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => f.State.Phase == WifiDirectPhase.JOINING, "phone manual reopen offer");
            Require(f.Messages.Count(type => type == "DIRECT_OFFER") == 1, "one live offer");
            f.Direct.Receive(2, new Dictionary<string, object> {
                ["type"] = "DIRECT_END", ["requestId"] = retry, ["code"] = "CLOSED" });
            Require(f.State.Phase == WifiDirectPhase.OFF && f.Direct.TryTurbo(2),
                "manual reopen clears suppression and previous retry delay");
        }
        Console.WriteLine("Phone USER after desktop close and decline verified. Stale and automatic requests stay blocked.");
    }

    private static void CheckInterruptedBootstrap()
    {
        foreach (string scenario in new[] { "retry", "cancel", "expired", "disabled" })
        using (var f = new Coordinator())
        {
            f.Path(DirectHello);
            f.Direct.RequestLarge();
            var first = f.Platform.Current;
            f.Direct.Path(new LanPathUpdate { RfcommLost = true, PathId = 1 });
            if (scenario == "disabled") f.Direct.Enable(false);
            if (scenario == "cancel") f.Direct.Tick(false, false);
            f.Now = 4999;
            f.Direct.Path(new LanPathUpdate { RfcommHello = DirectHello, PathId = 2 });
            f.Direct.Tick(false, true);
            Require(f.Platform.Starts == 1, "interrupted bootstrap respects cooldown");
            f.Now = scenario == "expired" ? 120000 : 5000;
            f.Direct.Tick(false, true);
            Require(f.Platform.Starts == (scenario == "retry" ? 2 : 1), "bounded resume " + scenario);
            if (scenario != "retry") continue;
            Require(first != f.Platform.Current, "new invitation owns a fresh publisher");
            f.Direct.Path(new LanPathUpdate { RfcommLost = true, PathId = 2 });
            f.Direct.Path(new LanPathUpdate { RfcommHello = DirectHello, PathId = 3 });
            f.Now = 15000;
            f.Direct.Tick(false, true);
            Require(f.Platform.Starts == 2, "no retry loop after repeated radio loss");
        }
    }

    private static void CheckPendingRecovery(string folder)
    {
        foreach (var code in new[] { "JOIN_UNAVAILABLE", "LINK_LOST", "BUSY", "JOIN_DECLINED",
            "AUTH_FAILED", "PERMISSION_REQUIRED", "WIFI_OFF", "EXPIRED", "CLOSED", "NO_ADAPTER" })
        using (var f = new Coordinator())
        {
            f.Path(DirectHello);
            f.Direct.RequestLarge();
            var group = f.Platform.Current;
            group.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => f.State.Phase == WifiDirectPhase.JOINING, "initial large invitation");
            var old = f.OfferId;
            void End(string reason) => f.Direct.Receive(1, new Dictionary<string, object> {
                ["type"] = "DIRECT_END", ["requestId"] = old, ["code"] = reason });
            End(code);
            f.Direct.Tick(true, false); // Socket worker hasn't detached the old route yet.
            f.Now = 4999;
            f.Direct.Tick(false, true);
            Require(f.Platform.Starts == 1, code + " respects cooldown or stop");
            f.Now++;
            f.Direct.Tick(false, true);
            bool retry = code == "JOIN_UNAVAILABLE" || code == "LINK_LOST" || code == "BUSY";
            Require(f.Platform.Starts == (retry ? 2 : 1), code + " pending large recovery");
            if (retry)
            {
                f.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
                Await(() => f.State.Phase == WifiDirectPhase.JOINING, "replacement invitation");
                Require(f.OfferId != old && group.Disposals == 1, "new id and old group released");
                End("CLOSED");
                Require(f.State.Phase == WifiDirectPhase.JOINING, "late end cannot close replacement");
                f.Platform.Current.Failed("LINK_LOST");
                Await(() => f.State.Phase == WifiDirectPhase.FAILED, "second interruption");
            }
            f.Now = 35000;
            f.Direct.Tick(false, true);
            Require(f.Platform.Starts == (retry ? 2 : 1), code + " no repeated invitation");
        }
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "large.bin");
        using (var stream = File.Create(file)) stream.SetLength(5242881);
        foreach (string scenario in new[] { "cancel", "lan", "close", "new-send", "both-lost" })
        using (var f = new Coordinator())
        using (var t = new DesktopTransfer("fixture", 42735, () => folder, (_, __) => UiErrorCode.NONE,
            () => { }, (_, __) => { }, _ => { }))
        {
            int radio = 0, lan = 0;
            f.Path(DirectHello);
            t.Ready(1, DirectHello, _ => { radio++; return 0; }, () => { }, _ => false);
            t.LargeBatch = f.Direct.RequestLarge;
            if (scenario == "new-send") f.Direct.Enable(true);
            else Require(t.Files(new[] { file }).Accepted && t.HasPaused(), "waiting for high speed");
            f.Platform.Current.Failed("JOIN_UNAVAILABLE");
            Await(() => f.State.Phase == WifiDirectPhase.FAILED, "transient failure");
            f.Now = 1000;
            if (scenario == "cancel") Require(t.Cancel(t.Snapshot().Single().Id).Accepted && !t.HasPaused(), "canceled");
            if (scenario == "close") f.Direct.Enable(false);
            if (scenario == "new-send")
            {
                f.Direct.Tick(false, false);
                Require(t.Files(new[] { file }).Accepted && t.HasPaused(), "new demand inside cooldown");
            }
            if (scenario == "lan")
            {
                t.Ready(3, Lan, _ => { lan++; return 0; }, () => { });
                f.Direct.Path(new LanPathUpdate { Ready = Lan, PathId = 3 });
                Require(!t.HasPaused() && lan == 1, "LAN takes over");
            }
            if (scenario == "both-lost")
            {
                t.Disconnected(1);
                f.Direct.Path(new LanPathUpdate { RfcommLost = true, PathId = 1 });
                f.Now = 5500;
                f.Direct.Tick(false, t.HasPaused());
                Require(f.Platform.Starts == 1, "cannot invite before fresh HELLO");
                f.Direct.Path(new LanPathUpdate { RfcommHello = DirectHello, PathId = 2 });
                t.Ready(2, DirectHello, _ => { radio++; return 0; }, () => { }, _ => false);
            }
            f.Now = 6000;
            f.Direct.Tick(false, t.HasPaused());
            Require(radio == 0 && f.Platform.Starts == (scenario == "new-send" || scenario == "both-lost" ? 2 : 1),
                "large recovery gating " + scenario);
        }
        Console.WriteLine("Pending large recovery: transient only, 5000 ms, fresh id, no retry loop, canceled/closed/LAN excluded.");
    }

    private static void CheckDualPathTransferSelection(string folder)
    {
        Directory.CreateDirectory(folder);
        const int limit = 5242880;
        foreach (int size in new[] { 1, 262143, 262144, limit - 1, limit, limit + 1 })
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
                    Require(radio.Count == (!lanReady && size <= limit ? 1 : 0), "RFCOMM fallback only within limit");
                    Require(lan.Count == (lanReady ? 1 : 0), "every size selects ready LAN");
                    Require(result.Accepted == (size <= limit || lanReady), "boundary result");
                }
            }
        }
        Console.WriteLine("RFCOMM/LAN transfer selection verified at 1 byte and 256 KiB / 5 MiB boundaries.");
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
        using (var fixture = new Coordinator())
        {
            fixture.Path(DirectHello);
            var first = fixture.Direct.Prepare(false);
            var second = fixture.Direct.Prepare(false);
            Require(fixture.Platform.Starts == 1 && fixture.Messages.Count == 0, "picker has one silent GO");
            first.Dispose();
            Pump();
            Require(fixture.Platform.Current.Disposals == 0, "concurrent lease still owns GO");
            second.Dispose();
            Pump();
            Require(fixture.Platform.Current.Disposals == 1, "picker cancellation releases GO");
            using (fixture.Direct.Prepare(true))
            {
                fixture.Now = 2000;
                Require(fixture.Direct.TryTurbo(1) && fixture.Direct.RemainingTurboMs() == 4500, "shared budget");
                Require(fixture.Platform.Starts == 2, "confirmed send reuses preparation");
            }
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
            fixture.Direct.Path(new LanPathUpdate { RfcommLost = true, PathId = 1 });
            Require(fixture.State.Phase == WifiDirectPhase.READY && fixture.Lease.IsReady, "radio loss keeps READY");
            fixture.Direct.Path(new LanPathUpdate { RfcommHello = DirectHello, PathId = 2 });
            fixture.Direct.Path(new LanPathUpdate { RfcommLost = true, PathId = 1 });
            Require(fixture.State.Phase == WifiDirectPhase.READY && fixture.Lease.IsReady, "radio reconnect keeps READY");
            fixture.Now = 180000;
            fixture.Direct.Tick(true, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY, "queued and active business keeps GO");
            fixture.Direct.Tick(false, false);
            fixture.Now = 479999;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY, "299999ms idle");
            fixture.Now = 480000;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.OFF && !fixture.Lease.IsReady, "300000ms idle releases lease");
        }
        using (var fixture = new Coordinator())
        {
            fixture.Path(new WireHeader { Capabilities = DirectHello.Capabilities.Concat(new[] { "DIRECT_PREPARE_V1" }).ToArray() });
            fixture.Direct.Receive(1, new Dictionary<string, object> {
                ["type"] = "DIRECT_REQUEST", ["requestId"] = Guid.NewGuid().ToString("D"), ["reason"] = "WARM_BATCH" });
            fixture.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => fixture.State.Phase == WifiDirectPhase.JOINING, "speculative offer");
            using (var client = new TcpClient("127.0.0.1", DirectLanLease.ListenPort))
                Await(() => fixture.State.Phase == WifiDirectPhase.AUTHENTICATING, "speculative association");
            fixture.Now = 1000;
            Require(fixture.Lease.TryAuthenticate(), "speculative lease auth");
            fixture.Direct.Path(new LanPathUpdate { Ready = Lan, Direct = fixture.Lease });
            Require(fixture.State.Phase == WifiDirectPhase.READY, "speculative direct READY");
            fixture.Now = 20000;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY && fixture.Lease.IsReady,
                "READY entered from prewarm must not be killed at 15000ms while idle");
            fixture.Now = 300999;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.READY, "speculative READY 299999ms idle");
            fixture.Now = 301000;
            fixture.Direct.Tick(false, false);
            Require(fixture.State.Phase == WifiDirectPhase.OFF && !fixture.Lease.IsReady, "speculative READY 300000ms IDLE");
            Require(fixture.Direct.TryTurbo(1), "IDLE releases without cooldown");
        }
        Console.WriteLine("Windows coordinator: 120000ms offer, association held before READY, one authenticated owner, pending holds lease, speculative READY survives 15000ms and recycles at 300000ms IDLE.");
    }

    private static void CheckCredentialsAndCooldowns(string folder)
    {
        Directory.CreateDirectory(folder);
        const string pcPin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string phonePin = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        using (var first = new Coordinator("binding-a", pcPin, phonePin))
        using (var same = new Coordinator("binding-a", pcPin.ToUpperInvariant(), phonePin.ToUpperInvariant()))
        using (var other = new Coordinator("binding-b", pcPin, phonePin))
        {
            first.Path(DirectHello); same.Path(DirectHello); other.Path(DirectHello);
            Require(first.Direct.Enable(true).Accepted && same.Direct.Enable(true).Accepted && other.Direct.Enable(true).Accepted, "start seeded GO");
            string ssid = first.Platform.LastSsid, pass = first.Platform.LastPassword;
            Require(ssid == same.Platform.LastSsid && pass == same.Platform.LastPassword, "binding-scoped credentials deterministic");
            Require(ssid != other.Platform.LastSsid && pass != other.Platform.LastPassword, "different binding uses distinct credentials");
            Require(first.Direct.Enable(false).Accepted && first.Direct.Enable(true).Accepted, "restart after CLOSED");
            Require(first.Platform.LastSsid == ssid && first.Platform.LastPassword == pass, "CLOSED keeps stable credentials");
            first.Platform.Current.Failed("AUTH_FAILED");
            Pump();
            first.Now = 29999;
            Require(!first.Direct.TryTurbo(1), "AUTH_FAILED holds 30000ms cooldown");
            first.Now = 30000;
            Require(first.Direct.TryTurbo(1), "AUTH_FAILED cooldown expires at 30000ms");
            Require(first.Platform.LastSsid != ssid && first.Platform.LastPassword != pass, "AUTH_FAILED rotates credentials in memory");
        }
        using (var fixture = new Coordinator("binding-micro", pcPin, phonePin))
        using (var transfer = new DesktopTransfer("binding-micro", 42735, () => folder, (_, __) => UiErrorCode.NONE, () => { }, (_, __) => { }, _ => { }))
        {
            var small = Path.Combine(folder, "micro.bin");
            File.WriteAllBytes(small, new byte[4096]);
            fixture.Path(DirectHello);
            transfer.Ready(1, DirectHello, _ => 0, () => { }, _ => false);
            transfer.LargeBatch = () => Dispatcher.CurrentDispatcher.BeginInvoke(new Action(fixture.Direct.RequestLarge));
            transfer.TurboBudget = fixture.Direct.RemainingTurboMs;
            transfer.TurboBatch = path => Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
                { if (transfer.WaitingForTurbo(path) && !fixture.Direct.TryTurbo(path)) transfer.FallBack(path); }));
            fixture.Direct.FallBack = transfer.FallBack;
            using (fixture.Direct.Prepare(false))
            {
                fixture.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
                Pump();
                Require(transfer.Files(new[] { small }).Accepted, "micro file accepted");
            }
            Pump();
            Require(fixture.Messages.Count == 0 && fixture.Platform.Current.Disposals == 1 && fixture.State.Phase == WifiDirectPhase.OFF,
                "micro batch Prepare(false) emits zero DIRECT_OFFER/DIRECT_END");
            Require(fixture.Direct.TryTurbo(1), "silent CLOSED leaves zero cooldown");
            fixture.Platform.Current.Failed("JOIN_UNAVAILABLE");
            Pump();
            fixture.Now = 4999;
            Require(!fixture.Direct.TryTurbo(1), "transient failure holds 5000ms cooldown");
            fixture.Now = 5000;
            Require(fixture.Direct.TryTurbo(1), "transient cooldown expires at 5000ms");
        }
        Console.WriteLine("Windows coordinator: binding-scoped deterministic credentials, AUTH_FAILED rotation, micro-batch Prepare(false) zero offer/cooldown, 0s/5s/30s cooldown tiers verified.");
    }

    private static void CheckListenerFailure(string folder)
    {
        foreach (var trigger in new[] { "turbo", "remote", "large", "manual", "immediate" })
        foreach (bool busy in new[] { true, false })
        using (var fixture = new Coordinator())
        using (var transfer = new DesktopTransfer("fixture", 42735, () => folder, (_, __) => UiErrorCode.NONE, () => { }, (_, __) => { }, _ => { }))
        {
            fixture.Path(DirectHello);
            int fallbacks = 0, radio = 0;
            fixture.Direct.FallBack = path => { fallbacks++; transfer.FallBack(path); };
            transfer.Ready(1, DirectHello, _ => { radio++; return 0; }, () => { }, _ => false);
            transfer.LargeBatch = fixture.Direct.RequestLarge;
            transfer.TurboBatch = path => fixture.Direct.TryTurbo(path);
            var address = busy ? IPAddress.Loopback : IPAddress.Parse("192.0.2.123");
            var blocker = new TcpListener(IPAddress.Loopback, DirectLanLease.ListenPort);
            string id = Guid.NewGuid().ToString("D");
            if (trigger != "immediate")
            {
                var warm = fixture.Direct.Prepare(false);
                fixture.Platform.Current.AddressResult.SetResult(address);
                Pump();
                fixture.Now = 100;
                Require(fixture.Direct.RemainingTurboMs() == 6500, "GO address must precede promotion");
                warm.Dispose(); // queued release races the promotion below
            }
            try
            {
                if (busy) { blocker.ExclusiveAddressUse = true; blocker.Start(); }
                if (trigger == "turbo")
                    Require(transfer.Clipboard("image/png", new byte[262144]).Accepted && radio == 1 &&
                        !transfer.WaitingForTurbo(1), "medium batch falls back immediately");
                else if (trigger == "large")
                {
                    var file = Path.Combine(folder, "large.bin");
                    using (var stream = File.Create(file)) stream.SetLength(5242881);
                    Require(transfer.Files(new[] { file }).Accepted && radio == 0 &&
                        transfer.Snapshot().Single().Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY, "oversize stays paused");
                }
                else if (trigger == "manual")
                    Require(!fixture.Direct.Enable(true).Accepted, "manual listener error reported");
                else
                {
                    fixture.Direct.Receive(1, new Dictionary<string, object> {
                        ["type"] = "DIRECT_REQUEST", ["requestId"] = id, ["reason"] = "LARGE_BATCH" });
                    if (trigger == "immediate")
                    {
                        fixture.Platform.Current.AddressResult.SetResult(address);
                        Await(() => fallbacks == 1, "immediate failure");
                    }
                    Require(fixture.EndId == id, "end must match the remote request");
                }
                Require(fallbacks == 1 && fixture.Platform.Current.Disposals == 1 &&
                    fixture.Messages.SequenceEqual(new[] { "DIRECT_END" }) &&
                    fixture.EndCode == (busy ? "BUSY" : "JOIN_UNAVAILABLE"), "single listener failure cleanup: " + trigger);
            }
            finally { blocker.Stop(); }
            var stale = fixture.Platform.Current;
            fixture.Now += 4999;
            Require(!fixture.Direct.TryTurbo(1), "published failure cooldown");
            fixture.Now++;
            Require(fixture.Direct.TryTurbo(1), "retry after 5 seconds");
            stale.Failed("LEGACY_UNSUPPORTED");
            fixture.Platform.Current.AddressResult.SetResult(IPAddress.Loopback);
            Await(() => fixture.State.Phase == WifiDirectPhase.JOINING, "recovered listener");
            Require(fallbacks == 1 && stale.Disposals == 1 && fixture.Messages.Count == 2 &&
                fixture.Messages.Last() == "DIRECT_OFFER", "old failure and release cannot end retry");
        }
        Console.WriteLine("Immediate and four deferred triggers: busy/missing address, single cleanup, route fallback and retry verified.");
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
        internal string EndId, EndCode, OfferId;
        internal WifiDirectState State => Direct.Snapshot();

        internal Coordinator(string binding = "fixture", string pcPinHex = null, string androidPinHex = null)
        {
            Direct = new DesktopDirect(Dispatcher.CurrentDispatcher, binding, (path, frame) =>
            {
                var type = WireHeader.Read(frame).Type;
                Messages.Add(type);
                if (type == "DIRECT_OFFER") OfferId = TransferMessage.Read(frame).Text("requestId");
                if (type == "DIRECT_END")
                {
                    var end = TransferMessage.Read(frame);
                    EndId = end.Text("requestId");
                    EndCode = end.Text("code");
                }
                return 0;
            }, (client, lease) => Lease = lease, () => { }, () => Now, Platform,
                pcPinHex, androidPinHex);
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
        internal string LastSsid;
        internal string LastPassword;
        public string HardwareError() => Hardware;
        public IDesktopDirectGroup Start(string ssid, string password, Action<string> failed)
        {
            Require(ssid.StartsWith("DIRECT-PB-") && ssid.Length == 22 && password.Length == 32, "synthetic credential shape");
            Starts++;
            LastSsid = ssid;
            LastPassword = password;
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
