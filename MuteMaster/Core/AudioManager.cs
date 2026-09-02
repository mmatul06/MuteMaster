using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace MuteMaster.Core
{
    public class AudioDevice
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsDefault { get; set; } = false;
        public override string ToString() => Name;
    }

    /// <summary>
    /// Owns the WASAPI endpoints. Resolved devices are cached and disposed
    /// deterministically, mute state is mirrored from Windows via endpoint
    /// notifications, and level capture only runs while something needs it.
    /// </summary>
    public static class AudioManager
    {
        // _levelLock may be taken before _deviceLock, never the other way round.
        private static readonly object _levelLock  = new();
        private static readonly object _deviceLock = new();

        private static readonly MMDeviceEnumerator _enumerator = new();
        private static readonly DeviceNotificationClient _notifications = new();
        private static readonly Timer _deviceChangeDebounce = new(400) { AutoReset = false };

        // Cached endpoints for the currently selected devices.
        private static MMDevice? _input;
        private static MMDevice? _output;
        private static string _inputId  = string.Empty;
        private static string _outputId = string.Empty;

        // Last known mute state — de-duplicates events and answers queries
        // while an endpoint is momentarily unavailable.
        private static bool? _lastMicMuted;
        private static bool? _lastOutputMuted;

        // Level capture.
        private static WasapiCapture? _capture;
        private static MMDevice? _captureDevice;
        private static Timer? _levelTimer;
        private static float _peakLevel;
        private static bool _levelWanted;
        private static bool _captureStale;

        private static bool _registered;

        public static event Action<float>? MicLevelChanged;
        public static event Action<bool>?  MicMuteChanged;
        public static event Action<bool>?  OutputMuteChanged;

        /// <summary>Raised when endpoints are added, removed or re-defaulted.</summary>
        public static event Action? DevicesChanged;

        static AudioManager()
        {
            _deviceChangeDebounce.Elapsed += (s, e) => HandleDeviceChange();
        }

        // -- Lifecycle -------------------------------------------------

        public static void Initialize(string inputId, string outputId)
        {
            lock (_deviceLock)
            {
                _inputId  = inputId  ?? string.Empty;
                _outputId = outputId ?? string.Empty;
                if (!_registered)
                {
                    try
                    {
                        _enumerator.RegisterEndpointNotificationCallback(_notifications);
                        _registered = true;
                    }
                    catch { }
                }
            }
            RefreshMuteState();
        }

        /// <summary>Point the manager at different endpoints (settings changed).</summary>
        public static void SetActiveDevices(string inputId, string outputId)
        {
            bool inputChanged;
            lock (_deviceLock)
            {
                inputId  ??= string.Empty;
                outputId ??= string.Empty;
                inputChanged = _inputId != inputId;
                if (!inputChanged && _outputId == outputId) return;

                if (inputChanged) { DetachInput(); _inputId = inputId; }
                if (_outputId != outputId) { DetachOutput(); _outputId = outputId; }
            }

            RefreshMuteState();
            if (inputChanged) RestartLevelMonitoring();
        }

        public static void Dispose()
        {
            try { _deviceChangeDebounce.Stop(); _deviceChangeDebounce.Dispose(); } catch { }
            StopLevelMonitoring();
            lock (_deviceLock)
            {
                if (_registered)
                {
                    try { _enumerator.UnregisterEndpointNotificationCallback(_notifications); } catch { }
                    _registered = false;
                }
                DetachInput();
                DetachOutput();
            }
            try { _enumerator.Dispose(); } catch { }
        }

        // -- Device lists ----------------------------------------------

        public static List<AudioDevice> GetInputDevices()
            => GetDevices(DataFlow.Capture, Role.Communications);

        public static List<AudioDevice> GetOutputDevices()
            => GetDevices(DataFlow.Render, Role.Multimedia);

        /// <summary>
        /// Id of the endpoint Windows currently treats as default, matching the
        /// role this app resolves each direction with.
        /// </summary>
        public static string GetDefaultDeviceId(bool input)
        {
            try
            {
                using var device = _enumerator.GetDefaultAudioEndpoint(
                    input ? DataFlow.Capture : DataFlow.Render,
                    input ? Role.Communications : Role.Multimedia);
                return device?.ID ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        private static List<AudioDevice> GetDevices(DataFlow flow, Role role)
        {
            var list = new List<AudioDevice>();
            try
            {
                string defaultName = "Windows Default";
                try
                {
                    using var def = _enumerator.GetDefaultAudioEndpoint(flow, role);
                    defaultName = $"Windows Default ({def.FriendlyName})";
                }
                catch { }

                list.Add(new AudioDevice { Id = "", Name = defaultName, IsDefault = true });

                foreach (var d in _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                {
                    try { list.Add(new AudioDevice { Id = d.ID, Name = d.FriendlyName }); }
                    catch { }
                    finally { try { d.Dispose(); } catch { } }
                }
            }
            catch { }
            return list;
        }

        // -- Endpoint resolution (cached) ------------------------------

        private static MMDevice? OpenEndpoint(DataFlow flow, Role role, string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                try
                {
                    var d = _enumerator.GetDevice(id);
                    if (d != null && d.State == DeviceState.Active) return d;
                    try { d?.Dispose(); } catch { }
                }
                catch { }
            }
            try { return _enumerator.GetDefaultAudioEndpoint(flow, role); }
            catch { return null; }
        }

        private static bool IsUsable(MMDevice? d)
        {
            if (d == null) return false;
            try { return d.State == DeviceState.Active; }
            catch { return false; }
        }

        /// <summary>Caller must hold <see cref="_deviceLock"/>.</summary>
        private static MMDevice? ResolveInputLocked()
        {
            if (IsUsable(_input)) return _input;

            DetachInput();
            _input = OpenEndpoint(DataFlow.Capture, Role.Communications, _inputId);
            if (_input != null)
            {
                try { _input.AudioEndpointVolume.OnVolumeNotification += OnInputVolumeNotification; }
                catch { }
            }
            return _input;
        }

        /// <summary>Caller must hold <see cref="_deviceLock"/>.</summary>
        private static MMDevice? ResolveOutputLocked()
        {
            if (IsUsable(_output)) return _output;

            DetachOutput();
            _output = OpenEndpoint(DataFlow.Render, Role.Multimedia, _outputId);
            if (_output != null)
            {
                try { _output.AudioEndpointVolume.OnVolumeNotification += OnOutputVolumeNotification; }
                catch { }
            }
            return _output;
        }

        private static void DetachInput()
        {
            if (_input == null) return;
            try { _input.AudioEndpointVolume.OnVolumeNotification -= OnInputVolumeNotification; } catch { }
            try { _input.Dispose(); } catch { }
            _input = null;
        }

        private static void DetachOutput()
        {
            if (_output == null) return;
            try { _output.AudioEndpointVolume.OnVolumeNotification -= OnOutputVolumeNotification; } catch { }
            try { _output.Dispose(); } catch { }
            _output = null;
        }

        // -- Mute state, mirrored from Windows -------------------------

        private static void OnInputVolumeNotification(AudioVolumeNotificationData data)
            => RaiseMicMute(data.Muted);

        private static void OnOutputVolumeNotification(AudioVolumeNotificationData data)
            => RaiseOutputMute(data.Muted);

        // Events are always raised outside the locks: handlers marshal to the
        // UI thread, and holding a lock across that invites deadlock.
        private static void RaiseMicMute(bool muted)
        {
            if (_lastMicMuted == muted) return;
            _lastMicMuted = muted;
            MicMuteChanged?.Invoke(muted);
        }

        private static void RaiseOutputMute(bool muted)
        {
            if (_lastOutputMuted == muted) return;
            _lastOutputMuted = muted;
            OutputMuteChanged?.Invoke(muted);
        }

        /// <summary>Re-reads both endpoints and raises events if anything moved.</summary>
        public static void RefreshMuteState()
        {
            bool? mic = ReadMicMuted();
            bool? spk = ReadOutputMuted();
            if (mic.HasValue) RaiseMicMute(mic.Value);
            if (spk.HasValue) RaiseOutputMute(spk.Value);
        }

        private static bool? ReadMicMuted()
        {
            lock (_deviceLock)
            {
                try { return ResolveInputLocked()?.AudioEndpointVolume.Mute; }
                catch { return null; }
            }
        }

        private static bool? ReadOutputMuted()
        {
            lock (_deviceLock)
            {
                try { return ResolveOutputLocked()?.AudioEndpointVolume.Mute; }
                catch { return null; }
            }
        }

        public static bool IsMicMuted()
        {
            bool? m = ReadMicMuted();
            if (m.HasValue) RaiseMicMute(m.Value);
            return m ?? _lastMicMuted ?? false;
        }

        public static bool IsOutputMuted()
        {
            bool? m = ReadOutputMuted();
            if (m.HasValue) RaiseOutputMute(m.Value);
            return m ?? _lastOutputMuted ?? false;
        }

        // -- Mute control ----------------------------------------------

        public static void SetMicMute(bool mute) => SetMicMute(mute, playSound: true);

        public static void SetMicMuteNoSound(bool mute) => SetMicMute(mute, playSound: false);

        private static void SetMicMute(bool mute, bool playSound)
        {
            bool changed;
            lock (_deviceLock)
            {
                var dev = ResolveInputLocked();
                if (dev == null) return;
                try
                {
                    var vol = dev.AudioEndpointVolume;
                    changed = vol.Mute != mute;
                    if (changed) vol.Mute = mute;
                }
                catch { return; }
            }

            // The endpoint notification normally raises this, but that callback
            // is best-effort — raise here too, de-duplicated by RaiseMicMute.
            RaiseMicMute(mute);

            if (changed && playSound && SettingsManager.Current.ToggleSoundEnabled)
                Task.Run(() => PlaySound(mute));
        }

        public static void ToggleMicMute() => SetMicMute(!IsMicMuted(), playSound: true);

        public static void SetOutputMute(bool mute)
        {
            lock (_deviceLock)
            {
                var dev = ResolveOutputLocked();
                if (dev == null) return;
                try
                {
                    var vol = dev.AudioEndpointVolume;
                    if (vol.Mute != mute) vol.Mute = mute;
                }
                catch { return; }
            }
            RaiseOutputMute(mute);
        }

        public static void ToggleOutputMute() => SetOutputMute(!IsOutputMuted());

        // -- Level monitoring ------------------------------------------
        // Capture is only held open while the overlay actually needs it, so
        // Windows does not report the mic as in use while MuteMaster idles.

        public static void SetLevelMonitoring(bool enabled)
        {
            lock (_levelLock)
            {
                if (_levelWanted == enabled && !_captureStale) return;
                _levelWanted = enabled;
            }
            Task.Run(SyncLevelMonitoring);
        }

        public static void RestartLevelMonitoring()
        {
            lock (_levelLock) _captureStale = true;
            Task.Run(SyncLevelMonitoring);
        }

        public static void StopLevelMonitoring()
        {
            lock (_levelLock)
            {
                _levelWanted = false;
                StopCaptureLocked();
            }
            MicLevelChanged?.Invoke(0f);
        }

        private static void SyncLevelMonitoring()
        {
            bool emitZero = false;
            lock (_levelLock)
            {
                if (!_levelWanted)
                {
                    emitZero = _capture != null;
                    StopCaptureLocked();
                }
                else if (_capture == null || _captureStale)
                {
                    StopCaptureLocked();
                    StartCaptureLocked();
                }
                _captureStale = false;
            }
            if (emitZero) MicLevelChanged?.Invoke(0f);
        }

        private static void StartCaptureLocked()
        {
            try
            {
                string id;
                lock (_deviceLock) id = _inputId;

                // A dedicated endpoint instance, so capture lifetime never
                // interferes with the cached mute-control endpoint.
                _captureDevice = OpenEndpoint(DataFlow.Capture, Role.Communications, id);
                if (_captureDevice == null) return;

                _peakLevel = 0f;
                _capture = new WasapiCapture(_captureDevice);
                _capture.DataAvailable += OnCaptureData;
                _capture.StartRecording();

                _levelTimer = new Timer(50) { AutoReset = true };
                _levelTimer.Elapsed += OnLevelTick;
                _levelTimer.Start();
            }
            catch
            {
                StopCaptureLocked();
            }
        }

        private static void StopCaptureLocked()
        {
            if (_levelTimer != null)
            {
                try { _levelTimer.Elapsed -= OnLevelTick; _levelTimer.Stop(); _levelTimer.Dispose(); } catch { }
                _levelTimer = null;
            }
            if (_capture != null)
            {
                try { _capture.DataAvailable -= OnCaptureData; } catch { }
                try { _capture.StopRecording(); } catch { }
                try { _capture.Dispose(); } catch { }
                _capture = null;
            }
            if (_captureDevice != null)
            {
                try { _captureDevice.Dispose(); } catch { }
                _captureDevice = null;
            }
            _peakLevel = 0f;
        }

        private static void OnCaptureData(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded == 0) return;
            var capture = _capture;
            if (capture == null) return;
            float peak = ComputePeak(e.Buffer, e.BytesRecorded, capture.WaveFormat);
            _peakLevel = Math.Max(peak, _peakLevel * 0.6f);
        }

        private static void OnLevelTick(object? sender, System.Timers.ElapsedEventArgs e)
        {
            MicLevelChanged?.Invoke(_peakLevel);
            _peakLevel *= 0.85f; // decay
        }

        private static float ComputePeak(byte[] buffer, int bytesRecorded, WaveFormat fmt)
        {
            float peak = 0f;
            try
            {
                if (fmt.BitsPerSample == 32 && fmt.Encoding == WaveFormatEncoding.IeeeFloat)
                {
                    int samples = bytesRecorded / 4;
                    for (int i = 0; i < samples; i++)
                    {
                        float s = Math.Abs(BitConverter.ToSingle(buffer, i * 4));
                        if (s > peak) peak = s;
                    }
                }
                else if (fmt.BitsPerSample == 16)
                {
                    int samples = bytesRecorded / 2;
                    for (int i = 0; i < samples; i++)
                    {
                        float s = Math.Abs(BitConverter.ToInt16(buffer, i * 2) / 32768f);
                        if (s > peak) peak = s;
                    }
                }
            }
            catch { }
            return Math.Min(peak, 1f);
        }

        // -- Endpoint change notifications -----------------------------

        private static void OnEndpointsChanged()
        {
            // Windows fires several notifications per plug or unplug — coalesce.
            try { _deviceChangeDebounce.Stop(); _deviceChangeDebounce.Start(); } catch { }
        }

        private static void HandleDeviceChange()
        {
            lock (_deviceLock)
            {
                // Force both endpoints to be re-resolved against the current ids.
                DetachInput();
                DetachOutput();
            }

            RefreshMuteState();
            RestartLevelMonitoring();
            DevicesChanged?.Invoke();
        }

        private sealed class DeviceNotificationClient : IMMNotificationClient
        {
            public void OnDeviceStateChanged(string deviceId, DeviceState newState) => OnEndpointsChanged();
            public void OnDeviceAdded(string pwstrDeviceId) => OnEndpointsChanged();
            public void OnDeviceRemoved(string deviceId) => OnEndpointsChanged();
            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => OnEndpointsChanged();
            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        }

        // -- Toggle sounds ---------------------------------------------

        private static void PlaySound(bool muting)
        {
            try
            {
                var s = SettingsManager.Current;

                // Try specific mute or unmute sound first
                string specific = muting ? s.CustomMuteSound : s.CustomUnmuteSound;
                if (!string.IsNullOrEmpty(specific) && File.Exists(specific))
                {
                    PlayFile(specific); return;
                }

                // Fall back to legacy single sound
                if (!string.IsNullOrEmpty(s.CustomSoundPath) && File.Exists(s.CustomSoundPath))
                {
                    PlayFile(s.CustomSoundPath); return;
                }

                // Built-in beep — higher pitch for mute, lower for unmute
                PlayBeep(muting ? 880f : 660f);
            }
            catch { }
        }

        private static void PlayFile(string path)
        {
            try
            {
                using var reader = new AudioFileReader(path);
                using var output = new WaveOutEvent();
                output.Init(reader);
                output.Play();
                while (output.PlaybackState == PlaybackState.Playing)
                    Thread.Sleep(10);
            }
            catch { }
        }

        private static void PlayBeep(float freq = 880f)
        {
            try
            {
                var sine = new SineWaveProvider(freq, 0.12f, 44100, 1);
                var limited = new TakeSamplesProvider(sine, 80);
                using var waveOut = new WaveOutEvent();
                waveOut.Init(limited);
                waveOut.Play();
                Thread.Sleep(120);
            }
            catch { }
        }
    }

    internal class SineWaveProvider : WaveProvider32
    {
        private readonly float _freq, _amp;
        private float _phase;
        public SineWaveProvider(float freq, float amp, int rate, int ch) : base(rate, ch)
        { _freq = freq; _amp = amp; }
        public override int Read(float[] buf, int offset, int count)
        {
            float d = 2f * MathF.PI * _freq / WaveFormat.SampleRate;
            for (int i = 0; i < count; i++)
            {
                buf[offset + i] = _amp * MathF.Sin(_phase);
                _phase = (_phase + d) % (2f * MathF.PI);
            }
            return count;
        }
    }

    internal class TakeSamplesProvider : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _total;
        private int _read;
        public TakeSamplesProvider(ISampleProvider src, int ms)
        { _src = src; _total = (int)(src.WaveFormat.SampleRate * ms / 1000.0); }
        public WaveFormat WaveFormat => _src.WaveFormat;
        public int Read(float[] buf, int offset, int count)
        {
            int rem = _total - _read;
            if (rem <= 0) return 0;
            int n = _src.Read(buf, offset, Math.Min(count, rem));
            _read += n;
            return n;
        }
    }
}
