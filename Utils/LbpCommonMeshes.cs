using LbpArchiveToolkit.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Built-in mesh GUIDs from cwlib's CommonMeshes.java and reusable loader for turning
    /// RMesh + diffuse-only RGfxMaterial + RTexture resources into WPF Model3DGroups.
    /// </summary>
    public static class LbpCommonMeshes
    {
        public const uint PolaroidGuid = 27162;
        public const uint BubbleGuid = 68653;
        public const uint LevelBadgeGuid = 16006;
        public const uint AdventureBadgeGuid = 642431;

        // Verified from real user.planets archive files (earth2 / moon2 Things).
        public const uint EarthMeshGuid = 10173;
        public const uint EarthShadowMeshGuid = 144897;
        public const uint MoonMeshGuid = 15982;
        public const uint MoonShadowMeshGuid = 145741;

        public sealed record AnimatedMaterialBinding(
            ImageBrush? DiffuseBrush,
            SolidColorBrush? EmissiveBrush,
            LbpMaterialData Material,
            float BaseUvScaleX,
            float BaseUvScaleY);

        public sealed record LoadedMeshPrimitive(
            MeshGeometry3D Geometry,
            MeshGeometry3D? DecalGeometry,
            DecodedStickerImage? DiffuseTexture,
            int Region = 0,
            float UvScaleX = 1.0f,
            float UvScaleY = 1.0f,
            LbpMaterialData? MaterialData = null,
            DecodedStickerImage? SpecularTexture = null,
            DecodedStickerImage? NormalTexture = null,
            DecodedStickerImage? OpacityTexture = null,
            DecodedStickerImage? EmissiveTexture = null,
            IReadOnlyDictionary<int, DecodedStickerImage>? DiffuseGraphTextures = null,
            DecodedStickerImage? PreBakedDiffuse = null,
            DecodedStickerImage? ReflectTexture = null,
            MeshGeometry3D? Uv1Geometry = null,
            Vector3D[]? PackedTangents = null,
            DecodedStickerImage? ToonRampTexture = null,
            DecodedStickerImage? AnisoTexture = null,
            DecodedStickerImage? EmissiveMaskTexture = null,
            int[]? SourceVertexIndices = null,
            DecodedStickerImage? Normal2Texture = null,
            System.Windows.Point[]? DecalUvs = null,
            System.Windows.Point[]? Uv1Uvs = null);

        public sealed record BackdropAnimationInfo(
            LbpAnimationData Animation,
            float AnimPos = 0f,
            float AnimSpeed = 1f,
            bool AnimLoop = true,
            float LoopStart = 0f,
            float LoopEnd = 1f);

        public sealed record LoadedLbpMeshAsset(
            List<LoadedMeshPrimitive> Primitives,
            Point3D BoundsCenter,
            double BoundsRadius,
            LbpMeshBone[] Bones,
            IReadOnlyList<Matrix3D>? BoneLocalPoses = null,
            System.Windows.Rect? DecalUvBounds = null,
            DecodedStickerImage? LightmapTexture = null,
            DecodedStickerImage? RisemapTexture = null,
            DecodedStickerImage? FallmapTexture = null,
            Matrix3D? WorldTransform = null,
            LbpSoftbodyData? SoftbodyData = null,
            int EditorColor = -1,
            LbpMeshData? RawMeshData = null,
            BackdropAnimationInfo? Animation = null);

        public static System.Windows.Rect GetEffectiveDecalUvBounds(LoadedLbpMeshAsset asset)
        {
            if (asset.DecalUvBounds is { IsEmpty: false } b && b.Width > 1e-4 && b.Height > 1e-4)
                return b;
            return new System.Windows.Rect(0, 0, 1, 1);
        }

        /// <summary>
        /// Maps built-in LBP1 <c>cloth_earth.mol</c> (GUID 10173) default layer material GUIDs
        /// to their corresponding LBP2/LBP3 <c>PMaterialOverride</c> region IDs when <c>Primitive.Region == 0</c>.
        /// </summary>
        public static uint MapDefaultPlanetMaterialToRegion(uint matGuid) => matGuid switch
        {
            15758u => PlanetLevelParser.EarthLayer0OceanRegion, // cloth_earth_sea.gmat
            15760u => PlanetLevelParser.EarthLayer1Region,      // cloth_earth_land_1.gmat
            15764u => PlanetLevelParser.EarthLayer2Region,      // cloth_earth_land_2.gmat
            15766u => PlanetLevelParser.EarthLayer3Region,      // cloth_earth_land_3.gmat
            15768u => PlanetLevelParser.EarthLayer4Region,      // cloth_earth_land_4.gmat
            _ => 0u                                             // 15762 = cloth_earth_stitching.gmat (do not override)
        };

        private static async Task<DecodedStickerImage?> FetchDecodedTextureAsync(
            LbpResourceRef? texRef,
            LbpResourceRef? reuseRef,
            DecodedStickerImage? reuseTex,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, DecodedStickerImage?>? textureMemo,
            CancellationToken token)
        {
            if (!texRef.HasValue) return null;
            string key = texRef.Value.DisplayKey;
            if (reuseRef.HasValue && string.Equals(key, reuseRef.Value.DisplayKey, StringComparison.OrdinalIgnoreCase))
                return reuseTex;
            if (textureMemo != null && textureMemo.TryGetValue(key, out var cached))
                return cached;

            byte[]? texBytes = await AssetDownloader.FetchResourceBytesAsync(
                key, client, preferredGame, maxBytes: 8 * 1024 * 1024, token).ConfigureAwait(false);
            var decoded = texBytes != null ? PlanetTextureCompositor.DecodeStickerToBgra(texBytes) : null;
            if (textureMemo != null) textureMemo[key] = decoded;
            return decoded;
        }

        public static async Task<LoadedLbpMeshAsset?> LoadStaticMeshAssetAsync(
            string staticMeshRefHex,
            HttpClient client,
            int preferredGame,
            CancellationToken token,
            ConcurrentDictionary<string, DecodedStickerImage?>? textureMemo = null,
            ConcurrentDictionary<string, LbpMaterialData?>? materialMemo = null)
        {
            byte[]? meshBytes = await AssetDownloader.FetchResourceBytesAsync(
                staticMeshRefHex, client, preferredGame, maxBytes: 24 * 1024 * 1024, token).ConfigureAwait(false);
            if (meshBytes == null || token.IsCancellationRequested) return null;

            var meshData = LbpStaticMeshData.TryParse(meshBytes);
            if (meshData == null || meshData.Primitives.Count == 0) return null;

            var lightmapTex = await FetchDecodedTextureAsync(
                meshData.LightmapRef, null, null, client, preferredGame, textureMemo, token).ConfigureAwait(false);
            var risemapTex = await FetchDecodedTextureAsync(
                meshData.RisemapRef, null, null, client, preferredGame, textureMemo, token).ConfigureAwait(false);
            var fallmapTex = await FetchDecodedTextureAsync(
                meshData.FallmapRef, null, null, client, preferredGame, textureMemo, token).ConfigureAwait(false);

            var loadedPrimitives = new List<LoadedMeshPrimitive>(meshData.Primitives.Count);
            foreach (var prim in meshData.Primitives)
            {
                if (token.IsCancellationRequested) return null;

                var wpfGeom = meshData.BuildWpfMesh(prim, out var packedTangents, out var uv1Uvs);
                if (wpfGeom == null) continue;

                DecodedStickerImage? diffuseTex = null;
                DecodedStickerImage? specularTex = null;
                DecodedStickerImage? normalTex = null;
                DecodedStickerImage? normal2Tex = null;
                DecodedStickerImage? opacityTex = null;
                DecodedStickerImage? emissiveTex = null;
                DecodedStickerImage? reflectTex = null;
                DecodedStickerImage? toonRampTex = null;
                DecodedStickerImage? anisoTex = null;
                DecodedStickerImage? emissiveMaskTex = null;
                Dictionary<int, DecodedStickerImage>? diffuseGraphTextures = null;
                DecodedStickerImage? preBakedDiffuse = null;
                LbpMaterialData? matData = null;

                if (prim.MaterialRef.HasValue)
                {
                    string matKey = prim.MaterialRef.Value.DisplayKey;
                    if (materialMemo != null && materialMemo.TryGetValue(matKey, out var cachedMat))
                    {
                        matData = cachedMat;
                    }
                    else
                    {
                        byte[]? matBytes = await AssetDownloader.FetchResourceBytesAsync(
                            matKey, client, preferredGame, maxBytes: 4 * 1024 * 1024, token).ConfigureAwait(false);
                        matData = matBytes != null ? LbpMaterialData.TryParse(matBytes) : null;
                        if (matData != null && prim.MaterialRef.Value.IsGuid)
                            matData = ApplyKnownLbp1GlassFixup(matData, prim.MaterialRef.Value.Guid);
                        if (materialMemo != null) materialMemo[matKey] = matData;
                    }

                    var texRef = matData?.PrimaryTextureRef;
                    diffuseTex = await FetchDecodedTextureAsync(texRef, null, null, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    specularTex = await FetchDecodedTextureAsync(matData?.SpecularTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    normalTex = await FetchDecodedTextureAsync(matData?.NormalTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    normal2Tex = await FetchDecodedTextureAsync(matData?.Normal2TextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    opacityTex = await FetchDecodedTextureAsync(matData?.OpacityTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    emissiveTex = await FetchDecodedTextureAsync(matData?.EmissiveTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    reflectTex = await FetchDecodedTextureAsync(matData?.ReflectTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    toonRampTex = await FetchDecodedTextureAsync(matData?.ToonRampTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    anisoTex = await FetchDecodedTextureAsync(matData?.AnisoTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    emissiveMaskTex = await FetchDecodedTextureAsync(matData?.EmissiveMaskTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    if (matData?.HasComplexDiffuseGraph == true && matData.DiffuseTextureSlots.Length > 0)
                    {
                        diffuseGraphTextures = new Dictionary<int, DecodedStickerImage>();
                        foreach (int slot in matData.DiffuseTextureSlots)
                        {
                            var slotTex = await FetchDecodedTextureAsync(matData.Textures[slot], texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                            if (slotTex.HasValue)
                                diffuseGraphTextures[slot] = slotTex.Value;
                        }
                        if (!matData.HasUvAnimation && !matData.UsesThingColor && diffuseGraphTextures.Count > 0)
                        {
                            preBakedDiffuse = matData.TryBakeDiffuse(diffuseGraphTextures, editorColorArgb: -1, maxBakeDim: 512);
                        }
                    }
                }

                loadedPrimitives.Add(new LoadedMeshPrimitive(
                    wpfGeom, null, diffuseTex, 0, 1.0f, 1.0f, matData,
                    specularTex, normalTex, opacityTex, emissiveTex,
                    diffuseGraphTextures, preBakedDiffuse, reflectTex,
                    null, packedTangents, toonRampTex, anisoTex, emissiveMaskTex,
                    null, normal2Tex, DecalUvs: uv1Uvs, Uv1Uvs: uv1Uvs));
            }

            if (loadedPrimitives.Count == 0) return null;
            return new LoadedLbpMeshAsset(loadedPrimitives, meshData.BoundsCenter, meshData.BoundsRadius, [], LightmapTexture: lightmapTex, RisemapTexture: risemapTex, FallmapTexture: fallmapTex);
        }

        public static async Task<LoadedLbpMeshAsset?> LoadMeshAssetAsync(
            string meshRefHex,
            HttpClient client,
            int preferredGame,
            CancellationToken token,
            ConcurrentDictionary<string, DecodedStickerImage?>? textureMemo = null,
            ConcurrentDictionary<string, LbpMaterialData?>? materialMemo = null,
            IReadOnlyDictionary<uint, PlanetRegionOverride>? regionOverrides = null,
            bool applySkinning = false,
            IReadOnlyList<Matrix3D>? boneLocalPoses = null,
            bool preBakeDiffuse = true,
            int? meshPreferredGame = null,
            bool includeRawMeshForAnimation = false)
        {
            byte[]? meshBytes = await AssetDownloader.FetchResourceBytesAsync(
                meshRefHex, client, meshPreferredGame ?? preferredGame, maxBytes: 12 * 1024 * 1024, token).ConfigureAwait(false);
            if (meshBytes == null || token.IsCancellationRequested) return null;

            var rawMeshData = LbpMeshData.TryParse(meshBytes);
            if (rawMeshData == null || rawMeshData.Primitives.Count == 0) return null;

            var meshData = rawMeshData;
            if (applySkinning && rawMeshData.Bones.Length > 0)
            {
                meshData = rawMeshData.ApplySkinning(boneLocalPoses);
            }

            bool keepRawForAnim = includeRawMeshForAnimation &&
                rawMeshData.Bones.Length > 0 &&
                rawMeshData.SkinStream.Length == rawMeshData.NumVerts * 16;

            var loadedPrimitives = new List<LoadedMeshPrimitive>(meshData.Primitives.Count);

            foreach (var prim in meshData.Primitives)
            {
                if (token.IsCancellationRequested) return null;

                bool needSourceIndices = keepRawForAnim || meshData.SoftbodyData?.HasActiveSimulation == true;
                var wpfGeom = meshData.BuildWpfMeshWithTangents(
                    prim,
                    out var packedTangents,
                    out var sourceVertexIndices,
                    out var decalUvs,
                    out var uv1Uvs,
                    uvChannel: 0,
                    includeSourceIndices: needSourceIndices);
                if (wpfGeom == null) continue;

                DecodedStickerImage? diffuseTex = null;
                DecodedStickerImage? specularTex = null;
                DecodedStickerImage? normalTex = null;
                DecodedStickerImage? normal2Tex = null;
                DecodedStickerImage? opacityTex = null;
                DecodedStickerImage? emissiveTex = null;
                DecodedStickerImage? reflectTex = null;
                DecodedStickerImage? toonRampTex = null;
                DecodedStickerImage? anisoTex = null;
                DecodedStickerImage? emissiveMaskTex = null;
                Dictionary<int, DecodedStickerImage>? diffuseGraphTextures = null;
                DecodedStickerImage? preBakedDiffuse = null;
                LbpMaterialData? matData = null;
                LbpResourceRef? effectiveMatRef = prim.MaterialRef;
                float uvScaleX = 1.0f;
                float uvScaleY = 1.0f;

                uint regionKey = unchecked((uint)prim.Region);
                if (regionKey == 0 && prim.MaterialRef is { IsGuid: true } defaultMat)
                {
                    regionKey = MapDefaultPlanetMaterialToRegion(defaultMat.Guid);
                }

                if (regionOverrides != null && regionKey != 0 && regionOverrides.TryGetValue(regionKey, out var ov))
                {
                    // An explicit null material & plan override hides the region (e.g. continent stitching
                    // regions 0xD9E6B274..0xD9E6B280 on non-fabric/glossy planet layers).
                    if (!ov.MaterialRef.HasValue && !ov.MaterialPlanRef.HasValue)
                        continue;

                    if (ov.MaterialRef.HasValue)
                        effectiveMatRef = ov.MaterialRef;
                    if (float.IsFinite(ov.UvScaleX) && Math.Abs(ov.UvScaleX) > 0.01f)
                        uvScaleX = ov.UvScaleX;
                    if (float.IsFinite(ov.UvScaleY) && Math.Abs(ov.UvScaleY) > 0.01f)
                        uvScaleY = ov.UvScaleY;
                }

                if (effectiveMatRef.HasValue)
                {
                    string matKey = effectiveMatRef.Value.DisplayKey;
                    if (materialMemo != null && materialMemo.TryGetValue(matKey, out var cachedMat))
                    {
                        matData = cachedMat;
                    }
                    else
                    {
                        byte[]? matBytes = await AssetDownloader.FetchResourceBytesAsync(
                            matKey, client, preferredGame, maxBytes: 4 * 1024 * 1024, token).ConfigureAwait(false);
                        matData = matBytes != null ? LbpMaterialData.TryParse(matBytes) : null;
                        if (matData != null && effectiveMatRef.Value.IsGuid)
                            matData = ApplyKnownLbp1GlassFixup(matData, effectiveMatRef.Value.Guid);
                        if (materialMemo != null) materialMemo[matKey] = matData;
                    }

                    var texRef = matData?.PrimaryTextureRef;
                    diffuseTex = await FetchDecodedTextureAsync(texRef, null, null, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    specularTex = await FetchDecodedTextureAsync(matData?.SpecularTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    normalTex = await FetchDecodedTextureAsync(matData?.NormalTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    normal2Tex = await FetchDecodedTextureAsync(matData?.Normal2TextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    opacityTex = await FetchDecodedTextureAsync(matData?.OpacityTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    emissiveTex = await FetchDecodedTextureAsync(matData?.EmissiveTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    reflectTex = await FetchDecodedTextureAsync(matData?.ReflectTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    toonRampTex = await FetchDecodedTextureAsync(matData?.ToonRampTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    anisoTex = await FetchDecodedTextureAsync(matData?.AnisoTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    emissiveMaskTex = await FetchDecodedTextureAsync(matData?.EmissiveMaskTextureRef, texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                    if (matData?.HasComplexDiffuseGraph == true && matData.DiffuseTextureSlots.Length > 0)
                    {
                        diffuseGraphTextures = new Dictionary<int, DecodedStickerImage>();
                        foreach (int slot in matData.DiffuseTextureSlots)
                        {
                            var slotTex = await FetchDecodedTextureAsync(matData.Textures[slot], texRef, diffuseTex, client, preferredGame, textureMemo, token).ConfigureAwait(false);
                            if (slotTex.HasValue)
                                diffuseGraphTextures[slot] = slotTex.Value;
                        }
                        if (preBakeDiffuse && !matData.HasUvAnimation && !matData.HasDualUvDiffuseMultiply && !matData.UsesThingColor && diffuseGraphTextures.Count > 0)
                        {
                            preBakedDiffuse = matData.TryBakeDiffuse(diffuseGraphTextures, editorColorArgb: -1, maxBakeDim: 512);
                        }
                    }
                }

                loadedPrimitives.Add(new LoadedMeshPrimitive(wpfGeom, null, diffuseTex, prim.Region, uvScaleX, uvScaleY, matData, specularTex, normalTex, opacityTex, emissiveTex, diffuseGraphTextures, preBakedDiffuse, reflectTex, null, packedTangents, toonRampTex, anisoTex, emissiveMaskTex, sourceVertexIndices, normal2Tex, DecalUvs: decalUvs, Uv1Uvs: uv1Uvs));
            }

            if (loadedPrimitives.Count == 0) return null;
            return new LoadedLbpMeshAsset(loadedPrimitives, meshData.BoundsCenter, meshData.BoundsRadius, meshData.Bones, boneLocalPoses, meshData.DecalUvBounds, SoftbodyData: meshData.SoftbodyData, RawMeshData: keepRawForAnim ? rawMeshData : null);
        }

        /// <summary>
        /// Builds a WPF Model3DGroup in the mesh's native LBP local space (preserving pivot &amp; scale),
        /// used for decorations positioned directly via their exact 4x4 Offset matrix.
        /// </summary>
        public static Model3DGroup BuildModelGroupUnscaled(
            LoadedLbpMeshAsset asset,
            Color fallbackColor,
            List<AnimatedMaterialBinding>? animatedBindings = null)
        {
            var group = new Model3DGroup();
            foreach (var prim in asset.Primitives)
            {
                var md = prim.MaterialData;
                bool isAnimated = animatedBindings != null && md?.HasAnimation == true;
                bool isGlossy = md?.IsSpecular == true;
                bool isReflective = md?.IsReflectiveOrGlassy == true;
                Brush brush = CreatePrimitiveBrush(prim, fallbackColor, freeze: !isAnimated);

                Material mat;
                if (isAnimated || isGlossy || isReflective)
                {
                    var mg = new MaterialGroup();
                    var diffuse = new DiffuseMaterial(brush);
                    if (!isAnimated) diffuse.Freeze();
                    mg.Children.Add(diffuse);

                    if (isGlossy && md != null)
                    {
                        double intensity = md.ComputeSpecularIntensity();
                        double specPower = md.ComputeSpecularPower();
                        Brush specBrush = CreateSpecularBrush(prim, intensity, isReflective);
                        var specMat = new SpecularMaterial(specBrush, specPower);
                        specMat.Freeze();
                        mg.Children.Add(specMat);
                    }

                    SolidColorBrush? emissiveBrush = null;
                    if (isAnimated && md?.HasColorAnimation == true)
                    {
                        emissiveBrush = new SolidColorBrush(Colors.Black);
                        mg.Children.Add(new EmissiveMaterial(emissiveBrush));
                    }
                    else if (isReflective && md != null)
                    {
                        // Subtle icy/crystalline sheen so facets stay bright instead of matte grey in WPF D3D9.
                        double sheen = md.ComputeReflectiveSheen();
                        var sheenColor = Color.FromRgb(
                            (byte)Math.Clamp((int)Math.Round(sheen * 215.0), 0, 255),
                            (byte)Math.Clamp((int)Math.Round(sheen * 235.0), 0, 255),
                            (byte)Math.Clamp((int)Math.Round(sheen * 255.0), 0, 255));
                        var emBrush = new SolidColorBrush(sheenColor);
                        emBrush.Freeze();
                        mg.Children.Add(new EmissiveMaterial(emBrush));
                    }

                    if (isAnimated && md != null)
                    {
                        animatedBindings!.Add(new AnimatedMaterialBinding(
                            brush as ImageBrush,
                            emissiveBrush,
                            md,
                            prim.UvScaleX,
                            prim.UvScaleY));
                    }
                    else
                    {
                        mg.Freeze();
                    }
                    mat = mg;
                }
                else
                {
                    var dm = new DiffuseMaterial(brush);
                    dm.Freeze();
                    mat = dm;
                }

                var model = new GeometryModel3D(prim.Geometry, mat) { BackMaterial = mat };
                group.Children.Add(model);
            }
            return group;
        }

        private static Brush CreateSpecularBrush(LoadedMeshPrimitive prim, double intensity, bool icyTint)
        {
            if (prim.SpecularTexture.HasValue && prim.SpecularTexture.Value.Width > 0 && prim.SpecularTexture.Value.Height > 0)
            {
                var tex = prim.SpecularTexture.Value;
                var bmp = BitmapSource.Create(tex.Width, tex.Height, 96, 96, PixelFormats.Bgra32, null, tex.BgraPixels, tex.Width * 4);
                bmp.Freeze();
                var ib = new ImageBrush(bmp)
                {
                    TileMode = TileMode.Tile,
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new System.Windows.Rect(0, 0, 1.0 / Math.Max(0.05, Math.Abs(prim.UvScaleX)), 1.0 / Math.Max(0.05, Math.Abs(prim.UvScaleY))),
                    Opacity = Math.Clamp(intensity, 0.25, 1.0)
                };
                ib.Freeze();
                return ib;
            }

            byte r = (byte)Math.Clamp((int)Math.Round(intensity * (icyTint ? 225.0 : 255.0)), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(intensity * (icyTint ? 242.0 : 250.0)), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round(intensity * 255.0), 0, 255);
            var sb = new SolidColorBrush(Color.FromRgb(r, g, b));
            sb.Freeze();
            return sb;
        }

        /// <summary>
        /// Builds a transparent decal overlay mesh using the mesh's last UV channel (matching cwlib-gl),
        /// slightly lifted along vertex normals so stickers sit flush on earth2 without Z-fighting.
        /// </summary>
        public static Model3DGroup BuildStickerOverlayGroup(
            LoadedLbpMeshAsset earthAsset,
            BitmapSource stickerAtlas,
            double targetRadius,
            double normalLiftWorldUnits = 2.5)
        {
            var group = new Model3DGroup();
            double scale = targetRadius / Math.Max(1e-5, earthAsset.BoundsRadius);

            var uvBounds = GetEffectiveDecalUvBounds(earthAsset);
            bool isMultiTileAtlas = uvBounds.Left < -0.01 || uvBounds.Top < -0.01 || uvBounds.Right > 1.01 || uvBounds.Bottom > 1.01;
            double invW = 1.0 / uvBounds.Width;
            double invH = 1.0 / uvBounds.Height;

            var ib = new ImageBrush(stickerAtlas)
            {
                TileMode = isMultiTileAtlas ? TileMode.None : TileMode.Tile,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new System.Windows.Rect(0, 0, 1, 1)
            };
            ib.Freeze();
            var mat = new DiffuseMaterial(ib);
            mat.Freeze();

            foreach (var prim in earthAsset.Primitives)
            {
                var src = prim.Geometry;
                IList<System.Windows.Point> uvCoords = prim.DecalUvs != null && prim.DecalUvs.Length == src.Positions.Count
                    ? prim.DecalUvs
                    : (prim.DecalGeometry != null && prim.DecalGeometry.TextureCoordinates.Count == src.Positions.Count
                        ? prim.DecalGeometry.TextureCoordinates
                        : src.TextureCoordinates);
                var lifted = new MeshGeometry3D();
                for (int i = 0; i < src.Positions.Count; i++)
                {
                    var p = src.Positions[i];
                    var n = i < src.Normals.Count ? src.Normals[i] : new Vector3D(0, 0, 1);
                    if (n.LengthSquared > 1e-10) n.Normalize();
                    lifted.Positions.Add(p + n * normalLiftWorldUnits);
                    lifted.Normals.Add(n);
                    if (i < uvCoords.Count)
                    {
                        var tc = uvCoords[i];
                        lifted.TextureCoordinates.Add(isMultiTileAtlas
                            ? new System.Windows.Point((tc.X - uvBounds.Left) * invW, (tc.Y - uvBounds.Top) * invH)
                            : tc);
                    }
                }
                lifted.TriangleIndices = src.TriangleIndices.Clone();
                lifted.Freeze();
                group.Children.Add(new GeometryModel3D(lifted, mat) { BackMaterial = null });
            }

            var xform = new Transform3DGroup();
            xform.Children.Add(new TranslateTransform3D(-earthAsset.BoundsCenter.X, -earthAsset.BoundsCenter.Y, -earthAsset.BoundsCenter.Z));
            xform.Children.Add(new ScaleTransform3D(scale, scale, scale));
            xform.Freeze();
            group.Transform = xform;
            return group;
        }

        /// <summary>
        /// Intersects a ray from the origin along <paramref name="unitDir"/> with the transformed mesh
        /// (centered at BoundsCenter and scaled to <paramref name="targetRadius"/>) to find the exact
        /// surface radius at that direction. Returns <paramref name="targetRadius"/> when no triangle is hit.
        /// </summary>
        public static double SampleSurfaceRadius(LoadedLbpMeshAsset asset, Vector3D unitDir, double targetRadius)
        {
            var dir = unitDir;
            if (dir.LengthSquared < 1e-12) return targetRadius;
            dir.Normalize();

            double scale = targetRadius / Math.Max(1e-5, asset.BoundsRadius);
            var cx = asset.BoundsCenter.X;
            var cy = asset.BoundsCenter.Y;
            var cz = asset.BoundsCenter.Z;

            double bestT = -1.0;
            const double eps = 1e-7;

            foreach (var prim in asset.Primitives)
            {
                var positions = prim.Geometry.Positions;
                var indices = prim.Geometry.TriangleIndices;
                for (int i = 0; i + 2 < indices.Count; i += 3)
                {
                    var p0 = positions[indices[i]];
                    var p1 = positions[indices[i + 1]];
                    var p2 = positions[indices[i + 2]];

                    // Transform triangle into centered/scaled world space (ray origin is 0,0,0).
                    var v0 = new Vector3D((p0.X - cx) * scale, (p0.Y - cy) * scale, (p0.Z - cz) * scale);
                    var v1 = new Vector3D((p1.X - cx) * scale, (p1.Y - cy) * scale, (p1.Z - cz) * scale);
                    var v2 = new Vector3D((p2.X - cx) * scale, (p2.Y - cy) * scale, (p2.Z - cz) * scale);

                    var e1 = v1 - v0;
                    var e2 = v2 - v0;
                    var h = Vector3D.CrossProduct(dir, e2);
                    double a = Vector3D.DotProduct(e1, h);
                    if (Math.Abs(a) < eps) continue;

                    double f = 1.0 / a;
                    var s = -v0; // origin - v0
                    double u = f * Vector3D.DotProduct(s, h);
                    if (u < -1e-4 || u > 1.0 + 1e-4) continue;

                    var q = Vector3D.CrossProduct(s, e1);
                    double v = f * Vector3D.DotProduct(dir, q);
                    if (v < -1e-4 || u + v > 1.0 + 1e-4) continue;

                    double t = f * Vector3D.DotProduct(e2, q);
                    if (t > bestT && t > 1e-4)
                        bestT = t;
                }
            }

            return bestT > 0 ? bestT : targetRadius;
        }

        private static Brush CreatePrimitiveBrush(LoadedMeshPrimitive prim, Color fallbackColor, bool freeze = true)
        {
            if (prim.DiffuseTexture.HasValue && prim.DiffuseTexture.Value.Width > 0 && prim.DiffuseTexture.Value.Height > 0)
            {
                var tex = prim.DiffuseTexture.Value;
                var bmp = BitmapSource.Create(tex.Width, tex.Height, 96, 96, PixelFormats.Bgra32, null, tex.BgraPixels, tex.Width * 4);
                bmp.Freeze();
                var ib = new ImageBrush(bmp)
                {
                    TileMode = TileMode.Tile,
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new System.Windows.Rect(0, 0, 1.0 / Math.Max(0.05, Math.Abs(prim.UvScaleX)), 1.0 / Math.Max(0.05, Math.Abs(prim.UvScaleY)))
                };
                if (freeze) ib.Freeze();
                return ib;
            }

            var sb = new SolidColorBrush(fallbackColor);
            if (freeze) sb.Freeze();
            return sb;
        }

        /// <summary>
        /// Builds a WPF Model3DGroup centered on its bounds (or preserving its native local pivot when
        /// <paramref name="preservePivot"/> is true) and scaled to targetRadius.
        /// </summary>
        public static Model3DGroup BuildModelGroup(
            LoadedLbpMeshAsset asset,
            double targetRadius,
            Color fallbackColor,
            bool preservePivot = false,
            List<AnimatedMaterialBinding>? animatedBindings = null)
        {
            var group = BuildModelGroupUnscaled(asset, fallbackColor, animatedBindings);
            double scale = targetRadius / Math.Max(1e-5, asset.BoundsRadius);

            var xform = new Transform3DGroup();
            if (!preservePivot)
                xform.Children.Add(new TranslateTransform3D(-asset.BoundsCenter.X, -asset.BoundsCenter.Y, -asset.BoundsCenter.Z));
            xform.Children.Add(new ScaleTransform3D(scale, scale, scale));
            xform.Freeze();
            group.Transform = xform;
            return group;
        }

        /// <summary>
        /// Resolves the local pose matrix (relative to the planet's root locator bone) for the specified
        /// bone index, preferring live <c>PRenderMesh.boneThings</c> poses from the planet LVL and
        /// falling back to the mesh's rest-pose bone transform relative to the root bone.
        /// </summary>
        public static Matrix3D GetBoneLocalPose(LoadedLbpMeshAsset earthAsset, int boneIndex)
        {
            if (earthAsset.BoneLocalPoses != null && (uint)boneIndex < (uint)earthAsset.BoneLocalPoses.Count)
            {
                return earthAsset.BoneLocalPoses[boneIndex];
            }

            if (earthAsset.Bones != null && (uint)boneIndex < (uint)earthAsset.Bones.Length)
            {
                var root = GetRootBone(earthAsset);
                if (root != null)
                {
                    return Matrix3D.Multiply(earthAsset.Bones[boneIndex].SkinPoseMatrix, root.InvSkinPoseMatrix);
                }
            }

            return Matrix3D.Identity;
        }

        /// <summary>
        /// Applies the hardcoded LBP1 glass material alphaLayer/alphaMode fixup from cwlib-gl SceneExporter.
        /// </summary>
        internal static LbpMaterialData ApplyKnownLbp1GlassFixup(LbpMaterialData mat, uint guid)
        {
            if (guid is 0x5407u or 0x2a32u or 0x436fu or 0x665fu or 0x2a35u or 0x10775u or 0x10c2cu)
            {
                if (mat.AlphaLayer != 0xC0 || mat.AlphaMode != 4)
                {
                    return new LbpMaterialData
                    {
                        Flags = mat.Flags,
                        AlphaTestLevel = mat.AlphaTestLevel,
                        AlphaLayer = 0xC0,
                        AlphaMode = 4,
                        BumpLevel = mat.BumpLevel,
                        CosinePower = mat.CosinePower,
                        ReflectionBlur = mat.ReflectionBlur,
                        RefractiveIndex = mat.RefractiveIndex,
                        FresnelFalloffPower = mat.FresnelFalloffPower,
                        FresnelMultiplier = mat.FresnelMultiplier,
                        FresnelOffset = mat.FresnelOffset,
                        FresnelShift = mat.FresnelShift,
                        HasOpacityPort = mat.HasOpacityPort,
                        HasSpecularPort = mat.HasSpecularPort,
                        HasBumpPort = mat.HasBumpPort,
                        HasSelfIlluminationPort = mat.HasSelfIlluminationPort,
                        HasRimLightPort = mat.HasRimLightPort,
                        HasReflectPort = mat.HasReflectPort,
                        DiffuseTextureSlot = mat.DiffuseTextureSlot,
                        HasDualUvDiffuseMultiply = mat.HasDualUvDiffuseMultiply,
                        Diffuse2TextureSlot = mat.Diffuse2TextureSlot,
                        Diffuse2UvChannel = mat.Diffuse2UvChannel,
                        OpacityTextureSlot = mat.OpacityTextureSlot,
                        SpecularTextureSlot = mat.SpecularTextureSlot,
                        NormalTextureSlot = mat.NormalTextureSlot,
                        SelfIlluminationTextureSlot = mat.SelfIlluminationTextureSlot,
                        ReflectTextureSlot = mat.ReflectTextureSlot,
                        OpacityChannel = mat.OpacityChannel,
                        OpacityConstant = mat.OpacityConstant,
                        SpecularColorTint = mat.SpecularColorTint,
                        ReflectMixWeight = mat.ReflectMixWeight,
                        ReflectColorTint = mat.ReflectColorTint,
                        ReflectUsesThingColor = mat.ReflectUsesThingColor,
                        DiffuseColorTint = mat.DiffuseColorTint,
                        UsesThingColor = mat.UsesThingColor,
                        EmissiveColorTint = mat.EmissiveColorTint,
                        EmissiveUsesThingColor = mat.EmissiveUsesThingColor,
                        EmissiveFresnelColor = mat.EmissiveFresnelColor,
                        EmissiveFresnelPower = mat.EmissiveFresnelPower,
                        GraphNodes = mat.GraphNodes,
                        GraphWires = mat.GraphWires,
                        DiffuseOutputBox = mat.DiffuseOutputBox,
                        HasComplexDiffuseGraph = mat.HasComplexDiffuseGraph,
                        DiffuseTextureSlots = mat.DiffuseTextureSlots,
                        Textures = mat.Textures,
                        WrapS = mat.WrapS,
                        WrapT = mat.WrapT,
                        TextureBoxes = mat.TextureBoxes,
                        ColorAnimations = mat.ColorAnimations,
                        IsDiffuseColorAnimated = mat.IsDiffuseColorAnimated,
                        IsEmissiveColorAnimated = mat.IsEmissiveColorAnimated,
                        ParameterAnimations = mat.ParameterAnimations
                    };
                }
            }
            return mat;
        }

        /// <summary>
        /// Builds the placement matrix for a decoration mesh in earth2's root-locator coordinate space.
        /// Uses <paramref name="offset"/> directly on the decoration's bind-pose vertices (without the
        /// decoration's own <c>SkinPoseMatrix</c>/<c>InvSkinPoseMatrix</c>) and transforms from
        /// <c>boneThings[parentBone]</c> local space into earth2's root space via <paramref name="parentBoneLocalPose"/>.
        /// </summary>
        public static Matrix3D BuildDecorationMatrix(
            LoadedLbpMeshAsset asset,
            Matrix3D offset,
            Matrix3D? parentBoneLocalPose = null)
        {
            _ = asset;
            if (parentBoneLocalPose is Matrix3D bonePose && !bonePose.IsIdentity)
            {
                return Matrix3D.Multiply(offset, bonePose);
            }

            return offset;
        }

        public static LbpMeshBone? GetRootBone(LoadedLbpMeshAsset asset)
        {
            if (asset.Bones == null || asset.Bones.Length == 0)
                return null;
            for (int i = 0; i < asset.Bones.Length; i++)
            {
                if (asset.Bones[i].Parent == -1)
                    return asset.Bones[i];
            }
            return asset.Bones[0];
        }

        /// <summary>
        /// Builds an orthonormal world transform placing a local +Z-facing centered mesh onto a globe surface,
        /// or (when <paramref name="localNegYOutward"/> is true) matching LBP decoration orientation where local -Y points outward.
        /// </summary>
        public static MatrixTransform3D BuildSurfacePlacementTransform(
            Point3D surfacePoint,
            Vector3D unitNormal,
            Vector3D right,
            Vector3D up,
            double spinAngleRad = 0.0,
            double uniformScale = 1.0,
            bool reversed = false,
            bool localNegYOutward = false)
        {
            double c = Math.Cos(spinAngleRad);
            double s = Math.Sin(spinAngleRad);
            var r = right * c + up * s;
            var u = -right * s + up * c;
            if (reversed) r = -r;

            double sx = uniformScale;
            Matrix3D m;
            if (localNegYOutward)
            {
                // LBP decorations align local -Y outward along unitNormal (rowY = -unitNormal).
                var yAxis = -unitNormal;
                var zAxis = Vector3D.CrossProduct(r, yAxis);
                if (zAxis.LengthSquared > 1e-12) zAxis.Normalize();
                m = new Matrix3D(
                    r.X * sx, r.Y * sx, r.Z * sx, 0,
                    yAxis.X * sx, yAxis.Y * sx, yAxis.Z * sx, 0,
                    zAxis.X * sx, zAxis.Y * sx, zAxis.Z * sx, 0,
                    surfacePoint.X, surfacePoint.Y, surfacePoint.Z, 1);
            }
            else
            {
                m = new Matrix3D(
                    r.X * sx, r.Y * sx, r.Z * sx, 0,
                    u.X * sx, u.Y * sx, u.Z * sx, 0,
                    unitNormal.X * sx, unitNormal.Y * sx, unitNormal.Z * sx, 0,
                    surfacePoint.X, surfacePoint.Y, surfacePoint.Z, 1);
            }
            var t = new MatrixTransform3D(m);
            t.Freeze();
            return t;
        }
    }
}
