using LbpArchiveToolkit.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.CompilerServices;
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

        private static readonly ConcurrentDictionary<string, byte> _loggedSoftPhysRefs = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> _loggedSoftbodyMeshes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, LbpSoftPhysSettings?> _softPhysCache = new(StringComparer.OrdinalIgnoreCase);

        public sealed record AnimatedMaterialBinding(
            ImageBrush? DiffuseBrush,
            SolidColorBrush? EmissiveBrush,
            LbpMaterialData Material,
            float BaseUvScaleX,
            float BaseUvScaleY);

        public sealed record LoadedMeshPrimitive(
            MeshGeometry3D? WpfGeometry,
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
            System.Windows.Point[]? Uv1Uvs = null,
            LbpRawPrimitiveGeometry? RawGeometry = null)
        {
            private MeshGeometry3D? _lazyWpfGeometry;

            public MeshGeometry3D Geometry =>
                WpfGeometry ?? (_lazyWpfGeometry ??= RawGeometry?.ToWpfMesh() ?? new MeshGeometry3D());
        }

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

        private static readonly ConditionalWeakTable<
            ConcurrentDictionary<string, DecodedStickerImage?>,
            ConcurrentDictionary<string, Lazy<Task<DecodedStickerImage?>>>> s_inFlightTextures = new();

        private static readonly ConditionalWeakTable<
            ConcurrentDictionary<string, LbpMaterialData?>,
            ConcurrentDictionary<string, Lazy<Task<LbpMaterialData?>>>> s_inFlightMaterials = new();

        internal static Task<LbpMaterialData?> FetchMaterialDataAsync(
            LbpResourceRef matRef,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, LbpMaterialData?>? materialMemo,
            CancellationToken token)
        {
            string matKey = matRef.DisplayKey;
            if (materialMemo == null)
                return FetchMaterialDataCoreAsync(matRef, client, preferredGame, token);

            if (materialMemo.TryGetValue(matKey, out var cachedMat))
                return Task.FromResult(cachedMat);

            return FetchMaterialDataMemoizedAsync(matRef, matKey, client, preferredGame, materialMemo, token);
        }

        private static async Task<LbpMaterialData?> FetchMaterialDataCoreAsync(
            LbpResourceRef matRef,
            HttpClient client,
            int preferredGame,
            CancellationToken token)
        {
            byte[]? matBytes = await AssetDownloader.FetchResourceBytesAsync(
                matRef.DisplayKey, client, preferredGame, maxBytes: 4 * 1024 * 1024, token).ConfigureAwait(false);
            var matData = matBytes != null ? LbpMaterialData.TryParse(matBytes) : null;
            if (matData != null && matRef.IsGuid)
                matData = ApplyKnownLbp1GlassFixup(matData, matRef.Guid);
            return matData;
        }

        private static async Task<LbpMaterialData?> FetchMaterialDataMemoizedAsync(
            LbpResourceRef matRef,
            string matKey,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, LbpMaterialData?> materialMemo,
            CancellationToken token)
        {
            var inFlight = s_inFlightMaterials.GetOrCreateValue(materialMemo);
            Lazy<Task<LbpMaterialData?>>? created = null;
            var lazy = inFlight.GetOrAdd(matKey, _ =>
            {
                created = new Lazy<Task<LbpMaterialData?>>(async () =>
                {
                    try
                    {
                        var mat = await FetchMaterialDataCoreAsync(matRef, client, preferredGame, token).ConfigureAwait(false);
                        materialMemo[matKey] = mat;
                        return mat;
                    }
                    finally
                    {
                        if (created != null)
                            inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<LbpMaterialData?>>>(matKey, created));
                    }
                }, LazyThreadSafetyMode.ExecutionAndPublication);
                return created;
            });

            try
            {
                return await lazy.Value.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                var mat = await FetchMaterialDataCoreAsync(matRef, client, preferredGame, token).ConfigureAwait(false);
                materialMemo[matKey] = mat;
                return mat;
            }
        }

        internal static Task<DecodedStickerImage?> FetchDecodedTextureAsync(
            LbpResourceRef? texRef,
            LbpResourceRef? reuseRef,
            DecodedStickerImage? reuseTex,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, DecodedStickerImage?>? textureMemo,
            CancellationToken token)
        {
            if (!texRef.HasValue) return Task.FromResult<DecodedStickerImage?>(null);
            string key = texRef.Value.DisplayKey;
            if (reuseRef.HasValue && string.Equals(key, reuseRef.Value.DisplayKey, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(reuseTex);
            if (textureMemo == null)
                return FetchDecodedTextureCoreAsync(key, client, preferredGame, token);
            if (textureMemo.TryGetValue(key, out var cached))
                return Task.FromResult(cached);

            return FetchDecodedTextureMemoizedAsync(key, client, preferredGame, textureMemo, token);
        }

        private static async Task<DecodedStickerImage?> FetchDecodedTextureCoreAsync(
            string key,
            HttpClient client,
            int preferredGame,
            CancellationToken token)
        {
            byte[]? texBytes = await AssetDownloader.FetchResourceBytesAsync(
                key, client, preferredGame, maxBytes: 8 * 1024 * 1024, token).ConfigureAwait(false);
            return texBytes != null ? PlanetTextureCompositor.DecodeTextureForGpu(texBytes) : null;
        }

        private static async Task<DecodedStickerImage?> FetchDecodedTextureMemoizedAsync(
            string key,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, DecodedStickerImage?> textureMemo,
            CancellationToken token)
        {
            var inFlight = s_inFlightTextures.GetOrCreateValue(textureMemo);
            Lazy<Task<DecodedStickerImage?>>? created = null;
            var lazy = inFlight.GetOrAdd(key, _ =>
            {
                created = new Lazy<Task<DecodedStickerImage?>>(async () =>
                {
                    try
                    {
                        var decoded = await FetchDecodedTextureCoreAsync(key, client, preferredGame, token).ConfigureAwait(false);
                        textureMemo[key] = decoded;
                        return decoded;
                    }
                    finally
                    {
                        if (created != null)
                            inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<DecodedStickerImage?>>>(key, created));
                    }
                }, LazyThreadSafetyMode.ExecutionAndPublication);
                return created;
            });

            try
            {
                return await lazy.Value.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                var decoded = await FetchDecodedTextureCoreAsync(key, client, preferredGame, token).ConfigureAwait(false);
                textureMemo[key] = decoded;
                return decoded;
            }
        }

        internal static Dictionary<int, DecodedStickerImage> EnsureBgraMap(IReadOnlyDictionary<int, DecodedStickerImage> src)
        {
            var result = new Dictionary<int, DecodedStickerImage>(src.Count);
            foreach (var kvp in src)
            {
                var bgra = PlanetTextureCompositor.EnsureBgra(kvp.Value);
                if (bgra.HasValue)
                    result[kvp.Key] = bgra.Value;
            }
            return result;
        }

        private sealed record FetchedMaterialTextures(
            DecodedStickerImage? Diffuse,
            DecodedStickerImage? Specular,
            DecodedStickerImage? Normal,
            DecodedStickerImage? Normal2,
            DecodedStickerImage? Opacity,
            DecodedStickerImage? Emissive,
            DecodedStickerImage? Reflect,
            DecodedStickerImage? ToonRamp,
            DecodedStickerImage? Aniso,
            DecodedStickerImage? EmissiveMask,
            Dictionary<int, DecodedStickerImage>? DiffuseGraphTextures,
            DecodedStickerImage? PreBakedDiffuse);

        private static async Task<FetchedMaterialTextures> FetchMaterialTexturesAsync(
            LbpMaterialData matData,
            HttpClient client,
            int preferredGame,
            ConcurrentDictionary<string, DecodedStickerImage?>? textureMemo,
            bool preBakeDiffuse,
            bool skipBakeIfUsesThingColor,
            CancellationToken token)
        {
            var texRef = matData.PrimaryTextureRef;
            var diffuseTask = FetchDecodedTextureAsync(texRef, null, null, client, preferredGame, textureMemo, token);
            var specularTask = FetchDecodedTextureAsync(matData.SpecularTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var normalTask = FetchDecodedTextureAsync(matData.NormalTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var normal2Task = FetchDecodedTextureAsync(matData.Normal2TextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var opacityTask = FetchDecodedTextureAsync(matData.OpacityTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var emissiveTask = FetchDecodedTextureAsync(matData.EmissiveTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var reflectTask = FetchDecodedTextureAsync(matData.ReflectTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var toonRampTask = FetchDecodedTextureAsync(matData.ToonRampTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var anisoTask = FetchDecodedTextureAsync(matData.AnisoTextureRef, texRef, null, client, preferredGame, textureMemo, token);
            var emissiveMaskTask = FetchDecodedTextureAsync(matData.EmissiveMaskTextureRef, texRef, null, client, preferredGame, textureMemo, token);

            Task<DecodedStickerImage?>[]? graphTasks = null;
            int[]? graphSlots = null;
            if (matData.HasComplexDiffuseGraph && matData.DiffuseTextureSlots.Length > 0)
            {
                graphSlots = matData.DiffuseTextureSlots;
                graphTasks = new Task<DecodedStickerImage?>[graphSlots.Length];
                for (int i = 0; i < graphSlots.Length; i++)
                    graphTasks[i] = FetchDecodedTextureAsync(matData.Textures[graphSlots[i]], texRef, null, client, preferredGame, textureMemo, token);
            }

            if (graphTasks != null)
            {
                await Task.WhenAll(
                    diffuseTask, specularTask, normalTask, normal2Task, opacityTask,
                    emissiveTask, reflectTask, toonRampTask, anisoTask, emissiveMaskTask,
                    Task.WhenAll(graphTasks)).ConfigureAwait(false);
            }
            else
            {
                await Task.WhenAll(
                    diffuseTask, specularTask, normalTask, normal2Task, opacityTask,
                    emissiveTask, reflectTask, toonRampTask, anisoTask, emissiveMaskTask).ConfigureAwait(false);
            }

            var diffuseTex = diffuseTask.Result;
            static DecodedStickerImage? ResolveReuse(LbpResourceRef? slotRef, LbpResourceRef? primaryRef, DecodedStickerImage? primary, DecodedStickerImage? fetched) =>
                fetched ?? (slotRef.HasValue && primaryRef.HasValue && string.Equals(slotRef.Value.DisplayKey, primaryRef.Value.DisplayKey, StringComparison.OrdinalIgnoreCase) ? primary : null);

            var specularTex = ResolveReuse(matData.SpecularTextureRef, texRef, diffuseTex, specularTask.Result);
            var normalTex = ResolveReuse(matData.NormalTextureRef, texRef, diffuseTex, normalTask.Result);
            var normal2Tex = ResolveReuse(matData.Normal2TextureRef, texRef, diffuseTex, normal2Task.Result);
            var opacityTex = ResolveReuse(matData.OpacityTextureRef, texRef, diffuseTex, opacityTask.Result);
            var emissiveTex = ResolveReuse(matData.EmissiveTextureRef, texRef, diffuseTex, emissiveTask.Result);
            var reflectTex = ResolveReuse(matData.ReflectTextureRef, texRef, diffuseTex, reflectTask.Result);
            var toonRampTex = ResolveReuse(matData.ToonRampTextureRef, texRef, diffuseTex, toonRampTask.Result);
            var anisoTex = ResolveReuse(matData.AnisoTextureRef, texRef, diffuseTex, anisoTask.Result);
            var emissiveMaskTex = ResolveReuse(matData.EmissiveMaskTextureRef, texRef, diffuseTex, emissiveMaskTask.Result);

            Dictionary<int, DecodedStickerImage>? diffuseGraphTextures = null;
            DecodedStickerImage? preBakedDiffuse = null;
            if (graphSlots != null && graphTasks != null)
            {
                diffuseGraphTextures = new Dictionary<int, DecodedStickerImage>(graphSlots.Length);
                for (int i = 0; i < graphSlots.Length; i++)
                {
                    int slot = graphSlots[i];
                    var slotTex = ResolveReuse(matData.Textures[slot], texRef, diffuseTex, graphTasks[i].Result);
                    if (slotTex.HasValue)
                        diffuseGraphTextures[slot] = slotTex.Value;
                }

                if (preBakeDiffuse && !matData.HasUvAnimation && !matData.HasDualUvDiffuseMultiply &&
                    (!skipBakeIfUsesThingColor || !matData.UsesThingColor) && diffuseGraphTextures.Count > 0)
                {
                    var bgraGraph = EnsureBgraMap(diffuseGraphTextures);
                    if (bgraGraph.Count > 0)
                        preBakedDiffuse = matData.TryBakeDiffuse(bgraGraph, editorColorArgb: -1, maxBakeDim: 512);
                }
            }

            return new FetchedMaterialTextures(
                diffuseTex, specularTex, normalTex, normal2Tex, opacityTex,
                emissiveTex, reflectTex, toonRampTex, anisoTex, emissiveMaskTex,
                diffuseGraphTextures, preBakedDiffuse);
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

            var lightmapTask = FetchDecodedTextureAsync(meshData.LightmapRef, null, null, client, preferredGame, textureMemo, token);
            var risemapTask = FetchDecodedTextureAsync(meshData.RisemapRef, null, null, client, preferredGame, textureMemo, token);
            var fallmapTask = FetchDecodedTextureAsync(meshData.FallmapRef, null, null, client, preferredGame, textureMemo, token);
            await Task.WhenAll(lightmapTask, risemapTask, fallmapTask).ConfigureAwait(false);
            var lightmapTex = lightmapTask.Result;
            var risemapTex = risemapTask.Result;
            var fallmapTex = fallmapTask.Result;

            var primTasks = new Task<LoadedMeshPrimitive?>[meshData.Primitives.Count];
            for (int pi = 0; pi < meshData.Primitives.Count; pi++)
            {
                var prim = meshData.Primitives[pi];
                primTasks[pi] = Task.Run(async () =>
                {
                    if (token.IsCancellationRequested) return null;

                    var rawGeom = meshData.BuildRawGeometry(prim);
                    if (rawGeom == null) return null;

                    LbpMaterialData? matData = null;
                    FetchedMaterialTextures? tex = null;
                    if (prim.MaterialRef.HasValue)
                    {
                        matData = await FetchMaterialDataAsync(prim.MaterialRef.Value, client, preferredGame, materialMemo, token).ConfigureAwait(false);
                        if (matData != null)
                        {
                            tex = await FetchMaterialTexturesAsync(
                                matData, client, preferredGame, textureMemo,
                                preBakeDiffuse: true, skipBakeIfUsesThingColor: true, token).ConfigureAwait(false);
                        }
                    }

                    return new LoadedMeshPrimitive(
                        null, null, tex?.Diffuse, 0, 1.0f, 1.0f, matData,
                        tex?.Specular, tex?.Normal, tex?.Opacity, tex?.Emissive,
                        tex?.DiffuseGraphTextures, tex?.PreBakedDiffuse, tex?.Reflect,
                        null, null, tex?.ToonRamp, tex?.Aniso, tex?.EmissiveMask,
                        null, tex?.Normal2, DecalUvs: null, Uv1Uvs: null, RawGeometry: rawGeom);
                }, token);
            }

            var builtPrims = await Task.WhenAll(primTasks).ConfigureAwait(false);
            if (token.IsCancellationRequested) return null;

            var loadedPrimitives = new List<LoadedMeshPrimitive>(builtPrims.Length);
            foreach (var p in builtPrims)
            {
                if (p != null) loadedPrimitives.Add(p);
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

            var primTasks = new Task<LoadedMeshPrimitive?>[meshData.Primitives.Count];
            for (int pi = 0; pi < meshData.Primitives.Count; pi++)
            {
                var prim = meshData.Primitives[pi];
                primTasks[pi] = Task.Run(async () =>
                {
                    if (token.IsCancellationRequested) return null;

                    bool needSourceIndices = keepRawForAnim || meshData.SoftbodyData?.HasActiveSimulation == true;
                    var rawGeom = meshData.BuildRawGeometry(
                        prim,
                        uvChannel: 0,
                        includeSourceIndices: needSourceIndices);
                    if (rawGeom == null) return null;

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
                            return null;

                        if (ov.MaterialRef.HasValue)
                            effectiveMatRef = ov.MaterialRef;
                        if (float.IsFinite(ov.UvScaleX) && Math.Abs(ov.UvScaleX) > 0.01f)
                            uvScaleX = ov.UvScaleX;
                        if (float.IsFinite(ov.UvScaleY) && Math.Abs(ov.UvScaleY) > 0.01f)
                            uvScaleY = ov.UvScaleY;
                    }

                    LbpMaterialData? matData = null;
                    FetchedMaterialTextures? tex = null;
                    if (effectiveMatRef.HasValue)
                    {
                        matData = await FetchMaterialDataAsync(effectiveMatRef.Value, client, preferredGame, materialMemo, token).ConfigureAwait(false);
                        if (matData != null)
                        {
                            tex = await FetchMaterialTexturesAsync(
                                matData, client, preferredGame, textureMemo,
                                preBakeDiffuse: preBakeDiffuse, skipBakeIfUsesThingColor: true, token).ConfigureAwait(false);
                        }
                    }

                    return new LoadedMeshPrimitive(
                        null, null, tex?.Diffuse, prim.Region, uvScaleX, uvScaleY, matData,
                        tex?.Specular, tex?.Normal, tex?.Opacity, tex?.Emissive,
                        tex?.DiffuseGraphTextures, tex?.PreBakedDiffuse, tex?.Reflect,
                        null, null, tex?.ToonRamp, tex?.Aniso, tex?.EmissiveMask,
                        rawGeom.SourceVertexIndices, tex?.Normal2, DecalUvs: null, Uv1Uvs: null, RawGeometry: rawGeom);
                }, token);
            }

            var builtPrims = await Task.WhenAll(primTasks).ConfigureAwait(false);
            if (token.IsCancellationRequested) return null;

            var loadedPrimitives = new List<LoadedMeshPrimitive>(builtPrims.Length);
            foreach (var p in builtPrims)
            {
                if (p != null) loadedPrimitives.Add(p);
            }

            if (loadedPrimitives.Count == 0) return null;
            var softbodyData = meshData.SoftbodyData;
            if (softbodyData?.SoftPhysSettingsRef is { } sphRef)
            {
                var sph = await FetchSoftPhysSettingsAsync(meshRefHex, sphRef, client, preferredGame, token).ConfigureAwait(false);
                if (sph != null)
                    softbodyData = softbodyData with { Settings = sph };
            }
            if (softbodyData != null && !softbodyData.HasActiveSimulation && _loggedSoftbodyMeshes.TryAdd(meshRefHex, 0))
            {
                LogManager.LogInfo(
                    $"SoftbodyInactive({meshRefHex})",
                    $"springs={softbodyData.Springs.Length} mass={softbodyData.Mass.Length}/{meshData.NumVerts} sph={softbodyData.SoftPhysSettingsRef?.DisplayKey ?? "none"} diag=({meshData.SoftbodyDiag ?? "none"})");
            }
            else if (IsSoftbodySuspectMesh(meshRefHex) && _loggedSoftbodyMeshes.TryAdd(meshRefHex, 0))
            {
                LogManager.LogInfo(
                    $"SoftbodyDiag({meshRefHex})",
                    $"bones={meshData.Bones.Length} nv={meshData.NumVerts} active={softbodyData?.HasActiveSimulation == true} clusters={softbodyData?.HasClusters} sph={softbodyData?.SoftPhysSettingsRef?.DisplayKey ?? "none"} diag=({meshData.SoftbodyDiag ?? "none"})");
            }
            return new LoadedLbpMeshAsset(loadedPrimitives, meshData.BoundsCenter, meshData.BoundsRadius, meshData.Bones, boneLocalPoses, meshData.DecalUvBounds, SoftbodyData: softbodyData, RawMeshData: keepRawForAnim ? rawMeshData : null);
        }

        private static bool IsSoftbodySuspectMesh(string meshRefHex)
        {
            string k = meshRefHex.TrimStart('0').ToLowerInvariant();
            return k is "2222" or "140ed" or "321eb" or "2795" or "14ea5" or "5bbe6" or "2a7ed" or "2a8ba";
        }

        private static async Task<LbpSoftPhysSettings?> FetchSoftPhysSettingsAsync(
            string meshRefHex,
            LbpResourceRef sphRef,
            HttpClient client,
            int preferredGame,
            CancellationToken token)
        {
            string key = sphRef.DisplayKey;
            if (_softPhysCache.TryGetValue(key, out var cached))
                return cached;

            LbpSoftPhysSettings? parsed = null;
            try
            {
                byte[]? bytes = await AssetDownloader.FetchResourceBytesAsync(
                    key, client, preferredGame, maxBytes: 512 * 1024, token).ConfigureAwait(false);
                if (bytes != null && bytes.Length > 0)
                {
                    parsed = LbpSoftPhysSettings.TryParse(bytes);
                }

                if (_loggedSoftPhysRefs.TryAdd(key, 0))
                {
                    if (bytes == null || bytes.Length == 0)
                    {
                        LogManager.LogInfo($"SoftPhys({meshRefHex} -> {key})", "Fetch returned null/empty.");
                    }
                    else if (parsed != null)
                    {
                        LogManager.LogInfo(
                            $"SoftPhys({meshRefHex} -> {key})",
                            $"SSPt Wind=({parsed.Wind.X:G3},{parsed.Wind.Y:G3},{parsed.Wind.Z:G3}) WindStr={parsed.WindStrength:G3} WindFreq={parsed.WindFrequency:G3} Force=({parsed.Force.X:G3},{parsed.Force.Y:G3},{parsed.Force.Z:G3}) Damp=({parsed.Damping.X:G3},{parsed.Damping.Y:G3},{parsed.Damping.Z:G3})");
                    }
                    else
                    {
                        int headLen = Math.Min(16, bytes.Length);
                        string headHex = Convert.ToHexString(bytes, 0, headLen);
                        string headAscii = new string(Array.ConvertAll(bytes[..headLen], b => b is >= 32 and <= 126 ? (char)b : '.'));
                        LogManager.LogInfo(
                            $"SoftPhys({meshRefHex} -> {key})",
                            $"Unparsed {bytes.Length}B head=0x{headHex} ('{headAscii}') preview='{FormatPrintablePreview(bytes, 140)}'");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogManager.Log($"SoftPhys({meshRefHex} -> {key})", ex);
            }

            _softPhysCache[key] = parsed;
            return parsed;
        }

        private static string FormatPrintablePreview(byte[] data, int maxLen)
        {
            int n = Math.Min(maxLen, data.Length);
            var chars = new char[n];
            for (int i = 0; i < n; i++)
            {
                byte b = data[i];
                chars[i] = b is >= 32 and <= 126 ? (char)b : b is (byte)'\r' or (byte)'\n' or (byte)'\t' ? ' ' : '.';
            }
            return new string(chars);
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
            if (PlanetTextureCompositor.EnsureBgra(prim.SpecularTexture) is { Width: > 0, Height: > 0 } tex)
            {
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
                if (prim.RawGeometry != null)
                {
                    var verts = prim.RawGeometry.Vertices;
                    var indices = prim.RawGeometry.Indices;
                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        var p0 = verts[indices[i]].Position;
                        var p1 = verts[indices[i + 1]].Position;
                        var p2 = verts[indices[i + 2]].Position;

                        var v0 = new Vector3D((p0.X - cx) * scale, (p0.Y - cy) * scale, (p0.Z - cz) * scale);
                        var v1 = new Vector3D((p1.X - cx) * scale, (p1.Y - cy) * scale, (p1.Z - cz) * scale);
                        var v2 = new Vector3D((p2.X - cx) * scale, (p2.Y - cy) * scale, (p2.Z - cz) * scale);

                        var e1 = v1 - v0;
                        var e2 = v2 - v0;
                        var h = Vector3D.CrossProduct(dir, e2);
                        double a = Vector3D.DotProduct(e1, h);
                        if (Math.Abs(a) < eps) continue;

                        double f = 1.0 / a;
                        var s = -v0;
                        double u = f * Vector3D.DotProduct(s, h);
                        if (u < -1e-4 || u > 1.0 + 1e-4) continue;

                        var q = Vector3D.CrossProduct(s, e1);
                        double v = f * Vector3D.DotProduct(dir, q);
                        if (v < -1e-4 || u + v > 1.0 + 1e-4) continue;

                        double t = f * Vector3D.DotProduct(e2, q);
                        if (t > bestT && t > 1e-4)
                            bestT = t;
                    }
                    continue;
                }

                var positions = prim.Geometry.Positions;
                var wpfIndices = prim.Geometry.TriangleIndices;
                for (int i = 0; i + 2 < wpfIndices.Count; i += 3)
                {
                    var p0 = positions[wpfIndices[i]];
                    var p1 = positions[wpfIndices[i + 1]];
                    var p2 = positions[wpfIndices[i + 2]];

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
            if (PlanetTextureCompositor.EnsureBgra(prim.DiffuseTexture) is { Width: > 0, Height: > 0 } tex)
            {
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
