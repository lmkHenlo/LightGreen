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
