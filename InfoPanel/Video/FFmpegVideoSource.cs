using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace InfoPanel.Video
{
    /// <summary>
    /// Metadata of a local video file, read with <c>ffmpeg -i</c>.
    /// Width/Height are display dimensions (rotation metadata already applied).
    /// </summary>
    public sealed class VideoProbeInfo
    {
        public int Width { get; init; }
        public int Height { get; init; }
        public double Fps { get; init; }
        public TimeSpan Duration { get; init; }
        public string? Codec { get; init; }
        public string? PixelFormat { get; init; }
        public int Rotation { get; init; }
        public bool HasAudio { get; init; }

        public override string ToString() =>
            $"{Codec} {PixelFormat} {Width}x{Height} @ {Fps:0.##} fps, {Duration}, rotation {Rotation}, audio {HasAudio}";
    }

    /// <summary>Receives the latest frame as tightly packed BGRA (premultiplied/opaque) pixels.</summary>
    public delegate void FrameAccessor(ReadOnlySpan<byte> bgra, int width, int height, long sequence);

    /// <summary>
    /// Lightweight, demand-driven video frame source for local files.
    ///
    /// Instead of running a full media player and reading back a GPU snapshot for every
    /// consumer on every render tick, this runs the bundled ffmpeg.exe as a child process that:
    ///   * decodes with D3D11VA hardware acceleration when available (falls back to software),
    ///   * drops frames to the rate the consumers actually render at (fps filter, before download),
    ///   * scales down to the size the consumers actually draw at,
    ///   * pipes small BGRA frames back, which are shared by every consumer.
    /// When nothing has asked for a frame for a few seconds (item hidden, profile inactive,
    /// panel off) the process is stopped entirely and resumed from the same position later.
    /// </summary>
    public sealed class FFmpegVideoSource : IDisposable
    {
        // ---- tuning -------------------------------------------------------------------------
        private const double DefaultFps = 30;
        private const double MaxFps = 60;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan DemandWindow = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MinRestartInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ShrinkDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan SlowDownDelay = TimeSpan.FromSeconds(10);
        private const int SupervisorPeriodMs = 500;

        /// <summary>Optional logging hooks (kept free of a logging dependency so the class stays self-contained).</summary>
        public static Action<string>? LogInfo;
        public static Action<string>? LogWarning;

        private enum Tier
        {
            /// <summary>D3D11VA decode, frames stay on GPU through the fps filter; only kept frames are downloaded.</summary>
            HardwareZeroCopy = 0,
            /// <summary>D3D11VA decode, every frame downloaded (ffmpeg falls back to software itself if the codec is unsupported).</summary>
            Hardware = 1,
            /// <summary>Plain software decode with limited threads.</summary>
            Software = 2,
        }

        public VideoProbeInfo Info { get; }
        public string Path { get; }

        private readonly string _ffmpegPath;
        private readonly string? _hwDownloadFormat;

        // Frame exchange (reader thread -> consumers)
        private readonly object _frameLock = new();
        private byte[]? _front;
        private int _frontWidth;
        private int _frontHeight;
        private long _sequence;

        // Demand tracking (consumers -> supervisor)
        private readonly object _demandLock = new();
        private readonly Dictionary<(int W, int H), DemandStat> _demand = new();
        private long _lastDemandTimestamp;
        private long _firstDemandTimestamp;

        // Process control (supervisor only, guarded by _ctl)
        private readonly object _ctl = new();
        private readonly Timer _supervisor;
        private Process? _process;
        private int _generation;
        private Tier _tier;
        private int _outWidth;
        private int _outHeight;
        private double _outFps;
        private double _startPosition;
        private long _framesRead;
        private bool _firstFrame;
        private long _startTimestamp;
        private long _lastRestartTimestamp;
        private long _nextStartAllowedTimestamp;
        private long _shrinkSince;
        private long _slowDownSince;
        private int _crashCount;
        private volatile bool _failed;
        private volatile bool _disposed;
        private readonly Queue<string> _stderrTail = new();

        // Pre-decoded frame cache (see VideoFrameCache). Once ready, playback needs no decoder.
        private sealed record CachePlayback(VideoFrameCache Cache, long EpochTimestamp, double StartPosition);
        private volatile CachePlayback? _playback;
        private bool _cacheBuilding;          // guarded by _ctl
        private bool _cacheLoadingFromDisk;   // guarded by _ctl
        private bool _cacheGaveUp;            // guarded by _ctl
        private int _cacheBuilds;             // guarded by _ctl
        private const int MaxCacheBuilds = 3;
        private readonly CancellationTokenSource _disposeCts = new();

        private sealed class DemandStat
        {
            public long LastTimestamp;
            public double EmaIntervalSeconds;
            public int Samples;
        }

        private FFmpegVideoSource(string ffmpegPath, string path, VideoProbeInfo info)
        {
            _ffmpegPath = ffmpegPath;
            Path = path;
            Info = info;
            _hwDownloadFormat = info.PixelFormat switch
            {
                "yuv420p" or "yuvj420p" or "nv12" => "nv12",
                "yuv420p10le" or "p010le" => "p010",
                _ => null,
            };
            _tier = FirstAvailableTier();
            _supervisor = new Timer(_ => Supervise(), null, SupervisorPeriodMs, SupervisorPeriodMs);
        }

        // =========================================================================================
        // Creation / probing
        // =========================================================================================

        /// <summary>
        /// Probes the file and creates a source. Returns null when ffmpeg is unavailable or the
        /// file has no usable video stream; callers should fall back to another player.
        /// </summary>
        public static FFmpegVideoSource? TryCreate(string path, string? ffmpegPath = null)
        {
            ffmpegPath ??= ResolveFFmpegPath();
            if (ffmpegPath == null)
            {
                LogWarning?.Invoke("ffmpeg executable not found; lightweight video decoder unavailable.");
                return null;
            }

            var info = Probe(ffmpegPath, path);
            if (info == null || info.Width <= 0 || info.Height <= 0)
            {
                LogWarning?.Invoke($"Could not probe video '{path}'.");
                return null;
            }

            LogInfo?.Invoke($"Lightweight video decoder for '{path}': {info}");
            return new FFmpegVideoSource(ffmpegPath, path, info);
        }

        public static string? ResolveFFmpegPath()
        {
            var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            var candidates = new[]
            {
                System.IO.Path.Combine(AppContext.BaseDirectory, "FFmpeg", exe),
                System.IO.Path.Combine(Directory.GetCurrentDirectory(), "FFmpeg", exe),
                System.IO.Path.Combine(AppContext.BaseDirectory, exe),
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            // Development convenience on non-Windows: rely on PATH.
            return OperatingSystem.IsWindows() ? null : exe;
        }

        public static VideoProbeInfo? Probe(string ffmpegPath, string path, int timeoutMs = 8000)
        {
            try
            {
                var psi = new ProcessStartInfo(ffmpegPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(path);

                using var process = Process.Start(psi);
                if (process == null)
                    return null;

                var stderrTask = process.StandardError.ReadToEndAsync();
                _ = process.StandardOutput.ReadToEndAsync();

                if (!process.WaitForExit(timeoutMs))
                {
                    TryKill(process);
                    return null;
                }

                return ParseProbeOutput(stderrTask.GetAwaiter().GetResult());
            }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
            {
                LogWarning?.Invoke($"ffmpeg probe failed: {e.Message}");
                return null;
            }
        }

        private static readonly Regex DurationRegex = new(@"Duration:\s*(\d+):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.Compiled);
        private static readonly Regex CodecRegex = new(@"Video:\s*([A-Za-z0-9_]+)", RegexOptions.Compiled);
        private static readonly Regex PixFmtRegex = new(@"Video:\s*[^,]+,\s*([a-z0-9_]+)", RegexOptions.Compiled);
        private static readonly Regex SizeRegex = new(@"[,\s](\d{2,5})x(\d{2,5})(?=[\s,\[]|$)", RegexOptions.Compiled);
        private static readonly Regex FpsRegex = new(@"([\d.]+)\s*fps", RegexOptions.Compiled);
        private static readonly Regex TbrRegex = new(@"([\d.]+)(k?)\s*tbr", RegexOptions.Compiled);
        private static readonly Regex RotationRegex = new(@"rotation of\s*(-?[\d.]+)", RegexOptions.Compiled);

        /// <summary>Parses the stderr of <c>ffmpeg -i file</c>. Public for testing.</summary>
        public static VideoProbeInfo? ParseProbeOutput(string stderr)
        {
            TimeSpan duration = TimeSpan.Zero;
            var dm = DurationRegex.Match(stderr);
            if (dm.Success)
            {
                duration = TimeSpan.FromHours(int.Parse(dm.Groups[1].Value, CultureInfo.InvariantCulture))
                         + TimeSpan.FromMinutes(int.Parse(dm.Groups[2].Value, CultureInfo.InvariantCulture))
                         + TimeSpan.FromSeconds(double.Parse(dm.Groups[3].Value, CultureInfo.InvariantCulture));
            }

            var lines = stderr.Split('\n');
            int videoLine = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("Stream #", StringComparison.Ordinal)
                    && lines[i].Contains("Video:", StringComparison.Ordinal)
                    && !lines[i].Contains("attached pic", StringComparison.Ordinal))
                {
                    videoLine = i;
                    break;
                }
            }

            if (videoLine < 0)
                return null;

            var line = lines[videoLine];
            var sm = SizeRegex.Match(line);
            if (!sm.Success)
                return null;

            int width = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
            int height = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);

            double fps = 0;
            var fm = FpsRegex.Match(line);
            if (fm.Success)
            {
                double.TryParse(fm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);
            }
            else
            {
                var tm = TbrRegex.Match(line);
                if (tm.Success && double.TryParse(tm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fps)
                    && tm.Groups[2].Value == "k")
                {
                    fps *= 1000;
                }
            }
            if (fps <= 0 || fps > 1000)
                fps = 0;

            // Rotation side data follows the stream line, before the next "Stream #" line.
            int rotation = 0;
            for (int i = videoLine + 1; i < lines.Length && !lines[i].Contains("Stream #", StringComparison.Ordinal); i++)
            {
                var rm = RotationRegex.Match(lines[i]);
                if (rm.Success && double.TryParse(rm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
                {
                    rotation = (int)Math.Round(r);
                    break;
                }
            }

            if (Math.Abs(rotation) % 180 == 90)
            {
                (width, height) = (height, width);
            }

            bool hasAudio = false;
            foreach (var l in lines)
            {
                if (l.Contains("Stream #", StringComparison.Ordinal) && l.Contains("Audio:", StringComparison.Ordinal))
                {
                    hasAudio = true;
                    break;
                }
            }

            return new VideoProbeInfo
            {
                Width = width,
                Height = height,
                Fps = fps,
                Duration = duration,
                Codec = CodecRegex.Match(line) is { Success: true } cm ? cm.Groups[1].Value : null,
                PixelFormat = PixFmtRegex.Match(line) is { Success: true } pm ? pm.Groups[1].Value : null,
                Rotation = rotation,
                HasAudio = hasAudio,
            };
        }

        // =========================================================================================
        // Consumer API
        // =========================================================================================

        /// <summary>Incremented every time a new frame arrives.</summary>
        public long Sequence => Interlocked.Read(ref _sequence);

        /// <summary>True when every decode strategy failed; callers should fall back to another player.</summary>
        public bool Failed => _failed;

        public bool IsRunning
        {
            get { lock (_ctl) { return _process != null; } }
        }

        public double OutputFps
        {
            get
            {
                var playback = _playback;
                if (playback != null)
                    return playback.Cache.Fps;

                lock (_ctl) { return _outFps > 0 ? _outFps : EffectiveSourceFps; }
            }
        }

        private double EffectiveSourceFps => Info.Fps > 0 ? Info.Fps : DefaultFps;

        /// <summary>Current playback position (loops within the duration).</summary>
        public TimeSpan Position
        {
            get
            {
                var playback = _playback;
                if (playback != null)
                {
                    return TimeSpan.FromSeconds(CacheFrameIndex(playback, Stopwatch.GetTimestamp()) / playback.Cache.Fps);
                }

                double seconds;
                lock (_ctl)
                {
                    seconds = StreamingPositionLocked();
                }

                return TimeSpan.FromSeconds(seconds);
            }
        }

        /// <summary>True once the whole video is pre-decoded and playing from memory.</summary>
        public bool IsPlayingFromCache => _playback != null;

        private double StreamingPositionLocked()
        {
            double seconds = _startPosition;
            if (_process != null && _outFps > 0)
                seconds += Interlocked.Read(ref _framesRead) / _outFps;

            var total = Info.Duration.TotalSeconds;
            if (total > 0)
                seconds %= total;

            return Math.Max(0, seconds);
        }

        private static long CacheFrameIndex(CachePlayback playback, long now)
        {
            var count = playback.Cache.Frames.Count;
            var elapsed = playback.StartPosition + Elapsed(playback.EpochTimestamp, now).TotalSeconds;
            var index = (long)Math.Floor(elapsed * playback.Cache.Fps);
            index %= count;
            return index < 0 ? index + count : index;
        }

        /// <summary>
        /// When the video is pre-decoded, returns the JPEG for the current time. <paramref name="key"/>
        /// identifies the frame (same key = same image), so callers decode each frame only once.
        /// </summary>
        public bool TryGetCachedFrame(out byte[] jpeg, out long key, out int width, out int height)
        {
            var playback = _playback;
            if (playback == null)
            {
                jpeg = Array.Empty<byte>();
                key = 0;
                width = height = 0;
                return false;
            }

            long index = CacheFrameIndex(playback, Stopwatch.GetTimestamp());
            jpeg = playback.Cache.Frames[(int)index];
            key = ((long)playback.Cache.Id << 32) | index;
            width = playback.Cache.Width;
            height = playback.Cache.Height;
            return true;
        }

        /// <summary>
        /// Tells the source that a consumer wants frames at this size, right now. Call this on every
        /// render tick; the call frequency is used to decide the output frame rate.
        /// Cheap: never starts processes on the calling thread.
        /// </summary>
        public void RequestFrame(int width, int height)
        {
            if (_disposed || width <= 0 || height <= 0)
                return;

            long now = Stopwatch.GetTimestamp();
            bool wasIdle;

            lock (_demandLock)
            {
                wasIdle = _lastDemandTimestamp == 0 || Elapsed(_lastDemandTimestamp, now) > IdleTimeout;
                if (wasIdle)
                    _firstDemandTimestamp = now;
                _lastDemandTimestamp = now;

                var key = (width, height);
                if (!_demand.TryGetValue(key, out var stat))
                {
                    stat = new DemandStat();
                    _demand[key] = stat;
                }
                else
                {
                    var dt = Elapsed(stat.LastTimestamp, now).TotalSeconds;
                    if (dt > 0.001 && dt < 2.0)
                    {
                        stat.EmaIntervalSeconds = stat.Samples == 0 ? dt : stat.EmaIntervalSeconds * 0.8 + dt * 0.2;
                        stat.Samples++;
                    }
                }
                stat.LastTimestamp = now;
            }

            if (wasIdle)
            {
                // Wake the supervisor immediately instead of waiting for its next tick.
                try { _supervisor.Change(0, SupervisorPeriodMs); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// Continue from <paramref name="position"/>. The decoder (re)starts there on the next demand.
        /// </summary>
        public void Seek(TimeSpan position)
        {
            lock (_ctl)
            {
                if (_disposed)
                    return;

                StopLocked(savePosition: false);

                var seconds = Math.Max(0, position.TotalSeconds);
                var total = Info.Duration.TotalSeconds;
                _startPosition = total > 0 ? seconds % total : 0;

                var playback = _playback;
                if (playback != null)
                    _playback = playback with { EpochTimestamp = Stopwatch.GetTimestamp(), StartPosition = _startPosition };
            }
        }

        /// <summary>
        /// Runs <paramref name="accessor"/> with the latest frame while it is locked.
        /// Returns false if no frame has been decoded yet.
        /// </summary>
        public bool ReadLatestFrame(FrameAccessor accessor)
        {
            lock (_frameLock)
            {
                if (_front == null)
                    return false;

                accessor(_front.AsSpan(0, _frontWidth * _frontHeight * 4), _frontWidth, _frontHeight, _sequence);
                return true;
            }
        }

        // =========================================================================================
        // Supervisor
        // =========================================================================================

        private void Supervise()
        {
            if (_disposed)
                return;

            if (!Monitor.TryEnter(_ctl))
                return; // previous tick still running

            try
            {
                if (_disposed)
                    return;

                long now = Stopwatch.GetTimestamp();

                (int W, int H) wantedSize;
                double wantedFps;
                bool rateKnown;
                TimeSpan sinceDemand;
                TimeSpan demandAge;

                lock (_demandLock)
                {
                    sinceDemand = _lastDemandTimestamp == 0 ? TimeSpan.MaxValue : Elapsed(_lastDemandTimestamp, now);
                    demandAge = _firstDemandTimestamp == 0 ? TimeSpan.Zero : Elapsed(_firstDemandTimestamp, now);
                    (wantedSize, wantedFps, rateKnown) = ComputeWantedLocked(now);
                }

                // 1. Nobody is looking: stop decoding completely.
                if (sinceDemand > IdleTimeout)
                {
                    if (_process != null)
                    {
                        LogInfo?.Invoke($"Video '{Path}' idle, pausing decoder.");
                        StopLocked(savePosition: true);
                    }
                    return;
                }

                if (_failed || wantedSize.W <= 0)
                    return;

                var outSize = FitOutputSize(wantedSize.W, wantedSize.H);
                var outFps = Math.Min(EffectiveSourceFps, wantedFps);
                bool warmedUp = rateKnown || demandAge >= TimeSpan.FromSeconds(1);

                // 2. Pre-decoded cache: build it once the consumer size/rate is known; while it
                //    plays, no decoder runs at all.
                var playback = _playback;
                bool cacheCovers = playback != null
                    && playback.Cache.Width >= outSize.W * 0.95
                    && playback.Cache.Height >= outSize.H * 0.95
                    && playback.Cache.Fps >= outFps - 0.5;

                if (!cacheCovers && warmedUp && !_cacheBuilding && !_cacheGaveUp)
                    StartCacheBuildLocked(outSize.W, outSize.H, outFps);

                if (playback != null)
                {
                    if (_process != null)
                        StopLocked(savePosition: false);
                    return;
                }

                // A cache file exists on disk and is being loaded: don't spin up a live decoder for it.
                if (_cacheBuilding && _cacheLoadingFromDisk)
                    return;

                // 3. Not running: start live decoding. On a cold start wait briefly until the consumer rate is
                //    measured, so we don't start at a default rate and restart right away.
                if (_process == null)
                {
                    if (!warmedUp)
                        return;

                    if (now >= _nextStartAllowedTimestamp)
                        StartLocked(outSize.W, outSize.H, outFps, now);
                    return;
                }

                // 4. Running but never produced a frame: this decode strategy does not work here.
                if (!_firstFrame && Elapsed(_startTimestamp, now) > FirstFrameTimeout)
                {
                    LogWarning?.Invoke($"Video '{Path}': no frame from ffmpeg ({_tier}) within {FirstFrameTimeout.TotalSeconds}s.");
                    StopLocked(savePosition: false);
                    AdvanceTierLocked();
                    return;
                }

                // 5. Running: adapt size / rate to what the consumers actually need.
                if (Elapsed(_lastRestartTimestamp, now) < MinRestartInterval)
                    return;

                bool grow = outSize.W > _outWidth * 1.05 || outSize.H > _outHeight * 1.05 || outFps > _outFps + 0.5;

                bool shrinkSize = (long)outSize.W * outSize.H < (long)_outWidth * _outHeight / 2;
                _shrinkSince = shrinkSize ? (_shrinkSince == 0 ? now : _shrinkSince) : 0;

                bool slowDown = outFps < _outFps * 0.8;
                _slowDownSince = slowDown ? (_slowDownSince == 0 ? now : _slowDownSince) : 0;

                bool shrink = (_shrinkSince != 0 && Elapsed(_shrinkSince, now) > ShrinkDelay)
                           || (_slowDownSince != 0 && Elapsed(_slowDownSince, now) > SlowDownDelay);

                if (grow || shrink)
                {
                    LogInfo?.Invoke($"Video '{Path}': output {_outWidth}x{_outHeight}@{_outFps:0.##} -> {outSize.W}x{outSize.H}@{outFps:0.##}");
                    StopLocked(savePosition: true);
                    StartLocked(outSize.W, outSize.H, outFps, now);
                }
            }
            catch (Exception e)
            {
                LogWarning?.Invoke($"Video '{Path}' supervisor error: {e}");
            }
            finally
            {
                Monitor.Exit(_ctl);
            }
        }

        private ((int W, int H) Size, double Fps, bool RateKnown) ComputeWantedLocked(long now)
        {
            int bestW = 0, bestH = 0;
            double bestFps = 0;
            bool anyRateKnown = false;
            List<(int, int)>? stale = null;

            foreach (var (key, stat) in _demand)
            {
                var age = Elapsed(stat.LastTimestamp, now);
                if (age > DemandWindow)
                {
                    if (age > TimeSpan.FromSeconds(30))
                        (stale ??= new()).Add(key);
                    continue;
                }

                if ((long)key.W * key.H > (long)bestW * bestH)
                {
                    bestW = key.W;
                    bestH = key.H;
                }

                if (stat.Samples >= 3 && stat.EmaIntervalSeconds > 0)
                {
                    anyRateKnown = true;
                    bestFps = Math.Max(bestFps, 1.0 / stat.EmaIntervalSeconds);
                }
            }

            if (stale != null)
            {
                foreach (var key in stale)
                    _demand.Remove(key);
            }

            double fps = anyRateKnown ? QuantizeFps(bestFps) : DefaultFps;
            return ((bestW, bestH), fps, anyRateKnown);
        }

        /// <summary>Rounds the measured consumer rate up so small jitter does not cause restarts.</summary>
        private static double QuantizeFps(double fps)
        {
            // Timers usually fire slightly late (a 15 fps loop measures ~14.5), so allow
            // ~1 fps of undershoot before stepping up to the next multiple of 5.
            fps = fps <= 5 ? Math.Ceiling(fps - 0.3) : Math.Ceiling((fps - 1) / 5) * 5;
            return Math.Clamp(fps, 1, MaxFps);
        }

        /// <summary>Never decode/scale to more pixels than the source has; keep the requested aspect.</summary>
        private (int W, int H) FitOutputSize(int reqW, int reqH)
        {
            double scale = Math.Min(1.0, Math.Min((double)Info.Width / reqW, (double)Info.Height / reqH));
            int w = Math.Max(2, (int)Math.Round(reqW * scale));
            int h = Math.Max(2, (int)Math.Round(reqH * scale));
            return (w & ~1, h & ~1);
        }

        // =========================================================================================
        // Process management (all under _ctl)
        // =========================================================================================

        private void StartCacheBuildLocked(int width, int height, double fps)
        {
            if (_cacheBuilds >= MaxCacheBuilds)
            {
                _cacheGaveUp = true;
                return;
            }

            _cacheBuilds++;
            _cacheBuilding = true;

            var cacheFile = VideoFrameCache.GetCacheFilePath(Path, width, height, fps);
            _cacheLoadingFromDisk = File.Exists(cacheFile);
            bool hardware = OperatingSystem.IsWindows() && _tier != Tier.Software;
            var token = _disposeCts.Token;

            Task.Factory.StartNew(() =>
            {
                VideoFrameCache? cache = null;
                string? error = null;
                var stopwatch = Stopwatch.StartNew();

                try
                {
                    cache = VideoFrameCache.TryLoad(cacheFile, width, height, fps);
                    if (cache != null)
                    {
                        LogInfo?.Invoke($"Video '{Path}': loaded pre-decoded frames from cache, {cache}");
                    }
                    else
                    {
                        LogInfo?.Invoke($"Video '{Path}': pre-decoding to {width}x{height}@{fps:0.##}...");
                        cache = VideoFrameCache.Build(_ffmpegPath, Path, width, height, fps, hardware, token, out error);
                        if (cache == null && hardware && !token.IsCancellationRequested && error?.StartsWith("frames exceed", StringComparison.Ordinal) != true)
                        {
                            LogWarning?.Invoke($"Video '{Path}': hardware pre-decode failed ({error}), retrying in software.");
                            cache = VideoFrameCache.Build(_ffmpegPath, Path, width, height, fps, false, token, out error);
                        }

                        if (cache != null)
                        {
                            LogInfo?.Invoke($"Video '{Path}': pre-decoded {cache} in {stopwatch.Elapsed.TotalSeconds:0.0}s");
                            cache.Save(cacheFile);
                        }
                    }
                }
                catch (Exception e)
                {
                    error = e.Message;
                    cache = null;
                }

                lock (_ctl)
                {
                    _cacheBuilding = false;
                    _cacheLoadingFromDisk = false;

                    if (_disposed)
                        return;

                    if (cache == null)
                    {
                        _cacheGaveUp = true;
                        LogWarning?.Invoke($"Video '{Path}': not pre-decoding ({error}); staying on live decoding.");
                        return;
                    }

                    // Continue from where playback is now.
                    var current = _playback;
                    double position = current != null
                        ? CacheFrameIndex(current, Stopwatch.GetTimestamp()) / current.Cache.Fps
                        : StreamingPositionLocked();

                    _playback = new CachePlayback(cache, Stopwatch.GetTimestamp(), position);
                    StopLocked(savePosition: false);
                }

                try { _supervisor.Change(0, SupervisorPeriodMs); } catch (ObjectDisposedException) { }
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private Tier FirstAvailableTier()
        {
            if (!OperatingSystem.IsWindows())
                return Tier.Software;

            return IsTierUsable(Tier.HardwareZeroCopy) ? Tier.HardwareZeroCopy : Tier.Hardware;
        }

        private bool IsTierUsable(Tier tier) => tier switch
        {
            Tier.HardwareZeroCopy => OperatingSystem.IsWindows() && _hwDownloadFormat != null && Info.Rotation == 0,
            Tier.Hardware => OperatingSystem.IsWindows(),
            _ => true,
        };

        private void AdvanceTierLocked()
        {
            var next = _tier;
            do
            {
                if (next == Tier.Software)
                {
                    _failed = true;
                    LogWarning?.Invoke($"Video '{Path}': all ffmpeg decode strategies failed. Last ffmpeg output:\n{StderrTail()}");
                    return;
                }
                next++;
            } while (!IsTierUsable(next));

            LogWarning?.Invoke($"Video '{Path}': falling back from {_tier} to {next}. ffmpeg said:\n{StderrTail()}");
            _tier = next;
            _crashCount = 0;
            _nextStartAllowedTimestamp = 0;
        }

        private void StartLocked(int width, int height, double fps, long now)
        {
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (var arg in BuildArguments(_tier, width, height, fps, _startPosition))
                psi.ArgumentList.Add(arg);

            Process process;
            try
            {
                process = new Process { StartInfo = psi, EnableRaisingEvents = false };
                process.Start();
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
            {
                _failed = true;
                LogWarning?.Invoke($"Video '{Path}': cannot start ffmpeg: {e.Message}");
                return;
            }

            AssignToChildJob(process);
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* best effort */ }

            int generation = ++_generation;
            _process = process;
            _outWidth = width;
            _outHeight = height;
            _outFps = fps;
            _firstFrame = false;
            _startTimestamp = now;
            _lastRestartTimestamp = now;
            _shrinkSince = 0;
            _slowDownSince = 0;
            Interlocked.Exchange(ref _framesRead, 0);

            lock (_stderrTail) _stderrTail.Clear();
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (_stderrTail)
                {
                    _stderrTail.Enqueue(e.Data);
                    while (_stderrTail.Count > 20) _stderrTail.Dequeue();
                }
            };
            process.BeginErrorReadLine();

            var reader = new Thread(() => ReaderLoop(process, generation, width, height))
            {
                IsBackground = true,
                Name = "FFmpegVideoSource reader",
                Priority = ThreadPriority.BelowNormal,
            };
            reader.Start();

            LogInfo?.Invoke($"Video '{Path}': ffmpeg started ({_tier}) {width}x{height}@{fps:0.##} from {_startPosition:0.##}s");
        }

        private void StopLocked(bool savePosition)
        {
            if (_process == null)
                return;

            if (savePosition)
            {
                _startPosition += _outFps > 0 ? Interlocked.Read(ref _framesRead) / _outFps : 0;
                var total = Info.Duration.TotalSeconds;
                _startPosition = total > 0 ? _startPosition % total : 0;
            }

            _generation++; // tells the reader this stop was intentional
            var process = _process;
            _process = null;
            Interlocked.Exchange(ref _framesRead, 0);

            TryKill(process);
            process.Dispose();
        }

        private List<string> BuildArguments(Tier tier, int width, int height, double fps, double startPosition)
        {
            var fpsText = fps.ToString("0.###", CultureInfo.InvariantCulture);
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };

            switch (tier)
            {
                case Tier.HardwareZeroCopy:
                    args.AddRange(new[] { "-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11", "-extra_hw_frames", "4" });
                    break;
                case Tier.Hardware:
                    args.AddRange(new[] { "-hwaccel", "d3d11va" });
                    break;
            }

            // Software decode threads (ignored by hardware decode). Default would be one per core.
            args.AddRange(new[] { "-threads", "2" });

            // When we show far fewer frames than the source has, skip decoding non-reference
            // frames (B-frames); the fps filter picks the nearest remaining frame.
            if (Info.Fps > 0 && Info.Fps >= fps * 2)
                args.AddRange(new[] { "-skip_frame", "noref" });

            args.AddRange(new[] { "-re", "-stream_loop", "-1" });

            if (startPosition > 0.05)
                args.AddRange(new[] { "-ss", startPosition.ToString("0.###", CultureInfo.InvariantCulture) });

            args.AddRange(new[] { "-i", Path, "-an", "-sn", "-dn" });

            var scale = $"scale={width}:{height}:flags=bilinear";
            var filter = tier == Tier.HardwareZeroCopy
                ? $"fps={fpsText},hwdownload,format={_hwDownloadFormat},{scale},format=bgra"
                : $"fps={fpsText},{scale},format=bgra";

            args.AddRange(new[]
            {
                "-vf", filter,
                "-filter_threads", "1",
                "-fps_mode", "passthrough",
                "-f", "rawvideo",
                "-pix_fmt", "bgra",
                "-flush_packets", "1",
                "pipe:1",
            });

            return args;
        }

        private void ReaderLoop(Process process, int generation, int width, int height)
        {
            int frameSize = width * height * 4;
            var buffer = new byte[frameSize];
            bool gotFrame = false;

            try
            {
                var stream = process.StandardOutput.BaseStream;
                while (true)
                {
                    stream.ReadExactly(buffer, 0, frameSize);

                    if (!gotFrame)
                    {
                        gotFrame = true;
                        lock (_ctl)
                        {
                            if (generation == _generation)
                            {
                                _firstFrame = true;
                                _crashCount = 0;
                            }
                        }
                    }

                    lock (_frameLock)
                    {
                        if (generation != Volatile.Read(ref _generation))
                            break;

                        var previous = _front;
                        _front = buffer;
                        _frontWidth = width;
                        _frontHeight = height;
                        Interlocked.Increment(ref _sequence);

                        buffer = previous != null && previous.Length == frameSize ? previous : new byte[frameSize];
                    }

                    Interlocked.Increment(ref _framesRead);
                }
            }
            catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // process ended or was killed
            }

            OnReaderEnded(generation, gotFrame);
        }

        private void OnReaderEnded(int generation, bool gotFrame)
        {
            lock (_ctl)
            {
                if (_disposed || generation != _generation)
                    return; // intentional stop

                // Unexpected exit.
                var process = _process;
                if (process != null)
                {
                    try { process.WaitForExit(1000); } catch { }
                }

                StopLocked(savePosition: gotFrame);

                if (!gotFrame)
                {
                    AdvanceTierLocked();
                }
                else
                {
                    _crashCount++;
                    var backoff = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, _crashCount)));
                    _nextStartAllowedTimestamp = Stopwatch.GetTimestamp() + (long)(backoff.TotalSeconds * Stopwatch.Frequency);
                    LogWarning?.Invoke($"Video '{Path}': ffmpeg exited unexpectedly, restarting in {backoff.TotalSeconds}s. ffmpeg said:\n{StderrTail()}");
                }
            }

            try { _supervisor.Change(0, SupervisorPeriodMs); } catch (ObjectDisposedException) { }
        }

        private string StderrTail()
        {
            lock (_stderrTail)
                return string.Join("\n", _stderrTail);
        }

        private static TimeSpan Elapsed(long from, long to) =>
            TimeSpan.FromSeconds((to - from) / (double)Stopwatch.Frequency);

        internal static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        }

        internal static void AssignToChildJob(Process process) => ChildProcessJob.Assign(process);

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try { _disposeCts.Cancel(); } catch { }
            _playback = null;

            lock (_ctl)
            {
                StopLocked(savePosition: false);
            }

            _supervisor.Dispose();

            lock (_frameLock)
            {
                _front = null;
            }
        }

        // =========================================================================================
        // Windows job object: ffmpeg children die together with InfoPanel, even on a crash.
        // =========================================================================================

        private static class ChildProcessJob
        {
            private static readonly Lazy<IntPtr> Job = new(CreateJob);

            public static void Assign(Process process)
            {
                if (!OperatingSystem.IsWindows())
                    return;

                try
                {
                    var job = Job.Value;
                    if (job != IntPtr.Zero)
                        AssignProcessToJobObject(job, process.Handle);
                }
                catch { /* best effort */ }
            }

            private static IntPtr CreateJob()
            {
                if (!OperatingSystem.IsWindows())
                    return IntPtr.Zero;

                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero)
                    return IntPtr.Zero;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

                int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                var ptr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)length))
                        return IntPtr.Zero;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }

                // Handle intentionally kept open for the lifetime of the app; the OS closes it on exit,
                // which kills every ffmpeg child.
                return job;
            }

            private const int JobObjectExtendedLimitInformation = 9;
            private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize;
                public UIntPtr MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IO_COUNTERS
            {
                public ulong ReadOperationCount;
                public ulong WriteOperationCount;
                public ulong OtherOperationCount;
                public ulong ReadTransferCount;
                public ulong WriteTransferCount;
                public ulong OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public UIntPtr ProcessMemoryLimit;
                public UIntPtr JobMemoryLimit;
                public UIntPtr PeakProcessMemoryUsed;
                public UIntPtr PeakJobMemoryUsed;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateJobObjectW")]
            private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);
        }
    }
}
