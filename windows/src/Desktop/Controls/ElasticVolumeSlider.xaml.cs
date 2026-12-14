using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits ElasticSlider: hover track thickening + sigmoid overflow resistance & rubber-band
    /// stretch/thinning at 0% / 100% bounds with spring snap-back on release.
    /// </summary>
    public partial class ElasticVolumeSlider : UserControl
    {
        private const double MaxOverflowDip = 48.0;

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(
                "Value",
                typeof(int),
                typeof(ElasticVolumeSlider),
                new FrameworkPropertyMetadata(50, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));

        public static readonly DependencyProperty MinimumProperty =
            DependencyProperty.Register(
                "Minimum",
                typeof(int),
                typeof(ElasticVolumeSlider),
                new PropertyMetadata(0, OnValueChanged));

        public static readonly DependencyProperty MaximumProperty =
            DependencyProperty.Register(
                "Maximum",
                typeof(int),
                typeof(ElasticVolumeSlider),
                new PropertyMetadata(100, OnValueChanged));

        private bool _isDragging;

        public int Value
        {
            get { return (int)GetValue(ValueProperty); }
            set { SetValue(ValueProperty, value); }
        }

        public int Minimum
        {
            get { return (int)GetValue(MinimumProperty); }
            set { SetValue(MinimumProperty, value); }
        }

        public int Maximum
        {
            get { return (int)GetValue(MaximumProperty); }
            set { SetValue(MaximumProperty, value); }
        }

        public ElasticVolumeSlider()
        {
            InitializeComponent();
            IsEnabledChanged += delegate { UpdateVisualFromValue(); };
            Loaded += delegate { UpdateVisualFromValue(); };
        }

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ElasticVolumeSlider slider = d as ElasticVolumeSlider;
            if (slider != null)
            {
                slider.UpdateVisualFromValue();
            }
        }

        private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateVisualFromValue();
        }

        private void Root_MouseEnter(object sender, MouseEventArgs e)
        {
            if (!IsEnabled) return;
            AnimateTrackThickness(8.0);
        }

        private void Root_MouseLeave(object sender, MouseEventArgs e)
        {
            if (!_isDragging)
            {
                AnimateTrackThickness(5.0);
            }
        }

        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsEnabled) return;
            Focus();
            _isDragging = true;
            CaptureMouse();
            AnimateTrackThickness(8.5);
            ApplyPointerX(e.GetPosition(this).X);
            e.Handled = true;
        }

        private void Root_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging || !IsEnabled) return;
            ApplyPointerX(e.GetPosition(this).X);
        }

        private void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging) return;
            EndDrag();
            e.Handled = true;
        }

        private void Root_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isDragging)
            {
                EndDrag();
            }
        }

        private void Root_KeyDown(object sender, KeyEventArgs e)
        {
            int next;
            switch (e.Key)
            {
                case Key.Left:
                case Key.Down: next = Value - 1; break;
                case Key.Right:
                case Key.Up: next = Value + 1; break;
                case Key.PageDown: next = Value - 10; break;
                case Key.PageUp: next = Value + 10; break;
                case Key.Home: next = Minimum; break;
                case Key.End: next = Maximum; break;
                default: return;
            }
            SetVolumeFromInput(next);
            e.Handled = true;
        }

        private void SetVolumeFromInput(int value)
        {
            int next = Math.Max(Minimum, Math.Min(Maximum, value));
            if (next != Value) SetCurrentValue(ValueProperty, next);
        }

        private void EndDrag()
        {
            _isDragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            if (!IsMouseOver)
            {
                AnimateTrackThickness(5.0);
            }

            // Spring snap-back from rubber-band stretch
            ElasticEase spring = new ElasticEase
            {
                EasingMode = EasingMode.EaseOut,
                Oscillations = 1,
                Springiness = 5.0
            };
            TimeSpan dur = TimeSpan.FromMilliseconds(380);
            ElasticScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = spring });
            ElasticScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = spring });
            ElasticShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, dur) { EasingFunction = spring });
        }

        private void ApplyPointerX(double x)
        {
            double w = ActualWidth;
            if (w <= 1.0) return;

            double rawOverflow = 0.0;
            if (x < 0.0)
            {
                rawOverflow = x; // negative
            }
            else if (x > w)
            {
                rawOverflow = x - w; // positive
            }

            double damped = SigmoidDecay(Math.Abs(rawOverflow), MaxOverflowDip);
            double ratio = Math.Max(0.0, Math.Min(1.0, x / w));
            int min = Minimum;
            int max = Math.Max(min + 1, Maximum);
            int nextValue = (int)Math.Round(min + ratio * (max - min));
            SetVolumeFromInput(nextValue);

            // React Bits ElasticSlider stretch + inverse volume-conserving squish
            if (damped > 0.5)
            {
                double norm = damped / MaxOverflowDip;
                double scaleX = 1.0 + norm * 0.065;
                double scaleY = 1.0 - norm * 0.16;
                double shift = rawOverflow < 0.0 ? -norm * 5.0 : norm * 5.0;

                ElasticScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                ElasticScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                ElasticShift.BeginAnimation(TranslateTransform.XProperty, null);

                ElasticScale.ScaleX = scaleX;
                ElasticScale.ScaleY = scaleY;
                ElasticShift.X = shift;
            }
            else
            {
                ElasticScale.ScaleX = 1.0;
                ElasticScale.ScaleY = 1.0;
                ElasticShift.X = 0.0;
            }
        }

        /// <summary>
        /// React Bits sigmoid overflow decay: max * (2 / (1 + e^(-val / max)) - 1).
        /// </summary>
        private static double SigmoidDecay(double value, double max)
        {
            if (max <= 0.0) return 0.0;
            double entry = value / max;
            return max * (2.0 / (1.0 + Math.Exp(-entry)) - 1.0);
        }

        private void AnimateTrackThickness(double targetHeight)
        {
            DoubleAnimation anim = new DoubleAnimation(targetHeight, TimeSpan.FromMilliseconds(150));
            anim.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            TrackHost.BeginAnimation(HeightProperty, anim);
        }

        private void UpdateVisualFromValue()
        {
            double w = ActualWidth;
            if (w <= 1.0) return;

            int min = Minimum;
            int max = Math.Max(min + 1, Maximum);
            double clamped = Math.Max(min, Math.Min(max, Value));
            double fraction = (clamped - min) / (double)(max - min);

            double thumbHalf = Thumb.Width * 0.5;
            double usable = Math.Max(0.0, w - Thumb.Width);
            double thumbLeft = fraction * usable;

            TrackFill.Width = Math.Max(0.0, thumbLeft + thumbHalf);
            ThumbOffset.X = thumbLeft;

            Opacity = IsEnabled ? 1.0 : 0.42;
        }
    }
}
