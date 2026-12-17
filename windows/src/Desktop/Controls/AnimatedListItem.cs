using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits Animated List item entry: scale(0.92 -> 1.0) + y(12 -> 0) + opacity(0 -> 1).
    /// </summary>
    public static class AnimatedListItem
    {
        public static readonly DependencyProperty AnimateEntryProperty =
            DependencyProperty.RegisterAttached(
                "AnimateEntry",
                typeof(bool),
                typeof(AnimatedListItem),
                new PropertyMetadata(false, OnAnimateEntryChanged));

        private static readonly DependencyProperty AnimatedDataContextProperty =
            DependencyProperty.RegisterAttached(
                "AnimatedDataContext",
                typeof(object),
                typeof(AnimatedListItem),
                new PropertyMetadata(null));

        public static bool GetAnimateEntry(DependencyObject obj)
        {
            return (bool)obj.GetValue(AnimateEntryProperty);
        }

        public static void SetAnimateEntry(DependencyObject obj, bool value)
        {
            obj.SetValue(AnimateEntryProperty, value);
        }

        private static void OnAnimateEntryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement element = d as FrameworkElement;
            if (element == null)
            {
                return;
            }

            if ((bool)e.NewValue)
            {
                element.Loaded += OnElementLoaded;
            }
            else
            {
                element.Loaded -= OnElementLoaded;
                element.ClearValue(AnimatedDataContextProperty);
            }
        }

        private static void OnElementLoaded(object sender, RoutedEventArgs e)
        {
            FrameworkElement element = sender as FrameworkElement;
            if (element == null)
            {
                return;
            }

            object dataContext = element.DataContext;
            if (dataContext != null)
            {
                object lastAnimated = element.GetValue(AnimatedDataContextProperty);
                if (ReferenceEquals(lastAnimated, dataContext))
                {
                    return;
                }
                element.SetValue(AnimatedDataContextProperty, dataContext);
            }

            if (!SystemParameters.ClientAreaAnimation) return;
            ScaleTransform scale = new ScaleTransform(0.97, 0.97);
            TranslateTransform translate = new TranslateTransform(0.0, 12.0);
            TransformGroup group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(translate);

            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = group;
            element.Opacity = 0.0;

            CubicEase ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            TimeSpan duration = TimeSpan.FromMilliseconds(260);

            DoubleAnimation scaleAnim = new DoubleAnimation(0.93, 1.0, duration) { EasingFunction = ease };
            DoubleAnimation slideAnim = new DoubleAnimation(12.0, 0.0, duration) { EasingFunction = ease };
            DoubleAnimation fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            element.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        }
    }
}
