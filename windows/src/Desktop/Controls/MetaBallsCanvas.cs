using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.Controls
{
    /// <summary>
    /// React Bits MetaBalls: real potential-field metaball surface (V = sum(R^2 / d^2) + cursorBall)
    /// with smoothstep boundary blending rendered onto a lightweight bilinearly-upscaled WriteableBitmap.
    /// Automatically pauses when window hides to tray so idle CPU stays 0%.
    /// </summary>
    public sealed class MetaBallsCanvas : Grid
    {
        private const int FieldWidth = 144;
        private const int FieldHeight = 84;
        private const int BallCount = 4;

        private readonly Image _surfaceImage;
        private readonly WriteableBitmap _bitmap;
        private readonly int[] _pixels;
        private readonly DispatcherTimer _timer;

        private readonly double[] _bx;
        private readonly double[] _by;
        private readonly double[] _br2;
        private readonly double[] _phase;
        private readonly double[] _freqX;
        private readonly double[] _freqY;

        private Point? _attractor;
        private double _cursorX = 0.5;
        private double _cursorY = 0.5;
        private double _cursorWeight;
        private double _time;
        private Color _primaryColor;
        private Color _secondaryColor;
        private Window _ownerWindow;

        public MetaBallsCanvas()
        {
            IsHitTestVisible = false;
            ClipToBounds = true;

            _bitmap = new WriteableBitmap(FieldWidth, FieldHeight, 96, 96, PixelFormats.Pbgra32, null);
            _pixels = new int[FieldWidth * FieldHeight];

            _surfaceImage = new Image
            {
                Source = _bitmap,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(_surfaceImage, BitmapScalingMode.HighQuality);
            Children.Add(_surfaceImage);

            _bx = new double[BallCount];
            _by = new double[BallCount];
            _br2 = new double[] { 0.022, 0.018, 0.025, 0.015 };
            _phase = new double[] { 0.0, 1.7, 3.3, 4.9 };
            _freqX = new double[] { 0.55, 0.42, 0.63, 0.48 };
            _freqY = new double[] { 0.44, 0.61, 0.37, 0.54 };

            _timer = new DispatcherTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(33);
            _timer.Tick += delegate { StepAndRender(); };

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnVisibilityChanged;
        }

        public void SetAttractor(Point? localPoint)
        {
            _attractor = localPoint;
            if (localPoint.HasValue && ActualWidth > 1.0 && ActualHeight > 1.0)
            {
                double nx = Math.Max(0.05, Math.Min(0.95, localPoint.Value.X / ActualWidth));
                double ny = Math.Max(0.05, Math.Min(0.95, localPoint.Value.Y / ActualHeight));
                _cursorX += (nx - _cursorX) * 0.25;
                _cursorY += (ny - _cursorY) * 0.25;
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            ThemeManager.ThemeChanged += OnThemeChanged;

            _ownerWindow = Window.GetWindow(this);
            if (_ownerWindow != null)
            {
                _ownerWindow.IsVisibleChanged -= OnVisibilityChanged;
                _ownerWindow.IsVisibleChanged += OnVisibilityChanged;
                _ownerWindow.StateChanged -= OnWindowStateChanged;
                _ownerWindow.StateChanged += OnWindowStateChanged;
            }

            RefreshThemeColors();
            StepAndRender();
            UpdateTimerLifecycle();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            if (_ownerWindow != null)
            {
                _ownerWindow.IsVisibleChanged -= OnVisibilityChanged;
                _ownerWindow.StateChanged -= OnWindowStateChanged;
                _ownerWindow = null;
            }
            _timer.Stop();
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            RefreshThemeColors();
            StepAndRender();
        }

        private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            UpdateTimerLifecycle();
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            UpdateTimerLifecycle();
        }

        private void UpdateTimerLifecycle()
        {
            bool windowVisible = _ownerWindow == null
                || (_ownerWindow.IsVisible && _ownerWindow.WindowState != WindowState.Minimized);

            if (IsLoaded && IsVisible && windowVisible)
            {
                if (!_timer.IsEnabled)
                {
                    _timer.Start();
                }
            }
            else
            {
                _timer.Stop();
            }
        }

        private void RefreshThemeColors()
        {
            _primaryColor = ThemeManager.GetColor("MetaBallColor", Color.FromArgb(0x22, 0x0F, 0x76, 0x6E));
            _secondaryColor = ThemeManager.GetColor("MetaBallSecondaryColor", Color.FromArgb(0x1A, 0x14, 0xB8, 0xA6));
        }

        private void StepAndRender()
        {
            _time += 0.032;

            double aspect = ActualHeight > 1.0 && ActualWidth > 1.0
                ? ActualWidth / ActualHeight
                : 1.8;

            double targetCursorWeight = _attractor.HasValue ? 1.0 : 0.0;
            _cursorWeight += (targetCursorWeight - _cursorWeight) * 0.14;
            if (_attractor.HasValue && ActualWidth > 1.0 && ActualHeight > 1.0)
            {
                double tx = Math.Max(0.05, Math.Min(0.95, _attractor.Value.X / ActualWidth));
                double ty = Math.Max(0.05, Math.Min(0.95, _attractor.Value.Y / ActualHeight));
                _cursorX += (tx - _cursorX) * 0.16;
                _cursorY += (ty - _cursorY) * 0.16;
            }

            for (int i = 0; i < BallCount; i++)
            {
                double t = _time + _phase[i];
                double driftX = 0.5 + 0.28 * Math.Sin(t * _freqX[i] + i * 0.7);
                double driftY = 0.5 + 0.25 * Math.Cos(t * _freqY[i] + i * 1.1);

                // Gently coalesce toward drag cursor when attractor is active
                if (_cursorWeight > 0.02)
                {
                    driftX = driftX * (1.0 - 0.35 * _cursorWeight) + _cursorX * (0.35 * _cursorWeight);
                    driftY = driftY * (1.0 - 0.35 * _cursorWeight) + _cursorY * (0.35 * _cursorWeight);
                }

                _bx[i] = driftX * aspect;
                _by[i] = driftY;
            }

            double cxAspect = _cursorX * aspect;
            double cy = _cursorY;
            double cursorR2 = 0.024 * _cursorWeight;

            double invW = aspect / FieldWidth;
            double invH = 1.0 / FieldHeight;

            int baseA = Math.Max((int)_primaryColor.A, 22);
            int pR = _primaryColor.R;
            int pG = _primaryColor.G;
            int pB = _primaryColor.B;

            for (int y = 0; y < FieldHeight; y++)
            {
                double py = (y + 0.5) * invH;
                int rowOffset = y * FieldWidth;

                for (int x = 0; x < FieldWidth; x++)
                {
                    double px = (x + 0.5) * invW;
                    double potential = 0.0;

                    for (int i = 0; i < BallCount; i++)
                    {
                        double dx = px - _bx[i];
                        double dy = py - _by[i];
                        double d2 = dx * dx + dy * dy + 0.0045;
                        potential += _br2[i] / d2;
                    }

                    if (cursorR2 > 0.0005)
                    {
                        double cdx = px - cxAspect;
                        double cdy = py - cy;
                        double cd2 = cdx * cdx + cdy * cdy + 0.004;
                        potential += cursorR2 / cd2;
                    }

                    // Soft ambient falloff + smoothstep metaball surface edge
                    double edge = SmoothStep(0.62, 1.15, potential);
                    double halo = SmoothStep(0.22, 0.85, potential) * 0.35;
                    double strength = Math.Min(1.0, edge * 0.75 + halo);

                    int a = (int)(baseA * strength);
                    if (a <= 0)
                    {
                        _pixels[rowOffset + x] = 0;
                    }
                    else
                    {
                        // Premultiplied BGRA for WPF PixelFormats.Bgra32
                        int pr = (pR * a) / 255;
                        int pg = (pG * a) / 255;
                        int pb = (pB * a) / 255;
                        _pixels[rowOffset + x] = (a << 24) | (pr << 16) | (pg << 8) | pb;
                    }
                }
            }

            _bitmap.WritePixels(new Int32Rect(0, 0, FieldWidth, FieldHeight), _pixels, FieldWidth * 4, 0);
        }

        private static double SmoothStep(double edge0, double edge1, double x)
        {
            if (x <= edge0) return 0.0;
            if (x >= edge1) return 1.0;
            double t = (x - edge0) / (edge1 - edge0);
            return t * t * (3.0 - 2.0 * t);
        }
    }
}
