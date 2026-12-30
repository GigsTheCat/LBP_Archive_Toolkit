using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Rendering;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Vortice.D3DCompiler;
using Xunit;

namespace LbpArchiveToolkit.Tests.Rendering;

public sealed class EarthD3D11ShaderTests
{
    [Fact]
    public void SampleOpacityUvTransform_PreservesOffsetWhenClampedAndWrapsWhenRepeating()
    {
        var anim = new MaterialParamAnim(
            "opScroll",
            4, // offset X
            new MaterialAnimKey(0, 0, -0.75f, 0),
            [
                new MaterialAnimKey(0, 0, -0.75f, 0),
                new MaterialAnimKey(0, 0, -0.75f, 0)
            ]);

        var tex0 = new LbpResourceRef(1, string.Empty, 1);
        var tex1 = new LbpResourceRef(2, string.Empty, 1);

        var clampedMat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            OpacityTextureSlot = 1,
            Textures = [tex0, tex1],
            WrapS = [1, 3], // slot 1 = ClampToEdge
            WrapT = [1, 3],
            TextureBoxes = [new MaterialTextureBoxInfo(1, 0, 1f, 1f, 0f, 0f, anim, null)]
        };
        var clamped = clampedMat.SampleOpacityUvTransform(0.0);
        Assert.True(clamped.HasUv);
        Assert.InRange(clamped.OffsetX, 0.74f, 0.76f);

        var animPos = new MaterialParamAnim(
            "opScroll",
            4,
            new MaterialAnimKey(0, 0, 0.75f, 0),
            [
                new MaterialAnimKey(0, 0, 0.75f, 0),
                new MaterialAnimKey(0, 0, 0.75f, 0)
            ]);
        var clampedNegMat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            OpacityTextureSlot = 1,
            Textures = [tex0, tex1],
            WrapS = [1, 3], // ClampToEdge -> keep raw -0.75
            WrapT = [1, 3],
            TextureBoxes = [new MaterialTextureBoxInfo(1, 0, 1f, 1f, 0f, 0f, animPos, null)]
        };
        var clampedNeg = clampedNegMat.SampleOpacityUvTransform(0.0);
        Assert.InRange(clampedNeg.OffsetX, -0.76f, -0.74f);

        var wrapMat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            OpacityTextureSlot = 1,
            Textures = [tex0, tex1],
            WrapS = [1, 1], // Wrap -> wraps -0.75 to 0.25
            WrapT = [1, 1],
            TextureBoxes = [new MaterialTextureBoxInfo(1, 0, 1f, 1f, 0f, 0f, animPos, null)]
        };
        var wrapped = wrapMat.SampleOpacityUvTransform(0.0);
        Assert.InRange(wrapped.OffsetX, 0.24f, 0.26f);
    }

    [Fact]
    public void LbpMaterialData_ClassifiesGlassAndAdditiveBlendModes()
    {
        var glass = new LbpMaterialData { AlphaLayer = 0xC0, AlphaMode = 0 };
        Assert.True(glass.IsGlass);
        Assert.True(glass.IsAlphaBlended);
        Assert.False(glass.IsAdditiveBlend);

        var additive = new LbpMaterialData { AlphaMode = 2 };
        Assert.True(additive.IsAdditiveBlend);
        Assert.False(additive.IsAdditiveNoAlpha);
        Assert.True(additive.IsAlphaBlended);

        var additiveNoAlpha = new LbpMaterialData { AlphaMode = 3 };
        Assert.True(additiveNoAlpha.IsAdditiveBlend);
        Assert.True(additiveNoAlpha.IsAdditiveNoAlpha);

        var opaque = new LbpMaterialData { AlphaLayer = 0, AlphaMode = 0 };
        Assert.False(opaque.IsGlass);
        Assert.False(opaque.IsAdditiveBlend);
        Assert.False(opaque.IsAlphaBlended);
    }

    [Fact]
    public void CreateBadgeIconBitmap_CenterCropsRectangularIconToSquare()
    {
        // 320x180: blue on left/right edges (outside center 180x180), red in the middle.
        const int w = 320, h = 180;
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool inCenter = x >= 70 && x < 250;
                pixels[i] = inCenter ? (byte)0 : (byte)255;     // B
                pixels[i + 1] = 0;                               // G
                pixels[i + 2] = inCenter ? (byte)255 : (byte)0; // R
                pixels[i + 3] = 255;                             // A
            }
        }
        var src = System.Windows.Media.Imaging.BitmapSource.Create(
            w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, w * 4);
        src.Freeze();

        var cropped = EarthD3D11Renderer.CreateBadgeIconBitmap(src, isLocked: false, System.Windows.Media.Colors.Orange);
        Assert.Equal(180, cropped.PixelWidth);
        Assert.Equal(180, cropped.PixelHeight);

        var outPx = new byte[4];
        cropped.CopyPixels(new System.Windows.Int32Rect(0, 90, 1, 1), outPx, 4, 0);
        Assert.Equal(255, outPx[2]); // R
        Assert.Equal(0, outPx[0]);   // B
    }

    [Fact]
    public void CreateBadgeIconBitmap_LockedIcon_IsGrayscaleWithWhiteCenterLock()
    {
        Exception? err = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var pixels = new byte[64 * 64 * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = 20;      // B
                    pixels[i + 1] = 80;  // G
                    pixels[i + 2] = 220; // R (saturated red-orange)
                    pixels[i + 3] = 255;
                }
                var src = System.Windows.Media.Imaging.BitmapSource.Create(
                    64, 64, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 64 * 4);
                src.Freeze();

                var locked = EarthD3D11Renderer.CreateBadgeIconBitmap(src, isLocked: true, System.Windows.Media.Colors.Orange);
                Assert.Equal(256, locked.PixelWidth);
                Assert.Equal(256, locked.PixelHeight);

                var corner = new byte[4];
                locked.CopyPixels(new System.Windows.Int32Rect(8, 8, 1, 1), corner, 4, 0);
                Assert.InRange(Math.Abs(corner[2] - corner[1]), 0, 2);
                Assert.InRange(Math.Abs(corner[1] - corner[0]), 0, 2);

                var center = new byte[4];
                locked.CopyPixels(new System.Windows.Int32Rect(128, 145, 1, 1), center, 4, 0);
                Assert.True(center[2] > 235 && center[1] > 235 && center[0] > 235,
                    $"Expected white lock glyph at center, got RGB=({center[2]},{center[1]},{center[0]})");
            }
            catch (Exception ex)
            {
                err = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(err);
    }

    [Fact]
    public void ResolveSlotPositions_AppliesLargerBadgeSizeAndSubLevelScale()
    {
        var slots = new List<LbpArchiveToolkit.Models.EarthSlotItem>
        {
            new() { Level = new LbpArchiveToolkit.Models.LevelItem { Id = 1, LevelName = "Main" }, LocationX = 1000, LocationY = 16000, HasLocation = true },
            new() { Level = new LbpArchiveToolkit.Models.LevelItem { Id = 2, LevelName = "Sub", IsSubLevel = true }, LocationX = 20000, LocationY = 16000, HasLocation = true },
            new() { Level = new LbpArchiveToolkit.Models.LevelItem { Id = 3, LevelName = "Adv" }, LocationX = 40000, LocationY = 16000, HasLocation = true, IsAdventurePlanet = true }
        };

        var resolved = EarthGeometryHelper.ResolveSlotPositions(slots, EarthProjectionMode.SphericalUInt16, globeRadius: 1.65);
        Assert.Equal(0.165, resolved[0].HalfWidth, 4);
        Assert.Equal(0.165 * 0.85, resolved[1].HalfWidth, 4);
        Assert.Equal(0.165 * 1.28, resolved[2].HalfWidth, 4);
        Assert.True(resolved[1].HalfWidth < resolved[0].HalfWidth);
        Assert.True(resolved[2].HalfWidth > resolved[0].HalfWidth);
    }

    [Fact]
    public void BuildPleatedRosette_BuildsFlatShadedCollarTailsAndInnerRimBehindIcon()
    {
        var center = new System.Windows.Media.Media3D.Point3D(0, 0, 1.71);
        var normal = new System.Windows.Media.Media3D.Vector3D(0, 0, 1);
        var right = new System.Windows.Media.Media3D.Vector3D(1, 0, 0);
        var up = new System.Windows.Media.Media3D.Vector3D(0, 1, 0);
        const double badgeRadius = 0.165;
        const int pleats = 26;

        var (ribbon, rim) = EarthGeometryHelper.BuildPleatedRosette(center, normal, right, up, badgeRadius, pleats);

        // 52 front pleat quads + 52 outer skirt quads + 2 tails (4 tris each)
        Assert.Equal((pleats * 2 * 2 * 4) + (2 * 4 * 3), ribbon.Positions.Count);
        Assert.Equal(ribbon.Positions.Count, ribbon.Normals.Count);
        Assert.True(ribbon.TriangleIndices.Count > 0);
        Assert.True(rim.Positions.Count > 0);
        Assert.Equal(rim.Positions.Count, rim.Normals.Count);

        double maxRibbonZ = ribbon.Positions.Max(p => p.Z);
        double minRibbonY = ribbon.Positions.Min(p => p.Y);
        double maxRimZ = rim.Positions.Max(p => p.Z);
        Assert.True(maxRibbonZ < center.Z, $"Ribbon front ({maxRibbonZ}) should stay behind badge icon ({center.Z}).");
        Assert.True(maxRimZ < center.Z, $"Inner rim ({maxRimZ}) should stay behind badge icon ({center.Z}).");
        Assert.True(minRibbonY < -badgeRadius * 2.0, "Swallowtail ribbon tails should extend cleanly below the pleated collar.");
    }

    [Fact]
    public void TryBakeDiffuse_EvaluatesMixAndThingColorNodes()
    {
        static int F(float v) => BitConverter.SingleToInt32Bits(v);

        var whiteTex = new DecodedStickerImage([255, 255, 255, 255], 1, 1); // BGRA white
        var maskTex = new DecodedStickerImage([255, 255, 255, 255, 0, 0, 0, 255], 2, 1); // left=1, right=0

        var mat = new LbpMaterialData
        {
            HasComplexDiffuseGraph = true,
            DiffuseOutputBox = 3,
            DiffuseTextureSlots = [0, 1],
            WrapS = [1, 1],
            WrapT = [1, 1],
            GraphNodes =
            [
                new MaterialGraphNode(1, 0, [F(1f), F(1f), F(0f), F(0f), 0, 0, 0, 0], false), // tex0
                new MaterialGraphNode(2, 0, [], false),                                       // THING_COLOR
                new MaterialGraphNode(1, 0, [F(1f), F(1f), F(0f), F(0f), 0, 1, 0, 0], false), // tex1 (mask)
                new MaterialGraphNode(12, 0, [F(0.5f), 0, 0, 0, 0, 0, 0, 0], false)           // MIX(tex0, THING_COLOR, mask.r)
            ],
            GraphWires =
            [
                new MaterialGraphWire(0, 3, 0, 0, ""),
                new MaterialGraphWire(1, 3, 0, 1, ""),
                new MaterialGraphWire(2, 3, 0, 2, "r")
            ]
        };

        // Pure blue THING_COLOR (0xFF0000FF)
        var baked = mat.TryBakeDiffuse(new Dictionary<int, DecodedStickerImage> { [0] = whiteTex, [1] = maskTex }, unchecked((int)0xFF0000FF));
        Assert.NotNull(baked);
        Assert.Equal(2, baked!.Value.Width);
        Assert.Equal(1, baked.Value.Height);

        // Left pixel (mask = 1 -> blue: B=255, G=0, R=0)
        Assert.Equal(255, baked.Value.BgraPixels[0]);
        Assert.Equal(0, baked.Value.BgraPixels[1]);
        Assert.Equal(0, baked.Value.BgraPixels[2]);

        // Right pixel (mask = 0 -> white: B=255, G=255, R=255)
        Assert.Equal(255, baked.Value.BgraPixels[4]);
        Assert.Equal(255, baked.Value.BgraPixels[5]);
        Assert.Equal(255, baked.Value.BgraPixels[6]);
    }
    [Fact]
    public void LbpMaterialData_ComputeSpecularPower_MatchesCwlib22xScale()
    {
        var mat = new LbpMaterialData { CosinePower = 2.0f, ReflectionBlur = 1.0f };
        Assert.Equal(44.0, mat.ComputeSpecularPower(), 3);

        var veryGlossy = new LbpMaterialData { CosinePower = 15.0f, ReflectionBlur = 0.1f };
        Assert.Equal(256.0, veryGlossy.ComputeSpecularPower(), 3);
    }

    [Fact]
    public void LbpCommonMeshes_BuildDecorationMatrix_DoesNotDoubleApplyRootLocatorTransform()
    {
        var rootPose = new System.Windows.Media.Media3D.Matrix3D(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            10, 0, 0, 1);
        var bonePose = new System.Windows.Media.Media3D.Matrix3D(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 5, 0, 1);
        var offset = new System.Windows.Media.Media3D.Matrix3D(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 3, 1);

        var asset = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [],
            new System.Windows.Media.Media3D.Point3D(),
            1.0,
            [new LbpMeshBone("root", -1, rootPose, System.Windows.Media.Media3D.Matrix3D.Identity)]);

        // Decorations are rendered unskinned (no InvSkinPoseMatrix), so rootPose must NOT be applied.
        var m = LbpCommonMeshes.BuildDecorationMatrix(asset, offset, bonePose);
        Assert.Equal(0.0, m.OffsetX, 4);
        Assert.Equal(5.0, m.OffsetY, 4);
        Assert.Equal(3.0, m.OffsetZ, 4);
    }

    [Fact]
    public void LbpMaterialData_ApplyKnownLbp1GlassFixup_SetsAlphaLayerAndMode()
    {
        var raw = new LbpMaterialData { AlphaLayer = 0, AlphaMode = 0 };
        var fixedMat = LbpCommonMeshes.ApplyKnownLbp1GlassFixup(raw, 0x5407u);
        Assert.Equal((byte)0xC0, fixedMat.AlphaLayer);
        Assert.Equal((byte)4, fixedMat.AlphaMode);

        var unrelated = LbpCommonMeshes.ApplyKnownLbp1GlassFixup(raw, 0x1234u);
        Assert.Same(raw, unrelated);
    }

    [Fact]
    public void LbpMaterialData_DiffuseMultiplyConstant_FoldsIntoDiffuseColorTint()
    {
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }

        I32(w, 0x2708); // flags
        F32(w, 1.0f);   // alphaTestLevel
        w.Add(0xC0);    // alphaLayer (GLASS)
        w.Add(3);       // alphaMode (ADDITIVE_NO_ALPHA)
        w.Add(0);       // shadowCastMode
        F32(w, 0.0f);   // bumpLevel
        F32(w, 1.0f);   // cosinePower
        F32(w, 0.0f);   // reflectionBlur
        F32(w, 0.01f);  // refractiveIndex
        for (int i = 0; i < 4; i++) I32(w, 0); // blobOffsets (ver < 0x393 -> 8; let's use 0x340 -> 4)
        I32(w, 0);      // ps3BinaryCode len
        for (int i = 0; i < 8; i++) { I32(w, 0); w.Add(0); } // 8 empty texture descriptors
        I32(w, 0);      // wrapS
        I32(w, 0);      // wrapT

        // Boxes: [0] OUTPUT, [1] THING_COLOR, [2] CONSTANT(0.1), [3] MULTIPLY
        I32(w, 4);
        void WriteBox(int type, int p0 = 0)
        {
            I32(w, type);
            I32(w, 8);
            I32(w, p0);
            for (int i = 1; i < 8; i++) I32(w, 0);
            ZeroBytes(w, 16); // x,y,w,h
            I32(w, 0); // subType
            for (int a = 0; a < 2; a++)
            {
                ZeroBytes(w, 16); // base value
                I32(w, 0);        // keys len
                I32(w, 0);        // name len
                w.Add(0);         // mask
            }
        }
        WriteBox(0);
        WriteBox(2);
        WriteBox(4, BitConverter.SingleToInt32Bits(0.1f));
        WriteBox(10);

        // Wires: [1]->[3].0, [2]->[3].1, [3]->[0].0 (DIFFUSE)
        I32(w, 3);
        void WriteWire(int bf, int bt, byte pt)
        {
            I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5);
        }
        WriteWire(1, 3, 0);
        WriteWire(2, 3, 1);
        WriteWire(3, 0, 0);

        var container = new LbpResourceContainer
        {
            RevisionHead = 0x340,
            CompressionFlags = 0,
            Data = [.. w]
        };
        var mat = LbpMaterialData.TryParse(container);
        Assert.NotNull(mat);
        Assert.True(mat!.IsGlass);
        Assert.True(mat.UsesThingColor);
        Assert.NotNull(mat.DiffuseColorTint);
        Assert.Equal(0.1f, mat.DiffuseColorTint!.Value.R, 3);
        Assert.Equal(0.1f, mat.DiffuseColorTint!.Value.G, 3);
        Assert.Equal(0.1f, mat.DiffuseColorTint!.Value.B, 3);
    }

    [Fact]
    public void ShouldUseAdditiveRayPath_SkipsGlassAndEarthLayersButKeepsSparks()
    {
        var lbp2Icicles = new LbpMaterialData { AlphaLayer = 0xC0, AlphaMode = 2 };
        var dccWindow = new LbpMaterialData { AlphaLayer = 0xC0, AlphaMode = 3 };
        var dccSpeed = new LbpMaterialData { AlphaLayer = 0x00, AlphaMode = 3 };
        var sparks = new LbpMaterialData { AlphaLayer = 0x00, AlphaMode = 3 };

        Assert.False(EarthD3D11Renderer.ShouldUseAdditiveRayPath(lbp2Icicles, allowStickerOverlay: false));
        Assert.False(EarthD3D11Renderer.ShouldUseAdditiveRayPath(dccWindow, allowStickerOverlay: true));
        Assert.True(EarthD3D11Renderer.ShouldUseAdditiveRayPath(dccSpeed, allowStickerOverlay: true));
        Assert.True(EarthD3D11Renderer.ShouldUseAdditiveRayPath(sparks, allowStickerOverlay: false));
    }

    [Fact]
    public void LbpMaterialData_SampleSpecularUvTransform_ReturnsSpecularScaleWhenDiffuseIsColorOnly()
    {
        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = -1,
            SpecularTextureSlot = 0,
            DiffuseOutputBox = 6,
            Textures = [new LbpResourceRef(373973, "", 1)],
            TextureBoxes = [new MaterialTextureBoxInfo(0, 0, 0.25f, 0.25f, 0f, 0f, null, null, SubType: 0)]
        };

        var primary = mat.SampleUvTransform(0.0);
        Assert.False(primary.HasUv);

        var spec = mat.SampleSpecularUvTransform(0.0);
        Assert.True(spec.HasUv);
        Assert.Equal(0.25f, spec.ScaleX, 4);
        Assert.Equal(0.25f, spec.ScaleY, 4);
    }

    [Fact]
    public void LbpMaterialData_TryParse_ReadsSt7ColorAndFresnelPort()
    {
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }

        I32(w, 0x2708); // flags
        F32(w, 0.5f);   // alphaTestLevel
        w.Add(0);       // alphaLayer
        w.Add(0);       // alphaMode
        w.Add(1);       // shadowCastMode
        F32(w, 0.3f);   // bumpLevel
        F32(w, 1.0f);   // cosinePower
        F32(w, 1.0f);   // reflectionBlur
        F32(w, 0.01f);  // refractiveIndex
        for (int i = 0; i < 4; i++) I32(w, 0); // blobOffsets (ver 0x340 -> 4)
        I32(w, 0);      // ps3BinaryCode len
        for (int i = 0; i < 8; i++) { I32(w, 0); w.Add(0); } // 8 empty texture descriptors
        I32(w, 0);      // wrapS
        I32(w, 0);      // wrapT

        // Boxes: [0] OUTPUT, [1] COLOR(0.577, 0.888, 1.119, 1.0), [2] FRESNEL(1.0), [3] ADD
        I32(w, 4);
        void WriteBox(int type, int[] prm)
        {
            I32(w, type);
            I32(w, 8);
            for (int i = 0; i < 8; i++) I32(w, i < prm.Length ? prm[i] : 0);
            ZeroBytes(w, 16); // x,y,w,h
            I32(w, 0); // subType
            for (int a = 0; a < 2; a++)
            {
                ZeroBytes(w, 16); // base value
                I32(w, 0);        // keys len
                I32(w, 0);        // name len
                w.Add(0);         // mask
            }
        }
        WriteBox(0, []);
        WriteBox(3, [
            BitConverter.SingleToInt32Bits(0.577f),
            BitConverter.SingleToInt32Bits(0.888f),
            BitConverter.SingleToInt32Bits(1.119f),
            BitConverter.SingleToInt32Bits(1.0f)
        ]);
        WriteBox(18, [BitConverter.SingleToInt32Bits(1.0f)]); // FRESNEL(1.0)
        WriteBox(11, []); // ADD

        I32(w, 3);
        void WriteWire(int bf, int bt, byte pt)
        {
            I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5);
        }
        WriteWire(1, 3, 0);
        WriteWire(2, 3, 1);
        WriteWire(3, 0, 7); // ST7 port

        var container = new LbpResourceContainer
        {
            ResourceMagic = "GMT",
            RevisionHead = 0x340,
            CompressionFlags = 0,
            Data = [.. w]
        };
        var mat = LbpMaterialData.TryParse(container);
        Assert.NotNull(mat);
        Assert.True(mat!.HasSt7Port);
        Assert.True(mat.St7UsesFresnel);
        Assert.Equal(1.0f, mat.St7FresnelPower, 3);
        Assert.NotNull(mat.St7Color);
        Assert.Equal(0.577f, mat.St7Color!.Value.R, 3);
        Assert.Equal(0.888f, mat.St7Color!.Value.G, 3);
        Assert.Equal(1.119f, mat.St7Color!.Value.B, 3);
    }

    [Fact]
    public void LbpMaterialData_PrimaryAnimatedTextureBox_DoesNotStealEmissiveScrollFromStaticDiffuse()
    {
        // Mimic launchshirt_to.gmat: static DIFFUSE on unit 0, animated fade_scroll.tex on unit 3 (SELF_ILLUM).
        var scrollAnim = new MaterialParamAnim(
            "b7",
            8,
            new MaterialAnimKey(0f, 1f, 1f, 0f),
            [new MaterialAnimKey(0f, 1f, 1f, 0f), new MaterialAnimKey(0f, 1f, 1f, -1f)]);

        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            SelfIlluminationTextureSlot = 1,
            HasEmissiveMaskAnimation = true,
            Textures =
            [
                new LbpResourceRef(162224, "", 1),
                new LbpResourceRef(162225, "", 1),
                new LbpResourceRef(162230, "", 1),
                new LbpResourceRef(105766, "", 1)
            ],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(0, 0, 1f, 1f, 0f, 0f, null, null, SubType: 0),
                new MaterialTextureBoxInfo(1, 0, 1f, 1f, 0f, 0f, null, null, SubType: 0),
                new MaterialTextureBoxInfo(3, 0, 1f, 1f, 0f, 0f, scrollAnim, null, SubType: 0)
            ]
        };

        Assert.Null(mat.PrimaryAnimatedTextureBox);
        Assert.False(mat.HasUvAnimation);
        Assert.True(mat.HasAnimation);
        var sample = mat.SampleUvTransform(0.5);
        Assert.Equal(0f, sample.OffsetX, 4);
        Assert.Equal(0f, sample.OffsetY, 4);
    }

    [Fact]
    public void InferPreferredGameVersion_MapsLbpRevisionsToMatchingMeshGame()
    {
        Assert.Equal(1, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0x00000239));
        Assert.Equal(1, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0x00000272));
        Assert.Equal(2, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0x000003A0));
        Assert.Equal(2, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0x000003F8));
        Assert.Equal(3, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0x019703F9));
        Assert.Equal(3, LbpArchiveToolkit.ViewModels.EarthViewerViewModel.InferPreferredGameVersion(0));
    }

    [Fact]
    public void LbpMaterialData_SampleNormalUvTransform_UsesIndependentNormalBoxFlow()
    {
        // Mimic proc_cosmos_popov_white_glassy.gmat: diffuse box 0 pulses scale 1.6->1.0->1.6,
        // while normal box 1 keeps constant scale 1.6 and scrolls monotonically -1.66 -> +0.34.
        var diffAnim = new MaterialParamAnim(
            "b1",
            7,
            new MaterialAnimKey(0f, 1.6f, -1.66f, 0f),
            [
                new MaterialAnimKey(0f, 1.6f, -1.66f, 0f),
                new MaterialAnimKey(0f, 1.0f, -0.225f, 0f),
                new MaterialAnimKey(0f, 1.6f, 0.34f, 0f)
            ]);
        var normAnim = new MaterialParamAnim(
            "b11",
            4,
            new MaterialAnimKey(0f, 1.6f, -1.66f, 0f),
            [
                new MaterialAnimKey(0f, 1.6f, -1.66f, 0f),
                new MaterialAnimKey(0f, 1.6f, -0.66f, 0f),
                new MaterialAnimKey(0f, 1.6f, 0.34f, 0f)
            ]);

        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            NormalTextureSlot = 1,
            Textures = [new LbpResourceRef(1, "", 1), new LbpResourceRef(2, "", 1)],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(0, 0, 1.6f, 1.6f, -1.66f, -1.6f, diffAnim, null, SubType: 1),
                new MaterialTextureBoxInfo(1, 0, 1.6f, 1.6f, -1.66f, -1.6f, normAnim, null, SubType: 1)
            ]
        };

        Assert.True(mat.HasNormalUvAnimation);
        Assert.True(mat.HasAnimation);

        var n0 = mat.SampleNormalUvTransform(0.0, 10f, 10f);
        var n1 = mat.SampleNormalUvTransform(0.4, 10f, 10f);
        Assert.True(n0.HasUv && n1.HasUv);
        Assert.Equal(16.0f, n0.ScaleX, 2);
        Assert.Equal(16.0f, n1.ScaleX, 2);
        Assert.NotEqual(n0.OffsetX, n1.OffsetX);

        var a0 = mat.SampleNormalUvAffine(0.0, 10f, 10f);
        Assert.True(a0.HasUv);
        Assert.Equal(0.0f, a0.M00, 3);
        Assert.Equal(16.0f, a0.M01, 2);
    }

    [Fact]
    public void LbpMaterialData_StaticSubType0Offset_MatchesGfxAssemblerFormula()
    {
        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            Textures = [new LbpResourceRef(1, "", 1)],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(0, 0, 2.0f, 4.0f, 0.25f, 0.125f, null, null, SubType: 0)
            ]
        };

        // GfxAssembler.java: static subType 0 uses uv * scale + offset (not (uv - offset) * scale).
        var sample = mat.SampleUvTransform(0.0, 1.0f, 1.0f);
        Assert.True(sample.HasUv);
        Assert.Equal(2.0f, sample.ScaleX, 3);
        Assert.Equal(4.0f, sample.ScaleY, 3);
        Assert.Equal(0.25f, sample.OffsetX, 3);
        Assert.Equal(0.125f, sample.OffsetY, 3);
        Assert.Equal(0.0f, sample.ShearXY, 3);
        Assert.Equal(0.0f, sample.ShearYX, 3);
    }

    [Fact]
    public void LbpMaterialData_SubType1StaticMatrix_PreservesRotationTerms()
    {
        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            Textures = [new LbpResourceRef(1, "", 1)],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(0, 0, 2.0f, 2.0f, 0.1f, 0.2f, null, null, SubType: 1, M00: 0.0f, M01: 2.0f, M10: -2.0f, M11: 0.0f)
            ]
        };

        var sample = mat.SampleUvTransform(0.0, 1.0f, 1.0f);
        Assert.True(sample.HasUv);
        Assert.Equal(0.0f, sample.ScaleX, 3);
        Assert.Equal(2.0f, sample.ShearXY, 3);
        Assert.Equal(-2.0f, sample.ShearYX, 3);
        Assert.Equal(0.0f, sample.ScaleY, 3);
        Assert.Equal(0.1f, sample.OffsetX, 3);
        Assert.Equal(0.2f, sample.OffsetY, 3);
    }

    [Fact]
    public void PlanetTextureCompositor_UnitBounds_WrapsHorizontallyWithoutVerticalPoleBleed()
    {
        // Solid bright red 2x2 sticker placed right at u=0.0, v=0.5 (straddles u=0/1 seam).
        byte[] stickerPx = new byte[2 * 2 * 4];
        for (int i = 0; i < 4; i++)
        {
            stickerPx[i * 4 + 0] = 0;
            stickerPx[i * 4 + 1] = 0;
            stickerPx[i * 4 + 2] = 255;
            stickerPx[i * 4 + 3] = 255;
        }
        var cache = new Dictionary<string, DecodedStickerImage>
        {
            ["00000001"] = new(stickerPx, 2, 2)
        };
        var decals = new List<PlanetDecalInfo>
        {
            new(new LbpResourceRef(1, "", 1), U: 0.0f, V: 0.0f, XVecU: 0.15f, XVecV: 0f, YVecU: 0f, YVecV: 0.15f, ColorRgb565: 0xAD55, DecalType: 0, ScorchMark: false)
        };

        byte[] baseImg = new byte[32 * 32 * 4];
        byte[] outImg = PlanetTextureCompositor.CompositeBgra(
            baseImg, 32, 32, decals, cache, out int applied,
            preserveAlpha: true, premultiplyOutput: false, uvBounds: new System.Windows.Rect(0, 0, 1, 1));

        Assert.Equal(1, applied);
        // Wrapped right edge at x=31, y=0 must receive the sticker.
        Assert.True(outImg[(0 * 32 + 31) * 4 + 3] > 200);
        // Opposite vertical edge at y=31 must NOT wrap from the north pole.
        Assert.Equal(0, outImg[(31 * 32 + 0) * 4 + 3]);
    }

    [Fact]
    public void LbpMaterialData_DualAnimatedMultiply_PreservesBothTexturesAndClearsRedundantOpacity()
    {
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }

        I32(w, 0x2E08); // ALPHA_CLIP
        F32(w, 0.5f);
        w.Add(0x00);    // alphaLayer
        w.Add(0x00);    // alphaMode
        w.Add(0x00);    // shadowCastMode
        F32(w, 0.5f); F32(w, 1.0f); F32(w, 1.0f); F32(w, 0.01f);
        for (int i = 0; i < 4; i++) I32(w, 0);
        I32(w, 0); // ps3BinaryCode
        // textures: slot 0 = fireflakes (375129), slot 1 = 1bitcloud (375130)
        I32(w, 0); w.Add(2); I32(w, 375129);
        I32(w, 0); w.Add(2); I32(w, 375130);
        for (int i = 2; i < 8; i++) { I32(w, 0); w.Add(0); }
        I32(w, 0); I32(w, 0);

        void WriteAnim(float[] yKeys, string name, byte mask)
        {
            F32(w, 0.5f); F32(w, 0.5f); F32(w, 0f); F32(w, 0f);
            I32(w, yKeys.Length);
            foreach (float k in yKeys) F32(w, k);
            I32(w, name.Length);
            foreach (char c in name) w.Add((byte)c);
            w.Add(mask);
        }
        void WriteBox(int type, int p0 = 0, int p1 = 0, int unit = 0, float[]? animKeys = null, string animName = "")
        {
            I32(w, type); I32(w, 8);
            I32(w, p0); I32(w, p1); I32(w, 0); I32(w, 0); I32(w, 0); I32(w, unit); I32(w, 0); I32(w, 0);
            ZeroBytes(w, 16); I32(w, 0);
            if (animKeys != null) WriteAnim(animKeys, animName, 8);
            else WriteAnim([], "", 0);
            WriteAnim([], "", 0);
        }

        // [0] OUTPUT, [1] THING_COLOR, [2] TEX(0), [3] TEX(1), [4] MUL, [5] MUL
        I32(w, 6);
        WriteBox(0);
        WriteBox(2);
        WriteBox(1, BitConverter.SingleToInt32Bits(0.5f), BitConverter.SingleToInt32Bits(0.5f), 0, [0f, -0.5f, -1f], "b2");
        WriteBox(1, BitConverter.SingleToInt32Bits(0.25f), BitConverter.SingleToInt32Bits(0.25f), 1, [0f, -0.25f, -0.5f], "b3");
        WriteBox(10);
        WriteBox(10);

        I32(w, 7);
        void Wire(int bf, int bt, byte pt) { I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5); }
        Wire(1, 4, 0); Wire(2, 4, 1); Wire(4, 5, 0); Wire(3, 5, 1);
        Wire(5, 0, 0); Wire(5, 0, 1); Wire(5, 0, 4); // DIFFUSE, OPACITY, SELF_ILLUM

        var mat = LbpMaterialData.TryParse(new LbpResourceContainer { RevisionHead = 0x340, CompressionFlags = 0, Data = [.. w] });
        Assert.NotNull(mat);
        Assert.True(mat!.HasDualUvDiffuseMultiply);
        Assert.True(mat.DiffuseTextureSlot >= 0 && mat.Diffuse2TextureSlot >= 0);
        Assert.NotEqual(mat.DiffuseTextureSlot, mat.Diffuse2TextureSlot);
        Assert.Equal(-1, mat.OpacityTextureSlot);
        Assert.Equal(mat.DiffuseTextureSlot, mat.SelfIlluminationTextureSlot);
        Assert.True(mat.HasDiffuse2UvAnimation);
    }

    [Fact]
    public void PlanetTextureCompositor_AppliesRgb565TintInLinearSpace()
    {
        // Half-gray sticker (sRGB ~128/255) on dark gray background, tinted to ~50% of neutral 0xAD55.
        byte[] bg = [0, 0, 0, 255];
        byte[] sticker = [255, 255, 255, 255];
        var texRef = new LbpResourceRef(1, string.Empty, 1);
        // R=10/31 (~0.323), G=21/63 (~0.333), B=10/31 (~0.323) -> ~0.48x of neutral 0.6774
        ushort halfNeutral = (10 << 11) | (21 << 5) | 10;
        var decal = new PlanetDecalInfo(texRef, 0.5f, 0.5f, 1f, 0f, 0f, 1f, halfNeutral, 0, false);
        var cache = new Dictionary<string, DecodedStickerImage> { [texRef.DisplayKey] = new(sticker, 1, 1) };

        byte[] res = PlanetTextureCompositor.CompositeBgra(bg, 1, 1, [decal], cache, out int applied);
        Assert.Equal(1, applied);
        // Because tint is converted sRGB->linear before multiplying linear pixel, then back linear->sRGB,
        // white * tint should land around ~0.48 * 255 ≈ 122 (not sqrt(0.48) * 255 ≈ 177!).
        Assert.InRange(res[2], 110, 138);
    }

    [Fact]
    public void ResolveOpacityChannel_PrefersAlphaForRgbaCutoutsAndRedForOpaqueMasks()
    {
        var rgbaCutout = new DecodedStickerImage([40, 82, 4, 255, 0, 0, 0, 0], 2, 1);
        var opaqueMask = new DecodedStickerImage([200, 200, 200, 255, 0, 0, 0, 255], 2, 1);

        var unswizzled = new LbpMaterialData { AlphaMode = 0, OpacityChannel = -1 };
        Assert.Equal(3, EarthD3D11Renderer.ResolveOpacityChannel(unswizzled, rgbaCutout));
        Assert.Equal(0, EarthD3D11Renderer.ResolveOpacityChannel(unswizzled, opaqueMask));

        var explicitGreen = new LbpMaterialData { AlphaMode = 0, OpacityChannel = 1 };
        Assert.Equal(1, EarthD3D11Renderer.ResolveOpacityChannel(explicitGreen, rgbaCutout));

        var premul = new LbpMaterialData { AlphaMode = 4, OpacityChannel = -1 };
        Assert.Equal(0, EarthD3D11Renderer.ResolveOpacityChannel(premul, rgbaCutout));
    }

    [Fact]
    public void LbpMaterialData_Defaults_LeaveOpacityReflectAndSpecularNeutral()
    {
        var def = new LbpMaterialData();
        Assert.Equal(-1, def.OpacityChannel);
        Assert.Equal(1.0f, def.ReflectMixWeight);
        Assert.Null(def.SpecularColorTint);
        Assert.False(def.HasDualUvDiffuseMultiply);
        Assert.Equal(-1, def.Diffuse2TextureSlot);
        Assert.False(def.EmissiveUsesThingColor);
        Assert.Null(def.EmissiveColorTint);
    }

    [Fact]
    public void LbpMaterialData_ColorOnlyDiffuseGraph_DoesNotFallBackToSpecularOrBumpTexture()
    {
        var specRef = new LbpResourceRef(12241, string.Empty, 1); // moss_specular.tex
        var bumpRef = new LbpResourceRef(31651, string.Empty, 1); // stone05_bump.tex
        var mat = new LbpMaterialData
        {
            DiffuseOutputBox = 1,
            DiffuseTextureSlot = -1,
            SpecularTextureSlot = 0,
            NormalTextureSlot = 1,
            Textures = [specRef, bumpRef],
            DiffuseColorTint = new PlanetColorRgba(0.141f, 0.0f, 0.506f, 1.0f),
            TextureBoxes = [new MaterialTextureBoxInfo(0, 1, 1f, 1f, 0f, 0f, null, null)]
        };

        Assert.Null(mat.PrimaryTextureRef);
        Assert.Equal(-1, mat.PrimaryTextureSlot);
        Assert.Null(mat.PrimaryTextureBox);

        // Legacy/unparsed materials (DiffuseOutputBox == -1) still keep the first texture fallback.
        var legacy = new LbpMaterialData
        {
            DiffuseOutputBox = -1,
            DiffuseTextureSlot = -1,
            Textures = [specRef]
        };
        Assert.Equal(specRef, legacy.PrimaryTextureRef);
        Assert.Equal(0, legacy.PrimaryTextureSlot);
    }

    [Fact]
    public void LbpMeshData_BuildWpfMesh_KeepsUv1SeparateFromDecalChannelOnThreeChannelMesh()
    {
        var mesh = new LbpMeshData
        {
            NumVerts = 3,
            NumIndices = 3,
            AttributeCount = 3,
            PrimitiveType = LbpMeshData.PrimitiveTriangles,
            Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Normals = [new(0, 0, 1), new(0, 0, 1), new(0, 0, 1)],
            Uv0 = [new(0.1, 0.2), new(0.2, 0.2), new(0.1, 0.3)],
            Uv1 = [new(0.5, 0.0), new(1.0, 0.0), new(0.5, 1.0)],
            UvDecal = [new(0.0, 0.0), new(0.45, 0.0), new(0.0, 0.44)],
            RawIndices = [0, 1, 2],
            Primitives = [new LbpMeshPrimitive(null, 0, 2, 0, 3, 0)]
        };

        var uv0Mesh = mesh.BuildWpfMesh(mesh.Primitives[0], uvChannel: 0)!;
        var uv1Mesh = mesh.BuildWpfMesh(mesh.Primitives[0], uvChannel: 1)!;
        var decalMesh = mesh.BuildWpfMesh(mesh.Primitives[0], uvChannel: -1)!;

        Assert.Equal(0.1, uv0Mesh.TextureCoordinates[0].X, 4);
        Assert.Equal(0.5, uv1Mesh.TextureCoordinates[0].X, 4);
        Assert.Equal(0.0, decalMesh.TextureCoordinates[0].X, 4);
        Assert.Equal(0.45, decalMesh.TextureCoordinates[1].X, 4);
    }

    [Fact]
    public void LbpMeshData_BuildWpfMeshWithTangents_RemapsPackedTangents()
    {
        var mesh = new LbpMeshData
        {
            NumVerts = 3,
            NumIndices = 3,
            AttributeCount = 1,
            PrimitiveType = LbpMeshData.PrimitiveTriangles,
            Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Normals = [new(0, 0, 1), new(0, 0, 1), new(0, 0, 1)],
            Tangents = [new(1, 0, 0), new(0, 1, 0), new(-1, 0, 0)],
            Uv0 = [new(0, 0), new(1, 0), new(0, 1)],
            RawIndices = [2, 0, 1],
            Primitives = [new LbpMeshPrimitive(null, 0, 2, 0, 3, 0)]
        };

        var geom = mesh.BuildWpfMeshWithTangents(mesh.Primitives[0], out var tangents, uvChannel: 0);
        Assert.NotNull(geom);
        Assert.NotNull(tangents);
        Assert.Equal(3, tangents!.Length);
        Assert.Equal(new System.Windows.Media.Media3D.Vector3D(-1, 0, 0), tangents[0]);
        Assert.Equal(new System.Windows.Media.Media3D.Vector3D(1, 0, 0), tangents[1]);
        Assert.Equal(new System.Windows.Media.Media3D.Vector3D(0, 1, 0), tangents[2]);
    }

    [Fact]
    public void LbpMaterialData_ComputeSpecularPower_MatchesCwlibWithoutArtificialFloor()
    {
        var lowGloss = new LbpMaterialData { CosinePower = 0.25f, ReflectionBlur = 0.1f, HasSpecularPort = true };
        Assert.Equal(5.5, lowGloss.ComputeSpecularPower(), 3);
    }

    [Fact]
    public void LbpStaticMeshData_TryParse_PreservesLightmapRisemapFallmapRefs()
    {
        var lmRef = new LbpResourceRef(1001, string.Empty, LbpResourceContainer.ResTypeTexture);
        var rmRef = new LbpResourceRef(1002, string.Empty, LbpResourceContainer.ResTypeTexture);
        var fmRef = new LbpResourceRef(1003, string.Empty, LbpResourceContainer.ResTypeTexture);

        // 3 vertices (96 bytes) + 3 indices (6 bytes)
        var data = new byte[96 + 6];
        data[97] = 0; data[99] = 1; data[101] = 2;

        var container = new LbpResourceContainer
        {
            ResourceMagic = "SMH",
            Method = (byte)'b',
            RevisionHead = 0x00000360,
            MeshInfo = new StaticMeshHeaderInfo(
                lmRef, rmRef, fmRef,
                IndexBufferSize: 6,
                VertexStreamSize: 96,
                Primitives: [new StaticMeshPrimitiveInfo(null, 0, 0, 3, LbpStaticMeshData.PrimitiveTriangles)]),
            Data = data
        };

        var parsed = LbpStaticMeshData.TryParse(container);
        Assert.NotNull(parsed);
        Assert.Equal(lmRef, parsed!.LightmapRef);
        Assert.Equal(rmRef, parsed.RisemapRef);
        Assert.Equal(fmRef, parsed.FallmapRef);
    }

    [Fact]
    public void PlanetBackdropData_GetEffectiveSettings_UsesFirstPresetWhenMainIsDefault()
    {
        var defaultMain = new PlanetLevelSettingsData(
            SunPosition: new System.Windows.Media.Media3D.Vector3D(0.87, 0.99, 0.59),
            SunPositionScale: 1f,
            SunColor: new PlanetColorRgba(1.00f, 0.90f, 0.80f, 1f),
            AmbientColor: new PlanetColorRgba(0.20f, 0.30f, 0.40f, 1f),
            SunMultiplier: 1.0f,
            Exposure: 1.0f,
            FogColor: new PlanetColorRgba(0f, 0f, 0f, 1f),
            FogNear: 1000f,
            FogFar: 4000f,
            RimColor: new PlanetColorRgba(0.30f, 0.20f, 0.10f, 1f),
            RimColor2: new PlanetColorRgba(0.30f, 0.40f, 0.50f, 1f),
            BakedShadowAmount: 0f, BakedShadowBlur: 0f, BakedAOBias: 0f, BakedAOScale: 1f, DynamicAOAmount: 0f,
            DofNear: 0f, DofFar: 0f, ZEffectAmount: 0f, ZEffectBright: 0f, ZEffectContrast: 0f);

        var preset0 = defaultMain with
        {
            AmbientColor = new PlanetColorRgba(0.82f, 0.73f, 0.99f, 1f),
            RimColor = new PlanetColorRgba(0.10f, 0.50f, 0.96f, 1f),
            RimColor2 = new PlanetColorRgba(0.89f, 0.03f, 0.97f, 1f),
            SunMultiplier = 1.62f
        };

        var backdropUsingDefault = new PlanetBackdropData(null, defaultMain, [preset0], "", null);
        Assert.True(PlanetBackdropData.IsDefaultLevelSettings(defaultMain));
        Assert.Same(preset0, backdropUsingDefault.GetEffectiveSettings());

        var customMain = defaultMain with { AmbientColor = new PlanetColorRgba(0.91f, 0.41f, 1.01f, 1f) };
        var backdropUsingCustom = new PlanetBackdropData(null, customMain, [preset0], "", null);
        Assert.False(PlanetBackdropData.IsDefaultLevelSettings(customMain));
        Assert.Same(customMain, backdropUsingCustom.GetEffectiveSettings());

        var backdropNullMain = new PlanetBackdropData(null, null, [preset0], "", null);
        Assert.Same(preset0, backdropNullMain.GetEffectiveSettings());
    }

    [Fact]
    public void LbpMaterialData_TryParse_ReadsExtraBrdfPorts()
    {
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }

        I32(w, 0x2708); // flags
        F32(w, 0.5f);   // alphaTestLevel
        w.Add(0); w.Add(0); w.Add(1); // alphaLayer, alphaMode, shadowCastMode
        F32(w, 0.3f); F32(w, 1.0f); F32(w, 1.0f); F32(w, 0.01f);
        for (int i = 0; i < 4; i++) I32(w, 0); // blobOffsets (ver 0x340 -> 4)
        I32(w, 0); // ps3BinaryCode len

        // textures: slot 0 = aniso, slot 1 = colorCorrection, slot 2 = toonRamp
        I32(w, 0); w.Add(2); I32(w, 5001);
        I32(w, 0); w.Add(2); I32(w, 5002);
        I32(w, 0); w.Add(2); I32(w, 5003);
        for (int i = 3; i < 8; i++) { I32(w, 0); w.Add(0); }
        I32(w, 0); I32(w, 0); // wrapS, wrapT

        // Boxes: [0] OUTPUT, [1] TEX(0), [2] TEX(1), [3] TEX(2), [4] CONSTANT
        I32(w, 5);
        void WriteBox(int type, int unit = 0)
        {
            I32(w, type);
            I32(w, 8);
            for (int i = 0; i < 8; i++) I32(w, i == 5 ? unit : 0);
            ZeroBytes(w, 16);
            I32(w, 0);
            for (int a = 0; a < 2; a++)
            {
                ZeroBytes(w, 16);
                I32(w, 0);
                I32(w, 0);
                w.Add(0);
            }
        }
        WriteBox(0);
        WriteBox(1, unit: 0);
        WriteBox(1, unit: 1);
        WriteBox(1, unit: 2);
        WriteBox(4);

        // Wires to OUTPUT ports: ANISO(170), COLOR_CORRECTION(172), FUZZ(173), TOON_RAMP(175)
        I32(w, 4);
        void WriteWire(int bf, int bt, byte pt)
        {
            I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5);
        }
        WriteWire(1, 0, 170);
        WriteWire(2, 0, 172);
        WriteWire(4, 0, 173);
        WriteWire(3, 0, 175);

        var mat = LbpMaterialData.TryParse(new LbpResourceContainer { ResourceMagic = "GMT", RevisionHead = 0x340, CompressionFlags = 0, Data = [.. w] });
        Assert.NotNull(mat);
        Assert.True(mat!.HasAnisoPort);
        Assert.True(mat.HasColorCorrectionPort);
        Assert.True(mat.HasFuzzPort);
        Assert.True(mat.HasToonRampPort);
        Assert.Equal(0, mat.AnisoTextureSlot);
        Assert.Equal(1, mat.ColorCorrectionTextureSlot);
        Assert.Equal(2, mat.ToonRampTextureSlot);
        Assert.Equal(5001u, mat.AnisoTextureRef!.Value.Guid);
        Assert.Equal(5002u, mat.ColorCorrectionTextureRef!.Value.Guid);
        Assert.Equal(5003u, mat.ToonRampTextureRef!.Value.Guid);
    }

    [Fact]
    public void PlanetEyetoyData_RecordAndBodyProperty_PreserveFields()
    {
        var frameRef = new LbpResourceRef(9001, string.Empty, LbpResourceContainer.ResTypeTexture);
        var maskRef = new LbpResourceRef(9002, string.Empty, LbpResourceContainer.ResTypeTexture);
        var bgRef = new LbpResourceRef(9003, string.Empty, LbpResourceContainer.ResTypeTexture);
        float[] cc = [1f, 0.9f, 0.8f, 0f, 0.1f, 0.2f];
        var entry = new PlanetEyetoyData(frameRef, maskRef, System.Windows.Media.Media3D.Matrix3D.Identity, cc, bgRef);
        var body = new PlanetBodyData("earth2", null, [], [], [], EyetoyData: [entry]);

        Assert.NotNull(body.EyetoyData);
        Assert.Single(body.EyetoyData!);
        Assert.Equal(frameRef, body.EyetoyData![0].FrameRef);
        Assert.Equal(maskRef, body.EyetoyData![0].MaskRef);
        Assert.Equal(bgRef, body.EyetoyData![0].BackgroundRef);
        Assert.Equal(6, body.EyetoyData![0].ColorCorrection.Length);
    }

    [Theory]
    [InlineData(EarthShaders.MainHlsl, "VS_Main", "vs_5_0")]
    [InlineData(EarthShaders.MainHlsl, "PS_Main", "ps_5_0")]
    [InlineData(EarthShaders.AtmosphereHlsl, "VS_Atmo", "vs_5_0")]
    [InlineData(EarthShaders.AtmosphereHlsl, "PS_Atmo", "ps_5_0")]
    [InlineData(EarthShaders.ShadowHlsl, "VS_Shadow", "vs_5_0")]
    public void HlslShaders_CompileCleanly(string source, string entryPoint, string profile)
    {
        var bytecode = Compiler.Compile(source, entryPoint, $"{entryPoint}.hlsl", profile);
        Assert.True(bytecode.Length > 0, $"Shader {entryPoint} ({profile}) produced empty bytecode.");
    }

    [Fact]
    public void PlanetDecorationInfo_PreservesHasShadowAndCastShadows()
    {
        var meshRef = new LbpResourceRef(1234, string.Empty, LbpResourceContainer.ResTypeMesh);
        var defaultDecor = new PlanetDecorationInfo(meshRef, System.Windows.Media.Media3D.Matrix3D.Identity, -1, 0, 0f, 0f, 0f, 0, 1f, false, 0u);
        Assert.True(defaultDecor.HasShadow);
        Assert.Equal((byte)0, defaultDecor.CastShadows); // ShadowType.ALWAYS = 0

        var noShadow = defaultDecor with { HasShadow = false, CastShadows = 1 }; // ShadowType.NEVER = 1
        Assert.False(noShadow.HasShadow);
        Assert.Equal((byte)1, noShadow.CastShadows);
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_ExtractsPerThingWorldTransforms()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        // Build a synthetic RPlan thingData (version 0x360, uncompressed integers).
        var td = new List<byte>();
        td.Add(0xAA); // Thing header marker
        I32(td, 42);  // uid
        I32(td, 0);   // parent = null
        I32(td, 0);   // groupHead = null
        I32(td, 0);   // oldEmitter = null
        td.Add(0); td.Add(0); // createdBy
        td.Add(0); td.Add(0); // changedBy
        I32(td, 0);   // planGUID
        td.Add(0);    // flags byte (v >= 0x341)
        I32(td, 0);   // partsRevision
        U64(td, (1UL << 3) | (1UL << 4)); // Part.RENDER_MESH | Part.POS

        // PRenderMesh
        I32(td, 1);    // refId
        I32(td, 0);    // resource flags (v > 0x22e)
        td.Add(2); I32(td, 77777); // MESH descriptor (guid=77777)
        I32(td, 0);    // boneCount
        I32(td, 0);    // ANIMATION resource flags (v > 0x22e)
        td.Add(0);     // ANIMATION descriptor = null
        F32(td, 0);    // animPos
        F32(td, 1);    // animSpeed
        td.Add(1);     // animLoop
        F32(td, 0);    // loopStart
        F32(td, 1);    // loopEnd
        I32(td, -1);   // editorColor (v > 0x31a)
        td.Add(0);     // castShadows
        td.Add(0);     // RTTEnable
        td.Add(3);     // visibilityFlags
        F32(td, 1);    // poppetRenderScale

        // PPos (v >= 0x341 omits localPosition)
        I32(td, 2);    // refId
        I32(td, 0);    // thingOfWhichIAmABone = null
        I32(td, 0);    // animHash
        WriteM44Translation(td, 12f, 34f, 56f);

        var data = new List<byte>();
        I32(data, 0x360);     // embedded revision head
        I32(data, td.Count);  // thingData length
        data.AddRange(td);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(77777u, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.DynamicMeshInstances);
        Assert.Single(info.DynamicMeshInstances!);
        Assert.Equal(77777u, info.DynamicMeshInstances![0].MeshRef.Guid);
        Assert.Equal(12.0, info.DynamicMeshInstances[0].WorldTransform.OffsetX, 3);
        Assert.Equal(34.0, info.DynamicMeshInstances[0].WorldTransform.OffsetY, 3);
        Assert.Equal(56.0, info.DynamicMeshInstances[0].WorldTransform.OffsetZ, 3);
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_ExtractsSpriteLightsAndEditorColorAndChildThings()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        var td = new List<byte>();
        // Thing 1: Child mesh (parentRef = 5) with custom editorColor 0xFF336699
        td.Add(0xAA);
        I32(td, 10);
        I32(td, 5); // non-zero parentRef
        I32(td, 0); // groupHead
        I32(td, 0); // oldEmitter
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); // planGUID
        td.Add(0);  // flags
        I32(td, 0); // partsRevision
        U64(td, (1UL << 3) | (1UL << 4));
        I32(td, 1); // rmRef
        I32(td, 0); td.Add(2); I32(td, 88888); // mesh GUID
        I32(td, 0); // boneCount
        I32(td, 0); td.Add(0); // anim
        F32(td, 0); F32(td, 1); td.Add(1); F32(td, 0); F32(td, 1);
        I32(td, unchecked((int)0xFF336699)); // editorColor
        td.Add(0); td.Add(0); td.Add(3); F32(td, 1); // castShadows, RTT, visFlags=3, poppetScale
        I32(td, 2); I32(td, 0); I32(td, 0); // PPos
        WriteM44Translation(td, 5f, 10f, 15f);

        // Thing 2: PSpriteLight (Part.POS | Part.SPRITE_LIGHT)
        td.Add(0xAA);
        I32(td, 11);
        I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, (1UL << 4) | (1UL << 11));
        I32(td, 3); I32(td, 0); I32(td, 0); // PPos
        WriteM44Translation(td, 100f, 200f, -300f);
        I32(td, 4); // slRef
        F32(td, 1.0f); F32(td, 0.5f); F32(td, 0.25f); F32(td, 1.0f); // color
        F32(td, 0f); F32(td, 0f); F32(td, 0f); F32(td, 0f); // colorOff (v >= 0x2fd)
        F32(td, 2.5f); // multiplier
        F32(td, 0f);   // multiplierOff (v >= 0x30a)
        F32(td, 120f); // glowRadius
        F32(td, 10f);  // farDist
        F32(td, 4f);   // sourceSize

        var data = new List<byte>();
        I32(data, 0x360);
        I32(data, td.Count);
        data.AddRange(td);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(88888u, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.DynamicMeshInstances);
        Assert.Single(info.DynamicMeshInstances!);
        Assert.Equal(unchecked((int)0xFF336699), info.DynamicMeshInstances![0].EditorColor);

        Assert.NotNull(info.SpriteLights);
        Assert.Single(info.SpriteLights!);
        Assert.Equal(100.0, info.SpriteLights![0].WorldPosition.X, 3);
        Assert.Equal(200.0, info.SpriteLights[0].WorldPosition.Y, 3);
        Assert.Equal(-300.0, info.SpriteLights[0].WorldPosition.Z, 3);
        Assert.Equal(2.5f, info.SpriteLights[0].Multiplier, 3);
        Assert.Equal(120f, info.SpriteLights[0].GlowRadius, 3);
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_HandlesPBodyAndInlineBoneThings()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        // Root Thing (implicit refId=1) with PBody(bit 0) | PRenderMesh(bit 3) | PPos(bit 4)
        // and 1 inline boneThing (refId=4) referencing root (refId=1) via thingOfWhichIAmABone.
        var td = new List<byte>();
        td.Add(0xAA);
        I32(td, 7); // uid
        I32(td, 0); I32(td, 0); I32(td, 0); // parent, groupHead, oldEmitter
        td.Add(0); td.Add(0); td.Add(0); td.Add(0); // createdBy, changedBy
        I32(td, 0); td.Add(0); I32(td, 0); // planGUID, flags, partsRev
        U64(td, (1UL << 0) | (1UL << 3) | (1UL << 4));

        // PBody (refId=2 -> implies selfThingRef=1)
        I32(td, 2);
        F32(td, 0); F32(td, 0); F32(td, 0); // posVel
        F32(td, 0); // angVel
        I32(td, 0); // frozen
        I32(td, 0); // editingPlayer = null

        // PRenderMesh (refId=3)
        I32(td, 3);
        I32(td, 0); td.Add(2); I32(td, 99999); // mesh GUID
        I32(td, 1); // boneCount = 1 (inline child Thing refId=4)
        {
            I32(td, 4); // boneThing refId
            td.Add(0xAA);
            I32(td, 8); // bone uid
            I32(td, 1); // parent = root (already seen)
            I32(td, 0); I32(td, 0); // groupHead, oldEmitter
            td.Add(0); td.Add(0); td.Add(0); td.Add(0);
            I32(td, 0); td.Add(0); I32(td, 0);
            U64(td, 1UL << 4); // only PPos
            I32(td, 5); // bone PPos refId
            I32(td, 1); // thingOfWhichIAmABone = root (already seen)
            I32(td, 123); // animHash
            WriteM44Translation(td, 0f, 1f, 0f);
        }
        I32(td, 0); td.Add(0); // anim = null
        F32(td, 0); F32(td, 1); td.Add(1); F32(td, 0); F32(td, 1);
        I32(td, unchecked((int)0xFFAA5500)); // editorColor
        td.Add(0); td.Add(0); td.Add(3); F32(td, 1);

        // Root PPos (refId=6)
        I32(td, 6); I32(td, 0); I32(td, 0);
        WriteM44Translation(td, 42f, -12f, 88f);

        var data = new List<byte>();
        I32(data, 0x360);
        I32(data, td.Count);
        data.AddRange(td);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(99999u, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.DynamicMeshInstances);
        Assert.Single(info.DynamicMeshInstances!);
        Assert.Equal(99999u, info.DynamicMeshInstances![0].MeshRef.Guid);
        Assert.Equal(unchecked((int)0xFFAA5500), info.DynamicMeshInstances[0].EditorColor);
        Assert.Equal(42.0, info.DynamicMeshInstances[0].WorldTransform.OffsetX, 3);
        Assert.Equal(-12.0, info.DynamicMeshInstances[0].WorldTransform.OffsetY, 3);
        Assert.Equal(88.0, info.DynamicMeshInstances[0].WorldTransform.OffsetZ, 3);
    }

    [Fact]
    public void LbpMaterialData_SampleEmissiveUvAffine_UsesIndependentEmissiveBox()
    {
        var emAnim = new MaterialParamAnim(
            "em0",
            4, // offset X
            new MaterialAnimKey(0f, 1f, 0f, 0f),
            [
                new MaterialAnimKey(0f, 1f, 0f, 0f),
                new MaterialAnimKey(0f, 1f, 0f, 0f),
                new MaterialAnimKey(0f, 1f, 0.5f, 0f),
                new MaterialAnimKey(0f, 1f, 0.5f, 0f)
            ]);

        var mat = new LbpMaterialData
        {
            DiffuseTextureSlot = 0,
            SelfIlluminationTextureSlot = 1,
            Textures = [new LbpResourceRef(1, "", 1), new LbpResourceRef(2, "", 1)],
            WrapS = [1, 1],
            WrapT = [1, 1],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(0, 0, 1f, 1f, 0f, 0f, null, null, SubType: 0),
                new MaterialTextureBoxInfo(1, 0, 0.5f, 1f, 0f, 0f, emAnim, null, SubType: 0)
            ]
        };

        Assert.False(mat.HasUvAnimation);
        Assert.True(mat.HasEmissiveUvAnimation);
        Assert.True(mat.HasAnimation);

        // At frame 1.5 (0.05s at 30 fps): flipbook holds key[1] (offsetX = 0.0) instead of sliding to 0.25.
        var emHold = mat.SampleEmissiveUvAffine(1.5 / 30.0);
        Assert.True(emHold.HasUv);
        Assert.Equal(0.5f, emHold.M00, 3);
        Assert.Equal(0.0f, emHold.OffsetX, 3);

        // At frame 2.5: snaps cleanly to key[2] (offsetX = 0.5 -> shiftX = -0.5 * 0.5 = -0.25, wrapped to 0.75).
        var emNext = mat.SampleEmissiveUvAffine(2.5 / 30.0);
        Assert.Equal(0.75f, emNext.OffsetX, 3);
    }

    [Fact]
    public void MaterialParamAnim_SampleSteppedAware_LerpsSmoothScrollAndHoldsFlipbook()
    {
        var smooth = new MaterialParamAnim(
            "scr",
            4,
            new MaterialAnimKey(0f, 0f, 0f, 0f),
            [
                new MaterialAnimKey(0f, 0f, 0.0f, 0f),
                new MaterialAnimKey(0f, 0f, 0.1f, 0f),
                new MaterialAnimKey(0f, 0f, 0.2f, 0f),
                new MaterialAnimKey(0f, 0f, 0.3f, 0f)
            ]);
        Assert.Equal(0.05f, smooth.SampleSteppedAware(0.5).Z, 4);

        var flipbook = new MaterialParamAnim(
            "flp",
            4,
            new MaterialAnimKey(0f, 0f, 0f, 0f),
            [
                new MaterialAnimKey(0f, 0f, 0.0f, 0f),
                new MaterialAnimKey(0f, 0f, 0.0f, 0f),
                new MaterialAnimKey(0f, 0f, 0.5f, 0f),
                new MaterialAnimKey(0f, 0f, 0.5f, 0f)
            ]);
        Assert.Equal(0.0f, flipbook.SampleSteppedAware(1.8).Z, 4);
        Assert.Equal(0.5f, flipbook.SampleSteppedAware(2.0).Z, 4);
    }

    [Fact]
    public void MaterialParamAnim_SleepyScreen33KeyLoop_WrapsWithoutBackwardHitch()
    {
        // Exact match to factory_screen_zzz.gmat (102086): 33 keys from 0.0 to -1.0 (32 intervals).
        var keys = new MaterialAnimKey[33];
        for (int i = 0; i < 33; i++)
            keys[i] = new MaterialAnimKey(1f, 1f, -i / 32f, 0f);

        var anim = new MaterialParamAnim("b1", 4, keys[0], keys);

        // At frame 31.5, offset is -31.5/32 = -0.984375.
        Assert.Equal(-31.5f / 32f, anim.SampleSteppedAware(31.5).Z, 4);
        // At frame 32.0 (loop seam), wraps cleanly to 0.0 (equivalent to -1.0 mod 1.0) — NO rewind lerp!
        Assert.Equal(0.0f, anim.SampleSteppedAware(32.0).Z, 4);
        // At frame 32.5, seamlessly continues to -0.5/32 = -0.015625.
        Assert.Equal(-0.5f / 32f, anim.SampleSteppedAware(32.5).Z, 4);
    }

    [Fact]
    public void MaterialParamAnim_LedStripSmallStep011_SnapsCleanlyWithoutSliding()
    {
        // Exact match to cp_greenredstrip01.gmat (241972): held plateaus + -0.11 offsetY steps.
        var keys = new MaterialAnimKey[8];
        keys[0] = keys[1] = keys[2] = keys[3] = new MaterialAnimKey(1f, 1f, 0f, 0.00f);
        keys[4] = keys[5] = keys[6] = keys[7] = new MaterialAnimKey(1f, 1f, 0f, -0.11f);
        var anim = new MaterialParamAnim("b3", 8, keys[0], keys);

        Assert.Equal(0.00f, anim.SampleSteppedAware(3.9).W, 4);
        Assert.Equal(-0.11f, anim.SampleSteppedAware(4.0).W, 4);
    }

    [Fact]
    public void LbpMaterialData_ShadowReceiveAndCastFlags_MatchCwlib()
    {
        var full = new LbpMaterialData { Flags = 0x708, ShadowCastMode = 1 };
        Assert.True(full.ReceiveShadows);
        Assert.True(full.ReceiveSun);
        Assert.Equal((byte)1, full.ShadowCastMode);

        var noShadow = new LbpMaterialData { Flags = 0x608, ShadowCastMode = 0 }; // missing 0x100 RECEIVE_SHADOWS, OFF cast
        Assert.False(noShadow.ReceiveShadows);
        Assert.True(noShadow.ReceiveSun);
        Assert.Equal((byte)0, noShadow.ShadowCastMode);

        var noSun = new LbpMaterialData { Flags = 0x108 }; // missing 0x200 RECEIVE_SUN
        Assert.True(noSun.ReceiveShadows);
        Assert.False(noSun.ReceiveSun);

        var unsetDefault = new LbpMaterialData();
        Assert.True(unsetDefault.ReceiveShadows);
        Assert.True(unsetDefault.ReceiveSun);
    }

    [Fact]
    public void EarthSoftbodySolver_MovesFreeVertexAndPinsAnchor()
    {
        // Include a duplicate UV-seam vertex (index 2 shares position with index 1) to verify
        // rigid cluster rotation never tears/crumples disconnected duplicate vertices.
        var data = new LbpSoftbodyData(
            RestPositions: [new(0, 0, 0), new(1, 0, 0), new(1, 0, 0)],
            Springs: [new LbpSoftbodySpring(0, 1, 1.0f)],
            Mass: [0.0f, 1.0f, 1.0f]);
        Assert.True(data.HasActiveSimulation);

        var solver = new EarthSoftbodySolver(data, phaseSeed: 0f);
        var identity = System.Numerics.Matrix4x4.Identity;
        solver.Step(0.0, identity);
        for (int i = 1; i <= 45; i++)
            solver.Step(i / 60.0, identity);

        // Anchor vertex 0 stays pinned at origin.
        Assert.Equal(0f, solver.Positions[0].X, 4);
        Assert.Equal(0f, solver.Positions[0].Y, 4);
        Assert.Equal(0f, solver.Positions[0].Z, 4);

        // Free vertex 1 swings gently downward under -Y gravity with exact rigid length 1.0.
        Assert.True(solver.Positions[1].Y < -0.02f && solver.Positions[1].Y > -0.55f, $"Expected gentle dangle under gravity, got Y={solver.Positions[1].Y}");
        Assert.InRange(solver.Positions[1].Length(), 0.999f, 1.001f);

        // UV-seam duplicate vertex 2 stays locked to vertex 1 (zero tearing/crumpling).
        Assert.Equal(0f, System.Numerics.Vector3.Distance(solver.Positions[1], solver.Positions[2]), 5);
    }

    [Fact]
    public void LbpMaterialData_HazardRotatedMultiply_UsesGpuDualUvDiffuseInsteadOfBrokenBake()
    {
        // Exact match to cp_proc_hazard.gmat (274486) on mangreek's ocean:
        //   box[1]: tex0 (stripes), ch=0, st=1 (45° rotated matrix)
        //   box[2]: tex1 (mesh/grime), ch=0, st=0 (scale 0.5, 0.5)
        //   box[3]: MUL(box[1], box[2]) -> DIFFUSE
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }

        I32(w, 0x2708); F32(w, 0.5f);
        w.Add(0); w.Add(0); w.Add(1);
        F32(w, 0.3f); F32(w, 1.0f); F32(w, 1.0f); F32(w, 0.01f);
        for (int i = 0; i < 4; i++) I32(w, 0);
        I32(w, 0);
        I32(w, 0); w.Add(2); I32(w, 274487);
        I32(w, 0); w.Add(2); I32(w, 274488);
        for (int i = 2; i < 8; i++) { I32(w, 0); w.Add(0); }
        I32(w, 0); I32(w, 0);

        void WriteBox(int type, int subType, int[] prm)
        {
            I32(w, type); I32(w, 8);
            for (int i = 0; i < 8; i++) I32(w, i < prm.Length ? prm[i] : 0);
            ZeroBytes(w, 16);
            I32(w, subType);
            for (int a = 0; a < 2; a++) { ZeroBytes(w, 16); I32(w, 0); I32(w, 0); w.Add(0); }
        }
        static int F(float v) => BitConverter.SingleToInt32Bits(v);

        I32(w, 4);
        WriteBox(0, 0, []);
        WriteBox(1, 1, [F(0.566f), F(-0.566f), F(0.500f), F(0.566f), 0, 0, F(0.566f), F(-0.066f)]);
        WriteBox(1, 0, [F(0.500f), F(0.500f), F(0f), F(0f), 0, 1, 0, 0]);
        WriteBox(10, 0, []);

        I32(w, 3);
        void Wire(int bf, int bt, byte pt) { I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5); }
        Wire(1, 3, 0); Wire(2, 3, 1); Wire(3, 0, 0);

        var mat = LbpMaterialData.TryParse(new LbpResourceContainer { ResourceMagic = "GMT", RevisionHead = 0x340, CompressionFlags = 0, Data = [.. w] });
        Assert.NotNull(mat);
        Assert.True(mat!.HasDualUvDiffuseMultiply);
        Assert.Equal(0, mat.DiffuseTextureSlot);
        Assert.Equal(1, mat.Diffuse2TextureSlot);

        var a1 = mat.SampleUvTransform(0.0, 1.0f, 1.0f);
        Assert.Equal(0.566f, a1.ScaleX, 3);
        Assert.Equal(-0.566f, a1.ShearXY, 3);
        Assert.Equal(0.566f, a1.ShearYX, 3);
        Assert.Equal(0.566f, a1.ScaleY, 3);

        var a2 = mat.SampleDiffuse2UvAffine(0.0, 1.0f, 1.0f);
        Assert.Equal(0.500f, a2.M00, 3);
        Assert.Equal(0.000f, a2.M01, 3);
        Assert.Equal(0.500f, a2.M11, 3);
    }

    [Fact]
    public void LbpMaterialData_TryParse_ReadsDualNormalMultiplyGraph()
    {
        var w = new List<byte>();
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void ZeroBytes(List<byte> b, int n) { for (int i = 0; i < n; i++) b.Add(0); }
        static int F(float v) => BitConverter.SingleToInt32Bits(v);

        I32(w, 0x2708); F32(w, 0.5f);
        w.Add(0); w.Add(0); w.Add(1);
        F32(w, 0.3f); F32(w, 1.0f); F32(w, 1.0f); F32(w, 0.01f);
        for (int i = 0; i < 4; i++) I32(w, 0);
        I32(w, 0);
        // slot 0 = normal1 (274490), slot 1 = normal2 (274712)
        I32(w, 0); w.Add(2); I32(w, 274490);
        I32(w, 0); w.Add(2); I32(w, 274712);
        for (int i = 2; i < 8; i++) { I32(w, 0); w.Add(0); }
        I32(w, 0); I32(w, 0);

        void WriteBox(int type, int subType, int[] prm)
        {
            I32(w, type); I32(w, 8);
            for (int i = 0; i < 8; i++) I32(w, i < prm.Length ? prm[i] : 0);
            ZeroBytes(w, 16);
            I32(w, subType);
            for (int a = 0; a < 2; a++) { ZeroBytes(w, 16); I32(w, 0); I32(w, 0); w.Add(0); }
        }

        I32(w, 4);
        WriteBox(0, 0, []);
        WriteBox(1, 1, [F(0.424f), F(-0.424f), F(0.500f), F(0.424f), 0, 0, F(0.424f), F(0.076f)]);
        WriteBox(1, 0, [F(0.500f), F(0.500f), F(0f), F(0f), 0, 1, 0, 0]);
        WriteBox(10, 0, []);

        I32(w, 3);
        void Wire(int bf, int bt, byte pt) { I32(w, bf); I32(w, bt); w.Add(0); w.Add(pt); ZeroBytes(w, 5); }
        Wire(1, 3, 0); Wire(2, 3, 1); Wire(3, 0, 3); // BrdfPort.BUMP = 3

        var mat = LbpMaterialData.TryParse(new LbpResourceContainer { ResourceMagic = "GMT", RevisionHead = 0x340, CompressionFlags = 0, Data = [.. w] });
        Assert.NotNull(mat);
        Assert.Equal(0, mat!.NormalTextureSlot);
        Assert.Equal(1, mat.Normal2TextureSlot);
        Assert.Equal(274490u, mat.NormalTextureRef!.Value.Guid);
        Assert.Equal(274712u, mat.Normal2TextureRef!.Value.Guid);

        var n2 = mat.SampleNormal2UvAffine(0.0, 1.0f, 1.0f);
        Assert.True(n2.HasUv);
        Assert.Equal(0.500f, n2.M00, 3);
        Assert.Equal(0.500f, n2.M11, 3);
    }

    [Fact]
    public void EarthShaders_GlassFallbackIce_StaysModeratedForStickers()
    {
        Assert.Contains("albedo * refracted", EarthShaders.MainHlsl);
        Assert.Contains("iceBase * (0.12 + 0.30 * rimBand) + sunCol * (0.04 + ridge * 0.25)", EarthShaders.MainHlsl);
        Assert.DoesNotContain("ridge * 1.35", EarthShaders.MainHlsl);
        Assert.Contains("color = (prod * (nTerm * nTerm)) + (albedo * refracted * exposure) + (lighting * 2.0) + emissive;", EarthShaders.MainHlsl);
        Assert.DoesNotContain("color = saturate(color * exposure);", EarthShaders.MainHlsl);
    }

    [Fact]
    public void EarthD3D11Renderer_InitializesAndRendersProceduralGlobe()
    {
        Exception? threadError = null;
        string? skipReason = null;

        var thread = new System.Threading.Thread(() =>
        {
            EarthD3D11Renderer? renderer = null;
            try
            {
                renderer = new EarthD3D11Renderer();
                renderer.EnsureSize(320, 240);
                var tex = LbpArchiveToolkit.Utils.EarthTextureGenerator.GeneratePlanetTexture("test_creator", 256, 128);
                renderer.SetGlobeProcedural(tex, 1.65);
                renderer.SetLighting(null);
                var (pos, look, up) = LbpArchiveToolkit.Utils.EarthGeometryHelper.BuildOrbitCamera(Math.PI, 0.2, 5.4);
                renderer.Render(pos, look, up, 42.0, 0.1, 200.0, 0.5);
                Assert.NotNull(renderer.SurfaceImage);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (
                ex.ResultCode == unchecked((int)0x887A0004) || // DXGI_ERROR_UNSUPPORTED
                ex.ResultCode == unchecked((int)0x8876086A))   // D3DERR_NOTAVAILABLE
            {
                skipReason = ex.Message;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                renderer?.Dispose();
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.True(threadError == null, $"EarthD3D11Renderer failed: {threadError}");
        _ = skipReason;
    }

    [Fact]
    public void EarthD3D11Renderer_HitTestPolaroid_HitsFrontAndRejectsBackAndMiss()
    {
        Exception? threadError = null;
        string? skipReason = null;

        var thread = new System.Threading.Thread(() =>
        {
            EarthD3D11Renderer? renderer = null;
            try
            {
                renderer = new EarthD3D11Renderer();
                renderer.EnsureSize(320, 180);
                var tex = LbpArchiveToolkit.Utils.EarthTextureGenerator.GeneratePlanetTexture("polaroid_test", 128, 64);
                renderer.SetGlobeProcedural(tex, 1.65);

                var frontNormal = new System.Windows.Media.Media3D.Vector3D(0, 0, 1);
                var right = new System.Windows.Media.Media3D.Vector3D(1, 0, 0);
                var up = new System.Windows.Media.Media3D.Vector3D(0, 1, 0);
                var cardCenter = new System.Windows.Media.Media3D.Point3D(0, 0, 1.77);
                renderer.SetPolaroid(tex, cardCenter, frontNormal, right, up, 0.285, 0.310, 0.008, 0.250, 0.022);

                // Camera directly in front sees the polaroid at center (160, 90) and misses at edge (10, 10).
                var frontCam = new System.Windows.Media.Media3D.Point3D(0, 0, 4.73);
                var frontLook = new System.Windows.Media.Media3D.Vector3D(0, 0, -1);
                Assert.True(renderer.HitTestPolaroid(new System.Windows.Point(160, 90), 320, 180, frontCam, frontLook, up, 88.326));
                Assert.False(renderer.HitTestPolaroid(new System.Windows.Point(10, 10), 320, 180, frontCam, frontLook, up, 88.326));

                // Camera on the opposite side is occluded by the globe.
                var backCam = new System.Windows.Media.Media3D.Point3D(0, 0, -4.73);
                var backLook = new System.Windows.Media.Media3D.Vector3D(0, 0, 1);
                Assert.False(renderer.HitTestPolaroid(new System.Windows.Point(160, 90), 320, 180, backCam, backLook, up, 88.326));
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (
                ex.ResultCode == unchecked((int)0x887A0004) ||
                ex.ResultCode == unchecked((int)0x8876086A))
            {
                skipReason = ex.Message;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                renderer?.Dispose();
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.True(threadError == null, $"HitTestPolaroid test failed: {threadError}");
        _ = skipReason;
    }

    [Fact]
    public void EarthD3D11Renderer_SharesGpuMeshesAndTexturesAcrossInstances()
    {
        Exception? threadError = null;
        string? skipReason = null;

        var thread = new System.Threading.Thread(() =>
        {
            EarthD3D11Renderer? renderer = null;
            try
            {
                renderer = new EarthD3D11Renderer();
                renderer.EnsureSize(320, 240);

                static MeshGeometry3D MakeQuad()
                {
                    var geom = new MeshGeometry3D
                    {
                        Positions = [new Point3D(-0.5, -0.5, 0), new Point3D(0.5, -0.5, 0), new Point3D(0.5, 0.5, 0), new Point3D(-0.5, 0.5, 0)],
                        Normals = [new Vector3D(0, 0, 1), new Vector3D(0, 0, 1), new Vector3D(0, 0, 1), new Vector3D(0, 0, 1)],
                        TextureCoordinates = [new System.Windows.Point(0, 0), new System.Windows.Point(1, 0), new System.Windows.Point(1, 1), new System.Windows.Point(0, 1)],
                        TriangleIndices = [0, 1, 2, 0, 2, 3]
                    };
                    geom.Freeze();
                    return geom;
                }

                var diffusePixels = new byte[] { 255, 255, 255, 255 };
                var diffuse = new DecodedStickerImage(diffusePixels, 1, 1);

                var decorAsset = new LbpCommonMeshes.LoadedLbpMeshAsset(
                    [new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse),
                     new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse),
                     new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse)],
                    new Point3D(0, 0, 0), 1.0, []);

                var decors = new List<EarthViewerViewModel.LoadedEarthDecoration>();
                for (int i = 0; i < 10; i++)
                {
                    decors.Add(new EarthViewerViewModel.LoadedEarthDecoration(
                        new PlanetDecorationInfo(new LbpResourceRef(1, string.Empty, 1), Matrix3D.Identity, -1, i, 0, 0, 0, 0, 1.0f, false, 1),
                        decorAsset));
                }
                renderer.SetDecorations(decors, null, showLayers: false, globeRadius: 1.65);
                Assert.Equal((decorAsset.Primitives.Count, 1), renderer.DecorResourceCounts);

                var badgeAsset = new LbpCommonMeshes.LoadedLbpMeshAsset(
                    [new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse)],
                    new Point3D(0, 0, 0), 1.0, []);

                var slots = new List<EarthSlotItem>();
                for (int i = 0; i < 10; i++)
                {
                    slots.Add(new EarthSlotItem
                    {
                        Level = new LevelItem { Id = i + 1, LevelName = $"Level {i + 1}" },
                        LocationX = (ushort)(1000 + i * 4000),
                        LocationY = (ushort)(1000 + i * 3000),
                        HasLocation = true
                    });
                }
                var resolved = EarthGeometryHelper.ResolveSlotPositions(slots, EarthProjectionMode.SphericalUInt16, globeRadius: 1.65);
                Assert.Equal(10, resolved.Count);
                renderer.SetBadges(resolved, showPins: false, useAuthenticBadges: true, badgeAsset, null, _ => Colors.White, null);
                // 10 frames + 10 icons + 1 shared backing mesh; only 1 shared backing texture (no icon textures).
                Assert.Equal((21, 1), renderer.BadgeResourceCounts);

                renderer.SetDecorations([], null, showLayers: false, globeRadius: 1.65);
                renderer.SetBadges([], showPins: false, useAuthenticBadges: true, badgeAsset, null, _ => Colors.White, null);
                Assert.Equal((0, 0), renderer.DecorResourceCounts);
                Assert.Equal((0, 0), renderer.BadgeResourceCounts);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (
                ex.ResultCode == unchecked((int)0x887A0004) || // DXGI_ERROR_UNSUPPORTED
                ex.ResultCode == unchecked((int)0x8876086A))   // D3DERR_NOTAVAILABLE
            {
                skipReason = ex.Message;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                renderer?.Dispose();
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.True(threadError == null, $"EarthD3D11Renderer sharing test failed: {threadError}");
        _ = skipReason;
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, false, false)] // idle
    [InlineData(true, false, false, true, false, true, false, false)] // minimized despite auto-rotate + D3D animations
    [InlineData(true, true, false, true, false, true, true, false)] // minimized despite focus + animations
    [InlineData(false, false, false, true, true, false, false, false)] // auto-rotate paused while hovering a badge
    [InlineData(false, false, true, true, false, false, false, false)] // auto-rotate paused while dragging
    [InlineData(false, true, true, false, false, false, false, false)] // focus paused while dragging
    [InlineData(false, true, false, false, false, false, false, true)] // focusing camera
    [InlineData(false, false, false, true, false, false, false, true)] // auto-rotating, unhovered
    [InlineData(false, false, false, false, false, true, false, true)] // D3D animations active
    [InlineData(false, false, false, false, false, false, true, true)] // WPF animations active
    public void ShouldRunContinuousRenderLoop_ReflectsIdleVsActiveStates(
        bool isMinimized, bool isFocusingCamera, bool isDragging, bool autoRotate,
        bool hasHoveredBadge, bool hasActiveD3DAnimations, bool hasActiveWpfAnimations, bool expected)
    {
        Assert.Equal(expected, LbpArchiveToolkit.Controls.EarthViewportControl.ShouldRunContinuousRenderLoop(
            isMinimized, isFocusingCamera, isDragging, autoRotate,
            hasHoveredBadge, hasActiveD3DAnimations, hasActiveWpfAnimations));
    }

    [Fact]
    public void EarthD3D11Renderer_HasActiveAnimations_TracksMaterialAnimationsAndSoftbodies()
    {
        Exception? threadError = null;
        string? skipReason = null;

        var thread = new System.Threading.Thread(() =>
        {
            EarthD3D11Renderer? renderer = null;
            try
            {
                renderer = new EarthD3D11Renderer();
                Assert.False(renderer.HasActiveAnimations);

                var tex = LbpArchiveToolkit.Utils.EarthTextureGenerator.GeneratePlanetTexture("test_creator", 256, 128);
                renderer.SetGlobeProcedural(tex, 1.65);
                Assert.False(renderer.HasActiveAnimations);

                static MeshGeometry3D MakeQuad()
                {
                    var geom = new MeshGeometry3D
                    {
                        Positions = [new Point3D(-0.5, -0.5, 0), new Point3D(0.5, -0.5, 0), new Point3D(0.5, 0.5, 0), new Point3D(-0.5, 0.5, 0)],
                        Normals = [new Vector3D(0, 0, 1), new Vector3D(0, 0, 1), new Vector3D(0, 0, 1), new Vector3D(0, 0, 1)],
                        TextureCoordinates = [new System.Windows.Point(0, 0), new System.Windows.Point(1, 0), new System.Windows.Point(1, 1), new System.Windows.Point(0, 1)],
                        TriangleIndices = [0, 1, 2, 0, 2, 3]
                    };
                    geom.Freeze();
                    return geom;
                }

                var diffuse = new DecodedStickerImage(new byte[] { 255, 255, 255, 255 }, 1, 1);

                static EarthViewerViewModel.LoadedEarthDecoration MakeDecor(LbpCommonMeshes.LoadedLbpMeshAsset asset) =>
                    new(new PlanetDecorationInfo(new LbpResourceRef(1, string.Empty, 1), Matrix3D.Identity, -1, 0, 0, 0, 0, 0, 1.0f, false, 1), asset);

                var animatedMaterial = new LbpMaterialData
                {
                    ColorAnimations =
                    [
                        new MaterialParamAnim(
                            "color",
                            15,
                            new MaterialAnimKey(1f, 0f, 0f, 1f),
                            [new MaterialAnimKey(1f, 0f, 0f, 1f), new MaterialAnimKey(0f, 1f, 0f, 1f)])
                    ]
                };
                Assert.True(animatedMaterial.HasAnimation);

                var animatedAsset = new LbpCommonMeshes.LoadedLbpMeshAsset(
                    Primitives: [new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse, MaterialData: animatedMaterial)],
                    BoundsCenter: new Point3D(0, 0, 0),
                    BoundsRadius: 1.0,
                    Bones: []);
                renderer.SetDecorations([MakeDecor(animatedAsset)], null, showLayers: false, globeRadius: 1.65);
                Assert.True(renderer.HasActiveAnimations);

                renderer.SetDecorations([], null, showLayers: false, globeRadius: 1.65);
                Assert.False(renderer.HasActiveAnimations);

                var softbodyData = new LbpSoftbodyData(
                    RestPositions: [new Point3D(0, 0, 0), new Point3D(1, 0, 0), new Point3D(1, 0, 0)],
                    Springs: [new LbpSoftbodySpring(0, 1, 1.0f)],
                    Mass: [0.0f, 1.0f, 1.0f]);
                Assert.True(softbodyData.HasActiveSimulation);

                var softbodyAsset = new LbpCommonMeshes.LoadedLbpMeshAsset(
                    Primitives: [new LbpCommonMeshes.LoadedMeshPrimitive(MakeQuad(), null, diffuse, SourceVertexIndices: [0, 1, 2])],
                    BoundsCenter: new Point3D(0, 0, 0),
                    BoundsRadius: 1.0,
                    Bones: [],
                    SoftbodyData: softbodyData);
                renderer.SetDecorations([MakeDecor(softbodyAsset)], null, showLayers: false, globeRadius: 1.65);
                Assert.True(renderer.HasActiveAnimations);

                renderer.SetDecorations([], null, showLayers: false, globeRadius: 1.65);
                Assert.False(renderer.HasActiveAnimations);

                renderer.Dispose();
                Assert.False(renderer.HasActiveAnimations);
                renderer = null;
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (
                ex.ResultCode == unchecked((int)0x887A0004) || // DXGI_ERROR_UNSUPPORTED
                ex.ResultCode == unchecked((int)0x8876086A))   // D3DERR_NOTAVAILABLE
            {
                skipReason = ex.Message;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                renderer?.Dispose();
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.True(threadError == null, $"EarthD3D11Renderer.HasActiveAnimations test failed: {threadError}");
        _ = skipReason;
    }

    [Fact]
    public void LbpAnimationData_TryParsePacked_EvaluatesInterpolatedSkinMatrices()
    {
        static void I16(List<byte> b, short v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F16(List<byte> b, float v)
        {
            ushort h = BitConverter.HalfToUInt16Bits((Half)v);
            b.Add((byte)(h >> 8));
            b.Add((byte)h);
        }

        // Build packed animData for 1 bone, 2 frames, rotating bone 0 around Z axis.
        var animData = new List<byte>();
        I32(animData, 0x12345678); // animHash
        animData.Add(0xFF);        // parent = -1
        animData.Add(0xFF);        // firstChild = -1
        animData.Add(0xFF);        // nextSibling = -1
        animData.Add(0);           // padding
        animData.Add(0);           // rotBonesAnimated = [0]
        animData.Add(0);           // align to 2 bytes

        // Frame 0 rotation (identity) + Frame 1 rotation (~30 deg around Z: z=sin(15°)=0.2588)
        short zRot = (short)Math.Round(Math.Sin(Math.PI / 12.0) * 0x7FFF);
        I16(animData, 0); I16(animData, 0); I16(animData, 0);    // bone 0 frame 0
        I16(animData, 0); I16(animData, 0); I16(animData, zRot); // bone 0 frame 1

        // Position (0,0,0) and Scale (1,1,1) for frame 0
        F16(animData, 0f); F16(animData, 0f); F16(animData, 0f);
        F16(animData, 1f); F16(animData, 1f); F16(animData, 1f);

        var data = new List<byte>();
        I16(data, 2);   // numFrames
        I16(data, 24);  // fps
        I16(data, 0);   // loopStart
        data.Add(0);    // morphCount
        data.Add(1);    // boneCount
        data.Add(1);    // rotAnims
        data.Add(0);    // posAnims
        data.Add(0);    // scaleAnims
        data.Add(0);    // morphAnims
        I16(data, 0);   // locatorKeys
        I32(data, animData.Count);
        data.AddRange(animData);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "ANM",
            RevisionHead = 0x380,
            CompressionFlags = 0,
            Data = [.. data]
        };

        var anim = LbpAnimationData.TryParse(container);
        Assert.NotNull(anim);
        Assert.True(anim!.HasValidAnimation);
        Assert.Equal((short)2, anim.NumFrames);

        var meshBones = new[]
        {
            new LbpMeshBone("chandelier_root", -1, Matrix3D.Identity, Matrix3D.Identity, AnimHash: 0x12345678)
        };
        var mats = new System.Numerics.Matrix4x4[1];

        anim.EvaluateSkinMatrices(meshBones, mats, timeSeconds: 0.0);
        float m12At0 = mats[0].M12;

        // Duration = 2 / 24s; evaluate halfway between frame 0 and frame 1 (t = 1/48s).
        anim.EvaluateSkinMatrices(meshBones, mats, timeSeconds: 1.0 / 48.0);
        float m12AtMid = mats[0].M12;

        anim.EvaluateSkinMatrices(meshBones, mats, timeSeconds: 1.0 / 24.0);
        float m12At1 = mats[0].M12;

        Assert.InRange(m12At0, -0.001f, 0.001f);
        Assert.True(m12At1 > 0.45f && m12At1 < 0.55f, $"Expected ~sin(30°)=0.5 at frame 1, got {m12At1}");
        Assert.True(m12AtMid > m12At0 + 0.1f && m12AtMid < m12At1 - 0.1f, $"Expected interpolated value between frame 0 and 1, got {m12AtMid}");
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_ExtractsAnimAndSpriteLightFlickerAndSuppressesFalseGuidFlag()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        var td = new List<byte>();

        // Thing 1: Animated PRenderMesh
        td.Add(0xAA);
        I32(td, 100);
        I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, (1UL << 3) | (1UL << 4));
        I32(td, 1); // rmRef
        I32(td, 0); td.Add(2); I32(td, 55555); // mesh GUID
        I32(td, 0); // boneCount
        I32(td, 0); td.Add(2); I32(td, 66666); // anim GUID
        F32(td, 0.25f); // animPos
        F32(td, 1.5f);  // animSpeed
        td.Add(1);      // animLoop
        F32(td, 0.1f);  // loopStart
        F32(td, 0.9f);  // loopEnd
        I32(td, -1);    // editorColor
        td.Add(0); td.Add(0); td.Add(3); F32(td, 1f);
        I32(td, 2); I32(td, 0); I32(td, 0); // PPos
        WriteM44Translation(td, 10f, 20f, 30f);

        // Thing 2: Flickering PSpriteLight
        td.Add(0xAA);
        I32(td, 101);
        I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, (1UL << 4) | (1UL << 11));
        I32(td, 3); I32(td, 0); I32(td, 0); // PPos
        WriteM44Translation(td, 1f, 2f, 3f);
        I32(td, 4); // slRef
        F32(td, 1.0f); F32(td, 0.8f); F32(td, 0.3f); F32(td, 1.0f); // color
        F32(td, 0.6f); F32(td, 0.3f); F32(td, 0.1f); F32(td, 1.0f); // colorOff
        F32(td, 2.0f); // multiplier
        F32(td, 0.5f); // multiplierOff
        F32(td, 80f);  // glowRadius
        F32(td, 10f);  // farDist
        F32(td, 5f);   // sourceSize
        I32(td, 0);    // falloffTexture resource flags (v > 0x22e)
        td.Add(0);     // falloffTexture = null
        I32(td, 0);    // lookAt = null
        td.Add(0);     // spotlight = false
        F32(td, 0f);   // fogAmount
        F32(td, 3.0f); // onSpeed
        F32(td, 4.0f); // offSpeed
        F32(td, 0.6f); // flickerProb
        F32(td, 0.7f); // flickerAmount

        // False 0xAA hit shaped like a plan GUID + -1 (0x19177fffffff)
        td.Add(0xAA);
        I32(td, 102);
        I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, 0x00019177FFFFFFFFUL);

        var data = new List<byte>();
        I32(data, 0x360);
        I32(data, td.Count);
        data.AddRange(td);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(55555u, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.DynamicMeshInstances);
        var inst = Assert.Single(info.DynamicMeshInstances!);
        Assert.True(inst.AnimRef.HasValue);
        Assert.Equal(66666u, inst.AnimRef!.Value.Guid);
        Assert.Equal(0.25f, inst.AnimPos, 3);
        Assert.Equal(1.5f, inst.AnimSpeed, 3);
        Assert.True(inst.AnimLoop);
        Assert.Equal(0.1f, inst.LoopStart, 3);
        Assert.Equal(0.9f, inst.LoopEnd, 3);

        Assert.NotNull(info.SpriteLights);
        var light = Assert.Single(info.SpriteLights!);
        Assert.True(light.ColorOff.HasValue);
        Assert.Equal(0.5f, light.MultiplierOff, 3);
        Assert.Equal(3.0f, light.OnSpeed, 3);
        Assert.Equal(4.0f, light.OffSpeed, 3);
        Assert.Equal(0.6f, light.FlickerProb, 3);
        Assert.Equal(0.7f, light.FlickerAmount, 3);

        Assert.Null(info.SkippedPartSummaries);
    }

    [Fact]
    public void LbpAnimationData_TryParseLegacyCompressed_DecodesNegativeParentAndKeepsUnmatchedRootInThingSpace()
    {
        static void F32(List<byte> b, float v)
        {
            int bits = BitConverter.SingleToInt32Bits(v);
            b.Add((byte)(bits >> 24)); b.Add((byte)(bits >> 16)); b.Add((byte)(bits >> 8)); b.Add((byte)bits);
        }
        static void I16(List<byte> b, short v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void Uleb(List<byte> b, uint v)
        {
            while (v >= 0x80) { b.Add((byte)((v & 0x7F) | 0x80)); v >>= 7; }
            b.Add((byte)v);
        }
        static void S32(List<byte> b, int v) => Uleb(b, unchecked((uint)((v << 1) ^ (v >> 31))));

        // Legacy (< 0x378) compressed-integer RAnimation with 1 root bone (parent = -1 -> zigzag 1)
        var data = new List<byte>();
        Uleb(data, 1);         // boneCount
        Uleb(data, 0x2222);    // animHash
        S32(data, -1);         // parent
        S32(data, -1);         // firstChild
        S32(data, -1);         // nextSibling
        Uleb(data, 2);         // numFrames
        Uleb(data, 24);        // fps
        Uleb(data, 0);         // morphCount
        Uleb(data, 1); I16(data, 0); // rotBonesAnimated = [0]
        Uleb(data, 0);         // posBonesAnimated
        Uleb(data, 0);         // scaledBonesAnimated
        Uleb(data, 0);         // morphsAnimated
        // packedRotation (2 quats)
        Uleb(data, 2);
        F32(data, 0); F32(data, 0); F32(data, 0); F32(data, 1);
        F32(data, 0); F32(data, 0); F32(data, 0); F32(data, 1);
        // packedPosition (1 v4)
        Uleb(data, 1);
        F32(data, 0); F32(data, 0); F32(data, 0); F32(data, 1);
        // packedScale (1 v4)
        Uleb(data, 1);
        F32(data, 1); F32(data, 1); F32(data, 1); F32(data, 1);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "ANM",
            RevisionHead = 0x272,
            CompressionFlags = LbpResourceContainer.CompressionIntegers,
            Data = [.. data]
        };

        var anim = LbpAnimationData.TryParse(container);
        Assert.NotNull(anim);
        Assert.Equal((sbyte)-1, anim!.Bones[0].Parent);

        // Unmatched root bone must keep InvSkinPoseMatrix (Thing-local space), NOT collapse to Identity.
        var skinPose = Matrix3D.Identity;
        skinPose.OffsetX = 29582;
        var invSkinPose = Matrix3D.Identity;
        invSkinPose.OffsetX = -29582;
        var unmatchedMeshBones = new[] { new LbpMeshBone("other_root", -1, skinPose, invSkinPose, AnimHash: 0x9999) };
        var mats = new System.Numerics.Matrix4x4[1];

        Assert.False(anim.HasAnyMatchingBone(unmatchedMeshBones));
        Assert.True(anim.EvaluateSkinMatrices(unmatchedMeshBones, mats, 0.0));
        Assert.Equal(-29582f, mats[0].M41, 1);
    }

    [Fact]
    public void LbpAnimationData_EvaluateSkinMatrices_TransformsAuthoringSpaceRootIntoThingLocalSpace()
    {
        // Mirrors Da Vinci's Hideout chandelier: raw mesh & animation root are in Maya world space
        // around (-29552, 6408, 10344) with 90° X rotation; skinning must match ApplySkinning() in Thing-local space.
        var rot90X = System.Numerics.Matrix4x4.CreateRotationX(MathF.PI * 0.5f);
        var rootSkin = rot90X * System.Numerics.Matrix4x4.CreateTranslation(-29552f, 6408f, 10344f);
        System.Numerics.Matrix4x4.Invert(rootSkin, out var rootInvSkin);

        static Matrix3D ToWpf(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        var q90X = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitX, MathF.PI * 0.5f);
        var anim = new LbpAnimationData
        {
            Bones = [new LbpAnimBone(0x1111, -1, -1, -1)],
            NumFrames = 2,
            Fps = 30,
            PackedRotation = [new(q90X.X, q90X.Y, q90X.Z, q90X.W)],
            PackedPosition = [new(-29552f, 6408f, 10344f, 1f)],
            PackedScale = [new(1f, 1f, 1f, 1f)]
        };

        var meshBones = new[]
        {
            new LbpMeshBone("chandelier_root", -1, ToWpf(rootSkin), ToWpf(rootInvSkin), AnimHash: 0x1111)
        };
        var mats = new System.Numerics.Matrix4x4[1];
        Assert.True(anim.EvaluateSkinMatrices(meshBones, mats, 0.0));

        var rawCenter = new System.Numerics.Vector3(-29582f, 6409f, 8849f);
        var animatedCenter = System.Numerics.Vector3.Transform(rawCenter, mats[0]);
        var staticCenter = System.Numerics.Vector3.Transform(rawCenter, rootInvSkin);

        Assert.Equal(staticCenter.X, animatedCenter.X, 1);
        Assert.Equal(staticCenter.Y, animatedCenter.Y, 1);
        Assert.Equal(staticCenter.Z, animatedCenter.Z, 1);
    }

    [Fact]
    public void LbpMaterialData_ReceiveSpriteLights_MatchesGfxMaterialFlag()
    {
        Assert.True(new LbpMaterialData { Flags = 0 }.ReceiveSpriteLights);
        Assert.True(new LbpMaterialData { Flags = 0x400 }.ReceiveSpriteLights);
        Assert.False(new LbpMaterialData { Flags = 0x100 | 0x200 }.ReceiveSpriteLights);
        Assert.False(new LbpMaterialData { Flags = 0x200 }.ReceiveShadows);
        Assert.True(new LbpMaterialData { Flags = 0x100 }.ReceiveShadows);
    }

    [Fact]
    public void PlanetLevelParser_TryParseWorldBackdropOffset_ReadsLbp3Offset()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));

        var data = new List<byte>();
        data.Add(0xAA);
        I32(data, 1);  // uid
        I32(data, 0);  // parentRef = null
        I32(data, 0);  // groupHead = null
        I32(data, 0);  // oldEmitter = null
        data.Add(0); data.Add(0); data.Add(0); data.Add(0); // createdBy, changedBy
        I32(data, 0);  // planGUID
        data.Add(0);   // flags byte (v >= 0x341)
        I32(data, 0);  // partsRevision
        U64(data, 1UL << 2); // Part.WORLD
        I32(data, 1);  // worldRef
        F32(data, 125.5f);
        F32(data, -40.0f);
        F32(data, 300.25f);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "LVL",
            RevisionHead = (0x75 << 16) | 0x3F8, // LBP3 subVersion 0x75 >= 0x6d
            CompressionFlags = 0,
            Data = [.. data]
        };

        var offset = PlanetLevelParser.TryParseWorldBackdropOffset(container);
        Assert.True(offset.HasValue);
        Assert.Equal(125.5f, offset!.Value.X, 2);
        Assert.Equal(-40.0f, offset.Value.Y, 2);
        Assert.Equal(300.25f, offset.Value.Z, 2);
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_CapturesFalloffTextureAndResolvesSpotlightDirection()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        var td = new List<byte>();
        // Target mesh Thing (uid = 200) at (0, -100, 0)
        td.Add(0xAA);
        I32(td, 200); I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, (1UL << 3) | (1UL << 4));
        I32(td, 1); I32(td, 0); td.Add(2); I32(td, 44444); // mesh
        I32(td, 0); // boneCount
        I32(td, 0); td.Add(0); // anim
        F32(td, 0); F32(td, 1); td.Add(1); F32(td, 0); F32(td, 1);
        I32(td, -1); td.Add(0); td.Add(0); td.Add(3); F32(td, 1f);
        I32(td, 2); I32(td, 0); I32(td, 0);
        WriteM44Translation(td, 0f, -100f, 0f);

        // Spotlight Thing at (0, 0, 0) looking at uid = 200 with falloffTexture GUID 7777
        td.Add(0xAA);
        I32(td, 201); I32(td, 0); I32(td, 0); I32(td, 0);
        td.Add(0); td.Add(0); td.Add(0); td.Add(0);
        I32(td, 0); td.Add(0); I32(td, 0);
        U64(td, (1UL << 4) | (1UL << 11));
        I32(td, 3); I32(td, 0); I32(td, 0);
        WriteM44Translation(td, 0f, 0f, 0f);
        I32(td, 4);
        F32(td, 1f); F32(td, 0.9f); F32(td, 0.7f); F32(td, 1f);
        F32(td, 0f); F32(td, 0f); F32(td, 0f); F32(td, 0f);
        F32(td, 2.0f); F32(td, 0f); F32(td, 200f); F32(td, 50f); F32(td, 10f);
        I32(td, 0); td.Add(2); I32(td, 7777); // falloffTexture GUID 7777
        I32(td, 200); // lookAt Thing uid = 200
        td.Add(1);    // spotlight = true
        F32(td, 0.2f); // fogAmount
        F32(td, 1f); F32(td, 1f); F32(td, 0f); F32(td, 0f);

        var data = new List<byte>();
        I32(data, 0x360);
        I32(data, td.Count);
        data.AddRange(td);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(44444u, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.SpriteLights);
        var light = Assert.Single(info.SpriteLights!);
        Assert.True(light.FalloffTexture.HasValue);
        Assert.Equal(7777u, light.FalloffTexture!.Value.Guid);
        Assert.True(light.IsSpotlight);
        Assert.True(light.SpotDirection.HasValue);
        Assert.Equal(0.0, light.SpotDirection!.Value.X, 3);
        Assert.Equal(-1.0, light.SpotDirection!.Value.Y, 3);
        Assert.Equal(0.0, light.SpotDirection!.Value.Z, 3);
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_HandlesInlineLookAtInSpriteLight()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U64(List<byte> b, ulong v) { I32(b, (int)(v >> 32)); I32(b, (int)(v & 0xFFFFFFFF)); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteM44Translation(List<byte> b, float tx, float ty, float tz)
        {
            F32(b, 1); F32(b, 0); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 1); F32(b, 0); F32(b, 0);
            F32(b, 0); F32(b, 0); F32(b, 1); F32(b, 0);
            F32(b, tx); F32(b, ty); F32(b, tz); F32(b, 1);
        }

        // version 0x360 with an inline 0xAA Thing inside PSpriteLight.lookAt
        var tdInline = new List<byte>();
        tdInline.Add(0xAA);
        I32(tdInline, 300); I32(tdInline, 0); I32(tdInline, 0); I32(tdInline, 0);
        tdInline.Add(0); tdInline.Add(0); tdInline.Add(0); tdInline.Add(0);
        I32(tdInline, 0); tdInline.Add(0); I32(tdInline, 0);
        U64(tdInline, (1UL << 4) | (1UL << 11));
        I32(tdInline, 1); I32(tdInline, 0); I32(tdInline, 0);
        WriteM44Translation(tdInline, 10f, 20f, 30f);
        I32(tdInline, 2); // slRef
        F32(tdInline, 1f); F32(tdInline, 0.5f); F32(tdInline, 0.25f); F32(tdInline, 1f); // color
        F32(tdInline, 0f); F32(tdInline, 0f); F32(tdInline, 0f); F32(tdInline, 0f); // colorOff
        F32(tdInline, 2.0f); F32(tdInline, 0f); F32(tdInline, 150f); F32(tdInline, 40f); F32(tdInline, 8f);
        I32(tdInline, 0); tdInline.Add(0); // falloffTexture = null
        // Inline lookAt Thing (ref=50, 0xAA marker, v >= 0x341: uid, parent, groupHead, oldEmitter, createdBy, changedBy, planGUID, flags, partsRev, partFlags=0)
        I32(tdInline, 50);
        tdInline.Add(0xAA);
        I32(tdInline, 301); // uid
        I32(tdInline, 0); I32(tdInline, 0); I32(tdInline, 0); // parent, groupHead, oldEmitter
        tdInline.Add(0); tdInline.Add(0); tdInline.Add(0); tdInline.Add(0); // createdBy, changedBy
        I32(tdInline, 0); // planGUID
        tdInline.Add(0);  // flags
        I32(tdInline, 0); // partsRev
        U64(tdInline, 0UL); // no parts
        // Fields AFTER lookAt:
        tdInline.Add(1);    // spotlight = true
        F32(tdInline, 0.3f); // fogAmount
        F32(tdInline, 4.5f); // onSpeed
        F32(tdInline, 2.5f); // offSpeed
        F32(tdInline, 0.4f); // flickerProb
        F32(tdInline, 0.6f); // flickerAmount

        var dataInline = new List<byte>();
        I32(dataInline, 0x360);
        I32(dataInline, tdInline.Count);
        dataInline.AddRange(tdInline);
        var containerInline = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x360,
            CompressionFlags = 0,
            Data = [.. dataInline]
        };

        var infoInline = LbpPlanReader.TryParseBackdrop(containerInline);
        Assert.NotNull(infoInline.SpriteLights);
        var l1 = Assert.Single(infoInline.SpriteLights!);
        Assert.True(l1.IsSpotlight);
        Assert.Equal(4.5f, l1.OnSpeed, 3);
        Assert.Equal(2.5f, l1.OffSpeed, 3);
        Assert.Equal(0.4f, l1.FlickerProb, 3);
        Assert.Equal(0.6f, l1.FlickerAmount, 3);
    }

    [Fact]
    public void LbpMaterialData_TryParse_ExtractsSelfIllumMixWithThingColor()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteEmptyAnim(List<byte> b)
        {
            F32(b, 0); F32(b, 0); F32(b, 0); F32(b, 0); // base
            I32(b, 0); // components count
            I32(b, 0); // name len
            b.Add(0);  // mask
        }
        static void WriteBox(List<byte> b, int type, params int[] prm)
        {
            I32(b, type);
            I32(b, 8);
            for (int i = 0; i < 8; i++) I32(b, i < prm.Length ? prm[i] : 0);
            F32(b, 0); F32(b, 0); F32(b, 0); F32(b, 0); // rect
            I32(b, 0); // subType
            WriteEmptyAnim(b);
            WriteEmptyAnim(b);
        }
        static void WriteWire(List<byte> b, int from, int to, byte portFrom, byte portTo)
        {
            I32(b, from); I32(b, to);
            b.Add(portFrom); b.Add(portTo);
            b.Add(0); b.Add(0); b.Add(0); b.Add(0); b.Add(0); // swizzle[5]
        }

        // Mirrors gamedata/gmat/magic_bag_user.gmat (used by unthemed_antenna_glow.mol on GhostSnowMan318)
        var d = new List<byte>();
        I32(d, 0x709); // flags
        F32(d, 0.5f);  // alphaTestLevel
        d.Add(0); d.Add(0); d.Add(1); // alphaLayer, alphaMode, shadowCastMode
        F32(d, 0.5f); F32(d, 1.0f); F32(d, 1.0f); F32(d, 0.01f); // bump, cosPow, reflBlur, refrIdx
        for (int i = 0; i < 10; i++) I32(d, 0); // blobOffsets (v=0x3ad -> 10)
        I32(d, 0); // ps3BinaryCode len
        for (int i = 0; i < 8; i++) { I32(d, 0); d.Add(0); } // 8 null textures
        I32(d, 0); // wrapS
        I32(d, 0); // wrapT
        I32(d, 4); // boxCount
        WriteBox(d, 0); // [0] OUTPUT
        WriteBox(d, 3); // [1] COLOR(0, 0, 0, 0)
        WriteBox(d, 2); // [2] THING_COLOR
        WriteBox(d, 12, BitConverter.SingleToInt32Bits(0.4f)); // [3] MIX(..., 0.4)
        I32(d, 3); // wireCount
        WriteWire(d, 1, 3, 0, 0); // COLOR -> MIX.0
        WriteWire(d, 2, 3, 0, 1); // THING_COLOR -> MIX.1
        WriteWire(d, 3, 0, 0, 4); // MIX -> OUTPUT.SELF_ILLUM

        var container = new LbpResourceContainer
        {
            ResourceMagic = "GMT",
            RevisionHead = 0x3ad,
            CompressionFlags = 0,
            Data = [.. d]
        };

        var mat = LbpMaterialData.TryParse(container);
        Assert.NotNull(mat);
        Assert.True(mat!.HasSelfIlluminationPort);
        Assert.True(mat.EmissiveUsesThingColor);
        Assert.True(mat.EmissiveColorTint.HasValue);
        Assert.Equal(0.4f, mat.EmissiveColorTint!.Value.R, 3);
        Assert.Equal(0.4f, mat.EmissiveColorTint.Value.G, 3);
        Assert.Equal(0.4f, mat.EmissiveColorTint.Value.B, 3);
    }

    [Fact]
    public void EarthD3D11Renderer_FogParams_MatchBrdfCgScalingAndStrength()
    {
        // Dense close fog (e.g. FogNear = 0, FogFar = 4000) reaches the planet at full strength (1.0),
        // scaled by GlobeRadius / RSX Earth radius (1.65 / 3276.7).
        float expectedScale = 1.65f / EarthD3D11Renderer.LbpEarthWorldRadius;
        var closeFog = EarthD3D11Renderer.ComputePlanetFogParams(0f, 4000f, 1.65f);
        Assert.True(closeFog.HasFogRange);
        Assert.Equal(0f, closeFog.FogNear, 4);
        Assert.Equal(4000f * expectedScale, closeFog.FogFar, 4);
        Assert.Equal(1.0f, closeFog.FogStrength, 4);

        // JimmyJ75-style fog (5593..38866) starts just in front of the Earth at RSX camera distance 4.73.
        var jimmy = EarthD3D11Renderer.ComputePlanetFogParams(5593f, 38866f, 1.65f);
        Assert.True(jimmy.HasFogRange);
        Assert.Equal(5593f * expectedScale, jimmy.FogNear, 3);
        Assert.Equal(38866f * expectedScale, jimmy.FogFar, 3);
        Assert.Equal(1.0f, jimmy.FogStrength, 4);

        // Degenerate raw range (FogFar <= FogNear) disables fog instead of comparing raw Far to scaled Near.
        var degen = EarthD3D11Renderer.ComputePlanetFogParams(5000f, 4000f, 1.65f);
        Assert.False(degen.HasFogRange);
        Assert.Equal(0f, degen.FogStrength, 4);

        // Backdrop fog uses full strength and preserves close FogNear without a 6-unit floor.
        var bdClose = EarthD3D11Renderer.ComputeBackdropFogParams(500f, 4000f, 0.001f, hasCustomFog: true);
        Assert.Equal(0.5f, bdClose.FogNear, 4);
        Assert.Equal(4.0f, bdClose.FogFar, 4);
        Assert.Equal(1.0f, bdClose.FogStrength, 4);

        var bdOff = EarthD3D11Renderer.ComputeBackdropFogParams(500f, 4000f, 0.001f, hasCustomFog: false);
        Assert.Equal(0f, bdOff.FogStrength, 4);
    }

    [Fact]
    public void LbpMaterialData_TryParse_ExtractsConstantOpacityColor()
    {
        static void I32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void F32(List<byte> b, float v) => I32(b, BitConverter.SingleToInt32Bits(v));
        static void WriteEmptyAnim(List<byte> b)
        {
            F32(b, 0); F32(b, 0); F32(b, 0); F32(b, 0);
            I32(b, 0); I32(b, 0); b.Add(0);
        }
        static void WriteBox(List<byte> b, int type, params int[] prm)
        {
            I32(b, type);
            I32(b, 8);
            for (int i = 0; i < 8; i++) I32(b, i < prm.Length ? prm[i] : 0);
            F32(b, 0); F32(b, 0); F32(b, 0); F32(b, 0);
            I32(b, 0);
            WriteEmptyAnim(b);
            WriteEmptyAnim(b);
        }

        // Mirrors vic_lab_wall_lamp_glassy.gmat (Picture Frame - Lady glass pane):
        // alphaMode = 4 (premultiplied alpha), COLOR(0.5, 0.5, 0.5, 0.5) -> OUTPUT.OPACITY
        var d = new List<byte>();
        I32(d, 0x708); // flags
        F32(d, 0.05f); // alphaTestLevel
        d.Add(0x80); d.Add(4); d.Add(1); // alphaLayer=0x80, alphaMode=4, shadowCastMode=1
        F32(d, 0.5f); F32(d, 5.7f); F32(d, 3.0f); F32(d, 0.01f);
        for (int i = 0; i < 10; i++) I32(d, 0); // blobOffsets (v=0x3a3 -> 10)
        I32(d, 0); // ps3BinaryCode len
        for (int i = 0; i < 8; i++) { I32(d, 0); d.Add(0); } // 8 null textures
        I32(d, 0); I32(d, 0); // wrapS, wrapT
        I32(d, 2); // boxCount
        WriteBox(d, 0); // [0] OUTPUT
        int half = BitConverter.SingleToInt32Bits(0.5f);
        WriteBox(d, 3, half, half, half, half); // [1] COLOR(0.5, 0.5, 0.5, 0.5)
        I32(d, 1); // wireCount
        I32(d, 1); I32(d, 0); d.Add(0); d.Add(1); // box[1] -> OUTPUT.OPACITY (port 1)
        d.Add(0); d.Add(0); d.Add(0); d.Add(0); d.Add(0); // swizzle

        var container = new LbpResourceContainer
        {
            ResourceMagic = "GMT",
            RevisionHead = 0x3a3,
            CompressionFlags = 0,
            Data = [.. d]
        };

        var mat = LbpMaterialData.TryParse(container);
        Assert.NotNull(mat);
        Assert.True(mat!.HasOpacityPort);
        Assert.Equal(-1, mat.OpacityTextureSlot);
        Assert.True(mat.OpacityConstant.HasValue);
        Assert.Equal(0.5f, mat.OpacityConstant!.Value, 3);
    }

    [Fact]
    public void GlassMode1WithOpacityConstant_IsTreatedAsSolidGlassPerBrdfCg()
    {
        // Mirrors ima_taka icicles: layer=0xC0 (GLASS), mode=1 (alpha blend), OPACITY=COLOR(0.10), no opTex.
        var icicles = new LbpMaterialData
        {
            AlphaLayer = 0xC0,
            AlphaMode = 1,
            HasOpacityPort = true,
            OpacityConstant = 0.10f
        };
        Assert.True(EarthD3D11Renderer.IsSolidGlassMaterial(icicles, hasOpacityTex: false, isAdditive: false));
        Assert.False(EarthD3D11Renderer.IsSolidGlassMaterial(icicles, hasOpacityTex: true, isAdditive: false));

        // Contrast with vic_lab_wall_lamp_glassy.gmat (layer=0x80, mode=4, OPACITY=COLOR(0.50)).
        var lampGlass = new LbpMaterialData
        {
            AlphaLayer = 0x80,
            AlphaMode = 4,
            HasOpacityPort = true,
            OpacityConstant = 0.50f
        };
        Assert.False(EarthD3D11Renderer.IsSolidGlassMaterial(lampGlass, hasOpacityTex: false, isAdditive: false));
    }

    [Fact]
    public void TryParseWorldBackdropPlan_ReadsLbp2BackdropPlanWithTailValidation()
    {
        // Mirrors LBP2 v0x3F8 PWorld.backdropPlan followed by PWorld tail booleans/counts.
        var bytes = new List<byte>
        {
            0x00, 0x00, 0x00, // leading padding
            // Unrelated plan ref with invalid tail (should be ignored)
            0x02, 0x00, 0x00, 0xCC, 0x6A,
            0x00, // backdropNewPlan = null
            0x99, 0x99, 0x99, 0x99, 0x99, 0x99, 0x99, 0x99, 0x99, 0x99,
            // Real PWorld.backdropPlan = 0x00046189
            0x02, 0x00, 0x04, 0x61, 0x89,
            0x00, // backdropNewPlan = null
            0x00, // subLevel
            0x00, // scoreLocked
            0x00, 0x00, 0x00, 0x00, // debugTimeInLevel (uncompressed)
            0x01, // useEvenNewerCheckpointCode
            0x00, 0x00, 0x00, 0x00, // moveCursorCount = 0
            0x01, // minPlayers
            0x04, // maxPlayers
            0x00, // moveRecommended
            0x01, // fixInvalidInOutMoverContacts
            0x00  // continueMusic
        };

        var container = new LbpResourceContainer
        {
            ResourceMagic = "LVL",
            RevisionHead = 0x3F8,
            CompressionFlags = 0,
            Data = [.. bytes],
            Dependencies =
            [
                new LbpResourceRef(0x0000CC6Au, string.Empty, LbpResourceContainer.ResTypePlan),
                new LbpResourceRef(0x00046189u, string.Empty, LbpResourceContainer.ResTypePlan)
            ]
        };

        var result = PlanetLevelParser.TryParseWorldBackdropPlan(container);
        Assert.NotNull(result);
        Assert.Equal("00046189", result!.Value.DisplayKey);
    }

    [Fact]
    public void ShouldUseAdditiveRayPath_BypassesReflectiveAndSpecularNormalSurfaces()
    {
        // Mirrors proc_mup_attactogel_alpha.gmat (Ferkel's ocean with editorColor=0xFF000000)
        var ocean = new LbpMaterialData
        {
            AlphaLayer = 0x80,
            AlphaMode = 2,
            HasReflectPort = true,
            HasSpecularPort = true,
            HasBumpPort = true,
            HasOpacityPort = true,
            HasSelfIlluminationPort = true
        };
        Assert.False(EarthD3D11Renderer.ShouldUseAdditiveRayPath(ocean, allowStickerOverlay: true));

        var specBumpOnly = new LbpMaterialData
        {
            AlphaLayer = 0x80,
            AlphaMode = 2,
            HasSpecularPort = true,
            HasBumpPort = true
        };
        Assert.False(EarthD3D11Renderer.ShouldUseAdditiveRayPath(specBumpOnly, allowStickerOverlay: false));
    }

    [Fact]
    public void LbpMaterialData_Normal2AnimatedTextureBox_DistinguishesSameUnitNormalBoxes()
    {
        var animA = new MaterialParamAnim("b11", 4, new MaterialAnimKey(0, 1.6f, -1.66f, 0),
            [new MaterialAnimKey(0, 1.6f, -1.66f, 0), new MaterialAnimKey(0, 1.6f, 0.34f, 0)]);
        var animB = new MaterialParamAnim("b12", 4, new MaterialAnimKey(0, 0.5f, 0.25f, 0),
            [new MaterialAnimKey(0, 0.5f, 0.25f, 0), new MaterialAnimKey(0, 0.5f, 1.25f, 0)]);

        // Mirrors proc_cosmos_popov_white_glassy.gmat ("Freaky Clouds"): two boxes on unit 1.
        var mat = new LbpMaterialData
        {
            NormalTextureSlot = 1,
            Normal2TextureSlot = 1,
            Textures = [null, new LbpResourceRef(144983, "", 1)],
            TextureBoxes =
            [
                new MaterialTextureBoxInfo(1, 0, 1, 1, 0, 0, animA, null, SubType: 1, M00: 0, M01: 1.6f, M10: -1.6f, M11: 0),
                new MaterialTextureBoxInfo(1, 0, 1, 1, 0, 0, animB, null, SubType: 1, M00: 0, M01: 0.5f, M10: -0.5f, M11: 0)
            ]
        };

        Assert.True(mat.HasNormalUvAnimation);
        Assert.True(mat.HasNormal2UvAnimation);
        Assert.Equal("b11", mat.NormalAnimatedTextureBox!.Anim1!.Name);
        Assert.Equal("b12", mat.Normal2AnimatedTextureBox!.Anim1!.Name);
    }

    [Fact]
    public void LbpMaterialData_IsSpecular_DoesNotTriggerSolelyFromReflectPort()
    {
        // Mirrors dcc_proc_space.gmat (flags=0x2000, only REFLECT wired, no SPECULAR port or flag).
        var reflectOnly = new LbpMaterialData
        {
            Flags = 0x2000,
            CosinePower = 0.0f,
            ReflectionBlur = 0.0f,
            HasReflectPort = true,
            HasSpecularPort = false
        };
        Assert.False(reflectOnly.IsSpecular);
        Assert.True(reflectOnly.IsReflectiveOrGlassy);

        var reflectWithSpec = new LbpMaterialData
        {
            Flags = 0x2708,
            CosinePower = 1.0f,
            ReflectionBlur = 0.0f,
            HasReflectPort = true,
            HasSpecularPort = true
        };
        Assert.True(reflectWithSpec.IsSpecular);
    }

    [Fact]
    public void EarthShaders_MainAndAdditiveCompile_WithReflectTintAndEmissiveFresnel()
    {
        var ps = Compiler.Compile(EarthShaders.MainHlsl, "PS_Main", "EarthShaders.hlsl", "ps_5_0");
        Assert.True(ps.Length > 0);

        var psAdd = Compiler.Compile(EarthShaders.MainHlsl, "PS_Additive", "EarthShaders.hlsl", "ps_5_0");
        Assert.True(psAdd.Length > 0);
    }

    [Fact]
    public void BackdropBlurHlsl_AllStagesCompile()
    {
        var vs = Compiler.Compile(EarthShaders.BackdropBlurHlsl, "VS_Fullscreen", "EarthBlur.hlsl", "vs_5_0");
        var psBlur = Compiler.Compile(EarthShaders.BackdropBlurHlsl, "PS_Blur", "EarthBlur.hlsl", "ps_5_0");
        var psComp = Compiler.Compile(EarthShaders.BackdropBlurHlsl, "PS_Composite", "EarthBlur.hlsl", "ps_5_0");
        Assert.True(vs.Length > 0);
        Assert.True(psBlur.Length > 0);
        Assert.True(psComp.Length > 0);
    }

    [Fact]
    public void EvaluateGlobalFogTintColor_MatchesWhiteBlackAndRainbowRamp()
    {
        var white = EarthD3D11Renderer.EvaluateGlobalFogTintColor(0.0f);
        Assert.InRange(white.X, 0.99f, 1.01f);
        Assert.InRange(white.Y, 0.99f, 1.01f);
        Assert.InRange(white.Z, 0.99f, 1.01f);

        var black = EarthD3D11Renderer.EvaluateGlobalFogTintColor(0.125f);
        Assert.InRange(black.X, 0f, 0.01f);
        Assert.InRange(black.Y, 0f, 0.01f);
        Assert.InRange(black.Z, 0f, 0.01f);

        var blueshox = EarthD3D11Renderer.EvaluateGlobalFogTintColor(0.625f);
        Assert.True(blueshox.X > blueshox.Y && blueshox.Y > blueshox.Z,
            $"Expected warm yellow/amber fog tint at 0.625, got ({blueshox.X:F3},{blueshox.Y:F3},{blueshox.Z:F3}).");

        var teal = EarthD3D11Renderer.EvaluateGlobalFogTintColor(1.0f);
        Assert.True(teal.Y > teal.X && teal.Z > teal.X,
            $"Expected teal fog tint at 1.0, got ({teal.X:F3},{teal.Y:F3},{teal.Z:F3}).");

        foreach (float t in new[] { 0.25f, 0.45f, 0.65f, 0.85f, 1.0f })
        {
            var c = EarthD3D11Renderer.EvaluateGlobalFogTintColor(t);
            Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z));
            Assert.True(Math.Max(c.X, Math.Max(c.Y, c.Z)) > 0.1f);
        }
    }

    [Fact]
    public void ComputeBackdropFogParams_AppliesGlobalFogFactor()
    {
        var off = EarthD3D11Renderer.ComputeBackdropFogParams(0f, 0f, 0.008f, hasCustomFog: false, globalFogFactor: 0f);
        Assert.Equal(0f, off.FogStrength, 4);

        var mild = EarthD3D11Renderer.ComputeBackdropFogParams(0f, 0f, 0.008f, hasCustomFog: false, globalFogFactor: 0.48f);
        var strong = EarthD3D11Renderer.ComputeBackdropFogParams(0f, 0f, 0.008f, hasCustomFog: false, globalFogFactor: 0.85f);
        Assert.Equal(0.48f, mild.FogStrength, 3);
        Assert.Equal(0.85f, strong.FogStrength, 3);
        Assert.True(strong.FogFar < mild.FogFar);
    }

    [Fact]
    public void PlanetLevelParser_ParsesGlobalSettingsFromRealPlanets()
    {
        string? root = Environment.GetEnvironmentVariable("LBP_REAL_PLANET_DIR");
        if (string.IsNullOrWhiteSpace(root) || !System.IO.Directory.Exists(root)) return;
        var cases = new (string File, float Fog, float Tint, float Dark)[]
        {
            ("EMO_KITTY-_-_planet_8f2cbe9e.bin", 0.480f, 0.125f, 0.600f),
            ("yekaterina1_planet_12ed3f4a.bin", 0.664f, 0.125f, 0.078f),
            ("ForcesWerwolf_planet_d90acc9f.bin", 0.640f, 0.125f, 0.060f),
            ("Psi-Agent_planet_19429554.bin", 0.000f, 0.000f, 0.000f),
            ("SweetieBelle85_planet_27c72f3b.bin", 0.000f, 0.625f, 0.000f),
        };

        foreach (var (file, expFog, expTint, expDark) in cases)
        {
            var path = System.IO.Path.Combine(root, file);
            if (!System.IO.File.Exists(path)) continue;

            var parsed = PlanetLevelParser.Parse(System.IO.File.ReadAllBytes(path));
            Assert.NotNull(parsed);
            Assert.NotNull(parsed!.GlobalSettings);
            Assert.InRange(parsed.GlobalSettings!.FogFactor, expFog - 0.01f, expFog + 0.01f);
            Assert.InRange(parsed.GlobalSettings!.FogTintFactor, expTint - 0.01f, expTint + 0.01f);
            Assert.InRange(parsed.GlobalSettings!.DarknessFactor, expDark - 0.01f, expDark + 0.01f);
        }
    }

    [Fact]
    public void ShouldUseTranslucentDiffuseAlpha_KeepsOpaqueGlobeLayersSolidWhilePreservingGlassDecors()
    {
        // Mirrors da_vinci_stainglass_glassy.gmat (103441) and cosmos_capsule_glassy.gmat (106030).
        var glass80 = new LbpMaterialData
        {
            AlphaLayer = 0x80,
            AlphaMode = 4,
            HasOpacityPort = false
        };

        // earth2 globe layer (I6v6I ocean): must stay opaque so back-side badges/backdrop do not bleed through.
        Assert.False(EarthD3D11Renderer.ShouldUseTranslucentDiffuseAlpha(
            glass80, hasOpacityTex: false, isOpaqueGlobeLayer: true, diffuseHasMeaningfulAlpha: true));

        // Non-globe decoration (steve_big_guns cockpit blister): remains translucent from DXT5 diffuse.a.
        Assert.True(EarthD3D11Renderer.ShouldUseTranslucentDiffuseAlpha(
            glass80, hasOpacityTex: false, isOpaqueGlobeLayer: false, diffuseHasMeaningfulAlpha: true));
    }

    [Fact]
    public void LbpPlanReader_TryParseBackdrop_RecoversMissingRoomMeshWithoutMarker()
    {
        // Minimal ver=0x397 uncompressed RPlan mirroring env_pod_bg_avalonia.plan (#102728)
        // where cosmos_room_avalonia.mol (#102722) lacks a 0xAA marker before createdBy/changedBy.
        var tb = new List<byte>();
        static void WriteBE32(List<byte> b, int v)
        {
            b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v);
        }
        static void WriteBEF(List<byte> b, float v) => WriteBE32(b, BitConverter.SingleToInt32Bits(v));

        // No 0xAA marker; starts directly at createdBy=-1, changedBy=-1
        tb.AddRange([0xFF, 0xFF, 0xFF, 0xFF]);
        WriteBE32(tb, 102728); // planGUID (version 0x397 >= 0x254)
        tb.Add(0x00);          // flags (version 0x397 >= 0x341)
        WriteBE32(tb, 0x5E);   // partsRev
        WriteBE32(tb, 0);      // partFlags high u32
        WriteBE32(tb, 0x18);   // partFlags low u32: PRenderMesh (bit 3) | PPos (bit 4)

        // PRenderMesh
        WriteBE32(tb, 9);      // rmRef
        WriteBE32(tb, 0);      // meshRef resource flags (version > 0x22e)
        tb.Add(0x02);          // ResTypeMesh (GUID descriptor)
        WriteBE32(tb, 102722); // meshGuid
        WriteBE32(tb, 0);      // boneCount
        WriteBE32(tb, 0);      // animRef resource flags (version > 0x22e)
        tb.Add(0x00);          // animRef (none)
        WriteBEF(tb, 0f);      // animPos
        WriteBEF(tb, 1f);      // animSpeed
        tb.Add(0x01);          // animLoop
        WriteBEF(tb, 0f);      // loopStart
        WriteBEF(tb, 1f);      // loopEnd
        WriteBE32(tb, -1);     // editorColor
        tb.Add(0x01);          // castShadows
        tb.Add(0x00);          // RTTEnable
        tb.Add(0x03);          // visFlags (PLAY_MODE | EDIT_MODE)
        WriteBEF(tb, 1f);      // poppetRenderScale

        // PPos
        WriteBE32(tb, 10);     // posRef
        WriteBE32(tb, 0);      // thingOfWhichIAmABone
        WriteBE32(tb, 0);      // animHash
        float[] mat = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -91.6f, -11085f, -3589.8f, 1];
        foreach (var f in mat) WriteBEF(tb, f);

        var data = new List<byte>();
        WriteBE32(data, 0x397);
        WriteBE32(data, tb.Count);
        data.AddRange(tb);

        var container = new LbpResourceContainer
        {
            ResourceMagic = "PLN",
            RevisionHead = 0x397,
            CompressionFlags = 0,
            Data = [.. data],
            Dependencies = [new LbpResourceRef(102722, string.Empty, LbpResourceContainer.ResTypeMesh)]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.NotNull(info.DynamicMeshInstances);
        var inst = Assert.Single(info.DynamicMeshInstances!);
        Assert.Equal(102722u, inst.MeshRef.Guid);
        Assert.InRange(inst.WorldTransform.OffsetX, -92.0, -91.0);
        Assert.InRange(inst.WorldTransform.OffsetY, -11086.0, -11084.0);
        Assert.InRange(inst.WorldTransform.OffsetZ, -3590.5, -3589.0);
    }

    [Fact]
    public void EarthShaders_FogMatchesBrdfCg_AndGlassOmitsFakeSheen()
    {
        Assert.Contains("float3 fogDisplay = max(gFogColor.rgb, 0.0) * max(fogCc, 0.0);", EarthShaders.MainHlsl);
        Assert.Contains("float effSheen = gMatFlags2.w;", EarthShaders.MainHlsl);

        // Oningyou-hime (globalFog=0.80) produces thick fog across backdrop walls at dist ~28..45.
        var heavy = EarthD3D11Renderer.ComputeBackdropFogParams(25211f, 102320f, 0.002f, hasCustomFog: true, globalFogFactor: 0.80f);
        Assert.True(heavy.FogNear < 6f);
        Assert.True(heavy.FogFar < 45f);
    }

    [Fact]
    public void DecalBakeHlsl_AllEntryPointsCompileCleanly()
    {
        byte[] vs = Compiler.Compile(EarthShaders.DecalBakeHlsl, "VS_Decal", "EarthDecal.hlsl", "vs_5_0").ToArray();
        byte[] ps = Compiler.Compile(EarthShaders.DecalBakeHlsl, "PS_Decal", "EarthDecal.hlsl", "ps_5_0").ToArray();
        byte[] resolve = Compiler.Compile(EarthShaders.DecalBakeHlsl, "PS_DecalResolve", "EarthDecal.hlsl", "ps_5_0").ToArray();
        Assert.NotEmpty(vs);
        Assert.NotEmpty(ps);
        Assert.NotEmpty(resolve);
    }

    [Fact]
    public void LbpMeshData_BuildRawGeometry_MatchesBuildWpfMeshWithTangents()
    {
        var mesh = new LbpMeshData
        {
            NumVerts = 3,
            NumIndices = 3,
            AttributeCount = 2,
            PrimitiveType = LbpMeshData.PrimitiveTriangles,
            Positions = [new Point3D(0, 0, 0), new Point3D(1, 0, 0), new Point3D(0, 1, 0)],
            Normals = [new Vector3D(0, 0, 1), new Vector3D(0, 0, 1), new Vector3D(0, 0, 1)],
            Tangents = [new Vector3D(1, 0, 0), new Vector3D(1, 0, 0), new Vector3D(1, 0, 0)],
            Uv0 = [new System.Windows.Point(0, 0), new System.Windows.Point(1, 0), new System.Windows.Point(0, 1)],
            Uv1 = [new System.Windows.Point(0.25, 0.25), new System.Windows.Point(0.75, 0.25), new System.Windows.Point(0.25, 0.75)],
            UvDecal = [new System.Windows.Point(0.1, 0.2), new System.Windows.Point(0.9, 0.2), new System.Windows.Point(0.1, 0.8)],
            RawIndices = [2, 0, 1],
            Primitives = [new LbpMeshPrimitive(null, 0, 2, 0, 3, 0)]
        };

        var raw = mesh.BuildRawGeometry(mesh.Primitives[0]);
        var wpf = mesh.BuildWpfMeshWithTangents(mesh.Primitives[0], out _, out var srcIdx, out var decalUvs, out _);
        Assert.NotNull(raw);
        Assert.NotNull(wpf);

        Assert.True(raw!.HasValidPackedTangents);
        Assert.Equal(wpf!.TriangleIndices.Count, raw.Indices.Length);
        Assert.Equal(wpf.Positions.Count, raw.Vertices.Length);
        Assert.Equal(srcIdx, raw.SourceVertexIndices);

        for (int i = 0; i < raw.Indices.Length; i++)
            Assert.Equal(wpf.TriangleIndices[i], raw.Indices[i]);

        for (int i = 0; i < raw.Vertices.Length; i++)
        {
            Assert.Equal((float)wpf.Positions[i].X, raw.Vertices[i].Position.X);
            Assert.Equal((float)wpf.Positions[i].Y, raw.Vertices[i].Position.Y);
            Assert.Equal((float)wpf.Positions[i].Z, raw.Vertices[i].Position.Z);
            Assert.Equal((float)decalUvs![i].X, raw.Vertices[i].UvDecal.X);
            Assert.Equal((float)decalUvs[i].Y, raw.Vertices[i].UvDecal.Y);
        }

        // Lazy WPF mesh generation from raw geometry matches too.
        var roundTripped = raw.ToWpfMesh();
        Assert.Equal(wpf.Positions.Count, roundTripped.Positions.Count);
        Assert.Equal(wpf.TriangleIndices.Count, roundTripped.TriangleIndices.Count);
    }

    [Fact]
    public void LbpAnimationData_ZeroAllocEvaluateSkinMatrices_MatchesDefaultOverload()
    {
        var bones = new[]
        {
            new LbpMeshBone("root", -1, Matrix3D.Identity, Matrix3D.Identity, 111),
            new LbpMeshBone("child", 0, new Matrix3D(1,0,0,0, 0,1,0,0, 0,0,1,0, 0,2,0,1), new Matrix3D(1,0,0,0, 0,1,0,0, 0,0,1,0, 0,-2,0,1), 222)
        };
        var anim = new LbpAnimationData
        {
            Bones = [new LbpAnimBone(111, -1, 1, -1), new LbpAnimBone(222, 0, -1, -1)],
            NumFrames = 2,
            Fps = 24,
            RotBonesAnimated = [1],
            PosBonesAnimated = [1],
            ScaledBonesAnimated = [],
            PackedRotation =
            [
                new System.Numerics.Vector4(0, 0, 0, 1),
                new System.Numerics.Vector4(0, 0, 0, 1),
                new System.Numerics.Vector4(0, 0, 0.70710677f, 0.70710677f)
            ],
            PackedPosition =
            [
                System.Numerics.Vector4.Zero,
                new System.Numerics.Vector4(0, 2, 0, 1),
                new System.Numerics.Vector4(1, 3, 0, 1)
            ],
            PackedScale =
            [
                System.Numerics.Vector4.One,
                System.Numerics.Vector4.One
            ]
        };

        var expected = new System.Numerics.Matrix4x4[2];
        var actual = new System.Numerics.Matrix4x4[2];
        var preSkin = new[] { System.Numerics.Matrix4x4.Identity, System.Numerics.Matrix4x4.CreateTranslation(0, 2, 0) };
        var preInv = new[] { System.Numerics.Matrix4x4.Identity, System.Numerics.Matrix4x4.CreateTranslation(0, -2, 0) };
        var scratchG = new System.Numerics.Matrix4x4[2];
        var scratchC = new bool[2];

        Assert.True(anim.EvaluateSkinMatrices(bones, expected, 0.02));
        Assert.True(anim.EvaluateSkinMatrices(bones, actual, 0.02, preSkin, preInv, scratchG, scratchC));
        Assert.Equal(expected[0], actual[0]);
        Assert.Equal(expected[1], actual[1]);

        // Second call reusing the exact same scratch buffers produces identical results.
        Assert.True(anim.EvaluateSkinMatrices(bones, actual, 0.02, preSkin, preInv, scratchG, scratchC));
        Assert.Equal(expected[0], actual[0]);
        Assert.Equal(expected[1], actual[1]);
    }

    [Fact]
    public void EarthSoftbodySolver_RespectsNoWindAndReactsToEarthMotionInertia()
    {
        var noWindRef = new LbpResourceRef(0x00019bc2u, "", 14);
        var defaultRef = new LbpResourceRef(0x00000d84u, "", 14);
        Assert.Equal(0f, EarthSoftbodySolver.ResolveAmbientBreezeScale(noWindRef));
        Assert.Equal(0f, EarthSoftbodySolver.ResolveAmbientBreezeScale(new LbpResourceRef(0x00020dc5u, "", 14)));
        Assert.Equal(1f, EarthSoftbodySolver.ResolveAmbientBreezeScale(defaultRef));
        Assert.Equal(1f, EarthSoftbodySolver.ResolveAmbientBreezeScale(null));

        // Vertical hanging chain aligned straight down world -Y so gravity bias is zero.
        var rest = new[]
        {
            new System.Windows.Media.Media3D.Point3D(0, 0, 0),
            new System.Windows.Media.Media3D.Point3D(0, -100, 0)
        };
        var springs = new[] { new LbpSoftbodySpring(0, 1, 100f) };
        var mass = new[] { 0f, 1f };

        var noWindSolver = new EarthSoftbodySolver(new LbpSoftbodyData(rest, springs, mass, noWindRef));
        var scaledWorld = System.Numerics.Matrix4x4.CreateScale(0.001f);

        Assert.False(noWindSolver.Step(0.0, scaledWorld));
        for (int i = 1; i <= 10; i++)
            Assert.True(noWindSolver.Step(i * 0.016, scaledWorld));

        // Without motion or wind, the free tip stays stationary.
        Assert.InRange(noWindSolver.Positions[1].X, -1e-4f, 1e-4f);
        Assert.InRange(noWindSolver.Positions[1].Z, -1e-4f, 1e-4f);

        // With Earth-motion inertia kick, the free tip deflects smoothly without exploding.
        var kick = new System.Numerics.Vector3(2.0f, 0f, 0f);
        for (int i = 11; i <= 30; i++)
            Assert.True(noWindSolver.Step(i * 0.016, scaledWorld, kick));

        float deflectedX = MathF.Abs(noWindSolver.Positions[1].X);
        Assert.True(deflectedX > 1.0f && deflectedX < 60.0f, $"Unexpected tip deflection X={deflectedX}");
    }

    [Fact]
    public void LbpSoftPhysSettings_TryParse_ParsesRealSsptSamples()
    {
        byte[] curtain = System.Text.Encoding.UTF8.GetBytes(
            "SSPt\nDamping\t0,0,0\nCollideDamping\t0,0,0\nForce\t0,0,3\nWind\t0,1,5\nWindStrength\t25\nWindScale\t0,0,1\nWindFrequency\t1\nBoundingBoxMultiplier\t1\nSpringIterations\t10\n");
        var c = LbpSoftPhysSettings.TryParse(curtain);
        Assert.NotNull(c);
        Assert.Equal(25f, c!.WindStrength);
        Assert.Equal(new System.Numerics.Vector3(0, 1, 5), c.Wind);
        Assert.Equal(new System.Numerics.Vector3(0, 0, 3), c.Force);
        Assert.True(c.HasWind);
        Assert.True(EarthSoftbodySolver.ResolveAmbientBreezeScale(null, c) > 0.5f);

        byte[] dice = System.Text.Encoding.UTF8.GetBytes(
            "SSPt\nDamping\t0,0,0\nCollideDamping\t0.239316,0,0\nForce\t0,-15.441,0\nWind\t0,0.136752,0\nWindStrength\t0\nWindScale\t1,1,1\nWindFrequency\t1\nSpringIterations\t10\n");
        var d = LbpSoftPhysSettings.TryParse(dice);
        Assert.NotNull(d);
        Assert.Equal(0f, d!.WindStrength);
        Assert.Equal(-15.441f, d.Force.Y, 3);
        Assert.True(EarthSoftbodySolver.ResolveAmbientBreezeScale(null, d) > 0f);

        byte[] still = System.Text.Encoding.UTF8.GetBytes("SSPt\nDamping\t2,2,2\nWind\t0,0,0\nWindStrength\t0\n");
        var s = LbpSoftPhysSettings.TryParse(still);
        Assert.NotNull(s);
        Assert.Equal(0f, EarthSoftbodySolver.ResolveAmbientBreezeScale(null, s));
    }

    [Fact]
    public void EarthSoftbodySolver_SpringOnlyMesh_StaysStillWhenIdleAndBendsPerVertexOnMotion()
    {
        var rest = new[]
        {
            new System.Windows.Media.Media3D.Point3D(0, 0, 0),
            new System.Windows.Media.Media3D.Point3D(0, -50, 0),
            new System.Windows.Media.Media3D.Point3D(0, -100, 0)
        };
        var springs = new[]
        {
            new LbpSoftbodySpring(0, 1, 50f),
            new LbpSoftbodySpring(1, 2, 50f)
        };
        // posStream-derived mass: root pinned (0), mid half-flex (0.5), tip free (1.0)
        var mass = new[] { 0f, 0.5f, 1f };

        Assert.Equal(0f, EarthSoftbodySolver.ResolveAmbientBreezeScale(null, null, hasClusters: false));
        var solver = new EarthSoftbodySolver(new LbpSoftbodyData(rest, springs, mass, HasClusters: false));
        var world = System.Numerics.Matrix4x4.CreateScale(0.001f);

        Assert.False(solver.Step(0.0, world));
        for (int i = 1; i <= 15; i++)
            Assert.True(solver.Step(i * 0.016, world));

        Assert.InRange(solver.Positions[1].X, -1e-4f, 1e-4f);
        Assert.InRange(solver.Positions[2].X, -1e-4f, 1e-4f);

        var kick = new System.Numerics.Vector3(2.0f, 0f, 0f);
        for (int i = 16; i <= 35; i++)
            Assert.True(solver.Step(i * 0.016, world, kick));

        Assert.Equal(0f, solver.BendWeights[0]);
        Assert.Equal(0.5f, solver.BendWeights[1]);
        Assert.Equal(1.0f, solver.BendWeights[2]);
        Assert.True(MathF.Abs(solver.Positions[2].X) > MathF.Abs(solver.Positions[1].X));
    }
}
