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

        /// <summary>
        /// Samples a keyframe curve using stepped frame-hold when the track looks like a discrete
        /// sprite-sheet / LED flipbook (held plateaus combined with abrupt tile jumps), and smooth
        /// linear interpolation otherwise. Also handles closed-loop UV scrolls where the final key
        /// repeats the first key modulo 1.0 (e.g. 33 keys from 0.0 to -1.0 in factory_screen_zzz.gmat)
        /// by wrapping modulo (Keys.Length - 1) so there is zero backward hitch at the loop seam.
        /// </summary>
        public MaterialAnimKey SampleSteppedAware(double frameIndex)
        {
            if (Keys.Length == 0) return BaseValue;
            if (Keys.Length == 1) return Keys[0];

            int period = HasClosedLoopEndpoint() ? Keys.Length - 1 : Keys.Length;
            double wrapped = frameIndex % period;
            if (wrapped < 0) wrapped += period;

            if (IsSteppedFlipbookTrack())
                return Keys[Math.Clamp((int)wrapped, 0, Keys.Length - 1)];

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

        private bool HasClosedLoopEndpoint()
        {
            if (Keys.Length < 3) return false;
            var first = Keys[0];
            var last = Keys[^1];
            bool isUvOffset = (ComponentsAnimated & 0x0C) != 0;

            static bool CloseOrIntWrap(float a, float b, bool allowIntWrap)
            {
                float diff = Math.Abs(b - a);
                if (diff < 1e-3f) return true;
                if (allowIntWrap && diff >= 0.99f && Math.Abs(diff - MathF.Round(diff)) < 1e-2f)
                    return true;
                return false;
            }

            if ((ComponentsAnimated & 1) != 0 && !CloseOrIntWrap(first.X, last.X, false)) return false;
            if ((ComponentsAnimated & 2) != 0 && !CloseOrIntWrap(first.Y, last.Y, false)) return false;
            if ((ComponentsAnimated & 4) != 0 && !CloseOrIntWrap(first.Z, last.Z, isUvOffset)) return false;
            if ((ComponentsAnimated & 8) != 0 && !CloseOrIntWrap(first.W, last.W, isUvOffset)) return false;
            return (ComponentsAnimated & 0x0F) != 0;
        }

        private bool IsSteppedFlipbookTrack()
        {
            if (Keys.Length < 4) return false;
            bool hasFlatStep = false;
            bool hasLargeJump = false;

            for (int i = 0; i < Keys.Length; i++)
            {
                var a = Keys[i];
                var b = Keys[(i + 1) % Keys.Length];
                float dx = Math.Abs(b.X - a.X);
                float dy = Math.Abs(b.Y - a.Y);
                float dz = Math.Abs(b.Z - a.Z);
                float dw = Math.Abs(b.W - a.W);
                float maxDelta = Math.Max(Math.Max(dx, dy), Math.Max(dz, dw));

                if (maxDelta < 1e-4f)
                    hasFlatStep = true;
                else if (maxDelta >= 0.05f)
                    hasLargeJump = true;

                if (hasFlatStep && hasLargeJump)
                    return true;
            }
            return false;
        }
    }

    public enum LbpTextureWrap : byte
    {
        Wrap = 1,
        Mirror = 2,
        ClampToEdge = 3,
        Border = 4,
        Clamp = 5,
        MirrorOnceClampToEdge = 6,
        MirrorOnceBorder = 7,
        MirrorOnceClamp = 8
    }

    public sealed record MaterialTextureBoxInfo(
        int TextureUnit,
        int Channel,
        float ScaleX,
        float ScaleY,
        float OffsetX,
        float OffsetY,
        MaterialParamAnim? Anim1,
        MaterialParamAnim? Anim2,
        int SubType = 0,
        float M00 = 1.0f,
        float M01 = 0.0f,
        float M10 = 0.0f,
        float M11 = 1.0f)
    {
        public bool HasUvAnimation =>
            (Anim1?.HasKeyframes == true) || (Anim2?.HasKeyframes == true);
    }

    public readonly record struct MaterialUvAffine(
        bool HasUv,
        float M00,
        float M01,
        float OffsetX,
        float M10,
        float M11,
        float OffsetY);

    public sealed record MaterialGraphNode(
        int Type,
        int SubType,
        int[] Params,
        bool HasAnimation);

    public sealed record MaterialGraphWire(
        int BoxFrom,
        int BoxTo,
        byte PortFrom,
        byte PortTo,
        string Swizzle);

    public readonly record struct MaterialUvTransformSample(
        bool HasUv,
        float ScaleX,
        float ScaleY,
        float OffsetX,
        float OffsetY,
        bool HasColor,
        byte ColorR,
        byte ColorG,
        byte ColorB,
        float ShearXY = 0.0f,
        float ShearYX = 0.0f);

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
        private const int BoxTypeThingColor = 2;
        private const int BoxTypeColor = 3;
        private const int BoxTypeConstant = 4;
        private const int BoxTypeConstant2 = 5;
        private const int BoxTypeConstant3 = 6;
        private const int BoxTypeConstant4 = 7;
        private const int BoxTypeMultiplyAdd = 9;
        private const int BoxTypeMultiply = 10;
        private const int BoxTypeAdd = 11;
        private const int BoxTypeMix = 12;
        private const int BoxTypeMakeFloat2 = 13;
        private const int BoxTypeMakeFloat3 = 14;
        private const int BoxTypeMakeFloat4 = 15;
        private const int BoxTypeBlend = 16;
        private const int BoxTypeFresnel = 18;
        private const int BoxTypeExponent = 19;
        private const int BrdfPortDiffuse = 0;
        private const int BrdfPortOpacity = 1;
        private const int BrdfPortSpecular = 2;
        private const int BrdfPortBump = 3;
        private const int BrdfPortSelfIllumination = 4;
        private const int BrdfPortRimLight = 5;
        private const int BrdfPortReflect = 6;
        private const int BrdfPortSt7 = 7;
        private const int BrdfPortAniso = 170;
        private const int BrdfPortTrans = 171;
        private const int BrdfPortColorCorrection = 172;
        private const int BrdfPortFuzz = 173;
        private const int BrdfPortBrdfReflectance = 174;
        private const int BrdfPortToonRamp = 175;
        private const int GfxFlagTwoSided = 0x1;
        private const int GfxFlagSpecular = 0x40;
        private const int GfxFlagNormalMap = 0x80;
        private const int GfxFlagReceiveShadows = 0x100;
        private const int GfxFlagReceiveSun = 0x200;
        private const int GfxFlagReceiveSpriteLights = 0x400;
        private const int GfxFlagAlphaClip = 0x800;
        private const double DefaultFramesPerSecond = 24.0;

        public int Flags { get; init; }
        public float AlphaTestLevel { get; init; } = 0.5f;
        public byte AlphaLayer { get; init; }
        public byte AlphaMode { get; init; }
        /// <summary>ShadowCastMode from RGfxMaterial (0 = OFF, 1 = ON, 2 = ALPHA).</summary>
        public byte ShadowCastMode { get; init; } = 1;
        /// <summary>Matches cwlib GfxMaterialFlags.RECEIVE_SHADOWS (0x100). Unset default Flags=0 keeps shadows on for synthetic tests.</summary>
        public bool ReceiveShadows => Flags == 0 || (Flags & GfxFlagReceiveShadows) != 0;
        /// <summary>Matches cwlib GfxMaterialFlags.RECEIVE_SUN (0x200). Unset default Flags=0 keeps sun on for synthetic tests.</summary>
        public bool ReceiveSun => Flags == 0 || (Flags & GfxFlagReceiveSun) != 0;
        /// <summary>Matches cwlib GfxMaterialFlags.RECEIVE_SPRITELIGHTS (0x400). Unset default Flags=0 keeps sprite lights on.</summary>
        public bool ReceiveSpriteLights => Flags == 0 || (Flags & GfxFlagReceiveSpriteLights) != 0;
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
        public bool HasBumpPort { get; init; }
        public bool HasSelfIlluminationPort { get; init; }
        public bool HasRimLightPort { get; init; }
        public bool HasReflectPort { get; init; }
        public bool HasSt7Port { get; init; }
        public bool HasAnisoPort { get; init; }
        public bool HasFuzzPort { get; init; }
        public bool HasColorCorrectionPort { get; init; }
        public bool HasToonRampPort { get; init; }
        public int AnisoTextureSlot { get; init; } = -1;
        public int ColorCorrectionTextureSlot { get; init; } = -1;
        public int ToonRampTextureSlot { get; init; } = -1;
        public LbpResourceRef? AnisoTextureRef =>
            AnisoTextureSlot >= 0 && AnisoTextureSlot < Textures.Length ? Textures[AnisoTextureSlot] : null;
        public LbpResourceRef? ColorCorrectionTextureRef =>
            ColorCorrectionTextureSlot >= 0 && ColorCorrectionTextureSlot < Textures.Length ? Textures[ColorCorrectionTextureSlot] : null;
        public LbpResourceRef? ToonRampTextureRef =>
            ToonRampTextureSlot >= 0 && ToonRampTextureSlot < Textures.Length ? Textures[ToonRampTextureSlot] : null;
        /// <summary>Constant linear RGB color wired into BrdfPort.UNKNOWN (ST7: color += ambcol * ST7).</summary>
        public PlanetColorRgba? St7Color { get; init; }
        /// <summary>True when a FRESNEL node is wired into ST7 (e.g. LBP2 proc_frost.gmat).</summary>
        public bool St7UsesFresnel { get; init; }
        public float St7FresnelPower { get; init; } = 1.0f;
        public int DiffuseTextureSlot { get; init; } = -1;
        /// <summary>True when DIFFUSE is a direct MULTIPLY of two textures sampled on distinct UV channels (0 and 1).</summary>
        public bool HasDualUvDiffuseMultiply { get; init; }
        public int Diffuse2TextureSlot { get; init; } = -1;
        public int Diffuse2UvChannel { get; init; }
        public int OpacityTextureSlot { get; init; } = -1;
        public int SpecularTextureSlot { get; init; } = -1;
        public int NormalTextureSlot { get; init; } = -1;
        public int Normal2TextureSlot { get; init; } = -1;
        public int SelfIlluminationTextureSlot { get; init; } = -1;
        public int SelfIlluminationMaskTextureSlot { get; init; } = -1;
        public int ReflectTextureSlot { get; init; } = -1;
        /// <summary>Explicit channel swizzle on the OPACITY wire (0=R, 1=G, 2=B, 3=A), or -1 when unswizzled.</summary>
        public int OpacityChannel { get; init; } = -1;
        /// <summary>Static opacity scalar when OPACITY is wired to a constant COLOR/CONSTANT/MIX node with no texture.</summary>
        public float? OpacityConstant { get; init; }
        /// <summary>Constant linear RGB tint wired into the SPECULAR port (e.g. colored metallic bells).</summary>
        public PlanetColorRgba? SpecularColorTint { get; init; }
        /// <summary>Static MIX/MULTIPLY attenuation factor applied to the REFLECT texture (1.0 when unwired/direct).</summary>
        public float ReflectMixWeight { get; init; } = 1.0f;
        /// <summary>Static linear RGB tint multiplied into the REFLECT port (e.g. colored reflections).</summary>
        public PlanetColorRgba? ReflectColorTint { get; init; }
        /// <summary>True when REFLECT multiplies by THING_COLOR (e.g. dcc_proc_window.gmat).</summary>
        public bool ReflectUsesThingColor { get; init; }
        public PlanetColorRgba? DiffuseColorTint { get; init; }
        public bool UsesThingColor { get; init; }
        public PlanetColorRgba? EmissiveColorTint { get; init; }
        public bool EmissiveUsesThingColor { get; init; }
        /// <summary>Additive Fresnel glow color wired into SELF_ILLUM (e.g. dcc_proc_lava.gmat: FRESNEL(0.05) * yellow-orange).</summary>
        public PlanetColorRgba? EmissiveFresnelColor { get; init; }
        /// <summary>Exponent for additive Fresnel glow in SELF_ILLUM (0 when unused).</summary>
        public float EmissiveFresnelPower { get; init; }
        public MaterialGraphNode[] GraphNodes { get; init; } = [];
        public MaterialGraphWire[] GraphWires { get; init; } = [];
        public int DiffuseOutputBox { get; init; } = -1;
        public bool HasComplexDiffuseGraph { get; init; }
        public int[] DiffuseTextureSlots { get; init; } = [];
        public LbpResourceRef?[] Textures { get; init; } = new LbpResourceRef?[8];
        public byte[] WrapS { get; init; } = [];
        public byte[] WrapT { get; init; } = [];
        public List<MaterialTextureBoxInfo> TextureBoxes { get; init; } = [];
        public List<MaterialParamAnim> ColorAnimations { get; init; } = [];
        public bool IsDiffuseColorAnimated { get; init; }
        public bool IsEmissiveColorAnimated { get; init; }
        /// <summary>True when SELF_ILLUM multiplies an animated mask texture distinct from the diffuse texture (e.g. launchshirt_to.gmat).</summary>
        public bool HasEmissiveMaskAnimation { get; init; }
        public List<MaterialParamAnim> ParameterAnimations { get; init; } = [];

        public LbpTextureWrap GetWrapS(int slot) =>
            slot >= 0 && slot < WrapS.Length && WrapS[slot] is >= 1 and <= 8
                ? (LbpTextureWrap)WrapS[slot]
                : LbpTextureWrap.Wrap;

        public LbpTextureWrap GetWrapT(int slot) =>
            slot >= 0 && slot < WrapT.Length && WrapT[slot] is >= 1 and <= 8
                ? (LbpTextureWrap)WrapT[slot]
                : LbpTextureWrap.Wrap;

        public LbpTextureWrap PrimaryWrapS => GetWrapS(PrimaryTextureSlot);
        public LbpTextureWrap PrimaryWrapT => GetWrapT(PrimaryTextureSlot);
        public LbpTextureWrap OpacityWrapS => OpacityTextureSlot >= 0 ? GetWrapS(OpacityTextureSlot) : PrimaryWrapS;
        public LbpTextureWrap OpacityWrapT => OpacityTextureSlot >= 0 ? GetWrapT(OpacityTextureSlot) : PrimaryWrapT;
        public LbpTextureWrap EmissiveWrapS => SelfIlluminationTextureSlot >= 0 ? GetWrapS(SelfIlluminationTextureSlot) : PrimaryWrapS;
        public LbpTextureWrap EmissiveWrapT => SelfIlluminationTextureSlot >= 0 ? GetWrapT(SelfIlluminationTextureSlot) : PrimaryWrapT;

        public MaterialTextureBoxInfo? EmissiveTextureBox =>
            SelfIlluminationTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == SelfIlluminationTextureSlot) : null;

        public MaterialTextureBoxInfo? EmissiveAnimatedTextureBox =>
            SelfIlluminationTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == SelfIlluminationTextureSlot && b.HasUvAnimation) : null;

        public bool HasEmissiveUvAnimation => EmissiveAnimatedTextureBox != null;

        public LbpTextureWrap EmissiveMaskWrapS => SelfIlluminationMaskTextureSlot >= 0 ? GetWrapS(SelfIlluminationMaskTextureSlot) : EmissiveWrapS;
        public LbpTextureWrap EmissiveMaskWrapT => SelfIlluminationMaskTextureSlot >= 0 ? GetWrapT(SelfIlluminationMaskTextureSlot) : EmissiveWrapT;

        public MaterialTextureBoxInfo? EmissiveMaskTextureBox =>
            SelfIlluminationMaskTextureSlot >= 0
                ? (SelfIlluminationMaskTextureSlot == SelfIlluminationTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == SelfIlluminationMaskTextureSlot)
                    : TextureBoxes.FirstOrDefault(b => b.TextureUnit == SelfIlluminationMaskTextureSlot))
                : null;

        public MaterialTextureBoxInfo? EmissiveMaskAnimatedTextureBox =>
            SelfIlluminationMaskTextureSlot >= 0
                ? (SelfIlluminationMaskTextureSlot == SelfIlluminationTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == SelfIlluminationMaskTextureSlot && b.HasUvAnimation)
                    : TextureBoxes.FirstOrDefault(b => b.TextureUnit == SelfIlluminationMaskTextureSlot && b.HasUvAnimation))
                : null;

        public bool HasEmissiveMaskUvAnimation => EmissiveMaskAnimatedTextureBox != null;

        public LbpResourceRef? EmissiveMaskTextureRef =>
            SelfIlluminationMaskTextureSlot >= 0 && SelfIlluminationMaskTextureSlot < Textures.Length
                ? Textures[SelfIlluminationMaskTextureSlot]
                : null;

        public MaterialTextureBoxInfo? OpacityTextureBox =>
            OpacityTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == OpacityTextureSlot) : null;

        public MaterialTextureBoxInfo? OpacityAnimatedTextureBox =>
            OpacityTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == OpacityTextureSlot && b.HasUvAnimation) : null;

        public bool HasOpacityUvAnimation => OpacityAnimatedTextureBox != null;

        public MaterialTextureBoxInfo? NormalTextureBox =>
            NormalTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == NormalTextureSlot) : null;

        public MaterialTextureBoxInfo? NormalAnimatedTextureBox =>
            NormalTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == NormalTextureSlot && b.HasUvAnimation) : null;

        public bool HasNormalUvAnimation => NormalAnimatedTextureBox != null;

        public LbpTextureWrap NormalWrapS => NormalTextureSlot >= 0 ? GetWrapS(NormalTextureSlot) : PrimaryWrapS;
        public LbpTextureWrap NormalWrapT => NormalTextureSlot >= 0 ? GetWrapT(NormalTextureSlot) : PrimaryWrapT;

        public MaterialTextureBoxInfo? Normal2TextureBox =>
            Normal2TextureSlot >= 0
                ? (Normal2TextureSlot == NormalTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == Normal2TextureSlot)
                    : TextureBoxes.FirstOrDefault(b => b.TextureUnit == Normal2TextureSlot))
                : null;

        public MaterialTextureBoxInfo? Normal2AnimatedTextureBox =>
            Normal2TextureSlot >= 0
                ? (Normal2TextureSlot == NormalTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == Normal2TextureSlot && b.HasUvAnimation)
                    : TextureBoxes.FirstOrDefault(b => b.TextureUnit == Normal2TextureSlot && b.HasUvAnimation))
                : null;

        public bool HasNormal2UvAnimation => Normal2AnimatedTextureBox != null;

        public LbpTextureWrap Normal2WrapS => Normal2TextureSlot >= 0 ? GetWrapS(Normal2TextureSlot) : NormalWrapS;
        public LbpTextureWrap Normal2WrapT => Normal2TextureSlot >= 0 ? GetWrapT(Normal2TextureSlot) : NormalWrapT;

        public MaterialTextureBoxInfo? SpecularTextureBox =>
            SpecularTextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == SpecularTextureSlot) : null;

        public LbpTextureWrap SpecularWrapS => SpecularTextureSlot >= 0 ? GetWrapS(SpecularTextureSlot) : PrimaryWrapS;
        public LbpTextureWrap SpecularWrapT => SpecularTextureSlot >= 0 ? GetWrapT(SpecularTextureSlot) : PrimaryWrapT;

        public MaterialTextureBoxInfo? PrimaryTextureBox
        {
            get
            {
                int slot = PrimaryTextureSlot;
                if (slot >= 0)
                {
                    var match = TextureBoxes.FirstOrDefault(b => b.TextureUnit == slot);
                    if (match != null) return match;
                }
                return DiffuseOutputBox >= 0 ? null : TextureBoxes.FirstOrDefault();
            }
        }

        public MaterialTextureBoxInfo? Diffuse2TextureBox =>
            Diffuse2TextureSlot >= 0 ? TextureBoxes.FirstOrDefault(b => b.TextureUnit == Diffuse2TextureSlot) : null;

        public MaterialTextureBoxInfo? Diffuse2AnimatedTextureBox =>
            Diffuse2TextureSlot >= 0
                ? (Diffuse2TextureSlot == DiffuseTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == Diffuse2TextureSlot && b.HasUvAnimation)
                    : TextureBoxes.FirstOrDefault(b => b.TextureUnit == Diffuse2TextureSlot && b.HasUvAnimation))
                : null;

        public bool HasDiffuse2UvAnimation => Diffuse2AnimatedTextureBox != null;

        public LbpTextureWrap Diffuse2WrapS => Diffuse2TextureSlot >= 0 ? GetWrapS(Diffuse2TextureSlot) : PrimaryWrapS;
        public LbpTextureWrap Diffuse2WrapT => Diffuse2TextureSlot >= 0 ? GetWrapT(Diffuse2TextureSlot) : PrimaryWrapT;

        public bool IsTwoSided => (Flags & GfxFlagTwoSided) != 0;
        public bool IsAlphaClip => (Flags & GfxFlagAlphaClip) != 0;
        public bool IsGlass => AlphaLayer == 0xC0;
        public bool IsAdditiveBlend => AlphaMode is 2 or 3;
        public bool IsAdditiveNoAlpha => AlphaMode == 3;
        public bool IsAlphaBlended => AlphaMode != 0 || IsGlass;
        public bool UsesNormalMap => (Flags & GfxFlagNormalMap) != 0 || HasBumpPort;

        public LbpResourceRef? PrimaryTextureRef =>
            DiffuseTextureSlot >= 0 && DiffuseTextureSlot < Textures.Length && Textures[DiffuseTextureSlot].HasValue
                ? Textures[DiffuseTextureSlot]
                : (DiffuseOutputBox >= 0 ? null : Textures.FirstOrDefault(t => t.HasValue));

        public LbpResourceRef? SpecularTextureRef =>
            SpecularTextureSlot >= 0 && SpecularTextureSlot < Textures.Length
                ? Textures[SpecularTextureSlot]
                : null;

        public LbpResourceRef? NormalTextureRef =>
            NormalTextureSlot >= 0 && NormalTextureSlot < Textures.Length
                ? Textures[NormalTextureSlot]
                : null;

        public LbpResourceRef? Normal2TextureRef =>
            Normal2TextureSlot >= 0 && Normal2TextureSlot < Textures.Length
                ? Textures[Normal2TextureSlot]
                : null;

        public LbpResourceRef? OpacityTextureRef =>
            OpacityTextureSlot >= 0 && OpacityTextureSlot < Textures.Length
                ? Textures[OpacityTextureSlot]
                : null;

        public LbpResourceRef? EmissiveTextureRef =>
            SelfIlluminationTextureSlot >= 0 && SelfIlluminationTextureSlot < Textures.Length
                ? Textures[SelfIlluminationTextureSlot]
                : null;

        public LbpResourceRef? ReflectTextureRef =>
            ReflectTextureSlot >= 0 && ReflectTextureSlot < Textures.Length
                ? Textures[ReflectTextureSlot]
                : null;

        // Match brdf.cg: SPECULAR and REFLECT are separate ports. Do not invent a Phong specular
        // lobe solely from HasReflectPort when neither SPECULAR port nor GfxFlagSpecular is set
        // (e.g. dcc_proc_space.gmat has flags=0x2000 and only wires REFLECT).
        public bool IsSpecular =>
            HasSpecularPort ||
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
                return IsReflectiveOrGlassy ? 48.0 : 22.0;

            // Match cwlib GfxAssembler ENV.COSINE_POWER = material.cosinePower * 22.0f.
            return Math.Clamp(CosinePower * 22.0, 1.0, 256.0);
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
            DiffuseTextureSlot >= 0 && DiffuseTextureSlot < Textures.Length && Textures[DiffuseTextureSlot].HasValue
                ? DiffuseTextureSlot
                : (DiffuseOutputBox >= 0 ? -1 : Array.FindIndex(Textures, t => t.HasValue));

        private object? _cachedColorAnimList;
        private int _cachedColorAnimCount = -1;
        private MaterialParamAnim? _cachedFirstColorAnim;

        private MaterialParamAnim? GetFirstColorAnimation()
        {
            var list = ColorAnimations;
            if (ReferenceEquals(_cachedColorAnimList, list) && _cachedColorAnimCount == list.Count)
                return _cachedFirstColorAnim;

            MaterialParamAnim? found = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].HasKeyframes)
                {
                    found = list[i];
                    break;
                }
            }
            _cachedColorAnimList = list;
            _cachedColorAnimCount = list.Count;
            _cachedFirstColorAnim = found;
            return found;
        }

        private MaterialTextureBoxInfo? FindTextureBox(int slot, bool requireAnim)
        {
            var boxes = TextureBoxes;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                if (b.TextureUnit == slot && (!requireAnim || b.HasUvAnimation))
                    return b;
            }
            return null;
        }

        public MaterialTextureBoxInfo? PrimaryAnimatedTextureBox
        {
            get
            {
                int slot = PrimaryTextureSlot;
                if (slot >= 0)
                {
                    return FindTextureBox(slot, requireAnim: true);
                }
                if (DiffuseOutputBox >= 0) return null;
                var boxes = TextureBoxes;
                for (int i = 0; i < boxes.Count; i++)
                {
                    if (boxes[i].HasUvAnimation) return boxes[i];
                }
                return null;
            }
        }

        public bool HasUvAnimation => PrimaryAnimatedTextureBox != null;
        public bool HasColorAnimation => GetFirstColorAnimation() != null;
        public bool HasAnimation => HasUvAnimation || HasDiffuse2UvAnimation || HasOpacityUvAnimation || HasNormalUvAnimation || HasNormal2UvAnimation || HasEmissiveUvAnimation || HasEmissiveMaskUvAnimation || HasColorAnimation || HasEmissiveMaskAnimation;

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
            var colorAnim = GetFirstColorAnimation();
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

        /// <summary>
        /// Samples GPU UV scale/shear/offset and emissive color pulse following cwlib's GfxAssembler.java
        /// (<c>uv * scale + offset</c> for static subType 0, <c>(uv - anim.zw) * anim.xy</c> for single-anim
        /// subType 0, and full 2x3 row-matrix for subType 1 / dual-anim subType 0).
        /// </summary>
        public MaterialUvTransformSample SampleUvTransform(double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var uvBox = PrimaryAnimatedTextureBox ?? PrimaryTextureBox;
            int wrapSlot = uvBox?.TextureUnit ?? PrimaryTextureSlot;
            var affine = SampleBoxUvAffine(
                uvBox, GetWrapS(wrapSlot), GetWrapT(wrapSlot), timeSeconds, overrideUvScaleX, overrideUvScaleY);

            bool hasColor = false;
            byte cr = 0, cg = 0, cb = 0;
            var colorAnim = GetFirstColorAnimation();
            if (colorAnim != null)
            {
                double fps = colorAnim.Keys.Length <= 3 ? 2.5 : 30.0;
                var sampled = colorAnim.Sample(timeSeconds * fps);
                cr = ToByte(sampled.X);
                cg = ToByte(sampled.Y);
                cb = ToByte(sampled.Z);
                hasColor = true;
            }

            return new MaterialUvTransformSample(
                affine.HasUv, affine.M00, affine.M11, affine.OffsetX, affine.OffsetY,
                hasColor, cr, cg, cb, affine.M01, affine.M10);
        }

        public MaterialUvAffine SampleOpacityUvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var opBox = OpacityAnimatedTextureBox ?? OpacityTextureBox;
            if (opBox != null)
                return SampleBoxUvAffine(opBox, OpacityWrapS, OpacityWrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            var fallback = SampleUvTransform(timeSeconds, overrideUvScaleX, overrideUvScaleY);
            return new MaterialUvAffine(fallback.HasUv, fallback.ScaleX, fallback.ShearXY, fallback.OffsetX, fallback.ShearYX, fallback.ScaleY, fallback.OffsetY);
        }

        public MaterialUvAffine SampleEmissiveMaskUvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var maskBox = EmissiveMaskAnimatedTextureBox ?? EmissiveMaskTextureBox;
            if (maskBox != null)
                return SampleBoxUvAffine(maskBox, EmissiveMaskWrapS, EmissiveMaskWrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            return new MaterialUvAffine(false, overrideUvScaleX, 0f, 0f, 0f, overrideUvScaleY, 0f);
        }

        private static (bool HasUv, float ScaleX, float ScaleY, float OffsetX, float OffsetY) ToScaleOffsetTuple(in MaterialUvAffine a)
        {
            bool hasRotation = Math.Abs(a.M01) > 1e-5f || Math.Abs(a.M10) > 1e-5f;
            float sx = hasRotation ? MathF.Sqrt(a.M00 * a.M00 + a.M01 * a.M01) : a.M00;
            float sy = hasRotation ? MathF.Sqrt(a.M10 * a.M10 + a.M11 * a.M11) : a.M11;
            return (a.HasUv, sx, sy, a.OffsetX, a.OffsetY);
        }

        public (bool HasUv, float ScaleX, float ScaleY, float OffsetX, float OffsetY) SampleOpacityUvTransform(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f) =>
            ToScaleOffsetTuple(SampleOpacityUvAffine(timeSeconds, overrideUvScaleX, overrideUvScaleY));

        public MaterialUvAffine SampleDiffuse2UvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var d2Box = Diffuse2AnimatedTextureBox ??
                (Diffuse2TextureSlot == DiffuseTextureSlot
                    ? TextureBoxes.LastOrDefault(b => b.TextureUnit == Diffuse2TextureSlot)
                    : Diffuse2TextureBox);
            if (d2Box != null)
                return SampleBoxUvAffine(d2Box, Diffuse2WrapS, Diffuse2WrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            float ovSx = float.IsFinite(overrideUvScaleX) && Math.Abs(overrideUvScaleX) > 0.01f ? overrideUvScaleX : 1.0f;
            float ovSy = float.IsFinite(overrideUvScaleY) && Math.Abs(overrideUvScaleY) > 0.01f ? overrideUvScaleY : 1.0f;
            return new MaterialUvAffine(false, ovSx, 0f, 0f, 0f, ovSy, 0f);
        }

        public (bool HasUv, float ScaleX, float ScaleY, float OffsetX, float OffsetY) SampleDiffuse2UvTransform(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f) =>
            ToScaleOffsetTuple(SampleDiffuse2UvAffine(timeSeconds, overrideUvScaleX, overrideUvScaleY));

        public MaterialUvAffine SampleNormalUvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var normBox = NormalAnimatedTextureBox ?? NormalTextureBox;
            if (normBox != null)
                return SampleBoxUvAffine(normBox, NormalWrapS, NormalWrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            var fallback = SampleUvTransform(timeSeconds, overrideUvScaleX, overrideUvScaleY);
            return new MaterialUvAffine(fallback.HasUv, fallback.ScaleX, fallback.ShearXY, fallback.OffsetX, fallback.ShearYX, fallback.ScaleY, fallback.OffsetY);
        }

        public (bool HasUv, float ScaleX, float ScaleY, float OffsetX, float OffsetY) SampleNormalUvTransform(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f) =>
            ToScaleOffsetTuple(SampleNormalUvAffine(timeSeconds, overrideUvScaleX, overrideUvScaleY));

        public MaterialUvAffine SampleNormal2UvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var norm2Box = Normal2AnimatedTextureBox ?? Normal2TextureBox;
            if (norm2Box != null)
                return SampleBoxUvAffine(norm2Box, Normal2WrapS, Normal2WrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            return new MaterialUvAffine(false, overrideUvScaleX, 0f, 0f, 0f, overrideUvScaleY, 0f);
        }

        public MaterialUvAffine SampleSpecularUvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var specBox = SpecularTextureBox;
            if (specBox != null)
                return SampleBoxUvAffine(specBox, SpecularWrapS, SpecularWrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            var fallback = SampleUvTransform(timeSeconds, overrideUvScaleX, overrideUvScaleY);
            return new MaterialUvAffine(fallback.HasUv, fallback.ScaleX, fallback.ShearXY, fallback.OffsetX, fallback.ShearYX, fallback.ScaleY, fallback.OffsetY);
        }

        public MaterialUvAffine SampleEmissiveUvAffine(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f)
        {
            var emBox = EmissiveAnimatedTextureBox ?? EmissiveTextureBox;
            if (emBox != null)
                return SampleBoxUvAffine(emBox, EmissiveWrapS, EmissiveWrapT, timeSeconds, overrideUvScaleX, overrideUvScaleY);

            var fallback = SampleUvTransform(timeSeconds, overrideUvScaleX, overrideUvScaleY);
            return new MaterialUvAffine(fallback.HasUv, fallback.ScaleX, fallback.ShearXY, fallback.OffsetX, fallback.ShearYX, fallback.ScaleY, fallback.OffsetY);
        }

        public (bool HasUv, float ScaleX, float ScaleY, float OffsetX, float OffsetY) SampleSpecularUvTransform(
            double timeSeconds, float overrideUvScaleX = 1.0f, float overrideUvScaleY = 1.0f) =>
            ToScaleOffsetTuple(SampleSpecularUvAffine(timeSeconds, overrideUvScaleX, overrideUvScaleY));

        private static MaterialUvAffine SampleBoxUvAffine(
            MaterialTextureBoxInfo? uvBox,
            LbpTextureWrap wrapS,
            LbpTextureWrap wrapT,
            double timeSeconds,
            float overrideUvScaleX,
            float overrideUvScaleY)
        {
            double ovSx = float.IsFinite(overrideUvScaleX) && Math.Abs(overrideUvScaleX) > 0.01f ? overrideUvScaleX : 1.0;
            double ovSy = float.IsFinite(overrideUvScaleY) && Math.Abs(overrideUvScaleY) > 0.01f ? overrideUvScaleY : 1.0;

            if (uvBox == null)
                return new MaterialUvAffine(false, (float)ovSx, 0f, 0f, 0f, (float)ovSy, 0f);

            float m00 = uvBox.SubType == 1 ? uvBox.M00 : uvBox.ScaleX;
            float m01 = uvBox.SubType == 1 ? uvBox.M01 : 0f;
            float ox = uvBox.OffsetX;
            float m10 = uvBox.SubType == 1 ? uvBox.M10 : 0f;
            float m11 = uvBox.SubType == 1 ? uvBox.M11 : uvBox.ScaleY;
            float oy = uvBox.OffsetY;

            bool hasA1 = uvBox.Anim1?.HasKeyframes == true;
            bool hasA2 = uvBox.Anim2?.HasKeyframes == true;
            bool isRowMatrix = uvBox.SubType == 1;
            bool isSingleAnimSubType0 = false;

            if (hasA1 || hasA2)
            {
                // Use 30 fps base (matching LBP's fixed 30 Hz simulation), and gently slow
                // very short 2-3 key loops so they don't strobe.
                var primary = hasA1 ? uvBox.Anim1! : uvBox.Anim2!;
                double fps = primary.Keys.Length <= 3 ? 2.5 : 30.0;
                double frame = timeSeconds * fps;

                if (uvBox.SubType == 0)
                {
                    if (hasA1 && hasA2)
                    {
                        isRowMatrix = true;
                        var r0 = uvBox.Anim1!.SampleSteppedAware(frame);
                        var r1 = uvBox.Anim2!.SampleSteppedAware(frame);
                        m00 = r0.X;
                        m01 = r0.Y;
                        ox = r0.Z;
                        m10 = r1.X;
                        m11 = r1.Y;
                        oy = r1.Z;
                    }
                    else
                    {
                        isSingleAnimSubType0 = true;
                        var sampled = primary.SampleSteppedAware(frame);
                        byte mask = primary.ComponentsAnimated;
                        if ((mask & 1) != 0) m00 = sampled.X;
                        if ((mask & 2) != 0) m11 = sampled.Y;
                        if ((mask & 4) != 0) ox = sampled.Z;
                        if ((mask & 8) != 0) oy = sampled.W;
                    }
                }
                else
                {
                    isRowMatrix = true;
                    if (hasA1)
                    {
                        var r0 = uvBox.Anim1!.SampleSteppedAware(frame);
                        m00 = r0.X;
                        m01 = r0.Y;
                        ox = r0.Z;
                    }
                    if (hasA2)
                    {
                        var r1 = uvBox.Anim2!.SampleSteppedAware(frame);
                        m10 = r1.X;
                        m11 = r1.Y;
                        oy = r1.Z;
                    }
                }
            }

            if (!isRowMatrix)
            {
                if (!float.IsFinite(m00) || Math.Abs(m00) <= 0.01f) m00 = 1.0f;
                if (!float.IsFinite(m11) || Math.Abs(m11) <= 0.01f) m11 = 1.0f;
                m01 = 0f;
                m10 = 0f;
            }
            else
            {
                if (!float.IsFinite(m00)) m00 = 1.0f;
                if (!float.IsFinite(m01)) m01 = 0.0f;
                if (!float.IsFinite(m10)) m10 = 0.0f;
                if (!float.IsFinite(m11)) m11 = 1.0f;
            }

            float offX = float.IsFinite(ox) ? ox : 0.0f;
            float offY = float.IsFinite(oy) ? oy : 0.0f;

            float outM00 = (float)Math.Clamp(m00 * ovSx, -64.0, 64.0);
            float outM01 = (float)Math.Clamp(m01 * ovSy, -64.0, 64.0);
            float outM10 = (float)Math.Clamp(m10 * ovSx, -64.0, 64.0);
            float outM11 = (float)Math.Clamp(m11 * ovSy, -64.0, 64.0);

            // Exact match to cwlib's GfxAssembler.java:
            //   - static subType 0:     uv * scale + offset
            //   - single-anim subType 0: (uv - anim.zw) * anim.xy  (offset = -anim.zw * anim.xy)
            //   - subType 1 / dual-anim: dot(float3(uv, 1.0), row.xyz)
            float shiftX = isSingleAnimSubType0 ? -offX * m00 : offX;
            float shiftY = isSingleAnimSubType0 ? -offY * m11 : offY;

            // Only wrap modulo 1.0 when the sampler repeats; clamped/border animations (such as
            // particle/spark streaks sweeping off a ribbon) must keep their raw offset.
            bool wrapU = wrapS is LbpTextureWrap.Wrap or LbpTextureWrap.Mirror;
            bool wrapV = wrapT is LbpTextureWrap.Wrap or LbpTextureWrap.Mirror;
            float outOx = wrapU ? (float)((shiftX % 1.0 + 1.0) % 1.0) : shiftX;
            float outOy = wrapV ? (float)((shiftY % 1.0 + 1.0) % 1.0) : shiftY;
            return new MaterialUvAffine(true, outM00, outM01, outOx, outM10, outM11, outOy);
        }

        private static byte ToByte(float v) =>
            (byte)Math.Clamp((int)Math.Round((float.IsFinite(v) ? v : 0f) * 255f), 0, 255);

        public DecodedStickerImage? TryBakeDiffuse(
            IReadOnlyDictionary<int, DecodedStickerImage> texturesBySlot,
            int editorColorArgb = -1,
            int maxBakeDim = 512)
        {
            if (!HasComplexDiffuseGraph || DiffuseOutputBox < 0 || DiffuseOutputBox >= GraphNodes.Length)
                return null;

            try
            {
                // Determine bake resolution from referenced textures, capped for snappy loading.
                int w = 0, h = 0;
                foreach (int slot in DiffuseTextureSlots)
                {
                    if (texturesBySlot.TryGetValue(slot, out var t) && t.Width > 0 && t.Height > 0)
                    {
                        if (t.Width > w) w = t.Width;
                        if (t.Height > h) h = t.Height;
                    }
                }
                if (w == 0 || h == 0)
                {
                    w = 128;
                    h = 128;
                }
                int cap = Math.Clamp(maxBakeDim, 32, 1024);
                if (w > cap || h > cap)
                {
                    double s = (double)cap / Math.Max(w, h);
                    w = Math.Max(16, (int)Math.Round(w * s));
                    h = Math.Max(16, (int)Math.Round(h * s));
                }

                // Instance THING_COLOR (PRenderMesh.editorColor ARGB; treat 0 as white/unset).
                float tcR = 1f, tcG = 1f, tcB = 1f, tcA = 1f;
                if (editorColorArgb != -1 && editorColorArgb != 0)
                {
                    uint argb = unchecked((uint)editorColorArgb);
                    tcA = ((argb >> 24) & 0xFF) / 255f;
                    tcR = ((argb >> 16) & 0xFF) / 255f;
                    tcG = ((argb >> 8) & 0xFF) / 255f;
                    tcB = (argb & 0xFF) / 255f;
                    if (tcA < 0.01f) tcA = 1f;
                }

                // Pre-compile the incoming wire map into flat arrays once (zero Dictionary/string work per pixel).
                var incoming = new Dictionary<(int BoxTo, byte PortTo), MaterialGraphWire>(GraphWires.Length);
                foreach (var wire in GraphWires)
                    incoming[(wire.BoxTo, wire.PortTo)] = wire;

                var compiled = new CompiledNode[GraphNodes.Length];
                for (int i = 0; i < GraphNodes.Length; i++)
                {
                    var node = GraphNodes[i];
                    var p = node.Params;
                    static float F(int[] arr, int idx) => idx < arr.Length ? BitConverter.Int32BitsToSingle(arr[idx]) : 0f;

                    var cn = new CompiledNode
                    {
                        Type = node.Type,
                        SubType = node.SubType,
                        HasAnimation = node.HasAnimation,
                        P0 = F(p, 0),
                        P1 = F(p, 1),
                        P2 = F(p, 2),
                        P3 = F(p, 3),
                        P6 = F(p, 6),
                        P7 = F(p, 7),
                        In0 = CompileLink(incoming, i, 0),
                        In1 = CompileLink(incoming, i, 1),
                        In2 = CompileLink(incoming, i, 2),
                        In3 = CompileLink(incoming, i, 3)
                    };

                    if (node.Type == BoxTypeTextureSample)
                    {
                        int slot = p.Length > 5 ? p[5] : -1;
                        if (texturesBySlot.TryGetValue(slot, out var tex) && tex.Width > 0 && tex.Height > 0)
                        {
                            cn.Tex = tex;
                            cn.WrapU = GetWrapS(slot);
                            cn.WrapV = GetWrapT(slot);
                        }
                        if (node.SubType == 0)
                        {
                            if (!float.IsFinite(cn.P0) || MathF.Abs(cn.P0) < 1e-4f) cn.P0 = 1f;
                            if (!float.IsFinite(cn.P1) || MathF.Abs(cn.P1) < 1e-4f) cn.P1 = 1f;
                        }
                    }

                    compiled[i] = cn;
                }

                var outPixels = new byte[w * h * 4];
                double invW = 1.0 / w;
                double invH = 1.0 / h;
                int rootBox = DiffuseOutputBox;
                var tcVec = new EvalVec4(tcR, tcG, tcB, tcA);

                System.Threading.Tasks.Parallel.For(0, h, py =>
                {
                    float v = (float)((py + 0.5) * invH);
                    int rowBase = py * w * 4;
                    for (int px = 0; px < w; px++)
                    {
                        float u = (float)((px + 0.5) * invW);
                        var col = EvalCompiledNode(compiled, rootBox, u, v, 0, tcVec, out _);
                        int o = rowBase + px * 4;
                        outPixels[o + 0] = (byte)Math.Clamp((int)MathF.Round(col.B * 255f), 0, 255);
                        outPixels[o + 1] = (byte)Math.Clamp((int)MathF.Round(col.G * 255f), 0, 255);
                        outPixels[o + 2] = (byte)Math.Clamp((int)MathF.Round(col.R * 255f), 0, 255);
                        outPixels[o + 3] = (byte)Math.Clamp((int)MathF.Round(col.A * 255f), 0, 255);
                    }
                });

                return new DecodedStickerImage(outPixels, w, h);
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpMaterialData.TryBakeDiffuse", ex);
                return null;
            }
        }

        private readonly record struct EvalVec4(float R, float G, float B, float A);

        private struct CompiledLink
        {
            public int BoxFrom; // -1 = unconnected
            public byte SwizzleLen; // 0 = no swizzle
            public byte Sw0, Sw1, Sw2, Sw3; // 0=R, 1=G, 2=B, 3=A
        }

        private struct CompiledNode
        {
            public int Type;
            public int SubType;
            public bool HasAnimation;
            public float P0, P1, P2, P3, P6, P7;
            public DecodedStickerImage? Tex;
            public LbpTextureWrap WrapU;
            public LbpTextureWrap WrapV;
            public CompiledLink In0, In1, In2, In3;
        }

        private static CompiledLink CompileLink(Dictionary<(int, byte), MaterialGraphWire> incoming, int boxTo, byte portTo)
        {
            if (!incoming.TryGetValue((boxTo, portTo), out var wire))
                return new CompiledLink { BoxFrom = -1 };

            static byte MapCh(char ch) => ch switch
            {
                'x' or 'r' or 'X' or 'R' => 0,
                'y' or 'g' or 'Y' or 'G' => 1,
                'z' or 'b' or 'Z' or 'B' => 2,
                'w' or 'a' or 'W' or 'A' => 3,
                _ => 0
            };

            string sw = wire.Swizzle;
            if (string.IsNullOrEmpty(sw))
                return new CompiledLink { BoxFrom = wire.BoxFrom, SwizzleLen = 0 };

            byte len = (byte)Math.Clamp(sw.Length, 1, 4);
            return new CompiledLink
            {
                BoxFrom = wire.BoxFrom,
                SwizzleLen = len,
                Sw0 = MapCh(sw[0]),
                Sw1 = len >= 2 ? MapCh(sw[1]) : (byte)0,
                Sw2 = len >= 3 ? MapCh(sw[2]) : (byte)0,
                Sw3 = len >= 4 ? MapCh(sw[3]) : (byte)0
            };
        }

        private static float PickComp(EvalVec4 c, byte idx) => idx switch
        {
            0 => c.R,
            1 => c.G,
            2 => c.B,
            _ => c.A
        };

        private static EvalVec4 EvalCompiledLink(
            CompiledNode[] nodes, in CompiledLink link, float u, float v, int depth, in EvalVec4 tc,
            out bool found, out int compCount)
        {
            if (depth > 16 || link.BoxFrom < 0)
            {
                found = false;
                compCount = 4;
                return new EvalVec4(1f, 1f, 1f, 1f);
            }

            found = true;
            var val = EvalCompiledNode(nodes, link.BoxFrom, u, v, depth + 1, tc, out compCount);
            if (link.SwizzleLen == 0)
                return val;

            compCount = link.SwizzleLen;
            float r = PickComp(val, link.Sw0);
            float g = compCount >= 2 ? PickComp(val, link.Sw1) : r;
            float b = compCount >= 3 ? PickComp(val, link.Sw2) : r;
            float a = compCount >= 4 ? PickComp(val, link.Sw3) : (compCount == 1 ? r : 1f);
            return new EvalVec4(r, g, b, a);
        }

        private static EvalVec4 EvalCompiledNode(
            CompiledNode[] nodes, int boxIdx, float u, float v, int depth, in EvalVec4 tc, out int compCount)
        {
            compCount = 4;
            if (depth > 16 || (uint)boxIdx >= (uint)nodes.Length)
                return new EvalVec4(1f, 1f, 1f, 1f);

            ref readonly var node = ref nodes[boxIdx];
            switch (node.Type)
            {
                case BoxTypeTextureSample:
                {
                    if (!node.Tex.HasValue)
                        return new EvalVec4(1f, 1f, 1f, 1f);

                    float su, sv;
                    if (node.SubType == 0)
                    {
                        su = u * node.P0 + node.P2;
                        sv = v * node.P1 + node.P3;
                        // Match GfxAssembler TEXTURE_SAMPLE wired UV modifiers: port 0=add, port 1=scale, port 2=sub.
                        var addUv = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool okAdd, out int cAdd);
                        if (okAdd) { su += addUv.R; sv += cAdd == 1 ? addUv.R : addUv.G; }
                        var sclUv = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool okScl, out int cScl);
                        if (okScl) { su *= sclUv.R; sv *= cScl == 1 ? sclUv.R : sclUv.G; }
                        var subUv = EvalCompiledLink(nodes, in node.In2, u, v, depth, in tc, out bool okSub, out int cSub);
                        if (okSub) { su -= subUv.R; sv -= cSub == 1 ? subUv.R : subUv.G; }
                    }
                    else
                    {
                        su = u * node.P0 + v * node.P1 + node.P2;
                        sv = u * node.P3 + v * node.P6 + node.P7;
                    }
                    return SampleDecoded(node.Tex.Value, su, sv, node.WrapU, node.WrapV);
                }
                case BoxTypeThingColor:
                    return tc;
                case BoxTypeColor:
                {
                    if (node.HasAnimation)
                        return new EvalVec4(1f, 1f, 1f, 1f);
                    return new EvalVec4(
                        Math.Clamp(node.P0, 0f, 1f),
                        Math.Clamp(node.P1, 0f, 1f),
                        Math.Clamp(node.P2, 0f, 1f),
                        Math.Clamp(node.P3, 0f, 1f));
                }
                case BoxTypeConstant:
                    compCount = 1;
                    return new EvalVec4(node.P0, node.P0, node.P0, node.P0);
                case BoxTypeConstant2:
                    compCount = 2;
                    return new EvalVec4(node.P0, node.P1, 0f, 1f);
                case BoxTypeConstant3:
                    compCount = 3;
                    return new EvalVec4(node.P0, node.P1, node.P2, 1f);
                case BoxTypeConstant4:
                    return new EvalVec4(node.P0, node.P1, node.P2, node.P3);
                case BoxTypeMultiplyAdd:
                {
                    var inp = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool ok, out compCount);
                    if (!ok) return new EvalVec4(1f, 1f, 1f, 1f);
                    return new EvalVec4(inp.R * node.P0 + node.P1, inp.G * node.P0 + node.P1, inp.B * node.P0 + node.P1, compCount == 4 ? inp.A * node.P0 + node.P1 : inp.A);
                }
                case BoxTypeMultiply:
                {
                    var l = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool okL, out int cL);
                    var r = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool okR, out int cR);
                    if (!okL && !okR) return new EvalVec4(1f, 1f, 1f, 1f);
                    if (!okL) { compCount = cR; return r; }
                    if (!okR) { compCount = cL; return l; }
                    compCount = Math.Max(cL, cR);
                    return new EvalVec4(l.R * r.R, l.G * r.G, l.B * r.B, l.A * r.A);
                }
                case BoxTypeAdd:
                {
                    var l = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool okL, out int cL);
                    var r = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool okR, out int cR);
                    if (!okL && !okR) return new EvalVec4(0f, 0f, 0f, 1f);
                    if (!okL) { compCount = cR; return r; }
                    if (!okR) { compCount = cL; return l; }
                    compCount = Math.Max(cL, cR);
                    return new EvalVec4(l.R + r.R, l.G + r.G, l.B + r.B, Math.Clamp(l.A + r.A, 0f, 1f));
                }
                case BoxTypeMix:
                {
                    var l = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool okL, out int cL);
                    var r = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool okR, out int cR);
                    var wv = EvalCompiledLink(nodes, in node.In2, u, v, depth, in tc, out bool okW, out int cW);
                    if (!okL && !okR) return new EvalVec4(1f, 1f, 1f, 1f);
                    if (!okL) { compCount = cR; return r; }
                    if (!okR) { compCount = cL; return l; }
                    compCount = Math.Max(cL, cR);
                    float wr, wg, wb, wa;
                    if (okW)
                    {
                        if (cW == 1) { wr = wg = wb = wa = Math.Clamp(wv.R, 0f, 1f); }
                        else { wr = Math.Clamp(wv.R, 0f, 1f); wg = Math.Clamp(wv.G, 0f, 1f); wb = Math.Clamp(wv.B, 0f, 1f); wa = Math.Clamp(wv.A, 0f, 1f); }
                    }
                    else
                    {
                        float f = Math.Clamp(node.P0, 0f, 1f);
                        wr = wg = wb = wa = f;
                    }
                    return new EvalVec4(
                        l.R + (r.R - l.R) * wr,
                        l.G + (r.G - l.G) * wg,
                        l.B + (r.B - l.B) * wb,
                        l.A + (r.A - l.A) * wa);
                }
                case BoxTypeBlend:
                {
                    var l = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool okL, out int cL);
                    var r = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool okR, out int cR);
                    var m = EvalCompiledLink(nodes, in node.In2, u, v, depth, in tc, out bool okM, out _);
                    if (!okL) { compCount = cR; return r; }
                    if (!okR) { compCount = cL; return l; }
                    compCount = Math.Max(cL, cR);
                    float t = okM ? Math.Clamp(m.R * 100f - 15f, 0f, 1f) : 0.5f;
                    return new EvalVec4(
                        l.R + (r.R - l.R) * t,
                        l.G + (r.G - l.G) * t,
                        l.B + (r.B - l.B) * t,
                        l.A + (r.A - l.A) * t);
                }
                case BoxTypeMakeFloat2:
                case BoxTypeMakeFloat3:
                case BoxTypeMakeFloat4:
                {
                    compCount = node.Type - 11;
                    float v0 = node.P0, v1 = node.P1, v2 = node.P2, v3 = node.P3;
                    var cv0 = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool ok0, out int c0);
                    if (ok0) v0 = c0 == 3 ? (cv0.R + cv0.G + cv0.B) / 3f : (c0 == 4 ? (0.299f * cv0.R + 0.587f * cv0.G + 0.114f * cv0.B) : cv0.R);
                    if (compCount >= 2)
                    {
                        var cv1 = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool ok1, out int c1);
                        if (ok1) v1 = c1 == 3 ? (cv1.R + cv1.G + cv1.B) / 3f : (c1 == 4 ? (0.299f * cv1.R + 0.587f * cv1.G + 0.114f * cv1.B) : cv1.R);
                    }
                    if (compCount >= 3)
                    {
                        var cv2 = EvalCompiledLink(nodes, in node.In2, u, v, depth, in tc, out bool ok2, out int c2);
                        if (ok2) v2 = c2 == 3 ? (cv2.R + cv2.G + cv2.B) / 3f : (c2 == 4 ? (0.299f * cv2.R + 0.587f * cv2.G + 0.114f * cv2.B) : cv2.R);
                    }
                    if (compCount >= 4)
                    {
                        var cv3 = EvalCompiledLink(nodes, in node.In3, u, v, depth, in tc, out bool ok3, out int c3);
                        if (ok3) v3 = c3 == 3 ? (cv3.R + cv3.G + cv3.B) / 3f : (c3 == 4 ? (0.299f * cv3.R + 0.587f * cv3.G + 0.114f * cv3.B) : cv3.R);
                    }
                    return new EvalVec4(v0, v1, v2, v3);
                }
                case BoxTypeFresnel:
                {
                    // Static approximation for view-independent diffuse graph baking.
                    float exp = float.IsFinite(node.P0) && node.P0 > 0.01f ? Math.Clamp(node.P0, 0.1f, 8.0f) : 1.0f;
                    float f = MathF.Pow(0.5f, exp);
                    compCount = 1;
                    return new EvalVec4(f, f, f, f);
                }
                case BoxTypeExponent:
                {
                    var inp = EvalCompiledLink(nodes, in node.In0, u, v, depth, in tc, out bool ok0, out compCount);
                    var ex = EvalCompiledLink(nodes, in node.In1, u, v, depth, in tc, out bool ok1, out _);
                    if (!ok0) return new EvalVec4(1f, 1f, 1f, 1f);
                    float e = ok1 ? ex.R : node.P0;
                    return new EvalVec4(
                        MathF.Pow(MathF.Max(inp.R, 0f), e),
                        MathF.Pow(MathF.Max(inp.G, 0f), e),
                        MathF.Pow(MathF.Max(inp.B, 0f), e),
                        inp.A);
                }
                default:
                    return new EvalVec4(1f, 1f, 1f, 1f);
            }
        }

        private static EvalVec4 SampleDecoded(DecodedStickerImage tex, float u, float v, LbpTextureWrap wrapU, LbpTextureWrap wrapV)
        {
            static float MapCoord(float coord, int size, LbpTextureWrap wrap)
            {
                if (!float.IsFinite(coord)) return 0f;
                float c;
                if (wrap == LbpTextureWrap.Mirror)
                {
                    float m = coord % 2f;
                    if (m < 0f) m += 2f;
                    c = m <= 1f ? m : 2f - m;
                }
                else if (wrap is LbpTextureWrap.ClampToEdge or LbpTextureWrap.Clamp or LbpTextureWrap.Border)
                {
                    c = Math.Clamp(coord, 0f, 1f);
                }
                else
                {
                    c = coord - MathF.Floor(coord);
                }
                return Math.Clamp(c * size - 0.5f, 0f, Math.Max(0, size - 1));
            }

            static int WrapIndex(int idx, int size, LbpTextureWrap wrap)
            {
                if (size <= 1) return 0;
                if (wrap is LbpTextureWrap.ClampToEdge or LbpTextureWrap.Clamp or LbpTextureWrap.Border)
                    return Math.Clamp(idx, 0, size - 1);
                return ((idx % size) + size) % size;
            }

            float fx = MapCoord(u, tex.Width, wrapU);
            float fy = MapCoord(v, tex.Height, wrapV);
            int x0 = (int)MathF.Floor(fx);
            int y0 = (int)MathF.Floor(fy);
            int x1 = WrapIndex(x0 + 1, tex.Width, wrapU);
            int y1 = WrapIndex(y0 + 1, tex.Height, wrapV);
            x0 = Math.Clamp(x0, 0, tex.Width - 1);
            y0 = Math.Clamp(y0, 0, tex.Height - 1);

            float tx = fx - MathF.Floor(fx);
            float ty = fy - MathF.Floor(fy);
            float w00 = (1f - tx) * (1f - ty);
            float w10 = tx * (1f - ty);
            float w01 = (1f - tx) * ty;
            float w11 = tx * ty;

            int i00 = (y0 * tex.Width + x0) * 4;
            int i10 = (y0 * tex.Width + x1) * 4;
            int i01 = (y1 * tex.Width + x0) * 4;
            int i11 = (y1 * tex.Width + x1) * 4;
            byte[] p = tex.BgraPixels;

            const float inv255 = 1f / 255f;
            return new EvalVec4(
                (p[i00 + 2] * w00 + p[i10 + 2] * w10 + p[i01 + 2] * w01 + p[i11 + 2] * w11) * inv255,
                (p[i00 + 1] * w00 + p[i10 + 1] * w10 + p[i01 + 1] * w01 + p[i11 + 1] * w11) * inv255,
                (p[i00 + 0] * w00 + p[i10 + 0] * w10 + p[i01 + 0] * w01 + p[i11 + 0] * w11) * inv255,
                (p[i00 + 3] * w00 + p[i10 + 3] * w10 + p[i01 + 3] * w01 + p[i11 + 3] * w11) * inv255);
        }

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
                byte shadowCastMode = r.ReadByte(); // ShadowCastMode: 0 = OFF, 1 = ON, 2 = ALPHA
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
                byte[] wrapS = [];
                byte[] wrapT = [];
                bool hasOpacityPort = false;
                bool hasSpecularPort = false;
                bool hasBumpPort = false;
                bool hasSelfIlluminationPort = false;
                bool hasRimLightPort = false;
                bool hasReflectPort = false;
                bool hasSt7Port = false;
                bool hasAnisoPort = false;
                bool hasFuzzPort = false;
                bool hasColorCorrectionPort = false;
                bool hasToonRampPort = false;
                int anisoTextureSlot = -1;
                int colorCorrectionTextureSlot = -1;
                int toonRampTextureSlot = -1;
                PlanetColorRgba? st7Color = null;
                bool st7UsesFresnel = false;
                float st7FresnelPower = 1.0f;
                int diffuseTextureSlot = -1;
                int opacityTextureSlot = -1;
                int specularTextureSlot = -1;
                int normalTextureSlot = -1;
                int normal2TextureSlot = -1;
                int selfIlluminationTextureSlot = -1;
                int selfIlluminationMaskTextureSlot = -1;
                int reflectTextureSlot = -1;
                int opacityChannel = -1;
                float? opacityConstant = null;
                PlanetColorRgba? specularColorTint = null;
                float reflectMixWeight = 1.0f;
                PlanetColorRgba? reflectColorTint = null;
                bool reflectUsesThingColor = false;
                PlanetColorRgba? diffuseColorTint = null;
                bool usesThingColor = false;
                PlanetColorRgba? emissiveColorTint = null;
                bool emissiveUsesThingColor = false;
                PlanetColorRgba? emissiveFresnelColor = null;
                float emissiveFresnelPower = 0f;
                MaterialGraphNode[] graphNodes = [];
                MaterialGraphWire[] graphWires = [];
                int diffuseOutputBox = -1;
                int opacityOutputBox = -1;
                int selfIlluminationOutputBox = -1;
                bool hasComplexDiffuseGraph = false;
                bool hasDualUvDiffuseMultiply = false;
                int diffuse2TextureSlot = -1;
                int diffuse2UvChannel = 0;
                bool isDiffuseColorAnimated = false;
                bool isEmissiveColorAnimated = false;
                bool hasEmissiveMaskAnimation = false;
                int[] diffuseTextureSlots = [];

                // Parse node graph and parameter animations best-effort so static textures stay
                // intact even if an exotic material revision diverges after the texture slots.
                try
                {
                    bool isVita = container.BranchId == 0x4431;
                    wrapS = ReadEnumArray(r); // wrapS
                    wrapT = ReadEnumArray(r); // wrapT

                    int boxCount = r.ReadI32();
                    if (boxCount >= 0 && boxCount <= 512)
                    {
                        var boxTypes = new int[boxCount];
                        var boxTexUnits = new int[boxCount];
                        var boxColors = new PlanetColorRgba?[boxCount];
                        var parsedNodes = new MaterialGraphNode[boxCount];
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

                            parsedNodes[i] = new MaterialGraphNode(
                                boxType,
                                subType,
                                prm.ToArray(),
                                anim1?.HasKeyframes == true || anim2?.HasKeyframes == true);

                            if (boxType == BoxTypeTextureSample)
                            {
                                boxTexUnits[i] = prm[5];
                                float sx, sy, ox, oy;
                                float m00 = 1.0f, m01 = 0.0f, m10 = 0.0f, m11 = 1.0f;
                                if (subType == 0)
                                {
                                    sx = BitConverter.Int32BitsToSingle(prm[0]);
                                    sy = BitConverter.Int32BitsToSingle(prm[1]);
                                    ox = BitConverter.Int32BitsToSingle(prm[2]);
                                    oy = BitConverter.Int32BitsToSingle(prm[3]);
                                    m00 = sx;
                                    m11 = sy;
                                }
                                else
                                {
                                    // Row-major 2x3 matrix matching GfxAssembler.java:
                                    //   u' = dot(float3(uv, 1), float3(prm[0], prm[1], prm[2]))
                                    //   v' = dot(float3(uv, 1), float3(prm[3], prm[6], prm[7]))
                                    m00 = BitConverter.Int32BitsToSingle(prm[0]);
                                    m01 = BitConverter.Int32BitsToSingle(prm[1]);
                                    ox = BitConverter.Int32BitsToSingle(prm[2]);
                                    m10 = BitConverter.Int32BitsToSingle(prm[3]);
                                    m11 = BitConverter.Int32BitsToSingle(prm[6]);
                                    oy = BitConverter.Int32BitsToSingle(prm[7]);
                                    sx = MathF.Sqrt(m00 * m00 + m10 * m10);
                                    sy = MathF.Sqrt(m01 * m01 + m11 * m11);
                                }

                                textureBoxes.Add(new MaterialTextureBoxInfo(
                                    TextureUnit: prm[5],
                                    Channel: prm[4],
                                    ScaleX: sx,
                                    ScaleY: sy,
                                    OffsetX: ox,
                                    OffsetY: oy,
                                    Anim1: anim1,
                                    Anim2: anim2,
                                    SubType: subType,
                                    M00: m00,
                                    M01: m01,
                                    M10: m10,
                                    M11: m11));
                            }
                            else if (boxType == BoxTypeColor)
                            {
                                if (anim1?.HasKeyframes == true) colorAnimations.Add(anim1);
                                if (anim2?.HasKeyframes == true) colorAnimations.Add(anim2);

                                bool isAnimatedColor = anim1?.HasKeyframes == true || anim2?.HasKeyframes == true;
                                if (!isAnimatedColor)
                                {
                                    float cr = BitConverter.Int32BitsToSingle(prm[0]);
                                    float cg = BitConverter.Int32BitsToSingle(prm[1]);
                                    float cb = BitConverter.Int32BitsToSingle(prm[2]);
                                    float ca = BitConverter.Int32BitsToSingle(prm[3]);
                                    if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                                    {
                                        boxColors[i] = new PlanetColorRgba(
                                            Math.Clamp(cr, 0f, 1f),
                                            Math.Clamp(cg, 0f, 1f),
                                            Math.Clamp(cb, 0f, 1f),
                                            Math.Clamp(ca, 0f, 1f));
                                    }
                                }
                            }
                        }

                        int wireCount = r.ReadI32();
                        if (wireCount >= 0 && wireCount <= 2048)
                        {
                            var incomingByBox = new List<(int BoxFrom, byte PortTo)>[boxCount];
                            var outputWires = new List<(int BoxFrom, byte PortTo, string Swizzle)>();
                            var parsedWires = new List<MaterialGraphWire>(wireCount);

                            for (int i = 0; i < wireCount; i++)
                            {
                                int boxFrom = r.ReadS32();
                                int boxTo = r.ReadS32();
                                byte portFrom = r.ReadByte(); // portFrom
                                byte portTo = r.ReadByte();
                                var swBytes = r.ReadBytes(5); // swizzle[5]

                                int swLen = 0;
                                while (swLen < swBytes.Length && swBytes[swLen] != 0) swLen++;
                                string swizzle = swLen > 0 ? System.Text.Encoding.ASCII.GetString(swBytes, 0, swLen) : string.Empty;

                                if (boxFrom >= 0 && boxFrom < boxCount && boxTo >= 0 && boxTo < boxCount)
                                {
                                    parsedWires.Add(new MaterialGraphWire(boxFrom, boxTo, portFrom, portTo, swizzle));
                                    (incomingByBox[boxTo] ??= []).Add((boxFrom, portTo));
                                    if (boxTypes[boxTo] == BoxTypeOutput)
                                        outputWires.Add((boxFrom, portTo, swizzle));
                                }
                            }

                            graphNodes = parsedNodes;
                            graphWires = [.. parsedWires];

                            const int BoxTypeMultiply = 10;
                            const int BoxTypeMix = 12;

                            int FindUpstreamTextureUnit(int startBox)
                            {
                                var queue = new Queue<int>();
                                var visited = new HashSet<int>();
                                queue.Enqueue(startBox);
                                visited.Add(startBox);
                                while (queue.Count > 0)
                                {
                                    int cur = queue.Dequeue();
                                    if (boxTexUnits[cur] >= 0 && boxTexUnits[cur] < 8 && textures[boxTexUnits[cur]].HasValue)
                                        return boxTexUnits[cur];
                                    var inc = incomingByBox[cur];
                                    if (inc == null) continue;
                                    foreach (var (prev, prevPortTo) in inc)
                                    {
                                        // Skip MIX weight/mask input (port 2) so a mask never replaces a diffuse texture.
                                        if (boxTypes[cur] == BoxTypeMix && prevPortTo == 2) continue;
                                        if (visited.Add(prev))
                                            queue.Enqueue(prev);
                                    }
                                }
                                return -1;
                            }

                            void CollectUpstreamTextureUnits(int startBox, List<int> units)
                            {
                                var queue = new Queue<int>();
                                var visited = new HashSet<int>();
                                queue.Enqueue(startBox);
                                visited.Add(startBox);
                                while (queue.Count > 0)
                                {
                                    int cur = queue.Dequeue();
                                    if (boxTexUnits[cur] >= 0 && boxTexUnits[cur] < 8 && textures[boxTexUnits[cur]].HasValue)
                                    {
                                        if (!units.Contains(boxTexUnits[cur]))
                                            units.Add(boxTexUnits[cur]);
                                        continue;
                                    }
                                    if (boxTypes[cur] != BoxTypeMultiply) continue;
                                    var inc = incomingByBox[cur];
                                    if (inc == null) continue;
                                    foreach (var (prev, _) in inc)
                                    {
                                        if (visited.Add(prev))
                                            queue.Enqueue(prev);
                                    }
                                }
                            }

                            void InspectDiffuseTint(int startBox)
                            {
                                // Only propagate direct COLOR / THING_COLOR nodes or nodes feeding a MULTIPLY chain
                                // so MIX/BLEND shader tricks don't over-darken textured materials.
                                var stack = new Stack<int>();
                                var visited = new HashSet<int>();
                                stack.Push(startBox);
                                visited.Add(startBox);
                                while (stack.Count > 0)
                                {
                                    int cur = stack.Pop();
                                    if (boxTypes[cur] == BoxTypeThingColor)
                                    {
                                        usesThingColor = true;
                                        continue;
                                    }
                                    if (boxTypes[cur] == BoxTypeColor && boxColors[cur].HasValue)
                                    {
                                        var c = boxColors[cur]!.Value;
                                        diffuseColorTint = diffuseColorTint.HasValue
                                            ? new PlanetColorRgba(
                                                diffuseColorTint.Value.R * c.R,
                                                diffuseColorTint.Value.G * c.G,
                                                diffuseColorTint.Value.B * c.B,
                                                diffuseColorTint.Value.A * c.A)
                                            : c;
                                        continue;
                                    }
                                    if (boxTypes[cur] == BoxTypeConstant)
                                    {
                                        var np = parsedNodes[cur].Params;
                                        float s = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 1f;
                                        if (float.IsFinite(s))
                                        {
                                            float cs = Math.Clamp(s, 0f, 1f);
                                            diffuseColorTint = diffuseColorTint.HasValue
                                                ? new PlanetColorRgba(
                                                    diffuseColorTint.Value.R * cs,
                                                    diffuseColorTint.Value.G * cs,
                                                    diffuseColorTint.Value.B * cs,
                                                    diffuseColorTint.Value.A)
                                                : new PlanetColorRgba(cs, cs, cs, 1f);
                                        }
                                        continue;
                                    }
                                    if (boxTypes[cur] is BoxTypeConstant2 or BoxTypeConstant3 or BoxTypeConstant4)
                                    {
                                        var np = parsedNodes[cur].Params;
                                        int cbt = boxTypes[cur];
                                        float cr = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 1f;
                                        float cg = np.Length > 1 ? BitConverter.Int32BitsToSingle(np[1]) : cr;
                                        float cb = cbt >= BoxTypeConstant3 && np.Length > 2 ? BitConverter.Int32BitsToSingle(np[2]) : 0f;
                                        float ca = cbt == BoxTypeConstant4 && np.Length > 3 ? BitConverter.Int32BitsToSingle(np[3]) : 1f;
                                        if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                                        {
                                            cr = Math.Clamp(cr, 0f, 1f);
                                            cg = Math.Clamp(cg, 0f, 1f);
                                            cb = Math.Clamp(cb, 0f, 1f);
                                            ca = Math.Clamp(ca, 0f, 1f);
                                            diffuseColorTint = diffuseColorTint.HasValue
                                                ? new PlanetColorRgba(
                                                    diffuseColorTint.Value.R * cr,
                                                    diffuseColorTint.Value.G * cg,
                                                    diffuseColorTint.Value.B * cb,
                                                    diffuseColorTint.Value.A * ca)
                                                : new PlanetColorRgba(cr, cg, cb, ca);
                                        }
                                        continue;
                                    }
                                    if (boxTypes[cur] == BoxTypeMultiply)
                                    {
                                        var inc = incomingByBox[cur];
                                        if (inc == null) continue;
                                        foreach (var (prev, _) in inc)
                                        {
                                            if (visited.Add(prev))
                                                stack.Push(prev);
                                        }
                                    }
                                }
                            }

                            bool HasUpstreamAnimatedColor(int startBox)
                            {
                                var q = new Queue<int>();
                                var vis = new HashSet<int>();
                                q.Enqueue(startBox);
                                vis.Add(startBox);
                                while (q.Count > 0)
                                {
                                    int cur = q.Dequeue();
                                    if (boxTypes[cur] == BoxTypeColor && parsedNodes[cur].HasAnimation)
                                        return true;
                                    var inc = incomingByBox[cur];
                                    if (inc == null) continue;
                                    foreach (var (prev, _) in inc)
                                    {
                                        if (vis.Add(prev))
                                            q.Enqueue(prev);
                                    }
                                }
                                return false;
                            }

                            PlanetColorRgba? InspectConstantColorChain(int startBox)
                            {
                                PlanetColorRgba? tint = null;
                                var stack = new Stack<int>();
                                var visited = new HashSet<int>();
                                stack.Push(startBox);
                                visited.Add(startBox);
                                while (stack.Count > 0)
                                {
                                    int cur = stack.Pop();
                                    if (boxTypes[cur] == BoxTypeColor && boxColors[cur].HasValue)
                                    {
                                        var c = boxColors[cur]!.Value;
                                        tint = tint.HasValue
                                            ? new PlanetColorRgba(
                                                tint.Value.R * c.R,
                                                tint.Value.G * c.G,
                                                tint.Value.B * c.B,
                                                tint.Value.A * c.A)
                                            : c;
                                        continue;
                                    }
                                    if (boxTypes[cur] == BoxTypeMultiply)
                                    {
                                        var inc = incomingByBox[cur];
                                        if (inc == null) continue;
                                        foreach (var (prev, _) in inc)
                                        {
                                            if (visited.Add(prev))
                                                stack.Push(prev);
                                        }
                                    }
                                }
                                return tint;
                            }

                            bool HasAnyUpstreamTexture(int startBox, int depth)
                            {
                                if (depth > 8 || startBox < 0 || startBox >= boxCount) return false;
                                if (boxTexUnits[startBox] >= 0 && boxTexUnits[startBox] < 8 && textures[boxTexUnits[startBox]].HasValue)
                                    return true;
                                var inc = incomingByBox[startBox];
                                if (inc == null) return false;
                                foreach (var (prev, prevPortTo) in inc)
                                {
                                    if (boxTypes[startBox] == BoxTypeMix && prevPortTo == 2) continue;
                                    if (HasAnyUpstreamTexture(prev, depth + 1)) return true;
                                }
                                return false;
                            }

                            float ComputeReflectMixWeight(int startBox, int depth)
                            {
                                if (depth > 8 || startBox < 0 || startBox >= boxCount) return 1.0f;
                                int bt = boxTypes[startBox];
                                var inc = incomingByBox[startBox];
                                if (bt == BoxTypeMix && inc != null)
                                {
                                    int in0 = -1, in1 = -1, in2 = -1;
                                    foreach (var (prev, prevPortTo) in inc)
                                    {
                                        if (prevPortTo == 0) in0 = prev;
                                        else if (prevPortTo == 1) in1 = prev;
                                        else if (prevPortTo == 2) in2 = prev;
                                    }
                                    // Only evaluate static MIX factor when port 2 is not dynamically wired.
                                    if (in2 < 0)
                                    {
                                        var nodeParams = parsedNodes[startBox].Params;
                                        float w = nodeParams.Length > 0 ? BitConverter.Int32BitsToSingle(nodeParams[0]) : 0.5f;
                                        w = float.IsFinite(w) ? Math.Clamp(w, 0f, 1f) : 0.5f;
                                        bool tex0 = in0 >= 0 && HasAnyUpstreamTexture(in0, depth + 1);
                                        bool tex1 = in1 >= 0 && HasAnyUpstreamTexture(in1, depth + 1);
                                        if (!tex0 && tex1)
                                            return w * ComputeReflectMixWeight(in1, depth + 1);
                                        if (tex0 && !tex1)
                                            return (1f - w) * ComputeReflectMixWeight(in0, depth + 1);
                                    }
                                    return 1.0f;
                                }
                                if (bt == BoxTypeMultiply && inc != null)
                                {
                                    float weight = 1.0f;
                                    foreach (var (prev, _) in inc)
                                    {
                                        if (boxTypes[prev] == BoxTypeConstant)
                                        {
                                            var np = parsedNodes[prev].Params;
                                            float s = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 1f;
                                            if (float.IsFinite(s)) weight *= Math.Clamp(s, 0f, 1f);
                                        }
                                        else if (boxTypes[prev] == BoxTypeColor && boxColors[prev].HasValue)
                                        {
                                            var c = boxColors[prev]!.Value;
                                            weight *= Math.Clamp(Math.Max(c.R, Math.Max(c.G, c.B)), 0f, 1f);
                                        }
                                        else
                                        {
                                            weight *= ComputeReflectMixWeight(prev, depth + 1);
                                        }
                                    }
                                    return weight;
                                }
                                return 1.0f;
                            }

                            static int ParseSwizzleChannel(string sw)
                            {
                                if (string.IsNullOrEmpty(sw)) return -1;
                                return sw[0] switch
                                {
                                    'x' or 'r' or 'X' or 'R' => 0,
                                    'y' or 'g' or 'Y' or 'G' => 1,
                                    'z' or 'b' or 'Z' or 'B' => 2,
                                    'w' or 'a' or 'W' or 'A' => 3,
                                    _ => -1
                                };
                            }

                            (bool Valid, bool HasStatic, PlanetColorRgba StaticColor, bool HasThing, PlanetColorRgba ThingScale)
                                EvalEmissiveTint(int box, int depth)
                            {
                                if (depth > 8 || box < 0 || box >= boxCount)
                                    return (false, false, default, false, default);

                                int bt = boxTypes[box];
                                if (bt == BoxTypeThingColor)
                                    return (true, false, default, true, new PlanetColorRgba(1f, 1f, 1f, 1f));

                                if (bt == BoxTypeColor && boxColors[box].HasValue)
                                    return (true, true, boxColors[box]!.Value, false, default);

                                if (bt == BoxTypeConstant)
                                {
                                    var np = parsedNodes[box].Params;
                                    if (np.Length > 0)
                                    {
                                        float s = BitConverter.Int32BitsToSingle(np[0]);
                                        if (float.IsFinite(s))
                                            return (true, true, new PlanetColorRgba(s, s, s, 1f), false, default);
                                    }
                                    return (false, false, default, false, default);
                                }

                                var inc = incomingByBox[box];
                                if (bt == BoxTypeMultiply && inc != null)
                                {
                                    bool anyValid = false;
                                    bool hasStatic = false;
                                    bool hasThing = false;
                                    var sCol = new PlanetColorRgba(1f, 1f, 1f, 1f);
                                    var tCol = new PlanetColorRgba(1f, 1f, 1f, 1f);
                                    foreach (var (prev, _) in inc)
                                    {
                                        var ev = EvalEmissiveTint(prev, depth + 1);
                                        if (!ev.Valid) continue;
                                        anyValid = true;
                                        if (ev.HasThing && !ev.HasStatic)
                                        {
                                            hasThing = true;
                                            tCol = new PlanetColorRgba(tCol.R * ev.ThingScale.R, tCol.G * ev.ThingScale.G, tCol.B * ev.ThingScale.B, tCol.A * ev.ThingScale.A);
                                        }
                                        else if (ev.HasStatic && !ev.HasThing)
                                        {
                                            hasStatic = true;
                                            sCol = new PlanetColorRgba(sCol.R * ev.StaticColor.R, sCol.G * ev.StaticColor.G, sCol.B * ev.StaticColor.B, sCol.A * ev.StaticColor.A);
                                        }
                                        else if (ev.HasThing && ev.HasStatic)
                                        {
                                            hasThing = true;
                                            float r0 = ev.StaticColor.R + ev.ThingScale.R;
                                            float g0 = ev.StaticColor.G + ev.ThingScale.G;
                                            float b0 = ev.StaticColor.B + ev.ThingScale.B;
                                            tCol = new PlanetColorRgba(tCol.R * r0, tCol.G * g0, tCol.B * b0, 1f);
                                        }
                                    }
                                    if (!anyValid)
                                        return (false, false, default, false, default);
                                    if (hasThing && hasStatic)
                                    {
                                        return (true, false, default, true, new PlanetColorRgba(
                                            tCol.R * sCol.R, tCol.G * sCol.G, tCol.B * sCol.B, 1f));
                                    }
                                    return (true, hasStatic, sCol, hasThing, tCol);
                                }

                                if (bt == BoxTypeMix && inc != null)
                                {
                                    int in0 = -1, in1 = -1, in2 = -1;
                                    foreach (var (prev, prevPortTo) in inc)
                                    {
                                        if (prevPortTo == 0) in0 = prev;
                                        else if (prevPortTo == 1) in1 = prev;
                                        else if (prevPortTo == 2) in2 = prev;
                                    }
                                    if (in0 >= 0 && in1 >= 0 && in2 < 0)
                                    {
                                        var ev0 = EvalEmissiveTint(in0, depth + 1);
                                        var ev1 = EvalEmissiveTint(in1, depth + 1);
                                        if (ev0.Valid && ev1.Valid)
                                        {
                                            var np = parsedNodes[box].Params;
                                            float w = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 0.5f;
                                            w = float.IsFinite(w) ? Math.Clamp(w, 0f, 1f) : 0.5f;
                                            float invW = 1f - w;
                                            bool hasStatic = ev0.HasStatic || ev1.HasStatic;
                                            bool hasThing = ev0.HasThing || ev1.HasThing;
                                            var sCol = new PlanetColorRgba(
                                                (ev0.HasStatic ? ev0.StaticColor.R : 0f) * invW + (ev1.HasStatic ? ev1.StaticColor.R : 0f) * w,
                                                (ev0.HasStatic ? ev0.StaticColor.G : 0f) * invW + (ev1.HasStatic ? ev1.StaticColor.G : 0f) * w,
                                                (ev0.HasStatic ? ev0.StaticColor.B : 0f) * invW + (ev1.HasStatic ? ev1.StaticColor.B : 0f) * w,
                                                (ev0.HasStatic ? ev0.StaticColor.A : 1f) * invW + (ev1.HasStatic ? ev1.StaticColor.A : 1f) * w);
                                            var tCol = new PlanetColorRgba(
                                                (ev0.HasThing ? ev0.ThingScale.R : 0f) * invW + (ev1.HasThing ? ev1.ThingScale.R : 0f) * w,
                                                (ev0.HasThing ? ev0.ThingScale.G : 0f) * invW + (ev1.HasThing ? ev1.ThingScale.G : 0f) * w,
                                                (ev0.HasThing ? ev0.ThingScale.B : 0f) * invW + (ev1.HasThing ? ev1.ThingScale.B : 0f) * w,
                                                1f);
                                            return (true, hasStatic, sCol, hasThing, tCol);
                                        }
                                    }
                                }

                                return (false, false, default, false, default);
                            }

                            void InspectEmissiveTint(int startBox)
                            {
                                var ev = EvalEmissiveTint(startBox, 0);
                                if (!ev.Valid) return;

                                bool hasNonZeroStatic = ev.HasStatic &&
                                    (ev.StaticColor.R > 1e-4f || ev.StaticColor.G > 1e-4f || ev.StaticColor.B > 1e-4f);

                                if (ev.HasThing)
                                {
                                    emissiveUsesThingColor = true;
                                    var combined = hasNonZeroStatic
                                        ? new PlanetColorRgba(
                                            ev.StaticColor.R + ev.ThingScale.R,
                                            ev.StaticColor.G + ev.ThingScale.G,
                                            ev.StaticColor.B + ev.ThingScale.B,
                                            1f)
                                        : new PlanetColorRgba(ev.ThingScale.R, ev.ThingScale.G, ev.ThingScale.B, 1f);
                                    bool isIdentity = MathF.Abs(combined.R - 1f) < 1e-4f &&
                                                      MathF.Abs(combined.G - 1f) < 1e-4f &&
                                                      MathF.Abs(combined.B - 1f) < 1e-4f;
                                    if (!isIdentity || emissiveColorTint.HasValue)
                                    {
                                        emissiveColorTint = emissiveColorTint.HasValue
                                            ? new PlanetColorRgba(
                                                emissiveColorTint.Value.R * combined.R,
                                                emissiveColorTint.Value.G * combined.G,
                                                emissiveColorTint.Value.B * combined.B,
                                                emissiveColorTint.Value.A * combined.A)
                                            : combined;
                                    }
                                }
                                else if (ev.HasStatic)
                                {
                                    emissiveColorTint = emissiveColorTint.HasValue
                                        ? new PlanetColorRgba(
                                            emissiveColorTint.Value.R * ev.StaticColor.R,
                                            emissiveColorTint.Value.G * ev.StaticColor.G,
                                            emissiveColorTint.Value.B * ev.StaticColor.B,
                                            emissiveColorTint.Value.A * ev.StaticColor.A)
                                        : ev.StaticColor;
                                }
                            }

                            foreach (var (boxFrom, portTo, swizzle) in outputWires)
                            {
                                switch (portTo)
                                {
                                    case BrdfPortDiffuse:
                                        if (diffuseOutputBox < 0)
                                            diffuseOutputBox = boxFrom;
                                        if (diffuseTextureSlot < 0)
                                            diffuseTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        if (!isDiffuseColorAnimated && HasUpstreamAnimatedColor(boxFrom))
                                            isDiffuseColorAnimated = true;
                                        InspectDiffuseTint(boxFrom);
                                        break;
                                    case BrdfPortOpacity:
                                        hasOpacityPort = true;
                                        if (opacityOutputBox < 0)
                                            opacityOutputBox = boxFrom;
                                        if (opacityTextureSlot < 0)
                                            opacityTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        if (opacityChannel < 0)
                                            opacityChannel = ParseSwizzleChannel(swizzle);
                                        if (opacityTextureSlot < 0 && !opacityConstant.HasValue)
                                        {
                                            var oc = InspectConstantColorChain(boxFrom);
                                            if (oc.HasValue)
                                            {
                                                int ch = opacityChannel >= 0 ? opacityChannel : (alphaMode == 4 ? 0 : 3);
                                                float val = ch switch
                                                {
                                                    0 => oc.Value.R,
                                                    1 => oc.Value.G,
                                                    2 => oc.Value.B,
                                                    _ => oc.Value.A
                                                };
                                                if (float.IsFinite(val))
                                                    opacityConstant = Math.Clamp(val, 0f, 1f);
                                            }
                                            else if (boxTypes[boxFrom] == BoxTypeConstant)
                                            {
                                                var np = parsedNodes[boxFrom].Params;
                                                if (np.Length > 0)
                                                {
                                                    float s = BitConverter.Int32BitsToSingle(np[0]);
                                                    if (float.IsFinite(s))
                                                        opacityConstant = Math.Clamp(s, 0f, 1f);
                                                }
                                            }
                                        }
                                        break;
                                    case BrdfPortSpecular:
                                        hasSpecularPort = true;
                                        if (specularTextureSlot < 0)
                                            specularTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        if (!specularColorTint.HasValue)
                                            specularColorTint = InspectConstantColorChain(boxFrom);
                                        break;
                                    case BrdfPortBump:
                                        hasBumpPort = true;
                                        if (normalTextureSlot < 0)
                                            normalTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        if (normal2TextureSlot < 0 && normalTextureSlot >= 0)
                                        {
                                            var normUnits = new List<int>();
                                            CollectUpstreamTextureUnits(boxFrom, normUnits);
                                            foreach (int u in normUnits)
                                            {
                                                if (u != normalTextureSlot)
                                                {
                                                    normal2TextureSlot = u;
                                                    break;
                                                }
                                            }
                                            // Also detect two distinct TEXTURE_SAMPLE boxes sharing the same unit
                                            // (e.g. proc_cosmos_popov_white_glassy.gmat's dual-scrolling b11 * b12 normal maps).
                                            if (normal2TextureSlot < 0)
                                            {
                                                int sameUnitBoxes = 0;
                                                var nq = new Queue<int>();
                                                var nvis = new HashSet<int>();
                                                nq.Enqueue(boxFrom);
                                                nvis.Add(boxFrom);
                                                while (nq.Count > 0)
                                                {
                                                    int cur = nq.Dequeue();
                                                    if (boxTypes[cur] == BoxTypeTextureSample && boxTexUnits[cur] == normalTextureSlot)
                                                    {
                                                        sameUnitBoxes++;
                                                        if (sameUnitBoxes >= 2)
                                                        {
                                                            normal2TextureSlot = normalTextureSlot;
                                                            break;
                                                        }
                                                    }
                                                    if (incomingByBox[cur] is { } ninc)
                                                    {
                                                        foreach (var (prev, _) in ninc)
                                                        {
                                                            if (nvis.Add(prev)) nq.Enqueue(prev);
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                        break;
                                    case BrdfPortSelfIllumination:
                                        hasSelfIlluminationPort = true;
                                        if (selfIlluminationOutputBox < 0)
                                            selfIlluminationOutputBox = boxFrom;
                                        if (selfIlluminationTextureSlot < 0)
                                            selfIlluminationTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        if (selfIlluminationMaskTextureSlot < 0 && selfIlluminationTextureSlot >= 0)
                                        {
                                            var emUnits = new List<int>();
                                            CollectUpstreamTextureUnits(boxFrom, emUnits);
                                            foreach (int u in emUnits)
                                            {
                                                if (u != selfIlluminationTextureSlot)
                                                {
                                                    selfIlluminationMaskTextureSlot = u;
                                                    break;
                                                }
                                            }
                                            // Also detect two distinct TEXTURE_SAMPLE boxes multiplying the same unit
                                            // (e.g. dcc_proc_lava.gmat: box[1](scale=1,b1) * box[2](scale=0.5,b2)).
                                            if (selfIlluminationMaskTextureSlot < 0)
                                            {
                                                var eq = new Queue<int>();
                                                var evis = new HashSet<int>();
                                                eq.Enqueue(boxFrom);
                                                evis.Add(boxFrom);
                                                int sameUnitBoxes = 0;
                                                while (eq.Count > 0)
                                                {
                                                    int cur = eq.Dequeue();
                                                    if (boxTypes[cur] == BoxTypeTextureSample && boxTexUnits[cur] == selfIlluminationTextureSlot)
                                                    {
                                                        sameUnitBoxes++;
                                                        if (sameUnitBoxes >= 2)
                                                        {
                                                            selfIlluminationMaskTextureSlot = selfIlluminationTextureSlot;
                                                            break;
                                                        }
                                                    }
                                                    if (boxTypes[cur] is BoxTypeMultiply or BoxTypeAdd && incomingByBox[cur] is { } einc)
                                                    {
                                                        foreach (var (prev, _) in einc)
                                                        {
                                                            if (evis.Add(prev)) eq.Enqueue(prev);
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                        if (!isEmissiveColorAnimated && HasUpstreamAnimatedColor(boxFrom))
                                            isEmissiveColorAnimated = true;
                                        // Detect animated emissive masks (e.g. fade_scroll.tex on unit 3 in launchshirt_to.gmat)
                                        // separately so they don't hijack the static diffuse UV scroll.
                                        if (!hasEmissiveMaskAnimation && HasUpstreamAnimatedTexture(boxFrom, diffuseTextureSlot))
                                            hasEmissiveMaskAnimation = true;
                                        InspectEmissiveTint(boxFrom);
                                        InspectEmissiveFresnelAdd(boxFrom);
                                        break;
                                    case BrdfPortRimLight:
                                        hasRimLightPort = true;
                                        break;
                                    case BrdfPortReflect:
                                        hasReflectPort = true;
                                        if (reflectTextureSlot < 0)
                                            reflectTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        reflectMixWeight = Math.Clamp(ComputeReflectMixWeight(boxFrom, 0), 0f, 1f);
                                        InspectReflectTint(boxFrom, 0);
                                        break;
                                    case BrdfPortSt7:
                                        hasSt7Port = true;
                                        InspectSt7Chain(boxFrom);
                                        break;
                                    case BrdfPortAniso:
                                        hasAnisoPort = true;
                                        if (anisoTextureSlot < 0)
                                            anisoTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        break;
                                    case BrdfPortFuzz:
                                        hasFuzzPort = true;
                                        break;
                                    case BrdfPortColorCorrection:
                                        hasColorCorrectionPort = true;
                                        if (colorCorrectionTextureSlot < 0)
                                            colorCorrectionTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        break;
                                    case BrdfPortToonRamp:
                                        hasToonRampPort = true;
                                        if (toonRampTextureSlot < 0)
                                            toonRampTextureSlot = FindUpstreamTextureUnit(boxFrom);
                                        break;
                                }
                            }

                            void InspectReflectTint(int startBox, int depth)
                            {
                                if (depth > 8 || startBox < 0 || startBox >= boxCount) return;
                                int bt = boxTypes[startBox];
                                var inc = incomingByBox[startBox];
                                if (bt == BoxTypeThingColor)
                                {
                                    reflectUsesThingColor = true;
                                    return;
                                }
                                if (bt == BoxTypeColor && boxColors[startBox].HasValue)
                                {
                                    var c = boxColors[startBox]!.Value;
                                    reflectColorTint = reflectColorTint.HasValue
                                        ? new PlanetColorRgba(
                                            reflectColorTint.Value.R * c.R,
                                            reflectColorTint.Value.G * c.G,
                                            reflectColorTint.Value.B * c.B,
                                            reflectColorTint.Value.A * c.A)
                                        : c;
                                    return;
                                }
                                if (bt == BoxTypeMultiply && inc != null)
                                {
                                    foreach (var (prev, _) in inc)
                                        InspectReflectTint(prev, depth + 1);
                                    return;
                                }
                                if (bt == BoxTypeMix && inc != null)
                                {
                                    int in0 = -1, in1 = -1;
                                    foreach (var (prev, prevPortTo) in inc)
                                    {
                                        if (prevPortTo == 0) in0 = prev;
                                        else if (prevPortTo == 1) in1 = prev;
                                    }
                                    bool tex0 = in0 >= 0 && HasAnyUpstreamTexture(in0, depth + 1);
                                    bool tex1 = in1 >= 0 && HasAnyUpstreamTexture(in1, depth + 1);
                                    if (!tex0 && tex1) InspectReflectTint(in1, depth + 1);
                                    else if (tex0 && !tex1) InspectReflectTint(in0, depth + 1);
                                }
                            }

                            void InspectEmissiveFresnelAdd(int startBox)
                            {
                                if (startBox < 0 || startBox >= boxCount) return;
                                if (boxTypes[startBox] != BoxTypeAdd || incomingByBox[startBox] is not { } addInc)
                                    return;
                                foreach (var (branch, _) in addInc)
                                {
                                    bool foundFresnel = false;
                                    float fPow = 1.0f;
                                    bool hasColor = false;
                                    var fCol = new PlanetColorRgba(1f, 1f, 1f, 1f);
                                    var st = new Stack<int>();
                                    var vis = new HashSet<int>();
                                    st.Push(branch);
                                    vis.Add(branch);
                                    bool onlyMulFresCol = true;
                                    while (st.Count > 0)
                                    {
                                        int cur = st.Pop();
                                        int bt = boxTypes[cur];
                                        if (bt == BoxTypeFresnel)
                                        {
                                            foundFresnel = true;
                                            var np = parsedNodes[cur].Params;
                                            float p = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 1.0f;
                                            if (float.IsFinite(p) && p > 0.001f) fPow = Math.Clamp(p, 0.01f, 8.0f);
                                            continue;
                                        }
                                        if (bt == BoxTypeColor && boxColors[cur].HasValue)
                                        {
                                            var c = boxColors[cur]!.Value;
                                            hasColor = true;
                                            fCol = new PlanetColorRgba(fCol.R * c.R, fCol.G * c.G, fCol.B * c.B, 1f);
                                            continue;
                                        }
                                        if (bt == BoxTypeConstant && parsedNodes[cur].Params.Length > 0)
                                        {
                                            float s = BitConverter.Int32BitsToSingle(parsedNodes[cur].Params[0]);
                                            if (float.IsFinite(s))
                                            {
                                                s = Math.Clamp(s, 0f, 4f);
                                                hasColor = true;
                                                fCol = new PlanetColorRgba(fCol.R * s, fCol.G * s, fCol.B * s, 1f);
                                            }
                                            continue;
                                        }
                                        if (bt == BoxTypeMultiply && incomingByBox[cur] is { } minc)
                                        {
                                            foreach (var (prev, _) in minc)
                                            {
                                                if (vis.Add(prev)) st.Push(prev);
                                            }
                                            continue;
                                        }
                                        onlyMulFresCol = false;
                                        break;
                                    }
                                    if (onlyMulFresCol && foundFresnel)
                                    {
                                        emissiveFresnelPower = fPow;
                                        emissiveFresnelColor = hasColor ? fCol : new PlanetColorRgba(1f, 1f, 1f, 1f);
                                        break;
                                    }
                                }
                            }

                            bool HasUpstreamAnimatedTexture(int startBox, int excludeTexUnit)
                            {
                                var stack = new Stack<int>();
                                var visited = new HashSet<int>();
                                stack.Push(startBox);
                                visited.Add(startBox);
                                while (stack.Count > 0)
                                {
                                    int cur = stack.Pop();
                                    if (boxTypes[cur] == BoxTypeTextureSample &&
                                        boxTexUnits[cur] != excludeTexUnit &&
                                        parsedNodes[cur].HasAnimation)
                                    {
                                        return true;
                                    }
                                    var inc = incomingByBox[cur];
                                    if (inc == null) continue;
                                    foreach (var (prev, _) in inc)
                                    {
                                        if (visited.Add(prev))
                                            stack.Push(prev);
                                    }
                                }
                                return false;
                            }

                            void InspectSt7Chain(int startBox)
                            {
                                var stack = new Stack<int>();
                                var visited = new HashSet<int>();
                                stack.Push(startBox);
                                visited.Add(startBox);
                                while (stack.Count > 0)
                                {
                                    int cur = stack.Pop();
                                    int bt = boxTypes[cur];
                                    if (bt == BoxTypeColor && boxColors[cur].HasValue)
                                    {
                                        var np = parsedNodes[cur].Params;
                                        float cr = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : boxColors[cur]!.Value.R;
                                        float cg = np.Length > 1 ? BitConverter.Int32BitsToSingle(np[1]) : boxColors[cur]!.Value.G;
                                        float cb = np.Length > 2 ? BitConverter.Int32BitsToSingle(np[2]) : boxColors[cur]!.Value.B;
                                        float ca = np.Length > 3 ? BitConverter.Int32BitsToSingle(np[3]) : boxColors[cur]!.Value.A;
                                        cr = float.IsFinite(cr) ? Math.Clamp(cr, 0f, 4f) : 0f;
                                        cg = float.IsFinite(cg) ? Math.Clamp(cg, 0f, 4f) : 0f;
                                        cb = float.IsFinite(cb) ? Math.Clamp(cb, 0f, 4f) : 0f;
                                        ca = float.IsFinite(ca) ? Math.Clamp(ca, 0f, 1f) : 1f;
                                        st7Color = st7Color.HasValue
                                            ? new PlanetColorRgba(
                                                st7Color.Value.R + cr,
                                                st7Color.Value.G + cg,
                                                st7Color.Value.B + cb,
                                                Math.Clamp(st7Color.Value.A + ca, 0f, 1f))
                                            : new PlanetColorRgba(cr, cg, cb, ca);
                                        continue;
                                    }
                                    if (bt == BoxTypeFresnel)
                                    {
                                        st7UsesFresnel = true;
                                        var np = parsedNodes[cur].Params;
                                        float fp = np.Length > 0 ? BitConverter.Int32BitsToSingle(np[0]) : 1.0f;
                                        if (float.IsFinite(fp) && fp > 0.01f)
                                            st7FresnelPower = Math.Clamp(fp, 0.1f, 8.0f);
                                        continue;
                                    }
                                    if (bt is BoxTypeAdd or BoxTypeMultiply)
                                    {
                                        var inc = incomingByBox[cur];
                                        if (inc == null) continue;
                                        foreach (var (prev, _) in inc)
                                        {
                                            if (visited.Add(prev))
                                                stack.Push(prev);
                                        }
                                    }
                                }
                            }

                            // Detect multi-node / multi-texture DIFFUSE graphs that benefit from exact baking.
                            if (diffuseOutputBox >= 0 && diffuseOutputBox < boxCount)
                            {
                                var texSlotSet = new HashSet<int>();
                                var seen = new HashSet<int>();
                                var st = new Stack<int>();
                                st.Push(diffuseOutputBox);
                                seen.Add(diffuseOutputBox);
                                bool complexOp = false;
                                while (st.Count > 0)
                                {
                                    int cur = st.Pop();
                                    int bt = boxTypes[cur];
                                    if (bt is BoxTypeMix or BoxTypeBlend or BoxTypeAdd or BoxTypeMultiplyAdd
                                        or BoxTypeMakeFloat2 or BoxTypeMakeFloat3 or BoxTypeMakeFloat4
                                        or BoxTypeExponent or BoxTypeConstant or BoxTypeConstant2
                                        or BoxTypeConstant3 or BoxTypeConstant4)
                                    {
                                        complexOp = true;
                                    }
                                    if (bt == BoxTypeTextureSample && boxTexUnits[cur] >= 0 && boxTexUnits[cur] < 8 && textures[boxTexUnits[cur]].HasValue)
                                    {
                                        texSlotSet.Add(boxTexUnits[cur]);
                                    }
                                    var inc = incomingByBox[cur];
                                    if (inc == null) continue;
                                    foreach (var (prev, _) in inc)
                                    {
                                        if (seen.Add(prev))
                                            st.Push(prev);
                                    }
                                }
                                diffuseTextureSlots = [.. texSlotSet];
                                hasComplexDiffuseGraph = complexOp || texSlotSet.Count > 1;

                                // Detect MULTIPLY(texA, texB) on distinct UV channels (e.g. Christmas card / bell)
                                // or two distinct TEXTURE_SAMPLE nodes inside a MULTIPLY chain with THING_COLOR
                                // (e.g. proc_garage_liquid_moving_glassy.gmat's b1 * b2 * THING_COLOR).
                                if (boxTypes[diffuseOutputBox] == BoxTypeMultiply)
                                {
                                    var diffTexBoxes = new List<int>(2);
                                    var qStack = new Stack<int>();
                                    var qVis = new HashSet<int>();
                                    bool onlyMulAndColor = true;
                                    qStack.Push(diffuseOutputBox);
                                    qVis.Add(diffuseOutputBox);
                                    while (qStack.Count > 0)
                                    {
                                        int cur = qStack.Pop();
                                        int cbt = boxTypes[cur];
                                        if (cbt == BoxTypeTextureSample)
                                        {
                                            int cu = boxTexUnits[cur];
                                            if (cu >= 0 && cu < 8 && textures[cu].HasValue)
                                                diffTexBoxes.Add(cur);
                                            continue;
                                        }
                                        if (cbt is BoxTypeThingColor or BoxTypeColor)
                                            continue;
                                        if (cbt == BoxTypeMultiply && incomingByBox[cur] is { } mulPrev)
                                        {
                                            foreach (var (prev, _) in mulPrev)
                                            {
                                                if (qVis.Add(prev)) qStack.Push(prev);
                                            }
                                            continue;
                                        }
                                        onlyMulAndColor = false;
                                        break;
                                    }

                                    if (onlyMulAndColor && diffTexBoxes.Count == 2)
                                    {
                                        int b0 = diffTexBoxes[0];
                                        int b1 = diffTexBoxes[1];
                                        int u0 = boxTexUnits[b0];
                                        int u1 = boxTexUnits[b1];
                                        int c0 = parsedNodes[b0].Params.Length > 4 ? parsedNodes[b0].Params[4] : 0;
                                        int c1 = parsedNodes[b1].Params.Length > 4 ? parsedNodes[b1].Params[4] : 0;
                                        static bool HasDistinctUvTransform(MaterialGraphNode a, MaterialGraphNode b)
                                        {
                                            if (a.SubType != b.SubType) return true;
                                            int[] pa = a.Params, pb = b.Params;
                                            int[] idxs = a.SubType == 0 ? [0, 1, 2, 3] : [0, 1, 2, 3, 6, 7];
                                            foreach (int k in idxs)
                                            {
                                                float fa = k < pa.Length ? BitConverter.Int32BitsToSingle(pa[k]) : 0f;
                                                float fb = k < pb.Length ? BitConverter.Int32BitsToSingle(pb[k]) : 0f;
                                                if (Math.Abs(fa - fb) > 1e-4f) return true;
                                            }
                                            return false;
                                        }

                                        bool distinctUv = c0 != c1 && (!parsedNodes[b0].HasAnimation || !parsedNodes[b1].HasAnimation);
                                        bool dualSampleSameTex = u0 == u1 && c0 == c1;
                                        bool dualAnimated = parsedNodes[b0].HasAnimation && parsedNodes[b1].HasAnimation;
                                        // Materials like cp_proc_hazard.gmat multiply a 45°-rotated stripe tile (st=1)
                                        // by an unrotated grime/mesh tile (st=0). Baking them into a single 1x1 UV
                                        // square creates aperiodic seams and triggers ghosted seamless blending; keep
                                        // both on the GPU so each texture applies its exact 2x3 affine UV transform.
                                        bool distinctUvTransform = HasDistinctUvTransform(parsedNodes[b0], parsedNodes[b1]);
                                        if (distinctUv || dualSampleSameTex || dualAnimated || distinctUvTransform)
                                        {
                                            hasDualUvDiffuseMultiply = true;
                                            // Keep the animated box on slot 0 (DiffuseTex) so UV scrolling updates it,
                                            // and put the static mask/secondary texture on slot 1 (Diffuse2Tex).
                                            if (parsedNodes[b0].HasAnimation && !parsedNodes[b1].HasAnimation)
                                            {
                                                diffuseTextureSlot = u0;
                                                diffuse2TextureSlot = u1;
                                                diffuse2UvChannel = c1;
                                            }
                                            else if (parsedNodes[b1].HasAnimation && !parsedNodes[b0].HasAnimation)
                                            {
                                                diffuseTextureSlot = u1;
                                                diffuse2TextureSlot = u0;
                                                diffuse2UvChannel = c0;
                                            }
                                            else if (diffuseTextureSlot == u0)
                                            {
                                                diffuse2TextureSlot = u1;
                                                diffuse2UvChannel = c1;
                                            }
                                            else
                                            {
                                                diffuseTextureSlot = u1;
                                                diffuse2TextureSlot = u0;
                                                diffuse2UvChannel = c0;
                                            }

                                            if (selfIlluminationOutputBox == diffuseOutputBox)
                                                selfIlluminationTextureSlot = diffuseTextureSlot;
                                            // When OPACITY is wired to the exact same dual-multiply node (e.g.
                                            // dcc_proc_fireflakes.gmat), PS_Main already computes texCol.a * texCol2.a,
                                            // so binding a single texture to gOpacityTex would drop the other factor.
                                            if (opacityOutputBox == diffuseOutputBox)
                                                opacityTextureSlot = -1;
                                        }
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
                    ShadowCastMode = shadowCastMode,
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
                    HasBumpPort = hasBumpPort,
                    HasSelfIlluminationPort = hasSelfIlluminationPort,
                    HasRimLightPort = hasRimLightPort,
                    HasReflectPort = hasReflectPort,
                    HasSt7Port = hasSt7Port,
                    HasAnisoPort = hasAnisoPort,
                    HasFuzzPort = hasFuzzPort,
                    HasColorCorrectionPort = hasColorCorrectionPort,
                    HasToonRampPort = hasToonRampPort,
                    AnisoTextureSlot = anisoTextureSlot,
                    ColorCorrectionTextureSlot = colorCorrectionTextureSlot,
                    ToonRampTextureSlot = toonRampTextureSlot,
                    St7Color = st7Color,
                    St7UsesFresnel = st7UsesFresnel,
                    St7FresnelPower = st7FresnelPower,
                    DiffuseTextureSlot = diffuseTextureSlot,
                    HasDualUvDiffuseMultiply = hasDualUvDiffuseMultiply,
                    Diffuse2TextureSlot = diffuse2TextureSlot,
                    Diffuse2UvChannel = diffuse2UvChannel,
                    OpacityTextureSlot = opacityTextureSlot,
                    SpecularTextureSlot = specularTextureSlot,
                    NormalTextureSlot = normalTextureSlot,
                    Normal2TextureSlot = normal2TextureSlot,
                    SelfIlluminationTextureSlot = selfIlluminationTextureSlot,
                    SelfIlluminationMaskTextureSlot = selfIlluminationMaskTextureSlot,
                    ReflectTextureSlot = reflectTextureSlot,
                    OpacityChannel = opacityChannel,
                    OpacityConstant = opacityConstant,
                    SpecularColorTint = specularColorTint,
                    ReflectMixWeight = reflectMixWeight,
                    ReflectColorTint = reflectColorTint,
                    ReflectUsesThingColor = reflectUsesThingColor,
                    DiffuseColorTint = diffuseColorTint,
                    UsesThingColor = usesThingColor,
                    EmissiveColorTint = emissiveColorTint,
                    EmissiveUsesThingColor = emissiveUsesThingColor,
                    EmissiveFresnelColor = emissiveFresnelColor,
                    EmissiveFresnelPower = emissiveFresnelPower,
                    GraphNodes = graphNodes,
                    GraphWires = graphWires,
                    DiffuseOutputBox = diffuseOutputBox,
                    HasComplexDiffuseGraph = hasComplexDiffuseGraph,
                    DiffuseTextureSlots = diffuseTextureSlots,
                    Textures = textures,
                    WrapS = wrapS,
                    WrapT = wrapT,
                    TextureBoxes = textureBoxes,
                    ColorAnimations = colorAnimations,
                    IsDiffuseColorAnimated = isDiffuseColorAnimated,
                    IsEmissiveColorAnimated = isEmissiveColorAnimated,
                    HasEmissiveMaskAnimation = hasEmissiveMaskAnimation,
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

        private static byte[] ReadEnumArray(LbpBinaryReader r)
        {
            int count = r.ReadI32();
            if (count < 0 || count > 64 || !r.CanRead(count))
                throw new InvalidOperationException($"Invalid enum array count: {count}");
            return r.ReadBytes(count);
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
