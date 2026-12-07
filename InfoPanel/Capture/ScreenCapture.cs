using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InfoPanel.Capture
{
    /// <summary>A monitor that can be captured.</summary>
    public sealed class MonitorInfo
    {
        public required string DeviceName { get; init; }
        public int Left { get; init; }
        public int Top { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public bool IsPrimary => Left == 0 && Top == 0;

        /// <summary>Shown in the editor, e.g. "DISPLAY2  320×960  at (1920, 0)".</summary>
        public string Label => $"{DeviceName.TrimStart('\\', '.')}  {Width}×{Height}  at ({Left}, {Top}){(IsPrimary ? "  primary" : "")}";

        public override string ToString() => Label;
    }

    /// <summary>
    /// Shares one desktop-duplication session per monitor between every consumer (USB panels,
    /// desktop overlay, editor preview).
    /// </summary>
    public static class ScreenCapture
    {
        public static Action<string>? LogInfo;
        public static Action<string>? LogWarning;

        private static readonly object Lock = new();
        private static readonly Dictionary<string, ScreenCaptureSession> Sessions = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Monitors attached to the desktop, in DXGI order.</summary>
        public static List<MonitorInfo> GetMonitors()
        {
            var result = new List<MonitorInfo>();
            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                {
                    using (adapter)
                    {
                        for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                        {
                            using (output)
                            {
                                var desc = output.Description;
                                if (!desc.AttachedToDesktop)
                                    continue;

                                var r = desc.DesktopCoordinates;
                                result.Add(new MonitorInfo
                                {
                                    DeviceName = desc.DeviceName,
                                    Left = r.Left,
                                    Top = r.Top,
                                    Width = r.Right - r.Left,
                                    Height = r.Bottom - r.Top,
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                LogWarning?.Invoke($"Could not enumerate monitors: {e.Message}");
            }

            return result;
        }

        /// <summary>
        /// Returns the shared session for a monitor (by device name such as \\.\DISPLAY2).
        /// An empty name means the primary monitor.
        /// </summary>
        public static ScreenCaptureSession GetSession(string? deviceName)
        {
            var key = string.IsNullOrWhiteSpace(deviceName) ? "" : deviceName;
            lock (Lock)
            {
                if (!Sessions.TryGetValue(key, out var session))
                {
                    session = new ScreenCaptureSession(key);
                    Sessions[key] = session;
                }
                return session;
            }
        }
    }

    /// <summary>
    /// Captures one monitor with DXGI Desktop Duplication on a background thread.
    ///
    /// Demand-driven: the thread runs only while someone called <see cref="RequestFrame"/> in the
    /// last few seconds. When the desktop does not change, DXGI reports no new frame and nothing is
    /// copied, so a static desktop costs almost nothing. The latest frame is kept as an SKImage that
    /// consumers draw under a lock (see <see cref="UseLatestFrame"/>).
    /// </summary>
    public sealed class ScreenCaptureSession
    {
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);
        private const int MaxFps = 60;

        private readonly string _deviceName;
        private readonly object _frameLock = new();
        private readonly object _threadLock = new();

        private SKImage? _image;
        private int _rotationClockwise;
        private SKPointI _pointer;
        private bool _pointerVisible;
        private long _sequence;

        private Thread? _thread;
        private long _lastDemand;
        private int _requestedFps = 30;

        internal ScreenCaptureSession(string deviceName)
        {
            _deviceName = deviceName;
        }

        /// <summary>Changes whenever a new desktop image or pointer position arrives.</summary>
        public long Sequence => Interlocked.Read(ref _sequence);

        /// <summary>
        /// Tells the session that a consumer wants frames now, at up to <paramref name="fps"/>.
        /// Starts the capture thread if it is not running. Cheap; call on every render tick.
        /// </summary>
        public void RequestFrame(int fps = 30)
        {
            Interlocked.Exchange(ref _lastDemand, Stopwatch.GetTimestamp());
            int clamped = Math.Clamp(fps, 1, MaxFps);
            if (clamped > Volatile.Read(ref _requestedFps))
                Volatile.Write(ref _requestedFps, clamped);

            if (_thread == null)
            {
                lock (_threadLock)
                {
                    if (_thread == null)
                    {
                        _thread = new Thread(CaptureLoop)
                        {
                            IsBackground = true,
                            Name = $"Screen capture {_deviceName}",
                            Priority = ThreadPriority.BelowNormal,
                        };
                        _thread.Start();
                    }
                }
            }
        }

        /// <summary>
        /// Runs <paramref name="draw"/> with the latest desktop image (in the monitor's native
        /// orientation), the clockwise rotation needed to show it upright, and the pointer position
        /// in image pixels (null when the pointer is not on this monitor). Returns false if no
        /// image has been captured yet.
        /// </summary>
        public bool UseLatestFrame(Action<SKImage, int, SKPointI?> draw)
        {
            lock (_frameLock)
            {
                if (_image == null)
                    return false;

                draw(_image, _rotationClockwise, _pointerVisible ? _pointer : null);
                return true;
            }
        }

        private bool IsWanted =>
            (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastDemand)) / (double)Stopwatch.Frequency < IdleTimeout.TotalSeconds;

        private void CaptureLoop()
        {
            ScreenCapture.LogInfo?.Invoke($"Screen capture {DisplayName}: started");
            try
            {
                while (IsWanted)
                {
                    try
                    {
                        CaptureWithDuplication();
                    }
                    catch (Exception e)
                    {
                        ScreenCapture.LogWarning?.Invoke($"Screen capture {DisplayName}: {e.Message}");
                    }

                    // Duplication lost (mode change, UAC prompt, lock screen...) or monitor missing: retry.
                    if (IsWanted)
                        Thread.Sleep(1000);
                }
            }
            finally
            {
                lock (_threadLock)
                {
                    _thread = null;
                }
                ScreenCapture.LogInfo?.Invoke($"Screen capture {DisplayName}: stopped (idle)");

                // A request may have arrived between the last check and clearing _thread.
                if (IsWanted)
                    RequestFrame(Volatile.Read(ref _requestedFps));
            }
        }

        private string DisplayName => string.IsNullOrEmpty(_deviceName) ? "primary monitor" : _deviceName;

        /// <summary>Runs one duplication session until it is lost or no longer wanted.</summary>
        private void CaptureWithDuplication()
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

            IDXGIAdapter1? adapter = null;
            IDXGIOutput? output = null;
            try
            {
                if (!FindOutput(factory, out adapter, out output))
                {
                    ScreenCapture.LogWarning?.Invoke($"Screen capture: monitor {DisplayName} not found");
                    return;
                }

                var outputDesc = output!.Description;
                var result = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 },
                    out ID3D11Device? device, out ID3D11DeviceContext? context);
                if (result.Failure || device == null || context == null)
                    throw new InvalidOperationException($"D3D11CreateDevice failed ({result.Code:X8})");

                using (device)
                using (context)
                using (var output1 = output.QueryInterface<IDXGIOutput1>())
                using (var duplication = output1.DuplicateOutput(device))
                {
                    var dupDesc = duplication.Description;
                    int width = (int)dupDesc.ModeDescription.Width;
                    int height = (int)dupDesc.ModeDescription.Height;
                    int rotation = dupDesc.Rotation switch
                    {
                        ModeRotation.Rotate90 => 270,
                        ModeRotation.Rotate180 => 180,
                        ModeRotation.Rotate270 => 90,
                        _ => 0,
                    };

                    using var staging = device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)width,
                        Height = (uint)height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        BindFlags = BindFlags.None,
                    });

                    ScreenCapture.LogInfo?.Invoke($"Screen capture {outputDesc.DeviceName}: duplicating {width}x{height}, rotation {dupDesc.Rotation}");
                    var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    var stopwatch = Stopwatch.StartNew();

                    while (IsWanted)
                    {
                        int fps = Volatile.Read(ref _requestedFps);
                        long frameStart = stopwatch.ElapsedMilliseconds;

                        var acquire = duplication.AcquireNextFrame(100, out var frameInfo, out var resource);
                        if (acquire.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                            continue; // nothing changed

                        if (acquire.Failure)
                        {
                            ScreenCapture.LogInfo?.Invoke($"Screen capture {DisplayName}: duplication lost ({acquire.Code:X8}), restarting");
                            return;
                        }

                        try
                        {
                            bool changed = false;

                            if (frameInfo.LastMouseUpdateTime != 0)
                            {
                                lock (_frameLock)
                                {
                                    _pointerVisible = frameInfo.PointerPosition.Visible;
                                    _pointer = new SKPointI(frameInfo.PointerPosition.Position.X, frameInfo.PointerPosition.Position.Y);
                                }
                                changed = true;
                            }

                            if (frameInfo.LastPresentTime != 0 && resource != null)
                            {
                                using var texture = resource.QueryInterface<ID3D11Texture2D>();
                                context.CopyResource(staging, texture);

                                var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                                SKImage? image;
                                try
                                {
                                    image = SKImage.FromPixelCopy(info, mapped.DataPointer, (int)mapped.RowPitch);
                                }
                                finally
                                {
                                    context.Unmap(staging, 0);
                                }

                                if (image != null)
                                {
                                    lock (_frameLock)
                                    {
                                        _image?.Dispose();
                                        _image = image;
                                        _rotationClockwise = rotation;
                                    }
                                    changed = true;
                                }
                            }

                            if (changed)
                                Interlocked.Increment(ref _sequence);
                        }
                        finally
                        {
                            resource?.Dispose();
                            duplication.ReleaseFrame();
                        }

                        // Pace to the requested rate.
                        int frameMs = 1000 / Math.Max(1, fps);
                        long spent = stopwatch.ElapsedMilliseconds - frameStart;
                        if (spent < frameMs)
                            Thread.Sleep((int)(frameMs - spent));
                    }
                }
            }
            finally
            {
                output?.Dispose();
                adapter?.Dispose();
            }
        }

        private bool FindOutput(IDXGIFactory1 factory, out IDXGIAdapter1? foundAdapter, out IDXGIOutput? foundOutput)
        {
            foundAdapter = null;
            foundOutput = null;

            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    var desc = output.Description;
                    bool match = desc.AttachedToDesktop && (string.IsNullOrEmpty(_deviceName)
                        ? desc.DesktopCoordinates.Left == 0 && desc.DesktopCoordinates.Top == 0
                        : string.Equals(desc.DeviceName, _deviceName, StringComparison.OrdinalIgnoreCase));

                    if (match)
                    {
                        foundAdapter = adapter;
                        foundOutput = output;
                        return true;
                    }

                    output.Dispose();
                }

                adapter.Dispose();
            }

            return false;
        }
    }
}
