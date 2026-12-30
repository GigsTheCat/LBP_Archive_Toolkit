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
    /// Nested GPU resource types, constant buffers, draw items, and cache keys.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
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

    }
}
