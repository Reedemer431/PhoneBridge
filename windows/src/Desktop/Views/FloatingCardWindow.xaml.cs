using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.Views
{
    public partial class FloatingCardWindow : Window
    {
        private const double SwipeDismissDistanceDip = 40.0;
        private static readonly TimeSpan StatusDuration = TimeSpan.FromSeconds(3.2);

        private NotificationCardModel _card;
        private readonly INonActivatingCardHost _cardHost;
        private readonly Func<string, UiCommandResult> _copyOtpCallback;
        private readonly Action<string> _cardClosedCallback;
        private readonly Func<string, UiCommandResult> _openReceivedFileCallback;
        private readonly Func<string, UiCommandResult> _openReceivedFolderCallback;
        private readonly DispatcherTimer _autoDismissTimer;

        private TimeSpan _remainingDuration;
        private DateTime _timerStartedUtc;
        private Storyboard _fuseStoryboard;
        private bool _isHovered;
        private bool _isClosing;
        private bool _closeNotified;
        private bool _isDragging;
        private Point _dragStartScreenPoint;
        private double _currentDragDx;
        private int _edgeDirection = 1;
        private PopupSkin? _skin;

        public event EventHandler CardDismissed;
        internal event EventHandler Expanded;
        private bool _expanded;
        private readonly DispatcherTimer _hoverDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(340) };

        public FloatingCardWindow(
            NotificationCardModel card,
            INonActivatingCardHost cardHost,
            Func<string, UiCommandResult> copyOtpCallback,
            Action<string> cardClosedCallback,
            Func<string, UiCommandResult> openReceivedFileCallback = null,
            Func<string, UiCommandResult> openReceivedFolderCallback = null)
        {
            ThemeManager.EnsureInitialized();
            InitializeComponent();
            _card = card;
            _cardHost = cardHost;
            _copyOtpCallback = copyOtpCallback;
            _cardClosedCallback = cardClosedCallback;
            _openReceivedFileCallback = openReceivedFileCallback;
            _openReceivedFolderCallback = openReceivedFolderCallback;

            _remainingDuration = card.IsStatusFeedback ? StatusDuration : TimeSpan.FromSeconds(6.5);

            _hoverDelay.Tick += delegate {
                _hoverDelay.Stop();
                if (_isHovered && !_isClosing && !_isDragging && !_expanded) SetExpanded(true, true);
            };
            Closed += delegate { _hoverDelay.Stop(); };
            _autoDismissTimer = new DispatcherTimer();
            _autoDismissTimer.Interval = _remainingDuration;
            _autoDismissTimer.Tick += delegate
            {
                _autoDismissTimer.Stop();
                BeginFadeOutAndClose(false);
            };

            BindCardContent(card);
            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
        }

        public void ShowWithoutActivation()
        {
            Show();
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (_cardHost != null && hwnd != IntPtr.Zero)
            {
                _cardHost.ShowNoActivate(hwnd);
            }
            StartCountdownAndFuse(_remainingDuration);
        }

        internal bool TryCompleteSend(NotificationCardModel result)
        {
            if (_isClosing || !_card.IsSendPending || _card.MessageId != result.MessageId) return false;

            _card = result;
            BindCardContent(result);
            StartCountdownAndFuse(StatusDuration);
            return true;
        }

        public void DismissImmediately()
        {
            _autoDismissTimer.Stop();
            StopFuseStoryboard();
            NotifyCardClosedOnce();
            if (!_isClosing)
            {
                _isClosing = true;
                Close();
            }
        }

        private void NotifyCardClosedOnce()
        {
            if (_closeNotified)
            {
                return;
            }
            _closeNotified = true;
            if (_cardClosedCallback != null && _card != null && !string.IsNullOrEmpty(_card.MessageId))
            {
                _cardClosedCallback(_card.MessageId);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _autoDismissTimer.Stop();
            StopFuseStoryboard();

            // Synchronously revoke live card ID & release OTP data (§通知的所有权)
            NotifyCardClosedOnce();
            base.OnClosed(e);
            EventHandler handler = CardDismissed;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        internal void ApplyAppearance(PopupCorner corner, PopupSkin skin)
        {
            _edgeDirection = corner == PopupCorner.TopLeft || corner == PopupCorner.BottomLeft ? -1 : 1;
            if (_skin == skin) return;
            bool dark = skin == PopupSkin.Black;
            var palette = ThemeManager.LoadPalette(dark);
            if (_skin.HasValue) Resources.MergedDictionaries[0] = palette;
            else Resources.MergedDictionaries.Insert(0, palette);
            _skin = skin;
            CardShadow.Color = (Color)palette["ToastShadowColor"];
            CardShadow.Opacity = dark ? 0.42 : 0.18;
            CardRoot.BorderBrush = (Brush)palette["PanelStroke"];
            MessageGlyph.Text = _card.CanCopyOtp ? "\uE72E" : "\uE8BD";
            FileGlyph.Visibility = _card.CanOpenReceivedFile ? Visibility.Visible : Visibility.Collapsed;
            MessageGlyph.Visibility = _card.CanOpenReceivedFile ? Visibility.Collapsed : Visibility.Visible;
            MessageTile.CornerRadius = new CornerRadius(dark ? 21 : 14);
            if (_card.CanOpenReceivedFile)
            {
                MessageTile.Background = (Brush)palette["AccentSurfaceBrush"];
                FileGlyph.Stroke = (Brush)palette["AccentOnPrimaryBrush"];
            }
            SetExpanded(!dark || _isHovered, false);
            if (IsLoaded && !_isClosing) Reveal();
        }

        private static Duration Motion(int milliseconds)
        {
            return new Duration(TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? milliseconds : 0));
        }

        private void Disclosure_Click(object sender, RoutedEventArgs e) { SetExpanded(!_expanded, true); }

        internal void SetExpanded(bool expanded, bool animate)
        {
            _hoverDelay.Stop();
            bool opening = expanded && !_expanded;
            _expanded = expanded;
            bool compact = !expanded;
            Disclosure.Content = compact ? "\uE70D" : "\uE70E";
            Disclosure.ToolTip = compact ? "展开" : "收起";
            if (animate) CardRoot.Clip = null;
            if (opening && _skin == PopupSkin.Black) Expanded?.Invoke(this, EventArgs.Empty);
            CardRoot.CornerRadius = new CornerRadius(compact && _skin == PopupSkin.Black ? 42 : 24);
            bool hidePreview = compact && !string.IsNullOrEmpty(_card.Sender);
            AnimateHeight(PreviewText, Width - 104, hidePreview ? 0 : compact ? 20 : 48, animate);
            AnimateHeight(ActionArea, Width - 50, compact ? 0 : double.PositiveInfinity, animate);
            ActionArea.IsHitTestVisible = !compact;
        }

        private static void AnimateHeight(FrameworkElement part, double width, double limit, bool animate)
        {
            // WPF keeps the full ActualHeight when MaxHeight clips a child.
            // Start from the visible extent so re-entry can reverse a running transition.
            double previous = Math.Min(part.ActualHeight, part.MaxHeight);
            part.BeginAnimation(MaxHeightProperty, null);
            part.MaxHeight = limit;
            if (!animate || !SystemParameters.ClientAreaAnimation) return;
            part.Measure(new Size(width, double.PositiveInfinity));
            double target = part.DesiredSize.Height;
            if (Math.Abs(previous - target) < .1) return;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            part.BeginAnimation(MaxHeightProperty, new DoubleAnimation(previous, target, Motion(210))
                { FillBehavior = FillBehavior.Stop, EasingFunction = ease });
        }

        private void Reveal()
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            bool island = _skin == PopupSkin.Black;
            if (island && CardRoot.ActualWidth > 0 && CardRoot.ActualHeight > 0)
            {
                var full = new Rect(0, 0, CardRoot.ActualWidth, CardRoot.ActualHeight);
                var start = new Rect((full.Width - 96) / 2, (full.Height - 38) / 2, 96, 38);
                var mask = new RectangleGeometry(full, 22, 22);
                CardRoot.Clip = mask;
                var open = new RectAnimation(start, full, Motion(285)) { EasingFunction = ease };
                open.Completed += delegate { if (CardRoot.Clip == mask) CardRoot.Clip = null; };
                mask.BeginAnimation(RectangleGeometry.RectProperty, open);
            }
            else
            {
                CardRoot.Clip = null;
                SlideTransform.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, Motion(285)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
            }
            var appear = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            appear.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            appear.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(island ? 196 : 15))));
            appear.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(island ? 350 : 180)), ease));
            CardContent.BeginAnimation(OpacityProperty, appear);
            CardRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion(170)) { EasingFunction = ease });
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (_cardHost != null && hwnd != IntPtr.Zero)
            {
                _cardHost.AttachNonActivatingBehavior(hwnd);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Reveal();
        }

        private void BindCardContent(NotificationCardModel card)
        {
            AppNameText.Text = card.AppName;
            LinkLabelText.Text = string.IsNullOrEmpty(card.LinkLabel)
                ? string.Empty
                : string.Format(" · {0}", card.LinkLabel);
            TimeText.Text = card.ReceivedAt.ToLocalTime().ToString("HH:mm");
            SenderText.Text = card.Sender;
            PreviewText.Text = card.Preview;

            if (card.IsStatusFeedback && !card.IsSendPending)
            {
                string semanticBrushKey = card.FeedbackSucceeded ? "SuccessFgBrush" : "WarningFgBrush";
                string fuseKey = card.FeedbackSucceeded ? "FuseSuccessBrush" : "FuseWarningBrush";
                SemanticDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, semanticBrushKey);
                AppNameText.SetResourceReference(TextBlock.ForegroundProperty, semanticBrushKey);
                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, fuseKey);
                OtpActionPanel.Visibility = Visibility.Collapsed;
                FileActionPanel.Visibility = Visibility.Collapsed;
            }
            else if (card.CanCopyOtp)
            {
                SemanticDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentMicroBrush");
                AppNameText.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FusePrimaryBrush");

                string otp = card.OtpDisplayText ?? string.Empty;
                OtpCodeSlots.SlotCount = Math.Max(4, otp.Length);
                OtpCodeSlots.Code = otp;
                OtpActionPanel.Visibility = Visibility.Visible;
                FileActionPanel.Visibility = Visibility.Collapsed;
            }
            else if (card.CanOpenReceivedFile)
            {
                SemanticDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessFgBrush");
                AppNameText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessFgBrush");
                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FuseSuccessBrush");
                OtpActionPanel.Visibility = Visibility.Collapsed;
                FileActionPanel.Visibility = Visibility.Visible;
            }
            else if (card.IsOtpRedacted)
            {
                SemanticDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "WarningFgBrush");
                AppNameText.SetResourceReference(TextBlock.ForegroundProperty, "WarningFgBrush");
                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FuseWarningBrush");
                OtpActionPanel.Visibility = Visibility.Collapsed;
                FileActionPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                SemanticDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentMicroBrush");
                AppNameText.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FusePrimaryBrush");
                OtpActionPanel.Visibility = Visibility.Collapsed;
                FileActionPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void StartCountdownAndFuse(TimeSpan duration)
        {
            if (_isClosing) return;
            if (duration <= TimeSpan.Zero)
            {
                BeginFadeOutAndClose(false);
                return;
            }

            _remainingDuration = duration;
            _timerStartedUtc = DateTime.UtcNow;
            _autoDismissTimer.Stop();
            _autoDismissTimer.Interval = duration;
            if (!_isHovered && !_isDragging) _autoDismissTimer.Start();

            StopFuseStoryboard();
            if (!SystemParameters.ClientAreaAnimation) return;
            double startScale = _card.IsStatusFeedback ? 1.0 : Math.Max(0.0, Math.Min(1.0, FuseScale.ScaleX));
            DoubleAnimation fuseAnim = new DoubleAnimation(startScale, 0.0, duration);
            Storyboard.SetTarget(fuseAnim, FuseBar);
            Storyboard.SetTargetProperty(fuseAnim, new PropertyPath("RenderTransform.ScaleX"));

            _fuseStoryboard = new Storyboard();
            _fuseStoryboard.Children.Add(fuseAnim);
            _fuseStoryboard.Begin(this, true);

            if (_isHovered || _isDragging)
            {
                _fuseStoryboard.Pause(this);
            }
        }

        private void StopFuseStoryboard()
        {
            if (_fuseStoryboard != null)
            {
                try
                {
                    _fuseStoryboard.Stop(this);
                }
                catch
                {
                }
                _fuseStoryboard = null;
            }
        }

        private void Card_MouseEnter(object sender, MouseEventArgs e)
        {
            _isHovered = true;
            if (_isClosing) return;
            if (_skin == PopupSkin.Black && !_expanded) _hoverDelay.Start();
            else if (_skin != PopupSkin.Black && SystemParameters.ClientAreaAnimation)
                SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-2, Motion(160)));

            if (_autoDismissTimer.IsEnabled)
            {
                _autoDismissTimer.Stop();
                TimeSpan elapsed = DateTime.UtcNow - _timerStartedUtc;
                _remainingDuration = _remainingDuration > elapsed
                    ? (_remainingDuration - elapsed)
                    : TimeSpan.FromMilliseconds(250);
            }

            if (_fuseStoryboard != null)
            {
                try
                {
                    _fuseStoryboard.Pause(this);
                }
                catch
                {
                }
            }
        }

        private void Card_MouseLeave(object sender, MouseEventArgs e)
        {
            _isHovered = false;
            if (_isClosing || _isDragging) return;
            _hoverDelay.Stop();
            if (_skin != PopupSkin.Black) SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Motion(160)));

            _timerStartedUtc = DateTime.UtcNow;
            _autoDismissTimer.Interval = _remainingDuration > TimeSpan.Zero
                ? _remainingDuration
                : TimeSpan.FromMilliseconds(250);
            _autoDismissTimer.Start();

            if (_fuseStoryboard != null)
            {
                try
                {
                    _fuseStoryboard.Resume(this);
                }
                catch
                {
                }
            }
        }

        private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isClosing || IsClickInsideButton(e.OriginalSource as DependencyObject))
            {
                return;
            }

            _isDragging = true;
            _currentDragDx = 0.0;
            _dragStartScreenPoint = PointToScreen(e.GetPosition(this));
            CaptureMouse();
        }

        private void Card_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging || _isClosing)
            {
                return;
            }

            Point currentScreen = PointToScreen(e.GetPosition(this));
            double dx = Math.Max(0.0, _edgeDirection * (currentScreen.X - _dragStartScreenPoint.X));
            _currentDragDx = dx;

            SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            SlideTransform.X = _edgeDirection * dx;

            CardRoot.BeginAnimation(OpacityProperty, null);
            CardRoot.Opacity = Math.Max(0.25, 1.0 - (dx / 220.0));
        }

        private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging)
            {
                return;
            }
            bool click = (PointToScreen(e.GetPosition(this)) - _dragStartScreenPoint).Length < SystemParameters.MinimumHorizontalDragDistance;
            CompleteSwipeDrag();
            if (click && !_isClosing) SetExpanded(!_expanded, true);
        }

        private void Card_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isDragging)
            {
                CompleteSwipeDrag();
            }
        }

        private void CompleteSwipeDrag()
        {
            _isDragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            if (_currentDragDx >= SwipeDismissDistanceDip)
            {
                BeginFadeOutAndClose(true);
            }
            else
            {
                // Spring snap-back matching React Bits SwipeToast stiffness=300, damping=18
                BackEase snapEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
                SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, Motion(260)) { EasingFunction = snapEase });
                CardRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, Motion(200)));

                if (!_isHovered)
                {
                    Card_MouseLeave(this, null);
                }
            }
        }

        private static bool IsClickInsideButton(DependencyObject source)
        {
            DependencyObject current = source;
            while (current != null)
            {
                if (current is ButtonBase)
                {
                    return true;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        private void CopyOtpButton_Click(object sender, RoutedEventArgs e)
        {
            if (_copyOtpCallback == null || !_card.CanCopyOtp)
            {
                return;
            }

            // UI v1 COPY_OTP passes ONLY messageId
            UiCommandResult result = _copyOtpCallback(_card.MessageId);
            if (result != null && result.Accepted)
            {
                CopyOtpButtonLabel.Text = "已复制 ✓";
                if (CopyOtpIcon != null) CopyOtpIcon.Visibility = Visibility.Collapsed;
                CopyOtpButton.SetResourceReference(BackgroundProperty, "SuccessBgBrush");
                CopyOtpButton.SetResourceReference(BorderBrushProperty, "SuccessBorderBrush");
                CopyOtpButton.SetResourceReference(ForegroundProperty, "SuccessFgBrush");
                CopyStatusText.Text = string.Empty;
                CopyStatusText.Visibility = Visibility.Collapsed;

                FuseBar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FuseSuccessBrush");
                StartCountdownAndFuse(TimeSpan.FromSeconds(1.8));
            }
            else if (result != null && result.ErrorCode == UiErrorCode.CARD_EXPIRED)
            {
                CopyStatusText.Text = "卡片已过期";
                CopyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "WarningFgBrush");
                CopyStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                CopyStatusText.Text = "复制失败";
                CopyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                CopyStatusText.Visibility = Visibility.Visible;
            }
        }

        private void OpenFileButton_Click(object sender, RoutedEventArgs e)
        {
            if (_openReceivedFileCallback == null || !_card.CanOpenReceivedFile)
            {
                return;
            }
            UiCommandResult result = _openReceivedFileCallback(_card.TransferId);
            ApplyFileActionFeedback(result, "已打开本机文件");
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if (_openReceivedFolderCallback == null || !_card.CanOpenReceivedFile)
            {
                return;
            }
            UiCommandResult result = _openReceivedFolderCallback(_card.TransferId);
            ApplyFileActionFeedback(result, "已定位所在目录");
        }

        private void ApplyFileActionFeedback(UiCommandResult result, string successLabel)
        {
            if (FileActionStatusText == null)
            {
                return;
            }
            if (result != null && result.Accepted)
            {
                FileActionStatusText.Text = successLabel;
                FileActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessFgBrush");
                FileActionStatusText.Visibility = Visibility.Visible;
                StartCountdownAndFuse(TimeSpan.FromSeconds(1.8));
            }
            else if (result != null && result.ErrorCode == UiErrorCode.CARD_EXPIRED)
            {
                FileActionStatusText.Text = "卡片已关闭或对象已失效";
                FileActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "WarningFgBrush");
                FileActionStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                FileActionStatusText.Text = (result != null && !string.IsNullOrEmpty(result.UserMessage))
                    ? result.UserMessage
                    : "无法打开目标文件";
                FileActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorFgBrush");
                FileActionStatusText.Visibility = Visibility.Visible;
            }
        }

        private void Card_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Right) return;
            // Handle the tunnel event before any file or OTP button sees the release.
            e.Handled = true;
            _hoverDelay.Stop();
            _isDragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            BeginFadeOutAndClose(false);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            BeginFadeOutAndClose(false);
        }

        private void BeginFadeOutAndClose(bool swiped)
        {
            if (_isClosing)
            {
                return;
            }
            _isClosing = true;
            _autoDismissTimer.Stop();
            StopFuseStoryboard();
            NotifyCardClosedOnce();

            if (!SystemParameters.ClientAreaAnimation)
            {
                Close();
                return;
            }
            if (!swiped && _skin == PopupSkin.Black)
            {
                CardContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Motion(82)));
                double w = CardRoot.ActualWidth, h = CardRoot.ActualHeight;
                var mask = new RectangleGeometry(new Rect(0, 0, w, h), 24, 24);
                CardRoot.Clip = mask;
                mask.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(
                    new Rect((w - 88) / 2, (h - 34) / 2, 88, 34), Motion(138))
                    { BeginTime = TimeSpan.FromMilliseconds(55), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
            }
            if (swiped)
            {
                CubicEase ease = new CubicEase { EasingMode = EasingMode.EaseIn };
                SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_edgeDirection * 360.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            }

            DoubleAnimation fadeOut = new DoubleAnimation(CardRoot.Opacity, 0.0, TimeSpan.FromMilliseconds(180));
            fadeOut.Completed += delegate
            {
                try
                {
                    Close();
                }
                catch
                {
                }
            };
            CardRoot.BeginAnimation(OpacityProperty, fadeOut);
        }
    }
}
