using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// Faithful WPF port of React Bits PillNav (reactbits.dev/components/pill-nav) default mode:
    /// - itemStyle="pill", hoverEffect="fill", indicator="dot", bounce=0.3
    /// - Bottom-center rising circular fill with dynamic reach = ceil(2 * sqrt((w/2)^2 + h^2)) + 2
    /// - Dual stacked faces rolling vertically by --pn-roll (inner/2 + 0.7em) with cubic-bezier(0.22, 1, 0.36, 1)
    /// - 240 Hz sub-stepped spring active dot (k=360, zeta=1-0.5*bounce) with velocity horizontal stretch
    ///   scaleX(1 + clamp(|v|/700, 0, 2.2)) and data-dot-lit ink transition when hovering active tab.
    /// </summary>
    public partial class PillNavControl : UserControl
    {
        public static readonly DependencyProperty ItemsCsvProperty =
            DependencyProperty.Register(
                "ItemsCsv",
                typeof(string),
                typeof(PillNavControl),
                new PropertyMetadata("总览,配对与设备,设置", OnItemsCsvChanged));

        public static readonly DependencyProperty SelectedIndexProperty =
            DependencyProperty.Register(
                "SelectedIndex",
                typeof(int),
                typeof(PillNavControl),
                new FrameworkPropertyMetadata(
                    0,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                    OnSelectedIndexChanged));

        private sealed class SlotVisual
        {
            public int Index;
            public Border OuterBorder;
            public Grid ClipHost;
            public Ellipse FillCircle;
            public ScaleTransform FillScale;
            public TextBlock PrimaryFace;
            public TranslateTransform PrimaryTranslate;
            public TextBlock AltFace;
            public TranslateTransform AltTranslate;
            public ScaleTransform PressScale;
            public double RollDistance;
            public bool IsHovered;
        }

        private const double Bounce = 0.3;
        private const double DotStiffness = 360.0;
        private const double LabelFontSize = 12.5;
        private const double DotSize = 4.0;

        private static readonly KeySpline EaseOutSpline = new KeySpline(0.22, 1.0, 0.36, 1.0);
        private static readonly KeySpline LeaveCircleSpline = new KeySpline(0.4, 0.0, 0.2, 1.0);

        private readonly List<SlotVisual> _slots = new List<SlotVisual>();
        private SolidColorBrush _dotBrush;
        private int _hoverIndex = -1;

        // 240Hz spring state for active indicator dot
        private double _dotX;
        private double _dotVelocity;
        private bool _dotInitialized;
        private bool _isAnimatingDot;
        private long _lastRenderTicks;

        public string ItemsCsv
        {
            get { return (string)GetValue(ItemsCsvProperty); }
            set { SetValue(ItemsCsvProperty, value); }
        }

        public int SelectedIndex
        {
            get { return (int)GetValue(SelectedIndexProperty); }
            set { SetValue(SelectedIndexProperty, value); }
        }

        public PillNavControl()
        {
            InitializeComponent();
            InitializeDotBrush();
            RebuildSlots();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            TrackGrid.SizeChanged += TrackGrid_SizeChanged;
        }

        private void InitializeDotBrush()
        {
            Color dotColor = ThemeManager.GetColor("PillNavDotColor", Color.FromRgb(0x0F, 0x76, 0x6E));
            _dotBrush = new SolidColorBrush(dotColor);
            ActiveDot.Background = _dotBrush;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            ThemeManager.ThemeChanged += OnThemeChanged;
            UpdateSlotActiveStyles();
            UpdateDotLitColor(false);
            SnapOrAnimateDot(false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            StopDotAnimation();
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            UpdateDotLitColor(false);
        }

        private static void OnItemsCsvChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            PillNavControl ctrl = d as PillNavControl;
            if (ctrl != null)
            {
                ctrl.RebuildSlots();
            }
        }

        private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            PillNavControl ctrl = d as PillNavControl;
            if (ctrl != null)
            {
                ctrl.UpdateSlotActiveStyles();
                ctrl.UpdateDotLitColor(true);
                ctrl.SnapOrAnimateDot(ctrl.IsLoaded && ctrl._dotInitialized);
            }
        }

        private void RebuildSlots()
        {
            _slots.Clear();
            ItemsPanel.Children.Clear();
            _hoverIndex = -1;
            _dotInitialized = false;

            string raw = ItemsCsv ?? string.Empty;
            string[] parts = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string label = parts[i].Trim();
                if (label.Length == 0)
                {
                    continue;
                }
                int slotIndex = _slots.Count;
                SlotVisual slot = CreateSlot(slotIndex, label, i < parts.Length - 1);
                _slots.Add(slot);
                ItemsPanel.Children.Add(slot.OuterBorder);
            }

            UpdateSlotActiveStyles();
            UpdateDotLitColor(false);
        }

        private SlotVisual CreateSlot(int index, string label, bool hasRightGap)
        {
            ScaleTransform fillScale = new ScaleTransform(0.0, 0.0);
            Ellipse fillCircle = new Ellipse
            {
                Width = 80.0,
                Height = 80.0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = fillScale
            };
            fillCircle.SetResourceReference(Shape.FillProperty, "PillNavFillBrush");

            Canvas fillCanvas = new Canvas
            {
                IsHitTestVisible = false
            };
            fillCanvas.Children.Add(fillCircle);

            TranslateTransform primaryTranslate = new TranslateTransform(0.0, 0.0);
            TextBlock primaryFace = new TextBlock
            {
                Text = label,
                FontSize = LabelFontSize,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(15.0, 0.0, 15.0, 2.0),
                IsHitTestVisible = false,
                RenderTransform = primaryTranslate
            };
            primaryFace.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            double initialRoll = 14.0 + LabelFontSize * 0.7;
            TranslateTransform altTranslate = new TranslateTransform(0.0, initialRoll);
            TextBlock altFace = new TextBlock
            {
                Text = label,
                FontSize = LabelFontSize,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(15.0, 0.0, 15.0, 2.0),
                IsHitTestVisible = false,
                RenderTransform = altTranslate
            };
            altFace.SetResourceReference(TextBlock.ForegroundProperty, "PillNavFillInkBrush");

            Grid clipHost = new Grid
            {
                ClipToBounds = true,
                Background = Brushes.Transparent
            };
            clipHost.Children.Add(fillCanvas);
            clipHost.Children.Add(primaryFace);
            clipHost.Children.Add(altFace);

            ScaleTransform pressScale = new ScaleTransform(1.0, 1.0);
            Border outerBorder = new Border
            {
                Height = 28.0,
                CornerRadius = new CornerRadius(14.0),
                BorderThickness = new Thickness(1.0),
                Margin = hasRightGap ? new Thickness(0.0, 0.0, 3.0, 0.0) : new Thickness(0.0),
                Cursor = Cursors.Hand,
                SnapsToDevicePixels = true,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = pressScale,
                Child = clipHost
            };
            outerBorder.SetResourceReference(Border.BackgroundProperty, "PillNavTileBrush");
            outerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderHairlineBrush");

            SlotVisual slot = new SlotVisual
            {
                Index = index,
                OuterBorder = outerBorder,
                ClipHost = clipHost,
                FillCircle = fillCircle,
                FillScale = fillScale,
                PrimaryFace = primaryFace,
                PrimaryTranslate = primaryTranslate,
                AltFace = altFace,
                AltTranslate = altTranslate,
                PressScale = pressScale,
                RollDistance = initialRoll
            };

            clipHost.SizeChanged += delegate
            {
                UpdateSlotGeometry(slot);
            };
            outerBorder.MouseEnter += delegate
            {
                OnSlotEnter(slot);
            };
            outerBorder.MouseLeave += delegate
            {
                OnSlotLeave(slot);
            };
            outerBorder.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs args)
            {
                args.Handled = true;
                AnimateSlotPress(slot, 0.96, 90);
                SelectedIndex = slot.Index;
            };
            outerBorder.MouseLeftButtonUp += delegate
            {
                AnimateSlotPress(slot, 1.0, 170);
            };

            return slot;
        }

        private void UpdateSlotGeometry(SlotVisual slot)
        {
            double w = slot.ClipHost.ActualWidth;
            double h = slot.ClipHost.ActualHeight;
            if (w <= 0.5 || h <= 0.5)
            {
                return;
            }

            // Exact pill capsule clip so rising circle never bleeds past rounded corners
            double radius = h / 2.0;
            slot.ClipHost.Clip = new RectangleGeometry(new Rect(0.0, 0.0, w, h), radius, radius);

            // Official PillNav.jsx formula: reach = Math.ceil(2 * Math.sqrt((w / 2)^2 + h^2)) + 2
            double reach = Math.Ceiling(2.0 * Math.Sqrt((w / 2.0) * (w / 2.0) + h * h)) + 2.0;
            slot.FillCircle.Width = reach;
            slot.FillCircle.Height = reach;
            Canvas.SetLeft(slot.FillCircle, (w - reach) / 2.0);
            Canvas.SetTop(slot.FillCircle, h - reach / 2.0);

            // Official PillNav.css formula: --pn-roll = inner/2 + 0.7em
            slot.RollDistance = (h / 2.0) + (LabelFontSize * 0.7);
            if (!slot.IsHovered)
            {
                slot.AltTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                slot.AltTranslate.Y = slot.RollDistance;
            }

            if (slot.Index == SelectedIndex)
            {
                SnapOrAnimateDot(false);
            }
        }

        private void TrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            SnapOrAnimateDot(false);
        }

        private void TrackGrid_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_hoverIndex != -1)
            {
                int prev = _hoverIndex;
                _hoverIndex = -1;
                if (prev >= 0 && prev < _slots.Count)
                {
                    AnimateSlotHover(_slots[prev], false);
                }
                UpdateDotLitColor(true);
            }
        }

        private void OnSlotEnter(SlotVisual slot)
        {
            if (_hoverIndex >= 0 && _hoverIndex < _slots.Count && _hoverIndex != slot.Index)
            {
                AnimateSlotHover(_slots[_hoverIndex], false);
            }
            _hoverIndex = slot.Index;
            AnimateSlotHover(slot, true);
            UpdateDotLitColor(true);
        }

        private void OnSlotLeave(SlotVisual slot)
        {
            AnimateSlotHover(slot, false);
            AnimateSlotPress(slot, 1.0, 160);
            if (_hoverIndex == slot.Index)
            {
                _hoverIndex = -1;
                UpdateDotLitColor(true);
            }
        }

        private void AnimateSlotHover(SlotVisual slot, bool hovered)
        {
            slot.IsHovered = hovered;
            double roll = slot.RollDistance > 1.0 ? slot.RollDistance : (14.0 + LabelFontSize * 0.7);

            // Official PillNav.css timings & cubic-beziers:
            // Fill enter: 0.55s cubic-bezier(0.22, 1, 0.36, 1); leave: 0.36s cubic-bezier(0.4, 0, 0.2, 1)
            int fillMs = hovered ? 550 : 360;
            KeySpline fillSpline = hovered ? EaseOutSpline : LeaveCircleSpline;
            double targetScale = hovered ? 1.0 : 0.0;
            AnimateDoubleWithSpline(slot.FillScale, ScaleTransform.ScaleXProperty, targetScale, fillMs, fillSpline);
            AnimateDoubleWithSpline(slot.FillScale, ScaleTransform.ScaleYProperty, targetScale, fillMs, fillSpline);

            // Face roll enter: 0.50s cubic-bezier(0.22, 1, 0.36, 1); leave: 0.36s cubic-bezier(0.22, 1, 0.36, 1)
            int faceMs = hovered ? 500 : 360;
            AnimateDoubleWithSpline(slot.PrimaryTranslate, TranslateTransform.YProperty, hovered ? -roll : 0.0, faceMs, EaseOutSpline);
            AnimateDoubleWithSpline(slot.AltTranslate, TranslateTransform.YProperty, hovered ? 0.0 : roll, faceMs, EaseOutSpline);
        }

        private static void AnimateSlotPress(SlotVisual slot, double targetScale, int durationMs)
        {
            DoubleAnimation anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? durationMs : 0))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            slot.PressScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            slot.PressScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }

        private static void AnimateDoubleWithSpline(
            Animatable target,
            DependencyProperty property,
            double toValue,
            int durationMs,
            KeySpline spline)
        {
            DoubleAnimationUsingKeyFrames anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new SplineDoubleKeyFrame(toValue, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? durationMs : 0)), spline));
            target.BeginAnimation(property, anim);
        }

        private void UpdateSlotActiveStyles()
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                SlotVisual slot = _slots[i];
                bool isActive = i == SelectedIndex;
                slot.PrimaryFace.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium;
                slot.PrimaryFace.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    isActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
                slot.OuterBorder.SetResourceReference(
                    Border.BorderBrushProperty,
                    isActive ? "AccentBorderBrush" : "BorderHairlineBrush");
            }
        }

        private void UpdateDotLitColor(bool animate)
        {
            animate &= SystemParameters.ClientAreaAnimation;
            if (_dotBrush == null)
            {
                return;
            }
            bool lit = _hoverIndex >= 0 && _hoverIndex == SelectedIndex;
            Color targetColor = lit
                ? ThemeManager.GetColor("PillNavFillInkColor", Colors.White)
                : ThemeManager.GetColor("PillNavDotColor", Color.FromRgb(0x0F, 0x76, 0x6E));

            if (animate && IsLoaded)
            {
                ColorAnimation anim = new ColorAnimation(targetColor, TimeSpan.FromMilliseconds(300))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                };
                _dotBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
            }
            else
            {
                _dotBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                _dotBrush.Color = targetColor;
            }
        }

        private bool TryGetSlotCenterX(int index, out double centerX)
        {
            centerX = 0.0;
            if (index < 0 || index >= _slots.Count)
            {
                return false;
            }
            Border slotBorder = _slots[index].OuterBorder;
            if (slotBorder == null || slotBorder.ActualWidth <= 0.5 || TrackGrid.ActualWidth <= 0.5)
            {
                return false;
            }
            Point topLeft = slotBorder.TranslatePoint(new Point(0.0, 0.0), TrackGrid);
            centerX = topLeft.X + (slotBorder.ActualWidth / 2.0);
            return true;
        }

        private void SnapOrAnimateDot(bool animate)
        {
            animate &= SystemParameters.ClientAreaAnimation;
            double targetCenter;
            if (!TryGetSlotCenterX(SelectedIndex, out targetCenter))
            {
                return;
            }

            // Place 4px dot right under the label near bottom of pill track
            double trackHeight = TrackGrid.ActualHeight > 0.5 ? TrackGrid.ActualHeight : 28.0;
            double dotTop = Math.Max(0.0, trackHeight - DotSize - 2.0);
            Canvas.SetTop(ActiveDot, dotTop);
            ActiveDot.Opacity = 1.0;

            if (!animate || !_dotInitialized)
            {
                StopDotAnimation();
                _dotX = targetCenter;
                _dotVelocity = 0.0;
                _dotInitialized = true;
                DotScale.ScaleX = 1.0;
                Canvas.SetLeft(ActiveDot, _dotX - (DotSize / 2.0));
                return;
            }

            StartDotAnimation();
        }

        private void StartDotAnimation()
        {
            if (_isAnimatingDot)
            {
                return;
            }
            _isAnimatingDot = true;
            _lastRenderTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnCompositionRendering;
        }

        private void StopDotAnimation()
        {
            if (!_isAnimatingDot)
            {
                return;
            }
            _isAnimatingDot = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }

        private void OnCompositionRendering(object sender, EventArgs e)
        {
            double targetCenter;
            if (!TryGetSlotCenterX(SelectedIndex, out targetCenter))
            {
                StopDotAnimation();
                return;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            double dt = (nowTicks - _lastRenderTicks) / (double)Stopwatch.Frequency;
            _lastRenderTicks = nowTicks;
            if (dt <= 0.0)
            {
                dt = 1.0 / 60.0;
            }
            else if (dt > 0.05)
            {
                dt = 0.05;
            }

            // Official PillNav.jsx 240Hz sub-stepped spring physics:
            // k = 360, zeta = 1 - 0.5 * bounce, scaleX = 1 + clamp(|v| / 700, 0, 2.2)
            double zeta = 1.0 - (0.5 * Bounce);
            double damping = 2.0 * zeta * Math.Sqrt(DotStiffness);
            int steps = Math.Max(1, (int)Math.Ceiling(dt / (1.0 / 240.0)));
            double h = dt / steps;
            for (int i = 0; i < steps; i++)
            {
                double accel = (-DotStiffness * (_dotX - targetCenter)) - (damping * _dotVelocity);
                _dotVelocity += accel * h;
                _dotX += _dotVelocity * h;
            }

            bool busy = Math.Abs(_dotX - targetCenter) > 0.05 || Math.Abs(_dotVelocity) > 0.5;
            if (!busy)
            {
                _dotX = targetCenter;
                _dotVelocity = 0.0;
                DotScale.ScaleX = 1.0;
                Canvas.SetLeft(ActiveDot, _dotX - (DotSize / 2.0));
                StopDotAnimation();
                return;
            }

            double pull = Math.Min(2.2, Math.Max(0.0, Math.Abs(_dotVelocity) / 700.0));
            DotScale.ScaleX = 1.0 + pull;
            Canvas.SetLeft(ActiveDot, _dotX - (DotSize / 2.0));
        }
    }
}
