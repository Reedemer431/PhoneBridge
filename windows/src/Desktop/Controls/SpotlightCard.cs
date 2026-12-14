using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits Spotlight Card: crisp 1px card tracking mouse coordinates with radial spotlight glow
    /// and smooth opacity transition (250ms) on hover enter/leave.
    /// </summary>
    public sealed class SpotlightCard : ContentControl
    {
        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.Register(
                "CornerRadius",
                typeof(CornerRadius),
                typeof(SpotlightCard),
                new PropertyMetadata(new CornerRadius(12.0)));

        public static readonly DependencyProperty CardBackgroundProperty =
            DependencyProperty.Register(
                "CardBackground",
                typeof(Brush),
                typeof(SpotlightCard),
                new PropertyMetadata(null));

        public static readonly DependencyProperty CardBorderBrushProperty =
            DependencyProperty.Register(
                "CardBorderBrush",
                typeof(Brush),
                typeof(SpotlightCard),
                new PropertyMetadata(null));

        private Border _glowLayer;
        private RadialGradientBrush _glowBrush;

        public CornerRadius CornerRadius
        {
            get { return (CornerRadius)GetValue(CornerRadiusProperty); }
            set { SetValue(CornerRadiusProperty, value); }
        }

        public Brush CardBackground
        {
            get { return (Brush)GetValue(CardBackgroundProperty); }
            set { SetValue(CardBackgroundProperty, value); }
        }

        public Brush CardBorderBrush
        {
            get { return (Brush)GetValue(CardBorderBrushProperty); }
            set { SetValue(CardBorderBrushProperty, value); }
        }

        public SpotlightCard()
        {
            Padding = new Thickness(16.0);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            MouseEnter += OnMouseEnterCard;
            MouseMove += OnMouseMoveCard;
            MouseLeave += OnMouseLeaveCard;
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _glowLayer = GetTemplateChild("PART_SpotlightLayer") as Border;
            EnsureGlowBrush();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            ThemeManager.ThemeChanged += OnThemeChanged;
            EnsureGlowBrush();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            _glowBrush = null;
            EnsureGlowBrush();
        }

        private void EnsureGlowBrush()
        {
            if (_glowLayer == null)
            {
                return;
            }
            if (_glowBrush == null)
            {
                Color glowColor = ThemeManager.GetColor("SpotlightGlowColor", Color.FromArgb(0x18, 0x0F, 0x76, 0x6E));
                Color transparent = Color.FromArgb(0, glowColor.R, glowColor.G, glowColor.B);
                _glowBrush = new RadialGradientBrush
                {
                    MappingMode = BrushMappingMode.Absolute,
                    GradientOrigin = new Point(0.0, 0.0),
                    Center = new Point(0.0, 0.0),
                    RadiusX = 220.0,
                    RadiusY = 220.0
                };
                _glowBrush.GradientStops.Add(new GradientStop(glowColor, 0.0));
                _glowBrush.GradientStops.Add(new GradientStop(transparent, 0.72));
                _glowLayer.Background = _glowBrush;
            }
        }

        private void OnMouseEnterCard(object sender, MouseEventArgs e)
        {
            if (_glowLayer == null) return;
            EnsureGlowBrush();
            UpdatePosition(e.GetPosition(this));
            DoubleAnimation fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240));
            fadeIn.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            _glowLayer.BeginAnimation(OpacityProperty, fadeIn);
        }

        private void OnMouseMoveCard(object sender, MouseEventArgs e)
        {
            if (_glowLayer == null) return;
            EnsureGlowBrush();
            UpdatePosition(e.GetPosition(this));
        }

        private void OnMouseLeaveCard(object sender, MouseEventArgs e)
        {
            if (_glowLayer == null) return;
            DoubleAnimation fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(260));
            fadeOut.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            _glowLayer.BeginAnimation(OpacityProperty, fadeOut);
        }

        private void UpdatePosition(Point pos)
        {
            if (_glowBrush != null)
            {
                _glowBrush.Center = pos;
                _glowBrush.GradientOrigin = pos;
            }
        }
    }
}
