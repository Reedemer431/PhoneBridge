using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits CodeSlots: mechanical digit slots with slotPop spring settle, active slot elevation,
    /// bottom focus indicator, and hidden overlay input supporting full typing & Ctrl+V paste.
    /// Supports both 4 + 4 pairing layout and compact 6-slot SwipeToast OTP layout.
    /// </summary>
    public partial class CodeSlotsControl : UserControl
    {
        public static readonly DependencyProperty CodeProperty =
            DependencyProperty.Register(
                "Code",
                typeof(string),
                typeof(CodeSlotsControl),
                new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnLayoutOrCodeChanged));

        public static readonly DependencyProperty SlotCountProperty =
            DependencyProperty.Register(
                "SlotCount",
                typeof(int),
                typeof(CodeSlotsControl),
                new PropertyMetadata(8, OnStructureChanged));

        public static readonly DependencyProperty GroupSizeProperty =
            DependencyProperty.Register(
                "GroupSize",
                typeof(int),
                typeof(CodeSlotsControl),
                new PropertyMetadata(4, OnStructureChanged));

        public static readonly DependencyProperty IsReadOnlyProperty =
            DependencyProperty.Register(
                "IsReadOnly",
                typeof(bool),
                typeof(CodeSlotsControl),
                new PropertyMetadata(false, OnStructureChanged));

        public static readonly DependencyProperty IsCompactProperty =
            DependencyProperty.Register(
                "IsCompact",
                typeof(bool),
                typeof(CodeSlotsControl),
                new PropertyMetadata(false, OnStructureChanged));

        private sealed class SlotVisual
        {
            public Border Box;
            public TextBlock Digit;
            public Rectangle CaretBar;
            public ScaleTransform Scale;
            public TranslateTransform Translate;
            public string LastChar;
        }

        private readonly List<SlotVisual> _slots = new List<SlotVisual>();
        private bool _syncingInput;

        public string Code
        {
            get { return (string)GetValue(CodeProperty); }
            set { SetValue(CodeProperty, value); }
        }

        public int SlotCount
        {
            get { return (int)GetValue(SlotCountProperty); }
            set { SetValue(SlotCountProperty, value); }
        }

        public int GroupSize
        {
            get { return (int)GetValue(GroupSizeProperty); }
            set { SetValue(GroupSizeProperty, value); }
        }

        public bool IsReadOnly
        {
            get { return (bool)GetValue(IsReadOnlyProperty); }
            set { SetValue(IsReadOnlyProperty, value); }
        }

        public bool IsCompact
        {
            get { return (bool)GetValue(IsCompactProperty); }
            set { SetValue(IsCompactProperty, value); }
        }

        public CodeSlotsControl()
        {
            InitializeComponent();
            DataObject.AddPastingHandler(HiddenInput, OnPaste);
            Loaded += delegate
            {
                RebuildSlots();
                SyncSlots(false);
            };
            RebuildSlots();
            SyncSlots(false);
        }

        private static void OnStructureChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            CodeSlotsControl ctrl = d as CodeSlotsControl;
            if (ctrl != null)
            {
                ctrl.RebuildSlots();
                ctrl.SyncSlots(false);
            }
        }

        private static void OnLayoutOrCodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            CodeSlotsControl ctrl = d as CodeSlotsControl;
            if (ctrl != null)
            {
                ctrl.SyncSlots(ctrl.IsLoaded);
            }
        }

        private void RebuildSlots()
        {
            SlotsHost.Children.Clear();
            _slots.Clear();

            int count = Math.Max(1, SlotCount);
            int group = GroupSize;

            double slotWidth = IsCompact ? 24.0 : 38.0;
            double slotHeight = IsCompact ? 30.0 : 48.0;
            double radius = IsCompact ? 6.0 : 9.0;
            double fontSize = IsCompact ? 13.5 : 19.0;
            double gap = IsCompact ? 4.0 : 6.0;

            HiddenInput.MaxLength = count;
            HiddenInput.Visibility = IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
            HiddenInput.IsTabStop = !IsReadOnly;
            HiddenInput.Focusable = !IsReadOnly;
            Cursor = IsReadOnly ? Cursors.Arrow : Cursors.IBeam;

            for (int i = 0; i < count; i++)
            {
                if (group > 0 && i > 0 && (i % group) == 0)
                {
                    TextBlock dash = new TextBlock
                    {
                        Text = "–",
                        FontSize = IsCompact ? 12.0 : 16.0,
                        FontWeight = FontWeights.Medium,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4.0, 0.0, 4.0 + gap, 0.0)
                    };
                    dash.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                    SlotsHost.Children.Add(dash);
                }

                ScaleTransform scale = new ScaleTransform(1.0, 1.0);
                TranslateTransform translate = new TranslateTransform(0.0, 0.0);
                TransformGroup transformGroup = new TransformGroup();
                transformGroup.Children.Add(scale);
                transformGroup.Children.Add(translate);

                TextBlock digitText = new TextBlock
                {
                    Text = string.Empty,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                    FontSize = fontSize,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                Rectangle caretBar = new Rectangle
                {
                    Width = IsCompact ? 10.0 : 14.0,
                    Height = 2.0,
                    RadiusX = 1.0,
                    RadiusY = 1.0,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0.0, 0.0, 0.0, IsCompact ? 4.0 : 6.0),
                    Visibility = Visibility.Collapsed
                };

                Grid inner = new Grid();
                inner.Children.Add(digitText);
                inner.Children.Add(caretBar);

                Border box = new Border
                {
                    Width = slotWidth,
                    Height = slotHeight,
                    CornerRadius = new CornerRadius(radius),
                    BorderThickness = new Thickness(1.4),
                    Margin = new Thickness(0.0, 0.0, (i == count - 1) ? 0.0 : gap, 0.0),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = transformGroup,
                    Child = inner
                };

                SlotsHost.Children.Add(box);
                _slots.Add(new SlotVisual
                {
                    Box = box,
                    Digit = digitText,
                    CaretBar = caretBar,
                    Scale = scale,
                    Translate = translate,
                    LastChar = string.Empty
                });
            }
        }

        private void SyncSlots(bool animate)
        {
            string digitsOnly = NormalizeDigits(Code);
            if (!_syncingInput && HiddenInput.Text != digitsOnly)
            {
                _syncingInput = true;
                HiddenInput.Text = digitsOnly;
                HiddenInput.CaretIndex = digitsOnly.Length;
                _syncingInput = false;
            }

            int activeIndex = -1;
            if (!IsReadOnly && HiddenInput.IsFocused)
            {
                activeIndex = Math.Min(digitsOnly.Length, _slots.Count - 1);
            }
            else if (IsReadOnly && !IsCompact && digitsOnly.Length > 0)
            {
                // Highlight the final slot subtly like CodeSlots active showcase in Pairing card
                activeIndex = Math.Min(digitsOnly.Length - 1, _slots.Count - 1);
            }

            for (int i = 0; i < _slots.Count; i++)
            {
                SlotVisual slot = _slots[i];
                string ch = i < digitsOnly.Length ? digitsOnly.Substring(i, 1) : string.Empty;
                bool isFilled = !string.IsNullOrEmpty(ch);
                bool isActive = (i == activeIndex);

                slot.Digit.Text = ch;
                slot.Box.SetResourceReference(Border.BackgroundProperty, !IsCompact && isFilled ? "BgSurfaceBrush" : "BgWellBrush");

                if (isActive)
                {
                    slot.Box.SetResourceReference(Border.BorderBrushProperty, "AccentMicroBrush");
                    slot.Box.BorderThickness = new Thickness(1.8);
                    slot.Digit.SetResourceReference(TextBlock.ForegroundProperty, IsReadOnly ? "AccentTextBrush" : "TextPrimaryBrush");
                }
                else if (isFilled)
                {
                    slot.Box.SetResourceReference(Border.BorderBrushProperty, IsCompact ? "BorderHairlineBrush" : "BorderStrongBrush");
                    slot.Box.BorderThickness = new Thickness(1.4);
                    slot.Digit.SetResourceReference(TextBlock.ForegroundProperty, IsCompact ? "TextPrimaryBrush" : "AccentTextBrush");
                }
                else
                {
                    slot.Box.SetResourceReference(Border.BorderBrushProperty, "BorderHairlineBrush");
                    slot.Box.BorderThickness = new Thickness(1.4);
                    slot.Digit.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                }

                slot.CaretBar.SetResourceReference(Shape.FillProperty, "AccentMicroBrush");
                slot.CaretBar.Visibility = (!IsReadOnly && HiddenInput.IsFocused && i == digitsOnly.Length)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                double targetY = (isActive && !IsCompact) ? -2.0 : 0.0;
                if (animate)
                {
                    DoubleAnimation liftAnim = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(180));
                    liftAnim.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, liftAnim);

                    if (isFilled && !string.Equals(slot.LastChar, ch, StringComparison.Ordinal))
                    {
                        // Official React Bits CodeSlots slotPop: scale 0.8 -> 1.09 -> 1.0
                        DoubleAnimationUsingKeyFrames pop = new DoubleAnimationUsingKeyFrames();
                        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Min(i, 7) * 28);
                        pop.BeginTime = delay;
                        pop.KeyFrames.Add(new EasingDoubleKeyFrame(0.82, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
                        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.09, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130))));
                        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240))));
                        slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                        slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                    }
                }
                else
                {
                    slot.Translate.Y = targetY;
                }

                slot.LastChar = ch;
            }
        }

        private void HiddenInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_syncingInput) return;
            string filtered = NormalizeDigits(HiddenInput.Text);
            _syncingInput = true;
            if (HiddenInput.Text != filtered)
            {
                HiddenInput.Text = filtered;
                HiddenInput.CaretIndex = filtered.Length;
            }
            Code = filtered;
            _syncingInput = false;
            SyncSlots(IsLoaded);
        }

        private void HiddenInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            foreach (char c in e.Text)
            {
                if (!char.IsDigit(c))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        private void OnPaste(object sender, DataObjectPastingEventArgs e)
        {
            if (IsReadOnly)
            {
                e.CancelCommand();
                return;
            }
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                string raw = e.DataObject.GetData(DataFormats.UnicodeText) as string;
                string clean = NormalizeDigits(raw);
                e.CancelCommand();
                Code = clean;
                SyncSlots(IsLoaded);
            }
        }

        private void HiddenInput_FocusChanged(object sender, RoutedEventArgs e)
        {
            SyncSlots(IsLoaded);
        }

        private string NormalizeDigits(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }
            int max = Math.Max(1, SlotCount);
            StringBuilder sb = new StringBuilder(max);
            foreach (char c in raw)
            {
                if (char.IsDigit(c))
                {
                    sb.Append(c);
                    if (sb.Length >= max)
                    {
                        break;
                    }
                }
            }
            return sb.ToString();
        }
    }
}
