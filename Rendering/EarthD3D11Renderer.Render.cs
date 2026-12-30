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
    /// Per-frame render pipeline, shadow passes, backdrop DoF, draw bucketing, and skeletal/softbody updates.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
        public void Render(Point3D camPos, Vector3D lookDir, Vector3D upHint, double hFovDeg, double nearPlane, double farPlane, double timeSeconds)
        {
            if (_disposed || _rtv == null || _dsv == null || _msaaColorTex == null || _sharedResolveTex == null)
                return;

            var posV = ToVec3(camPos);
            var forward = Vector3.Normalize(ToVec3(lookDir));
            var right = Vector3.Cross(forward, ToVec3(upHint));
            right = right.LengthSquared() > 1e-8f ? Vector3.Normalize(right) : Vector3.UnitX;
            var up = Vector3.Normalize(Vector3.Cross(right, forward));
            var back = -forward;

            _cameraLockedBasis = new Matrix4x4(
                right.X, right.Y, right.Z, 0,
                up.X,    up.Y,    up.Z,    0,
                back.X,  back.Y,  back.Z,  0,
                0,       0,       0,       1);

            float aspect = (float)_width / Math.Max(1f, _height);
            float fovX = (float)(hFovDeg * (Math.PI / 180.0));
            float fovY = 2f * MathF.Atan(MathF.Tan(fovX * 0.5f) / aspect);

            var view = Matrix4x4.CreateLookAt(posV, posV + forward, up);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView(fovY, aspect, (float)nearPlane, (float)farPlane);
            var viewProj = view * proj;

            // Keep lighting anchored to the camera basis so orbiting rotates the globe under fixed lights.
            var sunWorld = Vector3.Normalize(Vector3.TransformNormal(_sunDirWorld, _cameraLockedBasis));

            // Estimate apparent camera angular velocity so softbodies lag naturally when rotating the Earth.
            var cameraOmega = Vector3.Zero;
            if (_hasPrevCamBasis && !double.IsNaN(_prevSoftbodyTime))
            {
                double camDt = timeSeconds - _prevSoftbodyTime;
                if (camDt > 0.0001 && camDt <= 0.25)
                {
                    var dF = forward - _prevCamForward;
                    var dR = right - _prevCamRight;
                    var dU = up - _prevCamUp;
                    cameraOmega = 0.5f * (
                        Vector3.Cross(_prevCamForward, dF) +
                        Vector3.Cross(_prevCamRight, dR) +
                        Vector3.Cross(_prevCamUp, dU)) / (float)camDt;
                    float omegaLen = cameraOmega.Length();
                    if (omegaLen > 12f)
                        cameraOmega *= 12f / omegaLen;
                }
            }
            _prevCamForward = forward;
            _prevCamRight = right;
            _prevCamUp = up;
            _prevSoftbodyTime = timeSeconds;
            _hasPrevCamBasis = true;

            // Step softbody decorations (e.g. garage_furry_dice.mol, curtains, fur) before Pass 0 so both meshes and shadows animate live.
            bool softbodyUpdated = false;
            if (_softbodyBindings.Count > 0)
            {
                softbodyUpdated = UpdateSoftbodyMeshes(timeSeconds, cameraOmega);
            }

            if (_skelAnimBindings.Count > 0)
            {
                UpdateBackdropAnimations(timeSeconds);
            }

            if (_spriteLightBindings.Count > 0)
            {
                UpdateSpriteLightFlicker(timeSeconds);
            }

            // Pass 0: Directional shadow map (globe + shadow-casting decorations).
            // Static casters are cached separately so a swaying softbody decoration only copies the
            // cached static depth buffer and re-rasterizes dynamic casters instead of the entire globe.
            bool hasShadowMap = _globeDraws.Count > 0 && _anyShadowReceivers;
            Matrix4x4 shadowViewProj = _lastShadowViewProj;
            bool hasDynamicCasters = _softbodyBindings.Count > 0;
            bool needStaticShadow = hasShadowMap && (
                _staticShadowDirty ||
                _shadowMapDirty ||
                !_lastHasShadowMap ||
                _lastShadowGlobeRadius != _globeRadius ||
                Vector3.DistanceSquared(sunWorld, _lastShadowSunWorld) > 1e-8f);
            bool needDynamicOnly = hasShadowMap && !needStaticShadow && hasDynamicCasters && softbodyUpdated;

            if (needStaticShadow || needDynamicOnly)
            {
                var lightUp = MathF.Abs(sunWorld.Y) > 0.9f ? Vector3.UnitZ : Vector3.UnitY;
                var lightView = Matrix4x4.CreateLookAt(sunWorld * 8.0f, Vector3.Zero, lightUp);
                float shadowExtent = _globeRadius + 1.35f;
                var lightProj = Matrix4x4.CreateOrthographic(shadowExtent * 2f, shadowExtent * 2f, 0.5f, 16.0f);
                shadowViewProj = lightView * lightProj;

                _context.PSSetShaderResource(12, null!);
                _context.RSSetViewport(0, 0, ShadowMapSize, ShadowMapSize);
                _context.RSSetState(_rsShadow);
                _context.OMSetDepthStencilState(_dsOpaque);
                _context.IASetInputLayout(_shadowLayout);
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _context.VSSetShader(_shadowVs);
                _context.PSSetShader(null!);
                _context.VSSetConstantBuffer(0, _shadowCb);

                if (needStaticShadow)
                {
                    if (hasDynamicCasters)
                    {
                        EnsureStaticShadowTarget();
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _staticShadowDsv!);
                        _context.ClearDepthStencilView(_staticShadowDsv!, DepthStencilClearFlags.Depth, 1.0f, 0);
                        DrawShadowList(_globeDraws, shadowViewProj);
                        DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: false);

                        _context.CopyResource(_shadowTex, _staticShadowTex!);
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                        DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: true);
                    }
                    else
                    {
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                        _context.ClearDepthStencilView(_shadowDsv, DepthStencilClearFlags.Depth, 1.0f, 0);
                        DrawShadowList(_globeDraws, shadowViewProj);
                        DrawShadowList(_decorDraws, shadowViewProj);
                    }
                }
                else
                {
                    _context.CopyResource(_shadowTex, _staticShadowTex!);
                    _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), _shadowDsv);
                    DrawShadowList(_decorDraws, shadowViewProj, dynamicFilter: true);
                }

                _lastShadowViewProj = shadowViewProj;
                _lastShadowSunWorld = sunWorld;
                _lastShadowGlobeRadius = _globeRadius;
                _lastHasShadowMap = true;
                _shadowMapDirty = false;
                _staticShadowDirty = false;
            }
            else if (!hasShadowMap)
            {
                _lastHasShadowMap = false;
            }

            var (bFogNear, bFogFar, bFogStr) = ComputeBackdropFogParams(_rawFogNear, _rawFogFar, _backdropScale, _hasCustomFog, _globalFogFactor);
            // Match SetLighting's short-range 2D fog guard: when globalFog is off and rawFogFar < 12,000
            // (e.g. Adria22-12-2002: 2059..3737), scaled bFogFar (~2-3 units) sits right in front of the
            // 56-unit backdrop shell and erases all buildings/trees into flat fog color.
            if (_hasCustomFog && _globalFogFactor <= 0.001f && _rawFogFar < 12000f)
            {
                if (bFogNear < 28f) bFogNear = 28f;
                if (bFogFar < bFogNear + 52f) bFogFar = bFogNear + 52f;
            }

            var frameData = new FrameConstants
            {
                ViewProj = Matrix4x4.Transpose(viewProj),
                CameraPos = new Vector4(posV, 1f),
                SunDir = new Vector4(sunWorld, 0f),
                SunColor = _sunColor,
                AmbientColor = _ambientColor,
                RimColor = _rimColor,
                RimColor2 = _rimColor2,
                FogColor = _fogColor,
                CamRight = new Vector4(right, _width),
                CamUp = new Vector4(up, _height),
                ShadowViewProj = Matrix4x4.Transpose(shadowViewProj),
                ShadowParams = new Vector4(hasShadowMap ? 1f : 0f, 1f / ShadowMapSize, 0.0022f, 0.72f),
                FogCcParams = _fogCcParams,
                AoShadowParams = _aoShadowParams,
                BackdropFog = new Vector4(bFogNear, bFogFar, bFogStr, _shaderSpriteLightCount)
            };
            WriteConstantBuffer(_frameCb, ref frameData);

            if (_shaderSpriteLightCount > 0 && _spriteLightCbDirty)
            {
                WriteConstantBuffer(_spriteLightCb, ref _spriteLightData);
                _spriteLightCbDirty = false;
            }

            _context.OMSetRenderTargets(_rtv, _dsv);
            _context.RSSetViewport(0, 0, _width, _height);
            // Clear to fully transparent so WPF gradient + starfield shine behind the 3D scene.
            _context.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));
            _context.ClearDepthStencilView(_dsv, DepthStencilClearFlags.Depth, 1.0f, 0);

            if (_drawBucketsDirty)
                RebuildDrawBuckets();

            Array.Clear(_boundSrvs);
            Array.Clear(_boundSamplers);
            _boundRs = null;
            _boundBlend = _blendAlpha;
            _boundPs = _mainPs;

            _context.IASetInputLayout(_mainLayout);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_mainVs);
            _context.PSSetShader(_mainPs);
            _context.VSSetConstantBuffer(0, _frameCb);
            _context.PSSetConstantBuffer(0, _frameCb);
            _context.VSSetConstantBuffer(1, _objectCb);
            _context.PSSetConstantBuffer(1, _objectCb);
            if (_shaderSpriteLightCount > 0)
                _context.PSSetConstantBuffer(2, _spriteLightCb);
            _context.PSSetSampler(0, _samplerWrap);
            _boundSamplers[0] = _samplerWrap;
            _context.PSSetSampler(1, _samplerClamp);
            _boundSamplers[1] = _samplerClamp;
            var stickerSamp = _stickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU;
            _context.PSSetSampler(2, stickerSamp);
            _boundSamplers[2] = stickerSamp;
            _context.PSSetSampler(4, _samplerShadow);
            _boundSamplers[4] = _samplerShadow;
            var shadowSrv = hasShadowMap ? _shadowSrv : null;
            _context.PSSetShaderResource(12, shadowSrv!);
            _boundSrvs[12] = shadowSrv;

            // Optional half-res blurred backdrop pass (matching real-game Pod Depth of Field).
            // Cached across frames whenever camera, lighting, viewport size, and backdrop animations are unchanged.
            bool hasBackdrop = _backdropOpaqueDraws.Count > 0 || _backdropOpaqueGlassDraws.Count > 0 || _backdropTransparentDraws.Count > 0;
            if (hasBackdrop && EnsureBackdropTargets())
            {
                // Evaluate the backdrop camera in _cameraLockedBasis space so orbiting, clicking, or
                // zooming the Earth never shifts or rotates the backdrop out of alignment.
                // Static .smh backdrops (e.g. Adria22-12-2002 env_tutorial_background.smh) use the exact
                // RSX Earth View camera; LBP2 .plan Pod rooms (Cosmos, Victoria's Lab, Eve's Asylum)
                // apply the RSX-verified Pod room alignment (un-rotating the -45° authored shell and
                // shifting left of room center facing the back wall).
                float bdNear = MathF.Max(0.001f, LbpEarthCameraNear * _backdropScale);
                float bdFar = MathF.Max(bdNear + 1.0f, LbpEarthCameraFar * _backdropScale);
                Vector3 bdPos;
                Matrix4x4 bdView;
                Matrix4x4 bdProj;
                if (_backdropIsPlanScene)
                {
                    var bdRot = Matrix4x4.CreateFromYawPitchRoll(
                        LbpPodBackdropYawDeg * (MathF.PI / 180f),
                        LbpPodBackdropPitchDeg * (MathF.PI / 180f),
                        0f);
                    var bdLocalPos = LbpPodBackdropCameraPos * _backdropScale;
                    var bdLocalFwd = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, bdRot));
                    var bdLocalUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, bdRot));
                    bdPos = Vector3.Transform(bdLocalPos, _cameraLockedBasis);
                    var bdFwd = Vector3.Normalize(Vector3.TransformNormal(bdLocalFwd, _cameraLockedBasis));
                    var bdUp = Vector3.Normalize(Vector3.TransformNormal(bdLocalUp, _cameraLockedBasis));
                    float bdFovY = 2f * MathF.Atan(MathF.Tan(LbpPodBackdropFovXRad * 0.5f) / aspect);
                    bdView = Matrix4x4.CreateLookAt(bdPos, bdPos + bdFwd, bdUp);
                    bdProj = Matrix4x4.CreatePerspectiveFieldOfView(bdFovY, aspect, bdNear, bdFar);
                }
                else
                {
                    var bdLocalPos = LbpEarthCameraPos * _backdropScale;
                    bdPos = Vector3.Transform(bdLocalPos, _cameraLockedBasis);
                    var bdUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, _cameraLockedBasis));
                    bdView = Matrix4x4.CreateLookAt(bdPos, Vector3.Zero, bdUp);
                    bdProj = Matrix4x4.CreatePerspectiveFieldOfView(LbpEarthCameraFovYRad, aspect, bdNear, bdFar);
                }
                var backdropViewProj = bdView * bdProj;

                bool needBackdropRender =
                    !_backdropBlurCacheValid ||
                    _backdropHasAnyAnimation ||
                    _lastBackdropViewProj != backdropViewProj ||
                    _lastBackdropBasis != _cameraLockedBasis;

                if (needBackdropRender)
                {
                    var bdFrame = frameData;
                    bdFrame.ViewProj = Matrix4x4.Transpose(backdropViewProj);
                    bdFrame.CameraPos = new Vector4(bdPos, 1f);
                    WriteConstantBuffer(_frameCb, ref bdFrame);

                    _context.OMSetRenderTargets(_backdropRtv!, _backdropDsv);
                    _context.RSSetViewport(0, 0, _backdropWidth, _backdropHeight);
                    _context.ClearRenderTargetView(_backdropRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.ClearDepthStencilView(_backdropDsv!, DepthStencilClearFlags.Depth, 1.0f, 0);

                    if (_backdropOpaqueDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsOpaque);
                        _context.OMSetBlendState(_blendAlpha);
                        DrawBucket(_backdropOpaqueDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);
                    }
                    if (_backdropOpaqueGlassDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsOpaque);
                        _context.OMSetBlendState(_blendAlpha);
                        DrawBucket(_backdropOpaqueGlassDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);
                    }
                    if (_backdropTransparentDraws.Count > 0)
                    {
                        _context.OMSetDepthStencilState(_dsReadOnly);
                        DrawBucket(_backdropTransparentDraws, _cameraLockedBasis, timeSeconds, transparentPass: true, refractBound: false);
                    }

                    // 2-pass separable 9-tap Gaussian blur (H -> V) at half-res.
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.RSSetState(_rsNoCull);
                    _context.IASetInputLayout(null!);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetShader(_blurPs);
                    _context.PSSetConstantBuffer(0, _blurCb);
                    _context.PSSetSampler(0, _samplerClamp);

                    float blurStepX = 2.0f / Math.Max(1, _backdropWidth);
                    float blurStepY = 2.0f / Math.Max(1, _backdropHeight);
                    var hStep = new Vector4(blurStepX, 0f, 0f, 0f);
                    WriteConstantBuffer(_blurCb, ref hStep);
                    _context.OMSetRenderTargets(_backdropBlurTempRtv!, null!);
                    _context.ClearRenderTargetView(_backdropBlurTempRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.PSSetShaderResource(0, _backdropSrv!);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);

                    var vStep = new Vector4(0f, blurStepY, 0f, 0f);
                    WriteConstantBuffer(_blurCb, ref vStep);
                    _context.OMSetRenderTargets(_backdropBlurRtv!, null!);
                    _context.ClearRenderTargetView(_backdropBlurRtv!, new Color4(0f, 0f, 0f, 0f));
                    _context.PSSetShaderResource(0, _backdropBlurTempSrv!);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);

                    WriteConstantBuffer(_frameCb, ref frameData);

                    _lastBackdropViewProj = backdropViewProj;
                    _lastBackdropBasis = _cameraLockedBasis;
                    _backdropBlurCacheValid = true;
                }
                else
                {
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.RSSetState(_rsNoCull);
                    _context.IASetInputLayout(null!);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetSampler(0, _samplerClamp);
                }

                // Composite blurred backdrop behind the razor-sharp foreground scene.
                _context.OMSetRenderTargets(_rtv, _dsv);
                _context.RSSetViewport(0, 0, _width, _height);
                _context.PSSetShader(_compositePs);
                _context.PSSetShaderResource(0, _backdropBlurSrv!);
                _context.Draw(3, 0);
                _context.PSSetShaderResource(0, null!);

                // Restore full main rendering pipeline state for foreground passes.
                Array.Clear(_boundSrvs);
                Array.Clear(_boundSamplers);
                _boundRs = null;
                _boundBlend = _blendAlpha;
                _boundPs = _mainPs;
                _context.IASetInputLayout(_mainLayout);
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _context.VSSetShader(_mainVs);
                _context.PSSetShader(_mainPs);
                _context.VSSetConstantBuffer(0, _frameCb);
                _context.PSSetConstantBuffer(0, _frameCb);
                _context.VSSetConstantBuffer(1, _objectCb);
                _context.PSSetConstantBuffer(1, _objectCb);
                if (_shaderSpriteLightCount > 0)
                    _context.PSSetConstantBuffer(2, _spriteLightCb);
                _context.PSSetSampler(0, _samplerWrap);
                _boundSamplers[0] = _samplerWrap;
                _context.PSSetSampler(1, _samplerClamp);
                _boundSamplers[1] = _samplerClamp;
                _context.PSSetSampler(2, stickerSamp);
                _boundSamplers[2] = stickerSamp;
                _context.PSSetSampler(4, _samplerShadow);
                _boundSamplers[4] = _samplerShadow;
                _context.PSSetShaderResource(12, shadowSrv!);
                _boundSrvs[12] = shadowSrv;
            }

            // Pass 1: Opaque non-glass geometry (pre-bucketed front-to-back for Early-Z / Hi-Z occlusion)
            _context.OMSetDepthStencilState(_dsOpaque);
            _context.OMSetBlendState(_blendAlpha);

            DrawBucket(_opaqueDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: false);

            // Capture opaque framebuffer (cbuf) before glass draws when any opaque/solid or transparent glass item is present.
            bool hasGlassPass = _hasGlassPass;
            bool refractBound = false;
            if (hasGlassPass)
            {
                EnsureRefractTarget();
            }
            if (hasGlassPass && _refractColorTex != null && _refractSrv != null)
            {
                _context.PSSetShaderResource(8, null!);
                if (_msaaSamples > 1)
                    _context.ResolveSubresource(_refractColorTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
                else
                    _context.CopyResource(_refractColorTex, _msaaColorTex);
                _context.OMSetRenderTargets(_rtv, _dsv);
                _context.PSSetShaderResource(8, _refractSrv);
                _boundSrvs[8] = _refractSrv;
                refractBound = true;
            }

            // Pass 1b: Opaque / solid GLASS geometry (depth-write ON, samples resolved cbuf per brdf.cg).
            if (_opaqueGlassDraws.Count > 0)
            {
                _context.OMSetDepthStencilState(_dsOpaque);
                if (!ReferenceEquals(_boundBlend, _blendAlpha))
                {
                    _context.OMSetBlendState(_blendAlpha);
                    _boundBlend = _blendAlpha;
                }
                DrawBucket(_opaqueGlassDraws, _cameraLockedBasis, timeSeconds, transparentPass: false, refractBound: refractBound);
            }

            // Pass 2: Transparent geometry (depth read-only)
            if (_transparentDraws.Count > 0)
            {
                _context.OMSetDepthStencilState(_dsReadOnly);
                DrawBucket(_transparentDraws, _cameraLockedBasis, timeSeconds, transparentPass: true, refractBound: refractBound);
            }
            if (!ReferenceEquals(_boundBlend, _blendAlpha))
            {
                _context.OMSetBlendState(_blendAlpha);
                _boundBlend = _blendAlpha;
            }

            // Pass 3: 3D Fresnel atmospheric scattering glow shells (additive, back-face rendered)
            _context.IASetInputLayout(_atmoLayout);
            _context.VSSetShader(_atmoVs);
            _context.PSSetShader(_atmoPs);
            _context.VSSetConstantBuffer(1, _atmoCb);
            _context.PSSetConstantBuffer(1, _atmoCb);
            _context.RSSetState(_rsFrontCull);
            _context.OMSetBlendState(_blendAdditive);
            _context.OMSetDepthStencilState(_dsReadOnly);

            DrawAtmosphereShell(Vector3.Zero, _globeRadius * 1.15f, _atmoColor, intensity: 0.62f, falloff: 3.4f, sunBias: 0.48f, innerFade: 0.16f);
            if (_hasMoon)
            {
                var moonWorldCenter = Vector3.Transform(_moonCenter, _cameraLockedBasis);
                DrawAtmosphereShell(moonWorldCenter, _moonRadius * 1.11f, new Vector3(0.68f, 0.78f, 0.96f), intensity: 0.24f, falloff: 4.0f, sunBias: 0.55f, innerFade: 0.18f);
            }

            // Unbind SRVs before resolving
            _context.PSSetShaderResource(0, null!);
            _context.PSSetShaderResource(1, null!);
            _context.PSSetShaderResource(2, null!);
            _context.PSSetShaderResource(3, null!);
            _context.PSSetShaderResource(4, null!);
            _context.PSSetShaderResource(5, null!);
            _context.PSSetShaderResource(6, null!);
            _context.PSSetShaderResource(7, null!);
            _context.PSSetShaderResource(8, null!);
            _context.PSSetShaderResource(9, null!);
            _context.PSSetShaderResource(10, null!);
            _context.PSSetShaderResource(11, null!);
            _context.PSSetShaderResource(12, null!);
            _context.PSSetShaderResource(13, null!);
            _context.PSSetShaderResource(14, null!);

            if (_msaaSamples > 1)
                _context.ResolveSubresource(_sharedResolveTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
            else
                _context.CopyResource(_sharedResolveTex, _msaaColorTex);

            _context.Flush();

            _d3dImage.Lock();
            try
            {
                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _width, _height));
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }

        private void DrawAtmosphereShell(Vector3 center, float radius, Vector3 color, float intensity, float falloff, float sunBias, float innerFade)
        {
            var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(center);
            var cb = new AtmoConstants
            {
                World = Matrix4x4.Transpose(world),
                AtmoColor = new Vector4(color, intensity),
                AtmoParams = new Vector4(falloff, sunBias, innerFade, 0f)
            };
            WriteConstantBuffer(_atmoCb, ref cb);

            uint stride = (uint)Marshal.SizeOf<Vertex>();
            _context.IASetVertexBuffer(0, _atmoSphereMesh.VertexBuffer, stride);
            _context.IASetIndexBuffer(_atmoSphereMesh.IndexBuffer, Format.R32_UInt, 0);
            _context.DrawIndexed((uint)_atmoSphereMesh.IndexCount, 0, 0);
        }

        private unsafe bool UpdateSoftbodyMeshes(double timeSeconds, Vector3 cameraOmega)
        {
            bool anyUpdated = false;
            bool hasMotion = cameraOmega.LengthSquared() > 1e-8f;
            for (int b = 0; b < _softbodyBindings.Count; b++)
            {
                var binding = _softbodyBindings[b];
                var inertialKickWorld = hasMotion
                    ? Vector3.Cross(cameraOmega, binding.LocalWorld.Translation)
                    : Vector3.Zero;
                if (!binding.Solver.Step(timeSeconds, binding.LocalWorld, inertialKickWorld))
                    continue;
                anyUpdated = true;
                var simPos = binding.Solver.Positions;
                var bendWeights = binding.Solver.BendWeights;
                var fullRot = binding.Solver.Rotation;

                for (int t = 0; t < binding.Targets.Count; t++)
                {
                    var (mesh, srcIndices) = binding.Targets[t];
                    if (!mesh.IsDynamic || mesh.CpuVertices == null) continue;

                    var verts = mesh.CpuVertices;
                    var restNormals = mesh.RestNormals;
                    int count = Math.Min(verts.Length, srcIndices.Length);
                    for (int i = 0; i < count; i++)
                    {
                        int si = srcIndices[i];
                        if ((uint)si < (uint)simPos.Length)
                        {
                            var p = simPos[si];
                            verts[i].Position = p;
                            mesh.CpuPositions[i] = p;
                            if (restNormals != null && (uint)si < (uint)bendWeights.Length)
                            {
                                float w = bendWeights[si];
                                if (w <= 0f)
                                    verts[i].Normal = restNormals[i];
                                else if (w >= 0.999f)
                                    verts[i].Normal = Vector3.Transform(restNormals[i], fullRot);
                                else
                                    verts[i].Normal = Vector3.Transform(restNormals[i], System.Numerics.Quaternion.Slerp(System.Numerics.Quaternion.Identity, fullRot, w));
                            }
                        }
                    }

                    if (restNormals == null)
                        ComputeFallbackNormals(verts, mesh.CpuIndices);

                    var mapped = _context.Map(mesh.VertexBuffer, MapMode.WriteDiscard);
                    try
                    {
                        fixed (Vertex* src = verts)
                        {
                            long bytes = (long)verts.Length * Marshal.SizeOf<Vertex>();
                            Buffer.MemoryCopy(src, (void*)mapped.DataPointer, bytes, bytes);
                        }
                    }
                    finally
                    {
                        _context.Unmap(mesh.VertexBuffer);
                    }
                }
            }
            return anyUpdated;
        }

        private unsafe void UpdateBackdropAnimations(double timeSeconds)
        {
            for (int b = 0; b < _skelAnimBindings.Count; b++)
            {
                var binding = _skelAnimBindings[b];
                var info = binding.AnimInfo;
                var skinMatrices = binding.SkinMatrices;
                if (!info.Animation.EvaluateSkinMatrices(
                        binding.Bones,
                        skinMatrices,
                        timeSeconds,
                        binding.PrecomputedSkinPoses,
                        binding.PrecomputedInvSkinPoses,
                        binding.ScratchGlobals,
                        binding.ScratchComputed,
                        info.AnimPos,
                        info.AnimSpeed,
                        info.AnimLoop,
                        info.LoopStart,
                        info.LoopEnd))
                {
                    continue;
                }

                for (int t = 0; t < binding.Targets.Count; t++)
                {
                    var target = binding.Targets[t];
                    var mesh = target.Mesh;
                    var verts = mesh.CpuVertices;
                    if (!mesh.IsDynamic || verts == null) continue;

                    var restPos = target.RestPositions;
                    var restNorm = target.RestNormals;
                    var restTan = target.RestTangents;
                    var j0 = target.J0;
                    var j1 = target.J1;
                    var j2 = target.J2;
                    var j3 = target.J3;
                    var ws = target.Weights;
                    int count = Math.Min(verts.Length, restPos.Length);

                    for (int i = 0; i < count; i++)
                    {
                        var w = ws[i];
                        Vector3 p, n, tv;
                        if (w.X >= 0.999f)
                        {
                            var m = skinMatrices[j0[i]];
                            p = Vector3.Transform(restPos[i], m);
                            n = Vector3.TransformNormal(restNorm[i], m);
                            tv = Vector3.TransformNormal(new Vector3(restTan[i].X, restTan[i].Y, restTan[i].Z), m);
                        }
                        else
                        {
                            var m0 = skinMatrices[j0[i]];
                            var m1 = skinMatrices[j1[i]];
                            var m2 = skinMatrices[j2[i]];
                            var m3 = skinMatrices[j3[i]];
                            var rp = restPos[i];
                            var rn = restNorm[i];
                            var rt = new Vector3(restTan[i].X, restTan[i].Y, restTan[i].Z);

                            p = Vector3.Transform(rp, m0) * w.X
                              + Vector3.Transform(rp, m1) * w.Y
                              + Vector3.Transform(rp, m2) * w.Z
                              + Vector3.Transform(rp, m3) * w.W;
                            n = Vector3.TransformNormal(rn, m0) * w.X
                              + Vector3.TransformNormal(rn, m1) * w.Y
                              + Vector3.TransformNormal(rn, m2) * w.Z
                              + Vector3.TransformNormal(rn, m3) * w.W;
                            tv = Vector3.TransformNormal(rt, m0) * w.X
                               + Vector3.TransformNormal(rt, m1) * w.Y
                               + Vector3.TransformNormal(rt, m2) * w.Z
                               + Vector3.TransformNormal(rt, m3) * w.W;
                        }

                        if (n.LengthSquared() > 1e-10f) n = Vector3.Normalize(n);
                        if (tv.LengthSquared() > 1e-10f) tv = Vector3.Normalize(tv);
                        verts[i].Position = p;
                        verts[i].Normal = n;
                        verts[i].Tangent = new Vector4(tv.X, tv.Y, tv.Z, restTan[i].W);
                    }

                    var mapped = _context.Map(mesh.VertexBuffer, MapMode.WriteDiscard);
                    try
                    {
                        fixed (Vertex* src = verts)
                        {
                            long bytes = (long)verts.Length * Marshal.SizeOf<Vertex>();
                            Buffer.MemoryCopy(src, (void*)mapped.DataPointer, bytes, bytes);
                        }
                    }
                    finally
                    {
                        _context.Unmap(mesh.VertexBuffer);
                    }
                }
            }
        }


        private void DrawShadowList(List<DrawItem> items, Matrix4x4 shadowViewProj, bool? dynamicFilter = null)
        {
            uint stride = (uint)Marshal.SizeOf<Vertex>();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (dynamicFilter.HasValue && item.Mesh.IsDynamic != dynamicFilter.Value)
                    continue;
                // Skip explicit ShadowType.NEVER (1), hasShadow == false, ShadowCastMode.OFF (0), and additive/transparent rays.
                if (!item.HasShadow || item.CastShadows == 1 || item.MaterialShadowCastMode == 0 || item.IsAdditive || item.IsTransparent)
                    continue;

                var cb = new ShadowConstants
                {
                    WorldViewProj = Matrix4x4.Transpose(item.LocalWorld * shadowViewProj)
                };
                WriteConstantBuffer(_shadowCb, ref cb);
                _context.IASetVertexBuffer(0, item.Mesh.VertexBuffer, stride);
                _context.IASetIndexBuffer(item.Mesh.IndexBuffer, Format.R32_UInt, 0);
                _context.DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            }
        }

        private void RebuildDrawBuckets()
        {
            _opaqueDraws.Clear();
            _opaqueGlassDraws.Clear();
            _transparentDraws.Clear();
            _backdropOpaqueDraws.Clear();
            _backdropOpaqueGlassDraws.Clear();
            _backdropTransparentDraws.Clear();
            bool anyGlass = false;

            void AddOpaque(List<DrawItem> list, bool camLocked)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (!item.IsTransparent && !item.IsGlass)
                        _opaqueDraws.Add(new BucketedDraw(item, camLocked));
                }
            }

            void AddGlassAndTransparent(List<DrawItem> list, bool camLocked, bool includeTransparent)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (item.IsGlass) anyGlass = true;
                    if (!item.IsTransparent && item.IsGlass)
                        _opaqueGlassDraws.Add(new BucketedDraw(item, camLocked));
                    else if (includeTransparent && item.IsTransparent)
                        _transparentDraws.Add(new BucketedDraw(item, camLocked));
                }
            }

            // Opaque non-glass: front-to-back across groups for Early-Z / Hi-Z occlusion
            AddOpaque(_badgeDraws, false);
            AddOpaque(_polaroidDraws, false);
            AddOpaque(_decorDraws, false);
            AddOpaque(_globeDraws, false);
            AddOpaque(_moonDecorDraws, true);
            AddOpaque(_moonDraws, true);

            // Opaque glass & transparent: preserve back-to-front draw order
            AddGlassAndTransparent(_moonDraws, true, true);
            AddGlassAndTransparent(_moonDecorDraws, true, true);
            AddGlassAndTransparent(_globeDraws, false, true);
            AddGlassAndTransparent(_decorDraws, false, true);
            AddGlassAndTransparent(_polaroidDraws, false, false);
            AddGlassAndTransparent(_badgeDraws, false, false);

            // Separate backdrop buckets so they can be blurred softly behind the sharp foreground.
            for (int i = 0; i < _backdropDraws.Count; i++)
            {
                var item = _backdropDraws[i];
                if (!item.IsTransparent && !item.IsGlass)
                    _backdropOpaqueDraws.Add(new BucketedDraw(item, true));
                else if (!item.IsTransparent && item.IsGlass)
                    _backdropOpaqueGlassDraws.Add(new BucketedDraw(item, true));
                else if (item.IsTransparent)
                    _backdropTransparentDraws.Add(new BucketedDraw(item, true));
            }

            _hasGlassPass = anyGlass;
            _drawBucketsDirty = false;
        }

        private void SetSrvIfChanged(int slot, ID3D11ShaderResourceView? srv)
        {
            if (ReferenceEquals(_boundSrvs[slot], srv)) return;
            _boundSrvs[slot] = srv;
            _context.PSSetShaderResource((uint)slot, srv!);
        }

        private void SetSamplerIfChanged(int slot, ID3D11SamplerState sampler)
        {
            if (ReferenceEquals(_boundSamplers[slot], sampler)) return;
            _boundSamplers[slot] = sampler;
            _context.PSSetSampler((uint)slot, sampler);
        }

        private void DrawBucket(List<BucketedDraw> bucket, Matrix4x4 cameraBasis, double timeSeconds, bool transparentPass, bool refractBound = false)
        {
            uint stride = (uint)Marshal.SizeOf<Vertex>();

            for (int i = 0; i < bucket.Count; i++)
            {
                var entry = bucket[i];
                var item = entry.Item;
                var parentWorld = entry.CameraLocked ? cameraBasis : Matrix4x4.Identity;

                Matrix4x4 worldTranspose;
                Matrix4x4 normalTranspose;
                if (item.HasCachedMatrices && (!entry.CameraLocked || item.CachedParentWorld == parentWorld))
                {
                    worldTranspose = item.CachedWorldTranspose;
                    normalTranspose = item.CachedNormalTranspose;
                }
                else
                {
                    var world = entry.CameraLocked ? item.LocalWorld * parentWorld : item.LocalWorld;
                    Matrix4x4.Invert(world, out var invWorld);
                    worldTranspose = Matrix4x4.Transpose(world);
                    normalTranspose = invWorld; // Transpose(Transpose(invWorld)) == invWorld (HLSL column-major normal matrix)
                    item.CachedParentWorld = parentWorld;
                    item.CachedWorldTranspose = worldTranspose;
                    item.CachedNormalTranspose = normalTranspose;
                    item.HasCachedMatrices = true;
                }

                var baseCol = item.BaseColor;
                var uvXform = item.UvTransform;
                var opUvXform = item.OpacityUvTransform;
                var normUvXform = item.NormalUvTransform;
                var norm2UvXform = item.Normal2UvTransform;
                var emUvXform = item.EmissiveUvTransform;
                var emMaskUvXform = item.EmissiveMaskUvTransform;
                var diff2UvXform = item.Diffuse2UvTransform;
                var uvShear = item.UvShear;
                var diff2UvShear = item.Diffuse2UvShear;
                var opUvShear = item.OpacityUvShear;
                var normUvShear = item.NormalUvShear;
                var norm2UvShear = item.Normal2UvShear;
                var emUvShear = item.EmissiveUvShear;
                var emMaskUvShear = item.EmissiveMaskUvShear;
                var emissive = item.EmissiveColor;
                var emissiveTexTint = item.EmissiveTexTint;

                if (item.MaterialData != null && item.MaterialData.HasAnimation)
                {
                    bool hasRealEmissiveAnim = false;
                    if (item.MaterialData.HasEmissiveUvAnimation && item.EmissiveTex != null)
                    {
                        var emSample = item.MaterialData.SampleEmissiveUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (emSample.HasUv)
                        {
                            emUvXform = new Vector4(emSample.M00, emSample.M11, emSample.OffsetX, emSample.OffsetY);
                            emUvShear = new Vector2(emSample.M01, emSample.M10);
                            hasRealEmissiveAnim = true;
                        }
                    }
                    if (item.MaterialData.HasEmissiveMaskUvAnimation && item.EmissiveMaskTex != null)
                    {
                        var emMaskSample = item.MaterialData.SampleEmissiveMaskUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (emMaskSample.HasUv)
                        {
                            emMaskUvXform = new Vector4(emMaskSample.M00, emMaskSample.M11, emMaskSample.OffsetX, emMaskSample.OffsetY);
                            emMaskUvShear = new Vector2(emMaskSample.M01, emMaskSample.M10);
                            hasRealEmissiveAnim = true;
                        }
                    }
                    if (!hasRealEmissiveAnim && item.MaterialData.HasEmissiveMaskAnimation && item.EmissiveTex != null && item.EmissiveMaskTex == null)
                    {
                        float pulse = 0.20f + 0.80f * (0.5f + 0.5f * MathF.Sin((float)(timeSeconds * 2.2)));
                        emissiveTexTint *= pulse;
                    }
                    var sample = item.MaterialData.SampleUvTransform(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (sample.HasUv)
                    {
                        uvXform = new Vector4(sample.ScaleX, sample.ScaleY, sample.OffsetX, sample.OffsetY);
                        uvShear = new Vector2(sample.ShearXY, sample.ShearYX);
                    }
                    var opSample = item.MaterialData.SampleOpacityUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (opSample.HasUv)
                    {
                        opUvXform = new Vector4(opSample.M00, opSample.M11, opSample.OffsetX, opSample.OffsetY);
                        opUvShear = new Vector2(opSample.M01, opSample.M10);
                    }
                    var normSample = item.MaterialData.SampleNormalUvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                    if (normSample.HasUv)
                    {
                        normUvXform = new Vector4(normSample.M00, normSample.M11, normSample.OffsetX, normSample.OffsetY);
                        normUvShear = new Vector2(normSample.M01, normSample.M10);
                    }
                    if (item.MaterialData.HasNormal2UvAnimation && item.Normal2Tex != null)
                    {
                        var norm2Sample = item.MaterialData.SampleNormal2UvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (norm2Sample.HasUv)
                        {
                            norm2UvXform = new Vector4(norm2Sample.M00, norm2Sample.M11, norm2Sample.OffsetX, norm2Sample.OffsetY);
                            norm2UvShear = new Vector2(norm2Sample.M01, norm2Sample.M10);
                        }
                    }
                    if (item.MaterialData.HasDiffuse2UvAnimation)
                    {
                        var d2Sample = item.MaterialData.SampleDiffuse2UvAffine(timeSeconds, item.OverrideUvScaleX, item.OverrideUvScaleY);
                        if (d2Sample.HasUv)
                        {
                            diff2UvXform = new Vector4(d2Sample.M00, d2Sample.M11, d2Sample.OffsetX, d2Sample.OffsetY);
                            diff2UvShear = new Vector2(d2Sample.M01, d2Sample.M10);
                        }
                    }
                    if (sample.HasColor)
                    {
                        var animRgb = new Vector3(sample.ColorR / 255f, sample.ColorG / 255f, sample.ColorB / 255f);
                        if (item.MaterialData.IsDiffuseColorAnimated && !item.MaterialData.IsEmissiveColorAnimated)
                        {
                            baseCol = new Vector4(baseCol.X * animRgb.X, baseCol.Y * animRgb.Y, baseCol.Z * animRgb.Z, baseCol.W);
                        }
                        else if (item.MaterialData.IsEmissiveColorAnimated && item.EmissiveTex != null)
                        {
                            // Modulate the emissive texture instead of adding a flat color wash over black LED backgrounds.
                            var animLin = new Vector3(
                                MathF.Pow(animRgb.X, 2.2f),
                                MathF.Pow(animRgb.Y, 2.2f),
                                MathF.Pow(animRgb.Z, 2.2f));
                            emissiveTexTint *= animLin;
                        }
                        else
                        {
                            emissive = new Vector4(animRgb, 0.85f);
                        }
                    }
                }

                bool bindEarthSticker = item.AllowStickerOverlay && _stickerAtlasTex != null;
                bool bindMoonSticker = item.IsMoon && _moonStickerAtlasTex != null;
                bool bindSticker = bindEarthSticker || bindMoonSticker;
                bool skipSecondaryUvChannel = item.AllowStickerOverlay || item.IsMoon;
                float additiveFlag = item.IsSmokyAdditive ? 3f : (item.IsAdditive ? (item.IgnoreAlphaForAdditive ? 2f : 1f) : 0f);

                var cb = new ObjectConstants
                {
                    World = worldTranspose,
                    NormalMatrix = normalTranspose,
                    BaseColor = baseCol,
                    EmissiveColor = emissive,
                    UvTransform = uvXform,
                    MatParams = new Vector4(item.BumpLevel, item.SpecPower, item.SpecIntensity, item.AlphaTestLevel),
                    MatFlags = new Vector4(
                        item.DiffuseTex != null ? 1f : 0f,
                        item.NormalTex != null ? 1f : 0f,
                        item.SpecularTex != null ? 1f : 0f,
                        bindSticker ? 1f : 0f),
                    MatFlags2 = new Vector4(
                        item.OpacityTex != null ? 1f : 0f,
                        item.EmissiveTex != null ? 1f : 0f,
                        item.IsUnlit ? 1f : 0f,
                        item.ReflectiveSheen),
                    FresnelParams = new Vector4(item.FresnelPower, item.FresnelMult, item.FresnelOffset, item.IsAlphaClip ? 1f : 0f),
                    ExtraParams = new Vector4(item.UseSeamlessBlend ? 1f : 0f, item.SurfaceSoftness, item.IsGlass ? 1f : 0f, additiveFlag),
                    OpacityUvTransform = opUvXform,
                    ExtraParams2 = new Vector4(
                        item.ReflectTex != null ? 1f : 0f,
                        item.UseDiffuseAlpha ? 1f : 0f,
                        item.AlphaMode,
                        (!skipSecondaryUvChannel && item.DiffuseUvChannel == 1) ? 1f : 0f),
                    SpecularColor = new Vector4(item.SpecularColor, item.ReflectMixWeight),
                    ExtraParams3 = new Vector4(
                        item.OpacityChannel,
                        item.HasConstSpecular ? 1f : 0f,
                        item.Diffuse2Tex != null ? 1f : 0f,
                        (!skipSecondaryUvChannel && item.Diffuse2UvChannel == 1) ? 1f : 0f),
                    Diffuse2UvTransform = diff2UvXform,
                    EmissiveTexTint = new Vector4(emissiveTexTint, item.EmissiveMultiplyDiffuse2 ? 1f : 0f),
                    NormalUvTransform = normUvXform,
                    St7Params = item.St7Params,
                    UvShear = new Vector4(uvShear, diff2UvShear.X, diff2UvShear.Y),
                    OpNormShear = new Vector4(opUvShear, normUvShear.X, normUvShear.Y),
                    RefractLightmap = new Vector4(
                        item.RefractiveIndex,
                        item.ReflectionBlurBias,
                        item.LightmapTex != null ? 1f : 0f,
                        (refractBound && item.IsGlass) ? 1f : 0f),
                    ExtraBrdf = new Vector4(
                        item.ToonRampTex != null ? 1f : 0f,
                        item.AnisoTex != null ? 1f : 0f,
                        item.ReceiveShadows ? 1f : 0f,
                        item.ReceiveSun ? 1f : 0f),
                    EmissiveUvTransform = emUvXform,
                    EmissiveParams = new Vector4(
                        emUvShear.X,
                        emUvShear.Y,
                        (!skipSecondaryUvChannel && item.EmissiveUvChannel == 1) ? 1f : 0f,
                        item.EmissiveMaskTex != null ? 1f : 0f),
                    EmissiveMaskUvTransform = emMaskUvXform,
                    EmissiveMaskParams = new Vector4(
                        emMaskUvShear.X,
                        emMaskUvShear.Y,
                        (!skipSecondaryUvChannel && item.EmissiveMaskUvChannel == 1) ? 1f : 0f,
                        item.IsBackdrop ? 1f : 0f),
                    Normal2UvTransform = norm2UvXform,
                    Normal2Params = new Vector4(
                        norm2UvShear.X,
                        norm2UvShear.Y,
                        (!skipSecondaryUvChannel && item.Normal2UvChannel == 1) ? 1f : 0f,
                        item.Normal2Tex != null ? 1f : 0f),
                    BrdfFlags = new Vector4(
                        item.MatReceiveShadows ? 1f : 0f,
                        item.ReceiveSpriteLights ? 1f : 0f,
                        0f,
                        0f),
                    ReflectTint = new Vector4(item.ReflectTint, 1f),
                    EmissiveFresnel = item.EmissiveFresnel
                };
                WriteConstantBuffer(_objectCb, ref cb);

                if (transparentPass)
                {
                    var desiredBlend = (item.IsAdditive && !item.IsSmokyAdditive) ? _blendAdditive : _blendAlpha;
                    if (!ReferenceEquals(_boundBlend, desiredBlend))
                    {
                        _boundBlend = desiredBlend;
                        _context.OMSetBlendState(desiredBlend);
                    }
                }

                bool useAdditiveShader = item.IsAdditive && !item.IsAlphaClip;
                bool useUnlitShader = item.IsUnlit && !item.IsAdditive && !item.IsAlphaClip;
                var desiredPs = useAdditiveShader ? _additivePs : (useUnlitShader ? _unlitPs : _mainPs);
                if (!ReferenceEquals(_boundPs, desiredPs))
                {
                    _boundPs = desiredPs;
                    _context.PSSetShader(desiredPs);
                }

                bool softFilter = item.SurfaceSoftness > 0.3f;
                SetSamplerIfChanged(0, GetOrCreateSampler(item.AddressU, item.AddressV, softFilter));
                if (!useUnlitShader || item.OpacityTex != null)
                    SetSamplerIfChanged(3, GetOrCreateSampler(item.OpacityAddressU, item.OpacityAddressV, softFilter));
                if (!useUnlitShader)
                {
                    SetSamplerIfChanged(5, GetOrCreateSampler(item.EmissiveAddressU, item.EmissiveAddressV, softFilter));
                    SetSamplerIfChanged(6, GetOrCreateSampler(item.EmissiveMaskAddressU, item.EmissiveMaskAddressV, softFilter));
                    if (!useUnlitShader && !useAdditiveShader)
                        SetSamplerIfChanged(7, GetOrCreateSampler(item.Normal2AddressU, item.Normal2AddressV, softFilter));
                }
                var desiredRs = item.IsTwoSided ? _rsNoCull : _rsBackCull;
                if (!ReferenceEquals(_boundRs, desiredRs))
                {
                    _boundRs = desiredRs;
                    _context.RSSetState(desiredRs);
                }
                SetSrvIfChanged(0, item.DiffuseTex?.Srv);
                SetSrvIfChanged(4, item.OpacityTex?.Srv);
                SetSrvIfChanged(7, item.Diffuse2Tex?.Srv);
                if (!useUnlitShader)
                {
                    SetSrvIfChanged(5, item.EmissiveTex?.Srv);
                    SetSrvIfChanged(13, item.EmissiveMaskTex?.Srv);
                    if (!useAdditiveShader)
                    {
                        SetSrvIfChanged(1, item.NormalTex?.Srv);
                        SetSrvIfChanged(2, item.SpecularTex?.Srv);
                        SetSrvIfChanged(3, bindEarthSticker ? _stickerAtlasTex!.Srv : (bindMoonSticker ? _moonStickerAtlasTex!.Srv : null));
                        if (bindMoonSticker)
                            SetSamplerIfChanged(2, _moonStickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU);
                        else if (bindEarthSticker)
                            SetSamplerIfChanged(2, _stickerAtlasIsMultiTile ? _samplerSticker : _samplerStickerWrapU);
                        SetSrvIfChanged(6, item.ReflectTex?.Srv);
                        SetSrvIfChanged(9, item.LightmapTex?.Srv);
                        SetSrvIfChanged(10, item.ToonRampTex?.Srv);
                        SetSrvIfChanged(11, item.AnisoTex?.Srv);
                        SetSrvIfChanged(14, item.Normal2Tex?.Srv);
                    }
                }

                _context.IASetVertexBuffer(0, item.Mesh.VertexBuffer, stride);
                _context.IASetIndexBuffer(item.Mesh.IndexBuffer, Format.R32_UInt, 0);
                _context.DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            }
        }

        private ID3D11SamplerState GetOrCreateSampler(TextureAddressMode u, TextureAddressMode v, bool softFilter)
        {
            var key = (u, v, softFilter);
            if (_samplerCache.TryGetValue(key, out var cached))
                return cached;

            var sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                MaxAnisotropy = softFilter ? 2u : 8u,
                MipLODBias = softFilter ? 0.55f : 0f,
                AddressU = u,
                AddressV = v,
                AddressW = TextureAddressMode.Wrap,
                MaxLOD = float.MaxValue
            });
            _samplerCache[key] = sampler;
            return sampler;
        }

        private static TextureAddressMode MapWrapMode(LbpTextureWrap wrap) => wrap switch
        {
            LbpTextureWrap.Mirror => TextureAddressMode.Mirror,
            LbpTextureWrap.ClampToEdge or LbpTextureWrap.Clamp => TextureAddressMode.Clamp,
            LbpTextureWrap.Border => TextureAddressMode.Border,
            LbpTextureWrap.MirrorOnceClampToEdge or LbpTextureWrap.MirrorOnceBorder or LbpTextureWrap.MirrorOnceClamp => TextureAddressMode.MirrorOnce,
            _ => TextureAddressMode.Wrap
        };

        /// <summary>
        /// Fast edge-discontinuity check for BGRA32 textures. Returns true when opposite borders
        /// jump significantly more than adjacent interior pixels (indicating a non-seamless tile).
        /// </summary>
    }
}
