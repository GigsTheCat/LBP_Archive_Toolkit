using System;
using System.Collections.Generic;
using System.Linq;

namespace LbpArchiveToolkit.Utils
{
    public readonly record struct MaterialAnimKey(float X, float Y, float Z, float W);

    public sealed record MaterialParamAnim(
        string Name,
        byte ComponentsAnimated,
        MaterialAnimKey BaseValue,
        MaterialAnimKey[] Keys)
    {
        public bool HasKeyframes => Keys.Length > 1;

        public MaterialAnimKey Sample(double frameIndex)
        {
            if (Keys.Length == 0) return BaseValue;
            if (Keys.Length == 1) return Keys[0];

            double wrapped = frameIndex % Keys.Length;
            if (wrapped < 0) wrapped += Keys.Length;
            int i0 = (int)wrapped;
            int i1 = (i0 + 1) % Keys.Length;
            float t = (float)(wrapped - i0);
            var a = Keys[i0];
            var b = Keys[i1];
            return new MaterialAnimKey(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t);
        }
    }

    public sealed record MaterialTextureBoxInfo(
        int TextureUnit,
        int Channel,
        float ScaleX,
        float ScaleY,
        float OffsetX,
        float OffsetY,
        MaterialParamAnim? Anim1,
        MaterialParamAnim? Anim2)
    {
        public bool HasUvAnimation =>
            (Anim1?.HasKeyframes == true) || (Anim2?.HasKeyframes == true);
    }

    public readonly record struct MaterialAnimSample(
        bool HasUv,
        double ViewportX,
        double ViewportY,
        double ViewportW,
        double ViewportH,
        bool HasColor,
        byte ColorR,
        byte ColorG,
        byte ColorB);

    /// <summary>
    /// Parser for LittleBigPlanet RGfxMaterial (.gmat / GMT) resources, ported from cwlib's
    /// RGfxMaterial.java, MaterialBox.java, MaterialWire.java, and MaterialParameterAnimation.java.
    /// Ignores compiled platform shaders and extracts diffuse textures plus parameter animations
    /// (UV scroll/scale and color pulse) for WPF rendering.
    /// </summary>
    public sealed class LbpMaterialData
    {
        private const int BoxTypeOutput = 0;
        private const int BoxTypeTextureSample = 1;
        private const int BoxTypeColor = 3;
        private const int BrdfPortOpacity = 1;
        private const int BrdfPortSpecular = 2;
        private const int BrdfPortSelfIllumination = 4;
        private const int BrdfPortReflect = 6;
        private const int GfxFlagSpecular = 0x40;
        private const double DefaultFramesPerSecond = 24.0;

        public int Flags { get; init; }
        public float AlphaTestLevel { get; init; } = 0.5f;
        public byte AlphaLayer { get; init; }
        public byte AlphaMode { get; init; }
        public float BumpLevel { get; init; } = 0.2f;
        public float CosinePower { get; init; } = 1.0f;
        public float ReflectionBlur { get; init; } = 1.0f;
        public float RefractiveIndex { get; init; } = 0.01f;
        public float FresnelFalloffPower { get; init; } = 1.0f;
        public float FresnelMultiplier { get; init; } = 1.0f;
        public float FresnelOffset { get; init; }
        public float FresnelShift { get; init; }
        public bool HasOpacityPort { get; init; }
        public bool HasSpecularPort { get; init; }
        public bool HasSelfIlluminationPort { get; init; }
        public bool HasReflectPort { get; init; }
        public int SpecularTextureSlot { get; init; } = -1;
        public LbpResourceRef?[] Textures { get; init; } = new LbpResourceRef?[8];
        public List<MaterialTextureBoxInfo> TextureBoxes { get; init; } = [];
        public List<MaterialParamAnim> ColorAnimations { get; init; } = [];
        public List<MaterialParamAnim> ParameterAnimations { get; init; } = [];

        public LbpResourceRef? PrimaryTextureRef =>
            Textures.FirstOrDefault(t => t.HasValue);

        public LbpResourceRef? SpecularTextureRef =>
            SpecularTextureSlot >= 0 && SpecularTextureSlot < Textures.Length
                ? Textures[SpecularTextureSlot]
                : null;

        // Avoid turning matte NORMAL_MAP (0x80 | 0x40) fabrics/cardboard shiny by requiring
        // either a wired specular/reflect port, refraction, or tuned gloss parameters.
        public bool IsSpecular =>
            HasSpecularPort ||
            HasReflectPort ||
            RefractiveIndex > 0.25f ||
            ((Flags & GfxFlagSpecular) != 0 && (ReflectionBlur < 0.85f || CosinePower > 2.5f)) ||
            (ReflectionBlur < 0.7f && CosinePower > 4.0f);

        public bool IsReflectiveOrGlassy =>
            HasReflectPort ||
            RefractiveIndex > 0.25f ||
            (ReflectionBlur < 0.35f && CosinePower >= 8.0f);

        public double ComputeSpecularPower()
        {
            if (!float.IsFinite(CosinePower) || CosinePower <= 0f)
                return IsReflectiveOrGlassy ? 48.0 : 20.0;

            double fromBlur = IsReflectiveOrGlassy ? (1.0 - Math.Clamp(ReflectionBlur, 0f, 1f)) * 40.0 : 0.0;
            return Math.Clamp(Math.Max(CosinePower * 1.1, 14.0 + fromBlur), 8.0, 96.0);
        }

        public double ComputeSpecularIntensity()
        {
            if (!IsSpecular) return 0.0;

            double gloss = 1.0 - Math.Clamp(float.IsFinite(ReflectionBlur) ? ReflectionBlur : 1.0f, 0f, 1f);
            double iorBoost = RefractiveIndex > 0.25f ? Math.Clamp((RefractiveIndex - 0.25) * 0.28, 0.0, 0.35) : 0.0;
            double reflectBoost = HasReflectPort ? 0.30 : 0.0;
            double specBoost = HasSpecularPort ? 0.18 : 0.0;
            return Math.Clamp(0.28 + gloss * 0.48 + iorBoost + reflectBoost + specBoost, 0.25, 1.0);
        }

        public double ComputeReflectiveSheen()
        {
            if (!IsReflectiveOrGlassy) return 0.0;
            double gloss = 1.0 - Math.Clamp(float.IsFinite(ReflectionBlur) ? ReflectionBlur : 1.0f, 0f, 1f);
            double iorBoost = RefractiveIndex > 0.25f ? Math.Clamp(RefractiveIndex * 0.06, 0.0, 0.12) : 0.0;
            double fresnelBoost = Math.Clamp(FresnelMultiplier, 0f, 2f) * 0.04;
            return Math.Clamp(0.10 + gloss * 0.14 + iorBoost + fresnelBoost, 0.08, 0.28);
        }

        public int PrimaryTextureSlot =>
            Array.FindIndex(Textures, t => t.HasValue);

        public MaterialTextureBoxInfo? PrimaryAnimatedTextureBox
        {
            get
            {
                int slot = PrimaryTextureSlot;
                if (slot >= 0)
                {
                    var match = TextureBoxes.FirstOrDefault(b => b.TextureUnit == slot && b.HasUvAnimation);
                    if (match != null) return match;
                }
                return TextureBoxes.FirstOrDefault(b => b.HasUvAnimation);
            }
        }

        public bool HasUvAnimation => PrimaryAnimatedTextureBox != null;
        public bool HasColorAnimation => ColorAnimations.Any(a => a.HasKeyframes);
        public bool HasAnimation => HasUvAnimation || HasColorAnimation;

        public MaterialAnimSample SampleAnimation(double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            double frame = timeSeconds * DefaultFramesPerSecond;

            bool hasUv = false;
            double vx = 0, vy = 0, vw = 1, vh = 1;
            var uvBox = PrimaryAnimatedTextureBox;
            if (uvBox != null)
            {
                float sx = uvBox.ScaleX;
                float sy = uvBox.ScaleY;
                float ox = uvBox.OffsetX;
                float oy = uvBox.OffsetY;

                var anim = uvBox.Anim1?.HasKeyframes == true ? uvBox.Anim1 : uvBox.Anim2;
                if (anim != null)
                {
                    var sampled = anim.Sample(frame);
                    byte mask = anim.ComponentsAnimated;
                    if ((mask & 1) != 0) sx = sampled.X;
                    if ((mask & 2) != 0) sy = sampled.Y;
                    if ((mask & 4) != 0) ox = sampled.Z;
                    if ((mask & 8) != 0) oy = sampled.W;
                }

                // Combine the box's local UV scale with PMaterialOverride's planet-layer UV scale
                // (e.g. 10x10 tiling on earth2) instead of replacing the override scale.
                float boxSx = float.IsFinite(sx) && Math.Abs(sx) > 0.01f ? Math.Abs(sx) : 1.0f;
                float boxSy = float.IsFinite(sy) && Math.Abs(sy) > 0.01f ? Math.Abs(sy) : 1.0f;
                float ovSx = float.IsFinite(overrideUvScaleX) && Math.Abs(overrideUvScaleX) > 0.01f ? Math.Abs(overrideUvScaleX) : 1.0f;
                float ovSy = float.IsFinite(overrideUvScaleY) && Math.Abs(overrideUvScaleY) > 0.01f ? Math.Abs(overrideUvScaleY) : 1.0f;

                vw = Math.Clamp(1.0 / (boxSx * ovSx), 0.005, 10.0);
                vh = Math.Clamp(1.0 / (boxSy * ovSy), 0.005, 10.0);

                // Scale normalized tile offsets by viewport tile size so scrolling matches tiling density.
                double offX = float.IsFinite(ox) ? ox : 0.0;
                double offY = float.IsFinite(oy) ? oy : 0.0;
                vx = -((offX % 1.0 + 1.0) % 1.0) * vw;
                vy = -((offY % 1.0 + 1.0) % 1.0) * vh;
                hasUv = true;
            }

            bool hasColor = false;
            byte cr = 0, cg = 0, cb = 0;
            var colorAnim = ColorAnimations.FirstOrDefault(a => a.HasKeyframes);
            if (colorAnim != null)
            {
                var sampled = colorAnim.Sample(frame);
                cr = ToByte(sampled.X);
                cg = ToByte(sampled.Y);
                cb = ToByte(sampled.Z);
                hasColor = true;
            }

            return new MaterialAnimSample(hasUv, vx, vy, vw, vh, hasColor, cr, cg, cb);
        }

        private static byte ToByte(float v) =>
            (byte)Math.Clamp((int)Math.Round((float.IsFinite(v) ? v : 0f) * 255f), 0, 255);

        public static LbpMaterialData? TryParse(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParse(container);
        }

        public static LbpMaterialData? TryParse(LbpResourceContainer container)
        {
            try
            {
                var r = new LbpBinaryReader(container.Data, container.CompressionFlags);
                int version = container.Version;
                int subVersion = container.RevisionHead >> 16;

                int flags = r.ReadI32();
                float alphaTestLevel = r.ReadF32();
                byte alphaLayer = r.ReadByte();
                byte alphaMode = version >= 0x2fa ? r.ReadByte() : (byte)0;
                _ = r.ReadByte(); // shadowCastMode
                float bumpLevel = r.ReadF32();
                float cosinePower = r.ReadF32();
                float reflectionBlur = r.ReadF32();
                float refractiveIndex = r.ReadF32();

                float fresnelFalloff = 1.0f, fresnelMult = 1.0f, fresnelOffset = 0.0f, fresnelShift = 0.0f;
                if (subVersion >= 0x13a) // FRESNEL
                {
                    fresnelFalloff = r.ReadF32();
                    fresnelMult = r.ReadF32();
                    fresnelOffset = r.ReadF32();
                    fresnelShift = r.ReadF32();
                    if (subVersion >= 0x16b) // FUZZ
                    {
                        _ = r.ReadByte(); // fuzzLengthAndRefractiveFlag
                        if (subVersion >= 0x17c) // FUZZ_LIGHTING
                        {
                            r.Position += 6; // translucencyDensity, fuzzSwirlAngle/Amp, fuzzLightingBias/Scale, iridesenceRoughness
                        }
                    }
                }

                int sourceOffsets = GetBlobOffsetCount(version, container.BranchId, container.BranchRevision, flags);
                for (int i = 0; i < sourceOffsets; i++)
                    _ = r.ReadI32(); // blobOffsets

                _ = r.ReadByteArray(); // ps3BinaryCode

                var textures = new LbpResourceRef?[8];
                for (int i = 0; i < 8; i++)
                    textures[i] = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture);

                var textureBoxes = new List<MaterialTextureBoxInfo>();
                var colorAnimations = new List<MaterialParamAnim>();
                var parameterAnimations = new List<MaterialParamAnim>();
                bool hasOpacityPort = false;
                bool hasSpecularPort = false;
                bool hasSelfIlluminationPort = false;
                bool hasReflectPort = false;
                int specularTextureSlot = -1;

                // Parse node graph and parameter animations best-effort so static textures stay
                // intact even if an exotic material revision diverges after the texture slots.
                try
                {
                    bool isVita = container.BranchId == 0x4431;
                    SkipEnumArray(r); // wrapS
                    SkipEnumArray(r); // wrapT

                    int boxCount = r.ReadI32();
                    if (boxCount >= 0 && boxCount <= 512)
                    {
                        var boxTypes = new int[boxCount];
                        var boxTexUnits = new int[boxCount];
                        Array.Fill(boxTexUnits, -1);

                        Span<int> prm = stackalloc int[8];
                        for (int i = 0; i < boxCount; i++)
                        {
                            prm.Clear();
                            int boxType = r.ReadI32();
                            boxTypes[i] = boxType;
                            if (version < 0x2a4)
                            {
                                for (int p = 0; p < 6; p++) prm[p] = r.ReadI32();
                            }
                            else
                            {
                                _ = r.ReadI32(); // PARAMETER_COUNT (8)
                                for (int p = 0; p < 8; p++) prm[p] = r.ReadI32();
                            }

                            if (isVita && boxType == BoxTypeTextureSample)
                                prm[4] = (prm[4] >> 8) & 0xFF;

                            _ = r.ReadF32(); // x
                            _ = r.ReadF32(); // y
                            _ = r.ReadF32(); // w
                            _ = r.ReadF32(); // h

                            int subType = version > 0x2a3 ? r.ReadI32() : 0;
                            MaterialParamAnim? anim1 = version > 0x2a1 ? ReadParamAnimation(r) : null;
                            MaterialParamAnim? anim2 = version > 0x2a3 ? ReadParamAnimation(r) : null;

                            if (boxType == BoxTypeTextureSample)
                            {
                                boxTexUnits[i] = prm[5];
                                float sx, sy, ox, oy;
                                if (subType == 0)
                                {
                                    sx = BitConverter.Int32BitsToSingle(prm[0]);
                                    sy = BitConverter.Int32BitsToSingle(prm[1]);
                                    ox = BitConverter.Int32BitsToSingle(prm[2]);
                                    oy = BitConverter.Int32BitsToSingle(prm[3]);
                                }
                                else
                                {
                                    float c0x = BitConverter.Int32BitsToSingle(prm[0]);
                                    float c0y = BitConverter.Int32BitsToSingle(prm[1]);
                                    float c1x = BitConverter.Int32BitsToSingle(prm[3]);
                                    float c1y = BitConverter.Int32BitsToSingle(prm[6]);
                                    sx = MathF.Sqrt(c0x * c0x + c0y * c0y);
                                    sy = MathF.Sqrt(c1x * c1x + c1y * c1y);
                                    ox = BitConverter.Int32BitsToSingle(prm[2]);
                                    oy = BitConverter.Int32BitsToSingle(prm[7]);
                                }

                                textureBoxes.Add(new MaterialTextureBoxInfo(
                                    TextureUnit: prm[5],
                                    Channel: prm[4],
                                    ScaleX: sx,
                                    ScaleY: sy,
                                    OffsetX: ox,
                                    OffsetY: oy,
                                    Anim1: anim1,
                                    Anim2: anim2));
                            }
                            else if (boxType == BoxTypeColor)
                            {
                                if (anim1?.HasKeyframes == true) colorAnimations.Add(anim1);
                                if (anim2?.HasKeyframes == true) colorAnimations.Add(anim2);
                            }
                        }

                        int wireCount = r.ReadI32();
                        if (wireCount >= 0 && wireCount <= 2048)
                        {
                            for (int i = 0; i < wireCount; i++)
                            {
                                int boxFrom = r.ReadS32();
                                int boxTo = r.ReadS32();
                                _ = r.ReadByte(); // portFrom
                                byte portTo = r.ReadByte();
                                r.Position += 5;  // swizzle[5]

                                if (boxTo >= 0 && boxTo < boxCount && boxTypes[boxTo] == BoxTypeOutput)
                                {
                                    switch (portTo)
                                    {
                                        case BrdfPortOpacity: hasOpacityPort = true; break;
                                        case BrdfPortSpecular:
                                            hasSpecularPort = true;
                                            if (boxFrom >= 0 && boxFrom < boxCount && boxTexUnits[boxFrom] >= 0)
                                                specularTextureSlot = boxTexUnits[boxFrom];
                                            break;
                                        case BrdfPortSelfIllumination: hasSelfIlluminationPort = true; break;
                                        case BrdfPortReflect: hasReflectPort = true; break;
                                    }
                                }
                            }

                            if (version >= 0x15b)
                                _ = r.ReadI32(); // soundEnum

                            if (version >= 0x2a2 && r.CanRead(1))
                            {
                                int animCount = r.ReadI32();
                                if (animCount >= 0 && animCount <= 128)
                                {
                                    for (int i = 0; i < animCount; i++)
                                    {
                                        var pa = ReadParamAnimation(r);
                                        if (pa != null) parameterAnimations.Add(pa);
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Keep textures parsed above; graph/animations are optional.
                }

                return new LbpMaterialData
                {
                    Flags = flags,
                    AlphaTestLevel = alphaTestLevel,
                    AlphaLayer = alphaLayer,
                    AlphaMode = alphaMode,
                    BumpLevel = bumpLevel,
                    CosinePower = cosinePower,
                    ReflectionBlur = reflectionBlur,
                    RefractiveIndex = refractiveIndex,
                    FresnelFalloffPower = fresnelFalloff,
                    FresnelMultiplier = fresnelMult,
                    FresnelOffset = fresnelOffset,
                    FresnelShift = fresnelShift,
                    HasOpacityPort = hasOpacityPort,
                    HasSpecularPort = hasSpecularPort,
                    HasSelfIlluminationPort = hasSelfIlluminationPort,
                    HasReflectPort = hasReflectPort,
                    SpecularTextureSlot = specularTextureSlot,
                    Textures = textures,
                    TextureBoxes = textureBoxes,
                    ColorAnimations = colorAnimations,
                    ParameterAnimations = parameterAnimations
                };
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpMaterialData.TryParse", ex);
                // Fall back to declared TEXTURE dependencies so exotic material revisions still texture cleanly.
                var fallbackDeps = container.Dependencies
                    .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeTexture)
                    .Take(8)
                    .ToList();
                if (fallbackDeps.Count == 0) return null;

                var textures = new LbpResourceRef?[8];
                for (int i = 0; i < fallbackDeps.Count; i++)
                    textures[i] = fallbackDeps[i];

                return new LbpMaterialData { Textures = textures };
            }
        }

        private static void SkipEnumArray(LbpBinaryReader r)
        {
            int count = r.ReadI32();
            if (count < 0 || !r.CanRead(count))
                throw new InvalidOperationException($"Invalid enum array count: {count}");
            r.Position += count;
        }

        private static MaterialParamAnim? ReadParamAnimation(LbpBinaryReader r)
        {
            float bx = r.ReadF32();
            float by = r.ReadF32();
            float bz = r.ReadF32();
            float bw = r.ReadF32();
            var baseVal = new MaterialAnimKey(bx, by, bz, bw);

            float[] components = r.ReadFloatArray();
            int nameLen = r.ReadI32();
            string name = nameLen > 0 ? r.ReadFixedString(nameLen) : string.Empty;
            byte mask = r.ReadByte();

            int activeCount = ((mask & 1) != 0 ? 1 : 0) +
                              ((mask & 2) != 0 ? 1 : 0) +
                              ((mask & 4) != 0 ? 1 : 0) +
                              ((mask & 8) != 0 ? 1 : 0);

            if (components.Length == 0 || activeCount == 0 || components.Length % activeCount != 0)
                return new MaterialParamAnim(name, mask, baseVal, []);

            int numKeys = components.Length / activeCount;
            if (numKeys > 4096)
                return new MaterialParamAnim(name, mask, baseVal, []);

            var keys = new MaterialAnimKey[numKeys];
            for (int i = 0; i < numKeys; i++) keys[i] = baseVal;

            int offset = 0;
            for (int c = 0; c < 4; c++)
            {
                if ((mask & (1 << c)) == 0) continue;
                for (int i = 0; i < numKeys; i++)
                {
                    float v = components[offset++];
                    var k = keys[i];
                    keys[i] = c switch
                    {
                        0 => k with { X = v },
                        1 => k with { Y = v },
                        2 => k with { Z = v },
                        _ => k with { W = v }
                    };
                }
            }

            return new MaterialParamAnim(name, mask, baseVal, keys);
        }

        private static int GetBlobOffsetCount(int version, short branchId, short branchRevision, int flags)
        {
            int sourceOffsets = 0xC;
            if ((flags & 0x10000) != 0)
                sourceOffsets = 0x18;

            bool isVitaD1 = branchId == 0x4431 && branchRevision >= 0x10;
            if (version < 0x3c1 || !isVitaD1)
                sourceOffsets = 0xA;
            if (version < 0x393)
                sourceOffsets = 0x8;
            if (version < 0x34f)
                sourceOffsets = 0x4;

            bool isLeerdammer = branchId == 0x4C44 && branchRevision >= 0x13;
            if (version < 0x2d0 && !isLeerdammer)
                sourceOffsets = 0x3;

            return sourceOffsets;
        }
    }
}
