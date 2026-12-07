using InfoPanel.Capture;
using InfoPanel.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static InfoPanel.Models.ScreenCaptureDisplayItem;

namespace InfoPanel.Views.Components
{
    /// <summary>
    /// Interaction logic for ScreenCaptureProperties.xaml
    /// </summary>
    public partial class ScreenCaptureProperties : UserControl
    {
        public static readonly DependencyProperty ItemProperty =
            DependencyProperty.Register("ScreenCaptureDisplayItem", typeof(ScreenCaptureDisplayItem), typeof(ScreenCaptureProperties));

        public ScreenCaptureDisplayItem ScreenCaptureDisplayItem
        {
            get { return (ScreenCaptureDisplayItem)GetValue(ItemProperty); }
            set { SetValue(ItemProperty, value); }
        }

        /// <summary>One entry of the monitor drop-down. An empty device name means "primary monitor".</summary>
        public sealed record MonitorOption(string DeviceName, string Label);

        public ScreenCaptureProperties()
        {
            InitializeComponent();
            ComboBoxFit.ItemsSource = Enum.GetValues(typeof(FitMode)).Cast<FitMode>();
            RefreshMonitors();
        }

        private void RefreshMonitors()
        {
            var options = new List<MonitorOption> { new(string.Empty, "Primary monitor") };
            options.AddRange(ScreenCapture.GetMonitors().Select(m => new MonitorOption(m.DeviceName, m.Label)));

            // Keep a configured monitor selectable even if it is currently disconnected.
            var current = ScreenCaptureDisplayItem?.MonitorDeviceName;
            if (!string.IsNullOrEmpty(current) && !options.Any(o => string.Equals(o.DeviceName, current, StringComparison.OrdinalIgnoreCase)))
            {
                options.Add(new MonitorOption(current, $"{current.TrimStart('\\', '.')}  (not connected)"));
            }

            ComboBoxMonitor.ItemsSource = options;
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshMonitors();
        }

        private void ButtonRefreshMonitors_Click(object sender, RoutedEventArgs e)
        {
            RefreshMonitors();
        }

        private void ButtonFillProfile_Click(object sender, RoutedEventArgs e)
        {
            if (ScreenCaptureDisplayItem is { } item && SharedModel.Instance.SelectedProfile is Profile profile)
            {
                item.X = 0;
                item.Y = 0;
                item.Width = profile.Width;
                item.Height = profile.Height;
            }
        }
    }
}
