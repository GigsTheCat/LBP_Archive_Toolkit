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
    internal sealed class EarthD3D11Renderer : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [StructLayout(LayoutKind.Sequential)]
        internal struct Vertex
        {
            public Vector3 Position;
            public Vector3 Normal;
            public Vector4 Tangent;
            public Vector2 Uv0;
            public Vector2 UvDecal;
            public Vector2 Uv1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FrameConstants
        {
            public Matrix4x4 ViewProj;
            public Vector4 CameraPos;
            public Vector4 SunDir;
            public Vector4 SunColor;
            public Vector4 AmbientColor;
            public Vector4 RimColor;
            public Vector4 RimColor2;
            public Vector4 FogColor;
            public Vector4 CamRight;
            public Vector4 CamUp;
            public Matrix4x4 ShadowViewProj;
            public Vector4 ShadowParams;
            public Vector4 FogCcParams;
            public Vector4 AoShadowParams;
            public Vector4 BackdropFog;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ShadowConstants
        {
            public Matrix4x4 WorldViewProj;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectConstants
        {
            public Matrix4x4 World;
            public Matrix4x4 NormalMatrix;
            public Vector4 BaseColor;
            public Vector4 EmissiveColor;
            public Vector4 UvTransform;
            public Vector4 MatParams;
            public Vector4 MatFlags;
            public Vector4 MatFlags2;
            public Vector4 FresnelParams;
            public Vector4 ExtraParams;
            public Vector4 OpacityUvTransform;
            public Vector4 ExtraParams2;
            public Vector4 SpecularColor;
            public Vector4 ExtraParams3;
            public Vector4 Diffuse2UvTransform;
            public Vector4 EmissiveTexTint;
            public Vector4 NormalUvTransform;
            public Vector4 St7Params;
            public Vector4 UvShear;
            public Vector4 OpNormShear;
            public Vector4 RefractLightmap;
            public Vector4 ExtraBrdf;
            public Vector4 EmissiveUvTransform;
            public Vector4 EmissiveParams;
            public Vector4 EmissiveMaskUvTransform;
            public Vector4 EmissiveMaskParams;
            public Vector4 Normal2UvTransform;
            public Vector4 Normal2Params;
            public Vector4 BrdfFlags;
            public Vector4 ReflectTint;     // rgb = linear tint for gReflectTex (default 1,1,1), w = unused
            public Vector4 EmissiveFresnel; // rgb = additive Fresnel glow color, w = exponent (0 = off)
        }

        private const int MaxShaderSpriteLights = 8;

        [StructLayout(LayoutKind.Sequential)]
        private struct SpriteLightConstants
        {
            public Vector4 Pos0, Pos1, Pos2, Pos3, Pos4, Pos5, Pos6, Pos7;
            public Vector4 Col0, Col1, Col2, Col3, Col4, Col5, Col6, Col7;
            public Vector4 Dir0, Dir1, Dir2, Dir3, Dir4, Dir5, Dir6, Dir7;

            public void Set(int index, Vector4 pos, Vector4 col, Vector4 dir)
            {
                switch (index)
                {
                    case 0: Pos0 = pos; Col0 = col; Dir0 = dir; break;
                    case 1: Pos1 = pos; Col1 = col; Dir1 = dir; break;
                    case 2: Pos2 = pos; Col2 = col; Dir2 = dir; break;
                    case 3: Pos3 = pos; Col3 = col; Dir3 = dir; break;
                    case 4: Pos4 = pos; Col4 = col; Dir4 = dir; break;
                    case 5: Pos5 = pos; Col5 = col; Dir5 = dir; break;
                    case 6: Pos6 = pos; Col6 = col; Dir6 = dir; break;
                    case 7: Pos7 = pos; Col7 = col; Dir7 = dir; break;
                }
            }

            public void SetColor(int index, Vector4 col)
            {
                switch (index)
                {
                    case 0: Col0 = col; break;
                    case 1: Col1 = col; break;
                    case 2: Col2 = col; break;
                    case 3: Col3 = col; break;
                    case 4: Col4 = col; break;
                    case 5: Col5 = col; break;
                    case 6: Col6 = col; break;
                    case 7: Col7 = col; break;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AtmoConstants
        {
            public Matrix4x4 World;
            public Vector4 AtmoColor;
            public Vector4 AtmoParams;
        }

        internal sealed class GpuTexture : IDisposable
        {
            public required ID3D11Texture2D Texture { get; init; }
            public required ID3D11ShaderResourceView Srv { get; init; }

            public void Dispose()
            {
                Srv.Dispose();
                Texture.Dispose();
            }
        }

        internal sealed class GpuMesh : IDisposable
        {
            public required ID3D11Buffer VertexBuffer { get; init; }
            public required ID3D11Buffer IndexBuffer { get; init; }
            public required int IndexCount { get; init; }
            public required Vector3[] CpuPositions { get; init; }
            public required int[] CpuIndices { get; init; }
            public Vector3 BoundsCenter { get; init; }
            public float BoundsRadius { get; init; }
            public Vector3[]? RestNormals { get; init; }
            public Vertex[]? CpuVertices { get; init; }
            public bool IsDynamic { get; init; }

            public void Dispose()
            {
                VertexBuffer.Dispose();
                IndexBuffer.Dispose();
            }
        }

        private sealed class SoftbodyBinding
        {
            public required EarthSoftbodySolver Solver { get; init; }
            public required Matrix4x4 LocalWorld { get; init; }
            public required List<(GpuMesh Mesh, int[] SrcIndices)> Targets { get; init; }
        }

        private sealed class SkelAnimTarget
        {
            public required GpuMesh Mesh { get; init; }
            public required Vector3[] RestPositions { get; init; }
            public required Vector3[] RestNormals { get; init; }
            public required Vector4[] RestTangents { get; init; }
            public required int[] J0 { get; init; }
            public required int[] J1 { get; init; }
            public required int[] J2 { get; init; }
            public required int[] J3 { get; init; }
            public required Vector4[] Weights { get; init; }
        }

        private sealed class SkelAnimBinding
        {
            public required LbpCommonMeshes.BackdropAnimationInfo AnimInfo { get; init; }
            public required LbpMeshBone[] Bones { get; init; }
            public required Matrix4x4[] SkinMatrices { get; init; }
            public required Matrix4x4[] PrecomputedSkinPoses { get; init; }
            public required Matrix4x4[] PrecomputedInvSkinPoses { get; init; }
            public required Matrix4x4[] ScratchGlobals { get; init; }
            public required bool[] ScratchComputed { get; init; }
            public required List<SkelAnimTarget> Targets { get; init; }
        }

        private sealed class SpriteLightBinding
        {
            public required DrawItem Draw { get; init; }
            public required Vector4 BaseColorOn { get; init; }
            public required Vector4 BaseColorOff { get; init; }
            public required Vector4 EmissiveOn { get; init; }
            public required Vector4 EmissiveOff { get; init; }
            public required float OnSpeed { get; init; }
            public required float OffSpeed { get; init; }
            public required float FlickerProb { get; init; }
            public required float FlickerAmount { get; init; }
            public required float Phase { get; init; }
            public int ShaderSlot { get; init; } = -1;
            public float ShaderGain { get; init; }
        }

        internal sealed class DrawItem
        {
            public required GpuMesh Mesh { get; init; }
            public Matrix4x4 LocalWorld { get; init; } = Matrix4x4.Identity;
            public Vector4 BaseColor { get; set; } = Vector4.One;
            public Vector4 EmissiveColor { get; set; } = Vector4.Zero;
            public Vector3 EmissiveTexTint { get; init; } = Vector3.One;
            public bool EmissiveMultiplyDiffuse2 { get; init; }
            public Vector4 UvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector4 OpacityUvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector4 NormalUvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector4 EmissiveUvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector4 EmissiveMaskUvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector4 Normal2UvTransform { get; set; } = new(1, 1, 0, 0);
            public Vector2 UvShear { get; set; }
            public Vector2 Diffuse2UvShear { get; set; }
            public Vector2 OpacityUvShear { get; set; }
            public Vector2 NormalUvShear { get; set; }
            public Vector2 EmissiveUvShear { get; set; }
            public Vector2 EmissiveMaskUvShear { get; set; }
            public Vector2 Normal2UvShear { get; set; }
            public int EmissiveUvChannel { get; init; }
            public int EmissiveMaskUvChannel { get; init; }
            public int Normal2UvChannel { get; init; }
            public Vector4 St7Params { get; init; } = Vector4.Zero;
            public float BumpLevel { get; init; }
            public float SpecPower { get; init; } = 18f;
            public float SpecIntensity { get; init; }
            public float AlphaTestLevel { get; init; } = 0.5f;
            public float ReflectiveSheen { get; init; }
            public float FresnelPower { get; init; } = 3.0f;
            public float FresnelMult { get; init; } = 1.0f;
            public float FresnelOffset { get; init; }
            public bool IsAlphaClip { get; init; }
            public bool IsTwoSided { get; init; }
            public bool IsUnlit { get; init; }
            public bool IsTransparent { get; init; }
            public bool IsAdditive { get; init; }
            public bool IsSmokyAdditive { get; init; }
            public bool IgnoreAlphaForAdditive { get; init; }
            public bool IsGlass { get; init; }
            public byte AlphaMode { get; init; }
            public int DiffuseUvChannel { get; init; }
            public int Diffuse2UvChannel { get; init; }
            public Vector4 Diffuse2UvTransform { get; set; } = new(1, 1, 0, 0);
            public int OpacityChannel { get; init; } = 3;
            public bool HasConstSpecular { get; init; }
            public Vector3 SpecularColor { get; init; } = Vector3.One;
            public float ReflectMixWeight { get; init; } = 1.0f;
            public Vector3 ReflectTint { get; init; } = Vector3.One;
            public Vector4 EmissiveFresnel { get; init; } = Vector4.Zero;
            public bool UseDiffuseAlpha { get; init; } = true;
            public bool AllowStickerOverlay { get; init; }
            public bool IsMoon { get; init; }
            public bool UseSeamlessBlend { get; init; }
            public float SurfaceSoftness { get; init; }
            public TextureAddressMode AddressU { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode AddressV { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode OpacityAddressU { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode OpacityAddressV { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode EmissiveAddressU { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode EmissiveAddressV { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode EmissiveMaskAddressU { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode EmissiveMaskAddressV { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode Normal2AddressU { get; init; } = TextureAddressMode.Wrap;
            public TextureAddressMode Normal2AddressV { get; init; } = TextureAddressMode.Wrap;
            public GpuTexture? DiffuseTex { get; set; }
            public GpuTexture? Diffuse2Tex { get; init; }
            public GpuTexture? NormalTex { get; init; }
            public GpuTexture? Normal2Tex { get; init; }
            public GpuTexture? SpecularTex { get; init; }
            public GpuTexture? OpacityTex { get; init; }
            public GpuTexture? EmissiveTex { get; init; }
            public GpuTexture? EmissiveMaskTex { get; init; }
            public GpuTexture? ReflectTex { get; init; }
            public GpuTexture? LightmapTex { get; init; }
            public GpuTexture? ToonRampTex { get; init; }
            public GpuTexture? AnisoTex { get; init; }
            public float RefractiveIndex { get; init; } = 0.01f;
            public float ReflectionBlurBias { get; init; }
            public bool HasShadow { get; init; } = true;
            public byte CastShadows { get; init; }
            public bool ReceiveShadows { get; init; } = true;
            public bool MatReceiveShadows { get; init; } = true;
            public bool ReceiveSun { get; init; } = true;
            public bool ReceiveSpriteLights { get; init; } = true;
            public bool IsBackdrop { get; init; }
            public byte MaterialShadowCastMode { get; init; } = 1;
            public LbpMaterialData? MaterialData { get; init; }
            public float OverrideUvScaleX { get; init; } = 1f;
            public float OverrideUvScaleY { get; init; } = 1f;
            public Matrix4x4 CachedParentWorld;
            public Matrix4x4 CachedWorldTranspose;
            public Matrix4x4 CachedNormalTranspose;
            public bool HasCachedMatrices;
        }

        public sealed class BadgeHitHandle
        {
            public required EarthSlotItem Slot { get; init; }
            public required Vector3D UnitNormal { get; init; }
            public required System.Windows.Media.Color BaseFrameColor { get; init; }
            internal required DrawItem FrameDraw { get; init; }
            internal required DrawItem IconDraw { get; init; }
            internal GpuTexture? IconTexture { get; set; }
        }

        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly D3D9.IDirect3D9Ex _d3d9;
        private readonly D3D9.IDirect3DDevice9Ex _d3d9Device;
        private readonly D3DImage _d3dImage;

        private static readonly object s_shaderCompileLock = new();
        private static byte[]? s_mainVsBytes;
        private static byte[]? s_mainPsBytes;
        private static byte[]? s_unlitPsBytes;
        private static byte[]? s_additivePsBytes;
        private static byte[]? s_atmoVsBytes;
        private static byte[]? s_atmoPsBytes;
        private static byte[]? s_shadowVsBytes;
        private static byte[]? s_blurVsBytes;
        private static byte[]? s_blurPsBytes;
        private static byte[]? s_compositePsBytes;
        private static byte[]? s_decalVsBytes;
        private static byte[]? s_decalPsBytes;
        private static byte[]? s_decalResolvePsBytes;

        private readonly ID3D11VertexShader _mainVs;
        private readonly ID3D11PixelShader _mainPs;
        private readonly ID3D11PixelShader _unlitPs;
        private readonly ID3D11PixelShader _additivePs;
        private readonly ID3D11InputLayout _mainLayout;

        private readonly ID3D11VertexShader _atmoVs;
        private readonly ID3D11PixelShader _atmoPs;
        private readonly ID3D11InputLayout _atmoLayout;

        private readonly ID3D11VertexShader _blurVs;
        private readonly ID3D11PixelShader _blurPs;
        private readonly ID3D11PixelShader _compositePs;
        private readonly ID3D11Buffer _blurCb;

        private readonly ID3D11VertexShader _decalVs;
        private readonly ID3D11PixelShader _decalPs;
        private readonly ID3D11PixelShader _decalResolvePs;
        private readonly ID3D11InputLayout _decalLayout;
        private readonly ID3D11Buffer _decalCb;

        [StructLayout(LayoutKind.Sequential)]
        private struct DecalVertex
        {
            public Vector2 PosUv;
            public Vector2 TexUv;
        }
        private ID3D11Texture2D? _backdropColorTex;
        private ID3D11RenderTargetView? _backdropRtv;
        private ID3D11ShaderResourceView? _backdropSrv;
        private ID3D11Texture2D? _backdropDepthTex;
        private ID3D11DepthStencilView? _backdropDsv;
        private ID3D11Texture2D? _backdropBlurTempTex;
        private ID3D11RenderTargetView? _backdropBlurTempRtv;
        private ID3D11ShaderResourceView? _backdropBlurTempSrv;
        private ID3D11Texture2D? _backdropBlurTex;
        private ID3D11RenderTargetView? _backdropBlurRtv;
        private ID3D11ShaderResourceView? _backdropBlurSrv;
        private int _backdropWidth;
        private int _backdropHeight;
        private bool _backdropBlurCacheValid;
        private bool _backdropHasAnyAnimation;
        private Matrix4x4 _lastBackdropViewProj = Matrix4x4.Identity;
        private Matrix4x4 _lastBackdropBasis = Matrix4x4.Identity;

        private readonly ID3D11VertexShader _shadowVs;
        private readonly ID3D11InputLayout _shadowLayout;
        private readonly ID3D11Buffer _shadowCb;
        private readonly ID3D11Texture2D _shadowTex;
        private readonly ID3D11DepthStencilView _shadowDsv;
        private readonly ID3D11ShaderResourceView _shadowSrv;
        private ID3D11Texture2D? _staticShadowTex;
        private ID3D11DepthStencilView? _staticShadowDsv;
        private readonly ID3D11SamplerState _samplerShadow;
        private readonly ID3D11RasterizerState _rsShadow;
        private const int ShadowMapSize = 2048;
        private bool _shadowMapDirty = true;
        private bool _staticShadowDirty = true;
        private bool _lastHasShadowMap;
        private bool _anyShadowReceivers;
        private Matrix4x4 _lastShadowViewProj = Matrix4x4.Identity;
        private Vector3 _lastShadowSunWorld;
        private float _lastShadowGlobeRadius;

        private readonly ID3D11Buffer _frameCb;
        private readonly ID3D11Buffer _objectCb;
        private readonly ID3D11Buffer _spriteLightCb;
        private readonly ID3D11Buffer _atmoCb;
        private SpriteLightConstants _spriteLightData;
        private int _shaderSpriteLightCount;
        private bool _spriteLightCbDirty = true;

        private readonly ID3D11SamplerState _samplerWrap;
        private readonly ID3D11SamplerState _samplerClamp;
        private readonly ID3D11SamplerState _samplerSticker;
        private readonly ID3D11SamplerState _samplerStickerWrapU;
        private readonly Dictionary<(TextureAddressMode U, TextureAddressMode V, bool Soft), ID3D11SamplerState> _samplerCache = new();

        private readonly ID3D11RasterizerState _rsBackCull;
        private readonly ID3D11RasterizerState _rsFrontCull;
        private readonly ID3D11RasterizerState _rsNoCull;

        private readonly ID3D11DepthStencilState _dsOpaque;
        private readonly ID3D11DepthStencilState _dsReadOnly;
        private readonly ID3D11DepthStencilState _dsDisabled;

        private readonly ID3D11BlendState _blendAlpha;
        private readonly ID3D11BlendState _blendAdditive;

        private readonly int _msaaSamples;
        private readonly int _msaaQuality;

        private int _width;
        private int _height;
        private ID3D11Texture2D? _msaaColorTex;
        private ID3D11RenderTargetView? _rtv;
        private ID3D11Texture2D? _depthTex;
        private ID3D11DepthStencilView? _dsv;
        private ID3D11Texture2D? _sharedResolveTex;
        private ID3D11Texture2D? _refractColorTex;
        private ID3D11ShaderResourceView? _refractSrv;
        private D3D9.IDirect3DTexture9? _d3d9SharedTex;
        private D3D9.IDirect3DSurface9? _d3d9SharedSurface;

        private readonly List<DrawItem> _globeDraws = [];
        private readonly List<DrawItem> _moonDraws = [];
        private readonly List<DrawItem> _moonDecorDraws = [];
        private readonly List<DrawItem> _decorDraws = [];
        private readonly List<SoftbodyBinding> _softbodyBindings = [];
        private readonly List<DrawItem> _backdropDraws = [];
        private readonly List<SkelAnimBinding> _skelAnimBindings = [];
        private readonly List<SpriteLightBinding> _spriteLightBindings = [];
        private readonly List<DrawItem> _polaroidDraws = [];
        private readonly List<DrawItem> _badgeDraws = [];
        private readonly List<BadgeHitHandle> _badgeHandles = [];

        private readonly record struct BucketedDraw(DrawItem Item, bool CameraLocked);
        private readonly List<BucketedDraw> _opaqueDraws = [];
        private readonly List<BucketedDraw> _opaqueGlassDraws = [];
        private readonly List<BucketedDraw> _transparentDraws = [];
        private readonly List<BucketedDraw> _backdropOpaqueDraws = [];
        private readonly List<BucketedDraw> _backdropOpaqueGlassDraws = [];
        private readonly List<BucketedDraw> _backdropTransparentDraws = [];
        private bool _hasGlassPass;
        private bool _drawBucketsDirty = true;

        private readonly ID3D11ShaderResourceView?[] _boundSrvs = new ID3D11ShaderResourceView?[15];
        private readonly ID3D11SamplerState?[] _boundSamplers = new ID3D11SamplerState?[8];
        private ID3D11RasterizerState? _boundRs;
        private ID3D11BlendState? _boundBlend;
        private ID3D11PixelShader? _boundPs;

        private readonly List<GpuTexture> _ownedGlobeTextures = [];
        private readonly List<GpuTexture> _ownedMoonTextures = [];
        private readonly List<GpuTexture> _ownedMoonDecorTextures = [];
        private readonly List<GpuTexture> _ownedDecorTextures = [];
        private readonly List<GpuTexture> _ownedBackdropTextures = [];
        private readonly List<GpuTexture> _ownedPolaroidTextures = [];
        private readonly List<GpuTexture> _ownedBadgeTextures = [];

        private readonly List<GpuMesh> _ownedGlobeMeshes = [];
        private readonly List<GpuMesh> _ownedMoonMeshes = [];
        private readonly List<GpuMesh> _ownedMoonDecorMeshes = [];
        private readonly List<GpuMesh> _ownedDecorMeshes = [];
        private readonly List<GpuMesh> _ownedBackdropMeshes = [];
        private readonly List<GpuMesh> _ownedPolaroidMeshes = [];
        private readonly List<GpuMesh> _ownedBadgeMeshes = [];

        internal (int Meshes, int Textures) DecorResourceCounts => (_ownedDecorMeshes.Count, _ownedDecorTextures.Count);
        internal (int Meshes, int Textures) BadgeResourceCounts => (_ownedBadgeMeshes.Count, _ownedBadgeTextures.Count);

        private readonly record struct MeshCacheKey(
            MeshGeometry3D? Geometry,
            LbpRawPrimitiveGeometry? RawGeometry,
            MeshGeometry3D? DecalGeometry,
            System.Windows.Point[]? DecalUvs,
            System.Windows.Rect? DecalUvBounds,
            MeshGeometry3D? Uv1Geometry,
            System.Windows.Point[]? Uv1Uvs,
            Vector3D[]? PackedTangents);

        private sealed class MeshCacheKeyComparer : IEqualityComparer<MeshCacheKey>
        {
            public bool Equals(MeshCacheKey x, MeshCacheKey y) =>
                ReferenceEquals(x.Geometry, y.Geometry) &&
                ReferenceEquals(x.RawGeometry, y.RawGeometry) &&
                ReferenceEquals(x.DecalGeometry, y.DecalGeometry) &&
                ReferenceEquals(x.DecalUvs, y.DecalUvs) &&
                x.DecalUvBounds.Equals(y.DecalUvBounds) &&
                ReferenceEquals(x.Uv1Geometry, y.Uv1Geometry) &&
                ReferenceEquals(x.Uv1Uvs, y.Uv1Uvs) &&
                ReferenceEquals(x.PackedTangents, y.PackedTangents);

            public int GetHashCode(MeshCacheKey key)
            {
                unchecked
                {
                    int hash = key.Geometry == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Geometry);
                    hash = (hash * 397) ^ (key.RawGeometry == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.RawGeometry));
                    hash = (hash * 397) ^ (key.DecalGeometry == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.DecalGeometry));
                    hash = (hash * 397) ^ (key.DecalUvs == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.DecalUvs));
                    hash = (hash * 397) ^ key.DecalUvBounds.GetHashCode();
                    hash = (hash * 397) ^ (key.Uv1Geometry == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Uv1Geometry));
                    hash = (hash * 397) ^ (key.Uv1Uvs == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Uv1Uvs));
                    hash = (hash * 397) ^ (key.PackedTangents == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.PackedTangents));
                    return hash;
                }
            }
        }

        private readonly record struct TextureCacheKey(
            byte[] Pixels,
            int Width,
            int Height,
            CompressedTextureFormat CompressedFormat = CompressedTextureFormat.None);

        private sealed class TextureCacheKeyComparer : IEqualityComparer<TextureCacheKey>
        {
            public bool Equals(TextureCacheKey x, TextureCacheKey y) =>
                ReferenceEquals(x.Pixels, y.Pixels) && x.Width == y.Width && x.Height == y.Height && x.CompressedFormat == y.CompressedFormat;

            public int GetHashCode(TextureCacheKey key)
            {
                unchecked
                {
                    int hash = key.Pixels == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Pixels);
                    hash = (hash * 397) ^ key.Width;
                    hash = (hash * 397) ^ key.Height;
                    hash = (hash * 397) ^ (int)key.CompressedFormat;
                    return hash;
                }
            }
        }

        private readonly Dictionary<TextureCacheKey, GpuTexture> _sharedTexCache = new(new TextureCacheKeyComparer());
        private readonly Dictionary<GpuTexture, (TextureCacheKey Key, int RefCount)> _texRefCounts = new();
        private readonly Dictionary<TextureCacheKey, byte> _seamCache = new(new TextureCacheKeyComparer());

        private GpuTexture? _stickerAtlasTex;
        private bool _stickerAtlasIsMultiTile;
        private GpuTexture? _moonStickerAtlasTex;
        private bool _moonStickerAtlasIsMultiTile;
        private readonly GpuMesh _atmoSphereMesh;
        private Vector3 _moonCenter = new(2.70f, 0.56f, -1.95f);
        private float _moonRadius = 0.50f;
        private float _globeRadius = 1.65f;
        private bool _hasMoon;
        private bool _useRealEarthStickers;

        private Matrix4x4 _cameraLockedBasis = Matrix4x4.Identity;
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

        /// <summary>
        /// Maps LBP's Global Controls <c>fogTintFactor</c> slider (0.0 = white, 0.125 = black,
        /// 0.125..1.0 = rainbow spectrum) to a linear RGB fog tint color.
        /// </summary>
        internal static Vector3 EvaluateGlobalFogTintColor(float fogTintFactor)
        {
            float t = float.IsFinite(fogTintFactor) ? Math.Clamp(fogTintFactor, 0f, 1f) : 0f;
            if (t <= 0.02f)
                return Vector3.One;
            if (t <= 0.125f)
            {
                float k = Math.Clamp(1f - (t - 0.02f) / 0.105f, 0f, 1f);
                return new Vector3(k, k, k);
            }
            if (t <= 0.22f)
            {
                float k = (t - 0.125f) / 0.095f;
                return new Vector3(0.08f * k, 0.16f * k, 0.65f * k);
            }

            // Smooth HSV sweep from blue (225°) -> purple -> magenta -> red -> orange -> yellow -> green -> teal (175°).
            float u = (t - 0.22f) / 0.78f;
            float hueDeg = (225f + u * 310f) % 360f;
            float c = 0.85f;
            float h = hueDeg / 60f;
            float x = c * (1f - MathF.Abs(h % 2f - 1f));
            (float r, float g, float b) = h switch
            {
                < 1f => (c, x, 0f),
                < 2f => (x, c, 0f),
                < 3f => (0f, c, x),
                < 4f => (0f, x, c),
                < 5f => (x, 0f, c),
                _ => (c, 0f, x)
            };
            float m = 0.10f;
            return new Vector3(r + m, g + m, b + m);
        }

        public void SetLighting(PlanetLevelSettingsData? settings, PlanetGlobalSettingsData? globalSettings = null)
        {
            if (settings == null)
            {
                _sunDirWorld = Vector3.Normalize(new Vector3(0.6f, 0.35f, 0.72f));
                _sunColor = new Vector4(1.0f, 0.94f, 0.84f, 0.92f);
                _ambientColor = new Vector4(0.42f, 0.48f, 0.62f, 1.0f);
                _rimColor = new Vector4(0.24f, 0.36f, 0.56f, 20.0f);
                _rimColor2 = new Vector4(0.38f, 0.62f, 0.84f, 120.0f);
                _fogColor = new Vector4(0.10f, 0.16f, 0.30f, 0.0f);
                _fogCcParams = new Vector4(0.0f, 0.0f, 0.333f, 0.0f);
                _aoShadowParams = new Vector4(1.0f, 0.0f, 0.0f, 0.0f);
                _rawFogNear = 0f;
                _rawFogFar = 0f;
                _hasCustomFog = false;
                _globalFogFactor = 0f;
                _globalDarknessFactor = 0f;
                _atmoColor = new Vector3(0.36f, 0.74f, 1.0f);
                _shadowMapDirty = true;
                _staticShadowDirty = true;
                _backdropBlurCacheValid = false;
                return;
            }

            static Vector3 ToLinClamp(PlanetColorRgba c, float gain, float minF, float maxF) => new(
                Math.Clamp(Math.Max(c.R, 0f) * gain, minF, maxF),
                Math.Clamp(Math.Max(c.G, 0f) * gain, minF, maxF),
                Math.Clamp(Math.Max(c.B, 0f) * gain, minF, maxF));

            float darkness = globalSettings != null && float.IsFinite(globalSettings.DarknessFactor)
                ? Math.Clamp(globalSettings.DarknessFactor, 0f, 1f)
                : 0f;
            float globalFog = globalSettings != null && float.IsFinite(globalSettings.FogFactor)
                ? Math.Clamp(globalSettings.FogFactor, 0f, 1f)
                : 0f;
            float globalFogTint = globalSettings != null && float.IsFinite(globalSettings.FogTintFactor)
                ? Math.Clamp(globalSettings.FogTintFactor, 0f, 1f)
                : 0f;
            _globalDarknessFactor = darkness;
            _globalFogFactor = globalFog;
            float darkScale = Math.Clamp(1.0f - darkness, 0.08f, 1.0f);

            // Match brdf.cg: sqrt(albedo * light^2 * exposure) simplifies to light * sqrt(albedo * exposure),
            // so calibrate raw LevelSettings light energy to match real-game Polaroid/globe luminance without
            // clipping highlights to white (verified on SweetieBelle85/ima_taka: Polaroid ≈ (156,154,178)).
            float exposure = (float)Math.Clamp(settings.Exposure * 0.90, 0.45, 1.55);
            float sunGain = (float)Math.Clamp(settings.SunMultiplier * 0.55, 0.15, 1.10);

            var sunPos = new Vector3((float)settings.SunPosition.X, (float)settings.SunPosition.Y, (float)settings.SunPosition.Z);
            _sunDirWorld = sunPos.LengthSquared() > 1e-6f
                ? Vector3.Normalize(sunPos)
                : Vector3.Normalize(new Vector3(0.6f, 0.35f, 0.72f));

            var sunRgb = ToLinClamp(settings.SunColor, 1.0f, 0.08f, 1.4f) * darkScale;
            _sunColor = new Vector4(sunRgb, sunGain);

            var ambRgb = ToLinClamp(settings.AmbientColor, 0.80f, 0.12f, 1.05f) * darkScale;
            _ambientColor = new Vector4(ambRgb, exposure);

            float rawFogNear = float.IsFinite(settings.FogNear) && settings.FogNear >= 0f ? settings.FogNear : -1f;
            float rawFogFar = float.IsFinite(settings.FogFar) && settings.FogFar >= 0f ? settings.FogFar : -1f;
            var (fogNear, fogFar, fogStrength, hasFogRange) = ComputePlanetFogParams(rawFogNear, rawFogFar, _globeRadius);

            var rim1 = ToLinClamp(settings.RimColor, 0.85f, 0.04f, 0.95f) * darkScale;
            var rim2 = ToLinClamp(settings.RimColor2, 0.85f, 0.04f, 0.95f) * darkScale;
            _rimColor = new Vector4(rim1, fogNear);
            _rimColor2 = new Vector4(rim2, fogFar);

            // Preserve HDR fog color headroom (e.g. > 1.0) matching brdf.cg; clamp negative values to 0.
            var fogRgb = ToLinClamp(settings.FogColor, 1.0f, 0.0f, 4.0f);
            if (globalFog > 0.001f && globalFogTint > 0.001f)
            {
                fogRgb = EvaluateGlobalFogTintColor(globalFogTint);
            }
            _fogColor = new Vector4(fogRgb, Math.Max(fogStrength, globalFog > 0.001f ? globalFog : 0f));
            _fogCcParams = new Vector4(
                float.IsFinite(settings.ZEffectAmount) ? settings.ZEffectAmount : 0f,
                float.IsFinite(settings.ZEffectBright) ? settings.ZEffectBright : 0f,
                float.IsFinite(settings.ZEffectContrast) ? settings.ZEffectContrast : 0.333f,
                0f);

            _rawFogNear = hasFogRange ? rawFogNear : 0f;
            _rawFogFar = hasFogRange ? rawFogFar : 0f;
            _hasCustomFog = hasFogRange;

            float aoScale = float.IsFinite(settings.BakedAOScale) ? settings.BakedAOScale : 1.0f;
            float aoBias = float.IsFinite(settings.BakedAOBias) ? settings.BakedAOBias : 0.0f;
            if (MathF.Abs(aoScale) < 1e-4f && MathF.Abs(aoBias) < 1e-4f)
            {
                aoScale = 1.0f;
                aoBias = 0.0f;
            }
            _aoShadowParams = new Vector4(aoScale, aoBias, 0f, 0f);

            var defaultAtmo = new Vector3(0.36f, 0.74f, 1.0f);
            var atmoFogRgb = new Vector3(Math.Clamp(fogRgb.X, 0f, 1f), Math.Clamp(fogRgb.Y, 0f, 1f), Math.Clamp(fogRgb.Z, 0f, 1f));
            _atmoColor = Vector3.Lerp(defaultAtmo, atmoFogRgb, 0.55f);
            _shadowMapDirty = true;
            _staticShadowDirty = true;
            _backdropBlurCacheValid = false;
        }

        // LBP Earth radius is ~1650 world units; map raw LevelSettings fog distances into scene units
        // matching brdf.cg's full-strength linear fog ramp (0..1).
        internal const float LbpEarthWorldRadius = 1650f;

        internal static (float FogNear, float FogFar, float FogStrength, bool HasFogRange) ComputePlanetFogParams(
            float rawFogNear, float rawFogFar, float globeRadius)
        {
            bool hasFogRange = float.IsFinite(rawFogNear) && float.IsFinite(rawFogFar) &&
                               rawFogNear >= 0f && rawFogFar > rawFogNear;
            if (!hasFogRange)
                return (24f, 110f, 0f, false);

            float scale = (float.IsFinite(globeRadius) && globeRadius > 0f ? globeRadius : 1.65f) / LbpEarthWorldRadius;
            float fogNear = rawFogNear * scale;
            float fogFar = rawFogFar * scale;
            return (fogNear, fogFar, 1.0f, true);
        }

        internal static (float FogNear, float FogFar, float FogStrength) ComputeBackdropFogParams(
            float rawFogNear, float rawFogFar, float backdropScale, bool hasCustomFog, float globalFogFactor = 0f)
        {
            float scale = float.IsFinite(backdropScale) && backdropScale > 0f ? backdropScale : 0.008f;
            if (globalFogFactor > 0.001f)
            {
                float gf = Math.Clamp(globalFogFactor, 0f, 1f);
                float gFar = Math.Clamp(110f * (1f - gf * 0.78f), 18f, 160f);
                float gNear = Math.Clamp(18f * (1f - gf), 0f, gFar - 8f);
                return (gNear, Math.Max(gNear + 0.01f, gFar), Math.Max(gf, hasCustomFog ? 1.0f : gf));
            }

            if (!hasCustomFog || !float.IsFinite(rawFogNear) || !float.IsFinite(rawFogFar) ||
                rawFogNear < 0f || rawFogFar <= rawFogNear)
                return (24f, 110f, 0f);

            float bFogNear = Math.Clamp(rawFogNear * scale, 0f, 180f);
            float bFogFar = Math.Clamp(rawFogFar * scale, bFogNear + 0.01f, 260f);
            return (bFogNear, bFogFar, 1.0f);
        }

        public void SetGlobeProcedural(BitmapSource texture, double radius)
        {
            ClearList(_globeDraws, _ownedGlobeMeshes, _ownedGlobeTextures);
            _globeRadius = (float)radius;
            _useRealEarthStickers = false;
            _shadowMapDirty = true;

            var sphere = EarthGeometryHelper.BuildSphereMeshData(radius, lonSegments: 96, latSegments: 48);
            var verts = new Vertex[sphere.Positions.Length];
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i] = new Vertex
                {
                    Position = ToVec3(sphere.Positions[i]),
                    Normal = ToVec3(sphere.Normals[i]),
                    Uv0 = new Vector2((float)sphere.TextureCoordinates[i].X, (float)sphere.TextureCoordinates[i].Y),
                    UvDecal = new Vector2((float)sphere.TextureCoordinates[i].X, (float)sphere.TextureCoordinates[i].Y)
                };
            }
            ComputeTangents(verts, sphere.TriangleIndices);
            var gpuMesh = CreateGpuMesh(verts, sphere.TriangleIndices, isDynamic: false, keepCpuGeometry: true);
            _ownedGlobeMeshes.Add(gpuMesh);
            var tex = CreateTextureFromBitmap(texture);
            _ownedGlobeTextures.Add(tex);
            _drawBucketsDirty = true;

            _globeDraws.Add(new DrawItem
            {
                Mesh = gpuMesh,
                DiffuseTex = tex,
                SpecPower = 26f,
                SpecIntensity = 0.24f,
                ReflectiveSheen = 0.08f,
                FresnelPower = 3.2f,
                FresnelMult = 0.85f
            });
            UpdateHasActiveAnimations();
        }

        public void SetGlobeProcedural(byte[] bgraPixels, int width, int height, double radius)
        {
            ClearList(_globeDraws, _ownedGlobeMeshes, _ownedGlobeTextures);
            _globeRadius = (float)radius;
            _useRealEarthStickers = false;
            _shadowMapDirty = true;

            var sphere = EarthGeometryHelper.BuildSphereMeshData(radius, lonSegments: 96, latSegments: 48);
            var verts = new Vertex[sphere.Positions.Length];
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i] = new Vertex
                {
                    Position = ToVec3(sphere.Positions[i]),
                    Normal = ToVec3(sphere.Normals[i]),
                    Uv0 = new Vector2((float)sphere.TextureCoordinates[i].X, (float)sphere.TextureCoordinates[i].Y),
                    UvDecal = new Vector2((float)sphere.TextureCoordinates[i].X, (float)sphere.TextureCoordinates[i].Y)
                };
            }
            ComputeTangents(verts, sphere.TriangleIndices);
            var gpuMesh = CreateGpuMesh(verts, sphere.TriangleIndices, isDynamic: false, keepCpuGeometry: true);
            _ownedGlobeMeshes.Add(gpuMesh);
            var tex = CreateTextureFromBgra(bgraPixels, width, height);
            _ownedGlobeTextures.Add(tex);
            _drawBucketsDirty = true;

            _globeDraws.Add(new DrawItem
            {
                Mesh = gpuMesh,
                DiffuseTex = tex,
                SpecPower = 26f,
                SpecIntensity = 0.24f,
                ReflectiveSheen = 0.08f,
                FresnelPower = 3.2f,
                FresnelMult = 0.85f
            });
            UpdateHasActiveAnimations();
        }

        public void UpdateProceduralGlobeTexture(BitmapSource texture)
        {
            if (_useRealEarthStickers || _globeDraws.Count == 0) return;
            var newTex = CreateTextureFromBitmap(texture);
            _globeDraws[0].DiffuseTex = newTex;
            foreach (var old in _ownedGlobeTextures) old.Dispose();
            _ownedGlobeTextures.Clear();
            _ownedGlobeTextures.Add(newTex);
        }

        public void SetGlobeAsset(LbpCommonMeshes.LoadedLbpMeshAsset asset, double targetRadius, int editorColorArgb = -1)
        {
            ClearList(_globeDraws, _ownedGlobeMeshes, _ownedGlobeTextures);
            _globeRadius = (float)targetRadius;
            _useRealEarthStickers = true;
            _shadowMapDirty = true;
            var decalBounds = LbpCommonMeshes.GetEffectiveDecalUvBounds(asset);
            _stickerAtlasIsMultiTile = decalBounds.Left < -0.01 || decalBounds.Top < -0.01 || decalBounds.Right > 1.01 || decalBounds.Bottom > 1.01;

            double scale = targetRadius / Math.Max(1e-5, asset.BoundsRadius);
            var world = Matrix4x4.CreateTranslation(-(float)asset.BoundsCenter.X, -(float)asset.BoundsCenter.Y, -(float)asset.BoundsCenter.Z)
                      * Matrix4x4.CreateScale((float)scale);

            var meshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());
            AddAssetDraws(asset, world, new Vector3(0.25f, 0.50f, 0.69f), _globeDraws, _ownedGlobeMeshes, _ownedGlobeTextures, allowStickerOverlay: true, checkSeamlessTiling: true, surfaceSoftness: 0f, editorColorArgb: editorColorArgb, meshCache: meshCache);
            UpdateHasActiveAnimations();
        }

        public void SetStickerOverlay(BitmapSource? stickerAtlas)
        {
            _stickerAtlasTex?.Dispose();
            _stickerAtlasTex = stickerAtlas != null ? CreateTextureFromBitmap(stickerAtlas) : null;
        }

        public void SetStickerOverlay(byte[]? premulSrgbBgra, int width, int height)
        {
            _stickerAtlasTex?.Dispose();
            _stickerAtlasTex = (premulSrgbBgra != null && width > 0 && height > 0)
                ? CreateTextureFromBgra(premulSrgbBgra, width, height)
                : null;
        }

        public int SetStickerOverlayFromDecals(
            IReadOnlyList<PlanetDecalInfo>? decals,
            IReadOnlyDictionary<string, DecodedStickerImage>? stickerCache,
            System.Windows.Rect? uvBounds)
        {
            _stickerAtlasTex?.Dispose();
            if (decals == null || decals.Count == 0 || stickerCache == null || stickerCache.Count == 0)
            {
                _stickerAtlasTex = null;
                return 0;
            }
            int size = uvBounds is { IsEmpty: false } sb && (sb.Width > 1.5 || sb.Height > 1.5) ? 2048 : 1024;
            _stickerAtlasTex = BakeStickerAtlasGpu(size, size, decals, stickerCache, uvBounds, out int applied);
            return applied;
        }

        public void SetMoonStickerOverlay(BitmapSource? stickerAtlas)
        {
            _moonStickerAtlasTex?.Dispose();
            _moonStickerAtlasTex = stickerAtlas != null ? CreateTextureFromBitmap(stickerAtlas) : null;
        }

        public void SetMoonStickerOverlay(byte[]? premulSrgbBgra, int width, int height)
        {
            _moonStickerAtlasTex?.Dispose();
            _moonStickerAtlasTex = (premulSrgbBgra != null && width > 0 && height > 0)
                ? CreateTextureFromBgra(premulSrgbBgra, width, height)
                : null;
        }

        public int SetMoonStickerOverlayFromDecals(
            IReadOnlyList<PlanetDecalInfo>? decals,
            IReadOnlyDictionary<string, DecodedStickerImage>? stickerCache,
            System.Windows.Rect? uvBounds)
        {
            _moonStickerAtlasTex?.Dispose();
            if (decals == null || decals.Count == 0 || stickerCache == null || stickerCache.Count == 0)
            {
                _moonStickerAtlasTex = null;
                return 0;
            }
            int size = uvBounds is { IsEmpty: false } sb && (sb.Width > 1.5 || sb.Height > 1.5) ? 2048 : 1024;
            _moonStickerAtlasTex = BakeStickerAtlasGpu(size, size, decals, stickerCache, uvBounds, out int applied);
            return applied;
        }

        /// <summary>
        /// Bakes planet/moon decals directly on the GPU (matching cwlib-gl's DecalBaker.java):
        /// composites BCn/BGRA sticker quads in linear light space onto a transient RGBA16F target
        /// with wrap-around, then resolves to a premultiplied sRGB B8G8R8A8_UNorm atlas with mipmaps.
        /// </summary>
        private GpuTexture? BakeStickerAtlasGpu(
            int width,
            int height,
            IReadOnlyList<PlanetDecalInfo> decals,
            IReadOnlyDictionary<string, DecodedStickerImage> stickerCache,
            System.Windows.Rect? uvBounds,
            out int appliedCount)
        {
            appliedCount = 0;
            if (_disposed || decals.Count == 0) return null;

            bool isMultiTileBounds = uvBounds is { IsEmpty: false } b &&
                                     b.Width > 1e-4 && b.Height > 1e-4 &&
                                     (b.Left < -0.01 || b.Top < -0.01 || b.Right > 1.01 || b.Bottom > 1.01);
            bool clampV = isMultiTileBounds || uvBounds.HasValue;

            // Upload each unique sticker texture referenced by this decal list once (directly BCn if compressed).
            var localTextures = new Dictionary<string, GpuTexture>(StringComparer.OrdinalIgnoreCase);
            var ownedTempTextures = new List<GpuTexture>();
            var verts = new List<DecalVertex>(decals.Count * 8);
            var indices = new List<int>(decals.Count * 12);
            var drawCmds = new List<(GpuTexture Tex, int FirstIndex, int IndexCount, Vector4 Tint)>(decals.Count);

            try
            {
                foreach (var d in decals)
                {
                    string key = d.TextureRef.DisplayKey;
                    if (!localTextures.TryGetValue(key, out var gpuTex))
                    {
                        if (!stickerCache.TryGetValue(key, out var img) || img.Width <= 0 || img.Height <= 0)
                            continue;
                        gpuTex = img.Compressed != null
                            ? CreateTextureFromCompressed(img.Compressed)
                            : CreateTextureFromBgra(img.BgraPixels, img.Width, img.Height);
                        localTextures[key] = gpuTex;
                        ownedTempTextures.Add(gpuTex);
                    }

                    double xVecU = d.XVecU;
                    double xVecV = d.XVecV;
                    double yVecU = d.YVecU;
                    double yVecV = d.YVecV;
                    double centerU, centerV;
                    if (isMultiTileBounds)
                    {
                        var bounds = uvBounds!.Value;
                        double invW = 1.0 / bounds.Width;
                        double invH = 1.0 / bounds.Height;
                        centerU = (d.U - bounds.Left) * invW;
                        centerV = (d.V - bounds.Top) * invH;
                        xVecU *= invW;
                        xVecV *= invH;
                        yVecU *= invW;
                        yVecV *= invH;
                    }
                    else
                    {
                        centerU = ((d.U % 1.0) + 1.0) % 1.0;
                        centerV = clampV ? d.V : (((d.V % 1.0) + 1.0) % 1.0);
                    }

                    double det = xVecU * yVecV - yVecU * xVecV;
                    if (Math.Abs(det) < 1e-10) continue;

                    float halfSpanU = (float)(Math.Abs(xVecU) + Math.Abs(yVecU));
                    float halfSpanV = (float)(Math.Abs(xVecV) + Math.Abs(yVecV));
                    float cu = (float)centerU;
                    float cv = (float)centerV;
                    float xu = (float)xVecU, xv = (float)xVecV;
                    float yu = (float)yVecU, yv = (float)yVecV;

                    int minDu = 0, maxDu = 0;
                    int minDv = 0, maxDv = 0;
                    if (isMultiTileBounds)
                    {
                        if (cu + halfSpanU < 0f || cu - halfSpanU > 1f || cv + halfSpanV < 0f || cv - halfSpanV > 1f)
                            continue;
                    }
                    else
                    {
                        if (cu - halfSpanU < 0f) maxDu = 1;
                        if (cu + halfSpanU > 1f) minDu = -1;
                        if (!clampV)
                        {
                            if (cv - halfSpanV < 0f) maxDv = 1;
                            if (cv + halfSpanV > 1f) minDv = -1;
                        }
                        else if (cv + halfSpanV < 0f || cv - halfSpanV > 1f)
                        {
                            continue;
                        }
                    }

                    int firstIdx = indices.Count;
                    for (int dv = minDv; dv <= maxDv; dv++)
                    {
                        for (int du = minDu; du <= maxDu; du++)
                        {
                            float ox = cu + du;
                            float oy = cv + dv;
                            int baseV = verts.Count;
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox - xu - yu, oy - xv - yv), TexUv = new Vector2(0f, 0f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox + xu - yu, oy + xv - yv), TexUv = new Vector2(1f, 0f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox + xu + yu, oy + xv + yv), TexUv = new Vector2(1f, 1f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox - xu + yu, oy - xv + yv), TexUv = new Vector2(0f, 1f) });
                            indices.Add(baseV + 0); indices.Add(baseV + 1); indices.Add(baseV + 2);
                            indices.Add(baseV + 0); indices.Add(baseV + 2); indices.Add(baseV + 3);
                        }
                    }

                    PlanetTextureCompositor.ComputeTintMultipliers(d.ColorRgb565, out float tr, out float tg, out float tb);
                    float scorch = d.ScorchMark ? 0.58f : 1f;
                    drawCmds.Add((gpuTex, firstIdx, indices.Count - firstIdx, new Vector4(tr * scorch, tg * scorch, tb * scorch, 1f)));
                    appliedCount++;
                }

                if (drawCmds.Count == 0 || verts.Count == 0)
                    return null;

                using var vb = _device.CreateBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verts), BindFlags.VertexBuffer);
                using var ib = _device.CreateBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(indices), BindFlags.IndexBuffer);

                using var linearTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R16G16B16A16_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
                });
                using var linearRtv = _device.CreateRenderTargetView(linearTex);
                using var linearSrv = _device.CreateShaderResourceView(linearTex);

                var atlasTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 0,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    MiscFlags = ResourceOptionFlags.GenerateMips
                });
                var atlasRtv = _device.CreateRenderTargetView(atlasTex);
                var atlasSrv = _device.CreateShaderResourceView(atlasTex);

                try
                {
                    // Pass 1: Composite all decals in linear light space (premultiplied source-over).
                    _context.OMSetRenderTargets(linearRtv, null!);
                    _context.RSSetViewport(0, 0, width, height);
                    _context.ClearRenderTargetView(linearRtv, new Color4(0f, 0f, 0f, 0f));
                    _context.RSSetState(_rsNoCull);
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.IASetInputLayout(_decalLayout);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.IASetVertexBuffer(0, vb, (uint)Marshal.SizeOf<DecalVertex>());
                    _context.IASetIndexBuffer(ib, Format.R32_UInt, 0);
                    _context.VSSetShader(_decalVs);
                    _context.PSSetShader(_decalPs);
                    _context.PSSetConstantBuffer(0, _decalCb);
                    _context.PSSetSampler(0, _samplerClamp);

                    ID3D11ShaderResourceView? lastSrv = null;
                    for (int i = 0; i < drawCmds.Count; i++)
                    {
                        var cmd = drawCmds[i];
                        var tint = cmd.Tint;
                        WriteConstantBuffer(_decalCb, ref tint);
                        if (!ReferenceEquals(lastSrv, cmd.Tex.Srv))
                        {
                            lastSrv = cmd.Tex.Srv;
                            _context.PSSetShaderResource(0, cmd.Tex.Srv);
                        }
                        _context.DrawIndexed((uint)cmd.IndexCount, (uint)cmd.FirstIndex, 0);
                    }
                    _context.PSSetShaderResource(0, null!);

                    // Pass 2: Convert premultiplied linear -> premultiplied sRGB B8G8R8A8_UNorm + full mip chain.
                    _context.OMSetRenderTargets(atlasRtv, null!);
                    _context.ClearRenderTargetView(atlasRtv, new Color4(0f, 0f, 0f, 0f));
                    _context.OMSetBlendState(null!);
                    _context.IASetInputLayout(null!);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetShader(_decalResolvePs);
                    _context.PSSetShaderResource(0, linearSrv);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);
                    _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), null!);

                    _context.GenerateMips(atlasSrv);
                    return new GpuTexture { Texture = atlasTex, Srv = atlasSrv };
                }
                catch
                {
                    atlasSrv.Dispose();
                    atlasTex.Dispose();
                    throw;
                }
                finally
                {
                    atlasRtv.Dispose();
                }
            }
            finally
            {
                foreach (var t in ownedTempTextures) t.Dispose();
            }
        }

        public void SetMoonAsset(LbpCommonMeshes.LoadedLbpMeshAsset? asset, double targetRadius = 0.50, int editorColorArgb = -1)
        {
            ClearList(_moonDraws, _ownedMoonMeshes, _ownedMoonTextures);
            _hasMoon = asset != null;
            _moonRadius = (float)targetRadius;
            if (asset == null)
            {
                _moonStickerAtlasIsMultiTile = false;
                ClearList(_moonDecorDraws, _ownedMoonDecorMeshes, _ownedMoonDecorTextures);
                UpdateHasActiveAnimations();
                return;
            }

            var moonDecalBounds = LbpCommonMeshes.GetEffectiveDecalUvBounds(asset);
            _moonStickerAtlasIsMultiTile = moonDecalBounds.Left < -0.01 || moonDecalBounds.Top < -0.01 || moonDecalBounds.Right > 1.01 || moonDecalBounds.Bottom > 1.01;

            double scale = targetRadius / Math.Max(1e-5, asset.BoundsRadius);
            var world = Matrix4x4.CreateTranslation(-(float)asset.BoundsCenter.X, -(float)asset.BoundsCenter.Y, -(float)asset.BoundsCenter.Z)
                      * Matrix4x4.CreateScale((float)scale)
                      * Matrix4x4.CreateTranslation(_moonCenter);

            var meshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());
            AddAssetDraws(asset, world, new Vector3(0.71f, 0.73f, 0.78f), _moonDraws, _ownedMoonMeshes, _ownedMoonTextures, allowStickerOverlay: false, checkSeamlessTiling: true, surfaceSoftness: 0.15f, editorColorArgb: editorColorArgb, meshCache: meshCache, isMoon: true);
            UpdateHasActiveAnimations();
        }

        public void SetMoonDecorations(
            IReadOnlyList<ViewModels.EarthViewerViewModel.LoadedEarthDecoration> decors,
            LbpCommonMeshes.LoadedLbpMeshAsset? moonAsset,
            double moonRadius = 0.50)
        {
            ClearList(_moonDecorDraws, _ownedMoonDecorMeshes, _ownedMoonDecorTextures);
            if (moonAsset == null || decors.Count == 0)
            {
                UpdateHasActiveAnimations();
                return;
            }

            double scale = moonRadius / Math.Max(1e-5, moonAsset.BoundsRadius);
            var moonWorld = Matrix4x4.CreateTranslation(-(float)moonAsset.BoundsCenter.X, -(float)moonAsset.BoundsCenter.Y, -(float)moonAsset.BoundsCenter.Z)
                          * Matrix4x4.CreateScale((float)scale)
                          * Matrix4x4.CreateTranslation(_moonCenter);
            var meshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());

            for (int i = 0; i < decors.Count; i++)
            {
                var d = decors[i];
                var parentBonePose = LbpCommonMeshes.GetBoneLocalPose(moonAsset, d.Info.ParentBone);
                var decorMatrix = ToMat4(LbpCommonMeshes.BuildDecorationMatrix(d.Asset, d.Info.Offset, parentBonePose));
                var world = decorMatrix * moonWorld;
                AddAssetDraws(d.Asset, world, new Vector3(0.78f, 0.82f, 0.88f), _moonDecorDraws, _ownedMoonDecorMeshes, _ownedMoonDecorTextures, allowStickerOverlay: false, checkSeamlessTiling: false, surfaceSoftness: 0.72f, editorColorArgb: d.Info.EditorColor, preBakedDiffuses: d.BakedDiffuseOverrides, hasShadow: d.Info.HasShadow, castShadows: d.Info.CastShadows, meshCache: meshCache);
            }

            UpdateHasActiveAnimations();
        }

        public void SetDecorations(
            IReadOnlyList<ViewModels.EarthViewerViewModel.LoadedEarthDecoration> decors,
            LbpCommonMeshes.LoadedLbpMeshAsset? earthAsset,
            bool showLayers,
            double globeRadius)
        {
            ClearList(_decorDraws, _ownedDecorMeshes, _ownedDecorTextures);
            _softbodyBindings.Clear();
            _shadowMapDirty = true;
            if (decors.Count == 0)
            {
                UpdateHasActiveAnimations();
                return;
            }
            var meshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());

            if (earthAsset != null && showLayers)
            {
                double earthScale = globeRadius / Math.Max(1e-5, earthAsset.BoundsRadius);
                var earthXform = Matrix4x4.CreateTranslation(-(float)earthAsset.BoundsCenter.X, -(float)earthAsset.BoundsCenter.Y, -(float)earthAsset.BoundsCenter.Z)
                               * Matrix4x4.CreateScale((float)earthScale);

                for (int i = 0; i < decors.Count; i++)
                {
                    var d = decors[i];
                    var parentBonePose = LbpCommonMeshes.GetBoneLocalPose(earthAsset, d.Info.ParentBone);
                    var decorMatrix = ToMat4(LbpCommonMeshes.BuildDecorationMatrix(d.Asset, d.Info.Offset, parentBonePose));
                    var world = decorMatrix * earthXform;
                    List<(GpuMesh, int[])>? sbTargets = d.Asset.SoftbodyData?.HasActiveSimulation == true ? [] : null;
                    AddAssetDraws(d.Asset, world, new Vector3(0.78f, 0.82f, 0.88f), _decorDraws, _ownedDecorMeshes, _ownedDecorTextures, allowStickerOverlay: false, checkSeamlessTiling: false, surfaceSoftness: 0.72f, editorColorArgb: d.Info.EditorColor, preBakedDiffuses: d.BakedDiffuseOverrides, hasShadow: d.Info.HasShadow, castShadows: d.Info.CastShadows, softbodyTargets: sbTargets, meshCache: meshCache);
                    if (sbTargets is { Count: > 0 } && d.Asset.SoftbodyData != null)
                        _softbodyBindings.Add(new SoftbodyBinding { Solver = new EarthSoftbodySolver(d.Asset.SoftbodyData, i * 1.37f), LocalWorld = world, Targets = sbTargets });
                }
            }
            else
            {
                for (int i = 0; i < decors.Count; i++)
                {
                    var d = decors[i];
                    var m = d.Info.Offset;
                    var dir = new Vector3D(m.OffsetX, m.OffsetY, m.OffsetZ);
                    if (dir.LengthSquared < 1e-6)
                        dir = EarthGeometryHelper.GetCraterNormal(d.Info.ParentTriVert >= 0 ? d.Info.ParentTriVert : i, 1);
                    else
                        dir.Normalize();

                    EarthGeometryHelper.ComputeTangentBasis(dir, out var right, out var up);
                    var surfacePt = new Point3D(dir.X * globeRadius, dir.Y * globeRadius, dir.Z * globeRadius);
                    double targetRadius = Math.Clamp(0.14 * d.Info.DecorationScale, 0.06, 0.42);
                    double scale = targetRadius / Math.Max(1e-5, d.Asset.BoundsRadius);

                    var placement = LbpCommonMeshes.BuildSurfacePlacementTransform(
                        surfacePt, dir, right, up, d.Info.DecorationAngle, uniformScale: 1.0, reversed: d.Info.Reversed, localNegYOutward: true);
                    var localWorld = Matrix4x4.CreateScale((float)scale) * ToMat4(placement.Value);
                    List<(GpuMesh, int[])>? sbTargets = d.Asset.SoftbodyData?.HasActiveSimulation == true ? [] : null;
                    AddAssetDraws(d.Asset, localWorld, new Vector3(0.78f, 0.82f, 0.88f), _decorDraws, _ownedDecorMeshes, _ownedDecorTextures, allowStickerOverlay: false, checkSeamlessTiling: false, surfaceSoftness: 0.72f, editorColorArgb: d.Info.EditorColor, preBakedDiffuses: d.BakedDiffuseOverrides, hasShadow: d.Info.HasShadow, castShadows: d.Info.CastShadows, softbodyTargets: sbTargets, meshCache: meshCache);
                    if (sbTargets is { Count: > 0 } && d.Asset.SoftbodyData != null)
                        _softbodyBindings.Add(new SoftbodyBinding { Solver = new EarthSoftbodySolver(d.Asset.SoftbodyData, i * 1.37f), LocalWorld = localWorld, Targets = sbTargets });
                }
            }
            UpdateHasActiveAnimations();
        }

        public void SetBackdropAssets(
            IReadOnlyList<LbpCommonMeshes.LoadedLbpMeshAsset> assets,
            IReadOnlyList<LbpSpriteLightInfo>? spriteLights = null,
            IReadOnlyDictionary<string, DecodedStickerImage>? spriteLightFalloffs = null,
            Vector3 backdropOffset = default)
        {
            ClearList(_backdropDraws, _ownedBackdropMeshes, _ownedBackdropTextures);
            _skelAnimBindings.Clear();
            _spriteLightBindings.Clear();
            _spriteLightData = default;
            _shaderSpriteLightCount = 0;
            _spriteLightCbDirty = true;
            if (assets.Count == 0 && (spriteLights == null || spriteLights.Count == 0))
            {
                _backdropScale = 0.008f;
                UpdateHasActiveAnimations();
                return;
            }

            // Transform all 8 AABB corners by WorldTransform so rotated/scaled multi-mesh plans
            // compute accurate bounds instead of assuming axis-aligned unscaled BoundsRadius.
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            foreach (var asset in assets)
            {
                var c = asset.BoundsCenter;
                double r = Math.Max(1e-5, asset.BoundsRadius);
                var wt = asset.WorldTransform;
                for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    var corner = new Point3D(c.X + sx * r, c.Y + sy * r, c.Z + sz * r);
                    if (wt.HasValue) corner = wt.Value.Transform(corner);
                    if (corner.X < minX) minX = corner.X;
                    if (corner.Y < minY) minY = corner.Y;
                    if (corner.Z < minZ) minZ = corner.Z;
                    if (corner.X > maxX) maxX = corner.X;
                    if (corner.Y > maxY) maxY = corner.Y;
                    if (corner.Z > maxZ) maxZ = corner.Z;
                }
            }

            if (!double.IsFinite(minX))
            {
                minX = minY = minZ = -10;
                maxX = maxY = maxZ = 10;
            }

            var center = new Vector3((float)((minX + maxX) * 0.5), (float)((minY + maxY) * 0.5), (float)((minZ + maxZ) * 0.5));
            double maxExtent = Math.Max(1e-5, new Vector3D(maxX - minX, maxY - minY, maxZ - minZ).Length * 0.5);
            float scale = (float)(56.0 / maxExtent);
            _backdropScale = scale;

            // LBP world/backdrop meshes are already Y-up with the stage facing +Z (back wall toward -Z).
            var clampedOffset = new Vector3(
                float.IsFinite(backdropOffset.X) ? Math.Clamp(backdropOffset.X * scale, -40f, 40f) : 0f,
                float.IsFinite(backdropOffset.Y) ? Math.Clamp(backdropOffset.Y * scale, -40f, 40f) : 0f,
                float.IsFinite(backdropOffset.Z) ? Math.Clamp(backdropOffset.Z * scale, -40f, 40f) : 0f);
            var rot = Matrix4x4.Identity;
            var norm = Matrix4x4.CreateTranslation(-center) * Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(clampedOffset) * rot;

            var meshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());
            foreach (var asset in assets)
            {
                var world = asset.WorldTransform.HasValue ? ToMat4(asset.WorldTransform.Value) * norm : norm;
                bool isSkelAnimated = asset.Animation?.Animation.HasValidAnimation == true &&
                                      asset.RawMeshData != null &&
                                      asset.RawMeshData.Bones.Length > 0 &&
                                      asset.RawMeshData.SkinStream.Length == asset.RawMeshData.NumVerts * 16 &&
                                      asset.Animation.Animation.HasAnyMatchingBone(asset.RawMeshData.Bones);
                List<(GpuMesh Mesh, int[] SrcIndices)>? animTargets = isSkelAnimated ? [] : null;
                AddAssetDraws(
                    asset,
                    world,
                    new Vector3(0.16f, 0.19f, 0.28f),
                    _backdropDraws,
                    _ownedBackdropMeshes,
                    _ownedBackdropTextures,
                    allowStickerOverlay: false,
                    editorColorArgb: asset.EditorColor,
                    softbodyTargets: animTargets,
                    meshCache: meshCache,
                    isBackdrop: true);

                if (animTargets is { Count: > 0 } && isSkelAnimated && asset.Animation != null && asset.RawMeshData != null)
                {
                    var raw = asset.RawMeshData;
                    var bones = raw.Bones;
                    int rootIdx = 0;
                    for (int bi = 0; bi < bones.Length; bi++)
                    {
                        if (bones[bi].Parent == -1) { rootIdx = bi; break; }
                    }

                    var skin = raw.SkinStream;
                    var compiledTargets = new List<SkelAnimTarget>(animTargets.Count);
                    foreach (var (mesh, srcIndices) in animTargets)
                    {
                        if (!mesh.IsDynamic || mesh.CpuVertices == null) continue;
                        int vCount = Math.Min(mesh.CpuVertices.Length, srcIndices.Length);
                        var restPos = new Vector3[vCount];
                        var restNorm = new Vector3[vCount];
                        var restTan = new Vector4[vCount];
                        var j0 = new int[vCount];
                        var j1 = new int[vCount];
                        var j2 = new int[vCount];
                        var j3 = new int[vCount];
                        var weights = new Vector4[vCount];
                        bool hasRawTan = raw.Tangents.Length == raw.NumVerts;

                        for (int vi = 0; vi < vCount; vi++)
                        {
                            int si = srcIndices[vi];
                            if ((uint)si >= (uint)raw.NumVerts) continue;
                            restPos[vi] = ToVec3(raw.Positions[si]);
                            restNorm[vi] = ToVec3(raw.Normals[si]);
                            restTan[vi] = hasRawTan
                                ? new Vector4((float)raw.Tangents[si].X, (float)raw.Tangents[si].Y, (float)raw.Tangents[si].Z, mesh.CpuVertices[vi].Tangent.W)
                                : mesh.CpuVertices[vi].Tangent;

                            int o = si * 16;
                            int bj0 = skin[o + 3];
                            int bj1 = skin[o + 7];
                            int bj2 = skin[o + 11];
                            int bj3 = skin[o + 15];
                            j0[vi] = (uint)bj0 < (uint)bones.Length ? bj0 : rootIdx;
                            j1[vi] = (uint)bj1 < (uint)bones.Length ? bj1 : rootIdx;
                            j2[vi] = (uint)bj2 < (uint)bones.Length ? bj2 : rootIdx;
                            j3[vi] = (uint)bj3 < (uint)bones.Length ? bj3 : rootIdx;

                            byte rw0 = skin[o + 2];
                            byte rw1 = skin[o + 1];
                            byte rw2 = skin[o + 0];
                            if (rw0 == 0xFF)
                            {
                                weights[vi] = new Vector4(1f, 0f, 0f, 0f);
                            }
                            else
                            {
                                int rw3 = Math.Max(0, 0xFF - rw2 - rw1 - rw0);
                                float sum = rw0 + rw1 + rw2 + rw3;
                                weights[vi] = sum > 0f
                                    ? new Vector4(rw0 / sum, rw1 / sum, rw2 / sum, rw3 / sum)
                                    : new Vector4(1f, 0f, 0f, 0f);
                            }
                        }

                        compiledTargets.Add(new SkelAnimTarget
                        {
                            Mesh = mesh,
                            RestPositions = restPos,
                            RestNormals = restNorm,
                            RestTangents = restTan,
                            J0 = j0,
                            J1 = j1,
                            J2 = j2,
                            J3 = j3,
                            Weights = weights
                        });
                    }

                    if (compiledTargets.Count > 0)
                    {
                        var preSkin = new Matrix4x4[bones.Length];
                        var preInvSkin = new Matrix4x4[bones.Length];
                        for (int bi = 0; bi < bones.Length; bi++)
                        {
                            preSkin[bi] = ToMat4(bones[bi].SkinPoseMatrix);
                            preInvSkin[bi] = ToMat4(bones[bi].InvSkinPoseMatrix);
                        }
                        _skelAnimBindings.Add(new SkelAnimBinding
                        {
                            AnimInfo = asset.Animation,
                            Bones = bones,
                            SkinMatrices = new Matrix4x4[bones.Length],
                            PrecomputedSkinPoses = preSkin,
                            PrecomputedInvSkinPoses = preInvSkin,
                            ScratchGlobals = new Matrix4x4[bones.Length],
                            ScratchComputed = new bool[bones.Length],
                            Targets = compiledTargets
                        });
                    }
                }
            }

            // Render PSpriteLight glow emitters as camera-facing additive radial billboards
            // and pick the top 8 brightest/largest lights for per-pixel backdrop illumination.
            if (spriteLights is { Count: > 0 })
            {
                var rankedLights = new List<(int Index, float Score)>(spriteLights.Count);
                for (int li = 0; li < spriteLights.Count; li++)
                {
                    var l = spriteLights[li];
                    rankedLights.Add((li, l.Multiplier * MathF.Max(1f, l.GlowRadius + l.SourceSize)));
                }
                rankedLights.Sort((a, b) => b.Score.CompareTo(a.Score));
                var slotByLightIndex = new Dictionary<int, int>(MaxShaderSpriteLights);
                int slotCount = Math.Min(MaxShaderSpriteLights, rankedLights.Count);
                for (int si = 0; si < slotCount; si++)
                    slotByLightIndex[rankedLights[si].Index] = si;
                _shaderSpriteLightCount = slotCount;

                EnsureSpriteGlowResources();
                if (_spriteQuadMesh != null && _spriteGlowTex != null)
                {
                    var groupTexSet = new HashSet<GpuTexture>(_ownedBackdropTextures);
                    for (int li = 0; li < spriteLights.Count; li++)
                    {
                        var light = spriteLights[li];
                        var wp = Vector3.Transform(ToVec3(light.WorldPosition), norm);
                        float glowRad = Math.Clamp((light.GlowRadius + light.SourceSize) * scale * 0.75f, 0.35f, 22.0f);
                        var lightWorld = Matrix4x4.CreateScale(glowRad) * Matrix4x4.CreateTranslation(wp);
                        float gain = Math.Clamp(light.Multiplier * 0.55f, 0.08f, 2.5f);
                        float r = Math.Clamp(light.Color.R, 0f, 4f);
                        float g = Math.Clamp(light.Color.G, 0f, 4f);
                        float b = Math.Clamp(light.Color.B, 0f, 4f);
                        var baseOn = new Vector4(r, g, b, Math.Clamp(gain * 0.65f, 0.08f, 1.0f));
                        var emOn = new Vector4(r, g, b, gain * 0.35f);

                        int shaderSlot = slotByLightIndex.TryGetValue(li, out int assigned) ? assigned : -1;
                        float shaderGain = Math.Clamp(light.Multiplier * 0.65f, 0.05f, 3.0f);
                        if (shaderSlot >= 0)
                        {
                            float lightRange = Math.Clamp((light.GlowRadius + light.SourceSize) * scale * 2.8f, 3.0f, 65.0f);
                            var spotDirVec = Vector4.Zero;
                            if (light.IsSpotlight && light.SpotDirection.HasValue)
                            {
                                var sd = Vector3.Normalize(ToVec3(light.SpotDirection.Value));
                                spotDirVec = new Vector4(sd, 0.707f); // ~45° half-angle spotlight cone
                            }
                            _spriteLightData.Set(shaderSlot, new Vector4(wp, lightRange), new Vector4(r * shaderGain, g * shaderGain, b * shaderGain, 0f), spotDirVec);
                        }

                        GpuTexture glowTex = _spriteGlowTex;
                        if (light.FalloffTexture.HasValue && spriteLightFalloffs != null &&
                            spriteLightFalloffs.TryGetValue(light.FalloffTexture.Value.DisplayKey, out var falloffImg))
                        {
                            var customTex = GetOrCreateTextureFromBgra(falloffImg, _ownedBackdropTextures, groupTexSet);
                            if (customTex != null) glowTex = customTex;
                        }

                        var drawItem = new DrawItem
                        {
                            Mesh = _spriteQuadMesh,
                            LocalWorld = lightWorld,
                            DiffuseTex = glowTex,
                            BaseColor = baseOn,
                            EmissiveColor = emOn,
                            AddressU = TextureAddressMode.Clamp,
                            AddressV = TextureAddressMode.Clamp,
                            IsTransparent = true,
                            IsAdditive = true,
                            IsTwoSided = true,
                            HasShadow = false,
                            ReceiveShadows = false,
                            IsBackdrop = true
                        };
                        _backdropDraws.Add(drawItem);

                        if (light.FlickerAmount > 0.001f || light.ColorOff.HasValue)
                        {
                            float gainOff = light.ColorOff.HasValue
                                ? Math.Clamp(light.MultiplierOff * 0.55f, 0f, 2.5f)
                                : gain * Math.Clamp(1f - light.FlickerAmount * 0.85f, 0.05f, 1f);
                            var cOff = light.ColorOff ?? light.Color;
                            float ro = Math.Clamp(cOff.R, 0f, 4f);
                            float go = Math.Clamp(cOff.G, 0f, 4f);
                            float bo = Math.Clamp(cOff.B, 0f, 4f);
                            _spriteLightBindings.Add(new SpriteLightBinding
                            {
                                Draw = drawItem,
                                BaseColorOn = baseOn,
                                BaseColorOff = new Vector4(ro, go, bo, Math.Clamp(gainOff * 0.65f, 0f, 1.0f)),
                                EmissiveOn = emOn,
                                EmissiveOff = new Vector4(ro, go, bo, gainOff * 0.35f),
                                OnSpeed = Math.Clamp(light.OnSpeed, 0.1f, 30f),
                                OffSpeed = Math.Clamp(light.OffSpeed, 0.1f, 30f),
                                FlickerProb = Math.Clamp(light.FlickerProb, 0f, 1f),
                                FlickerAmount = Math.Clamp(light.FlickerAmount, 0f, 1f),
                                Phase = li * 2.317f + wp.X * 0.13f + wp.Y * 0.07f,
                                ShaderSlot = shaderSlot,
                                ShaderGain = shaderGain
                            });
                        }
                    }
                }
                _spriteLightCbDirty = true;
            }
            UpdateHasActiveAnimations();
        }

        private void EnsureSpriteGlowResources()
        {
            if (_spriteQuadMesh != null && _spriteGlowTex != null) return;
            var quad = EarthGeometryHelper.BuildOrientedQuad(
                new Point3D(0, 0, 0),
                new Vector3D(0, 0, 1),
                new Vector3D(1, 0, 0),
                new Vector3D(0, 1, 0),
                1.0,
                1.0);
            _spriteQuadMesh = CreateGpuMeshFromWpf(quad);

            const int dim = 64;
            var px = new byte[dim * dim * 4];
            float half = (dim - 1) * 0.5f;
            for (int y = 0; y < dim; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < dim; x++)
                {
                    float dx = (x - half) / half;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    float falloff = Math.Clamp(1.0f - dist, 0f, 1f);
                    float glow = falloff * falloff * (3.0f - 2.0f * falloff);
                    byte v = (byte)Math.Clamp((int)MathF.Round(glow * 255f), 0, 255);
                    int i = (y * dim + x) * 4;
                    px[i + 0] = v;
                    px[i + 1] = v;
                    px[i + 2] = v;
                    px[i + 3] = v;
                }
            }
            _spriteGlowTex = CreateTextureFromBgra(px, dim, dim);
        }

        public void SetPolaroid(
            ImageSource? avatarImage,
            Point3D cardCenter,
            Vector3D frontNormal,
            Vector3D right,
            Vector3D up,
            double frameHalfW,
            double frameHalfH,
            double frameHalfThick,
            double photoHalf,
            double photoOffsetY)
        {
            ClearList(_polaroidDraws, _ownedPolaroidMeshes, _ownedPolaroidTextures);
            if (avatarImage == null) return;

            var frameMesh = EarthGeometryHelper.BuildOrientedSlab(cardCenter, frontNormal, right, up, frameHalfW, frameHalfH, frameHalfThick);
            var frameGpuMesh = CreateGpuMeshFromWpf(frameMesh);
            _ownedPolaroidMeshes.Add(frameGpuMesh);
            _polaroidDraws.Add(new DrawItem
            {
                Mesh = frameGpuMesh,
                BaseColor = new Vector4(0xC2 / 255f, 0xBD / 255f, 0xC8 / 255f, 1f),
                SpecPower = 14f,
                SpecIntensity = 0.06f,
                FresnelMult = 0.35f
            });

            var photoCenter = cardCenter + up * photoOffsetY + frontNormal * (frameHalfThick + 0.004);
            var photoMesh = EarthGeometryHelper.BuildOrientedQuad(photoCenter, frontNormal, right, up, photoHalf, photoHalf);
            var photoTex = CreateTextureFromImageSource(avatarImage);
            _ownedPolaroidTextures.Add(photoTex);

            var photoGpuMesh = CreateGpuMeshFromWpf(photoMesh);
            _ownedPolaroidMeshes.Add(photoGpuMesh);
            _polaroidDraws.Add(new DrawItem
            {
                Mesh = photoGpuMesh,
                DiffuseTex = photoTex,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                IsUnlit = true,
                IsTwoSided = false
            });
            UpdateHasActiveAnimations();
        }

        public List<BadgeHitHandle> SetBadges(
            IReadOnlyList<ResolvedEarthBadge> resolved,
            bool showPins,
            bool useAuthenticBadges,
            LbpCommonMeshes.LoadedLbpMeshAsset? levelBadgeAsset,
            LbpCommonMeshes.LoadedLbpMeshAsset? adventureBadgeAsset,
            Func<EarthSlotItem, System.Windows.Media.Color> getFrameColor,
            EarthSlotItem? selectedSlot)
        {
            ClearList(_badgeDraws, _ownedBadgeMeshes, _ownedBadgeTextures);
            _badgeHandles.Clear();

            var assetMeshCache = new Dictionary<MeshCacheKey, GpuMesh>(new MeshCacheKeyComparer());
            var texCache = new Dictionary<(ImageSource? Src, bool IsLocked, uint FallbackRgb), GpuTexture>();
            GpuTexture? GetIconTex(object? src, bool isLocked, System.Windows.Media.Color fallbackColor)
            {
                var img = src as ImageSource;
                if (img == null && !isLocked) return null;
                uint fallbackRgb = isLocked ? (((uint)fallbackColor.R << 16) | ((uint)fallbackColor.G << 8) | fallbackColor.B) : 0u;
                var key = (img, isLocked, fallbackRgb);
                if (texCache.TryGetValue(key, out var cached)) return cached;
                var bmp = CreateBadgeIconBitmap(img, isLocked, fallbackColor);
                var created = CreateTextureFromBitmap(bmp);
                texCache[key] = created;
                _ownedBadgeTextures.Add(created);
                return created;
            }

            foreach (var badge in resolved)
            {
                var slot = badge.Slot;

                if (showPins)
                {
                    var stalkTop = badge.BadgeCenter - badge.UnitNormal * 0.012;
                    var stalkMesh = EarthGeometryHelper.BuildPinStalk(badge.SurfacePoint, stalkTop, badge.Right, badge.Up);
                    var stalkGpuMesh = CreateGpuMeshFromWpf(stalkMesh);
                    _ownedBadgeMeshes.Add(stalkGpuMesh);
                    _badgeDraws.Add(new DrawItem
                    {
                        Mesh = stalkGpuMesh,
                        BaseColor = new Vector4(0.84f, 0.89f, 0.98f, 1.0f),
                        SpecPower = 24f,
                        SpecIntensity = 0.25f,
                        IsTwoSided = true
                    });
                }

                double borderPad = badge.HalfWidth * 0.14;
                var frameCenter = badge.BadgeCenter - badge.UnitNormal * 0.006;
                var frameColor = getFrameColor(slot);

                if (slot.Level.IsMmPick)
                {
                    var rosetteCenter = badge.BadgeCenter - badge.UnitNormal * 0.012;
                    var rosetteMesh = EarthGeometryHelper.BuildOrientedScallopedDisc(
                        rosetteCenter, badge.UnitNormal, badge.Right, badge.Up,
                        badge.HalfWidth + borderPad * 1.15, badge.HalfWidth * 0.11, lobes: 12);
                    var rosetteGpuMesh = CreateGpuMeshFromWpf(rosetteMesh);
                    _ownedBadgeMeshes.Add(rosetteGpuMesh);
                    _badgeDraws.Add(new DrawItem
                    {
                        Mesh = rosetteGpuMesh,
                        BaseColor = new Vector4(1.0f, 0.24f, 0.56f, 1.0f),
                        EmissiveColor = new Vector4(0.55f, 0.08f, 0.28f, 0.35f),
                        SpecPower = 28f,
                        SpecIntensity = 0.35f,
                        IsTwoSided = true
                    });
                }

                if (useAuthenticBadges)
                {
                    var badgeAsset = slot.IsAdventurePlanet
                        ? (adventureBadgeAsset ?? levelBadgeAsset)
                        : levelBadgeAsset;
                    if (badgeAsset != null)
                    {
                        double targetRad = badge.HalfWidth * 1.28;
                        double scale = targetRad / Math.Max(1e-5, badgeAsset.BoundsRadius);
                        var backingCenter = badge.BadgeCenter - badge.UnitNormal * 0.025;
                        var placement = LbpCommonMeshes.BuildSurfacePlacementTransform(
                            backingCenter, badge.UnitNormal, badge.Right, badge.Up, localNegYOutward: true);
                        var backingWorld = Matrix4x4.CreateTranslation(-(float)badgeAsset.BoundsCenter.X, -(float)badgeAsset.BoundsCenter.Y, -(float)badgeAsset.BoundsCenter.Z)
                                         * Matrix4x4.CreateScale((float)scale)
                                         * ToMat4(placement.Value);
                        AddAssetDraws(badgeAsset, backingWorld, ToVec3(frameColor), _badgeDraws, _ownedBadgeMeshes, _ownedBadgeTextures, allowStickerOverlay: false, meshCache: assetMeshCache);
                    }
                }

                var frameMesh = EarthGeometryHelper.BuildOrientedDisc(
                    frameCenter, badge.UnitNormal, badge.Right, badge.Up, badge.HalfWidth + borderPad, segments: 32);
                var frameGpuMesh = CreateGpuMeshFromWpf(frameMesh, keepCpuGeometry: true);
                _ownedBadgeMeshes.Add(frameGpuMesh);
                var frameDraw = new DrawItem
                {
                    Mesh = frameGpuMesh,
                    BaseColor = new Vector4(ToVec3(frameColor), 1.0f),
                    EmissiveColor = new Vector4(ToVec3(frameColor) * 0.14f, 1.0f),
                    SpecPower = 32f,
                    SpecIntensity = 0.32f,
                    IsTwoSided = true
                };
                _badgeDraws.Add(frameDraw);

                var iconMesh = EarthGeometryHelper.BuildOrientedDisc(
                    badge.BadgeCenter, badge.UnitNormal, badge.Right, badge.Up, badge.HalfWidth, segments: 32);
                var iconTex = GetIconTex(slot.IconSource, slot.Level.IsLocked, frameColor);
                var iconGpuMesh = CreateGpuMeshFromWpf(iconMesh, keepCpuGeometry: true);
                _ownedBadgeMeshes.Add(iconGpuMesh);
                var iconDraw = new DrawItem
                {
                    Mesh = iconGpuMesh,
                    DiffuseTex = iconTex,
                    BaseColor = iconTex != null ? Vector4.One : new Vector4(ToVec3(frameColor) * 0.55f, 1.0f),
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    IsUnlit = true,
                    IsTwoSided = false
                };
                _badgeDraws.Add(iconDraw);

                var handle = new BadgeHitHandle
                {
                    Slot = slot,
                    UnitNormal = badge.UnitNormal,
                    BaseFrameColor = frameColor,
                    FrameDraw = frameDraw,
                    IconDraw = iconDraw,
                    IconTexture = iconTex
                };
                _badgeHandles.Add(handle);

                if (selectedSlot == slot)
                    ApplyBadgeHighlight(handle, isSelected: true, isHovered: false);
            }

            UpdateHasActiveAnimations();
            return _badgeHandles;
        }

        public void UpdateBadgeIcon(BadgeHitHandle handle)
        {
            if (handle.Slot.IconSource is not ImageSource img && !handle.Slot.Level.IsLocked) return;
            var oldTex = handle.IconTexture;
            var bmp = CreateBadgeIconBitmap(handle.Slot.IconSource as ImageSource, handle.Slot.Level.IsLocked, handle.BaseFrameColor);
            var newTex = CreateTextureFromBitmap(bmp);
            _ownedBadgeTextures.Add(newTex);
            handle.IconTexture = newTex;
            handle.IconDraw.DiffuseTex = newTex;
            handle.IconDraw.BaseColor = Vector4.One;

            if (oldTex != null && !ReferenceEquals(oldTex, newTex))
            {
                bool stillUsed = false;
                for (int i = 0; i < _badgeHandles.Count; i++)
                {
                    if (ReferenceEquals(_badgeHandles[i].IconTexture, oldTex))
                    {
                        stillUsed = true;
                        break;
                    }
                }
                if (!stillUsed)
                {
                    for (int i = 0; i < _badgeDraws.Count; i++)
                    {
                        if (ReferenceEquals(_badgeDraws[i].DiffuseTex, oldTex))
                        {
                            stillUsed = true;
                            break;
                        }
                    }
                }
                if (!stillUsed)
                {
                    _ownedBadgeTextures.Remove(oldTex);
                    ReleaseTexture(oldTex);
                }
            }
        }

        private static readonly Geometry s_lockIconGeometry = CreateFrozenLockGeometry();

        private static Geometry CreateFrozenLockGeometry()
        {
            var g = Geometry.Parse("M9 11V7c0-2.76 2.24-5 5-5s5 2.24 5 5v4h1a2 2 0 0 1 2 2v10a2 2 0 0 1 -2 2H8a2 2 0 0 1 -2 -2V13a2 2 0 0 1 2 -2h1zm2 0h6V7a3 3 0 0 0 -6 0v4z");
            g.Freeze();
            return g;
        }

        /// <summary>
        /// Center-crops rectangular level icons to a square (matching WPF UniformToFill in LevelIconBadge)
        /// and, for locked levels, converts them to grayscale with the centered lock glyph and drop shadow.
        /// </summary>
        internal static BitmapSource CreateBadgeIconBitmap(ImageSource? source, bool isLocked, System.Windows.Media.Color fallbackColor)
        {
            BitmapSource? square = null;
            if (source is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                var (cx, cy, size) = EarthGeometryHelper.ComputeCenteredSquareCrop(bmp.PixelWidth, bmp.PixelHeight);
                if (size > 0 && (cx != 0 || cy != 0 || size != bmp.PixelWidth || size != bmp.PixelHeight))
                {
                    var cropped = new CroppedBitmap(bmp, new Int32Rect(cx, cy, size, size));
                    cropped.Freeze();
                    square = cropped;
                }
                else
                {
                    square = bmp;
                }
            }

            if (!isLocked)
            {
                if (square != null) return square;
                if (source != null)
                {
                    var dvRaw = new DrawingVisual();
                    using (var dc = dvRaw.RenderOpen())
                        dc.DrawImage(source, new System.Windows.Rect(0, 0, 256, 256));
                    var rtbRaw = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
                    rtbRaw.Render(dvRaw);
                    rtbRaw.Freeze();
                    return rtbRaw;
                }
                var empty = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
                empty.Freeze();
                return empty;
            }

            const int dim = 256;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                if (square != null)
                {
                    var gray = new FormatConvertedBitmap(square, PixelFormats.Gray8, null, 0);
                    gray.Freeze();
                    dc.DrawImage(gray, new System.Windows.Rect(0, 0, dim, dim));
                }
                else if (source != null)
                {
                    var tmpDv = new DrawingVisual();
                    using (var tmpDc = tmpDv.RenderOpen())
                        tmpDc.DrawImage(source, new System.Windows.Rect(0, 0, dim, dim));
                    var tmpRtb = new RenderTargetBitmap(dim, dim, 96, 96, PixelFormats.Pbgra32);
                    tmpRtb.Render(tmpDv);
                    tmpRtb.Freeze();
                    var gray = new FormatConvertedBitmap(tmpRtb, PixelFormats.Gray8, null, 0);
                    gray.Freeze();
                    dc.DrawImage(gray, new System.Windows.Rect(0, 0, dim, dim));
                }
                else
                {
                    var bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(
                        (byte)Math.Clamp((int)(fallbackColor.R * 0.55), 0, 255),
                        (byte)Math.Clamp((int)(fallbackColor.G * 0.55), 0, 255),
                        (byte)Math.Clamp((int)(fallbackColor.B * 0.55), 0, 255)));
                    bg.Freeze();
                    dc.DrawRectangle(bg, null, new System.Windows.Rect(0, 0, dim, dim));
                }

                // Match LevelIconBadge.xaml lock proportions (64x80 inside 180x180).
                var bounds = s_lockIconGeometry.Bounds;
                double targetW = dim * (64.0 / 180.0);
                double targetH = dim * (80.0 / 180.0);
                double lockScale = Math.Min(targetW / bounds.Width, targetH / bounds.Height);
                double drawW = bounds.Width * lockScale;
                double drawH = bounds.Height * lockScale;
                double tx = (dim - drawW) * 0.5 - bounds.X * lockScale;
                double ty = (dim - drawH) * 0.5 - bounds.Y * lockScale;

                double shadowOffsetY = dim * (2.0 / 180.0);
                for (int s = 3; s >= 1; s--)
                {
                    double padPx = dim * (s * 1.6 / 180.0);
                    var shadowBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(s == 1 ? 110 : s == 2 ? 75 : 40), 0, 0, 0));
                    shadowBrush.Freeze();
                    var sp = new System.Windows.Media.Pen(shadowBrush, padPx / lockScale);
                    sp.Freeze();
                    dc.PushTransform(new TranslateTransform(tx, ty + shadowOffsetY));
                    dc.PushTransform(new ScaleTransform(lockScale, lockScale));
                    dc.DrawGeometry(shadowBrush, sp, s_lockIconGeometry);
                    dc.Pop();
                    dc.Pop();
                }

                dc.PushTransform(new TranslateTransform(tx, ty));
                dc.PushTransform(new ScaleTransform(lockScale, lockScale));
                dc.DrawGeometry(System.Windows.Media.Brushes.White, null, s_lockIconGeometry);
                dc.Pop();
                dc.Pop();
            }

            var rtb = new RenderTargetBitmap(dim, dim, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        public void ApplyBadgeHighlight(BadgeHitHandle handle, bool isSelected, bool isHovered)
        {
            var c = ToVec3(handle.BaseFrameColor);
            if (isSelected)
            {
                handle.FrameDraw.BaseColor = Vector4.One;
                handle.FrameDraw.EmissiveColor = new Vector4(1.0f, 0.88f, 0.40f, 0.85f);
            }
            else if (isHovered)
            {
                handle.FrameDraw.BaseColor = new Vector4(0.86f, 0.96f, 1.0f, 1.0f);
                handle.FrameDraw.EmissiveColor = new Vector4(c * 0.65f, 0.70f);
            }
            else
            {
                handle.FrameDraw.BaseColor = new Vector4(c, 1.0f);
                handle.FrameDraw.EmissiveColor = new Vector4(c * 0.14f, 1.0f);
            }
        }

        public BadgeHitHandle? HitTestBadge(System.Windows.Point screenPos, double viewWidth, double viewHeight,
            Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg)
        {
            if (_badgeHandles.Count == 0 || viewWidth <= 1 || viewHeight <= 1)
                return null;

            double aspect = viewWidth / viewHeight;
            double halfTanX = Math.Tan(hFovDeg * 0.5 * (Math.PI / 180.0));
            double halfTanY = halfTanX / aspect;

            double ndcX = (screenPos.X / viewWidth) * 2.0 - 1.0;
            double ndcY = 1.0 - (screenPos.Y / viewHeight) * 2.0;

            var forward = Vector3.Normalize(ToVec3(lookDir));
            var right = Vector3.Cross(forward, ToVec3(upHint));
            right = right.LengthSquared() > 1e-8f ? Vector3.Normalize(right) : Vector3.UnitX;
            var up = Vector3.Normalize(Vector3.Cross(right, forward));

            var rayOrigin = ToVec3(camPos);
            var rayDir = Vector3.Normalize(forward + right * (float)(ndcX * halfTanX) + up * (float)(ndcY * halfTanY));

            float bestT = float.PositiveInfinity;
            BadgeHitHandle? bestHandle = null;

            // Check globe occlusion first so back-side badges can't be clicked through the planet.
            float globeT = RaycastList(_globeDraws, rayOrigin, rayDir, Matrix4x4.Identity);
            if (globeT < bestT) bestT = globeT;

            foreach (var handle in _badgeHandles)
            {
                float tf = RaycastMesh(handle.FrameDraw.Mesh, handle.FrameDraw.LocalWorld, rayOrigin, rayDir);
                if (tf < bestT)
                {
                    bestT = tf;
                    bestHandle = handle;
                }

                float ti = RaycastMesh(handle.IconDraw.Mesh, handle.IconDraw.LocalWorld, rayOrigin, rayDir);
                if (ti < bestT)
                {
                    bestT = ti;
                    bestHandle = handle;
                }
            }

            return bestHandle;
        }

        private static float RaycastList(List<DrawItem> list, Vector3 origin, Vector3 dir, Matrix4x4 parentWorld)
        {
            float best = float.PositiveInfinity;
            foreach (var item in list)
            {
                float t = RaycastMesh(item.Mesh, item.LocalWorld * parentWorld, origin, dir);
                if (t < best) best = t;
            }
            return best;
        }

        private static bool RayIntersectsSphere(Vector3 rayOrigin, Vector3 rayDir, Vector3 center, float radius)
        {
            var oc = rayOrigin - center;
            float b = Vector3.Dot(oc, rayDir);
            float c = Vector3.Dot(oc, oc) - radius * radius;
            if (c <= 0f) return true; // Origin inside sphere
            if (b > 0f) return false; // Sphere behind ray
            return b * b >= c;
        }

        private static float RaycastMesh(GpuMesh mesh, Matrix4x4 world, Vector3 rayOrigin, Vector3 rayDir)
        {
            var pos = mesh.CpuPositions;
            var idx = mesh.CpuIndices;
            if (pos.Length == 0 || idx.Length < 3)
                return float.PositiveInfinity;

            bool isIdentity = world == Matrix4x4.Identity;
            if (mesh.BoundsRadius > 0f)
            {
                Vector3 worldCenter;
                float worldRadius;
                if (isIdentity)
                {
                    worldCenter = mesh.BoundsCenter;
                    worldRadius = mesh.BoundsRadius;
                }
                else
                {
                    worldCenter = Vector3.Transform(mesh.BoundsCenter, world);
                    float sx = MathF.Sqrt(world.M11 * world.M11 + world.M12 * world.M12 + world.M13 * world.M13);
                    float sy = MathF.Sqrt(world.M21 * world.M21 + world.M22 * world.M22 + world.M23 * world.M23);
                    float sz = MathF.Sqrt(world.M31 * world.M31 + world.M32 * world.M32 + world.M33 * world.M33);
                    worldRadius = mesh.BoundsRadius * MathF.Max(sx, MathF.Max(sy, sz));
                }
                if (!RayIntersectsSphere(rayOrigin, rayDir, worldCenter, worldRadius))
                    return float.PositiveInfinity;
            }

            float bestT = float.PositiveInfinity;
            const float eps = 1e-6f;

            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                var p0 = isIdentity ? pos[idx[i]] : Vector3.Transform(pos[idx[i]], world);
                var p1 = isIdentity ? pos[idx[i + 1]] : Vector3.Transform(pos[idx[i + 1]], world);
                var p2 = isIdentity ? pos[idx[i + 2]] : Vector3.Transform(pos[idx[i + 2]], world);

                var e1 = p1 - p0;
                var e2 = p2 - p0;
                var h = Vector3.Cross(rayDir, e2);
                float a = Vector3.Dot(e1, h);
                if (MathF.Abs(a) < eps) continue;

                float f = 1f / a;
                var s = rayOrigin - p0;
                float u = f * Vector3.Dot(s, h);
                if (u < 0f || u > 1f) continue;

                var q = Vector3.Cross(s, e1);
                float v = f * Vector3.Dot(rayDir, q);
                if (v < 0f || u + v > 1f) continue;

                float t = f * Vector3.Dot(e2, q);
                if (t > eps && t < bestT)
                    bestT = t;
            }

            return bestT;
        }

        public void Render(Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg, double nearPlane, double farPlane, double timeSeconds)
        {
            if (_disposed || _rtv == null || _dsv == null || _msaaColorTex == null || _sharedResolveTex == null)
                return;

            var posV = ToVec3(camPos);
            var forward = Vector3.Normalize(ToVec3(lookDir));
            var right = Vector3.Cross(forward, ToVec3(upHint));
            right = right.LengthSquared() > 1e-8f ? Vector3.Normalize(right) : Vector3.UnitX;
            var up = Vector3.Normalize(Vector3.Cross(right, forward));
            var back = -forward;

            _cameraLockedBasis = new Matrix4x4(
                right.X, right.Y, right.Z, 0,
                up.X,    up.Y,    up.Z,    0,
                back.X,  back.Y,  back.Z,  0,
                0,       0,       0,       1);

            float aspect = (float)_width / Math.Max(1f, _height);
            float fovX = (float)(hFovDeg * (Math.PI / 180.0));
            float fovY = 2f * MathF.Atan(MathF.Tan(fovX * 0.5f) / aspect);

            var view = Matrix4x4.CreateLookAt(posV, posV + forward, up);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView(fovY, aspect, (float)nearPlane, (float)farPlane);
            var viewProj = view * proj;

            // Keep lighting anchored to the camera basis so orbiting rotates the globe under fixed lights.
            var sunWorld = Vector3.Normalize(Vector3.TransformNormal(_sunDirWorld, _cameraLockedBasis));

            // Step softbody decorations (e.g. garage_furry_dice.mol) before Pass 0 so both meshes and shadows animate live.
            bool softbodyUpdated = false;
            if (_softbodyBindings.Count > 0)
            {
                softbodyUpdated = UpdateSoftbodyMeshes(timeSeconds);
            }

            if (_skelAnimBindings.Count > 0)
            {
                UpdateBackdropAnimations(timeSeconds);
            }

            if (_spriteLightBindings.Count > 0)
            {
                UpdateSpriteLightFlicker(timeSeconds);
            }

            // Pass 0: Directional shadow map (globe + shadow-casting decorations).
            // Static casters are cached separately so a swaying softbody decoration only copies the
            // cached static depth buffer and re-rasterizes dynamic casters instead of the entire globe.
            bool hasShadowMap = _globeDraws.Count > 0 && _anyShadowReceivers;
            Matrix4x4 shadowViewProj = _lastShadowViewProj;
            bool hasDynamicCasters = _softbodyBindings.Count > 0;
            bool needStaticShadow = hasShadowMap && (
                _staticShadowDirty ||
                _shadowMapDirty ||
                !_lastHasShadowMap ||
                _lastShadowGlobeRadius != _globeRadius ||
                Vector3.DistanceSquared(sunWorld, _lastShadowSunWorld) > 1e-8f);
            bool needDynamicOnly = hasShadowMap && !needStaticShadow && hasDynamicCasters && softbodyUpdated;

            if (needStaticShadow || needDynamicOnly)
            {
                var lightUp = MathF.Abs(sunWorld.Y) > 0.9f ? Vector3.UnitZ : Vector3.UnitY;
                var lightView = Matrix4x4.CreateLookAt(sunWorld * 8.0f, Vector3.Zero, lightUp);
                float shadowExtent = _globeRadius + 1.35f;
                var lightProj = Matrix4x4.CreateOrthographic(shadowExtent * 2f, shadowExtent * 2f, 0.5f, 16.0f);
                shadowViewProj = lightView * lightProj;

                _context.PSSetShaderResource(12, null!);
                _context.RSSetViewport(0, 0, ShadowMapSize, ShadowMapSize);
                _context.RSSetState(_rsShadow);
                _context.OMSetDepthStencilState(_dsOpaque);
                _context.IASetInputLayout(_shadowLayout);
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _context.VSSetShader(_shadowVs);
                _context.PSSetShader(null!);
                _context.VSSetConstantBuffer(0, _shadowCb);

                if (needStaticShadow)
                {
                    if (hasDynamicCasters)
                    {
                        EnsureStaticShadowTarget();
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _staticShadowDsv!);
                        _context.ClearDepthStencilView(_staticShadowDsv!, DepthStencilClearFlags.Depth, 1.0f, 0);
                        DrawShadowList(_globeDraws, shadowViewProj);
                        DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: false);

                        _context.CopyResource(_shadowTex, _staticShadowTex!);
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                        DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: true);
                    }
                    else
                    {
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                        _context.ClearDepthStencilView(_shadowDsv, DepthStencilClearFlags.Depth, 1.0f, 0);
                        DrawShadowList(_globeDraws, shadowViewProj);
                        DrawShadowList(_decorDraws, shadowViewProj);
                    }
                }
                else
                {
                    _context.CopyResource(_shadowTex, _staticShadowTex!);
                    _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                    DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: true);
                }

                _lastShadowViewProj = shadowViewProj;
                _lastShadowSunWorld = sunWorld;
                _lastShadowGlobeRadius = _globeRadius;
                _lastHasShadowMap = true;
                _shadowMapDirty = false;
                _staticShadowDirty = false;
            }
            else if (!hasShadowMap)
            {
                _lastHasShadowMap = false;
            }

            var (bFogNear, bFogFar, bFogStr) = ComputeBackdropFogParams(_rawFogNear, _rawFogFar, _backdropScale, _hasCustomFog, _globalFogFactor);

            var frameData = new FrameConstants
            {
                ViewProj = Matrix4x4.Transpose(viewProj),
                CameraPos = new Vector4(posV, 1f),
                SunDir = new Vector4(sunWorld, 0f),
                SunColor = _sunColor,
                AmbientColor = _ambientColor,
                RimColor = _rimColor,
                RimColor2 = _rimColor2,
                FogColor = _fogColor,
                CamRight = new Vector4(right, _width),
                CamUp = new Vector4(up, _height),
                ShadowViewProj = Matrix4x4.Transpose(shadowViewProj),
                ShadowParams = new Vector4(hasShadowMap ? 1f : 0f, 1f / ShadowMapSize, 0.0022f, 0.72f),
                FogCcParams = _fogCcParams,
                AoShadowParams = _aoShadowParams,
                BackdropFog = new Vector4(bFogNear, bFogFar, bFogStr, _shaderSpriteLightCount)
            };
            WriteConstantBuffer(_frameCb, ref frameData);

            if (_shaderSpriteLightCount > 0 && _spriteLightCbDirty)
            {
                WriteConstantBuffer(_spriteLightCb, ref _spriteLightData);
                _spriteLightCbDirty = false;
            }

            _context.OMSetRenderTargets(_rtv, _dsv);
            _context.RSSetViewport(0, 0, _width, _height);
            // Clear to fully transparent so WPF gradient + starfield shine behind the 3D scene.
            _context.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));
            _context.ClearDepthStencilView(_dsv, DepthStencilClearFlags.Depth, 1.0f, 0);

            if (_drawBucketsDirty)
                RebuildDrawBuckets();

            Array.Clear(_boundSrvs);
            Array.Clear(_boundSamplers);
            _boundRs = null;
            _boundBlend = _blendAlpha;
            _boundPs = _mainPs;

            _context.IASetInputLayout(_mainLayout);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_mainVs);
            _context.PSSetShader(_mainPs);
            _context.VSSetConstantBuffer(0, _frameCb);
            _context.PSSetConstantBuffer(0, _frameCb);
            _context.VSSetConstantBuffer(1, _objectCb);
            _context.PSSetConstantBuffer(1, _objectCb);
            if (_shaderSpriteLightCount > 0)
                _context.PSSetConstantBuffer(2, _spriteLightCb);
            _context.PSSetSampler(0, _samplerWrap);
            _boundSamplers[0] = _samplerWrap;
            _context.PSSetSampler(1, _samplerClamp);
            _boundSamplers[1] = _samplerClamp;
            var stickerSamp = _stickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU;
            _context.PSSetSampler(2, stickerSamp);
            _boundSamplers[2] = stickerSamp;
            _context.PSSetSampler(4, _samplerShadow);
            _boundSamplers[4] = _samplerShadow;
            var shadowSrv = hasShadowMap ? _shadowSrv : null;
            _context.PSSetShaderResource(12, shadowSrv!);
            _boundSrvs[12] = shadowSrv;

            // Optional half-res blurred backdrop pass (matching real-game Pod Depth of Field).
            // Cached across frames whenever camera, lighting, viewport size, and backdrop animations are unchanged.
            bool hasBackdrop = _backdropOpaqueDraws.Count > 0 || _backdropOpaqueGlassDraws.Count > 0 || _backdropTransparentDraws.Count > 0;
            if (hasBackdrop && EnsureBackdropTargets())
            {
                bool needBackdropRender =
                    !_backdropBlurCacheValid ||
                    _backdropHasAnyAnimation ||
                    _lastBackdropViewProj != viewProj ||
                    _lastBackdropBasis != _cameraLockedBasis;

                if (needBackdropRender)
                {
                    _context.OMSetRenderTargets(_backdropRtv!, _backdropDsv);
                    _context.RSSetViewport(0, 0, _backdropWidth, _backdropHeight);
                    _context.ClearRenderTargetView(_backdropRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.ClearDepthStencilView(_backdropDsv!, DepthStencilClearFlags.Depth, 1.0f, 0);

                    if (_backdropOpaqueDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsOpaque);
                        _context.OMSetBlendState(_blendAlpha);
                        DrawBucket(_backdropOpaqueDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);
                    }
                    if (_backdropOpaqueGlassDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsOpaque);
                        _context.OMSetBlendState(_blendAlpha);
                        DrawBucket(_backdropOpaqueGlassDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);
                    }
                    if (_backdropTransparentDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsReadOnly);
                        DrawBucket(_backdropTransparentDraws, _cameraLockedBasis, timeSeconds, transparentPass: true, refractBound: false);
                    }

                    // 2-pass separable 9-tap Gaussian blur (H -> V) at half-res.
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.RSSetState(_rsNoCull);
                    _context.IASetInputLayout(null!);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetShader(_blurPs);
                    _context.PSSetConstantBuffer(0, _blurCb);
                    _context.PSSetSampler(0, _samplerClamp);

                    float blurStepX = 2.0f / Math.Max(1, _backdropWidth);
                    float blurStepY = 2.0f / Math.Max(1, _backdropHeight);
                    var hStep = new Vector4(blurStepX, 0f, 0f, 0f);
                    WriteConstantBuffer(_blurCb, ref hStep);
                    _context.OMSetRenderTargets(_backdropBlurTempRtv!, null!);
                    _context.ClearRenderTargetView(_backdropBlurTempRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.PSSetShaderResource(0, _backdropSrv!);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);

                    var vStep = new Vector4(0f, blurStepY, 0f, 0f);
                    WriteConstantBuffer(_blurCb, ref vStep);
                    _context.OMSetRenderTargets(_backdropBlurRtv!, null!);
                    _context.ClearRenderTargetView(_backdropBlurRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.PSSetShaderResource(0, _backdropBlurTempSrv!);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);

                    _lastBackdropViewProj = viewProj;
                    _lastBackdropBasis = _cameraLockedBasis;
                    _backdropBlurCacheValid = true;
                }
                else
                {
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.RSSetState(_rsNoCull);
                    _context.IASetInputLayout(null!);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetSampler(0, _samplerClamp);
                }

                // Composite blurred backdrop behind the razor-sharp foreground scene.
                _context.OMSetRenderTargets(_rtv, _dsv);
                _context.RSSetViewport(0, 0, _width, _height);
                _context.PSSetShader(_compositePs);
                _context.PSSetShaderResource(0, _backdropBlurSrv!);
                _context.Draw(3, 0);
                _context.PSSetShaderResource(0, null!);

                // Restore full main rendering pipeline state for foreground passes.
                Array.Clear(_boundSrvs);
                Array.Clear(_boundSamplers);
                _boundRs = null;
                _boundBlend = _blendAlpha;
                _boundPs = _mainPs;
                _context.IASetInputLayout(_mainLayout);
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _context.VSSetShader(_mainVs);
                _context.PSSetShader(_mainPs);
                _context.VSSetConstantBuffer(0, _frameCb);
                _context.PSSetConstantBuffer(0, _frameCb);
                _context.VSSetConstantBuffer(1, _objectCb);
                _context.PSSetConstantBuffer(1, _objectCb);
                if (_shaderSpriteLightCount > 0)
                    _context.PSSetConstantBuffer(2, _spriteLightCb);
                _context.PSSetSampler(0, _samplerWrap);
                _boundSamplers[0] = _samplerWrap;
                _context.PSSetSampler(1, _samplerClamp);
                _boundSamplers[1] = _samplerClamp;
                _context.PSSetSampler(2, stickerSamp);
                _boundSamplers[2] = stickerSamp;
                _context.PSSetSampler(4, _samplerShadow);
                _boundSamplers[4] = _samplerShadow;
                _context.PSSetShaderResource(12, shadowSrv!);
                _boundSrvs[12] = shadowSrv;
            }

            // Pass 1: Opaque non-glass geometry (pre-bucketed front-to-back for Early-Z / Hi-Z occlusion)
            _context.OMSetDepthStencilState(_dsOpaque);
            _context.OMSetBlendState(_blendAlpha);

            DrawBucket(_opaqueDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);

            // Capture opaque framebuffer (cbuf) before glass draws when any opaque/solid or transparent glass item is present.
            bool hasGlassPass = _hasGlassPass;
            bool refractBound = false;
            if (hasGlassPass)
            {
                EnsureRefractTarget();
            }
            if (hasGlassPass && _refractColorTex != null && _refractSrv != null)
            {
                _context.PSSetShaderResource(8, null!);
                if (_msaaSamples > 1)
                    _context.ResolveSubresource(_refractColorTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
                else
                    _context.CopyResource(_refractColorTex, _msaaColorTex);
                _context.OMSetRenderTargets(_rtv, _dsv);
                _context.PSSetShaderResource(8, _refractSrv);
                _boundSrvs[8] = _refractSrv;
                refractBound = true;
            }

            // Pass 1b: Opaque / solid GLASS geometry (depth-write ON, samples resolved cbuf per brdf.cg).
            if (_opaqueGlassDraws.Count > 0)
            {
                _context.OMSetDepthStencilState(_dsOpaque);
                if (!ReferenceEquals(_boundBlend, _blendAlpha))
                {
                    _context.OMSetBlendState(_blendAlpha);
                    _boundBlend = _blendAlpha;
                }
                DrawBucket(_opaqueGlassDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: refractBound);
            }

            // Pass 2: Transparent geometry (depth read-only)
            if (_transparentDraws.Count > 0)
            {
                _context.OMSetDepthStencilState(_dsReadOnly);
                DrawBucket(_transparentDraws, _cameraLockedBasis, timeSeconds, transparentPass: true, refractBound: refractBound);
            }
            if (!ReferenceEquals(_boundBlend, _blendAlpha))
            {
                _context.OMSetBlendState(_blendAlpha);
                _boundBlend = _blendAlpha;
            }

            // Pass 3: 3D Fresnel atmospheric scattering glow shells (additive, back-face rendered)
            _context.IASetInputLayout(_atmoLayout);
            _context.VSSetShader(_atmoVs);
            _context.PSSetShader(_atmoPs);
            _context.VSSetConstantBuffer(1, _atmoCb);
            _context.PSSetConstantBuffer(1, _atmoCb);
            _context.RSSetState(_rsFrontCull);
            _context.OMSetBlendState(_blendAdditive);
            _context.OMSetDepthStencilState(_dsReadOnly);

            DrawAtmosphereShell(Vector3.Zero, _globeRadius * 1.15f, _atmoColor, intensity: 0.62f, falloff: 3.4f, sunBias: 0.48f, innerFade: 0.16f);
            if (_hasMoon)
            {
                var moonWorldCenter = Vector3.Transform(_moonCenter, _cameraLockedBasis);
                DrawAtmosphereShell(moonWorldCenter, _moonRadius * 1.11f, new Vector3(0.68f, 0.78f, 0.96f), intensity: 0.24f, falloff: 4.0f, sunBias: 0.55f, innerFade: 0.18f);
            }

            // Unbind SRVs before resolving
            _context.PSSetShaderResource(0, null!);
            _context.PSSetShaderResource(1, null!);
            _context.PSSetShaderResource(2, null!);
            _context.PSSetShaderResource(3, null!);
            _context.PSSetShaderResource(4, null!);
            _context.PSSetShaderResource(5, null!);
            _context.PSSetShaderResource(6, null!);
            _context.PSSetShaderResource(7, null!);
            _context.PSSetShaderResource(8, null!);
            _context.PSSetShaderResource(9, null!);
            _context.PSSetShaderResource(10, null!);
            _context.PSSetShaderResource(11, null!);
            _context.PSSetShaderResource(12, null!);
            _context.PSSetShaderResource(13, null!);
            _context.PSSetShaderResource(14, null!);

            if (_msaaSamples > 1)
                _context.ResolveSubresource(_sharedResolveTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
            else
                _context.CopyResource(_sharedResolveTex, _msaaColorTex);

            _context.Flush();

            _d3dImage.Lock();
            try
            {
                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _width, _height));
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }

        private void DrawAtmosphereShell(Vector3 center, float radius, Vector3 color, float intensity, float falloff, float sunBias, float innerFade)
        {
            var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(center);
            var cb = new AtmoConstants
            {
                World = Matrix4x4.Transpose(world),
                AtmoColor = new Vector4(color, intensity),
                AtmoParams = new Vector4(falloff, sunBias, innerFade, 0f)
            };
            WriteConstantBuffer(_atmoCb, ref cb);

            uint stride = (uint)Marshal.SizeOf<Vertex>();
            _context.IASetVertexBuffer(0, _atmoSphereMesh.VertexBuffer, stride);
            _context.IASetIndexBuffer(_atmoSphereMesh.IndexBuffer, Format.R32_UInt, 0);
            _context.DrawIndexed((uint)_atmoSphereMesh.IndexCount, 0, 0);
        }

        private unsafe bool UpdateSoftbodyMeshes(double timeSeconds)
        {
            bool anyUpdated = false;
            for (int b = 0; b < _softbodyBindings.Count; b++)
            {
                var binding = _softbodyBindings[b];
                if (!binding.Solver.Step(timeSeconds, binding.LocalWorld))
                    continue;
                anyUpdated = true;
                var simPos = binding.Solver.Positions;
                var bendWeights = binding.Solver.BendWeights;
                var fullRot = binding.Solver.Rotation;

                for (int t = 0; t < binding.Targets.Count; t++)
                {
                    var (mesh, srcIndices) = binding.Targets[t];
                    if (!mesh.IsDynamic || mesh.CpuVertices == null) continue;

                    var verts = mesh.CpuVertices;
                    var restNormals = mesh.RestNormals;
                    int count = Math.Min(verts.Length, srcIndices.Length);
                    for (int i = 0; i < count; i++)
                    {
                        int si = srcIndices[i];
                        if ((uint)si < (uint)simPos.Length)
                        {
                            var p = simPos[si];
                            verts[i].Position = p;
                            mesh.CpuPositions[i] = p;
                            if (restNormals != null && (uint)si < (uint)bendWeights.Length)
                            {
                                float w = bendWeights[si];
                                if (w <= 0f)
                                    verts[i].Normal = restNormals[i];
                                else if (w >= 0.999f)
                                    verts[i].Normal = Vector3.Transform(restNormals[i], fullRot);
                                else
                                    verts[i].Normal = Vector3.Transform(restNormals[i], System.Numerics.Quaternion.Slerp(System.Numerics.Quaternion.Identity, fullRot, w));
                            }
                        }
                    }

                    if (restNormals == null)
                        ComputeFallbackNormals(verts, mesh.CpuIndices);

                    var mapped = _context.Map(mesh.VertexBuffer, MapMode.WriteDiscard);
                    try
                    {
                        fixed (Vertex* src = verts)
                        {
                            long bytes = (long)verts.Length * Marshal.SizeOf<Vertex>();
                            Buffer.MemoryCopy(src, (void*)mapped.DataPointer, bytes, bytes);
                        }
                    }
                    finally
                    {
                        _context.Unmap(mesh.VertexBuffer);
                    }
                }
            }
            return anyUpdated;
        }

        private unsafe void UpdateBackdropAnimations(double timeSeconds)
        {
            for (int b = 0; b < _skelAnimBindings.Count; b++)
            {
                var binding = _skelAnimBindings[b];
                var info = binding.AnimInfo;
                var skinMatrices = binding.SkinMatrices;
                if (!info.Animation.EvaluateSkinMatrices(
                        binding.Bones,
                        skinMatrices,
                        timeSeconds,
                        binding.PrecomputedSkinPoses,
                        binding.PrecomputedInvSkinPoses,
                        binding.ScratchGlobals,
                        binding.ScratchComputed,
                        info.AnimPos,
                        info.AnimSpeed,
                        info.AnimLoop,
                        info.LoopStart,
                        info.LoopEnd))
                {
                    continue;
                }

                for (int t = 0; t < binding.Targets.Count; t++)
                {
                    var target = binding.Targets[t];
                    var mesh = target.Mesh;
                    var verts = mesh.CpuVertices;
                    if (!mesh.IsDynamic || verts == null) continue;

                    var restPos = target.RestPositions;
                    var restNorm = target.RestNormals;
                    var restTan = target.RestTangents;
                    var j0 = target.J0;
                    var j1 = target.J1;
                    var j2 = target.J2;
                    var j3 = target.J3;
                    var ws = target.Weights;
                    int count = Math.Min(verts.Length, restPos.Length);

                    for (int i = 0; i < count; i++)
                    {
                        var w = ws[i];
                        Vector3 p, n, tv;
                        if (w.X >= 0.999f)
                        {
                            var m = skinMatrices[j0[i]];
                            p = Vector3.Transform(restPos[i], m);
                            n = Vector3.TransformNormal(restNorm[i], m);
                            tv = Vector3.TransformNormal(new Vector3(restTan[i].X, restTan[i].Y, restTan[i].Z), m);
                        }
                        else
                        {
                            var m0 = skinMatrices[j0[i]];
                            var m1 = skinMatrices[j1[i]];
                            var m2 = skinMatrices[j2[i]];
                            var m3 = skinMatrices[j3[i]];
                            var rp = restPos[i];
                            var rn = restNorm[i];
                            var rt = new Vector3(restTan[i].X, restTan[i].Y, restTan[i].Z);

                            p = Vector3.Transform(rp, m0) * w.X
                              + Vector3.Transform(rp, m1) * w.Y
                              + Vector3.Transform(rp, m2) * w.Z
                              + Vector3.Transform(rp, m3) * w.W;
                            n = Vector3.TransformNormal(rn, m0) * w.X
                              + Vector3.TransformNormal(rn, m1) * w.Y
                              + Vector3.TransformNormal(rn, m2) * w.Z
                              + Vector3.TransformNormal(rn, m3) * w.W;
                            tv = Vector3.TransformNormal(rt, m0) * w.X
                               + Vector3.TransformNormal(rt, m1) * w.Y
                               + Vector3.TransformNormal(rt, m2) * w.Z
                               + Vector3.TransformNormal(rt, m3) * w.W;
                        }

                        if (n.LengthSquared() > 1e-10f) n = Vector3.Normalize(n);
                        if (tv.LengthSquared() > 1e-10f) tv = Vector3.Normalize(tv);
                        verts[i].Position = p;
                        verts[i].Normal = n;
                        verts[i].Tangent = new Vector4(tv.X, tv.Y, tv.Z, restTan[i].W);
                    }

                    var mapped = _context.Map(mesh.VertexBuffer, MapMode.WriteDiscard);
                    try
                    {
                        fixed (Vertex* src = verts)
                        {
                            long bytes = (long)verts.Length * Marshal.SizeOf<Vertex>();
                            Buffer.MemoryCopy(src, (void*)mapped.DataPointer, bytes, bytes);
                        }
                    }
                    finally
                    {
                        _context.Unmap(mesh.VertexBuffer);
                    }
                }
            }
        }

        private void UpdateSpriteLightFlicker(double timeSeconds)
        {
            for (int i = 0; i < _spriteLightBindings.Count; i++)
            {
                var binding = _spriteLightBindings[i];
                float t = (float)timeSeconds;
                float speed = 0.5f * (binding.OnSpeed + binding.OffSpeed);
                float p = binding.Phase;

                // Blend gentle organic flame breathing with intermittent flicker dips.
                float wave = 0.5f
                           + 0.28f * MathF.Sin(t * (2.7f + speed * 1.1f) + p)
                           + 0.14f * MathF.Sin(t * (7.3f + speed * 2.3f) + p * 1.7f)
                           + 0.08f * MathF.Sin(t * (13.9f + speed * 3.1f) + p * 2.9f);
                float dipChance = MathF.Max(0.05f, binding.FlickerProb);
                float amount = MathF.Max(binding.FlickerAmount, binding.FlickerProb > 0f ? 0.35f : 0.18f);
                float flicker = Math.Clamp(1f - (1f - Math.Clamp(wave, 0f, 1f)) * amount * (0.55f + 0.45f * dipChance), 0f, 1f);

                var lerped = Vector4.Lerp(binding.BaseColorOff, binding.BaseColorOn, flicker);
                binding.Draw.BaseColor = lerped;
                binding.Draw.EmissiveColor = Vector4.Lerp(binding.EmissiveOff, binding.EmissiveOn, flicker);

                if (binding.ShaderSlot >= 0)
                {
                    float gScale = binding.ShaderGain * Math.Clamp(lerped.W / MathF.Max(0.05f, binding.BaseColorOn.W), 0f, 1.5f);
                    _spriteLightData.SetColor(binding.ShaderSlot, new Vector4(lerped.X * gScale, lerped.Y * gScale, lerped.Z * gScale, 0f));
                    _spriteLightCbDirty = true;
                }
            }
        }

        private void DrawShadowList(List<DrawItem> items, Matrix4x4 shadowViewProj, bool? dynamicFilter = null)
        {
            uint stride = (uint)Marshal.SizeOf<Vertex>();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (dynamicFilter.HasValue && item.Mesh.IsDynamic != dynamicFilter.Value)
                    continue;
                // Skip explicit ShadowType.NEVER (1), hasShadow == false, ShadowCastMode.OFF (0), and additive/transparent rays.
                if (!item.HasShadow || item.CastShadows == 1 || item.MaterialShadowCastMode == 0 || item.IsAdditive || item.IsTransparent)
                    continue;

                var cb = new ShadowConstants
                {
                    WorldViewProj = Matrix4x4.Transpose(item.LocalWorld * shadowViewProj)
                };
                WriteConstantBuffer(_shadowCb, ref cb);
                _context.IASetVertexBuffer(0, item.Mesh.VertexBuffer, stride);
                _context.IASetIndexBuffer(item.Mesh.IndexBuffer, Format.R32_UInt, 0);
                _context.DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            }
        }

        private void RebuildDrawBuckets()
        {
            _opaqueDraws.Clear();
            _opaqueGlassDraws.Clear();
            _transparentDraws.Clear();
            _backdropOpaqueDraws.Clear();
            _backdropOpaqueGlassDraws.Clear();
            _backdropTransparentDraws.Clear();
            bool anyGlass = false;

            void AddOpaque(List<DrawItem> list, bool camLocked)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (!item.IsTransparent && !item.IsGlass)
                        _opaqueDraws.Add(new BucketedDraw(item, camLocked));
                }
            }

            void AddGlassAndTransparent(List<DrawItem> list, bool camLocked, bool includeTransparent)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (item.IsGlass) anyGlass = true;
                    if (!item.IsTransparent && item.IsGlass)
                        _opaqueGlassDraws.Add(new BucketedDraw(item, camLocked));
                    else if (includeTransparent && item.IsTransparent)
                        _transparentDraws.Add(new BucketedDraw(item, camLocked));
                }
            }

            // Opaque non-glass: front-to-back across groups for Early-Z / Hi-Z occlusion
            AddOpaque(_badgeDraws, false);
            AddOpaque(_polaroidDraws, false);
            AddOpaque(_decorDraws, false);
            AddOpaque(_globeDraws, false);
            AddOpaque(_moonDecorDraws, true);
            AddOpaque(_moonDraws, true);

            // Opaque glass & transparent: preserve back-to-front draw order
            AddGlassAndTransparent(_moonDraws, true, true);
            AddGlassAndTransparent(_moonDecorDraws, true, true);
            AddGlassAndTransparent(_globeDraws, false, true);
            AddGlassAndTransparent(_decorDraws, false, true);
            AddGlassAndTransparent(_polaroidDraws, false, false);
            AddGlassAndTransparent(_badgeDraws, false, false);

            // Separate backdrop buckets so they can be blurred softly behind the sharp foreground.
            for (int i = 0; i < _backdropDraws.Count; i++)
            {
                var item = _backdropDraws[i];
                if (!item.IsTransparent && !item.IsGlass)
                    _backdropOpaqueDraws.Add(new BucketedDraw(item, true));
                else if (!item.IsTransparent && item.IsGlass)
                    _backdropOpaqueGlassDraws.Add(new BucketedDraw(item, true));
                else if (item.IsTransparent)
                    _backdropTransparentDraws.Add(new BucketedDraw(item, true));
            }

            _hasGlassPass = anyGlass;
            _drawBucketsDirty = false;
        }

        private void SetSrvIfChanged(int slot, ID3D11ShaderResourceView? srv)
        {
            if (ReferenceEquals(_boundSrvs[slot], srv)) return;
            _boundSrvs[slot] = srv;
            _context.PSSetShaderResource((uint)slot, srv!);
        }

        private void SetSamplerIfChanged(int slot, ID3D11SamplerState sampler)
        {
            if (ReferenceEquals(_boundSamplers[slot], sampler)) return;
            _boundSamplers[slot] = sampler;
            _context.PSSetSampler((uint)slot, sampler);
        }

        private void DrawBucket(List<BucketedDraw> bucket, Matrix4x4 cameraBasis, double timeSeconds, bool transparentPass, bool refractBound = false)
        {
            uint stride = (uint)Marshal.SizeOf<Vertex>();

            for (int i = 0; i < bucket.Count; i++)
            {
                var entry = bucket[i];
                var item = entry.Item;
                var parentWorld = entry.CameraLocked ? cameraBasis : Matrix4x4.Identity;

                Matrix4x4 worldTranspose;
                Matrix4x4 normalTranspose;
                if (item.HasCachedMatrices && (!entry.CameraLocked || item.CachedParentWorld == parentWorld))
                {
                    worldTranspose = item.CachedWorldTranspose;
                    normalTranspose = item.CachedNormalTranspose;
                }
                else
                {
                    var world = entry.CameraLocked ? item.LocalWorld * parentWorld : item.LocalWorld;
                    Matrix4x4.Invert(world, out var invWorld);
                    worldTranspose = Matrix4x4.Transpose(world);
                    normalTranspose = invWorld; // Transpose(Transpose(invWorld)) == invWorld (HLSL column-major normal matrix)
                    item.CachedParentWorld = parentWorld;
                    item.CachedWorldTranspose = worldTranspose;
                    item.CachedNormalTranspose = normalTranspose;
                    item.HasCachedMatrices = true;
                }

                var baseCol = item.BaseColor;
                var uvXform = item.UvTransform;
                var opUvXform = item.OpacityUvTransform;
                var normUvXform = item.NormalUvTransform;
                var norm2UvXform = item.Normal2UvTransform;
                var emUvXform = item.EmissiveUvTransform;
                var emMaskUvXform = item.EmissiveMaskUvTransform;
                var diff2UvXform = item.Diffuse2UvTransform;
                var uvShear = item.UvShear;
                var diff2UvShear = item.Diffuse2UvShear;
                var opUvShear = item.OpacityUvShear;
                var normUvShear = item.NormalUvShear;
                var norm2UvShear = item.Normal2UvShear;
                var emUvShear = item.EmissiveUvShear;
                var emMaskUvShear = item.EmissiveMaskUvShear;
                var emissive = item.EmissiveColor;
                var emissiveTexTint = item.EmissiveTexTint;

                if (item.MaterialData != null && item.MaterialData.HasAnimation)
                {
                    bool hasRealEmissiveAnim = false;
                    if (item.MaterialData.HasEmissiveUvAnimation && item.EmissiveTex != null)
                    {
                        var emSample = item.MaterialData.SampleEmissiveUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (emSample.HasUv)
                        {
                            emUvXform = new Vector4(emSample.M00, emSample.M11, emSample.OffsetX, emSample.OffsetY);
                            emUvShear = new Vector2(emSample.M01, emSample.M10);
                            hasRealEmissiveAnim = true;
                        }
                    }
                    if (item.MaterialData.HasEmissiveMaskUvAnimation && item.EmissiveMaskTex != null)
                    {
                        var emMaskSample = item.MaterialData.SampleEmissiveMaskUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (emMaskSample.HasUv)
                        {
                            emMaskUvXform = new Vector4(emMaskSample.M00, emMaskSample.M11, emMaskSample.OffsetX, emMaskSample.OffsetY);
                            emMaskUvShear = new Vector2(emMaskSample.M01, emMaskSample.M10);
                            hasRealEmissiveAnim = true;
                        }
                    }
                    if (!hasRealEmissiveAnim && item.MaterialData.HasEmissiveMaskAnimation && item.EmissiveTex != null && item.EmissiveMaskTex == null)
                    {
                        float pulse = 0.20f + 0.80f * (0.5f + 0.5f * MathF.Sin((float)(timeSeconds * 2.2)));
                        emissiveTexTint *= pulse;
                    }
                    var sample = item.MaterialData.SampleUvTransform(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (sample.HasUv)
                    {
                        uvXform = new Vector4(sample.ScaleX, sample.ScaleY, sample.OffsetX, sample.OffsetY);
                        uvShear = new Vector2(sample.ShearXY, sample.ShearYX);
                    }
                    var opSample = item.MaterialData.SampleOpacityUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (opSample.HasUv)
                    {
                        opUvXform = new Vector4(opSample.M00, opSample.M11, opSample.OffsetX, opSample.OffsetY);
                        opUvShear = new Vector2(opSample.M01, opSample.M10);
                    }
                    var normSample = item.MaterialData.SampleNormalUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (normSample.HasUv)
                    {
                        normUvXform = new Vector4(normSample.M00, normSample.M11, normSample.OffsetX, normSample.OffsetY);
                        normUvShear = new Vector2(normSample.M01, normSample.M10);
                    }
                    if (item.MaterialData.HasNormal2UvAnimation && item.Normal2Tex != null)
                    {
                        var norm2Sample = item.MaterialData.SampleNormal2UvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (norm2Sample.HasUv)
                        {
                            norm2UvXform = new Vector4(norm2Sample.M00, norm2Sample.M11, norm2Sample.OffsetX, norm2Sample.OffsetY);
                            norm2UvShear = new Vector2(norm2Sample.M01, norm2Sample.M10);
                        }
                    }
                    if (item.MaterialData.HasDiffuse2UvAnimation)
                    {
                        var d2Sample = item.MaterialData.SampleDiffuse2UvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (d2Sample.HasUv)
                        {
                            diff2UvXform = new Vector4(d2Sample.M00, d2Sample.M11, d2Sample.OffsetX, d2Sample.OffsetY);
                            diff2UvShear = new Vector2(d2Sample.M01, d2Sample.M10);
                        }
                    }
                    if (sample.HasColor)
                    {
                        var animRgb = new Vector3(sample.ColorR / 255f, sample.ColorG / 255f, sample.ColorB / 255f);
                        if (item.MaterialData.IsDiffuseColorAnimated && !item.MaterialData.IsEmissiveColorAnimated)
                        {
                            baseCol = new Vector4(baseCol.X * animRgb.X, baseCol.Y * animRgb.Y, baseCol.Z * animRgb.Z, baseCol.W);
                        }
                        else if (item.MaterialData.IsEmissiveColorAnimated && item.EmissiveTex != null)
                        {
                            // Modulate the emissive texture instead of adding a flat color wash over black LED backgrounds.
                            var animLin = new Vector3(
                                MathF.Pow(animRgb.X, 2.2f),
                                MathF.Pow(animRgb.Y, 2.2f),
                                MathF.Pow(animRgb.Z, 2.2f));
                            emissiveTexTint *= animLin;
                        }
                        else
                        {
                            emissive = new Vector4(animRgb, 0.85f);
                        }
                    }
                }

                bool bindEarthSticker = item.AllowStickerOverlay && _stickerAtlasTex != null;
                bool bindMoonSticker = item.IsMoon && _moonStickerAtlasTex != null;
                bool bindSticker = bindEarthSticker || bindMoonSticker;
                bool skipSecondaryUvChannel = item.AllowStickerOverlay || item.IsMoon;
                float additiveFlag = item.IsSmokyAdditive ? 3f : (item.IsAdditive ? (item.IgnoreAlphaForAdditive ? 2f : 1f) : 0f);

                var cb = new ObjectConstants
                {
                    World = worldTranspose,
                    NormalMatrix = normalTranspose,
                    BaseColor = baseCol,
                    EmissiveColor = emissive,
                    UvTransform = uvXform,
                    MatParams = new Vector4(item.BumpLevel, item.SpecPower, item.SpecIntensity, item.AlphaTestLevel),
                    MatFlags = new Vector4(
                        item.DiffuseTex != null ? 1f : 0f,
                        item.NormalTex != null ? 1f : 0f,
                        item.SpecularTex != null ? 1f : 0f,
                        bindSticker ? 1f : 0f),
                    MatFlags2 = new Vector4(
                        item.OpacityTex != null ? 1f : 0f,
                        item.EmissiveTex != null ? 1f : 0f,
                        item.IsUnlit ? 1f : 0f,
                        item.ReflectiveSheen),
                    FresnelParams = new Vector4(item.FresnelPower, item.FresnelMult, item.FresnelOffset, item.IsAlphaClip ? 1f : 0f),
                    ExtraParams = new Vector4(item.UseSeamlessBlend ? 1f : 0f, item.SurfaceSoftness, item.IsGlass ? 1f : 0f, additiveFlag),
                    OpacityUvTransform = opUvXform,
                    ExtraParams2 = new Vector4(
                        item.ReflectTex != null ? 1f : 0f,
                        item.UseDiffuseAlpha ? 1f : 0f,
                        item.AlphaMode,
                        (!skipSecondaryUvChannel && item.DiffuseUvChannel == 1) ? 1f : 0f),
                    SpecularColor = new Vector4(item.SpecularColor, item.ReflectMixWeight),
                    ExtraParams3 = new Vector4(
                        item.OpacityChannel,
                        item.HasConstSpecular ? 1f : 0f,
                        item.Diffuse2Tex != null ? 1f : 0f,
                        (!skipSecondaryUvChannel && item.Diffuse2UvChannel == 1) ? 1f : 0f),
                    Diffuse2UvTransform = diff2UvXform,
                    EmissiveTexTint = new Vector4(emissiveTexTint, item.EmissiveMultiplyDiffuse2 ? 1f : 0f),
                    NormalUvTransform = normUvXform,
                    St7Params = item.St7Params,
                    UvShear = new Vector4(uvShear, diff2UvShear.X, diff2UvShear.Y),
                    OpNormShear = new Vector4(opUvShear, normUvShear.X, normUvShear.Y),
                    RefractLightmap = new Vector4(
                        item.RefractiveIndex,
                        item.ReflectionBlurBias,
                        item.LightmapTex != null ? 1f : 0f,
                        (refractBound && item.IsGlass) ? 1f : 0f),
                    ExtraBrdf = new Vector4(
                        item.ToonRampTex != null ? 1f : 0f,
                        item.AnisoTex != null ? 1f : 0f,
                        item.ReceiveShadows ? 1f : 0f,
                        item.ReceiveSun ? 1f : 0f),
                    EmissiveUvTransform = emUvXform,
                    EmissiveParams = new Vector4(
                        emUvShear.X,
                        emUvShear.Y,
                        (!skipSecondaryUvChannel && item.EmissiveUvChannel == 1) ? 1f : 0f,
                        item.EmissiveMaskTex != null ? 1f : 0f),
                    EmissiveMaskUvTransform = emMaskUvXform,
                    EmissiveMaskParams = new Vector4(
                        emMaskUvShear.X,
                        emMaskUvShear.Y,
                        (!skipSecondaryUvChannel && item.EmissiveMaskUvChannel == 1) ? 1f : 0f,
                        item.IsBackdrop ? 1f : 0f),
                    Normal2UvTransform = norm2UvXform,
                    Normal2Params = new Vector4(
                        norm2UvShear.X,
                        norm2UvShear.Y,
                        (!skipSecondaryUvChannel && item.Normal2UvChannel == 1) ? 1f : 0f,
                        item.Normal2Tex != null ? 1f : 0f),
                    BrdfFlags = new Vector4(
                        item.MatReceiveShadows ? 1f : 0f,
                        item.ReceiveSpriteLights ? 1f : 0f,
                        0f,
                        0f),
                    ReflectTint = new Vector4(item.ReflectTint, 1f),
                    EmissiveFresnel = item.EmissiveFresnel
                };
                WriteConstantBuffer(_objectCb, ref cb);

                if (transparentPass)
                {
                    var desiredBlend = (item.IsAdditive && !item.IsSmokyAdditive) ? _blendAdditive : _blendAlpha;
                    if (!ReferenceEquals(_boundBlend, desiredBlend))
                    {
                        _boundBlend = desiredBlend;
                        _context.OMSetBlendState(desiredBlend);
                    }
                }

                bool useAdditiveShader = item.IsAdditive && !item.IsAlphaClip;
                bool useUnlitShader = item.IsUnlit && !item.IsAdditive && !item.IsAlphaClip;
                var desiredPs = useAdditiveShader ? _additivePs : (useUnlitShader ? _unlitPs : _mainPs);
                if (!ReferenceEquals(_boundPs, desiredPs))
                {
                    _boundPs = desiredPs;
                    _context.PSSetShader(desiredPs);
                }

                bool softFilter = item.SurfaceSoftness > 0.3f;
                SetSamplerIfChanged(0, GetOrCreateSampler(item.AddressU, item.AddressV, softFilter));
                if (!useUnlitShader || item.OpacityTex != null)
                    SetSamplerIfChanged(3, GetOrCreateSampler(item.OpacityAddressU, item.OpacityAddressV, softFilter));
                if (!useUnlitShader)
                {
                    SetSamplerIfChanged(5, GetOrCreateSampler(item.EmissiveAddressU, item.EmissiveAddressV, softFilter));
                    SetSamplerIfChanged(6, GetOrCreateSampler(item.EmissiveMaskAddressU, item.EmissiveMaskAddressV, softFilter));
                    if (!useUnlitShader && !useAdditiveShader)
                        SetSamplerIfChanged(7, GetOrCreateSampler(item.Normal2AddressU, item.Normal2AddressV, softFilter));
                }
                var desiredRs = item.IsTwoSided ? _rsNoCull : _rsBackCull;
                if (!ReferenceEquals(_boundRs, desiredRs))
                {
                    _boundRs = desiredRs;
                    _context.RSSetState(desiredRs);
                }
                SetSrvIfChanged(0, item.DiffuseTex?.Srv);
                SetSrvIfChanged(4, item.OpacityTex?.Srv);
                SetSrvIfChanged(7, item.Diffuse2Tex?.Srv);
                if (!useUnlitShader)
                {
                    SetSrvIfChanged(5, item.EmissiveTex?.Srv);
                    SetSrvIfChanged(13, item.EmissiveMaskTex?.Srv);
                    if (!useAdditiveShader)
                    {
                        SetSrvIfChanged(1, item.NormalTex?.Srv);
                        SetSrvIfChanged(2, item.SpecularTex?.Srv);
                        SetSrvIfChanged(3, bindEarthSticker ? _stickerAtlasTex!.Srv : (bindMoonSticker ? _moonStickerAtlasTex!.Srv : null));
                        if (bindMoonSticker)
                            SetSamplerIfChanged(2, _moonStickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU);
                        else if (bindEarthSticker)
                            SetSamplerIfChanged(2, _stickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU);
                        SetSrvIfChanged(6, item.ReflectTex?.Srv);
                        SetSrvIfChanged(9, item.LightmapTex?.Srv);
                        SetSrvIfChanged(10, item.ToonRampTex?.Srv);
                        SetSrvIfChanged(11, item.AnisoTex?.Srv);
                        SetSrvIfChanged(14, item.Normal2Tex?.Srv);
                    }
                }

                _context.IASetVertexBuffer(0, item.Mesh.VertexBuffer, stride);
                _context.IASetIndexBuffer(item.Mesh.IndexBuffer, Format.R32_UInt, 0);
                _context.DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            }
        }

        private ID3D11SamplerState GetOrCreateSampler(TextureAddressMode u, TextureAddressMode v, bool softFilter)
        {
            var key = (u, v, softFilter);
            if (_samplerCache.TryGetValue(key, out var cached))
                return cached;

            var sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = softFilter ? 2u : 8u,
                MipLODBias = softFilter ? 0.55f : 0f,
                AddressU = u,
                AddressV = v,
                AddressW = TextureAddressMode.Wrap,
                MaxLOD = float.MaxValue
            });
            _samplerCache[key] = sampler;
            return sampler;
        }

        private static TextureAddressMode MapWrapMode(LbpTextureWrap wrap) => wrap switch
        {
            LbpTextureWrap.Mirror => TextureAddressMode.Mirror,
            LbpTextureWrap.ClampToEdge or LbpTextureWrap.Clamp => TextureAddressMode.Clamp,
            LbpTextureWrap.Border => TextureAddressMode.Border,
            LbpTextureWrap.MirrorOnceClampToEdge or LbpTextureWrap.MirrorOnceBorder or LbpTextureWrap.MirrorOnceClamp => TextureAddressMode.MirrorOnce,
            _ => TextureAddressMode.Wrap
        };

        /// <summary>
        /// Fast edge-discontinuity check for BGRA32 textures. Returns true when opposite borders
        /// jump significantly more than adjacent interior pixels (indicating a non-seamless tile).
        /// </summary>
        private static bool HasHardTileSeam(byte[] bgra, int width, int height, bool checkU, bool checkV)
        {
            if ((!checkU && !checkV) || width < 8 || height < 8 || bgra.Length < width * height * 4)
                return false;

            int stride = width * 4;
            bool vSeam = false;
            if (checkU)
            {
                double vEdgeDiff = 0, vIntDiff = 0;
                int vCount = 0;
                int yStep = Math.Max(1, height / 64);
                for (int y = 0; y < height; y += yStep)
                {
                    int row = y * stride;
                    int l = row;
                    int r = row + (width - 1) * 4;
                    int m0 = row + (width / 2) * 4;
                    int m1 = m0 + 4;
                    vEdgeDiff += Math.Abs(bgra[l] - bgra[r]) + Math.Abs(bgra[l + 1] - bgra[r + 1]) + Math.Abs(bgra[l + 2] - bgra[r + 2]);
                    vIntDiff += Math.Abs(bgra[m0] - bgra[m1]) + Math.Abs(bgra[m0 + 1] - bgra[m1 + 1]) + Math.Abs(bgra[m0 + 2] - bgra[m1 + 2]);
                    vCount++;
                }

                double vEdge = vEdgeDiff / (Math.Max(1, vCount) * 3.0);
                double vInt = vIntDiff / (Math.Max(1, vCount) * 3.0);
                vSeam = vEdge > 16.0 && vEdge > vInt * 1.9;
            }

            bool hSeam = false;
            if (checkV)
            {
                double hEdgeDiff = 0, hIntDiff = 0;
                int hCount = 0;
                int xStep = Math.Max(1, width / 64);
                int botRow = (height - 1) * stride;
                int midRow = (height / 2) * stride;
                int midRow1 = midRow + stride;
                for (int x = 0; x < width; x += xStep)
                {
                    int ox = x * 4;
                    int t = ox;
                    int b = botRow + ox;
                    int m0 = midRow + ox;
                    int m1 = midRow1 + ox;
                    hEdgeDiff += Math.Abs(bgra[t] - bgra[b]) + Math.Abs(bgra[t + 1] - bgra[b + 1]) + Math.Abs(bgra[t + 2] - bgra[b + 2]);
                    hIntDiff += Math.Abs(bgra[m0] - bgra[m1]) + Math.Abs(bgra[m0 + 1] - bgra[m1 + 1]) + Math.Abs(bgra[m0 + 2] - bgra[m1 + 2]);
                    hCount++;
                }

                double hEdge = hEdgeDiff / (Math.Max(1, hCount) * 3.0);
                double hInt = hIntDiff / (Math.Max(1, hCount) * 3.0);
                hSeam = hEdge > 16.0 && hEdge > hInt * 1.9;
            }

            return vSeam || hSeam;
        }

        internal static bool HasMeaningfulAlpha(DecodedStickerImage img)
        {
            if (img.KnownHasMeaningfulAlpha.HasValue)
                return img.KnownHasMeaningfulAlpha.Value;
            if (img.Compressed != null)
                return img.Compressed.HasMeaningfulAlpha;

            var px = img.BgraPixels;
            int total = Math.Min(px.Length / 4, img.Width * img.Height);
            for (int i = 0; i < total; i++)
            {
                if (px[i * 4 + 3] < 250)
                    return true;
            }
            return false;
        }

        internal static int ResolveOpacityChannel(LbpMaterialData? md, DecodedStickerImage? opacityImg)
        {
            // Match brdf.cg: BLEND_MODE_PREMULTIPLIED_ALPHA (4) reads opacity from red (.r).
            if (md?.AlphaMode == 4) return 0;
            if (md?.OpacityChannel is >= 0 and <= 3) return md.OpacityChannel;
            if (opacityImg.HasValue && HasMeaningfulAlpha(opacityImg.Value)) return 3;
            return 0;
        }

        internal static bool ShouldUseAdditiveRayPath(LbpMaterialData? md, bool allowStickerOverlay)
        {
            if (md == null || !md.IsAdditiveBlend || md.IsAlphaClip) return false;
            // Match brdf.cg: GLASS materials bypass the additive shortcut. Reflective or specular+normal-mapped
            // surfaces (e.g. proc_mup_attactogel_alpha.gmat with editorColor=0xFF000000) also need PS_Main so
            // NormalTex, SpecularTex, and ReflectTex still illuminate dark glossy waves instead of disappearing.
            if (md.IsGlass) return false;
            if (md.HasReflectPort || (md.HasSpecularPort && md.HasBumpPort)) return false;
            return true;
        }

        internal static bool ShouldUseTranslucentDiffuseAlpha(
            LbpMaterialData? md, bool hasOpacityTex, bool isOpaqueGlobeLayer, bool diffuseHasMeaningfulAlpha)
        {
            // Keep opaque earth2 globe layers solid (matching brdf.cg when PROPERTIES & ALPHA is off and the
            // OpacityConstant guard below), so DXT5 alpha on globe oceans (e.g. da_vinci_stainglass_glassy.gmat)
            // cannot bleed back-side badges or the transparent clear buffer through the planet surface.
            return !isOpaqueGlobeLayer &&
                   md != null && md.AlphaLayer == 0x80 && md.AlphaMode is 1 or 4 &&
                   !hasOpacityTex && !md.HasOpacityPort && diffuseHasMeaningfulAlpha;
        }

        private GpuMesh GetOrCreateStaticGpuMesh(
            LbpCommonMeshes.LoadedMeshPrimitive prim,
            System.Windows.Rect? decalBounds,
            Dictionary<MeshCacheKey, GpuMesh>? meshCache,
            List<GpuMesh> ownedMeshes,
            bool keepCpuGeometry = false)
        {
            var key = new MeshCacheKey(prim.WpfGeometry, prim.RawGeometry, prim.DecalGeometry, prim.DecalUvs, decalBounds, prim.Uv1Geometry, prim.Uv1Uvs, prim.PackedTangents);
            if (meshCache != null && meshCache.TryGetValue(key, out var cached))
                return cached;
            var created = prim.RawGeometry != null
                ? CreateGpuMeshFromRaw(prim.RawGeometry, decalBounds, isDynamic: false, keepCpuGeometry: keepCpuGeometry)
                : CreateGpuMeshFromWpf(prim.Geometry, prim.DecalGeometry, decalBounds, prim.Uv1Geometry, prim.PackedTangents, isDynamic: false, keepCpuGeometry: keepCpuGeometry, decalUvs: prim.DecalUvs, uv1Uvs: prim.Uv1Uvs);
            if (meshCache != null)
                meshCache[key] = created;
            ownedMeshes.Add(created);
            return created;
        }

        private GpuTexture? GetOrCreateTextureFromBgra(
            DecodedStickerImage img,
            List<GpuTexture> ownedTextures,
            HashSet<GpuTexture> groupTexSet)
        {
            if (img.Width <= 0 || img.Height <= 0)
                return null;

            TextureCacheKey key;
            if (img.Compressed != null)
            {
                key = new TextureCacheKey(img.Compressed.Data, img.Width, img.Height, img.Compressed.Format);
            }
            else
            {
                if (img.BgraPixels == null || img.BgraPixels.Length < img.Width * img.Height * 4)
                    return null;
                key = new TextureCacheKey(img.BgraPixels, img.Width, img.Height);
            }

            if (_sharedTexCache.TryGetValue(key, out var cached))
            {
                if (groupTexSet.Add(cached))
                {
                    var rc = _texRefCounts[cached];
                    _texRefCounts[cached] = (rc.Key, rc.RefCount + 1);
                    ownedTextures.Add(cached);
                }
                return cached;
            }

            var created = img.Compressed != null
                ? CreateTextureFromCompressed(img.Compressed)
                : CreateTextureFromBgra(img.BgraPixels!, img.Width, img.Height);
            _sharedTexCache[key] = created;
            _texRefCounts[created] = (key, 1);
            groupTexSet.Add(created);
            ownedTextures.Add(created);
            return created;
        }

        private void ReleaseTexture(GpuTexture tex)
        {
            if (_texRefCounts.TryGetValue(tex, out var entry))
            {
                int next = entry.RefCount - 1;
                if (next > 0)
                {
                    _texRefCounts[tex] = (entry.Key, next);
                    return;
                }
                _texRefCounts.Remove(tex);
                _sharedTexCache.Remove(entry.Key);
                _seamCache.Remove(entry.Key);
            }
            tex.Dispose();
        }

        private void AddAssetDraws(
            LbpCommonMeshes.LoadedLbpMeshAsset asset,
            Matrix4x4 localWorld,
            Vector3 fallbackColor,
            List<DrawItem> targetDraws,
            List<GpuMesh> ownedMeshes,
            List<GpuTexture> ownedTextures,
            bool allowStickerOverlay,
            bool checkSeamlessTiling = false,
            float surfaceSoftness = 0f,
            int editorColorArgb = -1,
            IReadOnlyList<DecodedStickerImage?>? preBakedDiffuses = null,
            bool hasShadow = true,
            byte castShadows = 0,
            List<(GpuMesh Mesh, int[] SrcIndices)>? softbodyTargets = null,
            Dictionary<MeshCacheKey, GpuMesh>? meshCache = null,
            bool isBackdrop = false,
            bool isMoon = false)
        {
            var groupTexSet = new HashSet<GpuTexture>(ownedTextures);
            GpuTexture? lightmapTex = asset.LightmapTexture.HasValue
                ? GetOrCreateTextureFromBgra(asset.LightmapTexture.Value, ownedTextures, groupTexSet)
                : null;

            for (int primIdx = 0; primIdx < asset.Primitives.Count; primIdx++)
            {
                var prim = asset.Primitives[primIdx];
                System.Windows.Rect? decalBounds = (allowStickerOverlay || isMoon) ? LbpCommonMeshes.GetEffectiveDecalUvBounds(asset) : null;
                bool isDynamicSoftbody = softbodyTargets != null && prim.SourceVertexIndices != null && prim.SourceVertexIndices.Length > 0;
                GpuMesh gpuMesh;
                if (isDynamicSoftbody)
                {
                    gpuMesh = prim.RawGeometry != null
                        ? CreateGpuMeshFromRaw(prim.RawGeometry, decalBounds, isDynamic: true, keepCpuGeometry: true)
                        : CreateGpuMeshFromWpf(prim.Geometry, prim.DecalGeometry, decalBounds, prim.Uv1Geometry, prim.PackedTangents, isDynamic: true, keepCpuGeometry: true, decalUvs: prim.DecalUvs, uv1Uvs: prim.Uv1Uvs);
                    ownedMeshes.Add(gpuMesh);
                    softbodyTargets!.Add((gpuMesh, prim.SourceVertexIndices!));
                }
                else
                {
                    gpuMesh = GetOrCreateStaticGpuMesh(prim, decalBounds, meshCache, ownedMeshes, keepCpuGeometry: allowStickerOverlay);
                }
                var md = prim.MaterialData;

                var addrU = md != null ? MapWrapMode(md.PrimaryWrapS) : TextureAddressMode.Wrap;
                var addrV = md != null ? MapWrapMode(md.PrimaryWrapT) : TextureAddressMode.Wrap;
                var opAddrU = md != null ? MapWrapMode(md.OpacityWrapS) : addrU;
                var opAddrV = md != null ? MapWrapMode(md.OpacityWrapT) : addrV;
                var emAddrU = md != null ? MapWrapMode(md.EmissiveWrapS) : addrU;
                var emAddrV = md != null ? MapWrapMode(md.EmissiveWrapT) : addrV;
                var emMaskAddrU = md != null ? MapWrapMode(md.EmissiveMaskWrapS) : emAddrU;
                var emMaskAddrV = md != null ? MapWrapMode(md.EmissiveMaskWrapT) : emAddrV;
                var norm2AddrU = md != null ? MapWrapMode(md.Normal2WrapS) : addrU;
                var norm2AddrV = md != null ? MapWrapMode(md.Normal2WrapT) : addrV;
                bool useSeamless = false;

                float uvSx = float.IsFinite(prim.UvScaleX) && Math.Abs(prim.UvScaleX) > 0.01f ? prim.UvScaleX : 1f;
                float uvSy = float.IsFinite(prim.UvScaleY) && Math.Abs(prim.UvScaleY) > 0.01f ? prim.UvScaleY : 1f;
                GpuTexture? diffTex = null;
                GpuTexture? diff2Tex = null;
                var diff2UvTransform = new Vector4(uvSx, uvSy, 0f, 0f);
                var diff2UvShear = Vector2.Zero;
                bool usedBakedDiffuse = false;
                DecodedStickerImage? effectiveDiffuse = prim.DiffuseTexture;
                if (md?.HasDualUvDiffuseMultiply == true)
                {
                    DecodedStickerImage? d2Img = null;
                    if (prim.DiffuseGraphTextures != null)
                    {
                        if (prim.DiffuseGraphTextures.TryGetValue(md.DiffuseTextureSlot, out var d1))
                            effectiveDiffuse = d1;
                        if (prim.DiffuseGraphTextures.TryGetValue(md.Diffuse2TextureSlot, out var d2))
                            d2Img = d2;
                    }
                    if (!d2Img.HasValue && md.Diffuse2TextureSlot == md.DiffuseTextureSlot && effectiveDiffuse.HasValue)
                    {
                        // Same texture used twice (e.g. b1 * b2 animated bubble multiply)
                        d2Img = effectiveDiffuse;
                    }

                    if (d2Img.HasValue)
                    {
                        diff2Tex = GetOrCreateTextureFromBgra(d2Img.Value, ownedTextures, groupTexSet);
                        var d2Affine = md.SampleDiffuse2UvAffine(0.0, uvSx, uvSy);
                        if (d2Affine.HasUv)
                        {
                            diff2UvTransform = new Vector4(d2Affine.M00, d2Affine.M11, d2Affine.OffsetX, d2Affine.OffsetY);
                            diff2UvShear = new Vector2(d2Affine.M01, d2Affine.M10);
                        }
                    }
                }
                else if (preBakedDiffuses != null && primIdx < preBakedDiffuses.Count && preBakedDiffuses[primIdx].HasValue)
                {
                    effectiveDiffuse = preBakedDiffuses[primIdx];
                    usedBakedDiffuse = true;
                }
                else if (prim.PreBakedDiffuse.HasValue)
                {
                    effectiveDiffuse = prim.PreBakedDiffuse;
                    usedBakedDiffuse = true;
                }
                if (effectiveDiffuse.HasValue)
                {
                    var dt = effectiveDiffuse.Value;
                    if (checkSeamlessTiling && md?.HasDualUvDiffuseMultiply != true && (addrU == TextureAddressMode.Wrap || addrV == TextureAddressMode.Wrap)
                        && dt.Width > 0 && dt.Height > 0)
                    {
                        bool checkU = addrU == TextureAddressMode.Wrap;
                        bool checkV = addrV == TextureAddressMode.Wrap;
                        var seamKey = dt.Compressed != null
                            ? new TextureCacheKey(dt.Compressed.Data, dt.Width, dt.Height, dt.Compressed.Format)
                            : new TextureCacheKey(dt.BgraPixels!, dt.Width, dt.Height);

                        if (_seamCache.TryGetValue(seamKey, out byte cachedMask))
                        {
                            bool needU = checkU && (cachedMask & 1) == 0;
                            bool needV = checkV && (cachedMask & 4) == 0;
                            if (!needU && !needV)
                            {
                                useSeamless = (checkU && (cachedMask & 2) != 0) || (checkV && (cachedMask & 8) != 0);
                            }
                            else
                            {
                                var seamCheckImg = dt.IsCompressed ? PlanetTextureCompositor.EnsureBgra(dt) : dt;
                                if (seamCheckImg.HasValue && seamCheckImg.Value.BgraPixels != null &&
                                    seamCheckImg.Value.BgraPixels.Length >= seamCheckImg.Value.Width * seamCheckImg.Value.Height * 4)
                                {
                                    if (needU)
                                    {
                                        bool sU = HasHardTileSeam(seamCheckImg.Value.BgraPixels, seamCheckImg.Value.Width, seamCheckImg.Value.Height, true, false);
                                        cachedMask = (byte)((cachedMask | 1) | (sU ? 2 : 0));
                                    }
                                    if (needV)
                                    {
                                        bool sV = HasHardTileSeam(seamCheckImg.Value.BgraPixels, seamCheckImg.Value.Width, seamCheckImg.Value.Height, false, true);
                                        cachedMask = (byte)((cachedMask | 4) | (sV ? 8 : 0));
                                    }
                                    _seamCache[seamKey] = cachedMask;
                                }
                                useSeamless = (checkU && (cachedMask & 2) != 0) || (checkV && (cachedMask & 8) != 0);
                            }
                        }
                        else
                        {
                            byte mask = 0;
                            var seamCheckImg = dt.IsCompressed ? PlanetTextureCompositor.EnsureBgra(dt) : dt;
                            if (seamCheckImg.HasValue && seamCheckImg.Value.BgraPixels != null &&
                                seamCheckImg.Value.BgraPixels.Length >= seamCheckImg.Value.Width * seamCheckImg.Value.Height * 4)
                            {
                                if (checkU)
                                {
                                    bool sU = HasHardTileSeam(seamCheckImg.Value.BgraPixels, seamCheckImg.Value.Width, seamCheckImg.Value.Height, true, false);
                                    mask = (byte)((mask | 1) | (sU ? 2 : 0));
                                }
                                if (checkV)
                                {
                                    bool sV = HasHardTileSeam(seamCheckImg.Value.BgraPixels, seamCheckImg.Value.Width, seamCheckImg.Value.Height, false, true);
                                    mask = (byte)((mask | 4) | (sV ? 8 : 0));
                                }
                                _seamCache[seamKey] = mask;
                            }
                            useSeamless = (checkU && (mask & 2) != 0) || (checkV && (mask & 8) != 0);
                        }
                    }
                    diffTex = GetOrCreateTextureFromBgra(dt, ownedTextures, groupTexSet);
                }

                GpuTexture? normTex = prim.NormalTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.NormalTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? norm2Tex = prim.Normal2Texture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.Normal2Texture.Value, ownedTextures, groupTexSet)
                    : (md != null && md.Normal2TextureSlot >= 0 && md.Normal2TextureSlot == md.NormalTextureSlot ? normTex : null);
                GpuTexture? specTex = prim.SpecularTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.SpecularTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? opTex = prim.OpacityTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.OpacityTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? emTex = prim.EmissiveTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.EmissiveTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? emMaskTex = prim.EmissiveMaskTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.EmissiveMaskTexture.Value, ownedTextures, groupTexSet)
                    : (md != null && md.SelfIlluminationMaskTextureSlot >= 0 && md.SelfIlluminationMaskTextureSlot == md.SelfIlluminationTextureSlot ? emTex : null);
                GpuTexture? refTex = prim.ReflectTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.ReflectTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? toonRampTex = prim.ToonRampTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.ToonRampTexture.Value, ownedTextures, groupTexSet)
                    : null;
                GpuTexture? anisoTex = prim.AnisoTexture.HasValue
                    ? GetOrCreateTextureFromBgra(prim.AnisoTexture.Value, ownedTextures, groupTexSet)
                    : null;

                // (uvSx, uvSy already computed above for diff2UvTransform)
                float staticSx = uvSx;
                float staticSy = uvSy;
                float staticOx = 0f;
                float staticOy = 0f;
                float opSx = uvSx, opSy = uvSy, opOx = 0f, opOy = 0f;
                float normSx = uvSx, normSy = uvSy, normOx = 0f, normOy = 0f;
                float norm2Sx = uvSx, norm2Sy = uvSy, norm2Ox = 0f, norm2Oy = 0f;
                float emSx = uvSx, emSy = uvSy, emOx = 0f, emOy = 0f;
                float emMaskSx = uvSx, emMaskSy = uvSy, emMaskOx = 0f, emMaskOy = 0f;
                var uvShear = Vector2.Zero;
                var opUvShear = Vector2.Zero;
                var normUvShear = Vector2.Zero;
                var norm2UvShear = Vector2.Zero;
                var emUvShear = Vector2.Zero;
                var emMaskUvShear = Vector2.Zero;
                if (md != null && !usedBakedDiffuse)
                {
                    var uvSample = md.SampleUvTransform(0.0, uvSx, uvSy);
                    if (uvSample.HasUv)
                    {
                        staticSx = uvSample.ScaleX;
                        staticSy = uvSample.ScaleY;
                        staticOx = uvSample.OffsetX;
                        staticOy = uvSample.OffsetY;
                        uvShear = new Vector2(uvSample.ShearXY, uvSample.ShearYX);
                    }
                    else if (md.DiffuseTextureSlot < 0 && md.SpecularTextureSlot >= 0)
                    {
                        var specSample = md.SampleSpecularUvAffine(0.0, uvSx, uvSy);
                        if (specSample.HasUv)
                        {
                            staticSx = specSample.M00;
                            staticSy = specSample.M11;
                            staticOx = specSample.OffsetX;
                            staticOy = specSample.OffsetY;
                            uvShear = new Vector2(specSample.M01, specSample.M10);
                        }
                    }
                    var opSample = md.SampleOpacityUvAffine(0.0, uvSx, uvSy);
                    if (opSample.HasUv)
                    {
                        opSx = opSample.M00;
                        opSy = opSample.M11;
                        opOx = opSample.OffsetX;
                        opOy = opSample.OffsetY;
                        opUvShear = new Vector2(opSample.M01, opSample.M10);
                    }
                    var normSample = md.SampleNormalUvAffine(0.0, uvSx, uvSy);
                    if (normSample.HasUv)
                    {
                        normSx = normSample.M00;
                        normSy = normSample.M11;
                        normOx = normSample.OffsetX;
                        normOy = normSample.OffsetY;
                        normUvShear = new Vector2(normSample.M01, normSample.M10);
                    }
                    var norm2Sample = md.SampleNormal2UvAffine(0.0, uvSx, uvSy);
                    if (norm2Sample.HasUv)
                    {
                        norm2Sx = norm2Sample.M00;
                        norm2Sy = norm2Sample.M11;
                        norm2Ox = norm2Sample.OffsetX;
                        norm2Oy = norm2Sample.OffsetY;
                        norm2UvShear = new Vector2(norm2Sample.M01, norm2Sample.M10);
                    }
                    var emSample = md.SampleEmissiveUvAffine(0.0, uvSx, uvSy);
                    if (emSample.HasUv)
                    {
                        emSx = emSample.M00;
                        emSy = emSample.M11;
                        emOx = emSample.OffsetX;
                        emOy = emSample.OffsetY;
                        emUvShear = new Vector2(emSample.M01, emSample.M10);
                    }
                    var emMaskSample = md.SampleEmissiveMaskUvAffine(0.0, uvSx, uvSy);
                    if (emMaskSample.HasUv)
                    {
                        emMaskSx = emMaskSample.M00;
                        emMaskSy = emMaskSample.M11;
                        emMaskOx = emMaskSample.OffsetX;
                        emMaskOy = emMaskSample.OffsetY;
                        emMaskUvShear = new Vector2(emMaskSample.M01, emMaskSample.M10);
                    }
                }

                bool isGlossy = md?.IsSpecular == true;
                bool isReflective = md?.IsReflectiveOrGlassy == true;
                float specPower = md != null && isGlossy ? (float)md.ComputeSpecularPower() : 22f;
                float specIntensity = md != null && isGlossy ? (float)md.ComputeSpecularIntensity() : 0.0f;
                float sheen = md != null && isReflective ? (float)md.ComputeReflectiveSheen() : 0f;
                float bump = md != null && normTex != null ? (float)Math.Clamp(md.BumpLevel > 0 ? md.BumpLevel : 0.55f, 0.1f, 1.5f) : 0f;
                float fresnelPower = md != null && float.IsFinite(md.FresnelFalloffPower) ? Math.Clamp(md.FresnelFalloffPower * 2.2f, 1.8f, 5.2f) : 3.2f;
                float fresnelMult = md != null && float.IsFinite(md.FresnelMultiplier) ? Math.Clamp(md.FresnelMultiplier, 0.2f, 1.4f) : 0.9f;
                float fresnelOff = md != null && float.IsFinite(md.FresnelOffset) ? Math.Clamp(md.FresnelOffset, -0.3f, 0.4f) : 0f;
                bool isAlphaClippedAdditive = md?.IsAdditiveBlend == true && md?.IsAlphaClip == true;
                bool isGlass = md?.IsGlass == true;
                bool isAdditive = ShouldUseAdditiveRayPath(md, allowStickerOverlay);
                bool isSmokyAdditive = isAdditive && (allowStickerOverlay || isMoon) && md?.HasOpacityPort != true && md?.HasSelfIlluminationPort != true;
                bool ignoreAlphaForAdditive = isAdditive && md?.IsAdditiveNoAlpha == true;
                // Match brdf.cg: PROPERTIES & GLASS without an OPACITY port writes illumination = tintcol.w (1.0).
                bool isSolidGlass = isGlass && opTex == null && md?.HasOpacityPort != true && !isAdditive;
                bool isAlphaClip = md?.IsAlphaClip == true && !isAdditive && !isAlphaClippedAdditive;
                // Keep earth2 globe layers (ocean/continents with no opacity texture) in the depth-writing
                // opaque pass so lower layers (e.g. sea / land_1 drawn later in the mesh) cannot paint over
                // raised continents in Pass 2.
                bool isOpaqueGlobeLayer = allowStickerOverlay && !isAdditive && !isAlphaClippedAdditive && opTex == null;
                bool isTransparent = !isOpaqueGlobeLayer && (isAdditive || isAlphaClippedAdditive || (!isAlphaClip && !isSolidGlass && (opTex != null || (md?.HasOpacityPort == true) || (md?.IsAlphaBlended == true))));
                // Match LBP's brdf.cg/GfxAssembler: diffuse.a is used when PROPERTIES & ALPHA is active
                // (alpha-clip flag or separate opacity port), for additive/unparsed materials, or for
                // translucent alphaLayer 0x80 materials (e.g. cosmos_capsule_glassy.gmat with DXT5 alpha 0..79)
                // that carry no OPACITY port but store real translucency in diffuse.a.
                bool useTranslucentDiffuseAlpha = ShouldUseTranslucentDiffuseAlpha(
                    md,
                    hasOpacityTex: opTex != null,
                    isOpaqueGlobeLayer: isOpaqueGlobeLayer,
                    diffuseHasMeaningfulAlpha: prim.DiffuseTexture.HasValue && HasMeaningfulAlpha(prim.DiffuseTexture.Value));
                bool useDiffuseAlpha = isAdditive || isAlphaClip || isAlphaClippedAdditive || useTranslucentDiffuseAlpha || md == null;

                // Keep solid glass/ice decorations crisp so subtle normal maps (e.g. blondehair_normal.tex)
                // and specular reflections are not blurred into flat gray.
                float effectiveSoftness = (isGlass && opTex == null)
                    ? Math.Min(surfaceSoftness, 0.25f)
                    : surfaceSoftness;

                bool hasExplicitBaseTint = md?.DiffuseColorTint.HasValue == true ||
                    (md?.UsesThingColor == true && editorColorArgb != -1 && editorColorArgb != 0);
                var baseColor = (diffTex != null || hasExplicitBaseTint) ? Vector4.One : new Vector4(fallbackColor, 1f);
                if (!usedBakedDiffuse)
                {
                    if (md?.DiffuseColorTint is { } ct)
                    {
                        // MaterialBox COLOR nodes are stored in linear RGB, while PS_Main applies
                        // SrgbToLinear(texCol * gBaseColor). Encode to sRGB so the shader recovers
                        // the exact original linear color (prevents dark purple/orange flowers).
                        static float LinearToSrgb(float c) =>
                            MathF.Pow(Math.Clamp(float.IsFinite(c) ? c : 1f, 0f, 1f), 1f / 2.2f);
                        baseColor = new Vector4(
                            baseColor.X * LinearToSrgb(ct.R),
                            baseColor.Y * LinearToSrgb(ct.G),
                            baseColor.Z * LinearToSrgb(ct.B),
                            baseColor.W * Math.Clamp(ct.A <= 0.001f ? 1f : ct.A, 0.05f, 1f));
                    }
                    if (md?.UsesThingColor == true && editorColorArgb != -1 && editorColorArgb != 0)
                    {
                        uint argb = unchecked((uint)editorColorArgb);
                        float er = ((argb >> 16) & 0xFF) / 255f;
                        float eg = ((argb >> 8) & 0xFF) / 255f;
                        float eb = (argb & 0xFF) / 255f;
                        baseColor = new Vector4(baseColor.X * er, baseColor.Y * eg, baseColor.Z * eb, baseColor.W);
                    }
                }

                // Apply constant scalar OPACITY (e.g. vic_lab_wall_lamp_glassy.gmat's COLOR(0.5) over Picture Frame - Lady)
                // when no opacity texture is wired, matching brdf.cg GetAlpha(). Skip for opaque earth2 globe layers so
                // they do not bleed the transparent D3DImage clear buffer (starfield) through the planet surface.
                if (!isOpaqueGlobeLayer && md?.HasOpacityPort == true && opTex == null && md.OpacityConstant is { } opConst)
                {
                    baseColor.W *= Math.Clamp(opConst, 0f, 1f);
                }

                var emissiveTexTint = Vector3.One;
                if (md?.EmissiveColorTint is { } ect)
                {
                    emissiveTexTint = new Vector3(
                        emissiveTexTint.X * Math.Max(0f, ect.R),
                        emissiveTexTint.Y * Math.Max(0f, ect.G),
                        emissiveTexTint.Z * Math.Max(0f, ect.B));
                }
                if (md?.EmissiveUsesThingColor == true && editorColorArgb != -1 && editorColorArgb != 0)
                {
                    uint argb = unchecked((uint)editorColorArgb);
                    float er = MathF.Pow(((argb >> 16) & 0xFF) / 255f, 2.2f);
                    float eg = MathF.Pow(((argb >> 8) & 0xFF) / 255f, 2.2f);
                    float eb = MathF.Pow((argb & 0xFF) / 255f, 2.2f);
                    emissiveTexTint = new Vector3(emissiveTexTint.X * er, emissiveTexTint.Y * eg, emissiveTexTint.Z * eb);
                }

                // Handle untextured SELF_ILLUM materials (e.g. proc_da_vinci_glow.gmat wiring THING_COLOR
                // or a constant COLOR straight into SELF_ILLUM) so glowing tube cores do not render black.
                var emissiveColor = Vector4.Zero;
                if (md?.HasSelfIlluminationPort == true && emTex == null && !md.IsEmissiveColorAnimated &&
                    (md.EmissiveUsesThingColor || md.EmissiveColorTint.HasValue))
                {
                    emissiveColor = new Vector4(emissiveTexTint, 1.5f);
                }

                var reflectTint = Vector3.One;
                if (md?.ReflectColorTint is { } rct)
                {
                    reflectTint = new Vector3(
                        reflectTint.X * Math.Max(0f, rct.R),
                        reflectTint.Y * Math.Max(0f, rct.G),
                        reflectTint.Z * Math.Max(0f, rct.B));
                }
                if (md?.ReflectUsesThingColor == true && editorColorArgb != -1 && editorColorArgb != 0)
                {
                    uint argb = unchecked((uint)editorColorArgb);
                    float er = MathF.Pow(((argb >> 16) & 0xFF) / 255f, 2.2f);
                    float eg = MathF.Pow(((argb >> 8) & 0xFF) / 255f, 2.2f);
                    float eb = MathF.Pow((argb & 0xFF) / 255f, 2.2f);
                    reflectTint = new Vector3(reflectTint.X * er, reflectTint.Y * eg, reflectTint.Z * eb);
                }

                var emissiveFresnel = Vector4.Zero;
                if (md?.EmissiveFresnelPower > 0.0f && md.EmissiveFresnelColor is { } efc)
                {
                    emissiveFresnel = new Vector4(
                        Math.Max(0f, efc.R),
                        Math.Max(0f, efc.G),
                        Math.Max(0f, efc.B),
                        Math.Clamp(md.EmissiveFresnelPower, 0.01f, 8.0f));
                }

                var st7Params = Vector4.Zero;
                if (md?.HasSt7Port == true)
                {
                    if (md.St7Color is { } st7c)
                    {
                        st7Params.X = Math.Max(0f, st7c.R);
                        st7Params.Y = Math.Max(0f, st7c.G);
                        st7Params.Z = Math.Max(0f, st7c.B);
                    }
                    if (md.St7UsesFresnel)
                        st7Params.W = Math.Max(0.1f, md.St7FresnelPower);
                }

                targetDraws.Add(new DrawItem
                {
                    Mesh = gpuMesh,
                    LocalWorld = localWorld,
                    DiffuseTex = diffTex,
                    Diffuse2Tex = diff2Tex,
                    NormalTex = normTex,
                    Normal2Tex = norm2Tex,
                    SpecularTex = specTex,
                    OpacityTex = opTex,
                    EmissiveTex = emTex,
                    EmissiveMaskTex = emMaskTex,
                    ReflectTex = refTex,
                    LightmapTex = lightmapTex,
                    ToonRampTex = toonRampTex,
                    AnisoTex = anisoTex,
                    RefractiveIndex = md != null && float.IsFinite(md.RefractiveIndex) ? Math.Clamp(md.RefractiveIndex, 0.01f, 3.0f) : 0.01f,
                    ReflectionBlurBias = md != null && float.IsFinite(md.ReflectionBlur) ? Math.Clamp(md.ReflectionBlur - 1.0f, 0.0f, 6.0f) : 0.0f,
                    HasShadow = !isBackdrop && hasShadow,
                    CastShadows = castShadows,
                    ReceiveShadows = !isBackdrop && (md?.ReceiveShadows ?? true),
                    MatReceiveShadows = md?.ReceiveShadows ?? true,
                    ReceiveSun = md?.ReceiveSun ?? true,
                    ReceiveSpriteLights = md?.ReceiveSpriteLights ?? true,
                    IsBackdrop = isBackdrop,
                    MaterialShadowCastMode = md?.ShadowCastMode ?? 1,
                    BaseColor = baseColor,
                    EmissiveColor = emissiveColor,
                    EmissiveTexTint = emissiveTexTint,
                    EmissiveMultiplyDiffuse2 = diff2Tex != null && md != null && md.HasDualUvDiffuseMultiply &&
                        (md.SelfIlluminationTextureSlot == md.DiffuseTextureSlot || md.SelfIlluminationTextureSlot == md.Diffuse2TextureSlot),
                    UvTransform = new Vector4(staticSx, staticSy, staticOx, staticOy),
                    OpacityUvTransform = new Vector4(opSx, opSy, opOx, opOy),
                    NormalUvTransform = new Vector4(normSx, normSy, normOx, normOy),
                    Normal2UvTransform = new Vector4(norm2Sx, norm2Sy, norm2Ox, norm2Oy),
                    EmissiveUvTransform = new Vector4(emSx, emSy, emOx, emOy),
                    EmissiveMaskUvTransform = new Vector4(emMaskSx, emMaskSy, emMaskOx, emMaskOy),
                    UvShear = uvShear,
                    Diffuse2UvShear = diff2UvShear,
                    OpacityUvShear = opUvShear,
                    NormalUvShear = normUvShear,
                    Normal2UvShear = norm2UvShear,
                    EmissiveUvShear = emUvShear,
                    EmissiveMaskUvShear = emMaskUvShear,
                    EmissiveUvChannel = md?.EmissiveTextureBox?.Channel ?? 0,
                    EmissiveMaskUvChannel = md?.EmissiveMaskTextureBox?.Channel ?? 0,
                    Normal2UvChannel = md?.Normal2TextureBox?.Channel ?? 0,
                    St7Params = st7Params,
                    BumpLevel = bump,
                    SpecPower = specPower,
                    SpecIntensity = specIntensity,
                    AlphaTestLevel = md != null ? Math.Clamp(md.AlphaTestLevel, 0.05f, 0.95f) : 0.5f,
                    ReflectiveSheen = sheen,
                    FresnelPower = fresnelPower,
                    FresnelMult = fresnelMult,
                    FresnelOffset = fresnelOff,
                    IsAlphaClip = isAlphaClip,
                    IsTwoSided = md?.IsTwoSided != false,
                    IsTransparent = isTransparent,
                    IsAdditive = isAdditive,
                    IsSmokyAdditive = isSmokyAdditive,
                    IgnoreAlphaForAdditive = ignoreAlphaForAdditive,
                    IsGlass = isGlass,
                    AlphaMode = md?.AlphaMode ?? 0,
                    DiffuseUvChannel = md?.PrimaryTextureBox?.Channel ?? 0,
                    Diffuse2UvChannel = md?.Diffuse2UvChannel ?? 0,
                    Diffuse2UvTransform = diff2UvTransform,
                    OpacityChannel = ResolveOpacityChannel(md, prim.OpacityTexture),
                    HasConstSpecular = md?.SpecularColorTint.HasValue == true,
                    SpecularColor = md?.SpecularColorTint is { } sc
                        ? new Vector3(Math.Max(0f, sc.R), Math.Max(0f, sc.G), Math.Max(0f, sc.B))
                        : Vector3.One,
                    ReflectMixWeight = md != null ? Math.Clamp(md.ReflectMixWeight, 0f, 1f) : 1.0f,
                    ReflectTint = reflectTint,
                    EmissiveFresnel = emissiveFresnel,
                    UseDiffuseAlpha = useDiffuseAlpha,
                    AllowStickerOverlay = allowStickerOverlay,
                    IsMoon = isMoon,
                    UseSeamlessBlend = useSeamless,
                    SurfaceSoftness = effectiveSoftness,
                    AddressU = addrU,
                    AddressV = addrV,
                    OpacityAddressU = opAddrU,
                    OpacityAddressV = opAddrV,
                    EmissiveAddressU = emAddrU,
                    EmissiveAddressV = emAddrV,
                    EmissiveMaskAddressU = emMaskAddrU,
                    EmissiveMaskAddressV = emMaskAddrV,
                    Normal2AddressU = norm2AddrU,
                    Normal2AddressV = norm2AddrV,
                    MaterialData = md,
                    OverrideUvScaleX = uvSx,
                    OverrideUvScaleY = uvSy
                });
            }
        }

        private GpuMesh CreateGpuMeshFromRaw(
            LbpRawPrimitiveGeometry raw,
            System.Windows.Rect? decalUvBounds = null,
            bool isDynamic = false,
            bool keepCpuGeometry = false)
        {
            bool remapDecal = decalUvBounds is { IsEmpty: false } db && db.Width > 1e-4 && db.Height > 1e-4;
            int vCount = raw.Vertices.Length;
            Vertex[] verts;

            if (!remapDecal && raw.HasValidPackedTangents && !isDynamic)
            {
                // Identical StructLayout.Sequential binary layout: single contiguous block copy.
                verts = new Vertex[vCount];
                var srcBytes = MemoryMarshal.AsBytes(raw.Vertices.AsSpan());
                var dstBytes = MemoryMarshal.AsBytes(verts.AsSpan());
                srcBytes.CopyTo(dstBytes);
                return CreateGpuMesh(verts, raw.Indices, isDynamic: false, keepCpuGeometry: keepCpuGeometry);
            }

            verts = new Vertex[vCount];
            var src = raw.Vertices;
            if (remapDecal)
            {
                float dbLeft = (float)decalUvBounds!.Value.Left;
                float dbTop = (float)decalUvBounds!.Value.Top;
                float dbInvW = (float)(1.0 / decalUvBounds!.Value.Width);
                float dbInvH = (float)(1.0 / decalUvBounds!.Value.Height);
                for (int i = 0; i < vCount; i++)
                {
                    var sv = src[i];
                    verts[i] = new Vertex
                    {
                        Position = sv.Position,
                        Normal = sv.Normal,
                        Tangent = sv.Tangent,
                        Uv0 = sv.Uv0,
                        UvDecal = new Vector2((sv.UvDecal.X - dbLeft) * dbInvW, (sv.UvDecal.Y - dbTop) * dbInvH),
                        Uv1 = sv.Uv1
                    };
                }
            }
            else
            {
                MemoryMarshal.AsBytes(src.AsSpan()).CopyTo(MemoryMarshal.AsBytes(verts.AsSpan()));
            }

            if (!raw.HasValidPackedTangents)
                ComputeTangents(verts, raw.Indices);

            return CreateGpuMesh(verts, raw.Indices, isDynamic, keepCpuGeometry || isDynamic);
        }

        private GpuMesh CreateGpuMeshFromWpf(
            MeshGeometry3D geom,
            MeshGeometry3D? decalGeom = null,
            System.Windows.Rect? decalUvBounds = null,
            MeshGeometry3D? uv1Geom = null,
            Vector3D[]? packedTangents = null,
            bool isDynamic = false,
            bool keepCpuGeometry = false,
            System.Windows.Point[]? decalUvs = null,
            System.Windows.Point[]? uv1Uvs = null)
        {
            int vCount = geom.Positions.Count;
            bool hasDecalUvsArr = decalUvs != null && decalUvs.Length == vCount;
            bool hasDecalUvsGeom = !hasDecalUvsArr && decalGeom != null && decalGeom.TextureCoordinates.Count == vCount;
            bool hasUv1sArr = uv1Uvs != null && uv1Uvs.Length == vCount;
            bool hasUv1sGeom = !hasUv1sArr && uv1Geom != null && uv1Geom.TextureCoordinates.Count == vCount;
            bool hasPackedTangents = packedTangents != null && packedTangents.Length == vCount;
            bool remapDecal = decalUvBounds is { IsEmpty: false } db && db.Width > 1e-4 && db.Height > 1e-4;
            double dbLeft = remapDecal ? decalUvBounds!.Value.Left : 0.0;
            double dbTop = remapDecal ? decalUvBounds!.Value.Top : 0.0;
            double dbInvW = remapDecal ? 1.0 / decalUvBounds!.Value.Width : 1.0;
            double dbInvH = remapDecal ? 1.0 / decalUvBounds!.Value.Height : 1.0;
            var verts = new Vertex[vCount];
            var indices = new int[geom.TriangleIndices.Count];
            for (int i = 0; i < indices.Length; i++)
                indices[i] = geom.TriangleIndices[i];

            int validPackedCount = 0;
            for (int i = 0; i < vCount; i++)
            {
                var p = geom.Positions[i];
                var n = i < geom.Normals.Count ? geom.Normals[i] : new Vector3D(0, 1, 0);
                var uv = i < geom.TextureCoordinates.Count ? geom.TextureCoordinates[i] : new System.Windows.Point(0, 0);
                var duv = hasDecalUvsArr ? decalUvs![i] : (hasDecalUvsGeom ? decalGeom!.TextureCoordinates[i] : uv);
                var uv1 = hasUv1sArr ? uv1Uvs![i] : (hasUv1sGeom ? uv1Geom!.TextureCoordinates[i] : duv);
                if (remapDecal)
                {
                    duv = new System.Windows.Point((duv.X - dbLeft) * dbInvW, (duv.Y - dbTop) * dbInvH);
                }

                var tan = new Vector4(1, 0, 0, 1);
                if (hasPackedTangents)
                {
                    var pt = packedTangents![i];
                    if (pt.LengthSquared > 1e-8)
                    {
                        var normV = n.LengthSquared > 1e-10 ? Vector3.Normalize(ToVec3(n)) : Vector3.UnitY;
                        var tV = ToVec3(pt);
                        tV -= normV * Vector3.Dot(normV, tV);
                        if (tV.LengthSquared() > 1e-8f)
                        {
                            tan = new Vector4(Vector3.Normalize(tV), 1f);
                            validPackedCount++;
                        }
                    }
                }

                verts[i] = new Vertex
                {
                    Position = ToVec3(p),
                    Normal = n.LengthSquared > 1e-10 ? Vector3.Normalize(ToVec3(n)) : Vector3.UnitY,
                    Tangent = tan,
                    Uv0 = new Vector2((float)uv.X, (float)uv.Y),
                    UvDecal = new Vector2((float)duv.X, (float)duv.Y),
                    Uv1 = new Vector2((float)uv1.X, (float)uv1.Y)
                };
            }

            if (geom.Normals.Count != vCount)
                ComputeFallbackNormals(verts, indices);

            // Prefer RMesh packed tangents when present; fall back to UV-derived tangents otherwise.
            if (!hasPackedTangents || validPackedCount < vCount / 2)
                ComputeTangents(verts, indices);
            return CreateGpuMesh(verts, indices, isDynamic, keepCpuGeometry || isDynamic);
        }

        private static void ComputeFallbackNormals(Vertex[] verts, int[] indices)
        {
            var accum = new Vector3[verts.Length];
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
                var fn = Vector3.Cross(verts[i1].Position - verts[i0].Position, verts[i2].Position - verts[i0].Position);
                accum[i0] += fn;
                accum[i1] += fn;
                accum[i2] += fn;
            }
            for (int i = 0; i < verts.Length; i++)
                verts[i].Normal = accum[i].LengthSquared() > 1e-10f ? Vector3.Normalize(accum[i]) : Vector3.UnitY;
        }

        private static void ComputeTangents(Vertex[] verts, int[] indices)
        {
            var tan1 = new Vector3[verts.Length];
            var tan2 = new Vector3[verts.Length];

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
                var v0 = verts[i0].Position; var v1 = verts[i1].Position; var v2 = verts[i2].Position;
                var w0 = verts[i0].Uv0; var w1 = verts[i1].Uv0; var w2 = verts[i2].Uv0;

                float x1 = v1.X - v0.X, x2 = v2.X - v0.X;
                float y1 = v1.Y - v0.Y, y2 = v2.Y - v0.Y;
                float z1 = v1.Z - v0.Z, z2 = v2.Z - v0.Z;
                float s1 = w1.X - w0.X, s2 = w2.X - w0.X;
                float t1 = w1.Y - w0.Y, t2 = w2.Y - w0.Y;

                float denom = s1 * t2 - s2 * t1;
                if (MathF.Abs(denom) < 1e-8f) continue;
                float r = 1.0f / denom;

                var sdir = new Vector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
                var tdir = new Vector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
                tan1[i0] += sdir; tan1[i1] += sdir; tan1[i2] += sdir;
                tan2[i0] += tdir; tan2[i1] += tdir; tan2[i2] += tdir;
            }

            for (int i = 0; i < verts.Length; i++)
            {
                var n = verts[i].Normal;
                var t = tan1[i];
                var ortho = t - n * Vector3.Dot(n, t);
                if (ortho.LengthSquared() < 1e-10f)
                {
                    var fallback = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                    ortho = Vector3.Cross(fallback, n);
                }
                ortho = Vector3.Normalize(ortho);
                float handedness = Vector3.Dot(Vector3.Cross(n, t), tan2[i]) < 0f ? -1f : 1f;
                verts[i].Tangent = new Vector4(ortho, handedness);
            }
        }

        private GpuMesh CreateGpuMesh(Vertex[] verts, int[] indices, bool isDynamic = false, bool keepCpuGeometry = false)
        {
            var vb = isDynamic
                ? _device.CreateBuffer(verts.AsSpan(), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write)
                : _device.CreateBuffer(verts.AsSpan(), BindFlags.VertexBuffer);
            var ib = _device.CreateBuffer(indices.AsSpan(), BindFlags.IndexBuffer);
            Vector3[] cpuPos;
            int[] cpuIdx;
            Vector3 boundsCenter = Vector3.Zero;
            float boundsRadius = 0f;
            if (keepCpuGeometry || isDynamic)
            {
                cpuPos = new Vector3[verts.Length];
                cpuIdx = indices;
                if (verts.Length > 0)
                {
                    var min = verts[0].Position;
                    var max = min;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        var p = verts[i].Position;
                        cpuPos[i] = p;
                        min = Vector3.Min(min, p);
                        max = Vector3.Max(max, p);
                    }
                    boundsCenter = (min + max) * 0.5f;
                    float maxDistSq = 0f;
                    for (int i = 0; i < cpuPos.Length; i++)
                    {
                        float dSq = Vector3.DistanceSquared(cpuPos[i], boundsCenter);
                        if (dSq > maxDistSq) maxDistSq = dSq;
                    }
                    boundsRadius = MathF.Sqrt(maxDistSq);
                }
            }
            else
            {
                cpuPos = [];
                cpuIdx = [];
            }
            Vector3[]? restNormals = null;
            if (isDynamic && verts.Length > 0)
            {
                restNormals = new Vector3[verts.Length];
                for (int i = 0; i < verts.Length; i++) restNormals[i] = verts[i].Normal;
            }
            return new GpuMesh
            {
                VertexBuffer = vb,
                IndexBuffer = ib,
                IndexCount = indices.Length,
                CpuPositions = cpuPos,
                CpuIndices = cpuIdx,
                BoundsCenter = boundsCenter,
                BoundsRadius = boundsRadius,
                RestNormals = restNormals,
                CpuVertices = isDynamic ? verts : null,
                IsDynamic = isDynamic
            };
        }

        private GpuTexture CreateTextureFromImageSource(ImageSource source)
        {
            if (source is BitmapSource bmp)
                return CreateTextureFromBitmap(bmp);

            // Rasterize unexpected DrawingImage/etc. cleanly
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawImage(source, new System.Windows.Rect(0, 0, 256, 256));
            var rtb = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return CreateTextureFromBitmap(rtb);
        }

        private GpuTexture CreateTextureFromBitmap(BitmapSource source)
        {
            BitmapSource bgra = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = Math.Max(1, bgra.PixelWidth);
            int h = Math.Max(1, bgra.PixelHeight);
            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);
            return CreateTextureFromBgra(pixels, w, h);
        }

        private unsafe GpuTexture CreateTextureFromCompressed(CompressedTextureData compressed)
        {
            var dxgiFormat = compressed.Format switch
            {
                CompressedTextureFormat.Bc1 => Format.BC1_UNorm,
                CompressedTextureFormat.Bc2 => Format.BC2_UNorm,
                CompressedTextureFormat.Bc3 => Format.BC3_UNorm,
                _ => throw new ArgumentOutOfRangeException(nameof(compressed.Format))
            };

            var desc = new Texture2DDescription
            {
                Width = (uint)compressed.Width,
                Height = (uint)compressed.Height,
                MipLevels = (uint)compressed.MipCount,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource
            };

            var subresources = new SubresourceData[compressed.MipCount];
            fixed (byte* basePtr = compressed.Data)
            {
                for (int m = 0; m < compressed.MipCount; m++)
                {
                    subresources[m] = new SubresourceData(
                        (IntPtr)(basePtr + compressed.MipOffsets[m]),
                        (uint)compressed.MipRowPitches[m],
                        (uint)compressed.MipSizes[m]);
                }

                var tex = _device.CreateTexture2D(desc, subresources);
                var srv = _device.CreateShaderResourceView(tex);
                return new GpuTexture { Texture = tex, Srv = srv };
            }
        }

        private unsafe GpuTexture CreateTextureFromBgra(byte[] pixels, int width, int height)
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 0, // full mip chain for crisp angled/distant textures!
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                MiscFlags = ResourceOptionFlags.GenerateMips
            };

            var tex = _device.CreateTexture2D(desc);
            fixed (byte* p = pixels)
            {
                _context.UpdateSubresource(tex, 0, null, (IntPtr)p, (uint)(width * 4), 0);
            }
            var srv = _device.CreateShaderResourceView(tex);
            _context.GenerateMips(srv);
            return new GpuTexture { Texture = tex, Srv = srv };
        }

        private unsafe void WriteConstantBuffer<T>(ID3D11Buffer buffer, ref T data) where T : unmanaged
        {
            var mapped = _context.Map(buffer, MapMode.WriteDiscard);
            try
            {
                *(T*)mapped.DataPointer = data;
            }
            finally
            {
                _context.Unmap(buffer);
            }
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
