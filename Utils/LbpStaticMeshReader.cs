using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Windows;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Minimal read-only parser for LittleBigPlanet RStaticMesh (.smh / SMH) background meshes,
    /// ported directly from cwlib's RStaticMesh.java, StaticMeshInfo.java, and StaticPrimitive.java.
    /// </summary>
    public sealed class LbpStaticMeshData
    {
        public const int VertexStride = 32; // PS3 RStaticMesh stride
        public const byte PrimitiveTriangles = 5;
        public const byte PrimitiveTriangleStrip = 6;

        public int NumVerts { get; init; }
        public Point3D[] Positions { get; init; } = [];
        public Vector3D[] Normals { get; init; } = [];
        public Vector3D[] Tangents { get; init; } = [];
        public Vector3D[] SmoothNormals { get; init; } = [];
        public Point[] Uv0 { get; init; } = [];
        public Point[] Uv1 { get; init; } = [];
        public ushort[] RawIndices { get; init; } = [];
        public List<StaticMeshPrimitiveInfo> Primitives { get; init; } = [];
        public LbpResourceRef? LightmapRef { get; init; }
        public LbpResourceRef? RisemapRef { get; init; }
        public LbpResourceRef? FallmapRef { get; init; }
        public Point3D BoundsMin { get; init; }
        public Point3D BoundsMax { get; init; }
        public double MaxVertexRadius { get; init; }

        public Point3D BoundsCenter => new(
            (BoundsMin.X + BoundsMax.X) * 0.5,
            (BoundsMin.Y + BoundsMax.Y) * 0.5,
            (BoundsMin.Z + BoundsMax.Z) * 0.5);

        public double BoundsRadius => Math.Max(1e-5, MaxVertexRadius > 0 ? MaxVertexRadius : (BoundsMax - BoundsMin).Length * 0.5);

        public static LbpStaticMeshData? TryParse(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParse(container);
        }

        public static LbpStaticMeshData? TryParse(LbpResourceContainer container)
        {
            var info = container.MeshInfo;
            if (info == null || info.VertexStreamSize < VertexStride || info.IndexBufferSize < 2)
                return null;

            byte[] data = container.Data;
            if (data.Length < info.VertexStreamSize + info.IndexBufferSize)
                return null;

            try
            {
                int numVerts = info.VertexStreamSize / VertexStride;
                int numIndices = info.IndexBufferSize / 2;
                if (numVerts <= 0 || numVerts > 500_000 || numIndices < 3 || numIndices > 2_000_000)
                    return null;

                var positions = new Point3D[numVerts];
                var normals = new Vector3D[numVerts];
                var tangents = new Vector3D[numVerts];
                var smoothNormals = new Vector3D[numVerts];
                var uvs = new Point[numVerts];
                var uv1s = new Point[numVerts];

                double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                double maxR = 0.0;

                for (int i = 0; i < numVerts; i++)
                {
                    int o = i * VertexStride;
                    float x = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(o, 4)));
                    float y = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(o + 4, 4)));
                    float z = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(o + 8, 4)));
                    uint packedNorm = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o + 12, 4));
                    float u = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(o + 16, 2)));
                    float v = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(o + 18, 2)));
                    uint packedTan = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o + 20, 4));
                    float u1 = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(o + 24, 2)));
                    float v1 = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(o + 26, 2)));
                    uint packedSmoothNorm = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o + 28, 4));

                    positions[i] = new Point3D(x, y, z);
                    normals[i] = UnpackNormal32(packedNorm);
                    tangents[i] = UnpackNormal32(packedTan);
                    smoothNormals[i] = UnpackNormal32(packedSmoothNorm);
                    uvs[i] = new Point(float.IsFinite(u) ? u : 0.0, float.IsFinite(v) ? v : 0.0);
                    uv1s[i] = new Point(float.IsFinite(u1) ? u1 : 0.0, float.IsFinite(v1) ? v1 : 0.0);

                    if (double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
                    {
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (z < minZ) minZ = z;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                        if (z > maxZ) maxZ = z;
                        double r = Math.Sqrt((double)x * x + (double)y * y + (double)z * z);
                        if (r > maxR) maxR = r;
                    }
                }

                int idxBase = info.VertexStreamSize;
                var indices = new ushort[numIndices];
                for (int i = 0; i < numIndices; i++)
                    indices[i] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(idxBase + i * 2, 2));

                if (!double.IsFinite(minX))
                {
                    minX = minY = minZ = 0;
                    maxX = maxY = maxZ = 1;
                }

                return new LbpStaticMeshData
                {
                    NumVerts = numVerts,
                    Positions = positions,
                    Normals = normals,
                    Tangents = tangents,
                    SmoothNormals = smoothNormals,
                    Uv0 = uvs,
                    Uv1 = uv1s,
                    RawIndices = indices,
                    Primitives = info.Primitives,
                    LightmapRef = info.LightmapRef,
                    RisemapRef = info.RisemapRef,
                    FallmapRef = info.FallmapRef,
                    BoundsMin = new Point3D(minX, minY, minZ),
                    BoundsMax = new Point3D(maxX, maxY, maxZ),
                    MaxVertexRadius = maxR
                };
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpStaticMeshData.TryParse", ex);
                return null;
            }
        }

        public MeshGeometry3D? BuildWpfMesh(StaticMeshPrimitiveInfo prim, bool useUv1 = false) =>
            BuildWpfMesh(prim, out _, out _, useUv1);

        public MeshGeometry3D? BuildWpfMesh(StaticMeshPrimitiveInfo prim, out Point[]? uv1Uvs, bool useUv1 = false) =>
            BuildWpfMesh(prim, out _, out uv1Uvs, useUv1);

        public MeshGeometry3D? BuildWpfMesh(StaticMeshPrimitiveInfo prim, out Vector3D[]? packedTangents, out Point[]? uv1Uvs, bool useUv1 = false)
        {
            packedTangents = null;
            uv1Uvs = null;
            int start = Math.Clamp(prim.IndexStart, 0, RawIndices.Length);
            int count = Math.Clamp(prim.NumIndices, 0, RawIndices.Length - start);
            if (count < 3) return null;

            bool hasUv1 = Uv1.Length == NumVerts;
            bool hasTangents = Tangents.Length == NumVerts;
            var uvSource = useUv1 && hasUv1 ? Uv1 : Uv0;
            var uv1List = !useUv1 && hasUv1 ? new List<Point>() : null;
            var tanList = hasTangents ? new List<Vector3D>() : null;
            var mesh = new MeshGeometry3D();
            var remap = new Dictionary<int, int>();

            void EmitTri(int rawA, int rawB, int rawC)
            {
                int a = rawA + prim.VertexStart;
                int b = rawB + prim.VertexStart;
                int c = rawC + prim.VertexStart;
                if (a == b || b == c || c == a) return;
                if ((uint)a >= (uint)NumVerts || (uint)b >= (uint)NumVerts || (uint)c >= (uint)NumVerts) return;

                mesh.TriangleIndices.Add(MapVert(a));
                mesh.TriangleIndices.Add(MapVert(b));
                mesh.TriangleIndices.Add(MapVert(c));
            }

            int MapVert(int srcIdx)
            {
                if (!remap.TryGetValue(srcIdx, out int dstIdx))
                {
                    dstIdx = mesh.Positions.Count;
                    remap[srcIdx] = dstIdx;
                    mesh.Positions.Add(Positions[srcIdx]);
                    mesh.Normals.Add(Normals[srcIdx]);
                    mesh.TextureCoordinates.Add(uvSource[srcIdx]);
                    uv1List?.Add(Uv1[srcIdx]);
                    tanList?.Add(Tangents[srcIdx]);
                }
                return dstIdx;
            }

            if (prim.PrimitiveType == PrimitiveTriangleStrip)
            {
                int end = start + count;
                int idx = start;
                while (idx + 2 < end)
                {
                    ushort i0 = RawIndices[idx];
                    ushort i1 = RawIndices[idx + 1];
                    ushort i2 = RawIndices[idx + 2];
                    if (i0 == 0xFFFF || i1 == 0xFFFF || i2 == 0xFFFF)
                    {
                        idx++;
                        continue;
                    }

                    EmitTri(i0, i1, i2);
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

                        ushort p2 = RawIndices[idx - 2];
                        ushort p1 = RawIndices[idx - 1];
                        if ((parity & 1) != 0) EmitTri(p2, next, p1);
                        else EmitTri(p2, p1, next);

                        idx++;
                        parity++;
                    }
                }
            }
            else
            {
                for (int i = 0; i + 2 < count; i += 3)
                    EmitTri(RawIndices[start + i], RawIndices[start + i + 1], RawIndices[start + i + 2]);
            }

            if (mesh.TriangleIndices.Count < 3) return null;
            mesh.Freeze();
            if (tanList != null)
                packedTangents = [.. tanList];
            if (uv1List != null)
                uv1Uvs = [.. uv1List];
            return mesh;
        }

        /// <summary>
        /// Direct raw-array primitive builder bypassing WPF <see cref="MeshGeometry3D"/> Freezable
        /// collections and using an <c>int[]</c> vertex remap table instead of a dictionary.
        /// </summary>
        public LbpRawPrimitiveGeometry? BuildRawGeometry(StaticMeshPrimitiveInfo prim, bool useUv1 = false)
        {
            int start = Math.Clamp(prim.IndexStart, 0, RawIndices.Length);
            int count = Math.Clamp(prim.NumIndices, 0, RawIndices.Length - start);
            if (count < 3) return null;

            bool hasUv1 = Uv1.Length == NumVerts;
            bool hasTangents = Tangents.Length == NumVerts;
            var uvSource = useUv1 && hasUv1 ? Uv1 : Uv0;

            int[] remap = new int[NumVerts];
            Array.Fill(remap, -1);

            var verts = new List<LbpPackedVertex>();
            var indices = new List<int>(count);
            int validPackedCount = 0;

            int MapVert(int srcIdx)
            {
                int dstIdx = remap[srcIdx];
                if (dstIdx >= 0) return dstIdx;

                dstIdx = verts.Count;
                remap[srcIdx] = dstIdx;

                var p = Positions[srcIdx];
                var n = Normals[srcIdx];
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
                var uv1 = hasUv1 ? Uv1[srcIdx] : uv0;
                verts.Add(new LbpPackedVertex
                {
                    Position = new Vector3((float)p.X, (float)p.Y, (float)p.Z),
                    Normal = nVec,
                    Tangent = tan,
                    Uv0 = new Vector2((float)uv0.X, (float)uv0.Y),
                    UvDecal = new Vector2((float)uv1.X, (float)uv1.Y),
                    Uv1 = new Vector2((float)uv1.X, (float)uv1.Y)
                });
                return dstIdx;
            }

            void EmitTri(int rawA, int rawB, int rawC)
            {
                int a = rawA + prim.VertexStart;
                int b = rawB + prim.VertexStart;
                int c = rawC + prim.VertexStart;
                if (a == b || b == c || c == a) return;
                if ((uint)a >= (uint)NumVerts || (uint)b >= (uint)NumVerts || (uint)c >= (uint)NumVerts) return;

                indices.Add(MapVert(a));
                indices.Add(MapVert(b));
                indices.Add(MapVert(c));
            }

            if (prim.PrimitiveType == PrimitiveTriangleStrip)
            {
                int end = start + count;
                int idx = start;
                while (idx + 2 < end)
                {
                    ushort i0 = RawIndices[idx];
                    ushort i1 = RawIndices[idx + 1];
                    ushort i2 = RawIndices[idx + 2];
                    if (i0 == 0xFFFF || i1 == 0xFFFF || i2 == 0xFFFF)
                    {
                        idx++;
                        continue;
                    }

                    EmitTri(i0, i1, i2);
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

                        ushort p2 = RawIndices[idx - 2];
                        ushort p1 = RawIndices[idx - 1];
                        if ((parity & 1) != 0) EmitTri(p2, next, p1);
                        else EmitTri(p2, p1, next);

                        idx++;
                        parity++;
                    }
                }
            }
            else
            {
                for (int i = 0; i + 2 < count; i += 3)
                    EmitTri(RawIndices[start + i], RawIndices[start + i + 1], RawIndices[start + i + 2]);
            }

            if (indices.Count < 3) return null;
            return new LbpRawPrimitiveGeometry
            {
                Vertices = [.. verts],
                Indices = [.. indices],
                HasValidPackedTangents = hasTangents && validPackedCount >= verts.Count / 2
            };
        }

        /// <summary>
        /// Unpacks a 10/1/10/1/9/1 packed static-mesh normal (matches cwlib Bytes.unpackNormal32).
        /// </summary>
        public static Vector3D UnpackNormal32(uint value)
        {
            double x = value & 0x3FFu;
            x = (value & (1u << 10)) != 0 ? -((1023.0 - x) / 1023.0) : (x / 1023.0);

            double y = (value >> 11) & 0x3FFu;
            y = (value & (1u << 21)) != 0 ? -((1023.0 - y) / 1023.0) : (y / 1023.0);

            double z = (value >> 22) & 0x1FFu;
            z = (value & (1u << 31)) != 0 ? -((511.0 - z) / 511.0) : (z / 511.0);

            var v = new Vector3D(x, y, z);
            if (v.LengthSquared > 1e-12) v.Normalize();
            return v;
        }
    }
}
