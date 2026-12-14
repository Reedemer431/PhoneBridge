using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PhoneBridge.Desktop.Controls
{
    // A second representation of the volume slider. It never samples the audio stream.
    public sealed class VolumeWave : FrameworkElement
    {
        private static readonly byte[] Peaks = {
            4,7,12,18,13,7,10,7,5,9,14,22,10,16,24,32,23,10,17,18,25,20,14,6,
            8,12,19,28,16,13,21,29,19,11,14,9,6,5,8,13,6,5,9,10,7,4
        };

        public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
            "Level", typeof(double), typeof(VolumeWave), new PropertyMetadata(0d, OnLevelChanged));
        public static readonly DependencyProperty MutedProperty = DependencyProperty.Register(
            "Muted", typeof(bool), typeof(VolumeWave), new PropertyMetadata(false, OnLevelChanged));
        private static readonly DependencyProperty DisplayProperty = DependencyProperty.Register(
            "Display", typeof(double), typeof(VolumeWave), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

        public double Level { get { return (double)GetValue(LevelProperty); } set { SetValue(LevelProperty, value); } }
        public bool Muted { get { return (bool)GetValue(MutedProperty); } set { SetValue(MutedProperty, value); } }

        private static void OnLevelChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
        {
            var wave = (VolumeWave)sender;
            double value = wave.Muted ? 0 : Math.Min(100, Math.Max(wave.Level, 0));
            double from = (double)wave.GetValue(DisplayProperty);
            wave.BeginAnimation(DisplayProperty, null);
            wave.SetValue(DisplayProperty, value);
            if (wave.IsVisible && SystemParameters.ClientAreaAnimation)
                wave.BeginAnimation(DisplayProperty, new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(170)) {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
                });
        }

        protected override void OnRender(DrawingContext dc)
        {
            var active = (Brush)FindResource("AccentMicroBrush");
            var idle = (Brush)FindResource("BorderStrongBrush");
            double step = RenderSize.Width / Peaks.Length;
            double width = Math.Min(step * .56, 5);
            double cutoff = (double)GetValue(DisplayProperty) * Peaks.Length / 100;
            for (int i = 0; i < Peaks.Length; i++)
            {
                double height = Peaks[i] * RenderSize.Height / 32;
                dc.DrawRoundedRectangle(i + .5 < cutoff ? active : idle, null, new Rect(
                    (i + .5) * step - width / 2, (RenderSize.Height - height) / 2, width, height), width / 2, width / 2);
            }
        }
    }
}
