namespace LbpArchiveToolkit.Rendering
{
    /// <summary>
    /// HLSL shaders for the Direct3D 11 Earth Viewer renderer matching cwlib's brdf.cg:
    /// - LBP lighting model: (ambient + sun + vertical rim)^2 * diffuse + Phong specular + sqrt() curve
    /// - Tangent-space bump mapping with LBP BumpLevel weighting and packed RMesh tangents
    /// - Real screen-space glass refraction (cbuf copy pass) and ReflectionBlur mip-biased reflections
    /// - RStaticMesh baked lightmap sampling on Uv1
    /// - Single-pass sticker atlas compositing via the decal UV channel (zero Z-fighting)
    /// - Full 2x3 affine GPU UV-scroll/rotate and emissive pulse animation
    /// - Distance fog and 3D Fresnel atmospheric scattering glow shell
    /// </summary>
    internal static class EarthShaders
    {
        public const string MainHlsl = """
            cbuffer FrameCB : register(b0)
            {
                float4x4 gViewProj;
                float4 gCameraPos;      // xyz = camera world pos
                float4 gSunDir;         // xyz = normalized direction TOWARD the sun
                float4 gSunColor;       // rgb = sun color, a = sun intensity
                float4 gAmbientColor;   // rgb = ambient color, a = exposure
                float4 gRimColor;       // rgb = primary rim color (bottom/shadow hemisphere), a = fog near
                float4 gRimColor2;      // rgb = secondary rim color (top/sky hemisphere), a = fog far
                float4 gFogColor;       // rgb = fog color, a = fog strength (0..1)
                float4 gCamRight;       // xyz = camera right basis, w = viewport width
                float4 gCamUp;          // xyz = camera up basis, w = viewport height
                float4x4 gShadowViewProj;
                float4 gShadowParams;   // x = hasShadowMap, y = invShadowSize, z = depthBias, w = shadowStrength
                float4 gFogCcParams;    // x = zEffectAmount, y = zEffectBright, z = zEffectContrast, w = unused
                float4 gAoShadowParams; // x = bakedAOScale, y = bakedAOBias, z = unused, w = unused
                float4 gBackdropFog;    // x = backdropFogNear, y = backdropFogFar, z = backdropFogStrength, w = spriteLightCount
            };

            cbuffer SpriteLightCB : register(b2)
            {
                float4 gSpriteLightPos[8]; // xyz = world pos, w = range
                float4 gSpriteLightCol[8]; // rgb = color * intensity, w = unused
                float4 gSpriteLightDir[8]; // xyz = spot direction, w = cosOuterCutoff (0 = point light)
            };

            cbuffer ObjectCB : register(b1)
            {
                float4x4 gWorld;
                float4x4 gNormalMatrix;
                float4 gBaseColor;      // rgba
                float4 gEmissiveColor;  // rgb = emissive/pulse color, a = emissive strength
                float4 gUvTransform;    // xy = scale, zw = offset
                float4 gMatParams;      // x = bumpLevel, y = specPower, z = specIntensity, w = alphaTestLevel
                float4 gMatFlags;       // x = hasDiffuse, y = hasNormal, z = hasSpecular, w = hasSticker
                float4 gMatFlags2;      // x = hasOpacity, y = hasEmissive, z = isUnlit, w = reflectiveSheen
                float4 gFresnelParams;  // x = falloffPower, y = multiplier, z = offset, w = hasAlphaClip
                float4 gExtraParams;    // x = seamlessBlend (0..1), y = surfaceSoftness (0..1), z = isGlass (0..1), w = additiveMode (0=normal, 1=add, 2=addNoAlpha, 3=smoky)
                float4 gOpacityUvTransform; // xy = scale, zw = offset (independent from diffuse UV for animated opacity masks)
                float4 gExtraParams2;   // x = hasReflect (0..1), y = useDiffuseAlpha (0..1), z = alphaMode (0..4), w = diffuseUvChannel (0 or 1)
                float4 gSpecularColor;  // rgb = constant specular tint (linear), a = reflectMixWeight (0..1)
                float4 gExtraParams3;   // x = opacityChannel (0=r, 1=g, 2=b, 3=a), y = hasConstSpecular (0..1), z = hasDiffuse2 (0..1), w = diffuse2UvChannel (0 or 1)
                float4 gDiffuse2UvTransform; // xy = scale, zw = offset
                float4 gEmissiveTexTint;     // rgb = linear tint for gEmissiveTex (default 1,1,1), a = multiply by gDiffuse2Tex (0..1)
                float4 gNormalUvTransform;   // xy = scale, zw = offset (independent from diffuse UV for flowing normal maps)
                float4 gSt7Params;           // rgb = linear ST7 color (color += ambient * ST7), w = ST7 Fresnel power (0 = off)
                float4 gUvShear;             // xy = diffuse (m01, m10), zw = diffuse2 (m01, m10) for 2x3 affine rotation/shear
                float4 gOpNormShear;         // xy = opacity (m01, m10), zw = normal (m01, m10) for 2x3 affine rotation/shear
                float4 gRefractLightmap;     // x = refractiveIndex, y = reflectionBlurBias, z = hasLightmap, w = hasRefractBuffer
                float4 gExtraBrdf;           // x = hasToonRamp, y = hasAniso, z = receiveShadows, w = receiveSun
                float4 gEmissiveUvTransform; // xy = scale, zw = offset (independent from diffuse UV for animated LED/emissive masks)
                float4 gEmissiveParams;      // xy = shear (m01, m10), z = emissiveUvChannel (0 or 1), w = hasEmissiveMask (0..1)
                float4 gEmissiveMaskUvTransform; // xy = scale, zw = offset (secondary SELF_ILLUM mask, e.g. cp_greenredstrip01 gradient_mask)
                float4 gEmissiveMaskParams;      // xy = shear (m01, m10), z = emissiveMaskUvChannel (0 or 1), w = isBackdrop (0..1)
                float4 gNormal2UvTransform;      // xy = scale, zw = offset (secondary normal map, e.g. cp_proc_hazard_stripe_normal)
                float4 gNormal2Params;           // xy = shear (m01, m10), z = normal2UvChannel (0 or 1), w = hasNormal2 (0..1)
                float4 gBrdfFlags;               // x = matReceiveShadows (0x100), y = matReceiveSpriteLights (0x400), z = unused, w = unused
                float4 gReflectTint;             // rgb = linear tint for gReflectTex (default 1,1,1), w = unused
                float4 gEmissiveFresnel;         // rgb = additive Fresnel glow color, w = exponent (0 = off)
            };

            Texture2D gDiffuseTex  : register(t0);
            Texture2D gNormalTex   : register(t1);
            Texture2D gSpecularTex : register(t2);
            Texture2D gStickerTex  : register(t3);
            Texture2D gOpacityTex  : register(t4);
            Texture2D gEmissiveTex : register(t5);
            Texture2D gReflectTex  : register(t6);
            Texture2D gDiffuse2Tex : register(t7);
            Texture2D gRefractTex  : register(t8);
            Texture2D gLightmapTex : register(t9);
            Texture2D gToonRampTex : register(t10);
            Texture2D gAnisoTex    : register(t11);
            Texture2D gShadowTex   : register(t12);
            Texture2D gEmissiveMaskTex : register(t13);
            Texture2D gNormal2Tex      : register(t14);

            SamplerState gSamplerWrap    : register(s0);
            SamplerState gSamplerClamp   : register(s1);
            SamplerState gSamplerSticker : register(s2);
            SamplerState gSamplerOpacity : register(s3);
            SamplerComparisonState gSamplerShadow : register(s4);
            SamplerState gSamplerEmissive : register(s5);
            SamplerState gSamplerEmissiveMask : register(s6);
            SamplerState gSamplerNormal2 : register(s7);

            struct VSInput
            {
                float3 Position : POSITION;
                float3 Normal   : NORMAL;
                float4 Tangent  : TANGENT;
                float2 Uv0      : TEXCOORD0;
                float2 UvDecal  : TEXCOORD1;
                float2 Uv1      : TEXCOORD2;
            };

            struct PSInput
            {
                float4 Position   : SV_POSITION;
                float3 WorldPos   : TEXCOORD0;
                float3 WorldNrm   : TEXCOORD1;
                float4 WorldTan   : TEXCOORD2;
                float2 Uv0        : TEXCOORD3;
                float2 UvDecal    : TEXCOORD4;
                float4 UvOpDiff2  : TEXCOORD5; // xy = UvOp, zw = UvDiff2
                float4 UvNormLm   : TEXCOORD6; // xy = UvNormal, zw = Uv1 (lightmap)
                float2 UvEmissive : TEXCOORD7;
                float2 RawUv0     : TEXCOORD8;
                float2 RawUvN2    : TEXCOORD9;
            };

            PSInput VS_Main(VSInput input)
            {
                PSInput o;
                float4 wp = mul(float4(input.Position, 1.0), gWorld);
                o.Position = mul(wp, gViewProj);
                o.WorldPos = wp.xyz;

                float3 n = mul(float4(input.Normal, 0.0), gNormalMatrix).xyz;
                o.WorldNrm = normalize(length(n) > 1e-6 ? n : float3(0.0, 1.0, 0.0));

                float3 t = mul(float4(input.Tangent.xyz, 0.0), gNormalMatrix).xyz;
                o.WorldTan = float4(length(t) > 1e-6 ? normalize(t) : float3(1.0, 0.0, 0.0), input.Tangent.w);

                float2 baseUv = gExtraParams2.w > 0.5 ? input.Uv1 : input.Uv0;
                float2 baseUv2 = gExtraParams3.w > 0.5 ? input.Uv1 : input.Uv0;
                o.Uv0 = float2(
                    baseUv.x * gUvTransform.x + baseUv.y * gUvShear.x + gUvTransform.z,
                    baseUv.x * gUvShear.y + baseUv.y * gUvTransform.y + gUvTransform.w);
                o.UvDecal = input.UvDecal;
                o.UvOpDiff2 = float4(
                    baseUv.x * gOpacityUvTransform.x + baseUv.y * gOpNormShear.x + gOpacityUvTransform.z,
                    baseUv.x * gOpNormShear.y + baseUv.y * gOpacityUvTransform.y + gOpacityUvTransform.w,
                    baseUv2.x * gDiffuse2UvTransform.x + baseUv2.y * gUvShear.z + gDiffuse2UvTransform.z,
                    baseUv2.x * gUvShear.w + baseUv2.y * gDiffuse2UvTransform.y + gDiffuse2UvTransform.w);
                o.UvNormLm = float4(
                    baseUv.x * gNormalUvTransform.x + baseUv.y * gOpNormShear.z + gNormalUvTransform.z,
                    baseUv.x * gOpNormShear.w + baseUv.y * gNormalUvTransform.y + gNormalUvTransform.w,
                    input.Uv1.x,
                    input.Uv1.y);
                float2 baseUvEm = gEmissiveParams.z > 0.5 ? input.Uv1 : input.Uv0;
                o.UvEmissive = float2(
                    baseUvEm.x * gEmissiveUvTransform.x + baseUvEm.y * gEmissiveParams.x + gEmissiveUvTransform.z,
                    baseUvEm.x * gEmissiveParams.y + baseUvEm.y * gEmissiveUvTransform.y + gEmissiveUvTransform.w);
                o.RawUv0 = gEmissiveMaskParams.z > 0.5 ? input.Uv1 : input.Uv0;
                o.RawUvN2 = gNormal2Params.z > 0.5 ? input.Uv1 : input.Uv0;
                return o;
            }

            float3 SrgbToLinear(float3 c)
            {
                return pow(max(c, 0.0), 2.2);
            }

            float3 LinearToSrgb(float3 c)
            {
                return pow(max(c, 0.0), 1.0 / 2.2);
            }

            float3 AcesToneMap(float3 x)
            {
                const float a = 2.51;
                const float b = 0.03;
                const float c = 2.43;
                const float d = 0.59;
                const float e = 0.14;
                return saturate((x * (a * x + b)) / (x * (c * x + d) + e));
            }

            float SampleDirectionalShadow(float3 worldPos, float NdotL)
            {
                if (gShadowParams.x < 0.5)
                    return 1.0;

                float4 ls = mul(float4(worldPos, 1.0), gShadowViewProj);
                if (abs(ls.w) < 1e-5)
                    return 1.0;

                float3 ndc = ls.xyz / ls.w;
                float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
                if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0 || ndc.z < 0.0 || ndc.z > 1.0)
                    return 1.0;

                float bias = max(gShadowParams.z, gShadowParams.z * 3.5 * (1.0 - saturate(NdotL)));
                float refDepth = ndc.z - bias;
                float texel = gShadowParams.y;

                float sum = 0.0;
                [unroll]
                for (int y = -1; y <= 1; y++)
                {
                    [unroll]
                    for (int x = -1; x <= 1; x++)
                    {
                        sum += gShadowTex.SampleCmpLevelZero(gSamplerShadow, uv + float2(x, y) * texel, refDepth);
                    }
                }
                float lit = sum / 9.0;

                float2 edge = min(uv, 1.0 - uv);
                float fade = smoothstep(0.0, 0.08, min(edge.x, edge.y));
                return lerp(1.0, lerp(1.0 - gShadowParams.w, 1.0, lit), fade);
            }

            // Dual-offset seamless sampling for non-tileable planet/moon WRAP textures.
            // Smoothly fades tile borders to the interior (+0.5 offset) using explicit gradients
            // so hard square seams disappear completely without hurting mip selection or scrolling.
            float4 SampleTex(Texture2D tex, SamplerState samp, float2 uv, float seamlessBlend)
            {
                if (seamlessBlend < 0.5)
                    return tex.Sample(samp, uv);

                float2 dx = ddx(uv);
                float2 dy = ddy(uv);
                float2 f = frac(uv);
                float2 edge = min(f, 1.0 - f);
                float bu = 1.0 - smoothstep(0.0, 0.28, edge.x);
                float bv = 1.0 - smoothstep(0.0, 0.28, edge.y);

                float4 c00 = tex.SampleGrad(samp, uv, dx, dy);
                if (bu <= 0.0 && bv <= 0.0)
                    return c00;

                float4 cx0 = bu > 0.0
                    ? lerp(c00, tex.SampleGrad(samp, uv + float2(0.5, 0.0), dx, dy), bu)
                    : c00;
                if (bv <= 0.0)
                    return cx0;

                float4 c01 = tex.SampleGrad(samp, uv + float2(0.0, 0.5), dx, dy);
                float4 cx1 = bu > 0.0
                    ? lerp(c01, tex.SampleGrad(samp, uv + float2(0.5, 0.5), dx, dy), bu)
                    : c01;
                return lerp(cx0, cx1, bv);
            }

            float4 PS_Main(PSInput input, bool isFrontFace : SV_IsFrontFace) : SV_TARGET
            {
                float seamless = gExtraParams.x;
                float softness = saturate(gExtraParams.y);
                float isGlass = gExtraParams.z;
                float additiveMode = gExtraParams.w;

                // Sample diffuse albedo (plus optional second multiply texture, e.g. dual-UV or b1*b2)
                float4 texCol = gMatFlags.x > 0.5
                    ? SampleTex(gDiffuseTex, gSamplerWrap, input.Uv0, seamless)
                    : float4(1.0, 1.0, 1.0, 1.0);
                float4 texCol2 = float4(1.0, 1.0, 1.0, 1.0);
                if (gExtraParams3.z > 0.5)
                {
                    texCol2 = SampleTex(gDiffuse2Tex, gSamplerWrap, input.UvOpDiff2.zw, seamless);
                    texCol *= texCol2;
                }

                // Optional separate opacity mask (uses its own UV transform and sampler wrap mode)
                float alphaMode = gExtraParams2.z;
                float opacityMask = 1.0;
                if (gMatFlags2.x > 0.5)
                {
                    float4 opSample = SampleTex(gOpacityTex, gSamplerOpacity, input.UvOpDiff2.xy, seamless);
                    int opCh = (int)round(gExtraParams3.x);
                    if (opCh == 0) opacityMask = opSample.r;
                    else if (opCh == 1) opacityMask = opSample.g;
                    else if (opCh == 2) opacityMask = opSample.b;
                    else opacityMask = opSample.a;
                }

                // Match LBP2: ignore diffuse.a unless explicitly enabled (alpha clip / alpha blend / additive / unlit / fallback).
                float useDiffuseAlpha = gExtraParams2.y;
                float rawDiffA = (gMatFlags2.x < 0.5 && gFresnelParams.w > 0.5 && abs(alphaMode - 4.0) < 0.5)
                    ? texCol.r
                    : texCol.a;
                float diffA = (useDiffuseAlpha > 0.5 || gMatFlags2.z > 0.5) ? rawDiffA : 1.0;
                float alpha = additiveMode > 1.5 ? 1.0 : (gBaseColor.a * diffA * opacityMask);

                // Additive light rays, flares, and glowing particles (LBP AlphaMode 2/3)
                if (additiveMode > 0.5)
                {
                    float3 addCol = SrgbToLinear(texCol.rgb * gBaseColor.rgb);
                    float3 em = gEmissiveColor.rgb * gEmissiveColor.a;
                    if (gMatFlags2.y > 0.5)
                    {
                        float3 emTex = SrgbToLinear(SampleTex(gEmissiveTex, gSamplerEmissive, input.UvEmissive, seamless).rgb);
                        if (gEmissiveParams.w > 0.5)
                        {
                            float2 emMaskUv = float2(
                                input.RawUv0.x * gEmissiveMaskUvTransform.x + input.RawUv0.y * gEmissiveMaskParams.x + gEmissiveMaskUvTransform.z,
                                input.RawUv0.x * gEmissiveMaskParams.y + input.RawUv0.y * gEmissiveMaskUvTransform.y + gEmissiveMaskUvTransform.w);
                            emTex *= SrgbToLinear(SampleTex(gEmissiveMaskTex, gSamplerEmissiveMask, emMaskUv, seamless).rgb);
                        }
                        else if (gEmissiveTexTint.a > 0.5 && gExtraParams3.z > 0.5)
                        {
                            emTex *= SrgbToLinear(texCol2.rgb);
                        }
                        em += emTex * gEmissiveTexTint.rgb;
                    }
                    float3 glow = (addCol + em) * max(0.35, gAmbientColor.a);
                    glow = LinearToSrgb(AcesToneMap(glow));
                    // Keep subtle glow so layered light rays never clip into solid white slabs.
                    // Output luminance-based alpha so additive rays/sparks over empty space remain visible in WPF D3DImage.
                    float rayAlpha = saturate(alpha);
                    float3 addOut = glow * rayAlpha * 0.42;
                    float addAlpha = saturate(max(addOut.r, max(addOut.g, addOut.b)));
                    if (additiveMode > 2.5)
                    {
                        // Smoky translucent silhouette for non-glowing alphaMode 3 earth layers without OPACITY/SELF_ILLUM
                        // (e.g. v0rtex2002's dcc_proc_speed.gmat with editorColor=0xFF000000), matching the real game's haze & contours.
                        float3 Nsm = normalize(input.WorldNrm);
                        if (!isFrontFace) Nsm = -Nsm;
                        float3 Vsm = normalize(gCameraPos.xyz - input.WorldPos);
                        float ndv = saturate(dot(Nsm, Vsm));
                        float fres = pow(1.0 - ndv, 2.2);
                        float3 smokeCol = float3(0.36, 0.38, 0.41) * lerp(0.78, 0.32, fres) + addOut;
                        float smokeAlpha = max(addAlpha, lerp(0.24, 0.54, fres));
                        return float4(smokeCol * smokeAlpha, smokeAlpha);
                    }
                    return float4(addOut, addAlpha);
                }

                // Alpha cutout for foliage/decorations
                if (gFresnelParams.w > 0.5)
                {
                    float clipLevel = max(0.05, gMatParams.w);
                    clip(alpha - clipLevel);
                    alpha = 1.0;
                }

                // Unlit path for polaroid photo / UI icon faces so colors stay crisp and exact
                if (gMatFlags2.z > 0.5)
                {
                    float3 unlit = texCol.rgb * gBaseColor.rgb;
                    if (gEmissiveColor.a > 0.0)
                    {
                        unlit = lerp(unlit, gEmissiveColor.rgb, saturate(gEmissiveColor.a * 0.25));
                    }
                    return float4(unlit * alpha, alpha);
                }

                float3 albedo = SrgbToLinear(texCol.rgb * gBaseColor.rgb);

                // Single-pass sticker overlay on earth2 (premultiplied sRGB atlas sampled with UvDecal)
                if (gMatFlags.w > 0.5)
                {
                    float4 sticker = gStickerTex.Sample(gSamplerSticker, input.UvDecal);
                    float sa = saturate(sticker.a);
                    if (sa > 0.004)
                    {
                        // Unpremultiply safely before linearizing and blending
                        float3 stickerSrgb = saturate(sticker.rgb / max(sa, 0.004));
                        float3 stickerLin = SrgbToLinear(stickerSrgb);
                        albedo = lerp(albedo, stickerLin, sa);
                    }
                }

                // Construct surface normal (flip for double-sided backfaces)
                float3 N = normalize(input.WorldNrm);
                if (!isFrontFace) N = -N;

                // Tangent-space normal mapping
                if (gMatFlags.y > 0.5 && gMatParams.x > 0.001)
                {
                    float3 T = input.WorldTan.xyz;
                    T = normalize(T - N * dot(N, T));
                    float3 B = cross(N, T) * (input.WorldTan.w >= 0.0 ? 1.0 : -1.0);

                    float4 nSample = SampleTex(gNormalTex, gSamplerWrap, input.UvNormLm.xy, seamless);
                    // Match cwlib brdf.cg / brdf.fs / GfxAssembler / SceneExporter:
                    // LBP normal maps pack inverted tangent X in Alpha (.a) and tangent Y in Green (.g).
                    float2 nXY = float2(0.501953 - nSample.a, nSample.g - 0.501953) * 2.0;
                    float nZ = sqrt(saturate(1.0 - dot(nXY, nXY)));
                    float bumpMult = lerp(2.0, 1.15, softness);
                    float bumpScale = clamp(gMatParams.x * bumpMult, 0.0, 1.8);
                    float3 mapN;
                    if (gNormal2Params.w > 0.5)
                    {
                        float2 n2Uv = float2(
                            input.RawUvN2.x * gNormal2UvTransform.x + input.RawUvN2.y * gNormal2Params.x + gNormal2UvTransform.z,
                            input.RawUvN2.x * gNormal2Params.y + input.RawUvN2.y * gNormal2UvTransform.y + gNormal2UvTransform.w);
                        float4 nSample2 = SampleTex(gNormal2Tex, gSamplerNormal2, n2Uv, seamless);
                        float2 n2XY = float2(0.501953 - nSample2.a, nSample2.g - 0.501953) * 2.0;
                        float n2Z = sqrt(saturate(1.0 - dot(n2XY, n2XY)));
                        // Whiteout blend combines stripe relief and micro-grain without biasing flat (0.5, 0.5) normals.
                        mapN = float3((nXY + n2XY) * bumpScale, max(0.05, nZ * n2Z));
                    }
                    else
                    {
                        mapN = float3(nXY * bumpScale, max(0.05, nZ));
                    }
                    N = normalize(T * mapN.x + B * mapN.y + N * mapN.z);
                }

                float3 toCam = gCameraPos.xyz - input.WorldPos;
                float camDist = length(toCam);
                float3 V = camDist > 1e-5 ? toCam / camDist : float3(0.0, 0.0, 1.0);
                float3 L = normalize(gSunDir.xyz);
                float3 R = reflect(-V, N);

                float NdotL = dot(N, L);
                float NdotV = dot(N, V);
                float RdotL = dot(R, L);

                // Match cwlib brdf.cg LIGHTING_RAMP (BrdfPort.TOON_RAMP = 175).
                // brdf.cg uses toon_light pointing from sun->surface, so 0.5 - dot(toon_light, N)*0.5
                // maps lit faces (L pointing toward sun, NdotL > 0) to 0.5 + NdotL*0.5.
                if (gExtraBrdf.x > 0.5)
                {
                    float toonDot = NdotL * 0.5;
                    albedo *= SrgbToLinear(gToonRampTex.Sample(gSamplerClamp, float2(0.5 + toonDot, 0.5)).rgb);
                }

                // Baked RStaticMesh lightmap (shadow in .r, AO in .a per cwlib brdf.cg: (aomap.w * aotweak.x) + aotweak.y)
                float lmShadow = 1.0;
                float lmAo = 1.0;
                if (gRefractLightmap.z > 0.5)
                {
                    float4 lmSample = gLightmapTex.Sample(gSamplerClamp, input.UvNormLm.zw);
                    lmShadow = clamp(lmSample.r, 0.25, 1.0);
                    float lmAoRaw = lmSample.a > 0.01 ? lmSample.a : 1.0;
                    lmAo = clamp((lmAoRaw * gAoShadowParams.x) + gAoShadowParams.y, 0.20, 1.0);
                }

                // Match cwlib brdf.cg GetLight() (lines 642-670):
                //   RECEIVE_SHADOWS == 1: AO + shadow + NdotL sun + lerp(rimcol, rimcol2)
                //   RECEIVE_SHADOWS == 0: no AO/shadow, full suncol, rimcol2 * ((N.y + 1) * 0.5)
                float matReceiveShadows = gBrdfFlags.x;
                float3 sunCol = gSunColor.rgb * gSunColor.a;
                float rimBase = pow(saturate(0.9 - NdotV), 2.0);
                float rimWeight = clamp(gFresnelParams.y, 0.2, 1.4);
                float hasReflect = gExtraParams2.x;
                float rimScale = hasReflect > 0.5 ? 0.50 : 0.85;

                float3 ambient;
                float3 directSun;
                float3 rimLight;
                if (matReceiveShadows > 0.5)
                {
                    ambient = ((N.y * 0.15) + 0.5) * gAmbientColor.rgb * lmAo;
                    float shadowFactor = (gExtraBrdf.z > 0.5 && gExtraBrdf.w > 0.5 && NdotL > 0.0)
                        ? SampleDirectionalShadow(input.WorldPos, NdotL)
                        : 1.0;
                    directSun = gExtraBrdf.w > 0.5 ? (saturate(NdotL) * lmShadow * shadowFactor * lmAo * sunCol) : float3(0.0, 0.0, 0.0);
                    float3 rimCol = lerp(gRimColor.rgb, gRimColor2.rgb, (N.y + 1.0) * 0.5);
                    rimLight = rimCol * (rimBase * rimWeight * lmShadow * rimScale);
                }
                else
                {
                    ambient = ((N.y * 0.15) + 0.5) * gAmbientColor.rgb;
                    directSun = gExtraBrdf.w > 0.5 ? sunCol : float3(0.0, 0.0, 0.0);
                    rimLight = gRimColor2.rgb * ((N.y + 1.0) * 0.5) * (rimBase * rimWeight * rimScale);
                }

                float3 light = ambient + directSun + rimLight;
                float spriteSpec = 0.0;
                // Match cwlib brdf.cg lines 678-688 for nearby backdrop PSpriteLight illumination.
                float isBackdrop = gEmissiveMaskParams.w;
                int slCount = (int)round(gBackdropFog.w);
                if (isBackdrop > 0.5 && slCount > 0 && gBrdfFlags.y > 0.5)
                {
                    float slAo = matReceiveShadows > 0.5 ? lmAo : 1.0;
                    [loop]
                    for (int si = 0; si < slCount && si < 8; si++)
                    {
                        float3 toLight = gSpriteLightPos[si].xyz - input.WorldPos;
                        float distSq = dot(toLight, toLight);
                        float rad = max(0.01, gSpriteLightPos[si].w);
                        if (distSq < rad * rad)
                        {
                            float d = sqrt(distSq);
                            float atten = saturate(1.0 - d / rad);
                            atten *= atten;
                            float3 ws = toLight / max(d, 0.001);
                            float cosOuter = gSpriteLightDir[si].w;
                            if (cosOuter > 0.001)
                            {
                                float cosAngle = dot(-ws, gSpriteLightDir[si].xyz);
                                atten *= smoothstep(cosOuter, lerp(cosOuter, 1.0, 0.35), cosAngle);
                            }
                            if (atten > 0.0005)
                            {
                                float NdotS = dot(N, ws);
                                float RdotS = saturate(dot(R, ws));
                                float3 slCol = gSpriteLightCol[si].rgb * atten * slAo;
                                light += max(NdotS + 0.2, 0.0) * slCol;
                                if (NdotS > 0.0)
                                    spriteSpec += pow(RdotS, 22.0) * dot(slCol, float3(0.299072, 0.586914, 0.114014));
                            }
                        }
                    }
                }
                float3 prod = light * light;

                // Specular lobe: exact Phong (pow(saturate(RdotL), CosinePower)) per cwlib brdf.cg
                float hasSpec = (gMatParams.z > 0.001 || gMatFlags.z > 0.5) ? 1.0 : 0.0;
                float3 specTint = gExtraParams3.y > 0.5 ? gSpecularColor.rgb : float3(1.0, 1.0, 1.0);
                float3 specSample = float3(1.0, 1.0, 1.0);
                if (gMatFlags.z > 0.5)
                {
                    specSample = SampleTex(gSpecularTex, gSamplerWrap, input.Uv0, seamless).rgb;
                }
                float3 specColor = specSample * specTint;
                if (gExtraBrdf.y > 0.5)
                {
                    // Match cwlib brdf.cg ANISO (BrdfPort.ANISO = 170): viewVec/lightVec point away from camera/sun.
                    float3 anisoDir = SampleTex(gAnisoTex, gSamplerWrap, input.Uv0, seamless).rgb;
                    float HdotA = dot(normalize(N + anisoDir), -(V + L));
                    float aniso = max(0.0, sin(radians((HdotA - 0.5) * 180.0)));
                    specColor *= aniso;
                }
                float specLobe = 0.0;
                if (gMatParams.z > 0.001 && RdotL > 0.0)
                {
                    float power = max(1.0, gMatParams.y);
                    specLobe = pow(saturate(RdotL), power) * gMatParams.z * lerp(1.0, 0.75, softness);
                }
                specLobe += spriteSpec;

                // Real LBP spherical reflection map (BrdfPort.REFLECT) with ReflectionBlur mip bias
                // weighted by dot(prod, float3(0.299072, 0.586914, 0.114014)) per brdf.cg.
                float3 reflection = float3(0.0, 0.0, 0.0);
                if (hasReflect > 0.5)
                {
                    float3 refUp = abs(V.y) > 0.99 ? float3(0.0, 0.0, -1.0) : float3(0.0, 1.0, 0.0);
                    float3 viewRight = normalize(cross(refUp, V));
                    float3 viewUp = cross(V, viewRight);
                    float2 refUv = float2(dot(R, viewRight), -dot(R, viewUp)) * 0.5 + 0.5;
                    float mipBias = max(0.0, gRefractLightmap.y);
                    float3 refRaw = SrgbToLinear(gReflectTex.SampleBias(gSamplerClamp, refUv, mipBias).rgb) * gReflectTint.rgb;
                    float reflectWeight = saturate(gSpecularColor.a);
                    float prodLum = dot(prod, float3(0.299072, 0.586914, 0.114014));
                    reflection = refRaw * prodLum * reflectWeight;
                }
                else
                {
                    float effSheen = gMatFlags2.w;
                    if (effSheen > 0.001)
                    {
                        float skyRef = R.y * 0.5 + 0.5;
                        float3 envCol = lerp(float3(0.24, 0.30, 0.48), float3(0.92, 0.94, 1.0), skyRef);
                        float fres = pow(saturate(1.0 - saturate(NdotV) + gFresnelParams.z), clamp(gFresnelParams.x > 0.1 ? gFresnelParams.x : 3.0, 1.6, 5.5));
                        reflection = envCol * (0.14 + 0.86 * fres) * effSheen;
                    }
                }

                // Match brdf.cg lines 764-767:
                //   SPECULAR: lighting = (((specLobe * prod) * specular) + (specular * reflection)) * 2.0
                //   otherwise: lighting = reflection
                float3 lighting = hasSpec > 0.5
                    ? (((specLobe * prod) * specColor) + (specColor * reflection)) * 2.0
                    : reflection;

                // Emissive / animated color pulse
                float3 emissive = gEmissiveColor.rgb * gEmissiveColor.a;
                if (gMatFlags2.y > 0.5)
                {
                    float3 emTex = SrgbToLinear(SampleTex(gEmissiveTex, gSamplerEmissive, input.UvEmissive, seamless).rgb);
                    if (gEmissiveParams.w > 0.5)
                    {
                        float2 emMaskUv = float2(
                            input.RawUv0.x * gEmissiveMaskUvTransform.x + input.RawUv0.y * gEmissiveMaskParams.x + gEmissiveMaskUvTransform.z,
                            input.RawUv0.x * gEmissiveMaskParams.y + input.RawUv0.y * gEmissiveMaskUvTransform.y + gEmissiveMaskUvTransform.w);
                        emTex *= SrgbToLinear(SampleTex(gEmissiveMaskTex, gSamplerEmissiveMask, emMaskUv, seamless).rgb);
                    }
                    else if (gEmissiveTexTint.a > 0.5 && gExtraParams3.z > 0.5)
                    {
                        emTex *= SrgbToLinear(texCol2.rgb);
                    }
                    emissive += emTex * gEmissiveTexTint.rgb;
                }
                if (gEmissiveFresnel.w > 0.0)
                {
                    float emFres = pow(saturate(1.0 - saturate(NdotV)), max(0.01, gEmissiveFresnel.w));
                    emissive += gEmissiveFresnel.rgb * emFres;
                }

                float exposure = max(0.35, gAmbientColor.a);
                float3 color;
                if (isGlass > 0.5)
                {
                    // Match cwlib brdf.cg GLASS branch (lines 778-783):
                    //   cuv = normal.xy * (RefractiveIndex * (9, -16)) + spos
                    //   n   = saturate((dot(normal.xy, normal.xy) * 10.0) - 0.5)
                    //   col = (prod * n^2) + (diffuse * cbuf) + (lighting * 2.0)  [no sqrt()]
                    float2 vpSize = max(float2(gCamRight.w, gCamUp.w), float2(1.0, 1.0));
                    float2 spos = input.Position.xy / vpSize;
                    float2 nv = float2(dot(N, gCamRight.xyz), dot(N, gCamUp.xyz));
                    float ior = max(0.01, gRefractLightmap.x);
                    float nTerm = saturate((dot(nv, nv) * 10.0) - 0.5);
                    float3 bgCol = float3(0.0, 0.0, 0.0);
                    float bgAlpha = 0.0;
                    if (gRefractLightmap.w > 0.5)
                    {
                        float2 cuv = clamp(spos + nv * float2(1.0, -1.0) * (ior * float2(9.0 / 16.0, 1.0) * 0.08), 0.002, 0.998);
                        float4 cbufSample = gRefractTex.Sample(gSamplerClamp, cuv);
                        bgAlpha = saturate(cbufSample.a);
                        bgCol = bgAlpha > 0.01 ? cbufSample.rgb / max(bgAlpha, 0.01) : float3(0.0, 0.0, 0.0);
                    }
                    // Over empty starfield, substitute a translucent ambient/rim/sun ice sheen without blowing out stickers.
                    float skyBand = saturate(R.y * 0.5 + 0.5);
                    float ridge = pow(saturate(abs(RdotL)), 6.0);
                    float rimBand = pow(saturate(1.0 - abs(NdotV)), 1.8);
                    float3 iceBase = gAmbientColor.rgb * 0.85 + lerp(gRimColor.rgb * 0.95, gRimColor2.rgb * 1.15, skyBand);
                    float3 fallbackIce = iceBase * (0.12 + 0.30 * rimBand) + sunCol * (0.04 + ridge * 0.25);
                    float3 refracted = lerp(fallbackIce, bgCol, bgAlpha);
                    // Match cwlib brdf.cg GLASS line 783: apply tintcol/exposure only to diffuse*cbuf,
                    // keeping prod*n^2 and lighting*2.0 uncrushed on dark themes.
                    color = (prod * (nTerm * nTerm)) + (albedo * refracted * exposure) + (lighting * 2.0) + emissive;
                    color = saturate(color);
                }
                else
                {
                    color = (albedo * prod) + lighting + emissive;
                    // Match cwlib brdf.cg line 798: sqrt(abs(color * tintcol.rgb))
                    color = sqrt(abs(color * exposure));
                }

                // Distance fog matching cwlib brdf.cg lines 814-815 and 835-839:
                // compute fogcc/fog delta before ST7 is added, then add (factor * fog) after ST7.
                float fogNear = isBackdrop > 0.5 ? gBackdropFog.x : gRimColor.a;
                float fogFar = isBackdrop > 0.5 ? gBackdropFog.y : gRimColor2.a;
                float fogStr = isBackdrop > 0.5 ? gBackdropFog.z : gFogColor.a;
                float fogT = 0.0;
                float3 fogDelta = float3(0.0, 0.0, 0.0);
                if (fogStr > 0.001 && camDist > fogNear)
                {
                    float fogRange = max(0.001, fogFar - fogNear);
                    fogT = saturate((camDist - fogNear) / fogRange) * fogStr;
                    float fogCc = ((dot(color, float3(0.3, 0.6, 0.1)) + gFogCcParams.y) * gFogCcParams.x) + 1.0;
                    // Match cwlib brdf.cg line 815: fogcol.xyz is applied directly in post-sqrt() display space.
                    float3 fogDisplay = max(gFogColor.rgb, 0.0) * max(fogCc, 0.0);
                    fogDelta = fogDisplay - color;
                }

                // Match cwlib brdf.cg lines 834-836 ST7 port (BrdfPort.UNKNOWN = 7): applied after sqrt()
                if (any(gSt7Params.xyz > 0.0) || gSt7Params.w > 0.0)
                {
                    float3 st7 = gSt7Params.xyz;
                    if (gSt7Params.w > 0.0)
                    {
                        float st7F = pow(saturate(1.0 - saturate(NdotV)), clamp(gSt7Params.w * 2.0, 0.8, 5.0));
                        st7 += float3(st7F, st7F, st7F);
                    }
                    color += ambient * st7;
                }

                color += fogT * fogDelta;

                color = saturate(color);
                return float4(color * alpha, alpha);
            }

            // Specialized low-register pixel shader for unlit badges, polaroid photos, and UI faces.
            float4 PS_Unlit(PSInput input) : SV_TARGET
            {
                float seamless = gExtraParams.x;
                float4 texCol = gMatFlags.x > 0.5
                    ? SampleTex(gDiffuseTex, gSamplerWrap, input.Uv0, seamless)
                    : float4(1.0, 1.0, 1.0, 1.0);
                if (gExtraParams3.z > 0.5)
                {
                    texCol *= SampleTex(gDiffuse2Tex, gSamplerWrap, input.UvOpDiff2.zw, seamless);
                }

                float opacityMask = 1.0;
                if (gMatFlags2.x > 0.5)
                {
                    float4 opSample = SampleTex(gOpacityTex, gSamplerOpacity, input.UvOpDiff2.xy, seamless);
                    int opCh = (int)round(gExtraParams3.x);
                    if (opCh == 0) opacityMask = opSample.r;
                    else if (opCh == 1) opacityMask = opSample.g;
                    else if (opCh == 2) opacityMask = opSample.b;
                    else opacityMask = opSample.a;
                }

                float alpha = gBaseColor.a * texCol.a * opacityMask;
                float3 unlit = texCol.rgb * gBaseColor.rgb;
                if (gEmissiveColor.a > 0.0)
                {
                    unlit = lerp(unlit, gEmissiveColor.rgb, saturate(gEmissiveColor.a * 0.25));
                }
                return float4(unlit * alpha, alpha);
            }

            // Specialized low-register pixel shader for additive light rays, flares, sparks, and smoky haze.
            float4 PS_Additive(PSInput input, bool isFrontFace : SV_IsFrontFace) : SV_TARGET
            {
                float seamless = gExtraParams.x;
                float additiveMode = gExtraParams.w;

                float4 texCol = gMatFlags.x > 0.5
                    ? SampleTex(gDiffuseTex, gSamplerWrap, input.Uv0, seamless)
                    : float4(1.0, 1.0, 1.0, 1.0);
                float4 texCol2 = float4(1.0, 1.0, 1.0, 1.0);
                if (gExtraParams3.z > 0.5)
                {
                    texCol2 = SampleTex(gDiffuse2Tex, gSamplerWrap, input.UvOpDiff2.zw, seamless);
                    texCol *= texCol2;
                }

                float opacityMask = 1.0;
                if (gMatFlags2.x > 0.5)
                {
                    float4 opSample = SampleTex(gOpacityTex, gSamplerOpacity, input.UvOpDiff2.xy, seamless);
                    int opCh = (int)round(gExtraParams3.x);
                    if (opCh == 0) opacityMask = opSample.r;
                    else if (opCh == 1) opacityMask = opSample.g;
                    else if (opCh == 2) opacityMask = opSample.b;
                    else opacityMask = opSample.a;
                }

                float alpha = additiveMode > 1.5 ? 1.0 : (gBaseColor.a * texCol.a * opacityMask);
                float3 addCol = SrgbToLinear(texCol.rgb * gBaseColor.rgb);
                float3 em = gEmissiveColor.rgb * gEmissiveColor.a;
                if (gMatFlags2.y > 0.5)
                {
                    float3 emTex = SrgbToLinear(SampleTex(gEmissiveTex, gSamplerEmissive, input.UvEmissive, seamless).rgb);
                    if (gEmissiveParams.w > 0.5)
                    {
                        float2 emMaskUv = float2(
                            input.RawUv0.x * gEmissiveMaskUvTransform.x + input.RawUv0.y * gEmissiveMaskParams.x + gEmissiveMaskUvTransform.z,
                            input.RawUv0.x * gEmissiveMaskParams.y + input.RawUv0.y * gEmissiveMaskUvTransform.y + gEmissiveMaskUvTransform.w);
                        emTex *= SrgbToLinear(SampleTex(gEmissiveMaskTex, gSamplerEmissiveMask, emMaskUv, seamless).rgb);
                    }
                    else if (gEmissiveTexTint.a > 0.5 && gExtraParams3.z > 0.5)
                    {
                        emTex *= SrgbToLinear(texCol2.rgb);
                    }
                    em += emTex * gEmissiveTexTint.rgb;
                }
                float3 glow = (addCol + em) * max(0.35, gAmbientColor.a);
                glow = LinearToSrgb(AcesToneMap(glow));
                float rayAlpha = saturate(alpha);
                float3 addOut = glow * rayAlpha * 0.42;
                float addAlpha = saturate(max(addOut.r, max(addOut.g, addOut.b)));
                if (additiveMode > 2.5)
                {
                    float3 Nsm = normalize(input.WorldNrm);
                    if (!isFrontFace) Nsm = -Nsm;
                    float3 Vsm = normalize(gCameraPos.xyz - input.WorldPos);
                    float ndv = saturate(dot(Nsm, Vsm));
                    float fres = pow(1.0 - ndv, 2.2);
                    float3 smokeCol = float3(0.36, 0.38, 0.41) * lerp(0.78, 0.32, fres) + addOut;
                    float smokeAlpha = max(addAlpha, lerp(0.24, 0.54, fres));
                    return float4(smokeCol * smokeAlpha, smokeAlpha);
                }
                return float4(addOut, addAlpha);
            }
            """;

        public const string AtmosphereHlsl = """
            cbuffer FrameCB : register(b0)
            {
                float4x4 gViewProj;
                float4 gCameraPos;
                float4 gSunDir;
                float4 gSunColor;
                float4 gAmbientColor;
                float4 gRimColor;
                float4 gRimColor2;
                float4 gFogColor;
                float4 gCamRight;
                float4 gCamUp;
                float4x4 gShadowViewProj;
                float4 gShadowParams;
                float4 gFogCcParams;
                float4 gAoShadowParams;
                float4 gBackdropFog;
            };

            cbuffer AtmoCB : register(b1)
            {
                float4x4 gWorld;
                float4 gAtmoColor;  // rgb = color, a = intensity
                float4 gAtmoParams; // x = falloffPower, y = sunBias, z = innerFade, w = unused
            };

            struct VSInput
            {
                float3 Position : POSITION;
                float3 Normal   : NORMAL;
            };

            struct PSInput
            {
                float4 Position : SV_POSITION;
                float3 WorldPos : TEXCOORD0;
                float3 WorldNrm : TEXCOORD1;
            };

            PSInput VS_Atmo(VSInput input)
            {
                PSInput o;
                float4 wp = mul(float4(input.Position, 1.0), gWorld);
                o.Position = mul(wp, gViewProj);
                o.WorldPos = wp.xyz;
                o.WorldNrm = normalize(mul(float4(input.Normal, 0.0), gWorld).xyz);
                return o;
            }

            float4 PS_Atmo(PSInput input) : SV_TARGET
            {
                float3 N = normalize(input.WorldNrm);
                float3 V = normalize(gCameraPos.xyz - input.WorldPos);
                float3 L = normalize(gSunDir.xyz);

                // Back-face shell: dot(N, V) is negative on the inner/far side of the shell.
                // Peak glow sits right around the planet silhouette limb and tapers softly outward.
                float ndv = saturate(-dot(N, V));
                float rim = pow(ndv, gAtmoParams.x);
                float outerFade = smoothstep(0.0, max(0.05, gAtmoParams.z), ndv);
                float sunFactor = lerp(1.0 - gAtmoParams.y, 1.0, saturate(dot(N, L) * 0.55 + 0.5));

                float intensity = rim * outerFade * sunFactor * gAtmoColor.a;
                float3 glow = gAtmoColor.rgb * intensity;
                // Premultiplied additive contribution
                return float4(glow, saturate(intensity * 0.55));
            }
            """;

        public const string ShadowHlsl = """
            cbuffer ShadowCB : register(b0)
            {
                float4x4 gShadowWorldViewProj;
            };

            struct VSInput
            {
                float3 Position : POSITION;
            };

            float4 VS_Shadow(VSInput input) : SV_POSITION
            {
                return mul(float4(input.Position, 1.0), gShadowWorldViewProj);
            }
            """;

        public const string BackdropBlurHlsl = """
            cbuffer BlurCB : register(b0)
            {
                float4 gBlurParams; // xy = texel step direction (e.g. invW * radius, 0), zw = unused
            };

            Texture2D gSourceTex : register(t0);
            SamplerState gSamplerClamp : register(s0);

            struct PSInput
            {
                float4 Position : SV_POSITION;
                float2 Uv       : TEXCOORD0;
            };

            PSInput VS_Fullscreen(uint id : SV_VertexID)
            {
                PSInput o;
                float2 uv = float2((id << 1) & 2, id & 2);
                o.Uv = uv;
                o.Position = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
                return o;
            }

            // 9-tap separable Gaussian blur preserving premultiplied alpha for Pod background DoF.
            float4 PS_Blur(PSInput input) : SV_TARGET
            {
                const float w0 = 0.22702703;
                const float w1 = 0.19459459;
                const float w2 = 0.12162162;
                const float w3 = 0.05405405;
                const float w4 = 0.01621622;

                float2 step = gBlurParams.xy;
                float4 sum = gSourceTex.Sample(gSamplerClamp, input.Uv) * w0;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv + step * 1.0) * w1;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv - step * 1.0) * w1;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv + step * 2.0) * w2;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv - step * 2.0) * w2;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv + step * 3.0) * w3;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv - step * 3.0) * w3;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv + step * 4.0) * w4;
                sum += gSourceTex.Sample(gSamplerClamp, input.Uv - step * 4.0) * w4;
                return sum;
            }

            float4 PS_Composite(PSInput input) : SV_TARGET
            {
                return gSourceTex.Sample(gSamplerClamp, input.Uv);
            }
            """;

        public const string DecalBakeHlsl = """
            cbuffer DecalCB : register(b0)
            {
                float4 gTintAndScorch; // rgb = linear tint * scorch, a = unused
            };

            Texture2D gDecalTex : register(t0);
            SamplerState gSamplerClamp : register(s0);

            struct VSInput
            {
                float2 PosUv : POSITION;
                float2 TexUv : TEXCOORD0;
            };

            struct PSInput
            {
                float4 Position : SV_POSITION;
                float2 Uv       : TEXCOORD0;
            };

            PSInput VS_Decal(VSInput input)
            {
                PSInput o;
                o.Position = float4(input.PosUv.x * 2.0 - 1.0, 1.0 - input.PosUv.y * 2.0, 0.0, 1.0);
                o.Uv = input.TexUv;
                return o;
            }

            float3 SrgbToLinearExact(float3 c)
            {
                float3 lo = c / 12.92;
                float3 hi = pow(max((c + 0.055) / 1.055, 0.0), 2.4);
                return lerp(lo, hi, step(0.04045, c));
            }

            float3 LinearToSrgbExact(float3 c)
            {
                c = saturate(c);
                float3 lo = c * 12.92;
                float3 hi = 1.055 * pow(max(c, 0.0), 1.0 / 2.4) - 0.055;
                return lerp(lo, hi, step(0.0031308, c));
            }

            float4 PS_Decal(PSInput input) : SV_TARGET
            {
                float4 s = gDecalTex.Sample(gSamplerClamp, input.Uv);
                float a = saturate(s.a);
                if (a <= 0.004)
                    discard;
                float3 lin = saturate(SrgbToLinearExact(saturate(s.rgb)) * gTintAndScorch.rgb);
                return float4(lin * a, a);
            }

            float4 PS_DecalResolve(PSInput input) : SV_TARGET
            {
                float4 c = gDecalTex.Sample(gSamplerClamp, input.Uv);
                float a = saturate(c.a);
                if (a <= 0.004)
                    return float4(0.0, 0.0, 0.0, 0.0);
                float3 srgb = LinearToSrgbExact(saturate(c.rgb / a));
                return float4(srgb * a, a);
            }
            """;
    }
}
