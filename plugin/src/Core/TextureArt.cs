using System;
using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>
    /// Turns pictures drawn in code (RGBA floats, 0 to 1, row by row: <see cref="FlakeArt"/>, <see cref="RainArt"/>)
    /// into textures, for the weather's particles. One place for the conversion and the texture's settings.
    /// </summary>
    internal static class TextureArt
    {
        /// <summary>0-1 to 0-255, rounded; NaN gives 0.</summary>
        internal static byte ToByte(float v) => v > 0f ? (v < 1f ? (byte)Mathf.RoundToInt(v * 255f) : (byte)255) : (byte)0;

        /// <summary>RGBA floats as pixels.</summary>
        internal static Color32[] ToPixels(float[] rgba)
        {
            var pixels = new Color32[rgba.Length / 4];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(ToByte(rgba[i * 4]), ToByte(rgba[i * 4 + 1]), ToByte(rgba[i * 4 + 2]), ToByte(rgba[i * 4 + 3]));
            return pixels;
        }

        /// <summary>
        /// Maps a locked <see cref="System.Drawing.Imaging.BitmapData"/> row index <paramref name="y"/> to the
        /// top-down <c>srcRowIndex</c> expected by <see cref="CopyBgr24RowToRgb24Flipped"/>, handling both positive
        /// (top-down) and negative (bottom-up DIB) strides while rejecting invalid stride magnitudes smaller than
        /// <paramref name="rowBytes"/>.
        /// </summary>
        internal static bool TryMapBgr24SourceRow(int y, int height, long stride, int rowBytes, out int srcRowIndex)
        {
            srcRowIndex = 0;
            if (height <= 0 || rowBytes <= 0 || y < 0 || y >= height || stride == long.MinValue) return false;
            if (Math.Abs(stride) < rowBytes) return false;
            srcRowIndex = stride < 0 ? (height - 1 - y) : y;
            return true;
        }

        /// <summary>True when a throttled GPU resource retry cooldown has elapsed.</summary>
        internal static bool ShouldRetryAfterCooldown(float now, float nextRetryTime) => now >= nextRetryTime;

        /// <summary>
        /// True when <c>EffectLights.ApplyCartLens</c> needs to touch Unity material/MPB state (activation, deactivation,
        /// brake state transition, GPU device reset invalidating cached RenderTextures, or a cart still bound to an
        /// older RT generation rebuilt by an earlier cart). Returns <c>false</c> on steady-state frames so no redundant
        /// native calls run per cart.
        /// </summary>
        internal static bool ShouldApplyCartLens(
            bool active, bool wasOverridden, bool wasBraking, bool braking, bool lensTargetsReady,
            int cartLensGeneration = 0, int currentLensGeneration = 0)
        {
            if (!active) return wasOverridden;
            return !wasOverridden || wasBraking != braking || !lensTargetsReady || cartLensGeneration != currentLensGeneration;
        }

        /// <summary>
        /// Computes a skybox material colour in local C# memory following <c>SkyLook</c>'s exact modifier sequence
        /// (Preset Blend → Overcast Grey → Snow Tint → Mist Tint → Optional Extra Tint such as CityGlow or MoonGlow),
        /// avoiding intermediate GPU material writes and native readbacks.
        /// </summary>
        internal static Color ApplySkyColorModifiers(
            Color stock, Color target, float blend,
            float greyAmount,
            Color snowColor, float snowWeight,
            Color mistColor, float mistWeight,
            Color extraTint, float extraWeight)
        {
            Color c = blend > 0f ? Color.Lerp(stock, target, blend) : stock;
            c.a = stock.a;
            if (greyAmount > 0f)
            {
                float g = c.grayscale * 0.9f;
                c = Color.Lerp(c, new Color(g, g, g, c.a), greyAmount);
            }
            if (snowWeight > 0f)
            {
                c = Color.Lerp(c, snowColor, snowWeight);
                c.a = stock.a;
            }
            if (mistWeight > 0f)
            {
                c = Color.Lerp(c, mistColor, mistWeight);
                c.a = stock.a;
            }
            if (extraWeight > 0f)
            {
                c = Color.Lerp(c, extraTint, extraWeight);
                c.a = stock.a;
            }
            return c;
        }

        /// <summary>Multiplies RGB channels by <paramref name="scale"/> while preserving alpha.</summary>
        internal static Color ScaleRgb(Color c, float scale) =>
            new Color(c.r * scale, c.g * scale, c.b * scale, c.a);

        /// <summary>
        /// Converts one top-down BGR24 scanline (ignoring any stride padding beyond <c>width * 3</c>) into the
        /// corresponding vertically flipped bottom-up RGB24 row inside <paramref name="dstRgb24"/> for Unity's
        /// <see cref="TextureFormat.RGB24"/> layout.
        /// </summary>
        internal static void CopyBgr24RowToRgb24Flipped(byte[] bgrRow, int width, int srcRowIndex, int height, byte[] dstRgb24)
        {
            if (bgrRow == null) throw new ArgumentNullException(nameof(bgrRow));
            if (dstRgb24 == null) throw new ArgumentNullException(nameof(dstRgb24));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (srcRowIndex < 0 || srcRowIndex >= height) throw new ArgumentOutOfRangeException(nameof(srcRowIndex));

            int rowBytes = checked(width * 3);
            if (bgrRow.Length < rowBytes)
                throw new ArgumentException("Source BGR24 row buffer is smaller than width * 3.", nameof(bgrRow));

            int dstOffset = checked((height - 1 - srcRowIndex) * rowBytes);
            if (dstRgb24.Length - dstOffset < rowBytes)
                throw new ArgumentException("Destination RGB24 buffer is too small for the target row.", nameof(dstRgb24));

            for (int s = 0, d = dstOffset; s < rowBytes; s += 3, d += 3)
            {
                dstRgb24[d] = bgrRow[s + 2];
                dstRgb24[d + 1] = bgrRow[s + 1];
                dstRgb24[d + 2] = bgrRow[s];
            }
        }

        /// <summary>Exact UV-island pixel bounds on Golf_Cart_01's 512×512 emissive atlas for both rear taillight lenses.</summary>
        internal const int CartLensAtlasSize = 512;
        internal const int CartLensMinX = 439;
        internal const int CartLensMaxX = 463;
        internal const int CartLensMinY = 399;
        internal const int CartLensMaxY = 424;
        internal const int CartLensWidth = CartLensMaxX - CartLensMinX + 1;
        internal const int CartLensHeight = CartLensMaxY - CartLensMinY + 1;

        /// <summary>
        /// Builds the 25×26 linear HDR premultiplied-alpha lens patch for the golf cart rear taillights (<paramref name="braking"/>
        /// false) or brake/reverse lights (<paramref name="braking"/> true), in bottom-up Unity texture row order. RGB holds
        /// <c>lensHdr * mask</c> and alpha holds <c>mask</c> so GPU <c>Blend One OneMinusSrcAlpha</c> composites cleanly over the
        /// cart's blitted emissive atlas.
        /// </summary>
        internal static Color[] BuildCartLensPatch(bool braking)
        {
            const float uCenter = 0.8805f, uHalf = 0.0195f;
            const float vCenter = 0.8035f, vHalf = 0.0215f;
            Color outer = braking ? new Color(4.2f, 0.35f, 0.12f, 1f) : new Color(0.95f, 0.045f, 0.015f, 1f);
            Color coreColor = braking ? new Color(8.5f, 1.85f, 0.72f, 1f) : new Color(1.85f, 0.22f, 0.05f, 1f);

            var pixels = new Color[CartLensWidth * CartLensHeight];
            for (int py = 0; py < CartLensHeight; py++)
            {
                int y = CartLensMinY + py;
                float v = (y + 0.5f) / CartLensAtlasSize;
                float ny = (v - vCenter) / vHalf;
                float nyAbs = Mathf.Abs(ny);
                float ny4 = nyAbs * nyAbs;
                ny4 *= ny4;
                int row = py * CartLensWidth;

                for (int px = 0; px < CartLensWidth; px++)
                {
                    int x = CartLensMinX + px;
                    float u = (x + 0.5f) / CartLensAtlasSize;
                    float nx = (u - uCenter) / uHalf;
                    float nxAbs = Mathf.Abs(nx);
                    float nx4 = nxAbs * nxAbs;
                    nx4 *= nx4;
                    float box = Mathf.Pow(nx4 + ny4, 0.25f);
                    float mask = 1f - Mathf.SmoothStep(0.72f, 1.0f, box);
                    if (mask <= 0f)
                    {
                        pixels[row + px] = new Color(0f, 0f, 0f, 0f);
                        continue;
                    }

                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float core = Mathf.Clamp01(1f - r * 0.85f);
                    core *= core;

                    Color c = Color.Lerp(outer, coreColor, core) * mask;
                    pixels[row + px] = new Color(c.r, c.g, c.b, mask);
                }
            }
            return pixels;
        }

        /// <summary>
        /// Computes sRGB CRT-glass backdrop (<paramref name="bg"/>), glowing icon (<paramref name="icon"/>), HDR
        /// <paramref name="energy"/>, and <paramref name="pixelization"/> for the checkpoint screen shader
        /// (<c>_Color_A</c>, <c>_Color_B</c>, <c>_Energy</c>, <c>_Pixelization_Factor</c>). Places the screen backdrop
        /// in a controlled HDR bloom band (keeping the vanilla green/red glow halo without clipping to white) while
        /// keeping the icon brightly luminous so <c>↻</c> and <c>X</c> stay legible in both daylight and night.
        /// </summary>
        internal static void CheckpointScreenLook(
            bool active, float darkness,
            out Color bg, out Color icon, out float energy, out float pixelization)
        {
            float d = Mathf.Clamp01(darkness);
            energy = Mathf.Lerp(3.6f, 3.1f, d);
            pixelization = 40f;
            if (active)
            {
                bg = Color.Lerp(
                    new Color(0.09f, 0.68f, 0.25f, 1f),
                    new Color(0.08f, 0.62f, 0.22f, 1f),
                    d);
                icon = new Color(0.98f, 1.00f, 0.92f, 1f);
            }
            else
            {
                bg = Color.Lerp(
                    new Color(0.74f, 0.13f, 0.07f, 1f),
                    new Color(0.68f, 0.11f, 0.06f, 1f),
                    d);
                icon = new Color(1.00f, 0.90f, 0.88f, 1f);
            }
        }

        /// <summary>
        /// A square texture of the picture, with mipmaps so it stays smooth far away, clamped at its edges, kept out of
        /// scenes and saves, and no longer readable from script once uploaded (its pixels leave main memory).
        /// </summary>
        internal static Texture2D Make(string name, float[] rgba, int size)
        {
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true)
            {
                name = name, hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear,
            };
            texture.SetPixels32(ToPixels(rgba));
            texture.Apply(true, true);
            return texture;
        }
    }
}
