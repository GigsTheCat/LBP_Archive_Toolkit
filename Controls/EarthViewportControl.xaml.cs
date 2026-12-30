using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Rendering;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace LbpArchiveToolkit.Controls
{
    public partial class EarthViewportControl : UserControl, IDisposable
    {
        public static readonly DependencyProperty ShowLegendProperty =
            DependencyProperty.Register(nameof(ShowLegend), typeof(bool), typeof(EarthViewportControl),
                new PropertyMetadata(true, (d, e) => ((EarthViewportControl)d).legendOverlay.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

        public bool ShowLegend
        {
            get => (bool)GetValue(ShowLegendProperty);
            set => SetValue(ShowLegendProperty, value);
        }

        private const double GlobeRadius = 1.65;
        // Exact RSX Earth View framing (ilovei6v6i & adria22-12-2002): D/R = 9400 / 3276.7 = 2.869
        // at vFOV = 1.0 rad (hFOV = 88.326° at 16:9), Moon R = 0.506 * R_earth = 0.835.
        private const double DefaultDistance = 4.73;
        private const double MinDistance = 2.40;
        private const double MaxDistance = 12.0;
        private const double MoonRadius = 0.835;

        private sealed class BadgeVisualRefs
        {
            public required EarthSlotItem Slot { get; init; }
            public required Vector3D UnitNormal { get; init; }
            public required GeometryModel3D FrameModel { get; init; }
            public required GeometryModel3D IconModel { get; init; }
            public required MaterialGroup FrameMaterial { get; init; }
            public required DiffuseMaterial FrameDiffuse { get; init; }
            public required EmissiveMaterial FrameEmissive { get; init; }
            public required DiffuseMaterial IconDiffuse { get; init; }
            public required EmissiveMaterial IconEmissive { get; init; }
            public required Color BaseFrameColor { get; init; }
        }

        private EarthViewerViewModel? _viewModel;
        private Window? _hostWindow;
        private bool _isActive = true;
        private bool _initialized;
        private bool _disposed;
        public bool UseD3D11 => _useD3D11;
        public event Action<EarthSlotItem>? BadgeClicked;
        public event Action? PolaroidClicked;
        private readonly Dictionary<GeometryModel3D, BadgeVisualRefs> _hitTargets = new();
        private readonly Dictionary<EarthSlotItem, BadgeVisualRefs> _slotVisuals = new();
        private readonly Dictionary<EarthSlotItem, Vector3D> _slotNormals = new();

        private double _yaw = Math.PI + 0.35;
        private double _pitch = 0.25;
        private double _distance = DefaultDistance;

        private bool _isDragging;
        private bool _dragMoved;
        private Point _lastMousePos;
        private Point _mouseDownPos;

        private bool _isFocusingCamera;
        private double _targetYaw;
        private double _targetPitch;
        private double _lastRenderTime;
        private TimeSpan _lastWpfRenderingTime = TimeSpan.MinValue;
        private readonly Stopwatch _renderClock = Stopwatch.StartNew();
        private bool _isRenderLoopAttached;
        private bool _needsRender = true;

        private BadgeVisualRefs? _hoveredBadge;
        private BadgeVisualRefs? _selectedBadge;
        private bool _suppressAutoFocusOnce;
        private DiffuseMaterial? _globeDiffuseMaterial;
        private GeometryModel3D? _proceduralGlobeModel;
        private readonly List<LbpCommonMeshes.AnimatedMaterialBinding> _globeAnimatedMaterials = [];
        private readonly List<LbpCommonMeshes.AnimatedMaterialBinding> _moonAnimatedMaterials = [];
        private readonly List<LbpCommonMeshes.AnimatedMaterialBinding> _decorAnimatedMaterials = [];
        private readonly List<LbpCommonMeshes.AnimatedMaterialBinding> _backdropAnimatedMaterials = [];
        private MatrixTransform3D? _backdropCameraTransform;
        private MatrixTransform3D? _moonCameraTransform;
        private readonly MatrixTransform3D _lightsCameraTransform = new(Matrix3D.Identity);

        private EarthD3D11Renderer? _d3dRenderer;
        private bool _useD3D11;
        private readonly Dictionary<EarthSlotItem, EarthD3D11Renderer.BadgeHitHandle> _d3dSlotHandles = new();
        private EarthD3D11Renderer.BadgeHitHandle? _d3dHoveredBadge;
        private EarthD3D11Renderer.BadgeHitHandle? _d3dSelectedBadge;
        private readonly HashSet<GeometryModel3D> _polaroidModels = new();
        private bool _isHoveringPolaroid;
        private BitmapSource? _lastProceduralPlanetBitmap;
        private bool _d3dNeedsResize = true;

        public EarthViewportControl()
        {
            InitializeComponent();
            lightsVisual.Transform = _lightsCameraTransform;
            BuildStarfield();
            ApplyPlanetLighting();
            ApplyCamera();

            Loaded += OnControlLoaded;
            Unloaded += OnControlUnloaded;
        }

        private void OnControlLoaded(object sender, RoutedEventArgs e)
        {
            AttachHostWindow(Window.GetWindow(this));
            EnsureInitialized();
            if (_isActive)
                RequestRender();
        }

        private void OnControlUnloaded(object sender, RoutedEventArgs e)
        {
            DetachHostWindow();
            UpdateRenderLoopSubscription();
        }

        private void AttachHostWindow(Window? window)
        {
            if (ReferenceEquals(_hostWindow, window)) return;
            DetachHostWindow();
            _hostWindow = window;
            if (_hostWindow != null)
                _hostWindow.StateChanged += OnWindowStateChanged;
        }

        private void DetachHostWindow()
        {
            if (_hostWindow != null)
            {
                _hostWindow.StateChanged -= OnWindowStateChanged;
                _hostWindow = null;
            }
        }

        private bool IsHostMinimized => _hostWindow?.WindowState == WindowState.Minimized;

        public void EnsureInitialized()
        {
            if (_initialized || _disposed) return;
            _initialized = true;
            TryInitializeD3D11();
            if (_viewModel != null)
                _viewModel.PreferDirect3DStickerAtlas = _useD3D11;
            EnsureD3D11Size();
        }

        public void SetActive(bool isActive)
        {
            if (_isActive == isActive) return;
            _isActive = isActive;
            if (_isActive)
                RequestRender();
            else
                UpdateRenderLoopSubscription();
        }

        public void AttachViewModel(EarthViewerViewModel viewModel)
        {
            if (ReferenceEquals(_viewModel, viewModel)) return;
            DetachViewModel();

            EnsureInitialized();
            _viewModel = viewModel;
            _viewModel.PreferDirect3DStickerAtlas = _useD3D11;
            viewportBorder.DataContext = _viewModel;

            _viewModel.PositionsInvalidated += RebuildBadges;
            _viewModel.IconUpdated += OnSlotIconUpdated;
            _viewModel.PlanetTextureUpdated += OnPlanetTextureUpdated;
            _viewModel.GlobeModelUpdated += RebuildGlobeModel;
            _viewModel.StickerOverlayUpdated += RebuildStickerOverlay;
            _viewModel.MoonStickerOverlayUpdated += RebuildMoonStickerOverlay;
            _viewModel.MoonModelUpdated += RebuildMoonModel;
            _viewModel.MoonDecorationsUpdated += RebuildMoonDecorations;
            _viewModel.DecorationsUpdated += RebuildDecorations;
            _viewModel.AvatarUpdated += RebuildPolaroid;
            _viewModel.LightingUpdated += ApplyPlanetLighting;
            _viewModel.BackdropModelUpdated += RebuildBackdropModel;
            _viewModel.SelectionChanged += OnViewModelSelectionChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

            if (!_useD3D11)
                if (_viewModel != null) BuildGlobe(_viewModel.CreatorHandle);
            ApplyPlanetLighting();
            ApplyCamera();
            EnsureD3D11Size();
            RequestRender();
        }

        public void DetachViewModel()
        {
            if (_viewModel == null) return;
            _viewModel.PositionsInvalidated -= RebuildBadges;
            _viewModel.IconUpdated -= OnSlotIconUpdated;
            _viewModel.PlanetTextureUpdated -= OnPlanetTextureUpdated;
            _viewModel.GlobeModelUpdated -= RebuildGlobeModel;
            _viewModel.StickerOverlayUpdated -= RebuildStickerOverlay;
            _viewModel.MoonStickerOverlayUpdated -= RebuildMoonStickerOverlay;
            _viewModel.MoonModelUpdated -= RebuildMoonModel;
            _viewModel.MoonDecorationsUpdated -= RebuildMoonDecorations;
            _viewModel.DecorationsUpdated -= RebuildDecorations;
            _viewModel.AvatarUpdated -= RebuildPolaroid;
            _viewModel.LightingUpdated -= ApplyPlanetLighting;
            _viewModel.BackdropModelUpdated -= RebuildBackdropModel;
            _viewModel.SelectionChanged -= OnViewModelSelectionChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
            viewportBorder.DataContext = null;
            _hitTargets.Clear();
            _slotVisuals.Clear();
            _slotNormals.Clear();
            _d3dSlotHandles.Clear();
            _hoveredBadge = null;
            _selectedBadge = null;
            _d3dHoveredBadge = null;
            _d3dSelectedBadge = null;
            _polaroidModels.Clear();
            _isHoveringPolaroid = false;
            _globeAnimatedMaterials.Clear();
            _moonAnimatedMaterials.Clear();
            _decorAnimatedMaterials.Clear();
            _backdropAnimatedMaterials.Clear();
            hoverTooltip.Visibility = Visibility.Collapsed;
        }

        public void ResetView()
        {
            _distance = DefaultDistance;
            _targetYaw = Math.PI + 0.35;
            _targetPitch = 0.25;
            _isFocusingCamera = true;
            ApplyCamera();
        }

        public void FocusSlot(EarthSlotItem slot)
        {
            if (_slotNormals.TryGetValue(slot, out var normal))
                FocusOnNormal(normal);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Loaded -= OnControlLoaded;
            Unloaded -= OnControlUnloaded;
            DetachHostWindow();
            CompositionTarget.Rendering -= OnRendering;
            _isRenderLoopAttached = false;
            DetachViewModel();
            if (_d3dRenderer != null)
                _d3dRenderer.SurfaceImage.IsFrontBufferAvailableChanged -= OnD3DFrontBufferAvailableChanged;
            _d3dRenderer?.Dispose();
            _d3dRenderer = null;
        }

        private void TryInitializeD3D11()
        {
            try
            {
                _d3dRenderer = new EarthD3D11Renderer();
                _d3dRenderer.SurfaceImage.IsFrontBufferAvailableChanged += OnD3DFrontBufferAvailableChanged;
                d3dViewportImage.Source = _d3dRenderer.SurfaceImage;
                d3dViewportImage.Visibility = Visibility.Visible;
                earthViewport.Visibility = Visibility.Collapsed;
                atmosphereHalo.Visibility = Visibility.Collapsed;
                _useD3D11 = true;
            }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewportControl.TryInitializeD3D11 (falling back to WPF Viewport3D)", ex);
                if (_d3dRenderer != null)
                    _d3dRenderer.SurfaceImage.IsFrontBufferAvailableChanged -= OnD3DFrontBufferAvailableChanged;
                _d3dRenderer?.Dispose();
                _d3dRenderer = null;
                _useD3D11 = false;
                d3dViewportImage.Visibility = Visibility.Collapsed;
                earthViewport.Visibility = Visibility.Visible;
                atmosphereHalo.Visibility = Visibility.Visible;
            }
        }

        private void OnD3DFrontBufferAvailableChanged(object? sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
                RequestRender();
            else if (e.NewValue is false)
                UpdateRenderLoopSubscription();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(EarthViewerViewModel.AutoRotate))
                RequestRender();
        }

        private void OnWindowStateChanged(object? sender, EventArgs e)
        {
            if (!IsHostMinimized && _isActive)
                RequestRender();
            else
                UpdateRenderLoopSubscription();
        }

        internal static bool ShouldRunContinuousRenderLoop(
            bool isMinimized,
            bool isFocusingCamera,
            bool isDragging,
            bool autoRotate,
            bool hasHoveredBadge,
            bool hasActiveD3DAnimations,
            bool hasActiveWpfAnimations)
        {
            if (isMinimized) return false;
            return (isFocusingCamera && !isDragging) ||
                   (autoRotate && !isDragging && !hasHoveredBadge) ||
                   hasActiveD3DAnimations ||
                   hasActiveWpfAnimations;
        }

        private bool NeedsContinuousRenderLoop() =>
            ShouldRunContinuousRenderLoop(
                (IsHostMinimized || !_isActive),
                _isFocusingCamera,
                _isDragging,
                _viewModel?.AutoRotate == true,
                _hoveredBadge != null || _d3dHoveredBadge != null,
                _useD3D11 && _d3dRenderer?.HasActiveAnimations == true,
                !_useD3D11 && (_globeAnimatedMaterials.Count > 0 || _moonAnimatedMaterials.Count > 0 || _decorAnimatedMaterials.Count > 0 || _backdropAnimatedMaterials.Count > 0));

        private void RequestRender()
        {
            _needsRender = true;
            UpdateRenderLoopSubscription();
        }

        private void UpdateRenderLoopSubscription()
        {
            if ((IsHostMinimized || !_isActive) ||
                (_useD3D11 && _d3dRenderer != null && !_d3dRenderer.SurfaceImage.IsFrontBufferAvailable))
            {
                if (_isRenderLoopAttached)
                {
                    CompositionTarget.Rendering -= OnRendering;
                    _isRenderLoopAttached = false;
                }
                return;
            }

            if (NeedsContinuousRenderLoop() || _needsRender)
            {
                if (!_isRenderLoopAttached)
                {
                    _lastRenderTime = _renderClock.Elapsed.TotalSeconds;
                    CompositionTarget.Rendering += OnRendering;
                    _isRenderLoopAttached = true;
                }
            }
            else if (_isRenderLoopAttached)
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderLoopAttached = false;
            }
        }

        private void EnsureD3D11Size()
        {
            if (!_useD3D11 || _d3dRenderer == null) return;
            double w = viewportHost.ActualWidth;
            double h = viewportHost.ActualHeight;
            if (w <= 0 || h <= 0) return;

            double dpiX = 1.0, dpiY = 1.0;
            var ps = PresentationSource.FromVisual(this);
            if (ps?.CompositionTarget != null)
            {
                dpiX = Math.Max(1.0, ps.CompositionTarget.TransformToDevice.M11);
                dpiY = Math.Max(1.0, ps.CompositionTarget.TransformToDevice.M22);
            }

            int pxW = Math.Max(64, (int)Math.Round(w * dpiX));
            int pxH = Math.Max(64, (int)Math.Round(h * dpiY));
            _d3dRenderer.EnsureSize(pxW, pxH);
            _d3dNeedsResize = false;
        }

        private void BuildStarfield()
        {
            starfieldCanvas.Children.Clear();
            var rng = new Random(1337);
            var whiteBrush = new SolidColorBrush(Colors.White);
            var blueBrush = new SolidColorBrush(Color.FromRgb(185, 222, 255));
            var warmBrush = new SolidColorBrush(Color.FromRgb(255, 232, 198));
            whiteBrush.Freeze();
            blueBrush.Freeze();
            warmBrush.Freeze();
            const int starCount = 160;
            for (int i = 0; i < starCount; i++)
            {
                double size = rng.NextDouble() < 0.85 ? rng.NextDouble() * 1.6 + 0.7 : rng.NextDouble() * 2.2 + 1.4;
                var star = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Opacity = rng.NextDouble() * 0.65 + 0.25,
                    Fill = rng.NextDouble() < 0.2
                        ? blueBrush
                        : (rng.NextDouble() < 0.15 ? warmBrush : whiteBrush)
                };
                star.Tag = (rng.NextDouble(), rng.NextDouble());
                starfieldCanvas.Children.Add(star);
            }
            LayoutStarfield();
        }

        private void LayoutStarfield()
        {
            double w = viewportHost.ActualWidth;
            double h = viewportHost.ActualHeight;
            if (w <= 0 || h <= 0) return;

            foreach (var child in starfieldCanvas.Children)
            {
                if (child is Ellipse e && e.Tag is ValueTuple<double, double> pos)
                {
                    Canvas.SetLeft(e, pos.Item1 * w);
                    Canvas.SetTop(e, pos.Item2 * h);
                }
            }

            UpdateAtmosphereHalo();
        }

        private void UpdateAtmosphereHalo()
        {
            if (_useD3D11) return;
            double w = viewportHost.ActualWidth;
            double h = viewportHost.ActualHeight;
            if (w <= 0 || h <= 0) return;

            // WPF PerspectiveCamera.FieldOfView is horizontal FOV (depends on viewport width),
            // and the true perspective silhouette radius of a sphere is R / sqrt(d^2 - R^2).
            double fovRad = earthCamera.FieldOfView * (Math.PI / 180.0);
            double denomSq = Math.Max(0.01, _distance * _distance - GlobeRadius * GlobeRadius);
            double projectedDiameter = w * (GlobeRadius / (Math.Sqrt(denomSq) * Math.Tan(fovRad * 0.5)));
            double haloSize = Math.Clamp(projectedDiameter * 1.15, 60, Math.Max(w, h) * 1.4);
            atmosphereHalo.Width = haloSize;
            atmosphereHalo.Height = haloSize;
        }

        private static ImageSource? _defaultAvatarPlaceholder;

        private Vector3D GetPolaroidUnitNormal()
        {
            if (_viewModel == null) return new Vector3D(0, 1, 0);
            var userInfo = _viewModel.UserInfo;
            if (userInfo != null && userInfo.HasLocation && (userInfo.LocationX != 0 || userInfo.LocationY != 0))
            {
                var avatarMode = _viewModel.ProjectionMode == EarthProjectionMode.SignedInt16
                    ? EarthProjectionMode.SignedInt16
                    : EarthProjectionMode.SphericalUInt16;
                return EarthGeometryHelper.LocationToUnitVector(
                    userInfo.LocationX,
                    userInfo.LocationY,
                    avatarMode,
                    slotIndex: 0,
                    gameVersion: 2,
                    hasLocation: true,
                    out _);
            }
            return new Vector3D(0, 1, 0);
        }

        private static ImageSource GetDefaultAvatarPlaceholder()
        {
            if (_defaultAvatarPlaceholder != null)
                return _defaultAvatarPlaceholder;

            const int dim = 256;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var bgBrush = new RadialGradientBrush(
                    Color.FromRgb(0x4A, 0x52, 0x48),
                    Color.FromRgb(0x16, 0x1A, 0x16))
                {
                    Center = new Point(0.5, 0.42),
                    GradientOrigin = new Point(0.5, 0.42),
                    RadiusX = 0.65,
                    RadiusY = 0.65
                };
                dc.DrawRectangle(bgBrush, null, new Rect(0, 0, dim, dim));

                // Subtle diagonal diamond-grid backing matching LBP's blank Polaroid.
                var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), 1.5);
                for (int k = -dim; k <= dim * 2; k += 44)
                {
                    dc.DrawLine(gridPen, new Point(k, 0), new Point(k + dim, dim));
                    dc.DrawLine(gridPen, new Point(k + dim, 0), new Point(k, dim));
                }

                // Soft burlap Sackboy silhouette (shoulders + head + stitch + button eyes + smile).
                var bodyBrush = new RadialGradientBrush(
                    Color.FromRgb(0x9C, 0x7A, 0x54),
                    Color.FromRgb(0x4E, 0x3A, 0x26))
                {
                    Center = new Point(0.45, 0.35),
                    GradientOrigin = new Point(0.45, 0.35),
                    RadiusX = 0.7,
                    RadiusY = 0.7
                };
                dc.DrawEllipse(bodyBrush, null, new Point(dim * 0.5, dim * 0.96), dim * 0.31, dim * 0.24);
                dc.DrawEllipse(bodyBrush, null, new Point(dim * 0.5, dim * 0.50), dim * 0.285, dim * 0.265);

                // Stitched brow seam.
                var stitchPen = new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0x2E, 0x21, 0x16)), 3.0)
                {
                    DashStyle = new DashStyle([3.0, 2.5], 0)
                };
                dc.DrawLine(stitchPen, new Point(dim * 0.30, dim * 0.31), new Point(dim * 0.70, dim * 0.31));

                // Glossy dark button eyes.
                var eyeBrush = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x12));
                var glintBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
                dc.DrawEllipse(eyeBrush, null, new Point(dim * 0.39, dim * 0.45), 11, 13);
                dc.DrawEllipse(eyeBrush, null, new Point(dim * 0.61, dim * 0.45), 11, 13);
                dc.DrawEllipse(glintBrush, null, new Point(dim * 0.375, dim * 0.425), 3.0, 3.0);
                dc.DrawEllipse(glintBrush, null, new Point(dim * 0.595, dim * 0.425), 3.0, 3.0);

                // Happy open smile.
                var mouthGeo = new StreamGeometry();
                using (var ctx = mouthGeo.Open())
                {
                    ctx.BeginFigure(new Point(dim * 0.33, dim * 0.56), isFilled: true, isClosed: true);
                    ctx.QuadraticBezierTo(new Point(dim * 0.50, dim * 0.76), new Point(dim * 0.67, dim * 0.56), isStroked: true, isSmoothJoin: true);
                    ctx.QuadraticBezierTo(new Point(dim * 0.50, dim * 0.61), new Point(dim * 0.33, dim * 0.56), isStroked: true, isSmoothJoin: true);
                }
                mouthGeo.Freeze();
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x18, 0x0E, 0x0C)), null, mouthGeo);
            }

            var rtb = new RenderTargetBitmap(dim, dim, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            _defaultAvatarPlaceholder = rtb;
            return rtb;
        }

        private void RebuildPolaroid()
        {
            if (_viewModel == null || !_viewModel.ShowAvatar)
            {
                _polaroidModels.Clear();
                _isHoveringPolaroid = false;
                polaroidVisual.Content = null;
                _d3dRenderer?.SetPolaroid(null, default, default, default, default, 0, 0, 0, 0, 0);
                RequestRender();
                return;
            }

            if (_viewModel == null) return;
            var earthAsset = _viewModel.ShowLayers ? _viewModel.RealEarthAsset : null;
            Vector3D unitNormal = GetPolaroidUnitNormal();

            double surfaceRadius = earthAsset != null
                ? LbpCommonMeshes.SampleSurfaceRadius(earthAsset, unitNormal, GlobeRadius)
                : GlobeRadius;

            // Lay the polaroid flat (tangent) at the creator's Earth coordinates, tilted slightly CCW (+3.5 deg)
            // so it moves and rotates with the Earth just like in LittleBigPlanet.
            var frontNormal = unitNormal;
            EarthGeometryHelper.ComputeTangentBasis(frontNormal, out var baseRight, out var baseUp);
            const double tiltRad = 3.5 * (Math.PI / 180.0);
            double cosT = Math.Cos(tiltRad);
            double sinT = Math.Sin(tiltRad);
            var right = baseRight * cosT + baseUp * sinT;
            var up = -baseRight * sinT + baseUp * cosT;

            // Matched to real-game ima_taka polaroid ratio (~25.1% of globe diameter, vs ~33.8% previously).
            const double frameHalfW = 0.285;
            const double frameHalfH = 0.310;
            const double frameHalfThick = 0.008;
            const double photoHalf = 0.250;
            // Shift the photo slightly upward inside the frame for the classic thicker polaroid bottom chin.
            const double photoOffsetY = 0.022;

            double centerDist = surfaceRadius + 0.11 + frameHalfThick;
            var cardCenter = new Point3D(frontNormal.X * centerDist, frontNormal.Y * centerDist, frontNormal.Z * centerDist);
            ImageSource avatarImg = _viewModel.CreatorAvatarSource != null
                ? CenterCropSquare(_viewModel.CreatorAvatarSource)
                : GetDefaultAvatarPlaceholder();

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dRenderer.SetPolaroid(
                    avatarImg, cardCenter, frontNormal, right, up,
                    frameHalfW, frameHalfH, frameHalfThick, photoHalf, photoOffsetY);
                RequestRender();
                return;
            }

            var group = new Model3DGroup();
            _polaroidModels.Clear();

            // Light taupe-gray polaroid matte frame slab (front, back, and edges) matching LBP2.
            var frameMat = new MaterialGroup();
            frameMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xC2, 0xBD, 0xC8))));
            frameMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x28, 0x25, 0x2A))));
            frameMat.Freeze();
            var frameMesh = EarthGeometryHelper.BuildOrientedSlab(
                cardCenter, frontNormal, right, up, frameHalfW, frameHalfH, frameHalfThick);
            var frameModel = new GeometryModel3D(frameMesh, frameMat);
            _polaroidModels.Add(frameModel);
            group.Children.Add(frameModel);

            // Center-cropped square avatar image matching how creator avatars are centered across the app.
            var photoBrush = new ImageBrush(avatarImg)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            photoBrush.Freeze();

            var photoEmissiveBrush = new ImageBrush(avatarImg)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
                Opacity = 0.45
            };
            photoEmissiveBrush.Freeze();

            var photoMat = new MaterialGroup();
            photoMat.Children.Add(new DiffuseMaterial(photoBrush));
            photoMat.Children.Add(new EmissiveMaterial(photoEmissiveBrush));
            photoMat.Freeze();

            var photoCenter = cardCenter + up * photoOffsetY + frontNormal * (frameHalfThick + 0.004);
            var photoMesh = EarthGeometryHelper.BuildOrientedQuad(
                photoCenter, frontNormal, right, up, photoHalf, photoHalf);
            var photoModel = new GeometryModel3D(photoMesh, photoMat);
            _polaroidModels.Add(photoModel);
            group.Children.Add(photoModel);

            polaroidVisual.Content = group;
            RequestRender();
        }

        private static ImageSource CenterCropSquare(ImageSource source)
        {
            if (source is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0 && bmp.PixelWidth != bmp.PixelHeight)
            {
                var (x, y, size) = EarthGeometryHelper.ComputeCenteredSquareCrop(bmp.PixelWidth, bmp.PixelHeight);
                if (size > 0)
                {
                    var cropped = new CroppedBitmap(bmp, new Int32Rect(x, y, size, size));
                    cropped.Freeze();
                    return cropped;
                }
            }
            return source;
        }

        private void ApplyPlanetLighting()
        {
            var settings = _viewModel is { UsePlanetLighting: true } vm ? vm.PlanetBackdrop?.GetEffectiveSettings() : null;
            var globalSettings = _viewModel is { UsePlanetLighting: true } vm2 ? vm2.PlanetGlobalSettings : null;
            _d3dRenderer?.SetLighting(settings, globalSettings);
            var group = new Model3DGroup();

            if (settings == null)
            {
                group.Children.Add(new AmbientLight(Color.FromRgb(0x5A, 0x64, 0x7A)));
                group.Children.Add(new DirectionalLight(Color.FromRgb(0xFF, 0xF4, 0xDC), new Vector3D(-0.6, -0.35, -0.72)));
                group.Children.Add(new DirectionalLight(Color.FromRgb(0x3D, 0x6E, 0xA8), new Vector3D(0.7, 0.4, 0.45)));
                lightsVisual.Content = group;

                bgStopInner.Color = Color.FromRgb(0x19, 0x23, 0x3D);
                bgStopMid.Color = Color.FromRgb(0x0D, 0x12, 0x24);
                bgStopOuter.Color = Color.FromRgb(0x06, 0x08, 0x11);
                haloStop0.Color = Color.FromArgb(0x00, 0x38, 0xA8, 0xFF);
                haloStop1.Color = Color.FromArgb(0x00, 0x38, 0xA8, 0xFF);
                haloStop2.Color = Color.FromArgb(0x38, 0x5C, 0xC4, 0xFF);
                haloStop3.Color = Color.FromArgb(0x00, 0x22, 0x66, 0xCC);
                RequestRender();
                return;
            }

            static Color ToHdrColor(PlanetColorRgba c, double gain, double minFloor = 0.0, double maxCap = 1.0)
            {
                double r = Math.Clamp(Math.Max(c.R, 0.0f) * gain, minFloor, maxCap);
                double g = Math.Clamp(Math.Max(c.G, 0.0f) * gain, minFloor, maxCap);
                double b = Math.Clamp(Math.Max(c.B, 0.0f) * gain, minFloor, maxCap);
                return Color.FromRgb(
                    (byte)Math.Round(r * 255.0),
                    (byte)Math.Round(g * 255.0),
                    (byte)Math.Round(b * 255.0));
            }

            double exposure = Math.Clamp(settings.Exposure, 0.45, 1.5);
            double sunGain = Math.Clamp(settings.SunMultiplier * exposure, 0.5, 1.45);
            double ambGain = Math.Clamp(exposure * 0.65, 0.3, 0.85);

            var sunDir = new Vector3D(-settings.SunPosition.X, -settings.SunPosition.Y, -settings.SunPosition.Z);
            if (sunDir.LengthSquared < 1e-6)
                sunDir = new Vector3D(-0.6, -0.35, -0.72);
            else
                sunDir.Normalize();

            var rimDir = new Vector3D(-sunDir.X * 0.8 + 0.25, -sunDir.Y * 0.5 + 0.3, -sunDir.Z * 0.8);
            if (rimDir.LengthSquared < 1e-6)
                rimDir = new Vector3D(0.7, 0.4, 0.45);
            else
                rimDir.Normalize();

            // Keep a minimum ambient floor so the shadow side of the planet stays legible.
            group.Children.Add(new AmbientLight(ToHdrColor(settings.AmbientColor, ambGain, minFloor: 0.16, maxCap: 0.72)));
            group.Children.Add(new DirectionalLight(ToHdrColor(settings.SunColor, sunGain, minFloor: 0.05, maxCap: 1.0), sunDir));
            group.Children.Add(new DirectionalLight(ToHdrColor(settings.RimColor, Math.Clamp(exposure * 0.72, 0.35, 0.9), minFloor: 0.04, maxCap: 0.85), rimDir));
            lightsVisual.Content = group;

            // Keep the starfield sky background neutral so planet lighting only affects the planet.
            bgStopInner.Color = Color.FromRgb(0x19, 0x23, 0x3D);
            bgStopMid.Color = Color.FromRgb(0x0D, 0x12, 0x24);
            bgStopOuter.Color = Color.FromRgb(0x06, 0x08, 0x11);

            // Subtle atmospheric rim tint hugging the planet limb from fogColor.
            var fog = ToHdrColor(settings.FogColor, 1.0, minFloor: 0.0, maxCap: 1.0);
            var haloTint = BlendColor(Color.FromRgb(0x5C, 0xC4, 0xFF), fog, 0.55);
            haloStop0.Color = Color.FromArgb(0x00, haloTint.R, haloTint.G, haloTint.B);
            haloStop1.Color = Color.FromArgb(0x00, haloTint.R, haloTint.G, haloTint.B);
            haloStop2.Color = Color.FromArgb(0x42, haloTint.R, haloTint.G, haloTint.B);
            haloStop3.Color = Color.FromArgb(0x00, haloTint.R, haloTint.G, haloTint.B);
            RequestRender();
        }

        private static Color BlendColor(Color a, Color b, double t)
        {
            double inv = 1.0 - t;
            return Color.FromRgb(
                (byte)Math.Clamp((int)Math.Round(a.R * inv + b.R * t), 0, 255),
                (byte)Math.Clamp((int)Math.Round(a.G * inv + b.G * t), 0, 255),
                (byte)Math.Clamp((int)Math.Round(a.B * inv + b.B * t), 0, 255));
        }

        private void BuildGlobe(string seedKey)
        {
            const int texW = 768;
            const int texH = 384;
            var bgra = EarthTextureGenerator.GeneratePlanetBgra(seedKey, width: texW, height: texH);
            var data = BitmapSource.Create(texW, texH, 96, 96, PixelFormats.Bgra32, null, bgra, texW * 4);
            data.Freeze();
            _lastProceduralPlanetBitmap = data;
            _viewModel?.SeedBasePlanetTexture(bgra, data);

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dRenderer.SetGlobeProcedural(bgra, texW, texH, GlobeRadius);
                RequestRender();
                return;
            }

            var meshData = EarthGeometryHelper.BuildSphereMeshData(GlobeRadius, lonSegments: 72, latSegments: 36);

            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection(meshData.Positions),
                Normals = new Vector3DCollection(meshData.Normals),
                TextureCoordinates = new PointCollection(meshData.TextureCoordinates),
                TriangleIndices = new Int32Collection(meshData.TriangleIndices)
            };
            mesh.Freeze();

            var brush = new ImageBrush(data)
            {
                TileMode = TileMode.None,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1)
            };
            brush.Freeze();

            _globeDiffuseMaterial = new DiffuseMaterial(brush);
            var material = new MaterialGroup();
            material.Children.Add(_globeDiffuseMaterial);
            material.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(48, 175, 220, 255)), 22));

            _proceduralGlobeModel = new GeometryModel3D(mesh, material) { BackMaterial = null };
            globeVisual.Content = _proceduralGlobeModel;
            RequestRender();
        }

        private void RebuildBackdropModel()
        {
            _backdropAnimatedMaterials.Clear();
            if (_viewModel == null) return;
            var assets = _viewModel.LoadedBackdropAssets;
            var lights = _viewModel.LoadedBackdropSpriteLights;
            if (!_viewModel.ShowBackground || (assets.Count == 0 && lights.Count == 0))
            {
                backdropVisual.Content = null;
                _d3dRenderer?.SetBackdropAssets([], null);
                starfieldCanvas.Opacity = 1.0;
                RequestRender();
                return;
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dRenderer.SetBackdropAssets(assets, lights, _viewModel.LoadedBackdropSpriteLightFalloffs, _viewModel.LoadedBackdropOffset);
                starfieldCanvas.Opacity = 0.2;
                RequestRender();
                return;
            }

            // Compute a shared bounding sphere so multi-mesh backgrounds keep their relative layout.
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            foreach (var asset in assets)
            {
                var c = asset.BoundsCenter;
                double r = Math.Max(1e-5, asset.BoundsRadius);
                if (c.X - r < minX) minX = c.X - r;
                if (c.Y - r < minY) minY = c.Y - r;
                if (c.Z - r < minZ) minZ = c.Z - r;
                if (c.X + r > maxX) maxX = c.X + r;
                if (c.Y + r > maxY) maxY = c.Y + r;
                if (c.Z + r > maxZ) maxZ = c.Z + r;
            }

            // Normalize the room upright (+90 deg CCW around +Z) and scale generously so the
            // camera stays cleanly inside the backdrop with no edge gaps.
            var center = new Point3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
            double maxExtent = Math.Max(1e-5, new Vector3D(maxX - minX, maxY - minY, maxZ - minZ).Length * 0.5);
            double scale = 56.0 / maxExtent;

            var group = new Model3DGroup();
            foreach (var asset in assets)
            {
                var model = LbpCommonMeshes.BuildModelGroupUnscaled(asset, Color.FromRgb(40, 48, 72), _backdropAnimatedMaterials);
                group.Children.Add(model);
            }

            var meshNormalize = new Transform3DGroup();
            meshNormalize.Children.Add(new TranslateTransform3D(-center.X, -center.Y, -center.Z));
            meshNormalize.Children.Add(new ScaleTransform3D(scale, scale, scale));
            // LBP world/backdrop meshes are already Y-up with the stage facing +Z (back wall toward -Z).
            // No axis rotation needed.
            meshNormalize.Freeze();
            group.Transform = meshNormalize;

            // Attach a camera-locked transform so the background stays fixed while only the Earth rotates.
            _backdropCameraTransform = new MatrixTransform3D(Matrix3D.Identity);
            backdropVisual.Transform = _backdropCameraTransform;
            backdropVisual.Content = group;
            starfieldCanvas.Opacity = 0.2;
            UpdateBackdropCameraTransform(earthCamera.Position, earthCamera.LookDirection, earthCamera.UpDirection);
            RequestRender();
        }

        private void UpdateBackdropCameraTransform(Point3D camPos, Vector3D camLook, Vector3D camUpHint)
        {
            if (_useD3D11) return;
            var forward = camLook;
            if (forward.LengthSquared < 1e-10) return;
            forward.Normalize();

            var right = Vector3D.CrossProduct(forward, camUpHint);
            if (right.LengthSquared < 1e-10)
                right = new Vector3D(1, 0, 0);
            else
                right.Normalize();

            var up = Vector3D.CrossProduct(right, forward);
            up.Normalize();

            // Keep both the backdrop and the scene lighting locked to the camera basis so rotating
            // the Earth orbits the globe under fixed lights without shifting lighting on the background.
            var back = -forward;
            var basis = new Matrix3D(
                right.X, right.Y, right.Z, 0,
                up.X, up.Y, up.Z, 0,
                back.X, back.Y, back.Z, 0,
                0, 0, 0, 1);

            _lightsCameraTransform.Matrix = basis;
            if (_backdropCameraTransform != null)
                _backdropCameraTransform.Matrix = basis;
            if (_moonCameraTransform != null)
                _moonCameraTransform.Matrix = basis;
        }

        private void RebuildGlobeModel()
        {
            _globeAnimatedMaterials.Clear();
            if (_useD3D11 && _d3dRenderer != null)
            {
                if (_viewModel is { ShowLayers: true, RealEarthAsset: not null })
                {
                    _d3dRenderer.SetGlobeAsset(_viewModel.RealEarthAsset, GlobeRadius, _viewModel.RealEarthEditorColor);
                }
                else if (_viewModel?.BasePlanetBgra is { Length: > 0 } rawBgra && !_viewModel.ShowStickers)
                {
                    _d3dRenderer.SetGlobeProcedural(rawBgra, _viewModel.BasePlanetWidth, _viewModel.BasePlanetHeight, GlobeRadius);
                }
                else if (_lastProceduralPlanetBitmap != null)
                {
                    _d3dRenderer.SetGlobeProcedural(_lastProceduralPlanetBitmap, GlobeRadius);
                }
                else if (_viewModel?.BasePlanetBgra is { Length: > 0 } fallbackBgra)
                {
                    _d3dRenderer.SetGlobeProcedural(fallbackBgra, _viewModel.BasePlanetWidth, _viewModel.BasePlanetHeight, GlobeRadius);
                }

                RebuildStickerOverlay();
                RebuildDecorations();
                RebuildPolaroid();
                RebuildBadges();
                RequestRender();
                return;
            }

            if (_viewModel is { ShowLayers: true, RealEarthAsset: not null })
            {
                globeVisual.Content = LbpCommonMeshes.BuildModelGroup(
                    _viewModel.RealEarthAsset,
                    GlobeRadius,
                    Color.FromRgb(64, 128, 176),
                    animatedBindings: _globeAnimatedMaterials);
            }
            else if (_proceduralGlobeModel != null)
            {
                globeVisual.Content = _proceduralGlobeModel;
            }

            RebuildStickerOverlay();
            RebuildDecorations();
            RebuildPolaroid();
            RebuildBadges();
            RequestRender();
        }

        private void RebuildStickerOverlay()
        {
            if (_viewModel == null || !_viewModel.ShowStickers ||
                !_viewModel.ShowLayers ||
                _viewModel.RealEarthAsset == null)
            {
                earthStickersVisual.Content = null;
                _d3dRenderer?.SetStickerOverlay((BitmapSource?)null);
                RequestRender();
                return;
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                if (_viewModel.EarthStickerBakePayload is { } bake)
                {
                    int applied = _d3dRenderer.SetStickerOverlayFromDecals(bake.Decals, bake.StickerCache, bake.UvBounds);
                    _viewModel.ReportEarthStickersApplied(applied);
                    RequestRender();
                    return;
                }
                if (_viewModel.StickerOverlayBitmap != null)
                {
                    _d3dRenderer.SetStickerOverlay(_viewModel.StickerOverlayBitmap);
                    RequestRender();
                    return;
                }
                _d3dRenderer.SetStickerOverlay((BitmapSource?)null);
                RequestRender();
                return;
            }

            if (_viewModel.StickerOverlayBitmap == null)
            {
                earthStickersVisual.Content = null;
                RequestRender();
                return;
            }

            earthStickersVisual.Content = LbpCommonMeshes.BuildStickerOverlayGroup(
                _viewModel.RealEarthAsset,
                _viewModel.StickerOverlayBitmap,
                GlobeRadius,
                normalLiftWorldUnits: 2.5);
            RequestRender();
        }

        private void RebuildMoonModel()
        {
            _moonAnimatedMaterials.Clear();
            if (_viewModel == null || !_viewModel.ShowMoon || _viewModel.RealMoonAsset == null)
            {
                moonVisual.Content = null;
                _d3dRenderer?.SetMoonAsset(null);
                RequestRender();
                return;
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dRenderer.SetMoonAsset(_viewModel.RealMoonAsset, targetRadius: MoonRadius, editorColorArgb: _viewModel.RealMoonEditorColor);
                RebuildMoonStickerOverlay();
                RebuildMoonDecorations();
                RequestRender();
                return;
            }

            var moonModel = LbpCommonMeshes.BuildModelGroup(
                _viewModel.RealMoonAsset,
                targetRadius: MoonRadius,
                Color.FromRgb(180, 186, 198),
                animatedBindings: _moonAnimatedMaterials);
            var wrapper = new Model3DGroup
            {
                Transform = new TranslateTransform3D(2.519, 0.085, -2.104)
            };
            wrapper.Children.Add(moonModel);
            _moonCameraTransform = new MatrixTransform3D(_lightsCameraTransform.Matrix);
            moonVisual.Transform = _moonCameraTransform;
            moonVisual.Content = wrapper;
            RequestRender();
        }

        private void RebuildMoonStickerOverlay()
        {
            if (!_useD3D11 || _d3dRenderer == null) return;
            if (_viewModel == null || !_viewModel.ShowStickers ||
                !_viewModel.ShowMoon ||
                _viewModel.RealMoonAsset == null)
            {
                _d3dRenderer.SetMoonStickerOverlay((BitmapSource?)null);
                RequestRender();
                return;
            }

            if (_viewModel.MoonStickerBakePayload is { } bake)
            {
                _d3dRenderer.SetMoonStickerOverlayFromDecals(bake.Decals, bake.StickerCache, bake.UvBounds);
                RequestRender();
                return;
            }

            _d3dRenderer.SetMoonStickerOverlay(_viewModel.MoonStickerOverlayBitmap);
            RequestRender();
        }

        private void RebuildMoonDecorations()
        {
            if (!_useD3D11 || _d3dRenderer == null) return;
            if (_viewModel == null || !_viewModel.ShowDecorations ||
                !_viewModel.ShowMoon ||
                _viewModel.RealMoonAsset == null ||
                _viewModel.LoadedMoonDecorations.Count == 0)
            {
                _d3dRenderer.SetMoonDecorations([], null);
                RequestRender();
                return;
            }

            _d3dRenderer.SetMoonDecorations(_viewModel.LoadedMoonDecorations, _viewModel.RealMoonAsset, moonRadius: MoonRadius);
            RequestRender();
        }

        private void RebuildDecorations()
        {
            _decorAnimatedMaterials.Clear();
            if (_viewModel == null || !_viewModel.ShowDecorations || _viewModel.LoadedDecorations.Count == 0)
            {
                decorationsVisual.Content = null;
                _d3dRenderer?.SetDecorations([], null, false, GlobeRadius);
                RequestRender();
                return;
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dRenderer.SetDecorations(
                    _viewModel.LoadedDecorations,
                    _viewModel.RealEarthAsset,
                    _viewModel.ShowLayers,
                    GlobeRadius);
                RequestRender();
                return;
            }

            var group = new Model3DGroup();
            var decors = _viewModel.LoadedDecorations;
            var earthAsset = _viewModel.RealEarthAsset;

            if (earthAsset != null && _viewModel.ShowLayers)
            {
                // Exact LBP parity: place each decoration mesh's bind-pose vertices into earth2's
                // skinned root-locator space using its 4x4 Offset matrix multiplied by its parentBone
                // local pose (cloth_earth_land / cloth_earth_sea), sharing earth2's center+scale transform.
                foreach (var d in decors)
                {
                    var decorModel = LbpCommonMeshes.BuildModelGroupUnscaled(d.Asset, Color.FromRgb(200, 210, 226), _decorAnimatedMaterials);
                    var parentBonePose = LbpCommonMeshes.GetBoneLocalPose(earthAsset, d.Info.ParentBone);
                    var decorMatrix = LbpCommonMeshes.BuildDecorationMatrix(d.Asset, d.Info.Offset, parentBonePose);
                    var offsetXform = new MatrixTransform3D(decorMatrix);
                    offsetXform.Freeze();
                    decorModel.Transform = offsetXform;
                    group.Children.Add(decorModel);
                }

                double earthScale = GlobeRadius / Math.Max(1e-5, earthAsset.BoundsRadius);
                var earthXform = new Transform3DGroup();
                earthXform.Children.Add(new TranslateTransform3D(-earthAsset.BoundsCenter.X, -earthAsset.BoundsCenter.Y, -earthAsset.BoundsCenter.Z));
                earthXform.Children.Add(new ScaleTransform3D(earthScale, earthScale, earthScale));
                earthXform.Freeze();
                group.Transform = earthXform;
            }
            else
            {
                // Procedural fallback: orient each decoration outward using its Offset rotation direction.
                for (int i = 0; i < decors.Count; i++)
                {
                    var d = decors[i];
                    var m = d.Info.Offset;
                    var dir = new Vector3D(m.OffsetX, m.OffsetY, m.OffsetZ);
                    if (dir.LengthSquared < 1e-6)
                    {
                        int fallbackIdx = d.Info.ParentTriVert >= 0 ? d.Info.ParentTriVert : i;
                        dir = EarthGeometryHelper.GetCraterNormal(fallbackIdx, 1);
                    }
                    else
                    {
                        dir.Normalize();
                    }

                    EarthGeometryHelper.ComputeTangentBasis(dir, out var right, out var up);
                    var surfacePt = new Point3D(dir.X * GlobeRadius, dir.Y * GlobeRadius, dir.Z * GlobeRadius);
                    double targetRadius = Math.Clamp(0.14 * d.Info.DecorationScale, 0.06, 0.42);

                    var model = LbpCommonMeshes.BuildModelGroup(d.Asset, targetRadius, Color.FromRgb(200, 210, 226), preservePivot: true, animatedBindings: _decorAnimatedMaterials);
                    var wrapper = new Model3DGroup
                    {
                        Transform = LbpCommonMeshes.BuildSurfacePlacementTransform(
                            surfacePt, dir, right, up, d.Info.DecorationAngle, uniformScale: 1.0, reversed: d.Info.Reversed, localNegYOutward: true)
                    };
                    wrapper.Children.Add(model);
                    group.Children.Add(wrapper);
                }
            }

            decorationsVisual.Content = group;
            RequestRender();
        }

        private void OnPlanetTextureUpdated(System.Windows.Media.Imaging.BitmapSource bitmap)
        {
            _lastProceduralPlanetBitmap = bitmap;
            if (_useD3D11 && _d3dRenderer != null)
            {
                if (!_d3dRenderer.UsesRealEarthStickers && !_d3dRenderer.HasGlobeDraws)
                {
                    if (_viewModel?.BasePlanetBgra is { Length: > 0 } rawBgra && !_viewModel.ShowStickers)
                        _d3dRenderer.SetGlobeProcedural(rawBgra, _viewModel.BasePlanetWidth, _viewModel.BasePlanetHeight, GlobeRadius);
                    else
                        _d3dRenderer.SetGlobeProcedural(bitmap, GlobeRadius);
                }
                else
                {
                    _d3dRenderer.UpdateProceduralGlobeTexture(bitmap);
                }
                RequestRender();
                return;
            }
            if (_globeDiffuseMaterial == null)
            {
                RequestRender();
                return;
            }
            var brush = new ImageBrush(bitmap)
            {
                TileMode = TileMode.None,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1)
            };
            brush.Freeze();
            _globeDiffuseMaterial.Brush = brush;
            RequestRender();
        }

        private void RebuildBadges()
        {
            RebuildPolaroid();
            _hitTargets.Clear();
            _slotVisuals.Clear();
            _slotNormals.Clear();
            _hoveredBadge = null;
            _selectedBadge = null;
            hoverTooltip.Visibility = Visibility.Collapsed;

            var group = new Model3DGroup();
            if (_viewModel == null) return;
            var earthAsset = _viewModel.ShowLayers ? _viewModel.RealEarthAsset : null;
            Func<Vector3D, double>? surfaceSampler = earthAsset != null
                ? dir => LbpCommonMeshes.SampleSurfaceRadius(earthAsset, dir, GlobeRadius)
                : null;
            Vector3D? polaroidNormal = _viewModel.ShowAvatar ? GetPolaroidUnitNormal() : null;
            double polaroidAvoidAng = _viewModel.ShowAvatar ? (0.36 / Math.Max(0.2, GlobeRadius)) : 0.0;
            var resolved = EarthGeometryHelper.ResolveSlotPositions(
                _viewModel.VisibleSlots,
                _viewModel.ProjectionMode,
                GlobeRadius,
                surfaceSampler,
                _viewModel.ShowPins,
                avoidNormal: polaroidNormal,
                avoidAngularRadius: polaroidAvoidAng);

            if (_useD3D11 && _d3dRenderer != null)
            {
                _d3dSlotHandles.Clear();
                _d3dHoveredBadge = null;
                _d3dSelectedBadge = null;

                var handles = _d3dRenderer.SetBadges(
                    resolved,
                    _viewModel.ShowPins,
                    _viewModel.UseAuthenticBadges,
                    _viewModel.LevelBadgeAsset,
                    _viewModel.AdventureBadgeAsset,
                    GetBadgeFrameColor,
                    _viewModel.SelectedSlot);

                foreach (var h in handles)
                {
                    _slotNormals[h.Slot] = h.UnitNormal;
                    _d3dSlotHandles[h.Slot] = h;
                    if (_viewModel.SelectedSlot == h.Slot)
                        _d3dSelectedBadge = h;
                }
                RequestRender();
                return;
            }

            var stalkMaterial = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(220, 210, 224, 248)));
            stalkMaterial.Freeze();

            foreach (var badge in resolved)
            {
                var slot = badge.Slot;
                _slotNormals[slot] = badge.UnitNormal;

                if (_viewModel.ShowPins)
                {
                    var stalkTop = badge.BadgeCenter - badge.UnitNormal * 0.012;
                    var stalkMesh = EarthGeometryHelper.BuildPinStalk(badge.SurfacePoint, stalkTop, badge.Right, badge.Up);
                    group.Children.Add(new GeometryModel3D(stalkMesh, stalkMaterial));
                }

                // Circular border ring sits slightly behind the icon disc to avoid Z-fighting.
                bool isMmPick = slot.Level.IsMmPick;
                double borderPad = badge.HalfWidth * (isMmPick ? 0.06 : 0.14);
                var frameCenter = badge.BadgeCenter - badge.UnitNormal * (isMmPick ? badge.HalfWidth * 0.032 : 0.006);

                if (isMmPick)
                {
                    var (ribbonMesh, innerRimMesh) = EarthGeometryHelper.BuildPleatedRosette(
                        badge.BadgeCenter,
                        badge.UnitNormal,
                        badge.Right,
                        badge.Up,
                        badge.HalfWidth,
                        pleats: 26);

                    var ribbonMat = new MaterialGroup();
                    ribbonMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(158, 28, 107))));
                    ribbonMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(36, 5, 26))));
                    ribbonMat.Freeze();
                    group.Children.Add(new GeometryModel3D(ribbonMesh, ribbonMat) { BackMaterial = ribbonMat });

                    var rimMat = new MaterialGroup();
                    rimMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(209, 56, 199))));
                    rimMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(115, 20, 107))));
                    rimMat.Freeze();
                    group.Children.Add(new GeometryModel3D(innerRimMesh, rimMat) { BackMaterial = rimMat });
                }

                Color frameColor = GetBadgeFrameColor(slot);

                if (_viewModel.UseAuthenticBadges && !isMmPick)
                {
                    var badgeAsset = slot.IsAdventurePlanet
                        ? (_viewModel.AdventureBadgeAsset ?? _viewModel.LevelBadgeAsset)
                        : _viewModel.LevelBadgeAsset;

                    if (badgeAsset != null)
                    {
                        var backingGroup = LbpCommonMeshes.BuildModelGroup(badgeAsset, badge.HalfWidth * 1.28, frameColor);
                        var backingCenter = badge.BadgeCenter - badge.UnitNormal * 0.025;
                        // LBP badge meshes (16006 / 642431) face local -Y outward, matching LBP decoration orientation.
                        var backingWrapper = new Model3DGroup
                        {
                            Transform = LbpCommonMeshes.BuildSurfacePlacementTransform(
                                backingCenter, badge.UnitNormal, badge.Right, badge.Up, localNegYOutward: true)
                        };
                        backingWrapper.Children.Add(backingGroup);
                        group.Children.Add(backingWrapper);
                    }
                }

                var frameMesh = EarthGeometryHelper.BuildOrientedDisc(
                    frameCenter,
                    badge.UnitNormal,
                    badge.Right,
                    badge.Up,
                    badge.HalfWidth + borderPad,
                    segments: 32);

                var frameDiffuse = new DiffuseMaterial(new SolidColorBrush(frameColor));
                var frameEmissive = new EmissiveMaterial(new SolidColorBrush(ScaleColor(frameColor, 0.35)));
                var frameMaterial = new MaterialGroup();
                frameMaterial.Children.Add(frameDiffuse);
                frameMaterial.Children.Add(frameEmissive);

                var frameModel = new GeometryModel3D(frameMesh, frameMaterial)
                {
                    BackMaterial = frameMaterial
                };
                group.Children.Add(frameModel);

                // Circular icon face disc (matches LevelIconBadge circular styling)
                var iconMesh = EarthGeometryHelper.BuildOrientedDisc(
                    badge.BadgeCenter,
                    badge.UnitNormal,
                    badge.Right,
                    badge.Up,
                    badge.HalfWidth,
                    segments: 32);

                var iconDiffuse = new DiffuseMaterial(CreateFaceBrush(slot, frameColor));
                var iconEmissive = new EmissiveMaterial(CreateFaceEmissiveBrush(slot));
                var iconMaterial = new MaterialGroup();
                iconMaterial.Children.Add(iconDiffuse);
                iconMaterial.Children.Add(iconEmissive);

                var iconModel = new GeometryModel3D(iconMesh, iconMaterial)
                {
                    BackMaterial = null
                };
                group.Children.Add(iconModel);

                var refs = new BadgeVisualRefs
                {
                    Slot = slot,
                    UnitNormal = badge.UnitNormal,
                    FrameModel = frameModel,
                    IconModel = iconModel,
                    FrameMaterial = frameMaterial,
                    FrameDiffuse = frameDiffuse,
                    FrameEmissive = frameEmissive,
                    IconDiffuse = iconDiffuse,
                    IconEmissive = iconEmissive,
                    BaseFrameColor = frameColor
                };

                _hitTargets[frameModel] = refs;
                _hitTargets[iconModel] = refs;
                _slotVisuals[slot] = refs;

                if (_viewModel.SelectedSlot == slot)
                {
                    _selectedBadge = refs;
                    ApplyBadgeHighlight(refs, isSelected: true, isHovered: false);
                }
            }

            badgesVisual.Content = group;
            RequestRender();
        }

        private void OnSlotIconUpdated(EarthSlotItem slot)
        {
            if (_useD3D11 && _d3dRenderer != null)
            {
                if (_d3dSlotHandles.TryGetValue(slot, out var handle))
                    _d3dRenderer.UpdateBadgeIcon(handle);
                RequestRender();
                return;
            }

            if (!_slotVisuals.TryGetValue(slot, out var refs))
            {
                RequestRender();
                return;
            }

            var brush = CreateFaceBrush(slot, refs.BaseFrameColor);
            refs.IconDiffuse.Brush = brush;
            refs.IconEmissive.Brush = CreateFaceEmissiveBrush(slot);
            RequestRender();
        }

        private void OnViewModelSelectionChanged(EarthSlotItem? slot)
        {
            if (_useD3D11 && _d3dRenderer != null)
            {
                if (_d3dSelectedBadge != null)
                {
                    _d3dRenderer.ApplyBadgeHighlight(_d3dSelectedBadge, isSelected: false, isHovered: _d3dHoveredBadge == _d3dSelectedBadge);
                    _d3dSelectedBadge = null;
                }

                if (slot != null && _d3dSlotHandles.TryGetValue(slot, out var handle))
                {
                    _d3dSelectedBadge = handle;
                    _d3dRenderer.ApplyBadgeHighlight(handle, isSelected: true, isHovered: _d3dHoveredBadge == handle);

                    if (!_suppressAutoFocusOnce && !_isDragging)
                        FocusOnNormal(handle.UnitNormal);
                }

                _suppressAutoFocusOnce = false;
                RequestRender();
                return;
            }

            if (_selectedBadge != null)
            {
                ApplyBadgeHighlight(_selectedBadge, isSelected: false, isHovered: _hoveredBadge == _selectedBadge);
                _selectedBadge = null;
            }

            if (slot != null && _slotVisuals.TryGetValue(slot, out var refs))
            {
                _selectedBadge = refs;
                ApplyBadgeHighlight(refs, isSelected: true, isHovered: _hoveredBadge == refs);

                if (!_suppressAutoFocusOnce && !_isDragging)
                {
                    FocusOnNormal(refs.UnitNormal);
                }
            }

            _suppressAutoFocusOnce = false;
            RequestRender();
        }

        private void FocusOnNormal(Vector3D normal)
        {
            var (yaw, pitch) = EarthGeometryHelper.VectorToYawPitch(normal);
            _targetYaw = yaw;
            _targetPitch = pitch;
            _isFocusingCamera = true;
            RequestRender();
        }

        private void ApplyBadgeHighlight(BadgeVisualRefs refs, bool isSelected, bool isHovered)
        {
            if (isSelected)
            {
                refs.FrameDiffuse.Brush = new SolidColorBrush(Colors.White);
                refs.FrameEmissive.Brush = new SolidColorBrush(Color.FromRgb(255, 224, 102));
            }
            else if (isHovered)
            {
                refs.FrameDiffuse.Brush = new SolidColorBrush(Color.FromRgb(220, 245, 255));
                refs.FrameEmissive.Brush = new SolidColorBrush(ScaleColor(refs.BaseFrameColor, 0.72));
            }
            else
            {
                refs.FrameDiffuse.Brush = new SolidColorBrush(refs.BaseFrameColor);
                refs.FrameEmissive.Brush = new SolidColorBrush(ScaleColor(refs.BaseFrameColor, 0.35));
            }
        }

        private static Brush CreateFaceBrush(EarthSlotItem slot, Color fallbackColor)
        {
            if (slot.Level.IsLocked)
            {
                var lockedBmp = LbpArchiveToolkit.Rendering.EarthD3D11Renderer.CreateBadgeIconBitmap(
                    slot.IconSource as ImageSource, isLocked: true, fallbackColor);
                var lockedBrush = new ImageBrush(lockedBmp) { Stretch = Stretch.UniformToFill };
                lockedBrush.Freeze();
                return lockedBrush;
            }

            if (slot.IconSource is ImageSource img)
            {
                var ib = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
                ib.Freeze();
                return ib;
            }

            var placeholder = new SolidColorBrush(ScaleColor(fallbackColor, 0.55));
            placeholder.Freeze();
            return placeholder;
        }

        private static Brush CreateFaceEmissiveBrush(EarthSlotItem slot)
        {
            if (slot.Level.IsLocked)
            {
                var lockedBmp = LbpArchiveToolkit.Rendering.EarthD3D11Renderer.CreateBadgeIconBitmap(
                    slot.IconSource as ImageSource, isLocked: true, Color.FromRgb(42, 50, 72));
                var lockedBrush = new ImageBrush(lockedBmp) { Stretch = Stretch.UniformToFill, Opacity = 0.42 };
                lockedBrush.Freeze();
                return lockedBrush;
            }

            if (slot.IconSource is ImageSource img)
            {
                var ib = new ImageBrush(img) { Stretch = Stretch.UniformToFill, Opacity = 0.42 };
                ib.Freeze();
                return ib;
            }

            var dim = new SolidColorBrush(Color.FromRgb(18, 22, 34));
            dim.Freeze();
            return dim;
        }

        private static Color GetBadgeFrameColor(EarthSlotItem slot)
        {
            if (slot.IsAdventurePlanet)
                return Color.FromRgb(255, 212, 71); // Gold
            if (slot.Level.IsMmPick)
                return Color.FromRgb(208, 62, 198); // Rosette inner rim magenta

            return slot.GameVersion switch
            {
                1 => Color.FromRgb(255, 152, 56), // LBP1 Orange
                2 => Color.FromRgb(53, 198, 255), // LBP2 Cyan
                3 => Color.FromRgb(255, 92, 168), // LBP3 Pink
                _ => Color.FromRgb(190, 200, 220)
            };
        }

        private static Color ScaleColor(Color c, double factor) => Color.FromRgb(
            (byte)Math.Clamp((int)(c.R * factor), 0, 255),
            (byte)Math.Clamp((int)(c.G * factor), 0, 255),
            (byte)Math.Clamp((int)(c.B * factor), 0, 255));

        private void ApplyCamera()
        {
            var (pos, look, up) = EarthGeometryHelper.BuildOrbitCamera(_yaw, _pitch, _distance);
            earthCamera.Position = pos;
            earthCamera.LookDirection = look;
            earthCamera.UpDirection = up;
            UpdateBackdropCameraTransform(pos, look, up);
            UpdateAtmosphereHalo();
            RequestRender();
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (e is RenderingEventArgs re)
            {
                if (re.RenderingTime == _lastWpfRenderingTime)
                    return;
                _lastWpfRenderingTime = re.RenderingTime;
            }

            double now = _renderClock.Elapsed.TotalSeconds;
            double dt = Math.Clamp(now - _lastRenderTime, 0.0, 0.05);
            _lastRenderTime = now;

            if (!NeedsContinuousRenderLoop() && !_needsRender)
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderLoopAttached = false;
                return;
            }

            if ((IsHostMinimized || !_isActive))
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderLoopAttached = false;
                return;
            }

            bool dirty = false;

            if (_isFocusingCamera && !_isDragging)
            {
                double dYaw = EarthGeometryHelper.ShortestAngleDelta(_yaw, _targetYaw);
                double dPitch = _targetPitch - _pitch;
                double lerp = 1.0 - Math.Exp(-7.5 * dt);

                _yaw += dYaw * lerp;
                _pitch = EarthGeometryHelper.ClampPitch(_pitch + dPitch * lerp);
                dirty = true;

                if (Math.Abs(dYaw) < 0.002 && Math.Abs(dPitch) < 0.002)
                {
                    _yaw = _targetYaw;
                    _pitch = _targetPitch;
                    _isFocusingCamera = false;
                }
            }
            else if (_viewModel?.AutoRotate == true && !_isDragging && _hoveredBadge == null && _d3dHoveredBadge == null)
            {
                _yaw += dt * 0.14;
                dirty = true;
            }

            if (dirty)
            {
                ApplyCamera();
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                if (_d3dRenderer.SurfaceImage.IsFrontBufferAvailable)
                {
                    if (_d3dNeedsResize)
                        EnsureD3D11Size();
                    try
                    {
                        _d3dRenderer.Render(
                            earthCamera.Position,
                            earthCamera.LookDirection,
                            earthCamera.UpDirection,
                            earthCamera.FieldOfView,
                            earthCamera.NearPlaneDistance,
                            earthCamera.FarPlaneDistance,
                            now);
                        _needsRender = false;
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("EarthViewportControl.D3D11Render (falling back to WPF Viewport3D)", ex);
                        _d3dRenderer.SurfaceImage.IsFrontBufferAvailableChanged -= OnD3DFrontBufferAvailableChanged;
                        _d3dRenderer.Dispose();
                        _d3dRenderer = null;
                        _useD3D11 = false;
                        if (_viewModel != null) _viewModel.PreferDirect3DStickerAtlas = false;
                        d3dViewportImage.Visibility = Visibility.Collapsed;
                        earthViewport.Visibility = Visibility.Visible;
                        atmosphereHalo.Visibility = Visibility.Visible;
                        _needsRender = true;
                        if (_viewModel != null) BuildGlobe(_viewModel.CreatorHandle);
                        RebuildGlobeModel();
                        RebuildMoonModel();
                        RebuildBackdropModel();
                        ApplyPlanetLighting();
                    }
                }
            }
            else
            {
                UpdateAnimatedMaterials(now);
                _needsRender = false;
            }

            if ((!NeedsContinuousRenderLoop() && !_needsRender) ||
                (IsHostMinimized || !_isActive) ||
                (_useD3D11 && _d3dRenderer != null && !_d3dRenderer.SurfaceImage.IsFrontBufferAvailable))
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderLoopAttached = false;
            }
        }

        private void UpdateAnimatedMaterials(double timeSeconds)
        {
            if (_globeAnimatedMaterials.Count == 0 &&
                _moonAnimatedMaterials.Count == 0 &&
                _decorAnimatedMaterials.Count == 0 &&
                _backdropAnimatedMaterials.Count == 0)
            {
                return;
            }

            static void Apply(List<LbpCommonMeshes.AnimatedMaterialBinding> bindings, double t)
            {
                for (int i = 0; i < bindings.Count; i++)
                {
                    var b = bindings[i];
                    var sample = b.Material.SampleAnimation(t, b.BaseUvScaleX, b.BaseUvScaleY);
                    if (sample.HasUv && b.DiffuseBrush != null)
                    {
                        b.DiffuseBrush.Viewport = new Rect(
                            sample.ViewportX,
                            sample.ViewportY,
                            Math.Max(0.01, sample.ViewportW),
                            Math.Max(0.01, sample.ViewportH));
                    }
                    if (sample.HasColor && b.EmissiveBrush != null)
                    {
                        b.EmissiveBrush.Color = Color.FromRgb(sample.ColorR, sample.ColorG, sample.ColorB);
                    }
                }
            }

            Apply(_globeAnimatedMaterials, timeSeconds);
            Apply(_moonAnimatedMaterials, timeSeconds);
            Apply(_decorAnimatedMaterials, timeSeconds);
            Apply(_backdropAnimatedMaterials, timeSeconds);
        }

        private BadgeVisualRefs? HitTestBadge(Point pos)
        {
            BadgeVisualRefs? hit = null;
            VisualTreeHelper.HitTest(
                earthViewport,
                null,
                result =>
                {
                    if (result is RayMeshGeometry3DHitTestResult meshHit &&
                        meshHit.ModelHit is GeometryModel3D gm)
                    {
                        if (_hitTargets.TryGetValue(gm, out var refs))
                        {
                            hit = refs;
                        }
                        // Stop at the closest hit (including the globe itself) so back-side
                        // badges behind the planet cannot be clicked through the Earth.
                        return HitTestResultBehavior.Stop;
                    }
                    return HitTestResultBehavior.Continue;
                },
                new PointHitTestParameters(pos));
            return hit;
        }

        private bool HitTestPolaroidWpf(Point pos)
        {
            if (_polaroidModels.Count == 0) return false;
            bool hitPolaroid = false;
            VisualTreeHelper.HitTest(
                earthViewport,
                null,
                result =>
                {
                    if (result is RayMeshGeometry3DHitTestResult meshHit && meshHit.ModelHit is GeometryModel3D gm)
                    {
                        hitPolaroid = _polaroidModels.Contains(gm);
                        return HitTestResultBehavior.Stop;
                    }
                    return HitTestResultBehavior.Continue;
                },
                new PointHitTestParameters(pos));
            return hitPolaroid;
        }

        private void PositionHoverTooltip(Point pos)
        {
            double left = Math.Min(pos.X + 16, Math.Max(8, viewportHost.ActualWidth - 260));
            double top = Math.Min(pos.Y + 16, Math.Max(8, viewportHost.ActualHeight - 56));
            hoverTooltip.Margin = new Thickness(left, top, 0, 0);
        }

        private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _isDragging = true;
            _dragMoved = false;
            _isFocusingCamera = false;
            _lastMousePos = e.GetPosition(viewportHost);
            _mouseDownPos = _lastMousePos;
            ((UIElement)sender).CaptureMouse();
            UpdateRenderLoopSubscription();
        }

        private void Viewport_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = e.GetPosition(viewportHost);

            if (_isDragging)
            {
                double dx = pos.X - _lastMousePos.X;
                double dy = pos.Y - _lastMousePos.Y;
                _lastMousePos = pos;

                if (!_dragMoved && (pos - _mouseDownPos).Length > 4.0)
                    _dragMoved = true;

                if (_dragMoved)
                {
                    _yaw -= dx * 0.0068;
                    _pitch = EarthGeometryHelper.ClampPitch(_pitch + dy * 0.0068);
                    ApplyCamera();
                }

                hoverTooltip.Visibility = Visibility.Collapsed;
                return;
            }

            if (_useD3D11 && _d3dRenderer != null)
            {
                var hit = _d3dRenderer.HitTestBadge(
                    pos,
                    viewportHost.ActualWidth,
                    viewportHost.ActualHeight,
                    earthCamera.Position,
                    earthCamera.LookDirection,
                    earthCamera.UpDirection,
                    earthCamera.FieldOfView);

                if (!ReferenceEquals(hit, _d3dHoveredBadge))
                {
                    if (_d3dHoveredBadge != null)
                        _d3dRenderer.ApplyBadgeHighlight(_d3dHoveredBadge, isSelected: _d3dSelectedBadge == _d3dHoveredBadge, isHovered: false);

                    _d3dHoveredBadge = hit;

                    if (_d3dHoveredBadge != null)
                    {
                        _isHoveringPolaroid = false;
                        _d3dRenderer.ApplyBadgeHighlight(_d3dHoveredBadge, isSelected: _d3dSelectedBadge == _d3dHoveredBadge, isHovered: true);
                        hoverTitle.Text = _d3dHoveredBadge.Slot.Level.LevelName ?? "Unnamed Level";
                        hoverMeta.Text = $"{_d3dHoveredBadge.Slot.GameLabel} · {_d3dHoveredBadge.Slot.StatsSummary}";
                        hoverTooltip.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        hoverTooltip.Visibility = Visibility.Collapsed;
                    }
                    RequestRender();
                    UpdateRenderLoopSubscription();
                }

                if (hit == null && _viewModel != null && _viewModel.ShowAvatar)
                {
                    bool hitPol = _d3dRenderer.HitTestPolaroid(
                        pos,
                        viewportHost.ActualWidth,
                        viewportHost.ActualHeight,
                        earthCamera.Position,
                        earthCamera.LookDirection,
                        earthCamera.UpDirection,
                        earthCamera.FieldOfView);
                    if (hitPol != _isHoveringPolaroid)
                    {
                        _isHoveringPolaroid = hitPol;
                        if (hitPol)
                        {
                            hoverTitle.Text = _viewModel.CreatorHandle;
                            hoverMeta.Text = "Creator · Click for details & actions";
                            hoverTooltip.Visibility = Visibility.Visible;
                        }
                        else if (_d3dHoveredBadge == null)
                        {
                            hoverTooltip.Visibility = Visibility.Collapsed;
                        }
                    }
                }
                else if (hit == null && _isHoveringPolaroid)
                {
                    _isHoveringPolaroid = false;
                    hoverTooltip.Visibility = Visibility.Collapsed;
                }

                if ((hit != null || _isHoveringPolaroid) && hoverTooltip.Visibility == Visibility.Visible)
                    PositionHoverTooltip(pos);
                return;
            }

            var badge = HitTestBadge(pos);
            if (!ReferenceEquals(badge, _hoveredBadge))
            {
                if (_hoveredBadge != null)
                {
                    ApplyBadgeHighlight(_hoveredBadge, isSelected: _selectedBadge == _hoveredBadge, isHovered: false);
                }

                _hoveredBadge = badge;

                if (_hoveredBadge != null)
                {
                    _isHoveringPolaroid = false;
                    ApplyBadgeHighlight(_hoveredBadge, isSelected: _selectedBadge == _hoveredBadge, isHovered: true);
                    hoverTitle.Text = _hoveredBadge.Slot.Level.LevelName ?? "Unnamed Level";
                    hoverMeta.Text = $"{_hoveredBadge.Slot.GameLabel} · {_hoveredBadge.Slot.StatsSummary}";
                    hoverTooltip.Visibility = Visibility.Visible;
                }
                else
                {
                    hoverTooltip.Visibility = Visibility.Collapsed;
                }
            }

            if (badge == null && _viewModel != null && _viewModel.ShowAvatar)
            {
                bool hitPol = HitTestPolaroidWpf(pos);
                if (hitPol != _isHoveringPolaroid)
                {
                    _isHoveringPolaroid = hitPol;
                    if (hitPol)
                    {
                        hoverTitle.Text = _viewModel.CreatorHandle;
                        hoverMeta.Text = "Creator · Click for details & actions";
                        hoverTooltip.Visibility = Visibility.Visible;
                    }
                    else if (_hoveredBadge == null)
                    {
                        hoverTooltip.Visibility = Visibility.Collapsed;
                    }
                }
            }
            else if (badge == null && _isHoveringPolaroid)
            {
                _isHoveringPolaroid = false;
                hoverTooltip.Visibility = Visibility.Collapsed;
            }

            if ((badge != null || _isHoveringPolaroid) && hoverTooltip.Visibility == Visibility.Visible)
                PositionHoverTooltip(pos);
        }

        private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            ((UIElement)sender).ReleaseMouseCapture();

            if (!_dragMoved)
            {
                var pos = e.GetPosition(viewportHost);
                if (_useD3D11 && _d3dRenderer != null)
                {
                    var hit = _d3dRenderer.HitTestBadge(
                        pos,
                        viewportHost.ActualWidth,
                        viewportHost.ActualHeight,
                        earthCamera.Position,
                        earthCamera.LookDirection,
                        earthCamera.UpDirection,
                        earthCamera.FieldOfView);
                    if (hit != null)
                    {
                        if (_viewModel == null) return;
                        if (!ReferenceEquals(_viewModel.SelectedSlot, hit.Slot))
                        {
                            _suppressAutoFocusOnce = true;
                            _viewModel.SelectedSlot = hit.Slot;
                        }
                        else if (_viewModel.IsCreatorSelected)
                        {
                            _viewModel.IsCreatorSelected = false;
                        }
                        BadgeClicked?.Invoke(hit.Slot);
                    }
                    else if (_viewModel != null && _viewModel.ShowAvatar &&
                             _d3dRenderer.HitTestPolaroid(pos, viewportHost.ActualWidth, viewportHost.ActualHeight,
                                 earthCamera.Position, earthCamera.LookDirection, earthCamera.UpDirection, earthCamera.FieldOfView))
                    {
                        _viewModel.SelectCreator();
                        PolaroidClicked?.Invoke();
                    }
                    RequestRender();
                    return;
                }

                var badge = HitTestBadge(pos);
                if (badge != null)
                {
                    if (_viewModel == null) return;
                    if (!ReferenceEquals(_viewModel.SelectedSlot, badge.Slot))
                    {
                        _suppressAutoFocusOnce = true;
                        _viewModel.SelectedSlot = badge.Slot;
                    }
                    else if (_viewModel.IsCreatorSelected)
                    {
                        _viewModel.IsCreatorSelected = false;
                    }
                    BadgeClicked?.Invoke(badge.Slot);
                }
                else if (_viewModel != null && _viewModel.ShowAvatar && HitTestPolaroidWpf(pos))
                {
                    _viewModel.SelectCreator();
                    PolaroidClicked?.Invoke();
                }
            }
            RequestRender();
        }

        private void Viewport_MouseLeave(object sender, MouseEventArgs e)
        {
            _isHoveringPolaroid = false;
            if (_useD3D11 && _d3dRenderer != null && _d3dHoveredBadge != null)
            {
                _d3dRenderer.ApplyBadgeHighlight(_d3dHoveredBadge, isSelected: _d3dSelectedBadge == _d3dHoveredBadge, isHovered: false);
                _d3dHoveredBadge = null;
                RequestRender();
                UpdateRenderLoopSubscription();
            }
            if (_hoveredBadge != null)
            {
                ApplyBadgeHighlight(_hoveredBadge, isSelected: _selectedBadge == _hoveredBadge, isHovered: false);
                _hoveredBadge = null;
                RequestRender();
                UpdateRenderLoopSubscription();
            }
            hoverTooltip.Visibility = Visibility.Collapsed;
        }

        private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double delta = -e.Delta * 0.0022;
            _distance = Math.Clamp(_distance + delta, MinDistance, MaxDistance);
            ApplyCamera();
        }

        private void ViewportContainer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double availW = e.NewSize.Width;
            double availH = e.NewSize.Height;
            if (availW <= 0 || availH <= 0) return;

            const double targetAspect = 16.0 / 9.0;
            double targetW, targetH;
            if (availW / availH > targetAspect)
            {
                targetH = availH;
                targetW = availH * targetAspect;
            }
            else
            {
                targetW = availW;
                targetH = availW / targetAspect;
            }

            if (double.IsNaN(viewportHost.Width) || Math.Abs(viewportHost.Width - targetW) > 0.25 ||
                double.IsNaN(viewportHost.Height) || Math.Abs(viewportHost.Height - targetH) > 0.25)
            {
                viewportHost.Width = targetW;
                viewportHost.Height = targetH;
            }
        }

        private void ViewportHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            LayoutStarfield();
            _d3dNeedsResize = true;
            RequestRender();
        }
    }
}
