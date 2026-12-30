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
    /// Scene population APIs (globe, moon, decorations, backdrop, polaroid, badges) and hit testing.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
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


        public void SetMoonAsset(LbpCommonMeshes.LoadedLbpMeshAsset? asset, double targetRadius = 0.835, int editorColorArgb = -1)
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
            double moonRadius = 0.835)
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
            _hasPrevCamBasis = false;
            _prevSoftbodyTime = double.NaN;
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
            // LBP renders backdrops directly in their authored world-origin coordinate space
            // (verified via RPCS3 RSX captures for both Adria22-12-2002 and ILoveI6v6I);
            // re-centering to the AABB midpoint shifts asymmetric rooms away from the camera.
            _ = center;
            float scale = (float)(56.0 / maxExtent);
            _backdropScale = scale;

            // LBP world/backdrop meshes are already Y-up with the stage facing +Z (back wall toward -Z).
            var clampedOffset = new Vector3(
                float.IsFinite(backdropOffset.X) ? Math.Clamp(backdropOffset.X * scale, -40f, 40f) : 0f,
                float.IsFinite(backdropOffset.Y) ? Math.Clamp(backdropOffset.Y * scale, -40f, 40f) : 0f,
                float.IsFinite(backdropOffset.Z) ? Math.Clamp(backdropOffset.Z * scale, -40f, 40f) : 0f);
            var rot = Matrix4x4.Identity;
            var norm = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(clampedOffset) * rot;

            _backdropIsPlanScene = false;
            foreach (var a in assets)
            {
                if (a.WorldTransform.HasValue)
                {
                    _backdropIsPlanScene = true;
                    break;
                }
            }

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
            var frameGpuMesh = CreateGpuMeshFromWpf(frameMesh, keepCpuGeometry: true);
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

            var photoGpuMesh = CreateGpuMeshFromWpf(photoMesh, keepCpuGeometry: true);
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

                bool isMmPick = slot.Level.IsMmPick;
                double borderPad = badge.HalfWidth * (isMmPick ? 0.06 : 0.14);
                var frameCenter = badge.BadgeCenter - badge.UnitNormal * (isMmPick ? badge.HalfWidth * 0.032 : 0.006);
                var frameColor = getFrameColor(slot);

                if (isMmPick)
                {
                    // 3D accordion-pleated Team Picked rosette + two overlapping swallowtail tails
                    // + glowing magenta inner rim, matching the real-game rosette close-ups.
                    var (ribbonMesh, innerRimMesh) = EarthGeometryHelper.BuildPleatedRosette(
                        badge.BadgeCenter, badge.UnitNormal, badge.Right, badge.Up,
                        badge.HalfWidth, pleats: 26);

                    var ribbonGpuMesh = CreateGpuMeshFromWpf(ribbonMesh);
                    _ownedBadgeMeshes.Add(ribbonGpuMesh);
                    _badgeDraws.Add(new DrawItem
                    {
                        Mesh = ribbonGpuMesh,
                        BaseColor = new Vector4(0.62f, 0.11f, 0.42f, 1.0f),
                        EmissiveColor = new Vector4(0.14f, 0.02f, 0.10f, 1.0f),
                        SpecPower = 20f,
                        SpecIntensity = 0.28f,
                        IsTwoSided = true
                    });

                    var innerRimGpuMesh = CreateGpuMeshFromWpf(innerRimMesh);
                    _ownedBadgeMeshes.Add(innerRimGpuMesh);
                    _badgeDraws.Add(new DrawItem
                    {
                        Mesh = innerRimGpuMesh,
                        BaseColor = new Vector4(0.82f, 0.22f, 0.78f, 1.0f),
                        EmissiveColor = new Vector4(0.45f, 0.08f, 0.42f, 1.0f),
                        SpecPower = 28f,
                        SpecIntensity = 0.35f,
                        IsTwoSided = true
                    });
                }

                if (useAuthenticBadges && !isMmPick)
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

        private static (Vector3 Origin, Vector3 Dir) BuildPickRay(
            System.Windows.Point screenPos, double viewWidth, double viewHeight,
            Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg)
        {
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
            return (rayOrigin, rayDir);
        }

        public bool HitTestPolaroid(System.Windows.Point screenPos, double viewWidth, double viewHeight,
            Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg)
        {
            if (_polaroidDraws.Count == 0 || viewWidth <= 1 || viewHeight <= 1)
                return false;

            var (rayOrigin, rayDir) = BuildPickRay(screenPos, viewWidth, viewHeight, camPos, lookDir, upHint, hFovDeg);
            float globeT = RaycastList(_globeDraws, rayOrigin, rayDir, Matrix4x4.Identity);
            float polaroidT = RaycastList(_polaroidDraws, rayOrigin, rayDir, Matrix4x4.Identity);
            return polaroidT < globeT && float.IsFinite(polaroidT);
        }

        public BadgeHitHandle? HitTestBadge(System.Windows.Point screenPos, double viewWidth, double viewHeight,
            Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg)
        {
            if (_badgeHandles.Count == 0 || viewWidth <= 1 || viewHeight <= 1)
                return null;

            var (rayOrigin, rayDir) = BuildPickRay(screenPos, viewWidth, viewHeight, camPos, lookDir, upHint, hFovDeg);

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

    }
}
