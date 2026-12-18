using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace LbpArchiveToolkit.Themes
{
    /// <summary>
    /// Lightweight, leak-free animated winter holiday backdrop.
    /// Uses discrete frozen-geometry shapes on transparent-null Canvases inside a Viewbox
    /// (zero DrawingBrush/TileBrush, zero full-screen Opacity layers, zero BlurEffects).
    /// All animations run only while Loaded &amp; Visible and are cleared via
    /// BeginAnimation(dp, null) on Unloaded/hidden.
    /// </summary>
    public sealed class HolidayBackground : Grid
    {
        private const double SceneWidth = 1600.0;
        private const double SceneHeight = 900.0;

        private static readonly Brush TopGlowBrush = CreateTopGlowBrush();
        private static readonly Brush SnowFarBrush = FreezeSolid(0x78, 0xE0, 0xF7, 0xFF);
        private static readonly Brush SnowMidBrush = FreezeSolid(0x98, 0xFF, 0xFF, 0xFF);
        private static readonly Brush SnowNearBrush = FreezeSolid(0xB8, 0xFF, 0xFF, 0xFF);
        private static readonly Brush SnowNearSoftBrush = FreezeSolid(0x45, 0xC8, 0xEE, 0xFF);
        private static readonly Brush CrystalPenBrush = FreezeSolid(0xB8, 0xE8, 0xFA, 0xFF);

        private static readonly Brush GoldStarBrush = FreezeSolid(0xC0, 0xFF, 0xD1, 0x66);
        private static readonly Brush IceStarBrush = FreezeSolid(0xB0, 0xE0, 0xF7, 0xFF);
        private static readonly Brush MintStarBrush = FreezeSolid(0xA8, 0x8C, 0xF5, 0xD0);

        private static readonly Brush WireBrush = FreezeSolid(0xB8, 0x24, 0x4E, 0x4A);
        private static readonly Brush CapBrush = FreezeSolid(0xE0, 0xD4, 0xAF, 0x37);

        private static readonly Geometry CrystalGeometry = CreateCrystalGeometry();
        private static readonly Geometry SparkleGeometry = CreateSparkleGeometry();
        private static readonly Geometry GarlandWireGeometry = CreateGarlandWireGeometry();

        private static readonly DoubleAnimation SnowFarFallAnim = CreateLoopAnim(0, SceneHeight, 24.0, 20);
        private static readonly DoubleAnimation SnowFarSwayAnim = CreateSwayAnim(-10, 10, 9.0, 20);
        private static readonly DoubleAnimation SnowMidFallAnim = CreateLoopAnim(0, SceneHeight, 16.0, 20);
        private static readonly DoubleAnimation SnowMidSwayAnim = CreateSwayAnim(14, -14, 7.5, 20);
        private static readonly DoubleAnimation SnowNearFallAnim = CreateLoopAnim(0, SceneHeight, 11.5, 20);
        private static readonly DoubleAnimation SnowNearSwayAnim = CreateSwayAnim(-18, 18, 6.5, 20);

        private static readonly DoubleAnimation StarTwinkleAAnim = CreateSwayAnim(0.55, 1.15, 3.4, 12);
        private static readonly DoubleAnimation StarTwinkleBAnim = CreateSwayAnim(1.15, 0.55, 4.2, 12);
        private static readonly DoubleAnimation LightsEvenAnim = CreateSwayAnim(0.75, 1.22, 2.2, 12);
        private static readonly DoubleAnimation LightsOddAnim = CreateSwayAnim(1.22, 0.75, 2.6, 12);

        private readonly TranslateTransform _snowFarTransform = new();
        private readonly TranslateTransform _snowMidTransform = new();
        private readonly TranslateTransform _snowNearTransform = new();

        private readonly ScaleTransform _starScaleA = new(1.0, 1.0);
        private readonly ScaleTransform _starScaleB = new(1.0, 1.0);
        private readonly ScaleTransform _lightHaloScaleEven = new(1.0, 1.0);
        private readonly ScaleTransform _lightHaloScaleOdd = new(1.0, 1.0);

        private bool _isAnimating;
        private Window? _hookedWindow;

        internal bool IsAnimating => _isAnimating;

        public HolidayBackground()
        {
            ClipToBounds = true;
            IsHitTestVisible = false;

            var topGlow = new Rectangle
            {
                Height = 280,
                VerticalAlignment = VerticalAlignment.Top,
                Fill = TopGlowBrush,
                IsHitTestVisible = false
            };

            var sceneCanvas = new Canvas
            {
                Width = SceneWidth,
                Height = SceneHeight,
                ClipToBounds = true,
                IsHitTestVisible = false
            };

            BuildStarLayer(sceneCanvas);

            var snowFarCanvas = new Canvas { RenderTransform = _snowFarTransform, IsHitTestVisible = false };
            BuildFarSnow(snowFarCanvas);

            var snowMidCanvas = new Canvas { RenderTransform = _snowMidTransform, IsHitTestVisible = false };
            BuildMidSnow(snowMidCanvas);

            var snowNearCanvas = new Canvas { RenderTransform = _snowNearTransform, IsHitTestVisible = false };
            BuildNearSnow(snowNearCanvas);

            var garlandCanvas = new Canvas { Width = SceneWidth, Height = 46, IsHitTestVisible = false };
            BuildGarland(garlandCanvas);

            sceneCanvas.Children.Add(snowFarCanvas);
            sceneCanvas.Children.Add(snowMidCanvas);
            sceneCanvas.Children.Add(snowNearCanvas);
            sceneCanvas.Children.Add(garlandCanvas);

            var viewbox = new Viewbox
            {
                Stretch = Stretch.UniformToFill,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = sceneCanvas,
                IsHitTestVisible = false
            };

            Children.Add(topGlow);
            Children.Add(viewbox);

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnIsVisibleChanged;
            SizeChanged += OnSizeChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            var hostWindow = Window.GetWindow(this);
            if (hostWindow != null)
            {
                LbpArchiveToolkit.Utils.MultiGpuRenderFix.EnsureApplied(hostWindow);
                if (!ReferenceEquals(_hookedWindow, hostWindow))
                {
                    if (_hookedWindow != null)
                    {
                        _hookedWindow.StateChanged -= OnHostWindowStateChanged;
                    }
                    _hookedWindow = hostWindow;
                    _hookedWindow.StateChanged += OnHostWindowStateChanged;
                }
            }
            UpdateClip();
            UpdateAnimationState();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_hookedWindow != null)
            {
                _hookedWindow.StateChanged -= OnHostWindowStateChanged;
                _hookedWindow = null;
            }
            UpdateAnimationState();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateAnimationState();
        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateClip();
        private void OnHostWindowStateChanged(object? sender, EventArgs e) => UpdateClip();

        private void UpdateClip()
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 0 || h <= 0)
            {
                Clip = null;
                return;
            }

            double radius = 0;
            if (_hookedWindow?.WindowState != WindowState.Maximized && FindOuterBorder() is Border outerBorder)
            {
                radius = Math.Max(0, outerBorder.CornerRadius.TopLeft - outerBorder.BorderThickness.Left);
            }

            if (radius > 0)
            {
                var rect = new RectangleGeometry(new Rect(0, 0, w, h), radius, radius);
                rect.Freeze();
                Clip = rect;
            }
            else
            {
                Clip = null;
            }
        }

        private Border? FindOuterBorder()
        {
            DependencyObject? current = this;
            while (current != null)
            {
                current = VisualTreeHelper.GetParent(current);
                if (current is Border border)
                {
                    return border;
                }
            }
            return null;
        }

        private void UpdateAnimationState()
        {
            if (IsLoaded && IsVisible)
            {
                StartAnimations();
            }
            else
            {
                StopAnimations();
            }
        }

        private void StartAnimations()
        {
            if (_isAnimating) return;
            _isAnimating = true;

            _snowFarTransform.BeginAnimation(TranslateTransform.YProperty, SnowFarFallAnim, HandoffBehavior.SnapshotAndReplace);
            _snowFarTransform.BeginAnimation(TranslateTransform.XProperty, SnowFarSwayAnim, HandoffBehavior.SnapshotAndReplace);
            _snowMidTransform.BeginAnimation(TranslateTransform.YProperty, SnowMidFallAnim, HandoffBehavior.SnapshotAndReplace);
            _snowMidTransform.BeginAnimation(TranslateTransform.XProperty, SnowMidSwayAnim, HandoffBehavior.SnapshotAndReplace);
            _snowNearTransform.BeginAnimation(TranslateTransform.YProperty, SnowNearFallAnim, HandoffBehavior.SnapshotAndReplace);
            _snowNearTransform.BeginAnimation(TranslateTransform.XProperty, SnowNearSwayAnim, HandoffBehavior.SnapshotAndReplace);

            _starScaleA.BeginAnimation(ScaleTransform.ScaleXProperty, StarTwinkleAAnim, HandoffBehavior.SnapshotAndReplace);
            _starScaleA.BeginAnimation(ScaleTransform.ScaleYProperty, StarTwinkleAAnim, HandoffBehavior.SnapshotAndReplace);
            _starScaleB.BeginAnimation(ScaleTransform.ScaleXProperty, StarTwinkleBAnim, HandoffBehavior.SnapshotAndReplace);
            _starScaleB.BeginAnimation(ScaleTransform.ScaleYProperty, StarTwinkleBAnim, HandoffBehavior.SnapshotAndReplace);

            _lightHaloScaleEven.BeginAnimation(ScaleTransform.ScaleXProperty, LightsEvenAnim, HandoffBehavior.SnapshotAndReplace);
            _lightHaloScaleEven.BeginAnimation(ScaleTransform.ScaleYProperty, LightsEvenAnim, HandoffBehavior.SnapshotAndReplace);
            _lightHaloScaleOdd.BeginAnimation(ScaleTransform.ScaleXProperty, LightsOddAnim, HandoffBehavior.SnapshotAndReplace);
            _lightHaloScaleOdd.BeginAnimation(ScaleTransform.ScaleYProperty, LightsOddAnim, HandoffBehavior.SnapshotAndReplace);
        }

        private void StopAnimations()
        {
            if (!_isAnimating) return;
            _isAnimating = false;

            _snowFarTransform.BeginAnimation(TranslateTransform.YProperty, null);
            _snowFarTransform.BeginAnimation(TranslateTransform.XProperty, null);
            _snowMidTransform.BeginAnimation(TranslateTransform.YProperty, null);
            _snowMidTransform.BeginAnimation(TranslateTransform.XProperty, null);
            _snowNearTransform.BeginAnimation(TranslateTransform.YProperty, null);
            _snowNearTransform.BeginAnimation(TranslateTransform.XProperty, null);

            _starScaleA.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _starScaleA.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _starScaleB.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _starScaleB.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            _lightHaloScaleEven.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _lightHaloScaleEven.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _lightHaloScaleOdd.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _lightHaloScaleOdd.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }

        private void BuildStarLayer(Canvas scene)
        {
            (double x, double y, double size, Brush brush, ScaleTransform transform)[] stars =
            [
                (140, 130, 11, GoldStarBrush, _starScaleA),
                (480, 95, 9, IceStarBrush, _starScaleB),
                (830, 155, 10, GoldStarBrush, _starScaleA),
                (1210, 105, 11, MintStarBrush, _starScaleB),
                (1470, 185, 9, GoldStarBrush, _starScaleA),
                (290, 420, 9, IceStarBrush, _starScaleB),
                (1080, 390, 10, GoldStarBrush, _starScaleA),
                (670, 680, 9, MintStarBrush, _starScaleB),
                (1380, 640, 11, GoldStarBrush, _starScaleA),
                (180, 740, 10, IceStarBrush, _starScaleB)
            ];

            foreach (var (x, y, size, brush, transform) in stars)
            {
                var star = new Path
                {
                    Data = SparkleGeometry,
                    Fill = brush,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Fill,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = transform,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(star, x - size * 0.5);
                Canvas.SetTop(star, y - size * 0.5);
                scene.Children.Add(star);
            }
        }

        private static void BuildFarSnow(Canvas canvas)
        {
            (double x, double y, double d)[] flakes =
            [
                (90, 60, 2.5), (260, 210, 2.2), (430, 110, 2.8), (620, 320, 2.4),
                (790, 85, 2.6), (960, 270, 2.2), (1140, 145, 2.8), (1330, 230, 2.5),
                (1510, 95, 2.4), (170, 510, 2.6), (380, 640, 2.2), (560, 780, 2.8),
                (740, 540, 2.4), (920, 710, 2.6), (1110, 590, 2.3), (1290, 770, 2.7),
                (1480, 620, 2.4)
            ];

            foreach (var (x, y, d) in flakes)
            {
                AddWrappedEllipse(canvas, x, y, d, SnowFarBrush);
            }
        }

        private static void BuildMidSnow(Canvas canvas)
        {
            (double x, double y, double d)[] flakes =
            [
                (140, 150, 4.2), (350, 380, 4.6), (590, 190, 4.0), (860, 440, 4.8),
                (1080, 220, 4.2), (1390, 390, 4.6), (220, 720, 4.4), (690, 660, 4.0),
                (1180, 740, 4.6), (1490, 820, 4.2)
            ];

            foreach (var (x, y, d) in flakes)
            {
                AddWrappedEllipse(canvas, x, y, d, SnowMidBrush);
            }

            (double x, double y, double size)[] crystals =
            [
                (470, 520, 11), (1010, 560, 10), (1310, 140, 11)
            ];

            foreach (var (x, y, size) in crystals)
            {
                AddWrappedCrystal(canvas, x, y, size);
            }
        }

        private static void BuildNearSnow(Canvas canvas)
        {
            (double x, double y, double d)[] flakes =
            [
                (190, 290, 7.0), (540, 610, 6.2), (890, 180, 7.4),
                (1240, 490, 6.6), (1530, 710, 6.8), (340, 830, 6.4)
            ];

            foreach (var (x, y, d) in flakes)
            {
                AddWrappedEllipse(canvas, x, y, d, SnowNearSoftBrush);
                AddWrappedEllipse(canvas, x, y, d * 0.52, SnowNearBrush);
            }

            (double x, double y, double size)[] crystals =
            [
                (760, 340, 14), (1120, 800, 13)
            ];

            foreach (var (x, y, size) in crystals)
            {
                AddWrappedCrystal(canvas, x, y, size);
            }
        }

        private static void AddWrappedEllipse(Canvas canvas, double x, double y, double diameter, Brush brush)
        {
            double half = diameter * 0.5;
            foreach (double offsetY in new[] { 0.0, -SceneHeight })
            {
                var dot = new Ellipse
                {
                    Width = diameter,
                    Height = diameter,
                    Fill = brush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(dot, x - half);
                Canvas.SetTop(dot, y + offsetY - half);
                canvas.Children.Add(dot);
            }
        }

        private static void AddWrappedCrystal(Canvas canvas, double x, double y, double size)
        {
            double half = size * 0.5;
            foreach (double offsetY in new[] { 0.0, -SceneHeight })
            {
                var crystal = new Path
                {
                    Data = CrystalGeometry,
                    Stroke = CrystalPenBrush,
                    StrokeThickness = 1.0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Fill,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(crystal, x - half);
                Canvas.SetTop(crystal, y + offsetY - half);
                canvas.Children.Add(crystal);
            }
        }

        private void BuildGarland(Canvas garlandCanvas)
        {
            var wire = new Path
            {
                Data = GarlandWireGeometry,
                Stroke = WireBrush,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            garlandCanvas.Children.Add(wire);

            (Brush halo, Brush bulb)[] palette =
            [
                (FreezeSolid(0x45, 0xFF, 0xD1, 0x66), FreezeSolid(0xFF, 0xFF, 0xE6, 0x99)), // Gold
                (FreezeSolid(0x45, 0xFF, 0x3B, 0x5C), FreezeSolid(0xFF, 0xFF, 0x9E, 0xAE)), // Crimson
                (FreezeSolid(0x45, 0x66, 0xE3, 0xFF), FreezeSolid(0xFF, 0xC8, 0xF5, 0xFF)), // Ice Cyan
                (FreezeSolid(0x45, 0x4A, 0xEF, 0x9E), FreezeSolid(0xFF, 0xB8, 0xFC, 0xDC))  // Pine Mint
            ];

            int index = 0;
            for (double x = 50; x < SceneWidth; x += 100)
            {
                var (haloBrush, bulbBrush) = palette[index % palette.Length];
                var haloTransform = (index % 2 == 0) ? _lightHaloScaleEven : _lightHaloScaleOdd;

                var cap = new Rectangle
                {
                    Width = 3.0,
                    Height = 3.2,
                    RadiusX = 0.8,
                    RadiusY = 0.8,
                    Fill = CapBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(cap, x - 1.5);
                Canvas.SetTop(cap, 14.8);

                const double haloSize = 20.0;
                var halo = new Ellipse
                {
                    Width = haloSize,
                    Height = haloSize,
                    Fill = haloBrush,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = haloTransform,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(halo, x - haloSize * 0.5);
                Canvas.SetTop(halo, 20.5 - haloSize * 0.5);

                var bulb = new Ellipse
                {
                    Width = 5.6,
                    Height = 6.6,
                    Fill = bulbBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(bulb, x - 2.8);
                Canvas.SetTop(bulb, 20.5 - 3.3);

                garlandCanvas.Children.Add(halo);
                garlandCanvas.Children.Add(cap);
                garlandCanvas.Children.Add(bulb);
                index++;
            }
        }

        private static DoubleAnimation CreateLoopAnim(double from, double to, double seconds, int fps)
        {
            var anim = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            Timeline.SetDesiredFrameRate(anim, fps);
            anim.Freeze();
            return anim;
        }

        private static DoubleAnimation CreateSwayAnim(double from, double to, double seconds, int fps)
        {
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            ease.Freeze();

            var anim = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = ease
            };
            Timeline.SetDesiredFrameRate(anim, fps);
            anim.Freeze();
            return anim;
        }

        private static Brush CreateTopGlowBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x22, 0xFF, 0xE0, 0x82), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0x38, 0xBD, 0xF8), 0.45));
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
            brush.Freeze();
            return brush;
        }

        private static SolidColorBrush FreezeSolid(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        private static Geometry CreateCrystalGeometry()
        {
            const double cx = 10.0;
            const double cy = 10.0;
            const double r = 9.5;
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                for (int i = 0; i < 6; i++)
                {
                    double angle = (Math.PI * 2.0 * i) / 6.0;
                    double cos = Math.Cos(angle);
                    double sin = Math.Sin(angle);

                    ctx.BeginFigure(new Point(cx, cy), isFilled: false, isClosed: false);
                    ctx.LineTo(new Point(cx + r * cos, cy + r * sin), isStroked: true, isSmoothJoin: false);

                    double tx = cx + 0.58 * r * cos;
                    double ty = cy + 0.58 * r * sin;
                    double twigLen = 0.36 * r;

                    foreach (int sign in new[] { -1, 1 })
                    {
                        double branchAngle = angle + sign * (Math.PI / 4.0);
                        ctx.BeginFigure(new Point(tx, ty), isFilled: false, isClosed: false);
                        ctx.LineTo(
                            new Point(tx + twigLen * Math.Cos(branchAngle), ty + twigLen * Math.Sin(branchAngle)),
                            isStroked: true,
                            isSmoothJoin: false);
                    }
                }
            }
            sg.Freeze();
            return sg;
        }

        private static Geometry CreateSparkleGeometry()
        {
            const double cx = 6.0;
            const double cy = 6.0;
            const double r = 6.0;
            const double inner = r * 0.24;

            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                ctx.BeginFigure(new Point(cx, cy - r), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(cx + inner, cy - inner), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx + r, cy), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx + inner, cy + inner), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx, cy + r), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx - inner, cy + inner), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx - r, cy), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(cx - inner, cy - inner), isStroked: false, isSmoothJoin: false);
            }
            sg.Freeze();
            return sg;
        }

        private static Geometry CreateGarlandWireGeometry()
        {
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                ctx.BeginFigure(new Point(0, 10), isFilled: false, isClosed: false);
                for (double x0 = 0; x0 < SceneWidth; x0 += 200)
                {
                    ctx.QuadraticBezierTo(new Point(x0 + 100, 26), new Point(x0 + 200, 10), isStroked: true, isSmoothJoin: true);
                }
            }
            sg.Freeze();
            return sg;
        }
    }
}