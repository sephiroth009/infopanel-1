using FlyleafLib;
using FlyleafLib.MediaPlayer;
using InfoPanel.Extensions;
using InfoPanel.Monitors.PluginProxies;
using InfoPanel.Utils;
using InfoPanel.Video;
using Microsoft.Extensions.Caching.Memory;
using SkiaSharp;
using Svg.Skia;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using Serilog;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace InfoPanel.Models
{
    public partial class LockedImage : IDisposable
    {
        private static readonly ILogger Logger = Log.ForContext<LockedImage>();
        
        public enum ImageType
        {
            SK, SVG, FFMPEG, PLUGIN
        }

        public readonly string ImagePath;
        private readonly ConcurrentDictionary<Guid, ImageDisplayItem> imageDisplayItems = [];

        private readonly TypedMemoryCache<SKImageFrameSlot[]> SKImageMemoryCache = new(new MemoryCacheOptions()
        {
            ExpirationScanFrequency = TimeSpan.FromSeconds(5)
        });

        private readonly TypedMemoryCache<SKImageFrameSlot[]> SKGLImageMemoryCache = new();

        private int _width;
        private int _height;

        public int Width
        {
            get
            {
                if (_width == 0 && _backgroundVideoPlayer != null)
                {
                    _width = _backgroundVideoPlayer.Video.Width;
                }
                return _width;
            }
            private set => _width = value;
        }

        public int Height
        {
            get
            {
                if (_height == 0 && _backgroundVideoPlayer != null)
                {
                    _height = _backgroundVideoPlayer.Video.Height;
                }
                return _height;
            }
            private set => _height = value;
        }

        public readonly ImageType Type;

        private readonly SKSvg? SKSvg;

        // Video playback has two engines:
        //  * _videoSource (FFmpegVideoSource): lightweight, demand-driven ffmpeg child process. Used for
        //    local files while muted — the common case for panel backgrounds.
        //  * _backgroundVideoPlayer (Flyleaf): full player. Used for streams (rtsp/http/m3u8), for local
        //    files when the user turns the volume up (audio + A/V sync), and as a fallback.
        private Player? _backgroundVideoPlayer;
        private Config? _config;
        private readonly FFmpegVideoSource? _videoSource;
        private volatile bool _useFlyleaf;
        private int _engineSwitching;
        private float _requestedVolume;
        private readonly Dictionary<(int W, int H), (long Key, SKImage Image)> _videoFrameCache = new();
        private byte[]? _snapshotPixelBuffer;
        private SKImage? _videoFrame;                 // latest lightweight frame at decoder/cache size
        private long _videoFrameKey = long.MinValue;

        private bool UsingLightweightVideo => _videoSource != null && !_useFlyleaf;

        static LockedImage()
        {
            FFmpegVideoSource.LogInfo = message => Log.ForContext<FFmpegVideoSource>().Information("{Message}", message);
            FFmpegVideoSource.LogWarning = message => Log.ForContext<FFmpegVideoSource>().Warning("{Message}", message);
            FFmpegVideoSource.Decoder ??= InProcessVideoDecoder.Decode;
            FFmpegVideoSource.Encoder ??= EncodeJpegFrame;
        }

        /// <summary>
        /// Flyleaf is needed when the user wants sound, or while the pre-decoded frames are not
        /// available (being built, or the video cannot be pre-decoded).
        /// </summary>
        private bool WantFlyleaf()
        {
            var source = _videoSource;
            if (source == null || _requestedVolume > 0)
                return true;

            return source.CacheState is VideoCacheState.Building or VideoCacheState.Unavailable;
        }

        /// <summary>JPEG-encodes one decoded frame for the video frame cache (rotating it upright if needed).</summary>
        private static unsafe byte[]? EncodeJpegFrame(ReadOnlySpan<byte> bgra, int width, int height, int rotationClockwise, int outWidth, int outHeight)
        {
            const int quality = 85;
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);

            fixed (byte* ptr = bgra)
            {
                using var pixmap = new SKPixmap(info, (IntPtr)ptr, width * 4);

                if (rotationClockwise == 0)
                {
                    using var data = pixmap.Encode(SKEncodedImageFormat.Jpeg, quality);
                    return data?.ToArray();
                }

                using var source = SKImage.FromPixels(pixmap);
                using var surface = SKSurface.Create(new SKImageInfo(outWidth, outHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
                if (source == null || surface == null)
                    return null;

                var canvas = surface.Canvas;
                switch (rotationClockwise)
                {
                    case 90:
                        canvas.Translate(outWidth, 0);
                        break;
                    case 180:
                        canvas.Translate(outWidth, outHeight);
                        break;
                    case 270:
                        canvas.Translate(0, outHeight);
                        break;
                }
                canvas.RotateDegrees(rotationClockwise);
                canvas.DrawImage(source, 0, 0);

                using var rotated = surface.Snapshot();
                using var encoded = rotated.Encode(SKEncodedImageFormat.Jpeg, quality);
                return encoded?.ToArray();
            }
        }

        public TimeSpan? CurrentTime => UsingLightweightVideo
            ? _videoSource!.Position
            : TimeSpan.FromMilliseconds(_backgroundVideoPlayer?.CurTime / 10000 ?? 0);

        public TimeSpan? Duration => UsingLightweightVideo
            ? _videoSource!.Info.Duration
            : TimeSpan.FromMilliseconds(_backgroundVideoPlayer?.Duration / 10000 ?? 0);

        public double? FrameRate => _videoSource != null
            ? _videoSource.Info.Fps
            : _backgroundVideoPlayer?.VideoDecoder.VideoStream.FPS;

        public bool HasAudio => UsingLightweightVideo ? false : !_backgroundVideoPlayer?.Audio.Mute ?? false;

        public bool IsLive => !UsingLightweightVideo && (_backgroundVideoPlayer?.IsLive ?? false);

        public Status? VideoPlayerStatus => UsingLightweightVideo
            ? Status.Playing
            : _backgroundVideoPlayer?.Status;

        public float Volume
        {
            get
            {
                if (_videoSource != null)
                {
                    return _requestedVolume;
                }

                if (_backgroundVideoPlayer?.Audio != null && _config?.Audio != null)
                {
                    return (float)_backgroundVideoPlayer.Audio.Volume / _config.Audio.VolumeMax;
                }
                return 0f;
            }
            set
            {
                // Clamp value between 0 and 1
                value = Math.Clamp(value, 0f, 1f);
                _requestedVolume = value;

                var player = _backgroundVideoPlayer;
                var config = _config;
                if (player?.Audio != null && config?.Audio != null)
                {
                    player.Audio.Volume = (int)Math.Round(value * config.Audio.VolumeMax);
                }

                // Local file: sound needs the full player; muted playback uses the lightweight decoder.
                if (_videoSource != null)
                {
                    SetFlyleafEngine(WantFlyleaf(), value > 0 ? "volume turned up" : "muted");
                }
            }
        }

        public readonly long Frames;
        public readonly long TotalFrameTime;

        private readonly SKCodec? _codec;
        private readonly Stream? _stream;
        private SKBitmap? _compositeBitmap;
        private readonly long[]? _cumulativeFrameTimes;
        private int _lastRenderedFrame = -1;

        private readonly ProxyPluginImage? _pluginImage;

        private readonly object Lock = new();
        private const int AccessLockTimeoutMs = 50;
        private bool IsDisposed = false;

        private readonly Stopwatch Stopwatch = new();

        public bool Loaded { get; private set; } = false;

        /// <summary>When this image was created/downloaded. Used for the URL refresh interval.</summary>
        public readonly DateTime LoadedAtUtc = DateTime.UtcNow;

        /// <summary>
        /// Creates a LockedImage backed by a plugin image proxy (shared memory).
        /// </summary>
        internal LockedImage(string imagePath, ProxyPluginImage pluginImage)
        {
            ImagePath = imagePath;
            _pluginImage = pluginImage;
            Type = ImageType.PLUGIN;
            Width = pluginImage.Width;
            Height = pluginImage.Height;
            Frames = 1;
            Loaded = true;
        }

        public LockedImage(string imagePath, ImageDisplayItem? sourceImageDisplayItem)
        {
            ImagePath = imagePath;

            try
            {
                var uri = new UriBuilder(imagePath) { Query = "" };
                var strippedUrl = uri.Uri.ToString();
                if (strippedUrl.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ImagePath.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)
                        && !ImagePath.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ImagePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            && !ImagePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                            && !File.Exists(ImagePath))
                        {
                            throw new ArgumentException("Video file does not exist.", nameof(imagePath));
                        }
                    }

                    Type = ImageType.FFMPEG;

                    bool isStream = ImagePath.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)
                        || ImagePath.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)
                        || ImagePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || ImagePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
                        || strippedUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

                    if (!isStream)
                    {
                        _videoSource = FFmpegVideoSource.TryCreate(ImagePath);
                        if (_videoSource != null)
                        {
                            var info = _videoSource.Info;
                            Width = info.Width;
                            Height = info.Height;
                            Frames = Math.Max(2, (long)(info.Duration.TotalSeconds * (info.Fps > 0 ? info.Fps : 30)));
                            TotalFrameTime = info.Duration.Ticks;
                            Loaded = true;
                            return;
                        }

                        Log.Warning("Lightweight video decoder unavailable for {ImagePath}, using Flyleaf", ImagePath);
                    }

                    try
                    {
                        _backgroundVideoPlayer = CreateFlyleafPlayer(ImagePath, out _config);

                        Width = (int)_backgroundVideoPlayer.decoder.VideoStream.Width;
                        Height = (int)_backgroundVideoPlayer.decoder.VideoStream.Height;
                        Frames = _backgroundVideoPlayer.decoder.VideoStream.TotalFrames;

                        if (Frames == 0 && _backgroundVideoPlayer.IsLive)
                        {
                            Frames = long.MaxValue;
                        }

                        TotalFrameTime = _backgroundVideoPlayer.Duration;

                        Log.Information("Player Status: {Status}, IsLive: {IsLive}",
                         _backgroundVideoPlayer.Status, _backgroundVideoPlayer.IsLive);
                        Log.Information("Video: {Width}x{Height}, Codec: {Codec}, FPS: {FPS}",
                            Width, Height,
                            _backgroundVideoPlayer.Video.Codec, _backgroundVideoPlayer.VideoDecoder.VideoStream.FPS);
                        Log.Information("Renderer VP: {VP}, CanPresent: {CanPresent}",
                            _backgroundVideoPlayer.Renderer.VideoProcessor,
                            _backgroundVideoPlayer.Renderer.SwapChain.CanPresent);

                        Loaded = true;
                        return;
                    }
                    catch (Exception e)
                    {
                        throw new ArgumentException($"Error initializing video player: {e.Message}");
                    }
                }
                else if (ImagePath.IsUrl())
                {
                    using HttpClient client = new();
                    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/58.0.3029.110 Safari/537.3");

                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, ImagePath);
                        using var response = client.Send(request);
                        response.EnsureSuccessStatusCode();
                        _stream = new MemoryStream();
                        response.Content.ReadAsStream().CopyTo(_stream);
                        _stream.Position = 0;
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e, "Error loading image from URL");
                    }
                }
                else if (File.Exists(ImagePath))
                {
                    try
                    {
                        var fileStream = new FileStream(ImagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        _stream = new MemoryStream();
                        fileStream.CopyTo(_stream);
                        fileStream.Dispose();
                        _stream.Position = 0;

                        Logger.Debug("Image loaded from file: {ImagePath}", ImagePath);
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e, "Error loading image from file");
                    }
                }


                if (_stream == null)
                {
                    throw new ArgumentException("Image path is invalid or file does not exist.", nameof(imagePath));
                }

                if (IsSvgContent(_stream))
                {
                    Type = ImageType.SVG;

                    SKSvg = new SKSvg();
                    SKSvg.Load(_stream);

                    if (SKSvg.Picture is SKPicture picture)
                    {
                        Width = (int)picture.CullRect.Width;
                        Height = (int)picture.CullRect.Height;
                        Frames = 1;
                    }
                }
                else
                {
                    _codec?.Dispose();
                    _codec = SKCodec.Create(_stream);

                    if (_codec == null)
                    {
                        Log.Error("Failed to create SKCodec for {ImagePath}", ImagePath);
                        throw new ArgumentException("Unsupported image format or codec creation failed.", nameof(imagePath));
                    }

                    Width = _codec.Info.Width;
                    Height = _codec.Info.Height;

                    Frames = _codec.FrameCount;

                    //ensure at least 1 frame
                    if (Frames == 0)
                    {
                        Frames = 1;
                    }

                    _cumulativeFrameTimes = new long[Frames];

                    if (Frames > 1)
                    {
                        for (int i = 0; i < Frames; i++)
                        {
                            var frameDelay = _codec.FrameInfo[i].Duration;

                            if (frameDelay == 0)
                            {
                                frameDelay = 100;
                            }

                            TotalFrameTime += frameDelay;
                            _cumulativeFrameTimes[i] = TotalFrameTime;
                        }

                        //start the stopwatch
                        Stopwatch.Start();
                    }
                }

                if (sourceImageDisplayItem != null)
                {
                    AddImageDisplayItem(sourceImageDisplayItem);
                }

                Loaded = true;
            }
            catch (Exception e)
            {
                Log.Error(e, "Error initializing LockedImage for {ImagePath}", ImagePath);
            }
        }

        public void AddImageDisplayItem(ImageDisplayItem item)
        {
            if (imageDisplayItems.TryAdd(item.Guid, item))
            {
                item.Profile.PropertyChanged += Profile_PropertyChanged;
                item.PropertyChanged += ImageDisplayItem_PropertyChanged;

                UpdateVolume();
            }
        }

        public void RemoveImageDisplayItem(ImageDisplayItem item)
        {
            if (imageDisplayItems.TryRemove(item.Guid, out _))
            {
                item.Profile.PropertyChanged -= Profile_PropertyChanged;
                item.PropertyChanged -= ImageDisplayItem_PropertyChanged;

                UpdateVolume();
            }
        }

        private void Profile_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(Profile.Active):
                    UpdateVolume();
                    break;
            }
        }

        private void ImageDisplayItem_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(ImageDisplayItem.Volume):
                case nameof(ImageDisplayItem.Hidden):
                    UpdateVolume();
                    break;
            }
        }

        private void UpdateVolume()
        {
            int volume = 0;
            foreach (var item in imageDisplayItems.Values)
            {
                if (item.Profile.Active && !item.Hidden && item.Volume > volume)
                {
                    volume = item.Volume;
                }
            }

            Volume = volume / 100f;
        }

        private static bool IsSvgContent(Stream stream)
        {
            if (stream.Length < 512)
            {
                return false;
            }

            var buffer = new byte[512];
            stream.Read(buffer, 0, buffer.Length);
            stream.Position = 0;

            // Check for SVG markers in the first bytes
            var text = Encoding.UTF8.GetString(buffer);
            return text.Contains("<svg", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("<?xml", StringComparison.OrdinalIgnoreCase) && text.Contains("svg", StringComparison.OrdinalIgnoreCase);
        }

        private SKBitmap? GetSKBitmapFromSK(int frame)
        {
            if (_stream != null && _codec != null)
            {
                var info = _codec.Info;
                _compositeBitmap ??= new SKBitmap(info);

                SKBitmap? keepCopy = null;

                if (frame != _lastRenderedFrame)
                {
                    if (_lastRenderedFrame >= frame)
                    {
                        ResetCompositeBitmap(_compositeBitmap);
                        _lastRenderedFrame = -1;
                    }

                    for (int i = _lastRenderedFrame + 1; i <= frame; i++)
                    {

                        SKCodecFrameInfo? frameInfo = null;
                        if (_codec.FrameCount > 0)
                        {
                            frameInfo = _codec.FrameInfo[i];
                            if (frameInfo?.DisposalMethod == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
                            {
                                ResetCompositeBitmap(_compositeBitmap);
                            }
                            else if (frameInfo?.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
                            {
                                keepCopy?.Dispose();
                                keepCopy = _compositeBitmap.Copy();
                            }
                        }

                        //var options = new SKCodecOptions(i, i > 0 ? i - 1 : 0);
                        var requiredFrame = frameInfo?.RequiredFrame ?? (i > 0 ? i - 1 : 0);

                        var options = new SKCodecOptions(i, requiredFrame);
                        try
                        {
                            var r = _codec.GetPixels(info, _compositeBitmap.GetPixels(), options);

                            if (r != SKCodecResult.Success)
                            {
                                Log.Error("SKCodec error: {Result} at frame i={FrameIndex}", r, i);
                                return null;
                            }
                        }
                        catch (Exception e)
                        {
                            Log.Error(e, "Error getting pixels from codec at frame {FrameIndex}", i);
                        }
                    }

                    _lastRenderedFrame = frame;
                }

                var result = _compositeBitmap.Copy(SKColorType.Bgra8888);

                if (keepCopy != null)
                {
                    _compositeBitmap?.Dispose();
                    _compositeBitmap = keepCopy;
                }

                return result;
            }

            return null;
        }


        private static void ResetCompositeBitmap(SKBitmap bitmap)
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
        }

        private int GetCurrentFrameCount()
        {
            if (_codec == null || _cumulativeFrameTimes == null || Frames <= 1 || TotalFrameTime == 0)
            {
                return 0;
            }

            var elapsedTime = Stopwatch.ElapsedMilliseconds;

            // Reset stopwatch every day (24 hours).
            if (elapsedTime >= 86400000)
            {
                Stopwatch.Restart();
                elapsedTime = 0;
            }

            var elapsedFrameTime = elapsedTime % TotalFrameTime;

            // Use binary search to find the current frame index
            int index = Array.BinarySearch(_cumulativeFrameTimes, (int)elapsedFrameTime);

            // BinarySearch returns a negative value if the exact value isn't found.
            if (index < 0)
            {
                index = ~index;
            }

            // Handle wrapping around if needed
            if (index >= _cumulativeFrameTimes.Length)
            {
                index = 0; // Wrap to the first frame
            }

            return index;
        }

        public void AccessSVG(Action<SKPicture> access)
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException("LockedImage");
            }

            if (!Loaded)
            {
                return;
            }

            if (!Monitor.TryEnter(Lock, AccessLockTimeoutMs))
            {
                return;
            }

            try
            {
                if (SKSvg?.Picture is SKPicture picture)
                {
                    access(picture);
                }
            }
            finally
            {
                Monitor.Exit(Lock);
            }
        }

        private SKImageFrameSlot[] GetSKBitmapFrameCache(string cacheHint)
        {
            lock (Lock)
            {
                SKImageMemoryCache.TryGetValue(cacheHint, out var cacheValue);
                if (cacheValue == null)
                {
                    cacheValue = new SKImageFrameSlot[Frames];
                    for (int i = 0; i < Frames; i++)
                    {
                        cacheValue[i] = new SKImageFrameSlot();
                    }

                    SKImageMemoryCache.Set(cacheHint, cacheValue, new MemoryCacheEntryOptions
                    {
                        SlidingExpiration = TimeSpan.FromSeconds(5),
                        PostEvictionCallbacks = {
                            new PostEvictionCallbackRegistration
                            {
                                EvictionCallback = (key, value, reason, state) =>
                                {
                                    Log.Debug("Cache entry '{Key}' evicted due to {Reason}.", key, reason);
                                    if (value is SKImageFrameSlot[] slots)
                                    {
                                        foreach (var slot in slots)
                                        {
                                            slot.Dispose();
                                        }
                                    }
                                }
                            }
                        }
                    });
                }

                return cacheValue;
            }
        }

        public SKImageFrameSlot[] GetD2DBitmapFrameCache(string cacheHint)
        {
            lock (Lock)
            {
                SKGLImageMemoryCache.TryGetValue(cacheHint, out var cacheValue);
                if (cacheValue == null)
                {
                    cacheValue = new SKImageFrameSlot[Frames];
                    for (int i = 0; i < Frames; i++)
                    {
                        cacheValue[i] = new SKImageFrameSlot();
                    }

                    SKGLImageMemoryCache.Set(cacheHint, cacheValue);
                }

                return cacheValue;
            }
        }

        /// <summary>Creates and opens a (muted) Flyleaf player for the given path.</summary>
        private static Player CreateFlyleafPlayer(string path, out Config config)
        {
            config = new Config();
            config.Player.AutoPlay = true;

            if (path.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase))
            {
                config.Player.MaxLatency = TimeSpan.FromMilliseconds(100).Ticks; //100ms latency
            }

            // Inform the lib to refresh stats
            config.Player.Stats = true;
            config.Player.UICurTime = UIRefreshType.PerFrame; // Refresh CurTime on every frame for progress bar

            // Ensure snapshots are always up-to-date for streaming content
            config.Player.SnapshotAlways = true;

            // Snapshots are taken at panel size; no need for a decoder thread per core.
            config.Decoder.VideoThreads = Math.Min(Environment.ProcessorCount, 4);

            var player = new Player(config)
            {
                LoopPlayback = true,
            };

            player.Audio.Volume = 0; // Start muted
            player.Open(path);

            Thread.Sleep(50);

            return player;
        }

        /// <summary>
        /// Switches a local video between the lightweight decoder and Flyleaf (needed for audio).
        /// Heavy work runs off the calling (render/UI) thread.
        /// </summary>
        private void SetFlyleafEngine(bool useFlyleaf, string reason)
        {
            var source = _videoSource;
            if (source == null || IsDisposed)
                return;

            if (useFlyleaf == _useFlyleaf)
                return;

            if (Interlocked.Exchange(ref _engineSwitching, 1) == 1)
                return; // a switch is in progress; it re-checks the wanted state when done

            Task.Run(() =>
            {
                bool switched = false;
                try
                {
                    if (useFlyleaf)
                    {
                        var position = source.Position;
                        Logger.Information("Video {ImagePath}: switching to Flyleaf ({Reason})", ImagePath, reason);

                        var player = CreateFlyleafPlayer(ImagePath, out var config);
                        player.Audio.Volume = (int)Math.Round(_requestedVolume * config.Audio.VolumeMax);
                        if (position.TotalMilliseconds > 500)
                        {
                            player.Seek((int)position.TotalMilliseconds);
                        }

                        lock (Lock)
                        {
                            if (IsDisposed)
                            {
                                player.Dispose();
                                return;
                            }

                            _backgroundVideoPlayer = player;
                            _config = config;
                            _useFlyleaf = true;
                            ClearVideoFrameCache();
                        }
                        switched = true;
                    }
                    else
                    {
                        Player? old;
                        lock (Lock)
                        {
                            var player = _backgroundVideoPlayer;
                            if (player != null)
                            {
                                source.Seek(TimeSpan.FromMilliseconds(player.CurTime / 10000));
                            }

                            old = player;
                            _backgroundVideoPlayer = null;
                            _config = null;
                            _useFlyleaf = false;
                            ClearVideoFrameCache();
                        }

                        Logger.Information("Video {ImagePath}: switching to lightweight decoder ({Reason})", ImagePath, reason);
                        old?.Stop();
                        old?.Dispose();
                        switched = true;
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(e, "Video {ImagePath}: failed to switch playback engine", ImagePath);
                }
                finally
                {
                    Interlocked.Exchange(ref _engineSwitching, 0);
                }

                // The volume may have changed while we were switching (don't retry after a failure).
                bool wanted = WantFlyleaf();
                if (switched && wanted != _useFlyleaf && !IsDisposed)
                {
                    SetFlyleafEngine(wanted, "volume changed during switch");
                }
            });
        }

        private void ClearVideoFrameCache()
        {
            ClearScaledVideoFrames();
            _videoFrame?.Dispose();
            _videoFrame = null;
            _videoFrameKey = long.MinValue;
        }

        private void ClearScaledVideoFrames()
        {
            foreach (var entry in _videoFrameCache.Values)
            {
                entry.Image.Dispose();
            }
            _videoFrameCache.Clear();
        }

        /// <summary>
        /// Pre-decoded playback: decodes the JPEG for the current time once, shares it with every
        /// consumer, and keeps one resampled copy per additional consumer size.
        /// Must be called with <see cref="Lock"/> held.
        /// </summary>
        private void AccessCachedVideoFrame(FFmpegVideoSource source, int targetWidth, int targetHeight, Action<SKImage> access)
        {
            if (source.TryGetCachedFrame(out var jpeg, out var cacheKey, out _, out _))
            {
                if (cacheKey != _videoFrameKey || _videoFrame == null)
                {
                    using var bitmap = SKBitmap.Decode(jpeg);
                    var decoded = bitmap != null ? SKImage.FromBitmap(bitmap) : null;
                    if (decoded != null)
                    {
                        SetVideoFrame(decoded, cacheKey);
                    }
                }
            }

            var current = _videoFrame;
            if (current == null)
            {
                return; // nothing decoded yet
            }

            if (current.Width == targetWidth && current.Height == targetHeight)
            {
                access(current);
                return;
            }

            // This consumer draws at another size than the one driving the decoder/cache.
            var sizeKey = (targetWidth, targetHeight);
            if (_videoFrameCache.TryGetValue(sizeKey, out var cached) && cached.Key == _videoFrameKey)
            {
                access(cached.Image);
                return;
            }

            using var surface = SKSurface.Create(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface == null)
            {
                return;
            }

            surface.Canvas.DrawImage(current, new SKRect(0, 0, targetWidth, targetHeight),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            var scaled = surface.Snapshot();

            if (_videoFrameCache.Count > 8)
            {
                ClearScaledVideoFrames();
            }
            else if (cached.Image != null)
            {
                cached.Image.Dispose();
            }

            _videoFrameCache[sizeKey] = (_videoFrameKey, scaled);
            access(scaled);
        }

        private void SetVideoFrame(SKImage frame, long key)
        {
            _videoFrame?.Dispose();
            _videoFrame = frame;
            _videoFrameKey = key;
        }

        /// <summary>
        /// Flyleaf path: snapshot only when the player has advanced to a new frame, and reuse the
        /// pixel buffer. Must be called with <see cref="Lock"/> held.
        /// </summary>
        private unsafe void AccessFlyleafFrame(Player player, int targetWidth, int targetHeight, Action<SKImage> access)
        {
            var key = (targetWidth, targetHeight);
            long curTime = player.CurTime;

            if (_videoFrameCache.TryGetValue(key, out var cached) && cached.Key == curTime && curTime != 0)
            {
                access(cached.Image);
                return;
            }

            var bitmapSource = player.TakeSnapshotToBitmapSource((uint)targetWidth, (uint)targetHeight);
            if (bitmapSource == null)
                return;

            var info = new SKImageInfo(bitmapSource.PixelWidth, bitmapSource.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            int size = info.RowBytes * info.Height;
            if (_snapshotPixelBuffer == null || _snapshotPixelBuffer.Length != size)
            {
                _snapshotPixelBuffer = new byte[size];
            }

            bitmapSource.CopyPixels(_snapshotPixelBuffer, info.RowBytes, 0);

            SKImage? image;
            fixed (byte* ptr = _snapshotPixelBuffer)
            {
                image = SKImage.FromPixelCopy(info, (IntPtr)ptr, info.RowBytes);
            }

            if (image == null)
                return;

            if (_videoFrameCache.Count > 8)
            {
                ClearScaledVideoFrames();
            }
            else if (cached.Image != null)
            {
                cached.Image.Dispose();
            }

            _videoFrameCache[key] = (curTime, image);
            access(image);
        }

        public static SKImage ConvertBitmapSourceToSKImage(BitmapSource bitmapSource)
        {
            var info = new SKImageInfo(bitmapSource.PixelWidth, bitmapSource.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            var pixels = new byte[info.RowBytes * info.Height];
            bitmapSource.CopyPixels(pixels, info.RowBytes, 0);

            var pinnedArray = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                return SKImage.FromPixelCopy(info, pinnedArray.AddrOfPinnedObject(), info.RowBytes);
            }
            finally
            {
                pinnedArray.Free();
            }
        }

        public void AccessSK(int targetWidth, int targetHeight, Action<SKImage> access, bool cache = true, string cacheHint = "default", GRContext? grContext = null)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            if (!Loaded)
            {
                return;
            }

            if (targetWidth <= 0 || targetHeight <= 0)
                return;

            if (!Monitor.TryEnter(Lock, AccessLockTimeoutMs))
            {
                return;
            }

            try
            {
                if (Type == ImageType.PLUGIN)
                {
                    if (_pluginImage != null)
                    {
                        using var snapshot = _pluginImage.GetCurrentFrame();
                        if (snapshot != null)
                        {
                            // Fast path: no resize needed (e.g. item at 100% scale). Hand the
                            // frame straight through instead of allocating a full-size surface
                            // and running a same-size cubic resample every frame — on large
                            // plugin images (2650x720 spectrum) that resample alone kept the
                            // display thread ~98% busy and starved WPF mouse input, which made
                            // profile windows undraggable.
                            if (snapshot.Width == targetWidth && snapshot.Height == targetHeight)
                            {
                                access(snapshot);
                                return;
                            }

                            var resizeInfo = new SKImageInfo(targetWidth, targetHeight);
                            using var surface = SKSurface.Create(resizeInfo);
                            if (surface != null)
                            {
                                surface.Canvas.DrawImage(snapshot, new SKRect(0, 0, targetWidth, targetHeight),
                                    new SKSamplingOptions(SKCubicResampler.Mitchell));
                                using var image = surface.Snapshot();
                                access(image);
                            }
                        }
                    }

                    return;
                }

                if (Type == ImageType.FFMPEG)
                {
                    var source = _videoSource;
                    if (source != null)
                    {
                        // Always report the size we draw at: it decides the pre-decoded frame size.
                        source.RequestFrame(targetWidth, targetHeight);

                        bool wantFlyleaf = WantFlyleaf();
                        if (wantFlyleaf != _useFlyleaf)
                        {
                            SetFlyleafEngine(wantFlyleaf, wantFlyleaf ? $"pre-decoded frames {source.CacheState}" : "pre-decoded frames ready");
                        }

                        if (!_useFlyleaf)
                        {
                            AccessCachedVideoFrame(source, targetWidth, targetHeight, access);
                            return;
                        }
                    }

                    var player = _backgroundVideoPlayer;
                    if (player != null)
                    {
                        AccessFlyleafFrame(player, targetWidth, targetHeight, access);
                    }

                    return;
                }

                var SKBitmapCache = grContext != null ? GetD2DBitmapFrameCache(cacheHint) : GetSKBitmapFrameCache(cacheHint);

                var frame = GetCurrentFrameCount();

                var bitmapFrame = SKBitmapCache[frame];

                if (cache && (bitmapFrame.Width != targetWidth || bitmapFrame.Height != targetHeight))
                {
                    bitmapFrame.Invalidate();
                }

                if (bitmapFrame.Image != null && grContext != null && !bitmapFrame.Image.IsValid(grContext))
                {
                    bitmapFrame.Invalidate();
                }

                var shouldDispose = false;

                if (bitmapFrame.Image == null)
                {
                    using var bitmap = GetSKBitmapFromSK(frame);
                    //using var resizedBitmap = bitmap?.Resize(new SKImageInfo(targetWidth, targetHeight), SKSamplingOptions.Default);
                    using var resizedBitmap = bitmap?.Resize(new SKImageInfo(targetWidth, targetHeight), new SKSamplingOptions(SKCubicResampler.Mitchell));

                    if (grContext != null && cache && resizedBitmap != null)
                    {
                        using var image = SKImage.FromBitmap(resizedBitmap);
                        bitmapFrame.Image = image.ToTextureImage(grContext);

                        // Evict other GPU texture frames for animated images to prevent VRAM accumulation
                        if (Frames > 1 && bitmapFrame.Image != null)
                        {
                            for (int i = 0; i < SKBitmapCache.Length; i++)
                            {
                                if (i != frame)
                                {
                                    SKBitmapCache[i].Invalidate();
                                }
                            }
                        }
                    }
                    else
                    {
                        bitmapFrame.Image = SKImage.FromBitmap(resizedBitmap);
                    }

                    if (!cache)
                    {
                        shouldDispose = true;
                    }
                }

                if (bitmapFrame.Image != null)
                {
                    access(bitmapFrame.Image);

                    if (shouldDispose)
                    {
                        bitmapFrame.Invalidate();
                    }
                }
            }
            finally
            {
                Monitor.Exit(Lock);
            }
        }

        public void DisposeSKAssets()
        {
            lock (Lock)
            {
                foreach (var key in SKImageMemoryCache.Keys)
                {
                    Log.Debug("Clearing SKImageMemoryCache[{Key}]", key);
                }
                SKImageMemoryCache.Clear();
            }
        }

        public void DisposeGLAssets()
        {
            lock (Lock)
            {
                foreach (var key in SKGLImageMemoryCache.Keys)
                {
                    Log.Debug("Clearing SKGLImageMemoryCache[{Key}]", key);
                }
                SKGLImageMemoryCache.Clear();
            }
        }

        public void Dispose()
        {
            if (IsDisposed)
                return;

            lock (Lock)
            {
                if (!IsDisposed)
                {
                    SKImageMemoryCache.Dispose();
                    SKGLImageMemoryCache.Dispose();

                    SKSvg?.Dispose();

                    _backgroundVideoPlayer?.Stop();
                    _backgroundVideoPlayer?.Dispose();
                    _backgroundVideoPlayer = null;

                    _videoSource?.Dispose();
                    ClearVideoFrameCache();

                    _codec?.Dispose();
                    _stream?.Dispose();
                    _compositeBitmap?.Dispose();

                    Stopwatch.Stop();

                    foreach (var item in imageDisplayItems.Values)
                    {
                        item.Profile.PropertyChanged -= Profile_PropertyChanged;
                        item.PropertyChanged -= ImageDisplayItem_PropertyChanged;
                    }

                    imageDisplayItems.Clear();

                    IsDisposed = true;
                    Log.Debug("LockedImage {ImagePath} disposed.", ImagePath);
                }
            }

            GC.SuppressFinalize(this);
        }

        public class SKImageFrameSlot : IDisposable
        {
            private volatile SKImage? _bitmap;
            private int _disposed = 0;

            public SKImage? Image
            {
                get => _bitmap;
                set
                {
                    if (Interlocked.CompareExchange(ref _disposed, 0, 0) == 1)
                        return; // Already disposed

                    var oldBitmap = Interlocked.Exchange(ref _bitmap, value);
                    DisposeImage(oldBitmap);
                }
            }

            public int Width => _bitmap?.Width ?? 0;
            public int Height => _bitmap?.Height ?? 0;

            private static void DisposeImage(SKImage? image)
            {
                if (image == null) return;

                try
                {
                    if (image.IsTextureBacked)
                    {
                        if(DisplayWindowManager.Instance.Dispatcher is Dispatcher dispatcher)
                        {
                            if(dispatcher.CheckAccess())
                            {
                                image.Dispose();
                            }
                            else
                            {
                                // If not on the UI thread, use BeginInvoke to dispose
                                dispatcher.BeginInvoke(() => image.Dispose());
                            }
                        }
                    }
                    else
                    {
                        image.Dispose();
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "Error disposing SKImage");
                }
            }

            public void Invalidate()
            {
                Image = null; // Uses the setter logic
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 1)
                    return; // Already disposed

                var oldBitmap = Interlocked.Exchange(ref _bitmap, null);
                DisposeImage(oldBitmap);
                GC.SuppressFinalize(this);
            }
        }

    }
}
