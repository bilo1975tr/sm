using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Mpv
{
    public enum MpvPlaybackStatus
    {
        Stopped,
        Opening,
        Playing,
        Paused,
        Ended,
        Failed
    }

    public sealed class MpvTrackInfo
    {
        public int Id { get; set; }
        public string Type { get; set; } = "";
        public string Lang { get; set; } = "";
        public string Title { get; set; } = "";
        public string Codec { get; set; } = "";
        public int Channels { get; set; }
        public long BitRate { get; set; }
        public bool Selected { get; set; }
    }

    /// <summary>
    /// Thread-safe managed wrapper over libmpv with instant live audio track switching,
    /// zero-reconnect runtime DSP filters (acompressor / sharpen), and A/V clock stability.
    /// </summary>
    public sealed class MpvPlayerEngine : IDisposable
    {
        private IntPtr _handle = IntPtr.Zero;
        private Thread? _eventThread;
        private volatile bool _disposed;
        private readonly object _cmdLock = new();

        private double _positionSeconds;
        private double _durationSeconds;
        private int _videoWidth;
        private int _videoHeight;
        private volatile string _videoCodec = "";
        private volatile string _audioCodec = "";
        private int _volume = 100;
        private volatile bool _isMuted;
        private volatile bool _isPaused;
        private volatile bool _isBuffering;
        private int _statusInt = (int)MpvPlaybackStatus.Stopped;

        public MpvPlaybackStatus Status => (MpvPlaybackStatus)Volatile.Read(ref _statusInt);
        public long PositionMs => (long)Math.Max(0, Volatile.Read(ref _positionSeconds) * 1000.0);
        public long DurationMs => (long)Math.Max(0, Volatile.Read(ref _durationSeconds) * 1000.0);
        public int VideoWidth => Volatile.Read(ref _videoWidth);
        public int VideoHeight => Volatile.Read(ref _videoHeight);
        public string VideoCodec => _videoCodec;
        public string AudioCodec => _audioCodec;
        public int Volume => Volatile.Read(ref _volume);
        public bool IsMuted => _isMuted;
        public bool IsBuffering => _isBuffering;
        public bool IsInitialized => _handle != IntPtr.Zero && !_disposed;

        public event Action<MpvPlaybackStatus>? StatusChanged;
        public event Action<bool, string?>? OpenCompleted;
        public event Action? TracksChanged;
        public event Action<bool>? BufferingChanged;

        public static bool IsLibraryAvailable() => MpvNative.IsLibraryAvailable();

        public void Initialize(IntPtr windowHandle, bool hwAccel = true, int cacheMs = 3500, string userAgent = "", bool headless = false)
        {
            if (_handle != IntPtr.Zero) return;
            if (MpvNative.EnsureLoaded() == IntPtr.Zero)
                throw new DllNotFoundException(string.IsNullOrEmpty(MpvNative.LastLoadError) ? "libmpv-2.dll bulunamadı." : MpvNative.LastLoadError);

            var profiles = headless || windowHandle == IntPtr.Zero
                ? new[] { (Vo: "null", GpuApi: "", HwDec: "no", IsHeadless: true) }
                : new[]
                {
                    (Vo: "gpu", GpuApi: "d3d11", HwDec: hwAccel ? "auto-safe" : "no", IsHeadless: false),
                    (Vo: "gpu", GpuApi: "d3d11", HwDec: hwAccel ? "auto-copy" : "no", IsHeadless: false),
                    (Vo: "gpu", GpuApi: "", HwDec: "no", IsHeadless: false),
                    (Vo: "direct3d", GpuApi: "", HwDec: "no", IsHeadless: false)
                };

            string lastError = "mpv_initialize başarısız";
            IntPtr initializedCtx = IntPtr.Zero;

            foreach (var profile in profiles)
            {
                IntPtr ctx = MpvNative.mpv_create();
                if (ctx == IntPtr.Zero)
                {
                    lastError = "mpv_create başarısız oldu.";
                    continue;
                }

                try
                {
                    if (profile.IsHeadless)
                    {
                        MpvNative.mpv_set_option_string(ctx, "vo", "null");
                        MpvNative.mpv_set_option_string(ctx, "ao", "null");
                        MpvNative.mpv_set_option_string(ctx, "vid", "1");
                        MpvNative.mpv_set_option_string(ctx, "aid", "1");
                    }
                    else
                    {
                        MpvNative.mpv_set_option_string(ctx, "wid", windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture));
                        MpvNative.mpv_set_option_string(ctx, "vo", profile.Vo);
                        if (!string.IsNullOrEmpty(profile.GpuApi))
                            MpvNative.mpv_set_option_string(ctx, "gpu-api", profile.GpuApi);
                        MpvNative.mpv_set_option_string(ctx, "hwdec", profile.HwDec);
                    }

                    ApplyCommonOptions(ctx, cacheMs, userAgent, profile.IsHeadless);

                    int initRes = MpvNative.mpv_initialize(ctx);
                    if (initRes >= 0)
                    {
                        initializedCtx = ctx;
                        break;
                    }

                    lastError = $"mpv_initialize ({profile.Vo}/{profile.GpuApi}): {MpvNative.GetErrorString(initRes)}";
                    LogService.LogWarning($"[MPV] {lastError}, alternatif sürücü deneniyor...");
                    MpvNative.mpv_terminate_destroy(ctx);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    try { MpvNative.mpv_terminate_destroy(ctx); } catch { }
                }
            }

            if (initializedCtx == IntPtr.Zero)
                throw new InvalidOperationException(lastError);

            _handle = initializedCtx;

            MpvNative.mpv_observe_property(_handle, 1, "time-pos", MpvFormat.Double);
            MpvNative.mpv_observe_property(_handle, 2, "duration", MpvFormat.Double);
            MpvNative.mpv_observe_property(_handle, 3, "pause", MpvFormat.Flag);
            MpvNative.mpv_observe_property(_handle, 4, "track-list", MpvFormat.String);
            MpvNative.mpv_observe_property(_handle, 5, "aid", MpvFormat.String);
            MpvNative.mpv_observe_property(_handle, 6, "video-params/w", MpvFormat.Int64);
            MpvNative.mpv_observe_property(_handle, 7, "video-params/h", MpvFormat.Int64);
            MpvNative.mpv_observe_property(_handle, 8, "video-codec", MpvFormat.String);
            MpvNative.mpv_observe_property(_handle, 9, "audio-codec-name", MpvFormat.String);
            MpvNative.mpv_observe_property(_handle, 10, "paused-for-cache", MpvFormat.Flag);
            MpvNative.mpv_observe_property(_handle, 11, "sid", MpvFormat.String);

            _eventThread = new Thread(EventLoop)
            {
                Name = headless ? "MpvValidatorEventLoop" : "MpvPlayerEventLoop",
                IsBackground = true
            };
            _eventThread.Start();
        }

        private static void ApplyCommonOptions(IntPtr ctx, int cacheMs, string userAgent, bool headless)
        {
            MpvNative.mpv_set_option_string(ctx, "idle", "yes");
            MpvNative.mpv_set_option_string(ctx, "keep-open", "no");
            MpvNative.mpv_set_option_string(ctx, "osc", "no");
            MpvNative.mpv_set_option_string(ctx, "osd-level", "0");
            MpvNative.mpv_set_option_string(ctx, "input-default-bindings", "no");
            MpvNative.mpv_set_option_string(ctx, "input-vo-keyboard", "no");
            MpvNative.mpv_set_option_string(ctx, "cursor-autohide", "no");
            MpvNative.mpv_set_option_string(ctx, "ytdl", "no");

            // Broadcast-grade A/V sync without synthetic silence insertion or PTS regeneration
            MpvNative.mpv_set_option_string(ctx, "video-sync", "audio");
            MpvNative.mpv_set_option_string(ctx, "audio-pitch-correction", "yes");
            MpvNative.mpv_set_option_string(ctx, "audio-stream-silence", "no");
            MpvNative.mpv_set_option_string(ctx, "audio-buffer", "0.2");
            MpvNative.mpv_set_option_string(ctx, "autosync", "30");
            MpvNative.mpv_set_option_string(ctx, "correct-pts", "yes");
            MpvNative.mpv_set_option_string(ctx, "cache", "yes");
            MpvNative.mpv_set_option_string(ctx, "cache-pause", "yes");

            if (headless)
            {
                MpvNative.mpv_set_option_string(ctx, "cache-secs", "2.0");
                MpvNative.mpv_set_option_string(ctx, "cache-pause-initial", "no");
                MpvNative.mpv_set_option_string(ctx, "cache-pause-wait", "0.5");
                MpvNative.mpv_set_option_string(ctx, "demuxer-max-bytes", "16MiB");
                MpvNative.mpv_set_option_string(ctx, "demuxer-max-back-bytes", "4MiB");
                MpvNative.mpv_set_option_string(ctx, "demuxer-readahead-secs", "2");
            }
            else
            {
                double cacheSecs = Math.Clamp(cacheMs / 1000.0, 2.5, 25.0);
                MpvNative.mpv_set_option_string(ctx, "cache-secs", cacheSecs.ToString("0.0", CultureInfo.InvariantCulture));
                MpvNative.mpv_set_option_string(ctx, "cache-pause-initial", "yes");
                MpvNative.mpv_set_option_string(ctx, "cache-pause-wait", "3.0");
                MpvNative.mpv_set_option_string(ctx, "demuxer-max-bytes", "128MiB");
                MpvNative.mpv_set_option_string(ctx, "demuxer-max-back-bytes", "48MiB");
                MpvNative.mpv_set_option_string(ctx, "demuxer-readahead-secs", "15");
                MpvNative.mpv_set_option_string(ctx, "demuxer-lavf-o", "fflags=+discardcorrupt");
                MpvNative.mpv_set_option_string(ctx, "deinterlace", "auto");
                MpvNative.mpv_set_option_string(ctx, "hr-seek", "yes");
                MpvNative.mpv_set_option_string(ctx, "hr-seek-framedrop", "yes");
            }

            MpvNative.mpv_set_option_string(ctx, "network-timeout", "15");
            MpvNative.mpv_set_option_string(ctx, "tls-verify", "yes");
            MpvNative.mpv_set_option_string(ctx, "hls-bitrate", "max");
            MpvNative.mpv_set_option_string(ctx, "alang", "tr,tur,en,eng,de,deu");

            if (!string.IsNullOrWhiteSpace(userAgent))
                MpvNative.mpv_set_option_string(ctx, "user-agent", userAgent);
        }

        private void EventLoop()
        {
            while (!_disposed)
            {
                IntPtr ctx = _handle;
                if (ctx == IntPtr.Zero) break;

                IntPtr evPtr = MpvNative.mpv_wait_event(ctx, 0.25);
                if (evPtr == IntPtr.Zero) continue;

                var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
                if (ev.EventId == MpvEventId.None) continue;
                if (ev.EventId == MpvEventId.Shutdown) break;

                try
                {
                    switch (ev.EventId)
                    {
                        case MpvEventId.StartFile:
                            SetStatus(MpvPlaybackStatus.Opening);
                            break;

                        case MpvEventId.FileLoaded:
                            Volatile.Write(ref _positionSeconds, 0);
                            RefreshMediaInfoProperties();
                            SetStatus(_isPaused ? MpvPlaybackStatus.Paused : MpvPlaybackStatus.Playing);
                            OpenCompleted?.Invoke(true, null);
                            TracksChanged?.Invoke();
                            break;

                        case MpvEventId.PlaybackRestart:
                            SetStatus(_isPaused ? MpvPlaybackStatus.Paused : MpvPlaybackStatus.Playing);
                            break;

                        case MpvEventId.EndFile:
                            var endFile = ev.Data != IntPtr.Zero
                                ? Marshal.PtrToStructure<MpvEventEndFile>(ev.Data)
                                : default;
                            Volatile.Write(ref _positionSeconds, 0);
                            Volatile.Write(ref _durationSeconds, 0);
                            if (_isBuffering)
                            {
                                _isBuffering = false;
                                BufferingChanged?.Invoke(false);
                            }
                            if (endFile.Reason == MpvEndFileReason.Error)
                            {
                                string errMsg = MpvNative.GetErrorString(endFile.Error);
                                SetStatus(MpvPlaybackStatus.Failed);
                                OpenCompleted?.Invoke(false, errMsg);
                            }
                            else if (endFile.Reason == MpvEndFileReason.Eof)
                            {
                                SetStatus(MpvPlaybackStatus.Ended);
                            }
                            else if (endFile.Reason == MpvEndFileReason.Stop)
                            {
                                SetStatus(MpvPlaybackStatus.Stopped);
                            }
                            break;

                        case MpvEventId.PropertyChange:
                            HandlePropertyChange(ev.Data);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[MPV] EventLoop uyarısı: {ex.Message}");
                }
            }
        }

        private void HandlePropertyChange(IntPtr dataPtr)
        {
            if (dataPtr == IntPtr.Zero) return;
            var prop = Marshal.PtrToStructure<MpvEventProperty>(dataPtr);
            string name = prop.Name != IntPtr.Zero ? (Marshal.PtrToStringUTF8(prop.Name) ?? "") : "";

            switch (name)
            {
                case "time-pos":
                    if (prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero)
                    {
                        byte[] bytes = new byte[8];
                        Marshal.Copy(prop.Data, bytes, 0, 8);
                        Volatile.Write(ref _positionSeconds, BitConverter.ToDouble(bytes, 0));
                    }
                    break;

                case "duration":
                    if (prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero)
                    {
                        byte[] bytes = new byte[8];
                        Marshal.Copy(prop.Data, bytes, 0, 8);
                        Volatile.Write(ref _durationSeconds, BitConverter.ToDouble(bytes, 0));
                    }
                    else if (prop.Format == MpvFormat.None)
                    {
                        Volatile.Write(ref _durationSeconds, 0);
                    }
                    break;

                case "pause":
                    if (prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero)
                    {
                        _isPaused = Marshal.ReadInt32(prop.Data) != 0;
                        var curStatus = Status;
                        if (curStatus == MpvPlaybackStatus.Playing || curStatus == MpvPlaybackStatus.Paused)
                            SetStatus(_isPaused ? MpvPlaybackStatus.Paused : MpvPlaybackStatus.Playing);
                    }
                    break;

                case "track-list":
                case "aid":
                case "sid":
                    TracksChanged?.Invoke();
                    break;

                case "video-params/w":
                    if (prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero)
                        Volatile.Write(ref _videoWidth, (int)Marshal.ReadInt64(prop.Data));
                    break;

                case "video-params/h":
                    if (prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero)
                        Volatile.Write(ref _videoHeight, (int)Marshal.ReadInt64(prop.Data));
                    break;

                case "video-codec":
                    if (prop.Format == MpvFormat.String && prop.Data != IntPtr.Zero)
                    {
                        IntPtr strPtr = Marshal.ReadIntPtr(prop.Data);
                        _videoCodec = strPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(strPtr) ?? "") : "";
                    }
                    break;

                case "audio-codec-name":
                    if (prop.Format == MpvFormat.String && prop.Data != IntPtr.Zero)
                    {
                        IntPtr strPtr = Marshal.ReadIntPtr(prop.Data);
                        _audioCodec = strPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(strPtr) ?? "") : "";
                    }
                    break;

                case "paused-for-cache":
                    if (prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero)
                    {
                        bool buffering = Marshal.ReadInt32(prop.Data) != 0;
                        if (_isBuffering != buffering)
                        {
                            _isBuffering = buffering;
                            BufferingChanged?.Invoke(buffering);
                        }
                    }
                    break;
            }
        }

        private void RefreshMediaInfoProperties()
        {
            if (_disposed || _handle == IntPtr.Zero) return;
            lock (_cmdLock)
            {
                if (_disposed || _handle == IntPtr.Zero) return;
                if (MpvNative.mpv_get_property(_handle, "video-params/w", MpvFormat.Int64, out long w) >= 0)
                    Volatile.Write(ref _videoWidth, (int)w);
                if (MpvNative.mpv_get_property(_handle, "video-params/h", MpvFormat.Int64, out long h) >= 0)
                    Volatile.Write(ref _videoHeight, (int)h);
                if (MpvNative.mpv_get_property(_handle, "duration", MpvFormat.Double, out double d) >= 0)
                    Volatile.Write(ref _durationSeconds, d);
                _videoCodec = MpvNative.GetPropertyString(_handle, "video-codec") ?? "";
                _audioCodec = MpvNative.GetPropertyString(_handle, "audio-codec-name") ?? "";
            }
        }

        private void SetStatus(MpvPlaybackStatus newStatus)
        {
            int newVal = (int)newStatus;
            int prev = Interlocked.Exchange(ref _statusInt, newVal);
            if (prev != newVal)
            {
                StatusChanged?.Invoke(newStatus);
            }
        }

        public void ConfigureRuntimeOptions(bool hwAccel, int cacheMs, string userAgent, IReadOnlyList<string>? headerLines, bool isAceStream, bool isHls, bool isLive = true)
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                MpvNative.mpv_set_property_string(_handle, "hwdec", hwAccel ? "auto-safe" : "no");

                bool useLiveProfile = isAceStream || isLive || isHls;
                int minCacheMs = isAceStream ? 8000 : (isHls ? 4500 : (isLive ? 3500 : 2500));
                double cacheSecs = Math.Clamp(Math.Max(cacheMs, minCacheMs) / 1000.0, 2.5, 25.0);
                string readaheadSecs = isAceStream ? "20" : (useLiveProfile ? "12" : "10");
                string pauseWaitSecs = isAceStream ? "4.0" : (useLiveProfile ? "2.5" : "1.5");
                string lavfOpts = useLiveProfile ? "fflags=+discardcorrupt" : "";

                MpvNative.mpv_set_property_string(_handle, "cache-secs", cacheSecs.ToString("0.0", CultureInfo.InvariantCulture));
                MpvNative.mpv_set_property_string(_handle, "demuxer-readahead-secs", readaheadSecs);
                MpvNative.mpv_set_property_string(_handle, "cache-pause", "yes");
                MpvNative.mpv_set_property_string(_handle, "cache-pause-initial", useLiveProfile ? "yes" : "no");
                MpvNative.mpv_set_property_string(_handle, "cache-pause-wait", pauseWaitSecs);
                MpvNative.mpv_set_property_string(_handle, "demuxer-lavf-o", lavfOpts);
                MpvNative.mpv_set_property_string(_handle, "video-sync", "audio");
                MpvNative.mpv_set_property_string(_handle, "audio-pitch-correction", "yes");
                MpvNative.mpv_set_property_string(_handle, "audio-stream-silence", "no");
                MpvNative.mpv_set_property_string(_handle, "audio-buffer", "0.2");
                MpvNative.mpv_set_property_string(_handle, "autosync", "30");
                MpvNative.mpv_set_property_string(_handle, "correct-pts", "yes");
                MpvNative.mpv_set_property_string(_handle, "network-timeout", isAceStream ? "30" : "15");

                MpvNative.mpv_set_property_string(_handle, "referrer", "");

                if (!string.IsNullOrWhiteSpace(userAgent))
                {
                    int uaErr = MpvNative.mpv_set_property_string(_handle, "user-agent", userAgent);
                    if (uaErr < 0)
                        LogService.LogWarning($"[MPV] user-agent ayarlanamadı ({uaErr}): {MpvNative.GetErrorString(uaErr)}");
                }

                MpvNative.SetPropertyStringList(_handle, "http-header-fields", headerLines ?? Array.Empty<string>());
            }
        }

        private static string BuildAlangList(string? preferredAudioLang)
        {
            if (string.IsNullOrWhiteSpace(preferredAudioLang))
                return "tr,tur,en,eng,de,deu";

            string norm = preferredAudioLang.Trim().ToLowerInvariant();
            string expanded = norm switch
            {
                "tr" or "tur" => "tr,tur",
                "en" or "eng" => "en,eng",
                "de" or "deu" or "ger" => "de,deu",
                "fr" or "fra" or "fre" => "fr,fra",
                "es" or "spa" => "es,spa",
                "ru" or "rus" => "ru,rus",
                "ar" or "ara" => "ar,ara",
                _ => norm
            };
            return $"{expanded},tr,tur,en,eng,de,deu";
        }

        public void Open(string url, string? preferredAudioLang = null)
        {
            if (_handle == IntPtr.Zero || _disposed || string.IsNullOrWhiteSpace(url)) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                Volatile.Write(ref _positionSeconds, 0);
                Volatile.Write(ref _durationSeconds, 0);
                Volatile.Write(ref _videoWidth, 0);
                Volatile.Write(ref _videoHeight, 0);
                _videoCodec = "";
                _audioCodec = "";
                _isPaused = false;
                _isBuffering = false;
                MpvNative.mpv_set_property_string(_handle, "alang", BuildAlangList(preferredAudioLang));
                MpvNative.mpv_set_property_string(_handle, "pause", "no");
                MpvNative.mpv_set_property_string(_handle, "aid", "auto");
                int res = MpvNative.Command(_handle, "loadfile", url, "replace");
                if (res < 0)
                {
                    SetStatus(MpvPlaybackStatus.Failed);
                    OpenCompleted?.Invoke(false, MpvNative.GetErrorString(res));
                }
            }
        }

        public void Play()
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                _isPaused = false;
                MpvNative.mpv_set_property_string(_handle, "pause", "no");
            }
        }

        public void Pause()
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                _isPaused = true;
                MpvNative.mpv_set_property_string(_handle, "pause", "yes");
            }
        }

        public void Stop()
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                _isPaused = false;
                _isBuffering = false;
                Volatile.Write(ref _positionSeconds, 0);
                Volatile.Write(ref _durationSeconds, 0);
                MpvNative.Command(_handle, "stop");
                SetStatus(MpvPlaybackStatus.Stopped);
            }
        }

        public void SeekMs(long targetMs)
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                double secs = Math.Max(0, targetMs / 1000.0);
                MpvNative.Command(_handle, "seek", secs.ToString("0.000", CultureInfo.InvariantCulture), "absolute");
            }
        }

        public void SetVolume(int volume)
        {
            int clamped = Math.Clamp(volume, 0, 100);
            Volatile.Write(ref _volume, clamped);
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                double v = clamped;
                MpvNative.mpv_set_property(_handle, "volume", MpvFormat.Double, ref v);
            }
        }

        public void SetMute(bool mute)
        {
            _isMuted = mute;
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                MpvNative.mpv_set_property_string(_handle, "mute", mute ? "yes" : "no");
            }
        }

        /// <summary>
        /// Instant, zero-reconnect audio track switch (works seamlessly on live AceStream, MPEG-TS, HLS, VOD).
        /// </summary>
        public bool SwitchAudioTrack(int trackId)
        {
            if (_handle == IntPtr.Zero || _disposed || trackId <= 0) return false;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return false;
                int res = MpvNative.mpv_set_property_string(_handle, "aid", trackId.ToString(CultureInfo.InvariantCulture));
                if (_isMuted)
                {
                    _isMuted = false;
                    MpvNative.mpv_set_property_string(_handle, "mute", "no");
                }
                return res >= 0;
            }
        }

        /// <summary>
        /// Live runtime audio normalization via zero-lookahead FFmpeg acompressor without interrupting playback.
        /// </summary>
        public void SetAudioNormalization(bool enabled)
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                string filter = enabled
                    ? "lavfi=[aresample=async=1:min_hard_comp=0.100:first_pts=0,acompressor=threshold=-20dB:ratio=3:attack=5:release=60:makeup=3dB]"
                    : "";
                MpvNative.mpv_set_property_string(_handle, "af", filter);
            }
        }

        /// <summary>
        /// Live runtime GPU video enhancement (contrast, saturation, brightness, sharpen) with zero stream interruption.
        /// </summary>
        public void SetVideoEnhancement(bool enabled)
        {
            if (_handle == IntPtr.Zero || _disposed) return;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return;
                double contrast = enabled ? 8.0 : 0.0;
                double saturation = enabled ? 10.0 : 0.0;
                double brightness = enabled ? 2.0 : 0.0;
                double sharpen = enabled ? 0.65 : 0.0;

                MpvNative.mpv_set_property(_handle, "contrast", MpvFormat.Double, ref contrast);
                MpvNative.mpv_set_property(_handle, "saturation", MpvFormat.Double, ref saturation);
                MpvNative.mpv_set_property(_handle, "brightness", MpvFormat.Double, ref brightness);
                MpvNative.mpv_set_property(_handle, "sharpen", MpvFormat.Double, ref sharpen);
            }
        }

        public bool TakeSnapshot(string filePath)
        {
            if (_handle == IntPtr.Zero || _disposed || string.IsNullOrWhiteSpace(filePath)) return false;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return false;
                return MpvNative.Command(_handle, "screenshot-to-file", filePath, "video") >= 0;
            }
        }

        public bool SetStreamRecord(string? outputPath)
        {
            if (_handle == IntPtr.Zero || _disposed) return false;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return false;
                return MpvNative.mpv_set_property_string(_handle, "stream-record", outputPath ?? "") >= 0;
            }
        }

        public bool SwitchSubtitleTrack(int trackId)
        {
            if (_handle == IntPtr.Zero || _disposed) return false;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return false;
                string val = trackId <= 0 ? "no" : trackId.ToString(CultureInfo.InvariantCulture);
                return MpvNative.mpv_set_property_string(_handle, "sid", val) >= 0;
            }
        }

        public bool AddExternalSubtitle(string filePath, bool select = true, string? title = null, string? lang = null)
        {
            if (_handle == IntPtr.Zero || _disposed || string.IsNullOrWhiteSpace(filePath)) return false;
            lock (_cmdLock)
            {
                if (_handle == IntPtr.Zero || _disposed) return false;
                string flag = select ? "select" : "cached";
                string safeTitle = string.IsNullOrWhiteSpace(title) ? "Harici Altyazı" : title;
                string safeLang = string.IsNullOrWhiteSpace(lang) ? "und" : lang;
                return MpvNative.Command(_handle, "sub-add", filePath, flag, safeTitle, safeLang) >= 0;
            }
        }

        public List<MpvTrackInfo> GetSubtitleTracks()
        {
            var result = new List<MpvTrackInfo>();
            if (_handle == IntPtr.Zero || _disposed) return result;

            try
            {
                string? json;
                lock (_cmdLock)
                {
                    if (_handle == IntPtr.Zero || _disposed) return result;
                    json = MpvNative.GetPropertyString(_handle, "track-list");
                }
                if (string.IsNullOrWhiteSpace(json)) return result;

                var arr = JArray.Parse(json);
                foreach (var item in arr)
                {
                    string type = item["type"]?.ToString() ?? "";
                    if (!string.Equals(type, "sub", StringComparison.OrdinalIgnoreCase)) continue;

                    result.Add(new MpvTrackInfo
                    {
                        Id = item["id"]?.Value<int>() ?? 0,
                        Type = type,
                        Lang = item["lang"]?.ToString() ?? "",
                        Title = item["title"]?.ToString() ?? "",
                        Codec = item["codec"]?.ToString() ?? "SUB",
                        Selected = item["selected"]?.Value<bool?>() ?? false
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[MPV] Subtitle track list parse hatası: {ex.Message}");
            }

            return result;
        }

        public List<MpvTrackInfo> GetAudioTracks()
        {
            var result = new List<MpvTrackInfo>();
            if (_handle == IntPtr.Zero || _disposed) return result;

            try
            {
                string? json;
                lock (_cmdLock)
                {
                    if (_handle == IntPtr.Zero || _disposed) return result;
                    json = MpvNative.GetPropertyString(_handle, "track-list");
                }
                if (string.IsNullOrWhiteSpace(json)) return result;

                var arr = JArray.Parse(json);
                foreach (var item in arr)
                {
                    string type = item["type"]?.ToString() ?? "";
                    if (!string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase)) continue;

                    string? chStr = item["demux-channels"]?.ToString();
                    int channels = item["demux-channel-count"]?.Value<int?>() ?? 0;
                    if (channels <= 0 && !string.IsNullOrWhiteSpace(chStr))
                    {
                        if (chStr.Contains("5.1", StringComparison.OrdinalIgnoreCase) || chStr.Split(',').Length >= 6) channels = 6;
                        else if (chStr.Contains("mono", StringComparison.OrdinalIgnoreCase)) channels = 1;
                        else channels = 2;
                    }
                    if (channels <= 0) channels = 2;

                    result.Add(new MpvTrackInfo
                    {
                        Id = item["id"]?.Value<int>() ?? 0,
                        Type = type,
                        Lang = item["lang"]?.ToString() ?? "",
                        Title = item["title"]?.ToString() ?? "",
                        Codec = item["codec"]?.ToString() ?? "AAC",
                        Channels = channels,
                        BitRate = item["demux-bitrate"]?.Value<long?>() ?? 0,
                        Selected = item["selected"]?.Value<bool?>() ?? false
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[MPV] Track list parse hatası: {ex.Message}");
            }

            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            IntPtr ctxToWake = _handle;
            if (ctxToWake != IntPtr.Zero)
            {
                try { MpvNative.mpv_wakeup(ctxToWake); } catch { }
            }

            try { _eventThread?.Join(500); } catch { }

            lock (_cmdLock)
            {
                IntPtr ctx = _handle;
                _handle = IntPtr.Zero;
                if (ctx != IntPtr.Zero)
                {
                    try { MpvNative.mpv_terminate_destroy(ctx); } catch { }
                }
            }
        }
    }
}
