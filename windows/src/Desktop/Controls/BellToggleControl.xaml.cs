using System;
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
    /// React Bits BellToggle: pill toggle with rotational bell ring keyframes, delayed clapper swing,
    /// radiating sound wave arcs, diagonal mute slash, and crossfading labels.
    /// </summary>
    public partial class BellToggleControl : UserControl
    {
        public static readonly DependencyProperty IsDoNotDisturbProperty =
            DependencyProperty.Register(
                "IsDoNotDisturb",
                typeof(bool),
                typeof(BellToggleControl),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStateChanged));

        public static readonly DependencyProperty CommandProperty =
            DependencyProperty.Register(
                "Command",
                typeof(ICommand),
                typeof(BellToggleControl),
                new PropertyMetadata(null));

        private bool _templateReady;

        public bool IsDoNotDisturb
        {
            get { return (bool)GetValue(IsDoNotDisturbProperty); }
            set { SetValue(IsDoNotDisturbProperty, value); }
        }

        public ICommand Command
        {
            get { return (ICommand)GetValue(CommandProperty); }
            set { SetValue(CommandProperty, value); }
        }

        public BellToggleControl()
        {
            InitializeComponent();
            Loaded += delegate
            {
                _templateReady = true;
                ThemeManager.ThemeChanged -= OnThemeChanged;
                ThemeManager.ThemeChanged += OnThemeChanged;
                ApplyVisualState(false);
            };
            Unloaded += delegate
            {
                ThemeManager.ThemeChanged -= OnThemeChanged;
            };
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            ApplyVisualState(false);
        }

        private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            BellToggleControl ctrl = d as BellToggleControl;
            if (ctrl != null && ctrl._templateReady)
            {
                ctrl.ApplyVisualState(true);
            }
        }

        private void PillButton_Click(object sender, RoutedEventArgs e)
        {
            ICommand cmd = Command;
            if (cmd != null && cmd.CanExecute(null))
            {
                cmd.Execute(null);
            }
            else
            {
                IsDoNotDisturb = !IsDoNotDisturb;
            }
        }

        private void ApplyVisualState(bool animate)
        {
            PillButton.ApplyTemplate();
            ControlTemplate tpl = PillButton.Template;
            if (tpl == null) return;

            Border root = tpl.FindName("RootBorder", PillButton) as Border;
            Path waveLeft = tpl.FindName("WaveLeft", PillButton) as Path;
            Path waveRight = tpl.FindName("WaveRight", PillButton) as Path;
            ScaleTransform waveLeftScale = tpl.FindName("WaveLeftScale", PillButton) as ScaleTransform;
            ScaleTransform waveRightScale = tpl.FindName("WaveRightScale", PillButton) as ScaleTransform;
            Path bellPath = tpl.FindName("BellPath", PillButton) as Path;
            Path clapperPath = tpl.FindName("ClapperPath", PillButton) as Path;
            RotateTransform bellRotate = tpl.FindName("BellRotate", PillButton) as RotateTransform;
            RotateTransform clapperRotate = tpl.FindName("ClapperRotate", PillButton) as RotateTransform;
            Path slashPath = tpl.FindName("SlashPath", PillButton) as Path;
            TextBlock remindLabel = tpl.FindName("RemindLabel", PillButton) as TextBlock;
            TextBlock dndLabel = tpl.FindName("DndLabel", PillButton) as TextBlock;

            bool dnd = IsDoNotDisturb;

            if (root != null)
            {
                root.Background = dnd
                    ? ThemeManager.GetBrush("WarningBgBrush", Brushes.Transparent)
                    : ThemeManager.GetBrush("BgWellBrush", Brushes.Transparent);
                root.BorderBrush = dnd
                    ? ThemeManager.GetBrush("WarningBorderBrush", Brushes.Gray)
                    : ThemeManager.GetBrush("BorderHairlineBrush", Brushes.Gray);
            }

            Brush iconBrush = dnd
                ? ThemeManager.GetBrush("WarningFgBrush", Brushes.Orange)
                : ThemeManager.GetBrush("TextPrimaryBrush", Brushes.White);

            if (bellPath != null) bellPath.Stroke = iconBrush;
            if (clapperPath != null) clapperPath.Stroke = iconBrush;
            if (slashPath != null) slashPath.Visibility = dnd ? Visibility.Visible : Visibility.Collapsed;

            if (remindLabel != null && dndLabel != null)
            {
                if (animate)
                {
                    TimeSpan fadeDur = TimeSpan.FromMilliseconds(180);
                    remindLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(dnd ? 0.0 : 1.0, fadeDur));
                    dndLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(dnd ? 1.0 : 0.0, fadeDur));
                }
                else
                {
                    remindLabel.Opacity = dnd ? 0.0 : 1.0;
                    dndLabel.Opacity = dnd ? 1.0 : 0.0;
                }
            }

            if (waveLeft != null && waveRight != null)
            {
                if (!animate)
                {
                    waveLeft.Opacity = dnd ? 0.0 : 0.55;
                    waveRight.Opacity = dnd ? 0.0 : 0.55;
                }
                else if (dnd)
                {
                    waveLeft.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
                    waveRight.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
                }
            }

            if (animate && bellRotate != null)
            {
                // Official React Bits bellRotate keyframes: 0 -> 15 -> -12 -> 8 -> -4 -> 0
                DoubleAnimationUsingKeyFrames bellKeyframes = new DoubleAnimationUsingKeyFrames();
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(16.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105))));
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(-13.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(8.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(335))));
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(-4.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(440))));
                bellKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560))));
                bellRotate.BeginAnimation(RotateTransform.AngleProperty, bellKeyframes);

                if (clapperRotate != null)
                {
                    DoubleAnimationUsingKeyFrames clapperKeyframes = new DoubleAnimationUsingKeyFrames();
                    clapperKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(40))));
                    clapperKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(18.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
                    clapperKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(-14.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(270))));
                    clapperKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(7.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(390))));
                    clapperKeyframes.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(580))));
                    clapperRotate.BeginAnimation(RotateTransform.AngleProperty, clapperKeyframes);
                }

                if (!dnd && waveLeft != null && waveRight != null && waveLeftScale != null && waveRightScale != null)
                {
                    DoubleAnimationUsingKeyFrames waveOpacity = new DoubleAnimationUsingKeyFrames();
                    waveOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
                    waveOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
                    waveOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560))));

                    DoubleAnimationUsingKeyFrames waveScale = new DoubleAnimationUsingKeyFrames();
                    waveScale.KeyFrames.Add(new LinearDoubleKeyFrame(0.82, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
                    waveScale.KeyFrames.Add(new LinearDoubleKeyFrame(1.24, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340))));
                    waveScale.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560))));

                    waveLeft.BeginAnimation(OpacityProperty, waveOpacity);
                    waveRight.BeginAnimation(OpacityProperty, waveOpacity);
                    waveLeftScale.BeginAnimation(ScaleTransform.ScaleXProperty, waveScale);
                    waveLeftScale.BeginAnimation(ScaleTransform.ScaleYProperty, waveScale);
                    waveRightScale.BeginAnimation(ScaleTransform.ScaleXProperty, waveScale);
                    waveRightScale.BeginAnimation(ScaleTransform.ScaleYProperty, waveScale);
                }
            }
        }
    }
}
