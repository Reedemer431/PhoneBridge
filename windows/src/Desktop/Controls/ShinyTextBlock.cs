using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits ShinyText: 120deg metallic highlight sweep across a 200%-width linear gradient.
    /// Automatically pauses when hidden to tray or minimized to keep idle CPU at 0%.
    /// </summary>
    public sealed class ShinyTextBlock : TextBlock
    {
        private readonly TranslateTransform _sheenOffset;
        private readonly DispatcherTimer _cycleTimer;
        private readonly DoubleAnimation _sweepAnimation;
        private Window _ownerWindow;

        public ShinyTextBlock()
        {
            _sheenOffset = new TranslateTransform(-1.0, 0.0);
            _cycleTimer = new DispatcherTimer();
            _cycleTimer.Interval = TimeSpan.FromSeconds(3.4);
            _cycleTimer.Tick += delegate { TriggerSweep(); };

            _sweepAnimation = new DoubleAnimation(-1.0, 1.0, TimeSpan.FromMilliseconds(1150));
            _sweepAnimation.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnVisibilityOrStateChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            ThemeManager.ThemeChanged += OnThemeChanged;

            _ownerWindow = Window.GetWindow(this);
            if (_ownerWindow != null)
            {
                _ownerWindow.IsVisibleChanged -= OnVisibilityOrStateChanged;
                _ownerWindow.IsVisibleChanged += OnVisibilityOrStateChanged;
                _ownerWindow.StateChanged -= OnWindowStateChanged;
                _ownerWindow.StateChanged += OnWindowStateChanged;
            }

            RebuildBrush();
            UpdateAnimationLifecycle();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            if (_ownerWindow != null)
            {
                _ownerWindow.IsVisibleChanged -= OnVisibilityOrStateChanged;
                _ownerWindow.StateChanged -= OnWindowStateChanged;
                _ownerWindow = null;
            }
            StopAnimation();
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            RebuildBrush();
        }

        private void OnVisibilityOrStateChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            UpdateAnimationLifecycle();
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            UpdateAnimationLifecycle();
        }

        private void RebuildBrush()
        {
            Color baseColor = ThemeManager.GetColor("ShinyBaseColor", Color.FromRgb(0x16, 0x19, 0x1F));
            Color highlightColor = ThemeManager.GetColor("ShinyHighlightColor", Color.FromRgb(0x0F, 0x76, 0x6E));

            // 120-degree diagonal metallic gradient (cos/sin projection in relative box)
            LinearGradientBrush brush = new LinearGradientBrush();
            brush.StartPoint = new Point(0.0, 0.0);
            brush.EndPoint = new Point(1.0, 0.58);
            brush.MappingMode = BrushMappingMode.RelativeToBoundingBox;
            brush.RelativeTransform = _sheenOffset;

            brush.GradientStops.Add(new GradientStop(baseColor, 0.0));
            brush.GradientStops.Add(new GradientStop(baseColor, 0.38));
            brush.GradientStops.Add(new GradientStop(highlightColor, 0.50));
            brush.GradientStops.Add(new GradientStop(baseColor, 0.62));
            brush.GradientStops.Add(new GradientStop(baseColor, 1.0));

            Foreground = brush;
        }

        private void UpdateAnimationLifecycle()
        {
            bool windowActive = _ownerWindow == null
                || (_ownerWindow.IsVisible && _ownerWindow.WindowState != WindowState.Minimized);

            if (IsLoaded && IsVisible && windowActive)
            {
                if (!_cycleTimer.IsEnabled)
                {
                    _cycleTimer.Start();
                    TriggerSweep();
                }
            }
            else
            {
                StopAnimation();
            }
        }

        private void TriggerSweep()
        {
            if (!IsLoaded || !IsVisible)
            {
                return;
            }
            _sheenOffset.BeginAnimation(TranslateTransform.XProperty, _sweepAnimation);
        }

        private void StopAnimation()
        {
            _cycleTimer.Stop();
            _sheenOffset.BeginAnimation(TranslateTransform.XProperty, null);
            _sheenOffset.X = -1.0;
        }
    }
}
