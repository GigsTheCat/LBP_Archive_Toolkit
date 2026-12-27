namespace LbpArchiveToolkit.Rendering
{
    /// <summary>
    /// HLSL shaders for the Direct3D 11 Earth Viewer renderer:
    /// - Linear-space wrap diffuse + Blinn-Phong specular + dual-tone Fresnel rim lighting
    /// - Tangent-space normal mapping with LBP BumpLevel weighting
    /// - Single-pass sticker atlas compositing via the decal UV channel (zero Z-fighting)
    /// - GPU UV-scroll and emissive pulse animation
    /// - Distance fog and ACES filmic tone mapping
    /// - 3D Fresnel atmospheric scattering glow shell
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
                float4 gRimColor;       // rgb = primary (sun-side) rim color, a = fog near
                float4 gRimColor2;      // rgb = secondary (shadow-side) rim color, a = fog far
                float4 gFogColor;       // rgb = fog color, a = fog strength (0..1)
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
                float4 gExtraParams;    // x = seamlessBlend (0..1), y = surfaceSoftness (0..1), z = isGlass (0..1), w = additiveMode (0=normal, 1=add, 2=addNoAlpha)
                float4 gOpacityUvTransform; // xy = scale, zw = offset (independent from diffuse UV for animated opacity masks)
                float4 gExtraParams2;   // x = hasReflect (0..1), y = useDiffuseAlpha (0..1), z = alphaMode (0..4), w = diffuseUvChannel (0 or 1)
                float4 gSpecularColor;  // rgb = constant specular tint (linear), a = reflectMixWeight (0..1)
                float4 gExtraParams3;   // x = opacityChannel (0=r, 1=g, 2=b, 3=a), y = hasConstSpecular (0..1), z = hasDiffuse2 (0..1), w = diffuse2UvChannel (0 or 1)
                float4 gDiffuse2UvTransform; // xy = scale, zw = offset
                float4 gEmissiveTexTint;     // rgb = linear tint for gEmissiveTex (default 1,1,1), a = multiply by gDiffuse2Tex (0..1)
                float4 gNormalUvTransform;   // xy = scale, zw = offset (independent from diffuse UV for flowing normal maps)
                float4 gSt7Params;           // rgb = linear ST7 color (color += ambient * ST7), w = ST7 Fresnel power (0 = off)
            };

            Texture2D gDiffuseTex  : register(t0);
            Texture2D gNormalTex   : register(t1);
            Texture2D gSpecularTex : register(t2);
            Texture2D gStickerTex  : register(t3);
            Texture2D gOpacityTex  : register(t4);
            Texture2D gEmissiveTex : register(t5);
            Texture2D gReflectTex  : register(t6);
            Texture2D gDiffuse2Tex : register(t7);

            SamplerState gSamplerWrap    : register(s0);
            SamplerState gSamplerClamp   : register(s1);
            SamplerState gSamplerSticker : register(s2);
            SamplerState gSamplerOpacity : register(s3);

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
                float4 Position : SV_POSITION;
                float3 WorldPos : TEXCOORD0;
                float3 WorldNrm : TEXCOORD1;
                float4 WorldTan : TEXCOORD2;
                float2 Uv0      : TEXCOORD3;
                float2 UvDecal  : TEXCOORD4;
                float2 UvOp     : TEXCOORD5;
                float2 UvDiff2  : TEXCOORD6;
                float2 UvNormal : TEXCOORD7;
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
                o.Uv0 = baseUv * gUvTransform.xy + gUvTransform.zw;
                o.UvDecal = input.UvDecal;
                o.UvOp = baseUv * gOpacityUvTransform.xy + gOpacityUvTransform.zw;
                o.UvDiff2 = baseUv2 * gDiffuse2UvTransform.xy + gDiffuse2UvTransform.zw;
                o.UvNormal = baseUv * gNormalUvTransform.xy + gNormalUvTransform.zw;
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
                float4 c10 = tex.SampleGrad(samp, uv + float2(0.5, 0.0), dx, dy);
                float4 c01 = tex.SampleGrad(samp, uv + float2(0.0, 0.5), dx, dy);
                float4 c11 = tex.SampleGrad(samp, uv + float2(0.5, 0.5), dx, dy);

                float4 cx0 = lerp(c00, c10, bu);
                float4 cx1 = lerp(c01, c11, bu);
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
                    texCol2 = SampleTex(gDiffuse2Tex, gSamplerWrap, input.UvDiff2, seamless);
                    texCol *= texCol2;
                }

                // Optional separate opacity mask (uses its own UV transform and sampler wrap mode)
                float alphaMode = gExtraParams2.z;
                float opacityMask = 1.0;
                if (gMatFlags2.x > 0.5)
                {
                    float4 opSample = SampleTex(gOpacityTex, gSamplerOpacity, input.UvOp, seamless);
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
                        float3 emTex = SrgbToLinear(SampleTex(gEmissiveTex, gSamplerWrap, input.Uv0, seamless).rgb);
                        if (gEmissiveTexTint.a > 0.5 && gExtraParams3.z > 0.5)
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

                    float4 nSample = SampleTex(gNormalTex, gSamplerWrap, input.UvNormal, seamless);
                    // Match cwlib brdf.cg / brdf.fs / GfxAssembler / SceneExporter:
                    // LBP normal maps pack inverted tangent X in Alpha (.a) and tangent Y in Green (.g).
                    float2 nXY = float2(0.501953 - nSample.a, nSample.g - 0.501953) * 2.0;
                    float nZ = sqrt(saturate(1.0 - dot(nXY, nXY)));
                    float bumpMult = lerp(2.0, 1.15, softness);
                    float bumpScale = clamp(gMatParams.x * bumpMult, 0.0, 1.8);
                    float3 mapN = float3(nXY * bumpScale, max(0.05, nZ));
                    N = normalize(T * mapN.x + B * mapN.y + N * mapN.z);
                }

                float3 toCam = gCameraPos.xyz - input.WorldPos;
                float camDist = length(toCam);
                float3 V = camDist > 1e-5 ? toCam / camDist : float3(0.0, 0.0, 1.0);
                float3 L = normalize(gSunDir.xyz);
                float3 H = normalize(L + V);

                float NdotL = dot(N, L);
                float NdotV = saturate(dot(N, V));

                // Soft wrap diffuse for tactile LittleBigPlanet miniature look
                float wrap = lerp(0.22, 0.36, softness);
                float diff = saturate((NdotL + wrap) / (1.0 + wrap));

                // Hemisphere ambient: brighter sky-ward, richer shadow contrast like LBP2
                float hemi = N.y * 0.5 + 0.5;
                float3 skyAmb = gAmbientColor.rgb * 1.18;
                float3 groundAmb = gAmbientColor.rgb * lerp(0.50, 0.70, softness);
                float3 ambient = lerp(groundAmb, skyAmb, hemi);

                float3 sunCol = gSunColor.rgb * gSunColor.a;
                float3 diffuseLight = ambient + sunCol * diff;

                // Specular / gloss (Blinn-Phong normalized approximation)
                float specMask = 1.0;
                if (gMatFlags.z > 0.5)
                {
                    float4 sp = SampleTex(gSpecularTex, gSamplerWrap, input.Uv0, seamless);
                    specMask = max(sp.r, max(sp.g, sp.b));
                }
                float3 specTint = gExtraParams3.y > 0.5 ? gSpecularColor.rgb : float3(1.0, 1.0, 1.0);
                float specAmt = 0.0;
                if (gMatParams.z > 0.001)
                {
                    float power = max(4.0, lerp(gMatParams.y, min(gMatParams.y, 40.0), softness));
                    float NdotH = saturate(dot(N, H));
                    float ndlGate = saturate(NdotL * 4.0 + 0.25);
                    specAmt = pow(NdotH, power) * gMatParams.z * lerp(1.0, 0.72, softness) * specMask * ndlGate;
                }

                // Dual-tone Fresnel rim lighting from PLevelSettings.RimColor / RimColor2
                float fresnelExp = clamp(gFresnelParams.x > 0.1 ? gFresnelParams.x : 3.0, 1.6, 5.5);
                float fresnel = pow(saturate(1.0 - NdotV + gFresnelParams.z), fresnelExp);
                float rimWeight = saturate(fresnel * clamp(gFresnelParams.y, 0.2, 1.4));
                float sunRimMask = saturate(NdotL * 0.5 + 0.6);
                float3 rimCol = lerp(gRimColor2.rgb, gRimColor.rgb, sunRimMask);
                float hasReflect = gExtraParams2.x;
                float glassBoost = (isGlass > 0.5 && hasReflect < 0.5) ? 0.55 : 0.0;
                float rimScale = hasReflect > 0.5 ? 0.28 : 1.0;
                float3 rimLight = rimCol * rimWeight * (0.56 + gMatFlags2.w * 1.25 + glassBoost) * rimScale;

                // Real LBP spherical reflection map (BrdfPort.REFLECT) or glossy/icy fallback sheen
                float3 envSheen = float3(0.0, 0.0, 0.0);
                if (hasReflect > 0.5)
                {
                    float3 R = reflect(-V, N);
                    float3 refUp = abs(V.y) > 0.99 ? float3(0.0, 0.0, -1.0) : float3(0.0, 1.0, 0.0);
                    float3 viewRight = normalize(cross(refUp, V));
                    float3 viewUp = cross(V, viewRight);
                    float2 refUv = float2(dot(R, viewRight), -dot(R, viewUp)) * 0.5 + 0.5;
                    float3 refRaw = SrgbToLinear(gReflectTex.Sample(gSamplerClamp, refUv).rgb);
                    float3 refCol = pow(max(refRaw, 0.0), 1.35) * 1.35;
                    // Match brdf.cg: weight reflection by MIX factor, diffuse luminance, and specular tint.
                    float reflectWeight = saturate(gSpecularColor.a);
                    float lum = dot(diffuseLight, float3(0.299072, 0.586914, 0.114014));
                    float refStrength = lerp(0.55, 1.15, saturate(lum * 0.85)) * (isGlass > 0.5 ? 1.10 : 0.95) * reflectWeight;
                    envSheen = refCol * specMask * specTint * refStrength;
                }
                else
                {
                    float effSheen = max(gMatFlags2.w, isGlass > 0.5 ? 0.34 : 0.0);
                    if (effSheen > 0.001)
                    {
                        float3 R = reflect(-V, N);
                        if (isGlass > 0.5 && gMatFlags.x < 0.5)
                        {
                            // Match brdf.cg GLASS crystalline reflection: sharp specular-tinted bands
                            // driven by the reflected normal rather than a flat gray sky wash.
                            float skyBand = saturate(R.y * 0.5 + 0.5);
                            float ridge = pow(saturate(abs(dot(R, L))), 6.0);
                            float rimBand = pow(saturate(1.0 - abs(dot(N, V))), 1.8);
                            float3 iceEnv = lerp(gRimColor2.rgb * 0.6, gRimColor.rgb * 1.4, skyBand)
                                          + gSunColor.rgb * ridge * 1.6;
                            envSheen = iceEnv * specTint * (0.18 + 1.35 * rimBand) * effSheen * 1.8;
                        }
                        else
                        {
                            float skyRef = R.y * 0.5 + 0.5;
                            float3 envCol = lerp(float3(0.24, 0.30, 0.48), float3(0.92, 0.94, 1.0), skyRef);
                            envSheen = envCol * (0.14 + 0.86 * fresnel) * effSheen;
                        }
                    }
                }

                // Match brdf.cg: PROPERTIES & GLASS without an OPACITY port stays opaque (illumination = 1.0)
                // rather than washing out into a translucent gray silhouette.

                // Emissive / animated color pulse
                float3 emissive = gEmissiveColor.rgb * gEmissiveColor.a;
                if (gMatFlags2.y > 0.5)
                {
                    float3 emTex = SrgbToLinear(SampleTex(gEmissiveTex, gSamplerWrap, input.Uv0, seamless).rgb);
                    if (gEmissiveTexTint.a > 0.5 && gExtraParams3.z > 0.5)
                    {
                        emTex *= SrgbToLinear(texCol2.rgb);
                    }
                    emissive += emTex * gEmissiveTexTint.rgb * 0.85;
                }

                float3 color = albedo * diffuseLight
                             + sunCol * specAmt * specTint
                             + rimLight
                             + envSheen
                             + emissive;

                // Match cwlib brdf.cg ST7 port (BrdfPort.UNKNOWN = 7): color += ambcol * ST7
                if (any(gSt7Params.xyz > 0.0) || gSt7Params.w > 0.0)
                {
                    float3 st7 = gSt7Params.xyz;
                    if (gSt7Params.w > 0.0)
                    {
                        float st7F = pow(saturate(1.0 - NdotV), clamp(gSt7Params.w * 2.0, 0.8, 5.0));
                        st7 += float3(st7F, st7F, st7F);
                    }
                    color += ambient * st7;
                }

                // Subtle distance fog for deep backdrop rooms
                if (gFogColor.a > 0.001 && camDist > gRimColor.a)
                {
                    float fogRange = max(1.0, gRimColor2.a - gRimColor.a);
                    float fogT = saturate((camDist - gRimColor.a) / fogRange) * gFogColor.a;
                    color = lerp(color, SrgbToLinear(gFogColor.rgb), fogT);
                }

                // Exposure + ACES filmic tone mapping + encode back to sRGB
                float exposure = max(0.35, gAmbientColor.a);
                color = AcesToneMap(color * exposure);
                color = LinearToSrgb(color);

                return float4(color * alpha, alpha);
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
    }
}
