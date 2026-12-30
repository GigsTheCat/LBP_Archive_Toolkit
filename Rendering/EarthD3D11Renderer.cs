using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D11 = Vortice.Direct3D11;
using D3D9 = Vortice.Direct3D9;
using Format = Vortice.DXGI.Format;

namespace LbpArchiveToolkit.Rendering
{
    /// <summary>
    /// Hardware-accelerated Direct3D 11 renderer for the Earth Viewer, composited cleanly into WPF
    /// via a shared DXGI/D3D9Ex D3DImage surface (zero airspace issues, full premultiplied alpha).
    /// Supports 4x MSAA, tangent-space normal mapping, single-pass sticker blending on earth2,
    /// dual-tone Fresnel rim lighting, 3D atmospheric glow shells, GPU UV/color animations,
    /// distance fog, and ACES filmic tone mapping.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();


        private readonly Dictionary<TextureCacheKey, GpuTexture> _sharedTexCache = new(new TextureCacheKeyComparer());
        private readonly Dictionary<GpuTexture, (TextureCacheKey Key, int RefCount)> _texRefCounts = new();
        private readonly Dictionary<TextureCacheKey, byte> _seamCache = new(new TextureCacheKeyComparer());

        private GpuTexture? _stickerAtlasTex;
        private bool _stickerAtlasIsMultiTile;
        private GpuTexture? _moonStickerAtlasTex;
        private bool _moonStickerAtlasIsMultiTile;
        private readonly GpuMesh _atmoSphereMesh;
        // RSX-verified Moon placement in camera basis (ilovei6v6i & adria22-12-2002):
        // (Moon - Earth) = (5003, 168.2, -4178.1), R_moon = 1657.9, R_earth = 3276.7 -> scaled to GlobeRadius=1.65.
        private Vector3 _moonCenter = new(2.519f, 0.085f, -2.104f);
        private float _moonRadius = 0.835f;
        private float _globeRadius = 1.65f;
        private bool _hasMoon;
        private bool _useRealEarthStickers;

        private Matrix4x4 _cameraLockedBasis = Matrix4x4.Identity;
        private bool _hasPrevCamBasis;
        private Vector3 _prevCamForward;
        private Vector3 _prevCamRight;
        private Vector3 _prevCamUp;
        private double _prevSoftbodyTime = double.NaN;
        private Vector3 _sunDirWorld = Vector3.Normalize(new Vector3(0.6f, 0.35f, 0.72f));
        private Vector4 _sunColor = new(1.0f, 0.96f, 0.87f, 1.35f);
        private Vector4 _ambientColor = new(0.28f, 0.33f, 0.44f, 1.0f);
        private Vector4 _rimColor = new(0.36f, 0.76f, 1.0f, 20.0f);
        private Vector4 _rimColor2 = new(0.22f, 0.34f, 0.58f, 120.0f);
        private Vector4 _fogColor = new(0.16f, 0.25f, 0.42f, 0.0f);
        private Vector4 _fogCcParams = new(0.0f, 0.0f, 0.333f, 0.0f);
        private Vector4 _aoShadowParams = new(1.0f, 0.0f, 0.0f, 0.0f);
        private float _rawFogNear;
        private float _rawFogFar;
        private float _backdropScale = 0.008f;
        // Real-game LBP Earth View camera extracted from RPCS3 RSX frame captures
        // (byte-for-byte identical across adria22-12-2002 and ilovei6v6i):
        // pos = (0, -299.4911, 902.3411), target = (0, 0, 0), up = (0, 1, 0),
        // pitch = +18.3612°, vFOV = 1.0 rad (57.2958°, hFOV = 88.326° at 16:9),
        // near = 10.0, far = 100000.0.
        internal static readonly Vector3 LbpEarthCameraPos = new(0f, -299.4911f, 902.3411f);
        // Official LBP2 Pod .plan backdrops (Cosmos #105587, Victoria's Lab #122704, Eve's Asylum #121102)
        // share a room shell authored rotated -45° around Y (r0=(0.70,0,-0.71)). Verified against the
        // real-game RSX vertex buffer (0x01867160 in ilovei6v6i, 13,021 verts): LBP un-rotates the room
        // to axis-aligned (left wall x=-23,079, right wall x=+53,975, back wall z=-34,468) with the
        // camera shifted left of room center facing the back wall, independently matching the manual
        // ILoveI6v6I calibration in LBP world units (yaw=-42°, pitch=-2°, hFOV=42°).
        internal static readonly Vector3 LbpPodBackdropCameraPos = new(-13854f, 708f, 12065f);
        internal const float LbpPodBackdropYawDeg = -42.0f;
        internal const float LbpPodBackdropPitchDeg = -2.0f;
        internal const float LbpPodBackdropFovXRad = 42.0f * (MathF.PI / 180.0f);
        internal const float LbpEarthCameraFovYRad = 1.0f;
        internal const float LbpEarthCameraNear = 10.0f;
        internal const float LbpEarthCameraFar = 100000.0f;
        private bool _backdropIsPlanScene;
        private bool _hasCustomFog;
        private float _globalFogFactor;
        private float _globalDarknessFactor;
        private Vector3 _atmoColor = new(0.36f, 0.74f, 1.0f);
        private GpuTexture? _spriteGlowTex;
        private GpuMesh? _spriteQuadMesh;
        private bool _disposed;

        public D3DImage SurfaceImage => _d3dImage;

        internal bool HasGlobeDraws => _globeDraws.Count > 0;
        internal bool UsesRealEarthStickers => _useRealEarthStickers;
        internal bool HasActiveAnimations { get; private set; }

        private void UpdateHasActiveAnimations()
        {
            _drawBucketsDirty = true;
            _anyShadowReceivers =
                AnyReceivesShadows(_globeDraws) ||
                AnyReceivesShadows(_moonDraws) ||
                AnyReceivesShadows(_moonDecorDraws) ||
                AnyReceivesShadows(_decorDraws) ||
                AnyReceivesShadows(_backdropDraws) ||
                AnyReceivesShadows(_polaroidDraws) ||
                AnyReceivesShadows(_badgeDraws);

            static bool AnyAnimated(List<DrawItem> draws)
            {
                foreach (var item in draws)
                {
                    if (item.MaterialData?.HasAnimation == true) return true;
                }
                return false;
            }

            static bool AnyReceivesShadows(List<DrawItem> draws)
            {
                foreach (var item in draws)
                {
                    if (item.ReceiveShadows && !item.IsUnlit) return true;
                }
                return false;
            }

            _backdropHasAnyAnimation =
                _skelAnimBindings.Count > 0 ||
                _spriteLightBindings.Count > 0 ||
                AnyAnimated(_backdropDraws);
            _backdropBlurCacheValid = false;

            HasActiveAnimations =
                _softbodyBindings.Count > 0 ||
                _skelAnimBindings.Count > 0 ||
                _spriteLightBindings.Count > 0 ||
                AnyAnimated(_globeDraws) ||
                AnyAnimated(_moonDraws) ||
                AnyAnimated(_moonDecorDraws) ||
                AnyAnimated(_decorDraws) ||
                AnyAnimated(_backdropDraws) ||
                AnyAnimated(_badgeDraws);
        }

        public EarthD3D11Renderer()
        {
            _d3dImage = new D3DImage();

            var levels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            };

            // BgraSupport is required for shared DXGI <-> D3D9Ex surfaces.
            D3D11.D3D11.D3D11CreateDevice(
                adapter: null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _device!,
                out _,
                out _context!).CheckError();

            // Check 4x MSAA support on B8G8R8A8_UNorm.
            int samples = 1;
            int quality = 0;
            uint q4 = _device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, 4);
            if (q4 > 0)
            {
                samples = 4;
                quality = (int)q4 - 1;
            }
            _msaaSamples = samples;
            _msaaQuality = quality;

            // Create D3D9Ex device solely to open the DXGI shared texture handle for WPF D3DImage.
            _d3d9 = D3D9.D3D9.Direct3DCreate9Ex();
            var pp = new D3D9.PresentParameters
            {
                Windowed = true,
                SwapEffect = D3D9.SwapEffect.Discard,
                BackBufferFormat = D3D9.Format.Unknown,
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                PresentationInterval = D3D9.PresentInterval.Immediate,
                DeviceWindowHandle = GetDesktopWindow()
            };
            _d3d9Device = _d3d9.CreateDeviceEx(
                adapter: 0,
                D3D9.DeviceType.Hardware,
                pp.DeviceWindowHandle,
                D3D9.CreateFlags.HardwareVertexProcessing | D3D9.CreateFlags.Multithreaded | D3D9.CreateFlags.FpuPreserve,
                pp);

            EnsureShadersCompiled();

            // Create main shaders
            _mainVs = _device.CreateVertexShader(s_mainVsBytes!);
            _mainPs = _device.CreatePixelShader(s_mainPsBytes!);
            _unlitPs = _device.CreatePixelShader(s_unlitPsBytes!);
            _additivePs = _device.CreatePixelShader(s_additivePsBytes!);

            var mainElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float,    0,  0),
                new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float,    12, 0),
                new InputElementDescription("TANGENT",  0, Format.R32G32B32A32_Float, 24, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float,       40, 0),
                new InputElementDescription("TEXCOORD", 1, Format.R32G32_Float,       48, 0),
                new InputElementDescription("TEXCOORD", 2, Format.R32G32_Float,       56, 0),
            };
            _mainLayout = _device.CreateInputLayout(mainElements, s_mainVsBytes!);

            // Create atmosphere shaders
            _atmoVs = _device.CreateVertexShader(s_atmoVsBytes!);
            _atmoPs = _device.CreatePixelShader(s_atmoPsBytes!);

            // Create backdrop DoF blur & composite shaders
            _blurVs = _device.CreateVertexShader(s_blurVsBytes!);
            _blurPs = _device.CreatePixelShader(s_blurPsBytes!);
            _compositePs = _device.CreatePixelShader(s_compositePsBytes!);
            _blurCb = _device.CreateBuffer(16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);

            // Create GPU decal baking shaders (linear-light Porter-Duff over -> premultiplied sRGB atlas)
            _decalVs = _device.CreateVertexShader(s_decalVsBytes!);
            _decalPs = _device.CreatePixelShader(s_decalPsBytes!);
            _decalResolvePs = _device.CreatePixelShader(s_decalResolvePsBytes!);
            var decalElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            };
            _decalLayout = _device.CreateInputLayout(decalElements, s_decalVsBytes!);
            _decalCb = _device.CreateBuffer(16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);

            var atmoElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0,  0),
                new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float, 12, 0),
            };
            _atmoLayout = _device.CreateInputLayout(atmoElements, s_atmoVsBytes!);

            // Create directional shadow map vertex shader
            _shadowVs = _device.CreateVertexShader(s_shadowVsBytes!);
            var shadowElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            };
            _shadowLayout = _device.CreateInputLayout(shadowElements, s_shadowVsBytes!);
            _shadowCb = _device.CreateBuffer((uint)Marshal.SizeOf<ShadowConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);

            _shadowTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = ShadowMapSize,
                Height = ShadowMapSize,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R32_Typeless,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource
            });
            _shadowDsv = _device.CreateDepthStencilView(_shadowTex, new DepthStencilViewDescription
            {
                Format = Format.D32_Float,
                ViewDimension = DepthStencilViewDimension.Texture2D,
                Texture2D = new Texture2DDepthStencilView { MipSlice = 0 }
            });
            _shadowSrv = _device.CreateShaderResourceView(_shadowTex, new ShaderResourceViewDescription
            {
                Format = Format.R32_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 }
            });
            _samplerShadow = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.ComparisonMinMagLinearMipPoint,
                AddressU = TextureAddressMode.Border,
                AddressV = TextureAddressMode.Border,
                AddressW = TextureAddressMode.Border,
                BorderColor = new Color4(1f, 1f, 1f, 1f),
                ComparisonFunc = ComparisonFunction.LessEqual,
                MaxLOD = float.MaxValue
            });
            _rsShadow = _device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = D3D11.FillMode.Solid,
                CullMode = D3D11.CullMode.None,
                FrontCounterClockwise = true,
                DepthBias = 32,
                SlopeScaledDepthBias = 2.0f,
                DepthBiasClamp = 0.01f,
                DepthClipEnable = true
            });

            // Constant buffers
            _frameCb = _device.CreateBuffer((uint)Marshal.SizeOf<FrameConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
            _objectCb = _device.CreateBuffer((uint)Marshal.SizeOf<ObjectConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
            _spriteLightCb = _device.CreateBuffer((uint)Marshal.SizeOf<SpriteLightConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
            _atmoCb = _device.CreateBuffer((uint)Marshal.SizeOf<AtmoConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);

            // Samplers (anisotropic filtering for crisp angled textures!)
            _samplerWrap = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = 8,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MaxLOD = float.MaxValue
            });

            _samplerClamp = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = 8,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaxLOD = float.MaxValue
            });

            _samplerSticker = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = 8,
                AddressU = TextureAddressMode.Border,
                AddressV = TextureAddressMode.Border,
                AddressW = TextureAddressMode.Border,
                BorderColor = new Color4(0f, 0f, 0f, 0f),
                MaxLOD = float.MaxValue
            });

            _samplerStickerWrapU = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = 8,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaxLOD = float.MaxValue
            });

            // Rasterizer states (right-handed CCW front face matches WPF Viewport3D)
            _rsBackCull = _device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = D3D11.FillMode.Solid,
                CullMode = D3D11.CullMode.Back,
                FrontCounterClockwise = true,
                DepthClipEnable = true
            });
            _rsFrontCull = _device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = D3D11.FillMode.Solid,
                CullMode = D3D11.CullMode.Front,
                FrontCounterClockwise = true,
                DepthClipEnable = true
            });
            _rsNoCull = _device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = D3D11.FillMode.Solid,
                CullMode = D3D11.CullMode.None,
                FrontCounterClockwise = true,
                DepthClipEnable = true
            });

            // Depth-stencil states
            _dsOpaque = _device.CreateDepthStencilState(DepthStencilDescription.Default);
            _dsReadOnly = _device.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.LessEqual
            });
            _dsDisabled = _device.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = false,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.Always
            });

            // Premultiplied alpha blend state (matches WPF D3DImage A8R8G8B8)
            var alphaDesc = new BlendDescription { AlphaToCoverageEnable = false, IndependentBlendEnable = false };
            alphaDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All
            };
            _blendAlpha = _device.CreateBlendState(alphaDesc);

            // Premultiplied additive blend state for atmosphere glow shells
            var addDesc = new BlendDescription { AlphaToCoverageEnable = false, IndependentBlendEnable = false };
            addDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.One,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All
            };
            _blendAdditive = _device.CreateBlendState(addDesc);

            // Shared unit sphere mesh for 3D atmospheric glow shells
            var sphereData = EarthGeometryHelper.BuildSphereMeshData(1.0, lonSegments: 64, latSegments: 32);
            var verts = new Vertex[sphereData.Positions.Length];
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i] = new Vertex
                {
                    Position = ToVec3(sphereData.Positions[i]),
                    Normal = ToVec3(sphereData.Normals[i]),
                    Tangent = new Vector4(1, 0, 0, 1),
                    Uv0 = new Vector2((float)sphereData.TextureCoordinates[i].X, (float)sphereData.TextureCoordinates[i].Y),
                    UvDecal = new Vector2((float)sphereData.TextureCoordinates[i].X, (float)sphereData.TextureCoordinates[i].Y)
                };
            }
            _atmoSphereMesh = CreateGpuMesh(verts, sphereData.TriangleIndices);
        }

        public void EnsureSize(int width, int height)
        {
            width = Math.Max(64, width);
            height = Math.Max(64, height);
            if (_width == width && _height == height && _sharedResolveTex != null)
                return;

            ReleaseRenderTargets();
            _width = width;
            _height = height;

            _msaaColorTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription((uint)_msaaSamples, (uint)_msaaQuality),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget
            });
            _rtv = _device.CreateRenderTargetView(_msaaColorTex);

            _depthTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D32_Float,
                SampleDescription = new SampleDescription((uint)_msaaSamples, (uint)_msaaQuality),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil
            });
            _dsv = _device.CreateDepthStencilView(_depthTex);

            _sharedResolveTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.Shared
            });

            _refractColorTex = null;
            _refractSrv = null;

            using var dxgiRes = _sharedResolveTex.QueryInterface<IDXGIResource>();
            IntPtr sharedHandle = dxgiRes.SharedHandle;

            _d3d9SharedTex = _d3d9Device.CreateTexture(
                (uint)width,
                (uint)height,
                1,
                D3D9.Usage.RenderTarget,
                D3D9.Format.A8R8G8B8,
                D3D9.Pool.Default,
                ref sharedHandle);

            _d3d9SharedSurface = _d3d9SharedTex.GetSurfaceLevel(0);

            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _d3d9SharedSurface.NativePointer);
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }

        private bool EnsureBackdropTargets()
        {
            int bw = Math.Max(64, _width / 2);
            int bh = Math.Max(64, _height / 2);
            if (_backdropRtv != null && _backdropDsv != null && _backdropBlurSrv != null &&
                _backdropWidth == bw && _backdropHeight == bh)
                return true;

            _backdropBlurSrv?.Dispose(); _backdropBlurSrv = null;
            _backdropBlurRtv?.Dispose(); _backdropBlurRtv = null;
            _backdropBlurTex?.Dispose(); _backdropBlurTex = null;
            _backdropBlurTempSrv?.Dispose(); _backdropBlurTempSrv = null;
            _backdropBlurTempRtv?.Dispose(); _backdropBlurTempRtv = null;
            _backdropBlurTempTex?.Dispose(); _backdropBlurTempTex = null;
            _backdropDsv?.Dispose(); _backdropDsv = null;
            _backdropDepthTex?.Dispose(); _backdropDepthTex = null;
            _backdropSrv?.Dispose(); _backdropSrv = null;
            _backdropRtv?.Dispose(); _backdropRtv = null;
            _backdropColorTex?.Dispose(); _backdropColorTex = null;

            var colorDesc = new Texture2DDescription
            {
                Width = (uint)bw,
                Height = (uint)bh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
            };

            _backdropColorTex = _device.CreateTexture2D(colorDesc);
            _backdropRtv = _device.CreateRenderTargetView(_backdropColorTex);
            _backdropSrv = _device.CreateShaderResourceView(_backdropColorTex);

            _backdropBlurTempTex = _device.CreateTexture2D(colorDesc);
            _backdropBlurTempRtv = _device.CreateRenderTargetView(_backdropBlurTempTex);
            _backdropBlurTempSrv = _device.CreateShaderResourceView(_backdropBlurTempTex);

            _backdropBlurTex = _device.CreateTexture2D(colorDesc);
            _backdropBlurRtv = _device.CreateRenderTargetView(_backdropBlurTex);
            _backdropBlurSrv = _device.CreateShaderResourceView(_backdropBlurTex);

            _backdropDepthTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)bw,
                Height = (uint)bh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D32_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil
            });
            _backdropDsv = _device.CreateDepthStencilView(_backdropDepthTex);

            _backdropWidth = bw;
            _backdropHeight = bh;
            _backdropBlurCacheValid = false;
            return true;
        }

        private void EnsureStaticShadowTarget()
        {
            if (_staticShadowTex != null && _staticShadowDsv != null)
                return;

            _staticShadowTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = ShadowMapSize,
                Height = ShadowMapSize,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R32_Typeless,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil
            });
            _staticShadowDsv = _device.CreateDepthStencilView(_staticShadowTex, new DepthStencilViewDescription
            {
                Format = Format.D32_Float,
                ViewDimension = DepthStencilViewDimension.Texture2D,
                Texture2D = new Texture2DDepthStencilView { MipSlice = 0 }
            });
        }

        private void EnsureRefractTarget()
        {
            if (_refractColorTex != null && _refractSrv != null) return;
            if (_width <= 0 || _height <= 0) return;

            _refractColorTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource
            });
            _refractSrv = _device.CreateShaderResourceView(_refractColorTex);
        }

        private static void EnsureShadersCompiled()
        {
            if (s_mainVsBytes != null && s_mainPsBytes != null &&
                s_unlitPsBytes != null && s_additivePsBytes != null &&
                s_atmoVsBytes != null && s_atmoPsBytes != null &&
                s_shadowVsBytes != null && s_blurVsBytes != null &&
                s_blurPsBytes != null && s_compositePsBytes != null &&
                s_decalVsBytes != null && s_decalPsBytes != null &&
                s_decalResolvePsBytes != null)
            {
                return;
            }

            lock (s_shaderCompileLock)
            {
                s_mainVsBytes ??= Compiler.Compile(EarthShaders.MainHlsl, "VS_Main", "EarthMain.hlsl", "vs_5_0").ToArray();
                s_mainPsBytes ??= Compiler.Compile(EarthShaders.MainHlsl, "PS_Main", "EarthMain.hlsl", "ps_5_0").ToArray();
                s_unlitPsBytes ??= Compiler.Compile(EarthShaders.MainHlsl, "PS_Unlit", "EarthMain.hlsl", "ps_5_0").ToArray();
                s_additivePsBytes ??= Compiler.Compile(EarthShaders.MainHlsl, "PS_Additive", "EarthMain.hlsl", "ps_5_0").ToArray();
                s_atmoVsBytes ??= Compiler.Compile(EarthShaders.AtmosphereHlsl, "VS_Atmo", "EarthAtmo.hlsl", "vs_5_0").ToArray();
                s_atmoPsBytes ??= Compiler.Compile(EarthShaders.AtmosphereHlsl, "PS_Atmo", "EarthAtmo.hlsl", "ps_5_0").ToArray();
                s_shadowVsBytes ??= Compiler.Compile(EarthShaders.ShadowHlsl, "VS_Shadow", "EarthShadow.hlsl", "vs_5_0").ToArray();
                s_blurVsBytes ??= Compiler.Compile(EarthShaders.BackdropBlurHlsl, "VS_Fullscreen", "EarthBlur.hlsl", "vs_5_0").ToArray();
                s_blurPsBytes ??= Compiler.Compile(EarthShaders.BackdropBlurHlsl, "PS_Blur", "EarthBlur.hlsl", "ps_5_0").ToArray();
                s_compositePsBytes ??= Compiler.Compile(EarthShaders.BackdropBlurHlsl, "PS_Composite", "EarthBlur.hlsl", "ps_5_0").ToArray();
                s_decalVsBytes ??= Compiler.Compile(EarthShaders.DecalBakeHlsl, "VS_Decal", "EarthDecal.hlsl", "vs_5_0").ToArray();
                s_decalPsBytes ??= Compiler.Compile(EarthShaders.DecalBakeHlsl, "PS_Decal", "EarthDecal.hlsl", "ps_5_0").ToArray();
                s_decalResolvePsBytes ??= Compiler.Compile(EarthShaders.DecalBakeHlsl, "PS_DecalResolve", "EarthDecal.hlsl", "ps_5_0").ToArray();
            }
        }

        private void ReleaseRenderTargets()
        {
            if (_d3dImage.IsFrontBufferAvailable)
            {
                _d3dImage.Lock();
                try { _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero); }
                finally { _d3dImage.Unlock(); }
            }

            _d3d9SharedSurface?.Dispose(); _d3d9SharedSurface = null;
            _d3d9SharedTex?.Dispose(); _d3d9SharedTex = null;
            _backdropBlurSrv?.Dispose(); _backdropBlurSrv = null;
            _backdropBlurRtv?.Dispose(); _backdropBlurRtv = null;
            _backdropBlurTex?.Dispose(); _backdropBlurTex = null;
            _backdropBlurTempSrv?.Dispose(); _backdropBlurTempSrv = null;
            _backdropBlurTempRtv?.Dispose(); _backdropBlurTempRtv = null;
            _backdropBlurTempTex?.Dispose(); _backdropBlurTempTex = null;
            _backdropDsv?.Dispose(); _backdropDsv = null;
            _backdropDepthTex?.Dispose(); _backdropDepthTex = null;
            _backdropSrv?.Dispose(); _backdropSrv = null;
            _backdropRtv?.Dispose(); _backdropRtv = null;
            _backdropColorTex?.Dispose(); _backdropColorTex = null;
            _backdropWidth = 0;
            _backdropHeight = 0;
            _backdropBlurCacheValid = false;

            _refractSrv?.Dispose(); _refractSrv = null;
            _refractColorTex?.Dispose(); _refractColorTex = null;
            _sharedResolveTex?.Dispose(); _sharedResolveTex = null;
            _dsv?.Dispose(); _dsv = null;
            _depthTex?.Dispose(); _depthTex = null;
            _rtv?.Dispose(); _rtv = null;
            _msaaColorTex?.Dispose(); _msaaColorTex = null;
        }


        private void ClearList(
            List<DrawItem> draws,
            List<GpuMesh> ownedMeshes,
            List<GpuTexture> ownedTextures)
        {
            draws.Clear();
            var seenMeshes = new HashSet<GpuMesh>();
            foreach (var m in ownedMeshes)
            {
                if (seenMeshes.Add(m))
                    m.Dispose();
            }
            ownedMeshes.Clear();
            var seenTextures = new HashSet<GpuTexture>();
            foreach (var t in ownedTextures)
            {
                if (seenTextures.Add(t))
                    ReleaseTexture(t);
            }
            ownedTextures.Clear();
            _drawBucketsDirty = true;
        }

        private static Vector3 ToVec3(Point3D p) => new((float)p.X, (float)p.Y, (float)p.Z);
        private static Vector3 ToVec3(Vector3D v) => new((float)v.X, (float)v.Y, (float)v.Z);
        private static Vector3 ToVec3(System.Windows.Media.Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

        private static Matrix4x4 ToMat4(Matrix3D m) => new(
            (float)m.M11, (float)m.M12, (float)m.M13, (float)m.M14,
            (float)m.M21, (float)m.M22, (float)m.M23, (float)m.M24,
            (float)m.M31, (float)m.M32, (float)m.M33, (float)m.M34,
            (float)m.OffsetX, (float)m.OffsetY, (float)m.OffsetZ, (float)m.M44);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ClearList(_globeDraws, _ownedGlobeMeshes, _ownedGlobeTextures);
            ClearList(_moonDraws, _ownedMoonMeshes, _ownedMoonTextures);
            ClearList(_moonDecorDraws, _ownedMoonDecorMeshes, _ownedMoonDecorTextures);
            ClearList(_decorDraws, _ownedDecorMeshes, _ownedDecorTextures);
            _softbodyBindings.Clear();
            ClearList(_backdropDraws, _ownedBackdropMeshes, _ownedBackdropTextures);
            _skelAnimBindings.Clear();
            _spriteLightBindings.Clear();
            ClearList(_polaroidDraws, _ownedPolaroidMeshes, _ownedPolaroidTextures);
            ClearList(_badgeDraws, _ownedBadgeMeshes, _ownedBadgeTextures);
            _badgeHandles.Clear();
            UpdateHasActiveAnimations();

            _stickerAtlasTex?.Dispose(); _stickerAtlasTex = null;
            _moonStickerAtlasTex?.Dispose(); _moonStickerAtlasTex = null;
            _spriteGlowTex?.Dispose(); _spriteGlowTex = null;
            _spriteQuadMesh?.Dispose(); _spriteQuadMesh = null;
            _atmoSphereMesh.Dispose();

            ReleaseRenderTargets();

            _blendAdditive.Dispose();
            _blendAlpha.Dispose();
            _dsDisabled.Dispose();
            _dsReadOnly.Dispose();
            _dsOpaque.Dispose();
            _rsNoCull.Dispose();
            _rsFrontCull.Dispose();
            _rsBackCull.Dispose();
            foreach (var s in _samplerCache.Values) s.Dispose();
            _samplerCache.Clear();
            _samplerStickerWrapU.Dispose();
            _samplerSticker.Dispose();
            _samplerClamp.Dispose();
            _samplerWrap.Dispose();

            _atmoCb.Dispose();
            _spriteLightCb.Dispose();
            _objectCb.Dispose();
            _frameCb.Dispose();

            _rsShadow.Dispose();
            _samplerShadow.Dispose();
            _staticShadowDsv?.Dispose(); _staticShadowDsv = null;
            _staticShadowTex?.Dispose(); _staticShadowTex = null;
            _shadowSrv.Dispose();
            _shadowDsv.Dispose();
            _shadowTex.Dispose();
            _shadowCb.Dispose();
            _shadowLayout.Dispose();
            _shadowVs.Dispose();

            _atmoLayout.Dispose();
            _atmoPs.Dispose();
            _atmoVs.Dispose();
            _decalCb.Dispose();
            _decalLayout.Dispose();
            _decalResolvePs.Dispose();
            _decalPs.Dispose();
            _decalVs.Dispose();
            _blurCb.Dispose();
            _compositePs.Dispose();
            _blurPs.Dispose();
            _blurVs.Dispose();
            _mainLayout.Dispose();
            _additivePs.Dispose();
            _unlitPs.Dispose();
            _mainPs.Dispose();
            _mainVs.Dispose();

            _d3d9Device.Dispose();
            _d3d9.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
    }
}
