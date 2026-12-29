using System;
using System.Collections.Generic;
using System.Numerics;

namespace LbpArchiveToolkit.Utils
{
    public readonly record struct LbpAnimBone(int AnimHash, sbyte Parent, sbyte FirstChild, sbyte NextSibling);

    /// <summary>
    /// Minimal read-only parser and evaluator for LittleBigPlanet RAnimation (.anim / ANM) resources,
    /// ported directly from cwlib's <c>RAnimation.java</c> and <c>PRenderMesh.calculateBoneTransform</c>.
    /// </summary>
    public sealed class LbpAnimationData
    {
        public int SourceVersion { get; init; }
        public byte SourceCompressionFlags { get; init; }
        public LbpAnimBone[] Bones { get; init; } = [];
        public short NumFrames { get; init; }
        public short Fps { get; init; } = 24;
        public short LoopStart { get; init; }
        public byte MorphCount { get; init; }

        public byte[] RotBonesAnimated { get; init; } = [];
        public byte[] PosBonesAnimated { get; init; } = [];
        public byte[] ScaledBonesAnimated { get; init; } = [];

        public Vector4[] PackedRotation { get; init; } = [];
        public Vector4[] PackedPosition { get; init; } = [];
        public Vector4[] PackedScale { get; init; } = [];

        // Lazily expanded per-frame caches for fast runtime evaluation.
        private FramePose[]? _cachedFrames;
        private Dictionary<int, int>? _boneIndexByHash;

        private readonly struct FramePose(Quaternion[] rot, Vector3[] pos, Vector3[] scale)
        {
            public readonly Quaternion[] Rot = rot;
            public readonly Vector3[] Pos = pos;
            public readonly Vector3[] Scale = scale;
        }

        public bool HasValidAnimation =>
            Bones.Length > 0 && NumFrames > 1 && Fps > 0 &&
            PackedRotation.Length >= Bones.Length &&
            PackedPosition.Length >= Bones.Length &&
            PackedScale.Length >= Bones.Length;

        public static LbpAnimationData? TryParse(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParse(container);
        }

        public static LbpAnimationData? TryParse(LbpResourceContainer container)
        {
            if (container.Data.Length < 8) return null;
            try
            {
                int version = container.Version;
                var r = new LbpBinaryReader(container.Data, container.CompressionFlags);

                if (version < 0x378)
                    return ParseLegacy(r, version, container.CompressionFlags);

                short numFrames = r.ReadI16();
                short fps = r.ReadI16();
                short loopStart = r.ReadI16();
                byte morphCount = r.ReadByte();
                if (numFrames <= 0 || numFrames > 10000 || fps <= 0 || fps > 240)
                    return null;

                int boneCount = r.ReadByte();
                int rotAnims = r.ReadByte();
                int posAnims = r.ReadByte();
                int scaleAnims = r.ReadByte();
                int morphAnims = r.ReadByte();
                int locatorKeys = r.ReadU16();

                if (version > 0x38b)
                {
                    _ = r.ReadV4(); // posOffset
                    _ = r.ReadV4(); // posScale
                    if (version > 0x3b1)
                        _ = r.ReadByte(); // fat
                }

                byte[] animData = r.ReadByteArray();
                if (animData.Length == 0 || boneCount <= 0)
                    return null;

                var s = new LbpBinaryReader(animData, 0);
                var bones = new LbpAnimBone[boneCount];
                for (int i = 0; i < boneCount; i++)
                {
                    int hash = s.ReadI32();
                    sbyte parent = unchecked((sbyte)s.ReadByte());
                    sbyte firstChild = unchecked((sbyte)s.ReadByte());
                    sbyte nextSibling = unchecked((sbyte)s.ReadByte());
                    _ = s.ReadByte(); // padding
                    bones[i] = new LbpAnimBone(hash, parent, firstChild, nextSibling);
                }

                if (locatorKeys != 0)
                    s.Position += 4 * locatorKeys;

                byte[] rotBones = s.ReadBytes(rotAnims);
                byte[] posBones = s.ReadBytes(posAnims);
                byte[] scaleBones = s.ReadBytes(scaleAnims);
                _ = s.ReadBytes(morphAnims);

                if ((s.Position & 1) != 0)
                    _ = s.ReadByte(); // alignment

                int rotCount = boneCount + rotAnims * (numFrames - 1);
                int posCount = boneCount + posAnims * (numFrames - 1);
                int scaleCount = boneCount + scaleAnims * (numFrames - 1);

                var packedRot = new Vector4[rotCount];
                for (int i = 0; i < rotCount; i++)
                {
                    short xrot = s.ReadI16();
                    bool negW = (xrot & 1) != 0;
                    xrot = (short)(xrot & ~1);

                    float x = (float)xrot / 0x7FFF;
                    float y = (float)s.ReadI16() / 0x7FFF;
                    float z = (float)s.ReadI16() / 0x7FFF;
                    float wSq = Math.Max(0f, 1f - (x * x + y * y + z * z));
                    float w = MathF.Sqrt(wSq);
                    packedRot[i] = new Vector4(x, y, z, negW ? -w : w);
                }

                var packedPos = new Vector4[posCount];
                for (int i = 0; i < posCount; i++)
                    packedPos[i] = new Vector4(s.ReadF16(), s.ReadF16(), s.ReadF16(), 1f);

                var packedScale = new Vector4[scaleCount];
                for (int i = 0; i < scaleCount; i++)
                    packedScale[i] = new Vector4(s.ReadF16(), s.ReadF16(), s.ReadF16(), 1f);

                return new LbpAnimationData
                {
                    SourceVersion = version,
                    SourceCompressionFlags = container.CompressionFlags,
                    Bones = bones,
                    NumFrames = numFrames,
                    Fps = fps,
                    LoopStart = Math.Clamp(loopStart, (short)0, (short)Math.Max(0, numFrames - 1)),
                    MorphCount = morphCount,
                    RotBonesAnimated = rotBones,
                    PosBonesAnimated = posBones,
                    ScaledBonesAnimated = scaleBones,
                    PackedRotation = packedRot,
                    PackedPosition = packedPos,
                    PackedScale = packedScale
                };
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpAnimationData.TryParse", ex);
                return null;
            }
        }

        private static LbpAnimationData? ParseLegacy(LbpBinaryReader r, int version, byte compressionFlags)
        {
            int boneCount = r.ReadI32();
            if (boneCount <= 0 || boneCount > 256) return null;
            var bones = new LbpAnimBone[boneCount];
            for (int i = 0; i < boneCount; i++)
            {
                int hash = r.ReadI32();
                sbyte parent = unchecked((sbyte)r.ReadS32());
                sbyte firstChild = unchecked((sbyte)r.ReadS32());
                sbyte nextSibling = unchecked((sbyte)r.ReadS32());
                bones[i] = new LbpAnimBone(hash, parent, firstChild, nextSibling);
            }

            short numFrames = (short)r.ReadI32();
            short fps = (short)r.ReadI32();
            byte morphCount = (byte)r.ReadI32();
            if (numFrames <= 0 || numFrames > 10000 || fps <= 0 || fps > 240)
                return null;

            byte[] ReadBoneList()
            {
                int n = r.ReadI32();
                if (n < 0 || n > 256) throw new InvalidOperationException("Invalid legacy animated bone count.");
                var arr = new byte[n];
                for (int i = 0; i < n; i++) arr[i] = unchecked((byte)r.ReadI16());
                return arr;
            }

            Vector4[] ReadV4Array()
            {
                int n = r.ReadI32();
                if (n < 0 || n > 1_000_000) throw new InvalidOperationException("Invalid legacy animation key count.");
                var arr = new Vector4[n];
                for (int i = 0; i < n; i++)
                    arr[i] = new Vector4(r.ReadF32(), r.ReadF32(), r.ReadF32(), r.ReadF32());
                return arr;
            }

            var rotBones = ReadBoneList();
            var posBones = ReadBoneList();
            var scaleBones = ReadBoneList();
            _ = ReadBoneList(); // morphsAnimated

            var packedRot = ReadV4Array();
            var packedPos = ReadV4Array();
            var packedScale = ReadV4Array();

            return new LbpAnimationData
            {
                SourceVersion = version,
                SourceCompressionFlags = compressionFlags,
                Bones = bones,
                NumFrames = numFrames,
                Fps = fps,
                LoopStart = 0,
                MorphCount = morphCount,
                RotBonesAnimated = rotBones,
                PosBonesAnimated = posBones,
                ScaledBonesAnimated = scaleBones,
                PackedRotation = packedRot,
                PackedPosition = packedPos,
                PackedScale = packedScale
            };
        }

        private void EnsureCache()
        {
            if (_cachedFrames != null && _boneIndexByHash != null) return;

            var hashMap = new Dictionary<int, int>(Bones.Length);
            for (int i = 0; i < Bones.Length; i++)
                hashMap.TryAdd(Bones[i].AnimHash, i);
            _boneIndexByHash = hashMap;

            int boneCount = Bones.Length;
            var frames = new FramePose[NumFrames];
            for (int f = 0; f < NumFrames; f++)
            {
                var rot = new Quaternion[boneCount];
                var pos = new Vector3[boneCount];
                var scale = new Vector3[boneCount];

                for (int b = 0; b < boneCount; b++)
                {
                    var rv = PackedRotation[b];
                    var q = new Quaternion(
                        float.IsFinite(rv.X) ? rv.X : 0f,
                        float.IsFinite(rv.Y) ? rv.Y : 0f,
                        float.IsFinite(rv.Z) ? rv.Z : 0f,
                        float.IsFinite(rv.W) ? rv.W : 1f);
                    rot[b] = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
                    var pv = PackedPosition[b];
                    pos[b] = new Vector3(
                        float.IsFinite(pv.X) ? pv.X : 0f,
                        float.IsFinite(pv.Y) ? pv.Y : 0f,
                        float.IsFinite(pv.Z) ? pv.Z : 0f);
                    var sv = PackedScale[b];
                    scale[b] = new Vector3(
                        float.IsFinite(sv.X) ? sv.X : 1f,
                        float.IsFinite(sv.Y) ? sv.Y : 1f,
                        float.IsFinite(sv.Z) ? sv.Z : 1f);
                }

                if (f > 0)
                {
                    int rOff = RotBonesAnimated.Length * (f - 1) + boneCount;
                    for (int i = 0; i < RotBonesAnimated.Length && rOff + i < PackedRotation.Length; i++)
                    {
                        int bi = RotBonesAnimated[i];
                        if ((uint)bi < (uint)boneCount)
                        {
                            var rv = PackedRotation[rOff + i];
                            var q = new Quaternion(rv.X, rv.Y, rv.Z, rv.W);
                            rot[bi] = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
                        }
                    }
                    int pOff = PosBonesAnimated.Length * (f - 1) + boneCount;
                    for (int i = 0; i < PosBonesAnimated.Length && pOff + i < PackedPosition.Length; i++)
                    {
                        int bi = PosBonesAnimated[i];
                        if ((uint)bi < (uint)boneCount)
                        {
                            var pv = PackedPosition[pOff + i];
                            pos[bi] = new Vector3(pv.X, pv.Y, pv.Z);
                        }
                    }
                    int sOff = ScaledBonesAnimated.Length * (f - 1) + boneCount;
                    for (int i = 0; i < ScaledBonesAnimated.Length && sOff + i < PackedScale.Length; i++)
                    {
                        int bi = ScaledBonesAnimated[i];
                        if ((uint)bi < (uint)boneCount)
                        {
                            var sv = PackedScale[sOff + i];
                            scale[bi] = new Vector3(sv.X, sv.Y, sv.Z);
                        }
                    }
                }

                frames[f] = new FramePose(rot, pos, scale);
            }
            _cachedFrames = frames;
        }

        private int GetLoopedFrame(int frame, bool looped)
        {
            if (looped)
            {
                int span = Math.Max(1, NumFrames - LoopStart);
                int nf = (frame - LoopStart) % span;
                if (nf < 0) nf += span;
                return LoopStart + nf;
            }
            return Math.Clamp(frame, 0, NumFrames - 1);
        }

        public bool HasAnyMatchingBone(LbpMeshBone[] meshBones)
        {
            if (Bones.Length == 0 || meshBones.Length == 0) return false;
            EnsureCache();
            var hashMap = _boneIndexByHash!;
            for (int i = 0; i < meshBones.Length; i++)
            {
                if (meshBones[i].AnimHash == 0 || hashMap.ContainsKey(meshBones[i].AnimHash))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Evaluates skinning matrices (<c>invSkinPose * globalPose</c>, row-vector convention) for
        /// <paramref name="meshBones"/> at <paramref name="timeSeconds"/>, matching cwlib's
        /// <c>PRenderMesh.calculateBoneTransform</c>. Returns <c>false</c> if any output matrix is non-finite.
        /// </summary>
        public bool EvaluateSkinMatrices(
            LbpMeshBone[] meshBones,
            Matrix4x4[] outSkinMatrices,
            double timeSeconds,
            float animPos = 0f,
            float animSpeed = 1f,
            bool animLoop = true,
            float loopStartNorm = 0f,
            float loopEndNorm = 1f) =>
            EvaluateSkinMatrices(
                meshBones, outSkinMatrices, timeSeconds,
                precomputedSkinPoses: null, precomputedInvSkinPoses: null,
                scratchGlobals: null, scratchComputed: null,
                animPos, animSpeed, animLoop, loopStartNorm, loopEndNorm);

        /// <summary>
        /// Zero-allocation overload accepting pre-converted bone matrices and reusable scratch arrays.
        /// </summary>
        public bool EvaluateSkinMatrices(
            LbpMeshBone[] meshBones,
            Matrix4x4[] outSkinMatrices,
            double timeSeconds,
            Matrix4x4[]? precomputedSkinPoses,
            Matrix4x4[]? precomputedInvSkinPoses,
            Matrix4x4[]? scratchGlobals,
            bool[]? scratchComputed,
            float animPos = 0f,
            float animSpeed = 1f,
            bool animLoop = true,
            float loopStartNorm = 0f,
            float loopEndNorm = 1f)
        {
            if (meshBones.Length == 0 || outSkinMatrices.Length < meshBones.Length)
                return false;

            EnsureCache();
            var frames = _cachedFrames!;
            var hashMap = _boneIndexByHash!;

            float duration = NumFrames / Math.Max(1f, Fps);
            float startN = Math.Clamp(loopStartNorm, 0f, 1f);
            float endN = loopEndNorm > startN + 1e-4f ? Math.Clamp(loopEndNorm, 0f, 1f) : 1f;
            float rangeN = endN - startN;

            float speed = float.IsFinite(animSpeed) ? animSpeed : 1f;
            double rawNorm = animPos + (timeSeconds * speed) / Math.Max(1e-4, duration);
            float posNorm;
            if (animLoop)
            {
                double offset = (rawNorm - startN) % rangeN;
                if (offset < 0) offset += rangeN;
                posNorm = (float)(startN + offset);
            }
            else
            {
                posNorm = Math.Clamp((float)rawNorm, startN, endN);
            }

            float fPos = posNorm * NumFrames;
            int f0 = (int)MathF.Floor(fPos);
            float frac = Math.Clamp(fPos - f0, 0f, 1f);
            int idx0 = GetLoopedFrame(f0, animLoop);
            int idx1 = GetLoopedFrame(f0 + 1, animLoop);

            var pose0 = frames[idx0];
            var pose1 = frames[idx1];

            int rootIdx = 0;
            for (int i = 0; i < meshBones.Length; i++)
            {
                if (meshBones[i].Parent == -1) { rootIdx = i; break; }
            }

            var globals = scratchGlobals != null && scratchGlobals.Length >= meshBones.Length
                ? scratchGlobals
                : new Matrix4x4[meshBones.Length];
            var computed = scratchComputed != null && scratchComputed.Length >= meshBones.Length
                ? scratchComputed
                : new bool[meshBones.Length];
            Array.Clear(computed, 0, meshBones.Length);

            bool hasPreSkin = precomputedSkinPoses != null && precomputedSkinPoses.Length >= meshBones.Length;
            bool hasPreInv = precomputedInvSkinPoses != null && precomputedInvSkinPoses.Length >= meshBones.Length;

            Matrix4x4 GetSkinPose(int idx) => hasPreSkin ? precomputedSkinPoses![idx] : ToMat4(meshBones[idx].SkinPoseMatrix);
            Matrix4x4 GetInvSkinPose(int idx) => hasPreInv ? precomputedInvSkinPoses![idx] : ToMat4(meshBones[idx].InvSkinPoseMatrix);

            Matrix4x4 GetLocal(int bIdx)
            {
                var mb = meshBones[bIdx];
                int animIdx;
                if (mb.AnimHash == 0)
                {
                    animIdx = 0;
                }
                else if (!hashMap.TryGetValue(mb.AnimHash, out animIdx))
                {
                    // Fallback to rest-pose local matrix in authoring space (final output multiplies by invRootSkinPose).
                    if (mb.Parent >= 0 && mb.Parent < meshBones.Length)
                        return GetSkinPose(bIdx) * GetInvSkinPose(mb.Parent);
                    return GetSkinPose(bIdx);
                }

                var pos = Vector3.Lerp(pose0.Pos[animIdx], pose1.Pos[animIdx], frac);
                var scale = Vector3.Lerp(pose0.Scale[animIdx], pose1.Scale[animIdx], frac);
                var rot = Quaternion.Slerp(pose0.Rot[animIdx], pose1.Rot[animIdx], frac);
                return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos);
            }

            Matrix4x4 ComputeGlobal(int bIdx, int depth)
            {
                if (computed[bIdx]) return globals[bIdx];
                if (depth > meshBones.Length)
                {
                    globals[bIdx] = Matrix4x4.Identity;
                    computed[bIdx] = true;
                    return Matrix4x4.Identity;
                }

                var local = GetLocal(bIdx);
                int parent = meshBones[bIdx].Parent;
                Matrix4x4 g;
                if (parent >= 0 && parent < meshBones.Length && parent != bIdx)
                {
                    var pGlobal = Normalize3x3(ComputeGlobal(parent, depth + 1));
                    g = local * pGlobal;
                }
                else
                {
                    g = local;
                }
                globals[bIdx] = g;
                computed[bIdx] = true;
                return g;
            }

            // Transform from authoring space into Thing-local space relative to rootIdx, matching
            // LbpMeshData.ApplySkinning (because RAnimation global poses include the root bone's world TRS).
            var invRootSkinPose = GetInvSkinPose(rootIdx);
            for (int b = 0; b < meshBones.Length; b++)
            {
                var globalPose = ComputeGlobal(b, 0);
                var skin = GetInvSkinPose(b) * globalPose * invRootSkinPose;
                if (!IsFiniteMatrix(skin))
                    return false;
                outSkinMatrices[b] = skin;
            }

            return true;
        }

        private static bool IsFiniteMatrix(Matrix4x4 m) =>
            float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
            float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
            float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
            float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

        private static Matrix4x4 Normalize3x3(Matrix4x4 m)
        {
            var r0 = new Vector3(m.M11, m.M12, m.M13);
            var r1 = new Vector3(m.M21, m.M22, m.M23);
            var r2 = new Vector3(m.M31, m.M32, m.M33);
            if (r0.LengthSquared() > 1e-8f) r0 = Vector3.Normalize(r0);
            if (r1.LengthSquared() > 1e-8f) r1 = Vector3.Normalize(r1);
            if (r2.LengthSquared() > 1e-8f) r2 = Vector3.Normalize(r2);
            return new Matrix4x4(
                r0.X, r0.Y, r0.Z, m.M14,
                r1.X, r1.Y, r1.Z, m.M24,
                r2.X, r2.Y, r2.Z, m.M34,
                m.M41, m.M42, m.M43, m.M44);
        }

        private static Matrix4x4 ToMat4(System.Windows.Media.Media3D.Matrix3D m) => new(
            (float)m.M11, (float)m.M12, (float)m.M13, (float)m.M14,
            (float)m.M21, (float)m.M22, (float)m.M23, (float)m.M24,
            (float)m.M31, (float)m.M32, (float)m.M33, (float)m.M34,
            (float)m.OffsetX, (float)m.OffsetY, (float)m.OffsetZ, (float)m.M44);
    }
}
