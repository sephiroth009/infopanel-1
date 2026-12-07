using CommunityToolkit.Mvvm.ComponentModel;
using InfoPanel.Capture;
using Serilog;
using SkiaSharp;
using System;

namespace InfoPanel.Models
{
    /// <summary>
    /// Shows a live capture of a monitor (or part of it). Combined with a virtual display driver
    /// whose resolution matches the panel, this turns a USB panel into a real secondary monitor.
    /// </summary>
    public partial class ScreenCaptureDisplayItem : DisplayItem
    {
        public enum FitMode
        {
            /// <summary>Fill the item exactly, ignoring aspect ratio.</summary>
            Stretch,
            /// <summary>Whole capture visible, letterboxed.</summary>
            Fit,
            /// <summary>Fill the item, cropping the overflow.</summary>
            Fill,
        }

        static ScreenCaptureDisplayItem()
        {
            ScreenCapture.LogInfo = message => Log.ForContext<ScreenCaptureSession>().Information("{Message}", message);
            ScreenCapture.LogWarning = message => Log.ForContext<ScreenCaptureSession>().Warning("{Message}", message);
        }

        /// <summary>DXGI device name such as \\.\DISPLAY2; empty = primary monitor.</summary>
        [ObservableProperty]
        private string _monitorDeviceName = string.Empty;

        [ObservableProperty]
        private int _width = 320;

        [ObservableProperty]
        private int _height = 960;

        [ObservableProperty]
        private FitMode _fit = FitMode.Stretch;

        [ObservableProperty]
        private bool _showCursor = true;

        /// <summary>Upper limit for capture frame rate; the panel's own rate also applies.</summary>
        [ObservableProperty]
        private int _maxFps = 30;

        /// <summary>Optional region of the monitor to show (in monitor pixels). 0 width/height = whole monitor.</summary>
        [ObservableProperty]
        private int _cropX;

        [ObservableProperty]
        private int _cropY;

        [ObservableProperty]
        private int _cropWidth;

        [ObservableProperty]
        private int _cropHeight;

        public ScreenCaptureDisplayItem()
        {
        }

        public ScreenCaptureDisplayItem(string name, Profile profile) : base(name, profile)
        {
        }

        public override object Clone()
        {
            var clone = (DisplayItem)MemberwiseClone();
            clone.Guid = Guid.NewGuid();
            return clone;
        }

        public override SKRect EvaluateBounds()
        {
            return new SKRect(X, Y, X + Width, Y + Height);
        }

        public override string EvaluateColor()
        {
            return "#000000";
        }

        public override SKSize EvaluateSize()
        {
            return new SKSize(Width, Height);
        }

        public override string EvaluateText()
        {
            return Name;
        }

        public override (string, string) EvaluateTextAndColor()
        {
            return (EvaluateText(), EvaluateColor());
        }
    }
}
