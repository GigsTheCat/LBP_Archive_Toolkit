using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Packed vertex layout matching <c>EarthD3D11Renderer.Vertex</c> byte-for-byte so D3D11 can
    /// upload parsed meshes without round-tripping through WPF <see cref="MeshGeometry3D"/> collections.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LbpPackedVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector4 Tangent;
        public Vector2 Uv0;
        public Vector2 UvDecal;
        public Vector2 Uv1;
    }

    public sealed class LbpRawPrimitiveGeometry
    {
        public required LbpPackedVertex[] Vertices { get; init; }
        public required int[] Indices { get; init; }
        public required bool HasValidPackedTangents { get; init; }
        public int[]? SourceVertexIndices { get; init; }

        public MeshGeometry3D ToWpfMesh()
        {
            int vCount = Vertices.Length;
            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection(vCount),
                Normals = new Vector3DCollection(vCount),
                TextureCoordinates = new PointCollection(vCount),
                TriangleIndices = new Int32Collection(Indices)
            };
            for (int i = 0; i < vCount; i++)
            {
                var v = Vertices[i];
                mesh.Positions.Add(new Point3D(v.Position.X, v.Position.Y, v.Position.Z));
                mesh.Normals.Add(new Vector3D(v.Normal.X, v.Normal.Y, v.Normal.Z));
                mesh.TextureCoordinates.Add(new Point(v.Uv0.X, v.Uv0.Y));
            }
            mesh.Freeze();
            return mesh;
        }
    }
    public sealed record LbpMeshPrimitive(
        LbpResourceRef? MaterialRef,
        int MinVert,
        int MaxVert,
        int FirstIndex,
        int NumIndices,
        int Region);

    public sealed record LbpMeshBone(
        string Name,
        int Parent,
        Matrix3D SkinPoseMatrix,
        Matrix3D InvSkinPoseMatrix,
        int AnimHash = 0);

    public readonly record struct LbpSoftbodySpring(short A, short B, float RestLength);

    public sealed record LbpSoftbodyData(
        Point3D[] RestPositions,
        LbpSoftbodySpring[] Springs,
        float[] Mass,
        LbpResourceRef? SoftPhysSettingsRef = null,
        LbpSoftPhysSettings? Settings = null,
        bool HasClusters = true)
    {
        public bool HasActiveSimulation
        {
            get
            {
                if (Springs.Length == 0 || Mass.Length == 0 || Mass.Length != RestPositions.Length)
                    return false;
                bool hasFree = false, hasPinned = false;
                for (int i = 0; i < Mass.Length; i++)
                {
                    if (Mass[i] > 0.0001f) hasFree = true;
                    else hasPinned = true;
                    if (hasFree && hasPinned) return true;
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Minimal read-only parser for LittleBigPlanet RMesh (.mol / MSH) resources,
    /// ported directly from cwlib's RMesh.java and Primitive.java.
    /// </summary>
    public sealed class LbpMeshData
    {
        public const byte PrimitiveTriangles = 5;
        public const byte PrimitiveTriangleStrip = 6;

        public int NumVerts { get; init; }
        public int NumIndices { get; init; }
        public int AttributeCount { get; init; }
        public byte PrimitiveType { get; init; } = PrimitiveTriangles;
        public Point3D[] Positions { get; init; } = [];
        public Vector3D[] Normals { get; init; } = [];
        public Vector3D[] Tangents { get; init; } = [];
        public Point[] Uv0 { get; init; } = [];
        public Point[] Uv1 { get; init; } = [];
        public Point[] UvDecal { get; init; } = [];
        public Rect DecalUvBounds { get; init; } = new(0, 0, 1, 1);
        public ushort[] RawIndices { get; init; } = [];
        public byte[] SkinStream { get; init; } = [];
        public List<LbpMeshPrimitive> Primitives { get; init; } = [];
        public LbpMeshBone[] Bones { get; init; } = [];
        public LbpSoftbodyData? SoftbodyData { get; init; }
        internal string? SoftbodyDiag { get; init; }
        public Point3D BoundsMin { get; init; }
        public Point3D BoundsMax { get; init; }
        public double MaxVertexRadius { get; init; }

        public Point3D BoundsCenter => new(
            (BoundsMin.X + BoundsMax.X) * 0.5,
            (BoundsMin.Y + BoundsMax.Y) * 0.5,
            (BoundsMin.Z + BoundsMax.Z) * 0.5);

        public double BoundsRadius => Math.Max(1e-5, MaxVertexRadius > 0 ? MaxVertexRadius : (BoundsMax - BoundsMin).Length * 0.5);

        public bool IsStripped => PrimitiveType == PrimitiveTriangleStrip;

        public static LbpMeshData? TryParse(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParse(container);
        }

        public static LbpMeshData? TryParse(LbpResourceContainer container)
        {
            try
            {
                var r = new LbpBinaryReader(container.Data, container.CompressionFlags);
                int version = container.Version;
                int subVersion = container.RevisionHead >> 16;

                int numVerts = r.ReadI32();
                int numIndices = r.ReadI32();
                _ = r.ReadI32(); // numEdgeIndices
                _ = r.ReadI32(); // numTris
                int streamCount = r.ReadI32();
                int attributeCount = r.ReadI32();
                int morphCount = r.ReadI32();

                if (numVerts <= 0 || numVerts > 250_000 || streamCount <= 0 || streamCount > 40)
                    return null;

                // 32 fixed morph names (16 bytes each)
                for (int i = 0; i < 32; i++)
                    r.Position += 16;
                if (r.Position > r.Length) return null;

                float[]? minUv = null;
                float[]? maxUv = null;
                if (version >= 0x239) // MESH_MINMAX_UV
                {
                    minUv = r.ReadFloatArray(); // minUV
                    maxUv = r.ReadFloatArray(); // maxUV
                    _ = r.ReadF32();            // areaScaleFactor
                }

                // Stream offset table: (streamCount + 1) + 1 total offset entries
                for (int i = 0; i < streamCount + 2; i++)
                    _ = r.ReadI32();

                int streamSize = numVerts * 16;
                if ((long)streamSize * streamCount > r.Remaining) return null;

                byte[] posStream = r.ReadBytes(streamSize);
                byte[] skinStream = streamCount >= 2 ? r.ReadBytes(streamSize) : [];
                // Skip morph streams (2..streamCount-1)
                for (int i = 2; i < streamCount; i++)
                    r.Position += streamSize;

                byte[] attributes = r.ReadByteArray();
                byte[] indexBytes = r.ReadByteArray();

                if (subVersion >= 0x16b) // Revisions.FUZZ
                    _ = r.ReadByteArray(); // triangleAdjacencyInfos

                // Primitives list
                int primCount = r.ReadI32();
                if (primCount < 0 || primCount > 1024) return null;
                var primitives = new List<LbpMeshPrimitive>(primCount);
                for (int i = 0; i < primCount; i++)
                {
                    var mat = r.ReadResourceDescriptor(version, 7 /* GFX_MATERIAL */);
                    if (version < 0x149)
                        _ = r.ReadResourceDescriptor(version, 7);
                    if (version >= 0x179) // MESH_TEXTURE_ALTERNATIVES
                        _ = r.ReadResourceDescriptor(version, 39 /* TEXTURE_LIST */);

                    int minVert = r.ReadI32() & 0x7FFFFFFF;
                    int maxVert = r.ReadI32() & 0x7FFFFFFF;
                    int firstIndex = r.ReadI32();
                    int primNumIndices = r.ReadI32();
                    int region = r.ReadI32();

                    primitives.Add(new LbpMeshPrimitive(mat, minVert, maxVert, firstIndex, primNumIndices, region));
                }

                // Parse bones & mirror arrays to reach exact primitiveType byte (and optional softbody section).
                byte primitiveType = PrimitiveTriangles;
                LbpMeshBone[] bones = [];
                LbpSoftbodySpring[] softbodySprings = [];
                float[] softbodyMass = [];
                LbpResourceRef? softPhysSettingsRef = null;
                string? softbodyDiag = null;
                if (TryReadBonesAndPrimitiveType(r, version, morphCount, out byte parsedPrimType, out var parsedBones))
                {
                    primitiveType = parsedPrimType;
                    TryReadSoftbodyData(r, version, numVerts, out softbodySprings, out softbodyMass, out softPhysSettingsRef, out softbodyDiag);
                }
                else
                {
                    softbodyDiag = $"bones-failed ver=0x{version:X} nv={numVerts} morphs={morphCount} rem={r.Remaining}";
                }
                if (parsedBones.Length > 0)
                {
                    bones = parsedBones;
                }

                // Decode positions
                var positions = new Point3D[numVerts];
                for (int i = 0; i < numVerts; i++)
                {
                    int o = i * 16;
                    float x = ReadFloatBE(posStream, o);
                    float y = ReadFloatBE(posStream, o + 4);
                    float z = ReadFloatBE(posStream, o + 8);
                    positions[i] = new Point3D(x, y, z);
                }

                // Decode 24-bit packed normals (+4) and tangents (+8) from skinning stream per cwlib RMesh.java:
                //   u8 w2, w1, w0, b1, u24 norm, u8 b2, u24 tangent, u8 b3, u24 smoothnormal, u8 b4
                var normals = new Vector3D[numVerts];
                var tangents = new Vector3D[numVerts];
                if (skinStream.Length == streamSize)
                {
                    for (int i = 0; i < numVerts; i++)
                    {
                        int o = i * 16;
                        int packedN = (skinStream[o + 4] << 16) | (skinStream[o + 5] << 8) | skinStream[o + 6];
                        normals[i] = LbpBinaryReader.UnpackNormal24(packedN);

                        int packedT = (skinStream[o + 8] << 16) | (skinStream[o + 9] << 8) | skinStream[o + 10];
                        var t = LbpBinaryReader.UnpackNormal24(packedT);
                        tangents[i] = t.LengthSquared > 1e-8 ? t : new Vector3D(0, 0, 0);
                    }
                }
                else
                {
                    for (int i = 0; i < numVerts; i++) normals[i] = new Vector3D(0, 1, 0);
                }

                // Decode UV channel 0, channel 1 (when present), and the decal UV channel (last channel, attributeCount - 1, per cwlib-gl).
                var uvs = new Point[numVerts];
                var uv1s = new Point[numVerts];
                var decalUvs = new Point[numVerts];
                int uvStride = attributeCount * 8;
                int decalChannelOffset = Math.Max(0, attributeCount - 1) * 8;
                if (attributeCount > 0 && attributes.Length >= (long)numVerts * uvStride)
                {
                    for (int i = 0; i < numVerts; i++)
                    {
                        int o = i * uvStride;
                        float u = ReadFloatBE(attributes, o);
                        float v = ReadFloatBE(attributes, o + 4);
                        uvs[i] = new Point(u, v);

                        if (attributeCount >= 2)
                        {
                            uv1s[i] = new Point(ReadFloatBE(attributes, o + 8), ReadFloatBE(attributes, o + 12));
                        }
                        else
                        {
                            uv1s[i] = uvs[i];
                        }

                        if (decalChannelOffset == 0)
                        {
                            decalUvs[i] = uvs[i];
                        }
                        else if (attributeCount == 2)
                        {
                            decalUvs[i] = uv1s[i];
                        }
                        else
                        {
                            int doff = o + decalChannelOffset;
                            decalUvs[i] = new Point(ReadFloatBE(attributes, doff), ReadFloatBE(attributes, doff + 4));
                        }
                    }
                }

                // Decode 16-bit big-endian index buffer.
                int indexCount = indexBytes.Length / 2;
                var rawIndices = new ushort[indexCount];
                for (int i = 0; i < indexCount; i++)
                    rawIndices[i] = BinaryPrimitives.ReadUInt16BigEndian(indexBytes.AsSpan(i * 2, 2));

                if (primitives.Count == 0 && rawIndices.Length >= 3)
                {
                    primitives.Add(new LbpMeshPrimitive(null, 0, numVerts - 1, 0, rawIndices.Length, 0));
                }

                ComputeReferencedBounds(positions, primitives, rawIndices, out var boundsMin, out var boundsMax, out double maxVertexRadius);
                Rect decalUvBounds = ComputeDecalUvBounds(minUv, maxUv, decalUvs);

                LbpSoftbodyData? softbodyData = null;
                if (softbodySprings.Length > 0 && softbodyMass.Length == numVerts)
                {
                    var sb = new LbpSoftbodyData(positions, softbodySprings, softbodyMass, softPhysSettingsRef, HasClusters: true);
                    if (sb.HasActiveSimulation)
                        softbodyData = sb;
                }
                else if (softbodySprings.Length > 0 && posStream.Length == streamSize)
                {
                    // Spring-only softbody meshes (e.g. purple_flower01, dcc_leaf, unthemed_tassels, mup_fur_green)
                    // omit mass[] when clusterCount == 0 (cwlib RMesh.java:448) and store per-vertex stiffness
                    // weights in posStream byte 15 (0xFF = pinned/stiff, 0x00 = free; cwlib RMesh.getSoftbodyWeights).
                    var derivedMass = new float[numVerts];
                    float minW = 1f, maxW = 0f;
                    int pinnedCount = 0;
                    for (int i = 0; i < numVerts; i++)
                    {
                        float stiffness = posStream[i * 16 + 15] / 255f;
                        if (stiffness < minW) minW = stiffness;
                        if (stiffness > maxW) maxW = stiffness;
                        float freeMass = Math.Clamp(1f - stiffness, 0f, 1f);
                        derivedMass[i] = freeMass;
                        if (freeMass <= 0.0001f) pinnedCount++;
                    }

                    softbodyDiag = $"{softbodyDiag ?? ""} posW=[{minW:F2}..{maxW:F2},pin={pinnedCount}/{numVerts}]".Trim();
                    var sb = new LbpSoftbodyData(positions, softbodySprings, derivedMass, softPhysSettingsRef, HasClusters: false);
                    if (sb.HasActiveSimulation)
                        softbodyData = sb;
                    else if (softPhysSettingsRef.HasValue)
                        softbodyData = sb;
                }
                else if (softPhysSettingsRef.HasValue)
                {
                    softbodyData = new LbpSoftbodyData(positions, softbodySprings, softbodyMass, softPhysSettingsRef, HasClusters: false);
                }

                return new LbpMeshData
                {
                    NumVerts = numVerts,
                    NumIndices = Math.Min(numIndices, rawIndices.Length),
                    AttributeCount = attributeCount,
                    PrimitiveType = primitiveType,
                    Positions = positions,
                    Normals = normals,
                    Tangents = tangents,
                    Uv0 = uvs,
                    Uv1 = uv1s,
                    UvDecal = decalUvs,
                    DecalUvBounds = decalUvBounds,
                    RawIndices = rawIndices,
                    SkinStream = skinStream,
                    Primitives = primitives,
                    Bones = bones,
                    SoftbodyData = softbodyData,
                    SoftbodyDiag = softbodyDiag,
                    BoundsMin = boundsMin,
                    BoundsMax = boundsMax,
                    MaxVertexRadius = maxVertexRadius
                };
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpMeshData.TryParse", ex);
                return null;
            }
        }

        private static Rect ComputeDecalUvBounds(float[]? minUv, float[]? maxUv, Point[] decalUvs)
        {
            double minX = double.NaN, minY = double.NaN, maxX = double.NaN, maxY = double.NaN;
            if (minUv is { Length: >= 2 } && maxUv is { Length: >= 2 } &&
                float.IsFinite(minUv[0]) && float.IsFinite(minUv[1]) &&
                float.IsFinite(maxUv[0]) && float.IsFinite(maxUv[1]) &&
                maxUv[0] - minUv[0] > 1e-4f && maxUv[1] - minUv[1] > 1e-4f)
            {
                minX = minUv[0];
                minY = minUv[1];
                maxX = maxUv[0];
                maxY = maxUv[1];
            }
            else if (decalUvs.Length > 0)
            {
                double loX = double.MaxValue, loY = double.MaxValue;
                double hiX = double.MinValue, hiY = double.MinValue;
                foreach (var p in decalUvs)
                {
                    if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                    if (p.X < loX) loX = p.X;
                    if (p.X > hiX) hiX = p.X;
                    if (p.Y < loY) loY = p.Y;
                    if (p.Y > hiY) hiY = p.Y;
                }
                if (hiX - loX > 1e-4 && hiY - loY > 1e-4)
                {
                    minX = loX;
                    minY = loY;
                    maxX = hiX;
                    maxY = hiY;
                }
            }

            if (double.IsNaN(minX))
                return new Rect(0, 0, 1, 1);

            if (minX >= -0.01 && minY >= -0.01 && maxX <= 1.01 && maxY <= 1.01)
                return new Rect(0, 0, 1, 1);

            if (minX > 0 && minX < 0.05) minX = 0;
            if (minY > 0 && minY < 0.05) minY = 0;
            return new Rect(minX, minY, maxX - minX, maxY - minY);
        }

        private static void ComputeReferencedBounds(
            Point3D[] positions,
            List<LbpMeshPrimitive> primitives,
            ushort[] rawIndices,
            out Point3D boundsMin,
            out Point3D boundsMax,
            out double maxVertexRadius)
        {
            int numVerts = positions.Length;
            var referenced = new bool[numVerts];
            bool anyReferenced = false;
            foreach (var prim in primitives)
            {
                int start = Math.Clamp(prim.FirstIndex, 0, rawIndices.Length);
                int end = Math.Clamp(start + prim.NumIndices, 0, rawIndices.Length);
                for (int idx = start; idx < end; idx++)
                {
                    ushort vi = rawIndices[idx];
                    if (vi == 0xFFFF || vi >= numVerts) continue;
                    referenced[vi] = true;
                    anyReferenced = true;
                }
            }

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            for (int i = 0; i < numVerts; i++)
            {
                if (anyReferenced && !referenced[i]) continue;
                var p = positions[i];
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }

            boundsMin = new Point3D(minX, minY, minZ);
            boundsMax = new Point3D(maxX, maxY, maxZ);
            var center = new Point3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
            double maxRadiusSq = 0;
            for (int i = 0; i < numVerts; i++)
            {
                if (anyReferenced && !referenced[i]) continue;
                double dSq = (positions[i] - center).LengthSquared;
                if (dSq > maxRadiusSq) maxRadiusSq = dSq;
            }

            maxVertexRadius = Math.Sqrt(maxRadiusSq);
        }

        /// <summary>
        /// Skins bind-pose vertex positions and normals into the mesh's root-locator coordinate space
        /// using each bone's <see cref="LbpMeshBone.InvSkinPoseMatrix"/> and optional per-bone local
        /// poses from <c>PRenderMesh.boneThings</c> (defaulting to the mesh's rest pose relative to root).
        /// </summary>
        public LbpMeshData ApplySkinning(IReadOnlyList<Matrix3D>? boneLocalPoses = null)
        {
            if (Bones.Length == 0 || NumVerts == 0)
                return this;

            int rootIdx = 0;
            for (int i = 0; i < Bones.Length; i++)
            {
                if (Bones[i].Parent == -1)
                {
                    rootIdx = i;
                    break;
                }
            }

            var skinMatrices = new Matrix3D[Bones.Length];
            for (int b = 0; b < Bones.Length; b++)
            {
                Matrix3D localPose = (boneLocalPoses != null && b < boneLocalPoses.Count)
                    ? boneLocalPoses[b]
                    : Matrix3D.Multiply(Bones[b].SkinPoseMatrix, Bones[rootIdx].InvSkinPoseMatrix);
                skinMatrices[b] = Matrix3D.Multiply(Bones[b].InvSkinPoseMatrix, localPose);
            }

            var skinnedPositions = new Point3D[NumVerts];
            var skinnedNormals = new Vector3D[NumVerts];
            bool hasTangents = Tangents.Length == NumVerts;
            var skinnedTangents = hasTangents ? new Vector3D[NumVerts] : [];
            int expectedSkinBytes = NumVerts * 16;

            if (SkinStream.Length == expectedSkinBytes)
            {
                for (int i = 0; i < NumVerts; i++)
                {
                    int o = i * 16;
                    int j0 = SkinStream[o + 3];
                    int j1 = SkinStream[o + 7];
                    int j2 = SkinStream[o + 11];
                    int j3 = SkinStream[o + 15];
                    if ((uint)j0 >= (uint)Bones.Length) j0 = rootIdx;
                    if ((uint)j1 >= (uint)Bones.Length) j1 = rootIdx;
                    if ((uint)j2 >= (uint)Bones.Length) j2 = rootIdx;
                    if ((uint)j3 >= (uint)Bones.Length) j3 = rootIdx;

                    byte rw0 = SkinStream[o + 2];
                    byte rw1 = SkinStream[o + 1];
                    byte rw2 = SkinStream[o + 0];

                    var srcPos = Positions[i];
                    var srcNorm = Normals[i];
                    var srcTan = hasTangents ? Tangents[i] : default;

                    if (rw0 == 0xFF)
                    {
                        skinnedPositions[i] = skinMatrices[j0].Transform(srcPos);
                        var n = skinMatrices[j0].Transform(srcNorm);
                        if (n.LengthSquared > 1e-12) n.Normalize();
                        skinnedNormals[i] = n;
                        if (hasTangents && srcTan.LengthSquared > 1e-8)
                        {
                            var t = skinMatrices[j0].Transform(srcTan);
                            if (t.LengthSquared > 1e-12) t.Normalize();
                            skinnedTangents[i] = t;
                        }
                    }
                    else
                    {
                        int rw3 = Math.Max(0, 0xFF - rw2 - rw1 - rw0);
                        double sum = rw0 + rw1 + rw2 + rw3;
                        if (sum <= 0.0)
                        {
                            skinnedPositions[i] = skinMatrices[j0].Transform(srcPos);
                            var n = skinMatrices[j0].Transform(srcNorm);
                            if (n.LengthSquared > 1e-12) n.Normalize();
                            skinnedNormals[i] = n;
                            if (hasTangents && srcTan.LengthSquared > 1e-8)
                            {
                                var t = skinMatrices[j0].Transform(srcTan);
                                if (t.LengthSquared > 1e-12) t.Normalize();
                                skinnedTangents[i] = t;
                            }
                        }
                        else
                        {
                            double w0 = rw0 / sum;
                            double w1 = rw1 / sum;
                            double w2 = rw2 / sum;
                            double w3 = rw3 / sum;

                            var p0 = skinMatrices[j0].Transform(srcPos);
                            var p1 = skinMatrices[j1].Transform(srcPos);
                            var p2 = skinMatrices[j2].Transform(srcPos);
                            var p3 = skinMatrices[j3].Transform(srcPos);
                            skinnedPositions[i] = new Point3D(
                                p0.X * w0 + p1.X * w1 + p2.X * w2 + p3.X * w3,
                                p0.Y * w0 + p1.Y * w1 + p2.Y * w2 + p3.Y * w3,
                                p0.Z * w0 + p1.Z * w1 + p2.Z * w2 + p3.Z * w3);

                            var n0 = skinMatrices[j0].Transform(srcNorm);
                            var n1 = skinMatrices[j1].Transform(srcNorm);
                            var n2 = skinMatrices[j2].Transform(srcNorm);
                            var n3 = skinMatrices[j3].Transform(srcNorm);
                            var n = new Vector3D(
                                n0.X * w0 + n1.X * w1 + n2.X * w2 + n3.X * w3,
                                n0.Y * w0 + n1.Y * w1 + n2.Y * w2 + n3.Y * w3,
                                n0.Z * w0 + n1.Z * w1 + n2.Z * w2 + n3.Z * w3);
                            if (n.LengthSquared > 1e-12) n.Normalize();
                            skinnedNormals[i] = n;

                            if (hasTangents && srcTan.LengthSquared > 1e-8)
                            {
                                var t0 = skinMatrices[j0].Transform(srcTan);
                                var t1 = skinMatrices[j1].Transform(srcTan);
                                var t2 = skinMatrices[j2].Transform(srcTan);
                                var t3 = skinMatrices[j3].Transform(srcTan);
                                var t = new Vector3D(
                                    t0.X * w0 + t1.X * w1 + t2.X * w2 + t3.X * w3,
                                    t0.Y * w0 + t1.Y * w1 + t2.Y * w2 + t3.Y * w3,
                                    t0.Z * w0 + t1.Z * w1 + t2.Z * w2 + t3.Z * w3);
                                if (t.LengthSquared > 1e-12) t.Normalize();
                                skinnedTangents[i] = t;
                            }
                        }
                    }
                }
            }
            else
            {
                var rootMatrix = skinMatrices[rootIdx];
                for (int i = 0; i < NumVerts; i++)
                {
                    skinnedPositions[i] = rootMatrix.Transform(Positions[i]);
                    var n = rootMatrix.Transform(Normals[i]);
                    if (n.LengthSquared > 1e-12) n.Normalize();
                    skinnedNormals[i] = n;
                    if (hasTangents && Tangents[i].LengthSquared > 1e-8)
                    {
                        var t = rootMatrix.Transform(Tangents[i]);
                        if (t.LengthSquared > 1e-12) t.Normalize();
                        skinnedTangents[i] = t;
                    }
                }
            }

            ComputeReferencedBounds(skinnedPositions, Primitives, RawIndices, out var boundsMin, out var boundsMax, out double maxRadius);

            return new LbpMeshData
            {
                NumVerts = NumVerts,
                NumIndices = NumIndices,
                AttributeCount = AttributeCount,
                PrimitiveType = PrimitiveType,
                Positions = skinnedPositions,
                Normals = skinnedNormals,
                Tangents = skinnedTangents,
                Uv0 = Uv0,
                Uv1 = Uv1,
                UvDecal = UvDecal,
                DecalUvBounds = DecalUvBounds,
                RawIndices = RawIndices,
                SkinStream = SkinStream,
                Primitives = Primitives,
                Bones = Bones,
                BoundsMin = boundsMin,
                BoundsMax = boundsMax,
                MaxVertexRadius = maxRadius
            };
        }

        private static bool TryReadBonesAndPrimitiveType(
            LbpBinaryReader r,
            int version,
            int morphCount,
            out byte primitiveType,
            out LbpMeshBone[] bones)
        {
            primitiveType = PrimitiveTriangles;
            bones = [];
            try
            {
                int boneCount = r.ReadI32();
                if (boneCount < 0 || boneCount > 2048) return false;

                var parsedBones = new LbpMeshBone[boneCount];
                for (int i = 0; i < boneCount; i++)
                {
                    string name = r.ReadFixedString(32); // MAX_BONE_NAME_LENGTH
                    _ = r.ReadI32();         // flags
                    int animHash = r.ReadI32();
                    int parent = r.ReadS32();
                    _ = r.ReadS32();         // firstChild
                    _ = r.ReadS32();         // nextSibling
                    var skinPose = r.ReadM44();
                    var invSkinPose = r.ReadM44();
                    _ = r.ReadV4();          // obbMin
                    _ = r.ReadV4();          // obbMax

                    parsedBones[i] = new LbpMeshBone(name, parent, skinPose, invSkinPose, animHash);

                    int shapeVertCount = r.ReadI32();
                    if (shapeVertCount < 0 || shapeVertCount > 100_000) return false;
                    for (int sv = 0; sv < shapeVertCount; sv++)
                    {
                        _ = r.ReadV4();      // localPos
                        _ = r.ReadV4();      // localNormal
                        _ = r.ReadI32();     // boneIndex
                    }

                    int shapeInfoCount = r.ReadI32();
                    if (shapeInfoCount < 0 || shapeInfoCount > 100_000) return false;
                    for (int si = 0; si < shapeInfoCount; si++)
                    {
                        _ = r.ReadI32();     // numVerts
                        _ = r.ReadIntBool(); // isPointCloud
                    }

                    _ = r.ReadF32();         // shapeMinZ
                    _ = r.ReadF32();         // shapeMaxZ
                    _ = r.ReadV4();          // boundBoxMin
                    _ = r.ReadV4();          // boundBoxMax
                    _ = r.ReadV4();          // boundSphere
                }

                // Preserve parsed bones even if trailing mirror arrays cannot be read.
                bones = parsedBones;

                _ = r.ReadShortArray(); // mirrorBones

                int flipCount = r.ReadI32();
                if (flipCount < 0 || flipCount > r.Remaining) return false;

                int posAfterFlipCount = r.Position;
                // Uncompressed LBP1 RMesh resources (e.g. cloth_earth.mol at v0x239) serialize
                // mirrorBoneFlipTypes as 32-bit ints (4 bytes per bone) rather than 1-byte enum8s.
                bool prefer32BitFlip = !r.CompressedIntegers && version < 0x272;
                int primarySkip = prefer32BitFlip ? flipCount * 4 : flipCount;
                int fallbackSkip = prefer32BitFlip ? flipCount : flipCount * 4;

                if (TryReadMirrorMorphsAndPrimitiveType(r, posAfterFlipCount, primarySkip, morphCount, out primitiveType))
                    return true;

                if (fallbackSkip != primarySkip &&
                    TryReadMirrorMorphsAndPrimitiveType(r, posAfterFlipCount, fallbackSkip, morphCount, out primitiveType))
                    return true;

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadMirrorMorphsAndPrimitiveType(
            LbpBinaryReader r,
            int startPos,
            int skipBytes,
            int morphCount,
            out byte primType)
        {
            primType = PrimitiveTriangles;
            if (skipBytes < 0 || (long)startPos + skipBytes > r.Length)
                return false;

            try
            {
                r.Position = startPos + skipBytes;
                int maxAllowedMorphs = Math.Max(Math.Max(0, morphCount), 32);
                int mirrorMorphCount = r.ReadI32();
                if (mirrorMorphCount < 0 || mirrorMorphCount > maxAllowedMorphs || (long)mirrorMorphCount * 2 > r.Remaining)
                    return false;

                r.Position += mirrorMorphCount * 2;
                if (!r.CanRead(1)) return false;

                byte pt = r.ReadByte();
                if (pt is < 1 or > 7) return false;

                primType = pt;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryReadSoftbodyData(
            LbpBinaryReader r,
            int version,
            int numVerts,
            out LbpSoftbodySpring[] springs,
            out float[] mass,
            out LbpResourceRef? softPhysSettingsRef,
            out string? diag)
        {
            springs = [];
            mass = [];
            softPhysSettingsRef = null;
            diag = null;
            int clusterCount = -1, springCount = -1, equivCount = -1, massCount = -1;
            int pinnedCount = 0;
            float minMass = float.PositiveInfinity, maxMass = float.NegativeInfinity;
            try
            {
                // Match cwlib RMesh.java + SoftbodyClusterData.java:
                //   clusterCount, restCOM[v4], restDyadicSum[m44], restQuadraticDyadicSum[f32], names[32 bytes]
                clusterCount = r.ReadI32();
                if (clusterCount < 0 || clusterCount > 1024) { diag = $"bad-clusters={clusterCount} rem={r.Remaining}"; return; }

                int comCount = r.ReadI32();
                if (comCount < 0 || comCount > 1024) { diag = $"bad-com={comCount} cl={clusterCount}"; return; }
                for (int i = 0; i < comCount; i++) _ = r.ReadV4();

                int dyadicCount = r.ReadI32();
                if (dyadicCount < 0 || dyadicCount > 1024) { diag = $"bad-dyadic={dyadicCount} cl={clusterCount}"; return; }
                for (int i = 0; i < dyadicCount; i++) _ = r.ReadM44();

                int quadCount = r.ReadI32();
                if (quadCount < 0 || quadCount > 1024 * 81 || (long)quadCount * 4 > r.Remaining) { diag = $"bad-quad={quadCount} cl={clusterCount}"; return; }
                r.Position += quadCount * 4;

                int nameCount = r.ReadI32();
                if (nameCount < 0 || nameCount > 1024 || (long)nameCount * 32 > r.Remaining) { diag = $"bad-names={nameCount} cl={clusterCount}"; return; }
                r.Position += nameCount * 32;

                // SoftbodySpring[]: (i16 A, i16 B, f32 restLengthSq)
                springCount = r.ReadI32();
                if (springCount < 0 || springCount > 50_000) { diag = $"bad-springs={springCount} cl={clusterCount}"; return; }

                var parsedSprings = new List<LbpSoftbodySpring>(springCount);
                for (int i = 0; i < springCount; i++)
                {
                    short a = r.ReadI16();
                    short b = r.ReadI16();
                    float restLenSq = r.ReadF32();
                    if ((uint)a < (uint)numVerts && (uint)b < (uint)numVerts && a != b &&
                        float.IsFinite(restLenSq) && restLenSq >= 0f)
                    {
                        parsedSprings.Add(new LbpSoftbodySpring(a, b, MathF.Sqrt(restLenSq)));
                    }
                }

                // SoftbodyVertEquivalence[]: (i16 first, i16 count)
                equivCount = r.ReadI32();
                if (equivCount < 0 || equivCount > 50_000) { diag = $"bad-equiv={equivCount} cl={clusterCount} sp={springCount}"; return; }
                for (int i = 0; i < equivCount; i++)
                {
                    _ = r.ReadI16();
                    _ = r.ReadI16();
                }

                // mass: float[]
                massCount = r.ReadI32();
                if (massCount < 0 || massCount > 250_000 || (long)massCount * 4 > r.Remaining) { diag = $"bad-mass={massCount} cl={clusterCount} sp={springCount}"; return; }
                float[] parsedMass = [];
                if (massCount == numVerts)
                {
                    parsedMass = new float[massCount];
                    for (int i = 0; i < massCount; i++)
                    {
                        float m = r.ReadF32();
                        float v = float.IsFinite(m) && m >= 0f ? m : 0f;
                        parsedMass[i] = v;
                        if (v < minMass) minMass = v;
                        if (v > maxMass) maxMass = v;
                        if (v <= 0.0001f) pinnedCount++;
                    }
                }
                else
                {
                    r.Position += massCount * 4;
                }

                springs = [.. parsedSprings];
                mass = parsedMass;

                // Continue past implicit collision primitives (cwlib RMesh.java:453-467) to read softPhysSettings.
                // Any bounds failure here preserves springs/mass parsed above.
                try
                {
                    int ellipsoidCount = r.ReadI32();
                    if (ellipsoidCount < 0 || ellipsoidCount > 4096) return;
                    for (int i = 0; i < ellipsoidCount; i++)
                    {
                        _ = r.ReadM44(); // transform
                        _ = r.ReadI32(); // parentBone
                        _ = r.ReadI32(); // affectWorldOnly
                    }

                    int clusterEllipsoidCount = r.ReadI32();
                    if (clusterEllipsoidCount < 0 || clusterEllipsoidCount > 4096) return;
                    for (int i = 0; i < clusterEllipsoidCount; i++)
                        _ = r.ReadM44();

                    int insideEllipsoidCount = r.ReadI32();
                    if (insideEllipsoidCount < 0 || insideEllipsoidCount > 4096) return;
                    for (int i = 0; i < insideEllipsoidCount; i++)
                    {
                        _ = r.ReadM44(); // transform
                        _ = r.ReadI32(); // parentBone
                        _ = r.ReadI32(); // affectWorldOnly
                    }

                    int planeCount = r.ReadI32();
                    if (planeCount < 0 || planeCount > 4096) return;
                    for (int i = 0; i < planeCount; i++)
                    {
                        _ = r.ReadV4(); // planeNormal
                        _ = r.ReadV4(); // pointInPlane
                        _ = r.ReadI32(); // parentBone
                    }

                    softPhysSettingsRef = r.ReadResourceDescriptor(version, 14 /* SETTINGS_SOFT_PHYS */);
                }
                catch (Exception ex)
                {
                    softPhysSettingsRef = null;
                    diag = $"sph-tail-err={ex.GetType().Name} cl={clusterCount} sp={springCount} m={massCount}/{numVerts}";
                    return;
                }

                string mRange = massCount == numVerts && numVerts > 0 ? $"[{minMass:G3}..{maxMass:G3},pin={pinnedCount}]" : "[]";
                diag = $"cl={clusterCount} sp={springCount}(ok={springs.Length}) eq={equivCount} m={massCount}/{numVerts}{mRange} sph={softPhysSettingsRef?.DisplayKey ?? "null"}";
            }
            catch (Exception ex)
            {
                springs = [];
                mass = [];
                softPhysSettingsRef = null;
                diag = $"sb-err={ex.GetType().Name} cl={clusterCount} sp={springCount} eq={equivCount} m={massCount}/{numVerts} rem={r.Remaining}";
            }
        }

        public int[] ExpandTriangles(LbpMeshPrimitive prim)
        {
            int start = Math.Clamp(prim.FirstIndex, 0, RawIndices.Length);
            int count = Math.Clamp(prim.NumIndices, 0, RawIndices.Length - start);
            if (count < 3) return [];

            if (!IsStripped)
            {
                int triCount = (count / 3) * 3;
                var tris = new int[triCount];
                for (int i = 0; i < triCount; i++)
                    tris[i] = RawIndices[start + i];
                return tris;
            }

            // Convert CellGcm TRIANGLE_STRIP with 0xFFFF restart index to a triangle list.
            var list = new List<int>(count * 3);
            int end = start + count;
            int idx = start;

            while (idx + 2 < end)
            {
                if (RawIndices[idx] == 0xFFFF || RawIndices[idx + 1] == 0xFFFF || RawIndices[idx + 2] == 0xFFFF)
                {
                    idx++;
                    continue;
                }

                list.Add(RawIndices[idx]);
                list.Add(RawIndices[idx + 1]);
                list.Add(RawIndices[idx + 2]);
                idx += 3;

                int parity = 1;
                while (idx < end)
                {
                    ushort next = RawIndices[idx];
                    if (next == 0xFFFF)
                    {
                        idx++;
                        break;
                    }

                    ushort prev2 = RawIndices[idx - 2];
                    ushort prev1 = RawIndices[idx - 1];
                    if (prev2 != prev1 && prev1 != next && prev2 != next)
                    {
                        if ((parity & 1) != 0)
                        {
                            list.Add(prev2);
                            list.Add(next);
                            list.Add(prev1);
                        }
                        else
                        {
                            list.Add(prev2);
                            list.Add(prev1);
                            list.Add(next);
                        }
                    }

                    idx++;
                    parity++;
                }
            }

            return list.ToArray();
        }

        public MeshGeometry3D? BuildWpfMesh(LbpMeshPrimitive prim, bool useDecalUv = false) =>
            BuildWpfMesh(prim, useDecalUv ? -1 : 0);

        public MeshGeometry3D? BuildWpfMesh(LbpMeshPrimitive prim, int uvChannel) =>
            BuildWpfMeshWithTangents(prim, out _, uvChannel);

        public MeshGeometry3D? BuildWpfMeshWithTangents(LbpMeshPrimitive prim, out Vector3D[]? packedTangents, int uvChannel = 0) =>
            BuildWpfMeshWithTangents(prim, out packedTangents, out _, uvChannel);

        public MeshGeometry3D? BuildWpfMeshWithTangents(
            LbpMeshPrimitive prim,
            out Vector3D[]? packedTangents,
            out int[]? sourceVertexIndices,
            int uvChannel = 0) =>
            BuildWpfMeshWithTangents(prim, out packedTangents, out sourceVertexIndices, out _, out _, uvChannel, includeSourceIndices: true);

        /// <summary>
        /// Single-pass mesh builder that returns optional extra UV channel arrays (<paramref name="decalUvs"/>,
        /// <paramref name="uv1Uvs"/>) without duplicating positions, normals, or triangle indices into extra
        /// <see cref="MeshGeometry3D"/> objects.
        /// </summary>
        public MeshGeometry3D? BuildWpfMeshWithTangents(
            LbpMeshPrimitive prim,
            out Vector3D[]? packedTangents,
            out int[]? sourceVertexIndices,
            out Point[]? decalUvs,
            out Point[]? uv1Uvs,
            int uvChannel = 0,
            bool includeSourceIndices = true)
        {
            packedTangents = null;
            sourceVertexIndices = null;
            decalUvs = null;
            uv1Uvs = null;
            int[] tris = ExpandTriangles(prim);
            if (tris.Length < 3) return null;

            var uvSource = uvChannel switch
            {
                -1 when UvDecal.Length == NumVerts => UvDecal,
                1 when Uv1.Length == NumVerts => Uv1,
                _ => Uv0
            };
            bool hasTangents = Tangents.Length == NumVerts;
            bool collectDecal = AttributeCount > 1 && UvDecal.Length == NumVerts;
            bool collectUv1 = AttributeCount >= 3 && Uv1.Length == NumVerts;

            var tanList = hasTangents ? new List<Vector3D>() : null;
            var srcList = includeSourceIndices ? new List<int>() : null;
            var decalList = collectDecal ? new List<Point>() : null;
            var uv1List = collectUv1 ? new List<Point>() : null;
            var mesh = new MeshGeometry3D();
            var remap = new Dictionary<int, int>();

            for (int i = 0; i < tris.Length; i++)
            {
                int srcIdx = tris[i];
                if ((uint)srcIdx >= (uint)NumVerts) return null;

                if (!remap.TryGetValue(srcIdx, out int dstIdx))
                {
                    dstIdx = mesh.Positions.Count;
                    remap[srcIdx] = dstIdx;
                    srcList?.Add(srcIdx);
                    mesh.Positions.Add(Positions[srcIdx]);
                    mesh.Normals.Add(Normals[srcIdx]);
                    mesh.TextureCoordinates.Add(uvSource[srcIdx]);
                    tanList?.Add(Tangents[srcIdx]);
                    decalList?.Add(UvDecal[srcIdx]);
                    uv1List?.Add(Uv1[srcIdx]);
                }

                mesh.TriangleIndices.Add(dstIdx);
            }

            if (mesh.TriangleIndices.Count < 3) return null;
            mesh.Freeze();
            if (tanList != null)
                packedTangents = [.. tanList];
            if (srcList != null)
                sourceVertexIndices = [.. srcList];
            if (decalList != null)
                decalUvs = [.. decalList];
            if (uv1List != null)
                uv1Uvs = [.. uv1List];
            return mesh;
        }

        /// <summary>
        /// Direct raw-array primitive builder bypassing WPF <see cref="MeshGeometry3D"/> Freezable
        /// collections and using an <c>int[]</c> vertex remap table instead of a dictionary.
        /// </summary>
        public LbpRawPrimitiveGeometry? BuildRawGeometry(
            LbpMeshPrimitive prim,
            int uvChannel = 0,
            bool includeSourceIndices = true)
        {
            int[] tris = ExpandTriangles(prim);
            if (tris.Length < 3) return null;

            var uvSource = uvChannel switch
            {
                -1 when UvDecal.Length == NumVerts => UvDecal,
                1 when Uv1.Length == NumVerts => Uv1,
                _ => Uv0
            };
            bool hasTangents = Tangents.Length == NumVerts;
            bool hasDecal = UvDecal.Length == NumVerts;
            bool hasUv1 = Uv1.Length == NumVerts;
            bool hasNormals = Normals.Length == NumVerts;

            int[] remap = new int[NumVerts];
            Array.Fill(remap, -1);

            var verts = new List<LbpPackedVertex>(Math.Min(NumVerts, tris.Length));
            var indices = new int[tris.Length];
            var srcList = includeSourceIndices ? new List<int>(Math.Min(NumVerts, tris.Length)) : null;
            int outTri = 0;
            int validPackedCount = 0;

            for (int i = 0; i < tris.Length; i++)
            {
                int srcIdx = tris[i];
                if ((uint)srcIdx >= (uint)NumVerts) return null;

                int dstIdx = remap[srcIdx];
                if (dstIdx < 0)
                {
                    dstIdx = verts.Count;
                    remap[srcIdx] = dstIdx;
                    srcList?.Add(srcIdx);

                    var p = Positions[srcIdx];
                    var n = hasNormals ? Normals[srcIdx] : new Vector3D(0, 1, 0);
                    var nVec = n.LengthSquared > 1e-10
                        ? Vector3.Normalize(new Vector3((float)n.X, (float)n.Y, (float)n.Z))
                        : Vector3.UnitY;

                    var tan = new Vector4(1, 0, 0, 1);
                    if (hasTangents)
                    {
                        var pt = Tangents[srcIdx];
                        if (pt.LengthSquared > 1e-8)
                        {
                            var tV = new Vector3((float)pt.X, (float)pt.Y, (float)pt.Z);
                            tV -= nVec * Vector3.Dot(nVec, tV);
                            if (tV.LengthSquared() > 1e-8f)
                            {
                                tan = new Vector4(Vector3.Normalize(tV), 1f);
                                validPackedCount++;
                            }
                        }
                    }

                    var uv0 = uvSource[srcIdx];
                    var duv = hasDecal ? UvDecal[srcIdx] : uv0;
                    var uv1 = hasUv1 ? Uv1[srcIdx] : duv;

                    verts.Add(new LbpPackedVertex
                    {
                        Position = new Vector3((float)p.X, (float)p.Y, (float)p.Z),
                        Normal = nVec,
                        Tangent = tan,
                        Uv0 = new Vector2((float)uv0.X, (float)uv0.Y),
                        UvDecal = new Vector2((float)duv.X, (float)duv.Y),
                        Uv1 = new Vector2((float)uv1.X, (float)uv1.Y)
                    });
                }

                indices[outTri++] = dstIdx;
            }

            if (outTri < 3) return null;
            return new LbpRawPrimitiveGeometry
            {
                Vertices = [.. verts],
                Indices = indices,
                HasValidPackedTangents = hasTangents && validPackedCount >= verts.Count / 2,
                SourceVertexIndices = srcList != null ? [.. srcList] : null
            };
        }

        private static float ReadFloatBE(byte[] data, int offset) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4)));
    }
}
