using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    internal sealed class DesktopAudio : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Action _changed;
        private readonly IDesktopAudioPlatform _platform;
        private readonly DesktopAudioMixer _mixer;
        private readonly DispatcherTimer _retryTimer;
        private readonly string _intent, _association, _attribution;
        private IDesktopAudioWatcher _watcher;
        private IDesktopAudioConnection _connection;
        private Action _connectionChanged;
        private TaskCompletionSource<bool> _openConfirmation;
        private object _watchToken;
        private string _retryEndpoint;
        private string _binding, _address, _endpoint, _output = String.Empty;
        private long _generation, _outputRevision;
        private bool _desired, _suspended, _connectionPaused, _disposed, _canSetVolume, _muted;
        private volatile bool _playbackActive;
        internal bool PlaybackActive => _playbackActive;
        private int _volume = 100;
        private int _retrySeconds = 2;
        private AudioActualState _actual;
        private UiErrorCode _reason;

        internal DesktopAudio(Dispatcher dispatcher, string folder, Action changed,
            IDesktopAudioPlatform platform = null, DesktopAudioMixer mixer = null)
        {
            _dispatcher = dispatcher;
            _changed = changed;
            _platform = platform ?? new DesktopAudioPlatform();
            _mixer = mixer ?? new DesktopAudioMixer();
            _retryTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
            _retryTimer.Tick += RetryOpen;
            _intent = Path.Combine(folder, "audio-intent-v1.txt");
            _association = Path.Combine(folder, "audio-association-v1.txt");
            _attribution = Path.Combine(folder, AudioSessionAttribution.FileName);
            _desired = Read(_intent) == "enabled";
            _actual = _desired ? AudioActualState.WAITING_FOR_DEVICE : AudioActualState.OFF;
            _platform.PowerChanged += PowerChanged;
            _platform.OutputChanged += OutputChanged;
        }

        internal AudioState Snapshot() => new AudioState { DesiredEnabled = _desired, Actual = _actual,
            CanSetVolume = _canSetVolume, Reason = _reason, Volume = _volume, Muted = _muted, OutputDeviceName = _output };

        internal string VerifiedAddress => _address;
        internal bool HasAssociation(string binding) => binding != null && _binding == binding && _address != null;

        internal void Bind(string binding)
        {
            if (_disposed || _binding == binding) return;
            _binding = binding;
            var saved = Read(_association).Split('|');
            _address = binding != null && saved.Length == 2 && saved[0] == binding ? NormalizeAddress(saved[1]) : null;
            Restart();
        }

        internal void Verify(string binding, string address)
        {
            address = NormalizeAddress(address);
            if (_disposed || binding == null || _binding != binding || address == null || _address == address) return;
            // RFCOMM supplied this address after system pairing, pinned TLS and the committed binding's HELLO.
            _address = address;
            try { Save(_association, binding + "|" + address); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            Restart();
        }

        internal UiCommandResult Enable(bool enabled)
        {
            if (_desired != enabled)
            {
                try { Save(_intent, enabled ? "enabled" : "disabled"); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                { return DesktopTransfer.Failure(UiErrorCode.PLATFORM_ERROR); }
                _desired = enabled;
                Restart();
            }
            return UiCommandResult.Ok(Guid.NewGuid().ToString("D"), enabled ? "已开启手机声音" : "已关闭手机声音");
        }

        internal void SetConnectionPaused(bool paused)
        {
            if (_disposed || _connectionPaused == paused) return;
            _connectionPaused = paused;
            Restart();
        }

        internal UiCommandResult SetVolume(int percent) => ChangeMixer(session => session.Volume = percent / 100f);

        internal UiCommandResult SetMuted(bool muted) => ChangeMixer(session => session.Muted = muted);

        internal void RefreshMixer()
        {
            if (_actual == AudioActualState.PLAYING_READY) ReadMixer(null);
        }

        internal static UiCommandResult MixerUnavailable() =>
            UiCommandResult.Fail(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, "此设备的手机音量暂不可单独控制");

        private UiCommandResult ChangeMixer(Action<IDesktopAudioSessionVolume> update) => ReadMixer(update)
            ? UiCommandResult.Ok(Guid.NewGuid().ToString("D"), "已更新手机音量")
            : MixerUnavailable();

        private bool ReadMixer(Action<IDesktopAudioSessionVolume> update)
        {
            if (_actual != AudioActualState.PLAYING_READY) return false;
            int volume = 100;
            bool muted = false, available = false, playing = false;
            try
            {
                if (_connection?.IsOpen == true)
                {
                    var proof = AudioSessionAttribution.Load(_attribution, _binding, _address, _endpoint);
                    available = _mixer.Use(proof, session =>
                    {
                        update?.Invoke(session);
                        volume = Math.Max(0, Math.Min(100, (int)Math.Round(session.Volume * 100)));
                        muted = session.Muted;
                        playing = CoreAudioOutput.IsActive(session);
                    });
                }
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
            // An open A2DP connection can be idle. Only use a qualified render session.
            _playbackActive = available && playing;
            SetMixerState(available, volume, muted);
            return available;
        }

        private void SetMixerState(bool available, int volume = 100, bool muted = false)
        {
            if (!available) { volume = 100; muted = false; }
            var reason = available ? UiErrorCode.NONE : UiErrorCode.AUDIO_SESSION_UNAVAILABLE;
            if (_canSetVolume == available && _reason == reason && _volume == volume && _muted == muted) return;
            _canSetVolume = available;
            _reason = reason;
            _volume = volume;
            _muted = muted;
            _changed();
        }

        private void Restart()
        {
            Stop();
            State(_desired && !_connectionPaused ? AudioActualState.WAITING_FOR_DEVICE : AudioActualState.OFF);
            if (!_desired || _disposed || _suspended || _connectionPaused || _address == null) return;
            var token = new object();
            _watchToken = token;
            try
            {
                _watcher = _platform.Watch(_address, (endpoint, address) => Post(() =>
                {
                    if (_watchToken == token && _connection == null && !_retryTimer.IsEnabled && NormalizeAddress(address) == _address)
                        _ = Open(endpoint);
                }), endpoint => Post(() =>
                {
                    if (_watchToken != token || (endpoint != _endpoint && endpoint != _retryEndpoint)) return;
                    CancelRetry();
                    DropConnection();
                    State(AudioActualState.WAITING_FOR_DEVICE);
                }));
                _watcher.Start();
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error))
            { Stop(); State(AudioActualState.ERROR, OpenErrorCode(error)); }
        }

        private async Task Open(string endpoint)
        {
            long generation = ++_generation;
            try
            {
                var connection = _platform.Connect(endpoint);
                if (connection == null) { State(AudioActualState.ERROR, UiErrorCode.PLATFORM_ERROR); return; }
                _connection = connection;
                _endpoint = endpoint;
                _connectionChanged = () => Post(() => ConnectionChanged(connection));
                connection.StateChanged += _connectionChanged;
                State(AudioActualState.OPENING);
                await connection.Start();
                if (generation == _generation) await OpenStarted(connection, generation);
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error) || error is OperationCanceledException)
            {
                if (generation == _generation) OpeningFailed(endpoint, OpenErrorCode(error));
            }
        }

        private async Task OpenStarted(IDesktopAudioConnection connection, long generation)
        {
            try
            {
                State(AudioActualState.OPENING);
                var result = connection.IsOpen ? UiErrorCode.NONE : await connection.Open();
                if (generation != _generation) return;
                if (result == UiErrorCode.NONE && !connection.IsOpen)
                {
                    // OpenAsync can return Success while State is still Closed. Keep the receiver registered.
                    var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _openConfirmation = confirmation;
                    await Task.WhenAny(confirmation.Task, Task.Delay(TimeSpan.FromSeconds(3)));
                    if (generation != _generation) return;
                    _openConfirmation = null;
                }
                if (connection.IsOpen) MarkReady();
                else if (result == UiErrorCode.NONE || result == UiErrorCode.LINK_UNAVAILABLE) ScheduleRetry(_endpoint);
                else OpeningFailed(_endpoint, result);
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error) || error is OperationCanceledException)
            {
                if (generation == _generation) OpeningFailed(_endpoint, OpenErrorCode(error));
            }
        }

        private void ConnectionChanged(IDesktopAudioConnection connection)
        {
            if (_connection != connection) return;
            try
            {
                if (connection.IsOpen)
                {
                    _openConfirmation?.TrySetResult(true);
                    if (_retryTimer.IsEnabled) MarkReady();
                    return;
                }
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
            if (_actual != AudioActualState.PLAYING_READY) return;
            var endpoint = _endpoint;
            DropConnection();
            ScheduleRetry(endpoint);
        }

        private void MarkReady()
        {
            CancelRetry();
            State(AudioActualState.PLAYING_READY, UiErrorCode.AUDIO_SESSION_UNAVAILABLE);
            RefreshMixer();
            _ = UpdateOutput();
        }

        private void OpeningFailed(string endpoint, UiErrorCode reason)
        {
            DropConnection();
            if (reason == UiErrorCode.LINK_UNAVAILABLE) ScheduleRetry(endpoint);
            else State(AudioActualState.ERROR, reason);
        }

        private void ScheduleRetry(string endpoint)
        {
            _retryEndpoint = endpoint;
            _retryTimer.Interval = TimeSpan.FromSeconds(_retrySeconds);
            _retrySeconds = Math.Min(_retrySeconds * 2, 30);
            _retryTimer.Start();
            State(AudioActualState.WAITING_FOR_DEVICE, UiErrorCode.LINK_UNAVAILABLE);
        }

        private void RetryOpen(object sender, EventArgs args)
        {
            _retryTimer.Stop();
            var endpoint = _retryEndpoint;
            _retryEndpoint = null;
            if (_connection != null) _ = OpenStarted(_connection, _generation);
            else if (endpoint != null) _ = Open(endpoint);
        }

        private void CancelRetry()
        {
            _retryTimer.Stop();
            _retryEndpoint = null;
            _retrySeconds = 2;
        }

        internal static UiErrorCode OpenErrorCode(Exception error)
        {
            switch (unchecked((uint)error.HResult))
            {
                case 0x80070005: return UiErrorCode.PERMISSION_REQUIRED;
                case 0x80070015: // ERROR_NOT_READY
                case 0x8007048F: // ERROR_DEVICE_NOT_CONNECTED
                case 0x800705B4: return UiErrorCode.LINK_UNAVAILABLE; // ERROR_TIMEOUT
            }
            return error is OperationCanceledException ? UiErrorCode.LINK_UNAVAILABLE : UiErrorCode.PLATFORM_ERROR;
        }

        private void OutputChanged() => Post(() =>
        {
            if (_actual != AudioActualState.PLAYING_READY) return;
            _output = String.Empty;
            _playbackActive = false;
            SetMixerState(false);
            _changed();
            _ = UpdateOutput();
            Post(RefreshMixer);
        });

        private async Task UpdateOutput()
        {
            var generation = _generation;
            var revision = ++_outputRevision;
            try
            {
                var output = await _platform.OutputName();
                if (generation == _generation && revision == _outputRevision && _output != output)
                { _output = output; _changed(); }
            }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
        }

        private void PowerChanged(bool suspended) => Post(() =>
        {
            if (_suspended == suspended) return;
            _suspended = suspended;
            Restart();
        });

        private void Post(Action invoke) => _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) invoke(); }));

        private void DropConnection()
        {
            _generation++;
            _openConfirmation?.TrySetResult(false);
            _openConfirmation = null;
            var connection = _connection;
            _connection = null;
            _endpoint = null;
            _output = String.Empty;
            _playbackActive = false;
            _canSetVolume = _muted = false;
            _volume = 100;
            if (connection == null) return;
            connection.StateChanged -= _connectionChanged;
            _connectionChanged = null;
            try { connection.Dispose(); }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
        }

        private void Stop()
        {
            CancelRetry();
            _watchToken = null;
            var watcher = _watcher;
            _watcher = null;
            try { watcher?.Dispose(); }
            catch (Exception error) when (DesktopBluetooth.IsUnavailable(error)) { }
            DropConnection();
        }

        private void State(AudioActualState actual, UiErrorCode reason = UiErrorCode.NONE)
        { _actual = actual; _reason = reason; _changed(); }

        internal static string NormalizeAddress(string address)
        {
            var hex = address?.Replace(":", "").Replace("-", "").ToLowerInvariant();
            return hex?.Length == 12 && hex.All(Uri.IsHexDigit) ? hex : null;
        }

        private static string Read(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : String.Empty; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return String.Empty; }
        }

        private static void Save(string path, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, value);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _platform.PowerChanged -= PowerChanged;
            _platform.OutputChanged -= OutputChanged;
            try { Stop(); }
            finally { _platform.Dispose(); }
        }
    }
}
