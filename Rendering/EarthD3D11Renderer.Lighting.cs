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
    /// Global/planet/backdrop lighting, fog tint evaluation, and sprite light flicker.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
        /// <summary>
        /// Maps LBP's Global Controls <c>fogTintFactor</c> slider (0.0 = white, 0.125 = black,
        /// 0.125..1.0 = rainbow spectrum) to a linear RGB fog tint color.
        /// </summary>
        internal static Vector3 EvaluateGlobalFogTintColor(float fogTintFactor)
        {
            float t = float.IsFinite(fogTintFactor) ? Math.Clamp(fogTintFactor, 0f, 1f) : 0f;
            if (t <= 0.02f)
                return Vector3.One;
            if (t <= 0.125f)
            {
                float k = Math.Clamp(1f - (t - 0.02f) / 0.105f, 0f, 1f);
                return new Vector3(k, k, k);
            }
            if (t <= 0.22f)
            {
                float k = (t - 0.125f) / 0.095f;
                return new Vector3(0.08f * k, 0.16f * k, 0.65f * k);
            }

            // Smooth HSV sweep from blue (225°) -> purple -> magenta -> red -> orange -> yellow -> green -> teal (175°).
            float u = (t - 0.22f) / 0.78f;
            float hueDeg = (225f + u * 310f) % 360f;
            float c = 0.85f;
            float h = hueDeg / 60f;
            float x = c * (1f - MathF.Abs(h % 2f - 1f));
            (float r, float g, float b) = h switch
            {
                < 1f => (c, x, 0f),
                < 2f => (x, c, 0f),
                < 3f => (0f, c, x),
                < 4f => (0f, x, c),
                < 5f => (x, 0f, c),
                _ => (c, 0f, x)
            };
            float m = 0.10f;
            return new Vector3(r + m, g + m, b + m);
        }

        public void SetLighting(PlanetLevelSettingsData? settings, PlanetGlobalSettingsData? globalSettings = null)
        {
            if (settings == null)
            {
                _sunDirWorld = Vector3.Normalize(new Vector3(0.6f, 0.35f, 0.72f));
                _sunColor = new Vector4(1.0f, 0.94f, 0.84f, 0.92f);
                _ambientColor = new Vector4(0.42f, 0.48f, 0.62f, 1.0f);
                _rimColor = new Vector4(0.24f, 0.36f, 0.56f, 20.0f);
                _rimColor2 = new Vector4(0.38f, 0.62f, 0.84f, 120.0f);
                _fogColor = new Vector4(0.10f, 0.16f, 0.30f, 0.0f);
                _fogCcParams = new Vector4(0.0f, 0.0f, 0.333f, 0.0f);
                _aoShadowParams = new Vector4(1.0f, 0.0f, 0.0f, 0.0f);
                _rawFogNear = 0f;
                _rawFogFar = 0f;
                _hasCustomFog = false;
                _globalFogFactor = 0f;
                _globalDarknessFactor = 0f;
                _atmoColor = new Vector3(0.36f, 0.74f, 1.0f);
                _shadowMapDirty = true;
                _staticShadowDirty = true;
                _backdropBlurCacheValid = false;
                return;
            }

            static Vector3 ToLinClamp(PlanetColorRgba c, float gain, float minF, float maxF) => new(
                Math.Clamp(Math.Max(c.R, 0f) * gain, minF, maxF),
                Math.Clamp(Math.Max(c.G, 0f) * gain, minF, maxF),
                Math.Clamp(Math.Max(c.B, 0f) * gain, minF, maxF));

            float darkness = globalSettings != null && float.IsFinite(globalSettings.DarknessFactor)
                ? Math.Clamp(globalSettings.DarknessFactor, 0f, 1f)
                : 0f;
            float globalFog = globalSettings != null && float.IsFinite(globalSettings.FogFactor)
                ? Math.Clamp(globalSettings.FogFactor, 0f, 1f)
                : 0f;
            float globalFogTint = globalSettings != null && float.IsFinite(globalSettings.FogTintFactor)
                ? Math.Clamp(globalSettings.FogTintFactor, 0f, 1f)
                : 0f;
            _globalDarknessFactor = darkness;
            _globalFogFactor = globalFog;
            float darkScale = Math.Clamp(1.0f - darkness, 0.08f, 1.0f);

            // Match brdf.cg: sqrt(albedo * light^2 * exposure) simplifies to light * sqrt(albedo * exposure),
            // so calibrate raw LevelSettings light energy to match real-game Polaroid/globe luminance without
            // clipping highlights to white (verified on SweetieBelle85/ima_taka: Polaroid ≈ (156,154,178)).
            float exposure = (float)Math.Clamp(settings.Exposure * 0.90, 0.30, 1.55);
            float sunGain = (float)Math.Clamp(settings.SunMultiplier * 0.55, 0.08, 1.10);

            var sunPos = new Vector3((float)settings.SunPosition.X, (float)settings.SunPosition.Y, (float)settings.SunPosition.Z);
            _sunDirWorld = sunPos.LengthSquared() > 1e-6f
                ? Vector3.Normalize(sunPos)
                : Vector3.Normalize(new Vector3(0.6f, 0.35f, 0.72f));

            var sunRgb = ToLinClamp(settings.SunColor, 1.0f, 0.02f, 1.4f) * darkScale;
            _sunColor = new Vector4(sunRgb, sunGain);

            var ambRgb = ToLinClamp(settings.AmbientColor, 0.80f, 0.025f, 1.05f) * darkScale;
            _ambientColor = new Vector4(ambRgb, exposure);

            float rawFogNear = float.IsFinite(settings.FogNear) && settings.FogNear >= 0f ? settings.FogNear : -1f;
            float rawFogFar = float.IsFinite(settings.FogFar) && settings.FogFar >= 0f ? settings.FogFar : -1f;
            var (fogNear, fogFar, fogStrength, hasFogRange) = ComputePlanetFogParams(rawFogNear, rawFogFar, _globeRadius);
            // Modded planets can keep a short 2D-level fog range (e.g. Adria22-12-2002: 2059..3737 with
            // GlobalSettings.FogFactor=0) that swallows the entire Earth in flat fog color while still
            // giving the sky/backdrop its real tint. Keep ComputePlanetFogParams exact for brdf.cg and
            // only push the foreground planet fog plane back behind the globe when globalFog is off.
            if (hasFogRange && globalFog <= 0.001f && rawFogFar < 12000f)
            {
                (fogNear, fogFar) = PushFogBehindGlobe(fogNear, fogFar, _globeRadius);
            }

            var rim1 = ToLinClamp(settings.RimColor, 0.85f, 0.01f, 0.95f) * darkScale;
            var rim2 = ToLinClamp(settings.RimColor2, 0.85f, 0.01f, 0.95f) * darkScale;
            _rimColor = new Vector4(rim1, fogNear);
            _rimColor2 = new Vector4(rim2, fogFar);

            // Preserve HDR fog color headroom (e.g. > 1.0) matching brdf.cg; clamp negative values to 0.
            var fogRgb = ToLinClamp(settings.FogColor, 1.0f, 0.0f, 4.0f);
            if (globalFog > 0.001f && globalFogTint > 0.001f)
            {
                fogRgb = EvaluateGlobalFogTintColor(globalFogTint);
            }
            _fogColor = new Vector4(fogRgb, Math.Max(fogStrength, globalFog > 0.001f ? globalFog : 0f));
            _fogCcParams = new Vector4(
                float.IsFinite(settings.ZEffectAmount) ? settings.ZEffectAmount : 0f,
                float.IsFinite(settings.ZEffectBright) ? settings.ZEffectBright : 0f,
                float.IsFinite(settings.ZEffectContrast) ? settings.ZEffectContrast : 0.333f,
                0f);

            _rawFogNear = hasFogRange ? rawFogNear : 0f;
            _rawFogFar = hasFogRange ? rawFogFar : 0f;
            _hasCustomFog = hasFogRange;

            float aoScale = float.IsFinite(settings.BakedAOScale) ? settings.BakedAOScale : 1.0f;
            float aoBias = float.IsFinite(settings.BakedAOBias) ? settings.BakedAOBias : 0.0f;
            if (MathF.Abs(aoScale) < 1e-4f && MathF.Abs(aoBias) < 1e-4f)
            {
                aoScale = 1.0f;
                aoBias = 0.0f;
            }
            _aoShadowParams = new Vector4(aoScale, aoBias, 0f, 0f);

            var defaultAtmo = new Vector3(0.36f, 0.74f, 1.0f);
            var atmoFogRgb = new Vector3(Math.Clamp(fogRgb.X, 0f, 1f), Math.Clamp(fogRgb.Y, 0f, 1f), Math.Clamp(fogRgb.Z, 0f, 1f));
            _atmoColor = Vector3.Lerp(defaultAtmo, atmoFogRgb, 0.55f);
            _shadowMapDirty = true;
            _staticShadowDirty = true;
            _backdropBlurCacheValid = false;
        }

        // Exact RSX Earth mesh max radius (ilovei6v6i & adria22-12-2002: r_max=3276.7, r_med=3228.1);
        // map raw LevelSettings fog distances into scene units matching brdf.cg's linear fog ramp (0..1).
        internal const float LbpEarthWorldRadius = 3276.7f;

        internal static (float FogNear, float FogFar) PushFogBehindGlobe(float fogNear, float fogFar, float globeRadius)
        {
            float r = float.IsFinite(globeRadius) && globeRadius > 0f ? globeRadius : 1.65f;
            float minNear = r * 6f;
            float minSpan = r * 10f;
            if (fogNear < minNear) fogNear = minNear;
            if (fogFar < fogNear + minSpan) fogFar = fogNear + minSpan;
            return (fogNear, fogFar);
        }

        internal static (float FogNear, float FogFar, float FogStrength, bool HasFogRange) ComputePlanetFogParams(
            float rawFogNear, float rawFogFar, float globeRadius)
        {
            bool hasFogRange = float.IsFinite(rawFogNear) && float.IsFinite(rawFogFar) &&
                               rawFogNear >= 0f && rawFogFar > rawFogNear;
            if (!hasFogRange)
                return (24f, 110f, 0f, false);

            float scale = (float.IsFinite(globeRadius) && globeRadius > 0f ? globeRadius : 1.65f) / LbpEarthWorldRadius;
            float fogNear = rawFogNear * scale;
            float fogFar = rawFogFar * scale;
            return (fogNear, fogFar, 1.0f, true);
        }

        internal static (float FogNear, float FogFar, float FogStrength) ComputeBackdropFogParams(
            float rawFogNear, float rawFogFar, float backdropScale, bool hasCustomFog, float globalFogFactor = 0f)
        {
            float scale = float.IsFinite(backdropScale) && backdropScale > 0f ? backdropScale : 0.008f;
            if (globalFogFactor > 0.001f)
            {
                float gf = Math.Clamp(globalFogFactor, 0f, 1f);
                float gFar = Math.Clamp(110f * (1f - gf * 0.78f), 18f, 160f);
                float gNear = Math.Clamp(18f * (1f - gf), 0f, gFar - 8f);
                return (gNear, Math.Max(gNear + 0.01f, gFar), Math.Max(gf, hasCustomFog ? 1.0f : gf));
            }

            if (!hasCustomFog || !float.IsFinite(rawFogNear) || !float.IsFinite(rawFogFar) ||
                rawFogNear < 0f || rawFogFar <= rawFogNear)
                return (24f, 110f, 0f);

            float bFogNear = Math.Clamp(rawFogNear * scale, 0f, 180f);
            float bFogFar = Math.Clamp(rawFogFar * scale, bFogNear + 0.01f, 260f);
            return (bFogNear, bFogFar, 1.0f);
        }


        private void UpdateSpriteLightFlicker(double timeSeconds)
        {
            for (int i = 0; i < _spriteLightBindings.Count; i++)
            {
                var binding = _spriteLightBindings[i];
                float t = (float)timeSeconds;
                float speed = 0.5f * (binding.OnSpeed + binding.OffSpeed);
                float p = binding.Phase;

                // Blend gentle organic flame breathing with intermittent flicker dips.
                float wave = 0.5f
                           + 0.28f * MathF.Sin(t * (2.7f + speed * 1.1f) + p)
                           + 0.14f * MathF.Sin(t * (7.3f + speed * 2.3f) + p * 1.7f)
                           + 0.08f * MathF.Sin(t * (13.9f + speed * 3.1f) + p * 2.9f);
                float dipChance = MathF.Max(0.05f, binding.FlickerProb);
                float amount = MathF.Max(binding.FlickerAmount, binding.FlickerProb > 0f ? 0.35f : 0.18f);
                float flicker = Math.Clamp(1f - (1f - Math.Clamp(wave, 0f, 1f)) * amount * (0.55f + 0.45f * dipChance), 0f, 1f);

                var lerped = Vector4.Lerp(binding.BaseColorOff, binding.BaseColorOn, flicker);
                binding.Draw.BaseColor = lerped;
                binding.Draw.EmissiveColor = Vector4.Lerp(binding.EmissiveOff, binding.EmissiveOn, flicker);

                if (binding.ShaderSlot >= 0)
                {
                    float gScale = binding.ShaderGain * Math.Clamp(lerped.W / MathF.Max(0.05f, binding.BaseColorOn.W), 0f, 1.5f);
                    _spriteLightData.SetColor(binding.ShaderSlot, new Vector4(lerped.X * gScale, lerped.Y * gScale, lerped.Z * gScale, 0f));
                    _spriteLightCbDirty = true;
                }
            }
        }

    }
}
