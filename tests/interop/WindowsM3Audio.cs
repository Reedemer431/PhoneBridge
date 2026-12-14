using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Interop;
using static WindowsM3Lifecycle;

internal static class WindowsM3Audio
{
    private const string Address = "020000000011";
    private const string PhoneEndpoint = "fixture-bound-phone";

    internal static void Run(string folder)
    {
        var container = Guid.NewGuid();
        Require(DesktopAudioPlatform.MatchesEndpoint(Address, null, container, container),
            "addressless A2DP device interface matches verified phone's container");
        Require(!DesktopAudioPlatform.MatchesEndpoint(Address, null, container, Guid.NewGuid()) &&
            !DesktopAudioPlatform.MatchesEndpoint(Address, null, Guid.Empty, Guid.Empty) &&
            !DesktopAudioPlatform.MatchesEndpoint(Address, "020000000022", container, container),
            "unidentified and conflicting audio endpoints are ignored");
        Require(DesktopAudioPlatform.MatchesEndpoint(Address, "02:00:00:00:00:11", Guid.Empty, Guid.Empty),
            "direct address identification still works");
        Console.WriteLine("A2DP endpoint identity: paired container fallback verified, conflicting devices ignored.");
        CheckOpenRetry(Path.Combine(folder, "retry"));

        Directory.CreateDirectory(folder);
        var binding = Guid.NewGuid().ToString("D");
        string statePath = Path.Combine(folder, "slots-v1.json");
        var phone = new VolumeState("phone-instance", 91, 1f);
        var pc = new VolumeState("pc-instance", 91, .65f); // PID alone could incorrectly select the PC source.
        var alternate = new VolumeState("phone-alternate-instance", 92, .8f);
        var output = new MixerOutput { Id = "render-1", Values = new[] { pc, phone } };
        var platform = new Platform();
        var store = new PairBindingStore(statePath);
        store.Save(new PairTransaction { BindingId = binding, TxId = Guid.NewGuid().ToString("D"), State = "COMMITTED",
            Confirmed = true, AndroidPin = new string('a', 64), PcPin = new string('b', 64) }, binding);
        File.WriteAllText(Path.Combine(folder, "audio-association-v1.txt"), binding + "|" + Address);

        using (var gateway = new DesktopLiveGateway(Dispatcher.CurrentDispatcher, new NativeCardHost(), statePath, platform,
            new DesktopAudioMixer(() => output)))
        {
            AudioState State() => gateway.GetSnapshot().Audio;
            Pump();
            Require(!State().DesiredEnabled && State().Actual == AudioActualState.OFF && !State().CanSetVolume, "first launch is off");
            Require(gateway.SetAudioEnabled(true).Accepted && State().DesiredEnabled, "persist on intent");
            platform.Current.Available("other-phone", "020000000022");
            Pump();
            Require(platform.Connections.Count == 0 && State().Actual == AudioActualState.WAITING_FOR_DEVICE, "other phone ignored");

            var failure = Connect(platform);
            failure.Finish(false);
            Await(() => State().Actual == AudioActualState.ERROR, "failed open reports error");
            Require(State().DesiredEnabled && failure.Disposals == 1 && State().Reason == UiErrorCode.PERMISSION_REQUIRED, "failed open released once");
            Console.WriteLine("R2 arrival other=ignored bound=opened failure=ERROR desired=true released=1");

            var current = Connect(platform);
            current.Finish(UiErrorCode.NONE, opened: false);
            Pump();
            Require(State().Actual == AudioActualState.OPENING && current.Disposals == 0,
                "WinRT success can arrive before the Opened notification");
            current.EnterOpened();
            Await(() => State().Actual == AudioActualState.PLAYING_READY, "bound phone ready");
            Console.WriteLine("A2DP delayed Opened event: Success with Closed keeps the receiver; subsequent Opened reaches PLAYING_READY.");
            Require(!State().CanSetVolume && gateway.SetAudioMuted(true).ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE, "unattributed playback retains on intent without mixer writes");
            WriteProof(folder, binding, output.Id, phone);
            platform.RaiseOutput();
            Await(() => State().CanSetVolume, "identify exact phone session");
            Require(State().Volume == 100 && gateway.SetAudioVolume(20).Accepted && State().Volume == 20, "100% to 20% in the live gateway");
            Require(gateway.SetAudioMuted(true).Accepted && State().Muted && phone.Muted, "muting exact phone session");
            Require(gateway.SetAudioMuted(false).Accepted && gateway.SetAudioVolume(100).Accepted && !State().Muted && State().Volume == 100, "restore phone only");
            Require(gateway.SetAudioVolume(101).ErrorCode == UiErrorCode.INVALID_ARGUMENT && pc.Writes == 0 && pc.Volume == .65f &&
                !pc.Muted && output.Master == .72f && phone.Writes == 4 && output.Leases == 0, "PC and master volume unchanged, mixer references released");
            Console.WriteLine("R1 gateway output=render-1 bound=100,20,mute,unmute,100 setters=4 pcWrites=0 pc=65 master=72 activeSessionHandles=0");

            phone.StartTicks++;
            Require(gateway.SetAudioMuted(true).ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE && phone.Writes == 4,
                "reused process identifier cannot satisfy the previous attribution");
            phone.StartTicks--;
            output.Values = new[] { phone, new VolumeState(phone.Id, phone.Pid, .35f), pc };
            Require(gateway.SetAudioVolume(10).ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE && !State().CanSetVolume &&
                phone.Writes == 4 && output.Leases == 0, "ambiguous identities never select a session");
            output.Values = new[] { alternate, pc };
            output.Id = "render-2";
            Require(gateway.SetAudioMuted(true).ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE && output.Leases == 0,
                "writes revalidate output before an asynchronous device callback");
            platform.RaiseOutput();
            Pump();
            Require(!State().CanSetVolume && State().DesiredEnabled && State().Actual == AudioActualState.PLAYING_READY,
                "switch revokes volume while preserving playback switch");
            WriteProof(folder, binding, output.Id, alternate);
            platform.RaiseOutput();
            Await(() => State().CanSetVolume && State().Volume == 80, "new output separately qualified");
            Require(gateway.SetAudioVolume(20).Accepted && alternate.Volume == .2f && phone.Volume == 1f && phone.Writes == 4,
                "volume reaches only the new qualified session");
            output.Values = new[] { pc };
            platform.RaiseOutput();
            Await(() => !State().CanSetVolume, "session disappeared");
            Require(gateway.SetAudioMuted(true).ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE && alternate.Writes == 1 &&
                pc.Writes == 0 && output.Master == .72f && output.Leases == 0, "removed session and unrelated sources never controlled");
            Console.WriteLine("R1 reusedProcess=blocked ambiguous=blocked outputChanged=revoked newOutput=requalified vanished=revoked oldWrites=4 newWrites=1 pcWrites=0 master=72 activeSessionHandles=0");

            platform.Current.Removed(PhoneEndpoint);
            Await(() => State().Actual == AudioActualState.WAITING_FOR_DEVICE, "bound phone departed");
            Require(current.Disposals == 1 && State().DesiredEnabled, "departed connection released without changing intent");
            var late = Connect(platform);
            var oldWatcher = platform.Current;
            Require(gateway.SetAudioEnabled(false).Accepted && State().Actual == AudioActualState.OFF && late.Disposals == 1 && oldWatcher.Disposals == 1,
                "off releases pending open and watcher");
            Require(gateway.SetAudioEnabled(true).Accepted, "rapid enable");
            oldWatcher.Available(PhoneEndpoint, Address);
            late.Finish(true);
            Pump();
            Require(State().Actual == AudioActualState.WAITING_FOR_DEVICE && platform.Connections.Count == 3,
                "stale arrival and open cannot reopen after rapid switch");
            var resumed = Connect(platform);
            resumed.Finish(true);
            Await(() => State().Actual == AudioActualState.PLAYING_READY, "audio reconnect");
            platform.RaisePower(true);
            Await(() => State().Actual == AudioActualState.WAITING_FOR_DEVICE && resumed.Disposals == 1, "suspend releases the connection");
            var watches = platform.Watchers.Count;
            platform.RaisePower(false);
            Await(() => platform.Watchers.Count == watches + 1, "resume watches for the bound device");
            var afterPower = Connect(platform);
            afterPower.Finish(true);
            Await(() => State().Actual == AudioActualState.PLAYING_READY, "resume reconnects");
            var pausedWatcher = platform.Current;
            int openCount = platform.Connections.Count;
            Require(gateway.SetConnectionEnabled(false).Accepted && gateway.SetConnectionEnabled(false).Accepted,
                "manual disconnect is idempotent");
            var paused = gateway.GetSnapshot();
            Require(paused.Binding.BindingId == binding && paused.Link.ManuallyDisconnected &&
                paused.Link.Mode == LinkMode.DISCONNECTED && paused.Audio.DesiredEnabled &&
                paused.Audio.Actual == AudioActualState.OFF && !paused.Audio.CanSetVolume &&
                afterPower.Disposals == 1 && pausedWatcher.Disposals == 1, "manual disconnect preserves binding and intent, releases audio");
            pausedWatcher.Available(PhoneEndpoint, Address);
            Pump();
            Require(platform.Connections.Count == openCount, "manual pause ignores stale audio watcher");

            Require(gateway.SetConnectionEnabled(true).Accepted && !gateway.GetSnapshot().Link.ManuallyDisconnected,
                "manual reconnect enables the live host");
            var manualResume = Connect(platform);
            manualResume.Finish(true);
            Await(() => State().Actual == AudioActualState.PLAYING_READY, "manual reconnect restores desired audio");
            manualResume.Drop();
            Await(() => State().Actual == AudioActualState.WAITING_FOR_DEVICE && manualResume.Disposals == 1, "connection drop releases resources once");
            Console.WriteLine("Manual connection LIVE gateway: retained binding, audio OFF with intent, stale watcher ignored, reconnect PLAYING_READY.");
            Require(State().DesiredEnabled && gateway.UnbindDevice().Accepted, "persist intent across link and unbind");
            Pump();
            Require(State().DesiredEnabled && !State().CanSetVolume && platform.Current.Disposals == 1,
                "unbinding invalidates attributed audio and stops watching old phone");
            Console.WriteLine("R2 removal=released rapidOffOn=waiting staleOpen=ignored suspend=released resume=reopened connectionDrop=released unbind=invalidated persisted=on");
        }
        Require(platform.Watchers.All(watch => watch.Disposals == 1) && platform.Connections.All(connection => connection.Disposals == 1) &&
            platform.Disposals == 1, "every watcher, connection and platform is released exactly once");
        using (var audio = new DesktopAudio(Dispatcher.CurrentDispatcher, folder, () => { }, new Platform()))
        {
            Require(audio.Snapshot().DesiredEnabled && audio.Enable(false).Accepted && audio.Snapshot().Actual == AudioActualState.OFF,
                "intent survives process recreation and can be disabled");
        }
        Console.WriteLine("R2 released connections={0} watchers={1} platform=1 restartIntent=on", platform.Connections.Count, platform.Watchers.Count);
    }

    private static void CheckOpenRetry(string folder)
    {
        Directory.CreateDirectory(folder);
        var binding = Guid.NewGuid().ToString("D");
        File.WriteAllText(Path.Combine(folder, "audio-association-v1.txt"), binding + "|" + Address);
        var platform = new Platform();
        using (var audio = new DesktopAudio(Dispatcher.CurrentDispatcher, folder, () => { }, platform))
        {
            audio.Bind(binding);
            Require(audio.Enable(true).Accepted, "enable A2DP retry fixture");
            var connection = Connect(platform);
            connection.Finish(UiErrorCode.LINK_UNAVAILABLE, opened: false);
            Await(() => audio.Snapshot().Reason == UiErrorCode.LINK_UNAVAILABLE &&
                audio.Snapshot().Actual == AudioActualState.WAITING_FOR_DEVICE, "timeout waits to retry");
            Await(() => connection.Opens == 2, "retry starts with no additional watcher event");
            Require(platform.Connections.Count == 1 && connection.Disposals == 0, "retry keeps the registered receiver");
            connection.Finish(true);
            Await(() => audio.Snapshot().Actual == AudioActualState.PLAYING_READY, "retry reopens the receiver");

            connection.Drop();
            Await(() => audio.Snapshot().Actual == AudioActualState.WAITING_FOR_DEVICE, "dropped audio schedules reconnect");
            audio.SetConnectionPaused(true);
            var timer = Stopwatch.StartNew();
            Await(() => timer.ElapsedMilliseconds >= 2200, "wait past the cancelled retry");
            Require(platform.Connections.Count == 1 && audio.Snapshot().DesiredEnabled &&
                audio.Snapshot().Actual == AudioActualState.OFF, "manual pause cancels the pending reconnect");
        }
        Console.WriteLine("A2DP timeout retries the same receiver; manual disconnect cancels the scheduled reconnect.");
    }

    private static Connection Connect(Platform platform)
    {
        int before = platform.Connections.Count;
        platform.Current.Available(PhoneEndpoint, "02:00:00:00:00:11");
        Await(() => platform.Connections.Count == before + 1 && platform.Connections.Last().Opens == 1, "one connection to the verified endpoint");
        return platform.Connections.Last();
    }

    private static void WriteProof(string folder, string binding, string outputId, VolumeState session) =>
        File.WriteAllLines(Path.Combine(folder, AudioSessionAttribution.FileName), new[] {
            "1", binding, Address, PhoneEndpoint, outputId, session.Id, session.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            session.StartTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });

    private sealed class Platform : IDesktopAudioPlatform
    {
        internal readonly List<Watcher> Watchers = new List<Watcher>();
        internal readonly List<Connection> Connections = new List<Connection>();
        internal Watcher Current => Watchers.Last();
        internal int Disposals;
        public event Action<bool> PowerChanged;
        public event Action OutputChanged;
        public IDesktopAudioWatcher Watch(string verifiedAddress, Action<string, string> available, Action<string> removed)
        {
            Require(verifiedAddress == Address, "watcher uses the binding's verified Bluetooth address");
            var watcher = new Watcher(available, removed); Watchers.Add(watcher); return watcher;
        }
        public IDesktopAudioConnection Connect(string endpoint)
        { Require(endpoint == PhoneEndpoint, "only bound endpoint opens"); var connection = new Connection(); Connections.Add(connection); return connection; }
        public Task<string> OutputName() => Task.FromResult("Controlled render output");
        internal void RaisePower(bool suspended) => PowerChanged?.Invoke(suspended);
        internal void RaiseOutput() => OutputChanged?.Invoke();
        public void Dispose() { Disposals++; }
    }

    private sealed class Watcher : IDesktopAudioWatcher
    {
        internal readonly Action<string, string> Available;
        internal readonly Action<string> Removed;
        internal int Disposals;
        internal Watcher(Action<string, string> available, Action<string> removed) { Available = available; Removed = removed; }
        public void Start() { }
        public void Dispose() { Disposals++; }
    }

    private sealed class Connection : IDesktopAudioConnection
    {
        private TaskCompletionSource<UiErrorCode> _open;
        internal int Disposals, Opens;
        public event Action StateChanged;
        public bool IsOpen { get; private set; }
        public Task Start() => Task.CompletedTask;
        public Task<UiErrorCode> Open()
        {
            Opens++;
            _open = new TaskCompletionSource<UiErrorCode>();
            return _open.Task;
        }
        internal void Finish(bool opened) => Finish(opened ? UiErrorCode.NONE : UiErrorCode.PERMISSION_REQUIRED, opened);
        internal void Finish(UiErrorCode status, bool opened) { IsOpen = opened; _open.SetResult(status); }
        internal void EnterOpened() { IsOpen = true; StateChanged?.Invoke(); }
        internal void Drop() { IsOpen = false; StateChanged?.Invoke(); }
        public void Dispose() { Disposals++; }
    }

    private sealed class VolumeState
    {
        internal readonly string Id;
        internal readonly uint Pid;
        internal long StartTicks = 1000000;
        internal float Volume;
        internal bool Muted;
        internal int Writes;
        internal VolumeState(string id, uint pid, float volume) { Id = id; Pid = pid; Volume = volume; }
    }

    private sealed class MixerOutput : IDesktopAudioOutput
    {
        public string Id { get; set; }
        public bool IsCurrent => true;
        internal VolumeState[] Values;
        internal readonly float Master = .72f;
        internal int Leases;
        public IEnumerable<IDesktopAudioSessionVolume> Sessions() => Values.Select(value => new VolumeHandle(this, value));
        public void Dispose() { }

        private sealed class VolumeHandle : IDesktopAudioSessionVolume
        {
            private readonly MixerOutput _output;
            private readonly VolumeState _state;
            internal VolumeHandle(MixerOutput output, VolumeState state) { _output = output; _state = state; _output.Leases++; }
            public string InstanceId => _state.Id;
            public uint ProcessId => _state.Pid;
            public long ProcessStartTicks => _state.StartTicks;
            public bool CanControl => true;
            public float Volume { get => _state.Volume; set { _state.Volume = value; _state.Writes++; } }
            public bool Muted { get => _state.Muted; set { _state.Muted = value; _state.Writes++; } }
            public void Dispose() { _output.Leases--; }
        }
    }
}
