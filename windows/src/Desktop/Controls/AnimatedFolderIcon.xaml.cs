using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits Folder: interactive layered folder icon where 3 paper sheets fan out (-15deg / +15deg / +4deg)
    /// and the front flap tilts open with spring perspective skew when IsOpen is true.
    /// </summary>
    public partial class AnimatedFolderIcon : UserControl
    {
        public static readonly DependencyProperty IsOpenProperty =
            DependencyProperty.Register(
                "IsOpen",
                typeof(bool),
                typeof(AnimatedFolderIcon),
                new PropertyMetadata(false, OnIsOpenChanged));

        public bool IsOpen
        {
            get { return (bool)GetValue(IsOpenProperty); }
            set { SetValue(IsOpenProperty, value); }
        }

        public AnimatedFolderIcon()
        {
            InitializeComponent();
        }

        private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            AnimatedFolderIcon folder = d as AnimatedFolderIcon;
            if (folder != null)
            {
                folder.AnimateFolderState((bool)e.NewValue);
            }
        }

        private void AnimateFolderState(bool open)
        {
            TimeSpan dur = TimeSpan.FromMilliseconds(320);
            IEasingFunction ease = open
                ? (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 }
                : new CubicEase { EasingMode = EasingMode.EaseOut };

            // Front flap tilt & compress
            AnimateProp(FrontScale, ScaleTransform.ScaleYProperty, open ? 0.74 : 1.0, dur, ease);
            AnimateProp(FrontSkew, SkewTransform.AngleXProperty, open ? -12.0 : 0.0, dur, ease);

            // Paper 1 (left fan -15 deg)
            AnimateProp(Paper1Translate, TranslateTransform.XProperty, open ? -15.0 : 0.0, dur, ease);
            AnimateProp(Paper1Translate, TranslateTransform.YProperty, open ? -12.0 : 0.0, dur, ease);
            AnimateProp(Paper1Rotate, RotateTransform.AngleProperty, open ? -15.0 : 0.0, dur, ease);
            AnimateProp(Paper1Scale, ScaleTransform.ScaleXProperty, open ? 1.0 : 0.92, dur, ease);
            AnimateProp(Paper1Scale, ScaleTransform.ScaleYProperty, open ? 1.0 : 0.92, dur, ease);

            // Paper 2 (right fan +15 deg)
            AnimateProp(Paper2Translate, TranslateTransform.XProperty, open ? 15.0 : 0.0, dur, ease);
            AnimateProp(Paper2Translate, TranslateTransform.YProperty, open ? -12.0 : 0.0, dur, ease);
            AnimateProp(Paper2Rotate, RotateTransform.AngleProperty, open ? 15.0 : 0.0, dur, ease);
            AnimateProp(Paper2Scale, ScaleTransform.ScaleXProperty, open ? 1.0 : 0.95, dur, ease);
            AnimateProp(Paper2Scale, ScaleTransform.ScaleYProperty, open ? 1.0 : 0.95, dur, ease);

            // Paper 3 (center lift +4 deg)
            AnimateProp(Paper3Translate, TranslateTransform.YProperty, open ? -19.0 : 0.0, dur, ease);
            AnimateProp(Paper3Rotate, RotateTransform.AngleProperty, open ? 4.0 : 0.0, dur, ease);
            AnimateProp(Paper3Scale, ScaleTransform.ScaleXProperty, open ? 1.05 : 1.0, dur, ease);
            AnimateProp(Paper3Scale, ScaleTransform.ScaleYProperty, open ? 1.05 : 1.0, dur, ease);
        }

        private static void AnimateProp(Animatable target, DependencyProperty prop, double to, TimeSpan dur, IEasingFunction ease)
        {
            DoubleAnimation anim = new DoubleAnimation(to, dur) { EasingFunction = ease };
            target.BeginAnimation(prop, anim);
        }
    }
}
