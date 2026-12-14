using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Views;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Stacks up to three non-activating cards inward from the selected corner.
    /// Prefers the monitor hosting the current foreground window via MonitorFromWindow / GetMonitorInfo,
    /// falling back to the primary monitor work area.
    /// </summary>
    public sealed class FloatingCardManager
    {
        private const int MaxVisibleCards = 3;
        private const double EdgeMarginDip = 14.0;
        private const double CardSpacingDip = 8.0;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private readonly INonActivatingCardHost _cardHost;
        private readonly Func<string, UiCommandResult> _copyOtpCallback;
        private readonly Action<string> _cardClosedCallback;
        private readonly Func<string, UiCommandResult> _openReceivedFileCallback;
        private readonly Func<string, UiCommandResult> _openReceivedFolderCallback;
        private readonly List<FloatingCardWindow> _activeCards = new List<FloatingCardWindow>();
        private readonly PopupPreferences _preferences;

        public FloatingCardManager(
            INonActivatingCardHost cardHost,
            Func<string, UiCommandResult> copyOtpCallback,
            Action<string> cardClosedCallback,
            Func<string, UiCommandResult> openReceivedFileCallback = null,
            Func<string, UiCommandResult> openReceivedFolderCallback = null,
            PopupPreferences preferences = null)
        {
            _cardHost = cardHost;
            _copyOtpCallback = copyOtpCallback;
            _cardClosedCallback = cardClosedCallback;
            _openReceivedFileCallback = openReceivedFileCallback;
            _openReceivedFolderCallback = openReceivedFolderCallback;
            _preferences = preferences ?? new PopupPreferences();
            _preferences.Changed += delegate
            {
                foreach (var window in _activeCards)
                    window.ApplyAppearance(_preferences.Corner, _preferences.Skin);
                if (_preferences.Skin == PopupSkin.Black && _activeCards.Count != 0) _activeCards[_activeCards.Count - 1].SetExpanded(true, false);
                RepositionCards();
            };
        }

        public void ShowCard(NotificationCardModel card)
        {
            if (card == null)
            {
                return;
            }

            // Update before enforcing the stack limit so a receipt never evicts another card.
            if (card.IsStatusFeedback && !card.IsSendPending && !string.IsNullOrEmpty(card.MessageId))
            {
                foreach (var active in _activeCards)
                {
                    if (active.TryCompleteSend(card)) return;
                }
            }

            while (_activeCards.Count >= MaxVisibleCards)
            {
                FloatingCardWindow oldest = _activeCards[0];
                _activeCards.RemoveAt(0);
                oldest.DismissImmediately();
            }

            FloatingCardWindow window = new FloatingCardWindow(
                card,
                _cardHost,
                _copyOtpCallback,
                _cardClosedCallback,
                _openReceivedFileCallback,
                _openReceivedFolderCallback);
            window.SizeChanged += delegate { if (_activeCards.Contains(window)) RepositionCards(); };
            window.CardDismissed += delegate
            {
                _activeCards.Remove(window);
                RepositionCards();
            };

            window.ApplyAppearance(_preferences.Corner, _preferences.Skin);
            _activeCards.Add(window);
            window.Expanded += delegate {
                foreach (var other in _activeCards)
                    if (other != window) other.SetExpanded(false, true);
            };
            if (_preferences.Skin == PopupSkin.Black) window.SetExpanded(true, false);
            window.ShowWithoutActivation();
            window.UpdateLayout();
            RepositionCards();
        }

        public void DismissAll()
        {
            FloatingCardWindow[] snapshot = _activeCards.ToArray();
            _activeCards.Clear();
            foreach (FloatingCardWindow card in snapshot)
            {
                card.DismissImmediately();
            }
        }

        internal static Point CardPosition(PopupCorner corner, Rect work, double width, double height,
            double marginX, double marginY, double stackOffset)
        {
            bool left = corner == PopupCorner.TopLeft || corner == PopupCorner.BottomLeft;
            bool top = corner == PopupCorner.TopLeft || corner == PopupCorner.TopRight;
            return new Point(left ? work.Left + marginX : work.Right - marginX - width,
                top ? work.Top + marginY + stackOffset : work.Bottom - marginY - stackOffset - height);
        }

        private void RepositionCards()
        {
            if (_activeCards.Count == 0) return;
            NativeRect monitor;
            bool inPixels = TryGetActiveMonitorWorkAreaPixels(out monitor) && _cardHost != null;
            Rect work = inPixels ? new Rect(monitor.Left, monitor.Top, monitor.Right - monitor.Left,
                monitor.Bottom - monitor.Top) : SystemParameters.WorkArea;
            double stackOffset = 0;
            for (int i = _activeCards.Count - 1; i >= 0; i--)
            {
                FloatingCardWindow card = _activeCards[i];
                double cardHeight = card.ActualHeight > 0 ? card.ActualHeight : 124.0;
                double cardWidth = card.ActualWidth > 0 ? card.ActualWidth : card.Width;

                IntPtr hwnd = new WindowInteropHelper(card).Handle;
                PresentationSource source = PresentationSource.FromVisual(card);
                if (inPixels)
                {
                    if (hwnd == IntPtr.Zero || source == null || source.CompositionTarget == null) continue;
                    Matrix toDevice = source.CompositionTarget.TransformToDevice;
                    int pxW = (int)Math.Round(cardWidth * toDevice.M11);
                    int pxH = (int)Math.Round(cardHeight * toDevice.M22);
                    Point pos = CardPosition(_preferences.Corner, work, pxW, pxH, Math.Round(EdgeMarginDip * toDevice.M11),
                        Math.Round(EdgeMarginDip * toDevice.M22), stackOffset);
                    _cardHost.MoveNoActivate(hwnd, (int)pos.X, (int)pos.Y, pxW, pxH);
                    stackOffset += pxH + Math.Round(CardSpacingDip * toDevice.M22);
                }
                else
                {
                    Point pos = CardPosition(_preferences.Corner, work, cardWidth, cardHeight, EdgeMarginDip, EdgeMarginDip, stackOffset);
                    card.Left = pos.X;
                    card.Top = pos.Y;
                    stackOffset += cardHeight + CardSpacingDip;
                }
            }
        }

        private bool TryGetActiveMonitorWorkAreaPixels(out NativeRect workArea)
        {
            workArea = default(NativeRect);
            try
            {
                IntPtr fgHwnd = _cardHost != null ? _cardHost.GetForegroundWindowHandle() : IntPtr.Zero;
                IntPtr hMonitor = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
                if (hMonitor == IntPtr.Zero)
                {
                    return false;
                }
                NativeMonitorInfo info = new NativeMonitorInfo();
                info.cbSize = Marshal.SizeOf(typeof(NativeMonitorInfo));
                if (!GetMonitorInfo(hMonitor, ref info))
                {
                    return false;
                }
                workArea = info.rcWork;
                return workArea.Right > workArea.Left && workArea.Bottom > workArea.Top;
            }
            catch
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMonitorInfo
        {
            public int cbSize;
            public NativeRect rcMonitor;
            public NativeRect rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMonitorInfo lpmi);
    }
}
