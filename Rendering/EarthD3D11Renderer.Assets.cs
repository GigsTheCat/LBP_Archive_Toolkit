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
    /// Mesh/texture upload helpers, material draw creation, tiling seam detection, and buffer utilities.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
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

        internal static bool IsSolidGlassMaterial(LbpMaterialData? md, bool hasOpacityTex, bool isAdditive) =>
            md?.IsGlass == true && !hasOpacityTex && !isAdditive && (!md.HasOpacityPort || md.AlphaMode == 1);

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
                // Match brdf.cg (LBP1 line 581): PROPERTIES & GLASS without an opacity texture already refracts
                // cbuf internally and writes fragColor.a = 1.0. Skip scalar OPACITY constants on mode=1 GLASS
                // (e.g. icicles: layer=0xC0, mode=1, opConst=0.10) so they do not fade into ghostly silhouettes,
                // while preserving scalar opacity on translucent layer=0x80 materials (e.g. vic_lab_wall_lamp_glassy).
                bool isSolidGlass = IsSolidGlassMaterial(md, hasOpacityTex: opTex != null, isAdditive: isAdditive);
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
                if (!isOpaqueGlobeLayer && !isSolidGlass && md?.HasOpacityPort == true && opTex == null && md.OpacityConstant is { } opConst)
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

    }
}
