using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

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

    /// <summary>
    /// Encodes one BGRA frame of <paramref name="width"/>x<paramref name="height"/> as JPEG, rotated
    /// clockwise by <paramref name="rotationClockwise"/> degrees into <paramref name="outWidth"/>x<paramref name="outHeight"/>.
    /// </summary>
    public delegate byte[]? JpegFrameEncoder(ReadOnlySpan<byte> bgra, int width, int height, int rotationClockwise, int outWidth, int outHeight);

    /// <summary>Decodes a whole file into constant-rate BGRA frames of the given size.</summary>
    public delegate void VideoFrameDecoder(string path, int width, int height, double fps, double sourceFps,
        CancellationToken token, DecodedFrameHandler onFrame);

    public enum VideoCacheState
    {
        /// <summary>Waiting for the consumer size, or loading an existing cache file from disk.</summary>
        Pending,
        /// <summary>Pre-decoding; another player should show the video meanwhile.</summary>
        Building,
        /// <summary>Frames are in memory; playback needs no decoder.</summary>
        Ready,
        /// <summary>Cannot pre-decode (too long, decode error); another player must be used.</summary>
        Unavailable,
    }

    /// <summary>
    /// Pre-decoded playback for local video files.
    ///
    /// Once consumers have asked for frames (which tells us the size the panels draw at), the whole
    /// video is decoded once on a low-priority thread into JPEG frames at that size and at most 30 fps,
    /// and saved to disk. Playback then just picks the frame for the current time: no decoder, no
    /// GPU, no ffmpeg process. While the cache is being built the caller shows the video another way
    /// (Flyleaf); <see cref="CacheState"/> says which.
    /// </summary>
    public sealed class FFmpegVideoSource : IDisposable
    {
        private const double MaxFps = 30;
        private const double DefaultFps = 30;
        private const int MaxBuilds = 3;
        private const int SupervisorPeriodMs = 250;
        private static readonly TimeSpan SizeSettleTime = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan DemandWindow = TimeSpan.FromSeconds(3);

        /// <summary>Optional logging hooks (kept free of a logging dependency so the class stays self-contained).</summary>
        public static Action<string>? LogInfo;
        public static Action<string>? LogWarning;

        /// <summary>Set by the host: decodes files (in-process FFmpeg in InfoPanel).</summary>
        public static VideoFrameDecoder? Decoder;

        /// <summary>Set by the host: encodes frames to JPEG (SkiaSharp in InfoPanel).</summary>
        public static JpegFrameEncoder? Encoder;

        public VideoProbeInfo Info { get; }
        public string Path { get; }

        private sealed record CachePlayback(VideoFrameCache Cache, long EpochTimestamp, double StartPosition);

        private readonly object _lock = new();
        private readonly Timer _supervisor;
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Dictionary<(int W, int H), long> _demand = new();
        private long _firstDemandTimestamp;
        private volatile CachePlayback? _playback;
        private volatile VideoCacheState _state = VideoCacheState.Pending;
        private bool _building;
        private int _builds;
        private double _startPosition;
        private volatile bool _disposed;

        private FFmpegVideoSource(string path, VideoProbeInfo info)
        {
            Path = path;
            Info = info;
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
            if (Decoder == null || Encoder == null)
            {
                LogWarning?.Invoke("Video pre-decoding not configured (no decoder/encoder).");
                return null;
            }

            ffmpegPath ??= ResolveFFmpegPath();
            if (ffmpegPath == null)
            {
                LogWarning?.Invoke("ffmpeg executable not found; cannot probe video.");
                return null;
            }

            var info = Probe(ffmpegPath, path);
            if (info == null || info.Width <= 0 || info.Height <= 0)
            {
                LogWarning?.Invoke($"Could not probe video '{path}'.");
                return null;
            }

            LogInfo?.Invoke($"Video '{path}': {info}");
            return new FFmpegVideoSource(path, info);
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

        public VideoCacheState CacheState => _state;

        /// <summary>True once the whole video is pre-decoded and playing from memory.</summary>
        public bool IsPlayingFromCache => _playback != null;

        public double OutputFps => _playback?.Cache.Fps ?? TargetFps;

        private double TargetFps => Math.Min(MaxFps, Info.Fps > 0 ? Info.Fps : DefaultFps);

        /// <summary>Clockwise rotation needed to display the decoded frames upright.</summary>
        private int RotationClockwise => ((-Info.Rotation) % 360 + 360) % 360;

        /// <summary>Current playback position (loops within the duration).</summary>
        public TimeSpan Position
        {
            get
            {
                var playback = _playback;
                if (playback != null)
                    return TimeSpan.FromSeconds(FrameIndex(playback, Stopwatch.GetTimestamp()) / playback.Cache.Fps);

                lock (_lock)
                    return TimeSpan.FromSeconds(_startPosition);
            }
        }

        /// <summary>Continue playback from <paramref name="position"/>.</summary>
        public void Seek(TimeSpan position)
        {
            lock (_lock)
            {
                var seconds = Math.Max(0, position.TotalSeconds);
                var total = Info.Duration.TotalSeconds;
                _startPosition = total > 0 ? seconds % total : seconds;

                var playback = _playback;
                if (playback != null)
                    _playback = playback with { EpochTimestamp = Stopwatch.GetTimestamp(), StartPosition = _startPosition };
            }
        }

        /// <summary>
        /// Tells the source a consumer draws this video at this size. Call on every render tick,
        /// whichever player currently shows the video. Cheap.
        /// </summary>
        public void RequestFrame(int width, int height)
        {
            if (_disposed || width <= 0 || height <= 0)
                return;

            long now = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                if (_firstDemandTimestamp == 0)
                    _firstDemandTimestamp = now;
                _demand[(width, height)] = now;
            }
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

            long index = FrameIndex(playback, Stopwatch.GetTimestamp());
            jpeg = playback.Cache.Frames[(int)index];
            key = ((long)playback.Cache.Id << 32) | index;
            width = playback.Cache.Width;
            height = playback.Cache.Height;
            return true;
        }

        private static long FrameIndex(CachePlayback playback, long now)
        {
            var count = playback.Cache.Frames.Count;
            var elapsed = playback.StartPosition + Elapsed(playback.EpochTimestamp, now).TotalSeconds;
            var index = (long)Math.Floor(elapsed * playback.Cache.Fps) % count;
            return index < 0 ? index + count : index;
        }

        // =========================================================================================
        // Cache management
        // =========================================================================================

        private void Supervise()
        {
            if (_disposed || !Monitor.TryEnter(_lock))
                return;

            try
            {
                if (_disposed || _building || _state == VideoCacheState.Unavailable || _firstDemandTimestamp == 0)
                    return;

                long now = Stopwatch.GetTimestamp();

                // Give every consumer (desktop window, each panel) a moment to report its size.
                if (_playback == null && Elapsed(_firstDemandTimestamp, now) < SizeSettleTime)
                    return;

                var wanted = LargestRecentDemandLocked(now);
                if (wanted.W <= 0)
                    return;

                var size = FitOutputSize(wanted.W, wanted.H);
                var playback = _playback;
                if (playback != null && playback.Cache.Width >= size.W * 0.95 && playback.Cache.Height >= size.H * 0.95)
                    return; // current cache is good enough

                if (_builds >= MaxBuilds)
                    return;

                StartBuildLocked(size.W, size.H, TargetFps);
            }
            catch (Exception e)
            {
                LogWarning?.Invoke($"Video '{Path}' supervisor error: {e}");
            }
            finally
            {
                Monitor.Exit(_lock);
            }
        }

        private (int W, int H) LargestRecentDemandLocked(long now)
        {
            int bestW = 0, bestH = 0;
            List<(int, int)>? stale = null;

            foreach (var (key, last) in _demand)
            {
                var age = Elapsed(last, now);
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
            }

            if (stale != null)
            {
                foreach (var key in stale)
                    _demand.Remove(key);
            }

            return (bestW, bestH);
        }

        /// <summary>Never store more pixels than the source has; keep the requested aspect.</summary>
        private (int W, int H) FitOutputSize(int reqW, int reqH)
        {
            double scale = Math.Min(1.0, Math.Min((double)Info.Width / reqW, (double)Info.Height / reqH));
            int w = Math.Max(2, (int)Math.Round(reqW * scale));
            int h = Math.Max(2, (int)Math.Round(reqH * scale));
            return (w & ~1, h & ~1);
        }

        private void StartBuildLocked(int width, int height, double fps)
        {
            _builds++;
            _building = true;

            var cacheFile = VideoFrameCache.GetCacheFilePath(Path, width, height, fps);
            bool fromDisk = File.Exists(cacheFile);
            if (_playback == null)
                _state = fromDisk ? VideoCacheState.Pending : VideoCacheState.Building;

            var token = _disposeCts.Token;
            var thread = new Thread(() => BuildCache(cacheFile, width, height, fps, token))
            {
                IsBackground = true,
                Name = "Video pre-decode",
                Priority = ThreadPriority.Lowest,
            };
            thread.Start();
        }

        private void BuildCache(string cacheFile, int width, int height, double fps, CancellationToken token)
        {
            VideoFrameCache? cache = null;
            string? error = null;
            var stopwatch = Stopwatch.StartNew();

            try
            {
                cache = VideoFrameCache.TryLoad(cacheFile, width, height, fps);
                if (cache != null)
                {
                    LogInfo?.Invoke($"Video '{Path}': loaded pre-decoded frames, {cache}");
                }
                else
                {
                    lock (_lock)
                    {
                        if (_playback == null)
                            _state = VideoCacheState.Building;
                    }

                    LogInfo?.Invoke($"Video '{Path}': pre-decoding to {width}x{height}@{fps:0.##}...");
                    cache = VideoFrameCache.Build(Decoder!, Encoder!, Path, width, height, fps, Info.Fps, RotationClockwise, token, out error);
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

            lock (_lock)
            {
                _building = false;
                if (_disposed)
                    return;

                if (cache == null)
                {
                    if (!token.IsCancellationRequested)
                        LogWarning?.Invoke($"Video '{Path}': cannot pre-decode ({error}).");

                    if (_playback == null)
                        _state = VideoCacheState.Unavailable;
                    _builds = MaxBuilds; // don't retry
                    return;
                }

                double position = _playback != null
                    ? FrameIndex(_playback, Stopwatch.GetTimestamp()) / _playback.Cache.Fps
                    : _startPosition;

                _playback = new CachePlayback(cache, Stopwatch.GetTimestamp(), position);
                _state = VideoCacheState.Ready;
            }
        }

        // =========================================================================================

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

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try { _disposeCts.Cancel(); } catch { }
            _supervisor.Dispose();
            _playback = null;
        }
    }
}
