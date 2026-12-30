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
    /// GPU linear-light decal/sticker atlas baking for Earth and Moon.
    /// </summary>
    internal sealed partial class EarthD3D11Renderer
    {
        public void SetStickerOverlay(BitmapSource? stickerAtlas)
        {
            _stickerAtlasTex?.Dispose();
            _stickerAtlasTex = stickerAtlas != null ? CreateTextureFromBitmap(stickerAtlas) : null;
        }

        public void SetStickerOverlay(byte[]? premulSrgbBgra, int width, int height)
        {
            _stickerAtlasTex?.Dispose();
            _stickerAtlasTex = (premulSrgbBgra != null && width > 0 && height > 0)
                ? CreateTextureFromBgra(premulSrgbBgra, width, height)
                : null;
        }

        public int SetStickerOverlayFromDecals(
            IReadOnlyList<PlanetDecalInfo>? decals,
            IReadOnlyDictionary<string, DecodedStickerImage>? stickerCache,
            System.Windows.Rect? uvBounds)
        {
            _stickerAtlasTex?.Dispose();
            if (decals == null || decals.Count == 0 || stickerCache == null || stickerCache.Count == 0)
            {
                _stickerAtlasTex = null;
                return 0;
            }
            int size = uvBounds is { IsEmpty: false } sb && (sb.Width > 1.5 || sb.Height > 1.5) ? 2048 : 1024;
            _stickerAtlasTex = BakeStickerAtlasGpu(size, size, decals, stickerCache, uvBounds, out int applied);
            return applied;
        }

        public void SetMoonStickerOverlay(BitmapSource? stickerAtlas)
        {
            _moonStickerAtlasTex?.Dispose();
            _moonStickerAtlasTex = stickerAtlas != null ? CreateTextureFromBitmap(stickerAtlas) : null;
        }

        public void SetMoonStickerOverlay(byte[]? premulSrgbBgra, int width, int height)
        {
            _moonStickerAtlasTex?.Dispose();
            _moonStickerAtlasTex = (premulSrgbBgra != null && width > 0 && height > 0)
                ? CreateTextureFromBgra(premulSrgbBgra, width, height)
                : null;
        }

        public int SetMoonStickerOverlayFromDecals(
            IReadOnlyList<PlanetDecalInfo>? decals,
            IReadOnlyDictionary<string, DecodedStickerImage>? stickerCache,
            System.Windows.Rect? uvBounds)
        {
            _moonStickerAtlasTex?.Dispose();
            if (decals == null || decals.Count == 0 || stickerCache == null || stickerCache.Count == 0)
            {
                _moonStickerAtlasTex = null;
                return 0;
            }
            int size = uvBounds is { IsEmpty: false } sb && (sb.Width > 1.5 || sb.Height > 1.5) ? 2048 : 1024;
            _moonStickerAtlasTex = BakeStickerAtlasGpu(size, size, decals, stickerCache, uvBounds, out int applied);
            return applied;
        }

        /// <summary>
        /// Bakes planet/moon decals directly on the GPU (matching cwlib-gl's DecalBaker.java):
        /// composites BCn/BGRA sticker quads in linear light space onto a transient RGBA16F target
        /// with wrap-around, then resolves to a premultiplied sRGB B8G8R8A8_UNorm atlas with mipmaps.
        /// </summary>
        private GpuTexture? BakeStickerAtlasGpu(
            int width,
            int height,
            IReadOnlyList<PlanetDecalInfo> decals,
            IReadOnlyDictionary<string, DecodedStickerImage> stickerCache,
            System.Windows.Rect? uvBounds,
            out int appliedCount)
        {
            appliedCount = 0;
            if (_disposed || decals.Count == 0) return null;

            bool isMultiTileBounds = uvBounds is { IsEmpty: false } b &&
                                     b.Width > 1e-4 && b.Height > 1e-4 &&
                                     (b.Left < -0.01 || b.Top < -0.01 || b.Right > 1.01 || b.Bottom > 1.01);
            bool clampV = isMultiTileBounds || uvBounds.HasValue;

            // Upload each unique sticker texture referenced by this decal list once (directly BCn if compressed).
            var localTextures = new Dictionary<string, GpuTexture>(StringComparer.OrdinalIgnoreCase);
            var ownedTempTextures = new List<GpuTexture>();
            var verts = new List<DecalVertex>(decals.Count * 8);
            var indices = new List<int>(decals.Count * 12);
            var drawCmds = new List<(GpuTexture Tex, int FirstIndex, int IndexCount, Vector4 Tint)>(decals.Count);

            try
            {
                foreach (var d in decals)
                {
                    string key = d.TextureRef.DisplayKey;
                    if (!localTextures.TryGetValue(key, out var gpuTex))
                    {
                        if (!stickerCache.TryGetValue(key, out var img) || img.Width <= 0 || img.Height <= 0)
                            continue;
                        gpuTex = img.Compressed != null
                            ? CreateTextureFromCompressed(img.Compressed)
                            : CreateTextureFromBgra(img.BgraPixels, img.Width, img.Height);
                        localTextures[key] = gpuTex;
                        ownedTempTextures.Add(gpuTex);
                    }

                    double xVecU = d.XVecU;
                    double xVecV = d.XVecV;
                    double yVecU = d.YVecU;
                    double yVecV = d.YVecV;
                    double centerU, centerV;
                    if (isMultiTileBounds)
                    {
                        var bounds = uvBounds!.Value;
                        double invW = 1.0 / bounds.Width;
                        double invH = 1.0 / bounds.Height;
                        centerU = (d.U - bounds.Left) * invW;
                        centerV = (d.V - bounds.Top) * invH;
                        xVecU *= invW;
                        xVecV *= invH;
                        yVecU *= invW;
                        yVecV *= invH;
                    }
                    else
                    {
                        centerU = ((d.U % 1.0) + 1.0) % 1.0;
                        centerV = clampV ? d.V : (((d.V % 1.0) + 1.0) % 1.0);
                    }

                    double det = xVecU * yVecV - yVecU * xVecV;
                    if (Math.Abs(det) < 1e-10) continue;

                    float halfSpanU = (float)(Math.Abs(xVecU) + Math.Abs(yVecU));
                    float halfSpanV = (float)(Math.Abs(xVecV) + Math.Abs(yVecV));
                    float cu = (float)centerU;
                    float cv = (float)centerV;
                    float xu = (float)xVecU, xv = (float)xVecV;
                    float yu = (float)yVecU, yv = (float)yVecV;

                    int minDu = 0, maxDu = 0;
                    int minDv = 0, maxDv = 0;
                    if (isMultiTileBounds)
                    {
                        if (cu + halfSpanU < 0f || cu - halfSpanU > 1f || cv + halfSpanV < 0f || cv - halfSpanV > 1f)
                            continue;
                    }
                    else
                    {
                        if (cu - halfSpanU < 0f) maxDu = 1;
                        if (cu + halfSpanU > 1f) minDu = -1;
                        if (!clampV)
                        {
                            if (cv - halfSpanV < 0f) maxDv = 1;
                            if (cv + halfSpanV > 1f) minDv = -1;
                        }
                        else if (cv + halfSpanV < 0f || cv - halfSpanV > 1f)
                        {
                            continue;
                        }
                    }

                    int firstIdx = indices.Count;
                    for (int dv = minDv; dv <= maxDv; dv++)
                    {
                        for (int du = minDu; du <= maxDu; du++)
                        {
                            float ox = cu + du;
                            float oy = cv + dv;
                            int baseV = verts.Count;
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox - xu - yu, oy - xv - yv), TexUv = new Vector2(0f, 0f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox + xu - yu, oy + xv - yv), TexUv = new Vector2(1f, 0f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox + xu + yu, oy + xv + yv), TexUv = new Vector2(1f, 1f) });
                            verts.Add(new DecalVertex { PosUv = new Vector2(ox - xu + yu, oy - xv + yv), TexUv = new Vector2(0f, 1f) });
                            indices.Add(baseV + 0); indices.Add(baseV + 1); indices.Add(baseV + 2);
                            indices.Add(baseV + 0); indices.Add(baseV + 2); indices.Add(baseV + 3);
                        }
                    }

                    PlanetTextureCompositor.ComputeTintMultipliers(d.ColorRgb565, out float tr, out float tg, out float tb);
                    float scorch = d.ScorchMark ? 0.58f : 1f;
                    drawCmds.Add((gpuTex, firstIdx, indices.Count - firstIdx, new Vector4(tr * scorch, tg * scorch, tb * scorch, 1f)));
                    appliedCount++;
                }

                if (drawCmds.Count == 0 || verts.Count == 0)
                    return null;

                using var vb = _device.CreateBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verts), BindFlags.VertexBuffer);
                using var ib = _device.CreateBuffer(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(indices), BindFlags.IndexBuffer);

                using var linearTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R16G16B16A16_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
                });
                using var linearRtv = _device.CreateRenderTargetView(linearTex);
                using var linearSrv = _device.CreateShaderResourceView(linearTex);

                var atlasTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 0,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    MiscFlags = ResourceOptionFlags.GenerateMips
                });
                var atlasRtv = _device.CreateRenderTargetView(atlasTex);
                var atlasSrv = _device.CreateShaderResourceView(atlasTex);

                try
                {
                    // Pass 1: Composite all decals in linear light space (premultiplied source-over).
                    _context.OMSetRenderTargets(linearRtv, null!);
                    _context.RSSetViewport(0, 0, width, height);
                    _context.ClearRenderTargetView(linearRtv, new Color4(0f, 0f, 0f, 0f));
                    _context.RSSetState(_rsNoCull);
                    _context.OMSetDepthStencilState(_dsDisabled);
                    _context.OMSetBlendState(_blendAlpha);
                    _context.IASetInputLayout(_decalLayout);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.IASetVertexBuffer(0, vb, (uint)Marshal.SizeOf<DecalVertex>());
                    _context.IASetIndexBuffer(ib, Format.R32_UInt, 0);
                    _context.VSSetShader(_decalVs);
                    _context.PSSetShader(_decalPs);
                    _context.PSSetConstantBuffer(0, _decalCb);
                    _context.PSSetSampler(0, _samplerClamp);

                    ID3D11ShaderResourceView? lastSrv = null;
                    for (int i = 0; i < drawCmds.Count; i++)
                    {
                        var cmd = drawCmds[i];
                        var tint = cmd.Tint;
                        WriteConstantBuffer(_decalCb, ref tint);
                        if (!ReferenceEquals(lastSrv, cmd.Tex.Srv))
                        {
                            lastSrv = cmd.Tex.Srv;
                            _context.PSSetShaderResource(0, cmd.Tex.Srv);
                        }
                        _context.DrawIndexed((uint)cmd.IndexCount, (uint)cmd.FirstIndex, 0);
                    }
                    _context.PSSetShaderResource(0, null!);

                    // Pass 2: Convert premultiplied linear -> premultiplied sRGB B8G8R8A8_UNorm + full mip chain.
                    _context.OMSetRenderTargets(atlasRtv, null!);
                    _context.ClearRenderTargetView(atlasRtv, new Color4(0f, 0f, 0f, 0f));
                    _context.OMSetBlendState(null!);
                    _context.IASetInputLayout(null!);
                    _context.VSSetShader(_blurVs);
                    _context.PSSetShader(_decalResolvePs);
                    _context.PSSetShaderResource(0, linearSrv);
                    _context.Draw(3, 0);
                    _context.PSSetShaderResource(0, null!);
                    _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), null!);

                    _context.GenerateMips(atlasSrv);
                    return new GpuTexture { Texture = atlasTex, Srv = atlasSrv };
                }
                catch
                {
                    atlasSrv.Dispose();
                    atlasTex.Dispose();
                    throw;
                }
                finally
                {
                    atlasRtv.Dispose();
                }
            }
            finally
            {
                foreach (var t in ownedTempTextures) t.Dispose();
            }
        }

    }
}
