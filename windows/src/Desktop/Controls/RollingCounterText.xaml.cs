using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits Counter: odometer-style per-digit (0..9) vertical rolling wheel with edge fade.
    /// </summary>
    public partial class RollingCounterText : UserControl
    {
        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(
                "Value",
                typeof(int),
                typeof(RollingCounterText),
                new PropertyMetadata(0, OnValueChanged));

        public static readonly DependencyProperty PrefixProperty =
            DependencyProperty.Register(
                "Prefix",
                typeof(string),
                typeof(RollingCounterText),
                new PropertyMetadata(string.Empty, OnAffixChanged));

        public static readonly DependencyProperty SuffixProperty =
            DependencyProperty.Register(
                "Suffix",
                typeof(string),
                typeof(RollingCounterText),
                new PropertyMetadata(string.Empty, OnAffixChanged));

        private sealed class DigitReel
        {
            public Canvas Viewport;
            public TranslateTransform Offset;
            public int CurrentDigit;
        }

        private readonly List<DigitReel> _reels = new List<DigitReel>();
        private double _digitHeight;
        private double _digitWidth;
        private bool _hasAnimatedOnce;

        public int Value
        {
            get { return (int)GetValue(ValueProperty); }
            set { SetValue(ValueProperty, value); }
        }

        public string Prefix
        {
            get { return (string)GetValue(PrefixProperty); }
            set { SetValue(PrefixProperty, value); }
        }

        public string Suffix
        {
            get { return (string)GetValue(SuffixProperty); }
            set { SetValue(SuffixProperty, value); }
        }

        public RollingCounterText()
        {
            InitializeComponent();
            UpdateAffixes();
            Loaded += delegate
            {
                SyncReels(Value, false);
                _hasAnimatedOnce = true;
            };
            SyncReels(Value, false);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == FontSizeProperty)
            {
                _reels.Clear();
                DigitsHost.Children.Clear();
                SyncReels(Value, false);
            }
        }

        private static void OnAffixChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            RollingCounterText control = d as RollingCounterText;
            if (control != null)
            {
                control.UpdateAffixes();
            }
        }

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            RollingCounterText control = d as RollingCounterText;
            if (control == null)
            {
                return;
            }
            int newVal = (int)e.NewValue;
            control.SyncReels(newVal, control.IsLoaded && control._hasAnimatedOnce);
        }

        private void UpdateAffixes()
        {
            PrefixLabel.Text = Prefix ?? string.Empty;
            SuffixLabel.Text = Suffix ?? string.Empty;
        }

        private void EnsureDimensions()
        {
            double fs = FontSize > 0 ? FontSize : 12.5;
            _digitHeight = Math.Ceiling(fs * 1.42);
            _digitWidth = Math.Ceiling(fs * 0.64);
        }

        private void SyncReels(int value, bool animate)
        {
            EnsureDimensions();
            int clamped = Math.Max(0, value);
            string text = clamped.ToString();

            while (_reels.Count < text.Length)
            {
                DigitReel reel = CreateDigitReel();
                _reels.Insert(0, reel);
                DigitsHost.Children.Insert(0, reel.Viewport);
            }
            while (_reels.Count > text.Length)
            {
                DigitReel removed = _reels[0];
                _reels.RemoveAt(0);
                DigitsHost.Children.Remove(removed.Viewport);
            }

            for (int i = 0; i < text.Length; i++)
            {
                int digit = text[i] - '0';
                if (digit < 0 || digit > 9) digit = 0;
                DigitReel reel = _reels[i];
                double targetY = -digit * _digitHeight;

                if (animate && reel.CurrentDigit != digit)
                {
                    DoubleAnimation anim = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(260));
                    anim.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
                    reel.Offset.BeginAnimation(TranslateTransform.YProperty, anim);
                }
                else
                {
                    reel.Offset.BeginAnimation(TranslateTransform.YProperty, null);
                    reel.Offset.Y = targetY;
                }
                reel.CurrentDigit = digit;
            }
        }

        private DigitReel CreateDigitReel()
        {
            TranslateTransform offset = new TranslateTransform(0.0, 0.0);
            StackPanel column = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Width = _digitWidth,
                Height = _digitHeight * 10.0,
                RenderTransform = offset
            };

            for (int d = 0; d <= 9; d++)
            {
                TextBlock cell = new TextBlock
                {
                    Text = d.ToString(),
                    Height = _digitHeight,
                    Width = _digitWidth,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(0.0, 1.0, 0.0, 0.0)
                };
                cell.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { Source = this });
                cell.SetBinding(TextBlock.FontSizeProperty, new Binding("FontSize") { Source = this });
                cell.SetBinding(TextBlock.FontWeightProperty, new Binding("FontWeight") { Source = this });
                column.Children.Add(cell);
            }

            // Canvas gives unconstrained vertical measure to the 10-digit reel while clipping cleanly to 1 digit height
            Canvas viewport = new Canvas
            {
                Height = _digitHeight,
                Width = _digitWidth,
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            Canvas.SetLeft(column, 0.0);
            Canvas.SetTop(column, 0.0);
            viewport.Children.Add(column);

            return new DigitReel
            {
                Viewport = viewport,
                Offset = offset,
                CurrentDigit = 0
            };
        }
    }
}
