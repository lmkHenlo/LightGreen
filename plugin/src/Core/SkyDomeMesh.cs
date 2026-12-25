using System;
using System.Collections.Generic;
using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>Raw mesh arrays for the inward-facing 2D equirectangular sky sphere (testable offline).</summary>
    internal sealed class SkyDomeData
    {
        internal Vector3[] Vertices;
        internal Vector2[] Uvs;
        internal int[] Triangles;
    }

    /// <summary>
    /// Pure-C# inward-facing equirectangular sphere generator, fog-safe radius and fog-horizon harmonization, and
    /// preset stepping for LightGreen's custom 2D skylines (<c>BepInEx/config/LightGreen.skies/</c>).
    /// </summary>
    internal static class SkyDomeMesh
    {
        internal const string OffMode = "Off";
        internal const int MaxImageDimension = 16384;
        internal const long MaxImagePixels = 16384L * 8192L;

        /// <summary>Reads image dimensions from PNG IHDR or JPEG SOF0-SOF3 headers without decoding pixel data.</summary>
        internal static bool TryReadImageSize(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (bytes == null || bytes.Length < 10) return false;

            // PNG signature (8 bytes) + IHDR chunk length (4) + "IHDR" (4) + width (4) + height (4) = 24 bytes.
            if (bytes.Length >= 24 &&
                bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A &&
                bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
            {
                uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
                uint h = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
                if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;
                width = (int)w;
                height = (int)h;
                return true;
            }

            // JPEG SOI (FF D8) followed by marker segments until SOF0..SOF3 (C0..C3).
            if (bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                int i = 2;
                while (i + 1 < bytes.Length)
                {
                    if (bytes[i] != 0xFF)
                    {
                        i++;
                        continue;
                    }
                    while (i < bytes.Length && bytes[i] == 0xFF) i++;
                    if (i >= bytes.Length) return false;
                    byte marker = bytes[i++];
                    if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8)) continue;
                    if (marker == 0xD9 || marker == 0xDA) return false;   // EOI or SOS before SOF
                    if (i + 1 >= bytes.Length) return false;
                    int segLen = (bytes[i] << 8) | bytes[i + 1];
                    if (segLen < 2 || i + segLen > bytes.Length) return false;
                    if (marker >= 0xC0 && marker <= 0xC3)
                    {
                        if (segLen < 7) return false;
                        height = (bytes[i + 3] << 8) | bytes[i + 4];
                        width = (bytes[i + 5] << 8) | bytes[i + 6];
                        return width > 0 && height > 0;
                    }
                    i += segLen;
                }
            }

            return false;
        }

        /// <summary>True when parsed dimensions fit safely within both LightGreen's cap and the GPU's max texture size.</summary>
        internal static bool IsSafeImageSize(int width, int height, int gpuMaxTextureSize = MaxImageDimension)
        {
            if (width <= 0 || height <= 0) return false;
            int maxDim = gpuMaxTextureSize > 0 ? Math.Min(MaxImageDimension, gpuMaxTextureSize) : MaxImageDimension;
            if (width > maxDim || height > maxDim) return false;
            return (long)width * height <= MaxImagePixels;
        }

        /// <summary>
        /// Guards against transient OOM spikes (~1.3–1.8 GB for 16K PNG/JPG via GDI+ + managed RGB24 LOH buffer) on
        /// 8–16 GB systems: images up to 8K (~100 MB raw) always decode off-thread, while larger panoramas (e.g. 16K)
        /// require at least 20 GB system RAM (or unknown 0 MB) and otherwise fall back to lower-RAM Unity decoding.
        /// </summary>
        internal static bool CanUseOffThreadDecode(int width, int height, int systemMemoryMb)
        {
            if (width <= 0 || height <= 0) return false;
            long rawBytes = (long)width * height * 3L;
            if (rawBytes <= 128L * 1024 * 1024) return true;
            return systemMemoryMb <= 0 || systemMemoryMb >= 20000;
        }

        /// <summary>Unit direction on the unrotated sky sphere corresponding to equirectangular (u, v).</summary>
        internal static Vector3 DirectionAtUv(float u, float v)
        {
            float phi = u * Mathf.PI * 2f;
            float theta = (v - 0.5f) * Mathf.PI;
            float cosT = Mathf.Cos(theta);
            return new Vector3(Mathf.Sin(phi) * cosT, Mathf.Sin(theta), Mathf.Cos(phi) * cosT);
        }

        /// <summary>
        /// Keeps the camera-centered sky dome strictly inside linear fog start (0% fog washout) and safely beyond the
        /// camera's near clip plane. In VR, prefers a larger radius so stereo parallax is negligible.
        /// </summary>
        internal static float SafeDomeRadius(float fogStart, float nearClip, bool vr)
        {
            float minR = Mathf.Max(nearClip * 4f, vr ? 12f : 5f);
            float maxR = Mathf.Max(minR, 45f);
            if (fogStart <= 0.5f) return minR;
            return Mathf.Clamp(fogStart * 0.75f, minR, maxR);
        }

        /// <summary>
        /// Places the sky dome near the camera's far clip plane (98%, capped at 4,000 m) for rendering after opaque
        /// geometry with <c>ZTest LEqual</c> so hardware Early-Z/Hi-Z rejects occluded world pixels while staying
        /// comfortably inside the clip frustum.
        /// </summary>
        internal static float FarDomeRadius(float farClip, float nearClip)
        {
            float safeNear = (!float.IsNaN(nearClip) && !float.IsInfinity(nearClip) && nearClip > 0f)
                ? nearClip * 2f
                : 1f;
            if (float.IsNaN(farClip) || float.IsInfinity(farClip) || farClip <= 0f)
                return Mathf.Max(safeNear, 500f);
            float r = Mathf.Min(farClip * 0.98f, 4000f);
            return Mathf.Max(safeNear, r);
        }

        /// <summary>
        /// Computes distance-haze fog colour from the hole's stock fog and the active sky horizon. Preserves stock biome
        /// fog on <c>HoleDefault</c>, while dimming bright daytime stock fog and letting time-of-day overrides converge
        /// cleanly toward darker twilight and night skies so distant silhouettes don't glow like midday cutouts.
        /// </summary>
        internal static Color HarmonizeFogColor(
            Color stockFog, Color horizon, float biomeBlend, float timeBlend, float sunWeight, float haze, float lightScale)
        {
            Color scaled = new Color(stockFog.r * lightScale, stockFog.g * lightScale, stockFog.b * lightScale, stockFog.a);
            float dimWeight = Mathf.Clamp01(sunWeight) * Mathf.Clamp01(haze);
            if (dimWeight > 0.001f)
            {
                float stockLum = scaled.grayscale;
                float horLum = horizon.grayscale;
                if (stockLum > 0.01f && horLum < stockLum)
                {
                    float dim = Mathf.Lerp(1f, Mathf.Clamp(horLum / stockLum, 0.12f, 1f), dimWeight);
                    scaled = new Color(scaled.r * dim, scaled.g * dim, scaled.b * dim, scaled.a);
                }
            }
            float baseBlend = (biomeBlend + timeBlend) * 0.5f;
            float colorBlend = Mathf.Clamp01(Mathf.Max(baseBlend, timeBlend) * haze);
            return Color.Lerp(scaled, horizon, colorBlend);
        }

        /// <summary>
        /// Steps across <c>[Off, ...skyNames]</c>, wrapping cleanly in either direction. Returns <see cref="OffMode"/>
        /// when no custom skylines are installed.
        /// </summary>
        internal static string StepName(string current, IReadOnlyList<string> skyNames, int dir)
        {
            int count = skyNames != null ? skyNames.Count : 0;
            if (count == 0) return OffMode;
            int total = count + 1; // Off + skyNames
            int idx = 0;
            if (!string.IsNullOrWhiteSpace(current) &&
                !string.Equals(current.Trim(), OffMode, StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = current.Trim();
                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(skyNames[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i + 1;
                        break;
                    }
                }
            }

            int step = dir < 0 ? -1 : 1;
            int next = (idx + step + total) % total;
            return next == 0 ? OffMode : skyNames[next - 1];
        }

        /// <summary>True for 4:1 upper-sky-hemisphere textures (e.g. 16384x4096), false for standard 2:1 full-sphere panoramas.</summary>
        internal static bool IsHemisphereTexture(int width, int height) => height > 0 && width >= height * 3;

        /// <summary>
        /// Builds a unit-radius equirectangular UV sphere wound inward so standard <c>Cull Back</c> renders its
        /// interior cleanly from the camera at the origin, running left-to-right (unmirrored) as the player turns right.
        /// When <paramref name="hemisphere"/> is true, maps the full texture height (v = 0..1) across the upper sky
        /// hemisphere (horizon to zenith) and mirrors smoothly below the horizon.
        /// </summary>
        internal static SkyDomeData BuildSphereData(int lonSegments = 64, int latSegments = 32, bool hemisphere = false)
        {
            lonSegments = Math.Max(8, lonSegments);
            latSegments = Math.Max(4, latSegments);
            if ((latSegments & 1) != 0) latSegments++; // keep an exact vertex ring on the horizon (t = 0.5)
            int cols = lonSegments + 1;
            int rows = latSegments + 1;

            var verts = new Vector3[cols * rows];
            var uvs = new Vector2[cols * rows];
            var tris = new int[lonSegments * latSegments * 6];

            int vi = 0;
            for (int y = 0; y <= latSegments; y++)
            {
                float t = y / (float)latSegments;
                float v = hemisphere ? Mathf.Abs(t - 0.5f) * 2f : t;
                for (int x = 0; x <= lonSegments; x++)
                {
                    float u = x / (float)lonSegments;
                    verts[vi] = DirectionAtUv(u, t);
                    uvs[vi] = new Vector2(u, v);
                    vi++;
                }
            }

            int ti = 0;
            for (int y = 0; y < latSegments; y++)
            {
                for (int x = 0; x < lonSegments; x++)
                {
                    int i00 = y * cols + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + cols;
                    int i11 = i01 + 1;

                    // Triangle 1: (i00, i10, i11) verified inward-facing (cross(e1, e2) dot -center > 0).
                    AddInwardTri(tris, ref ti, verts, i00, i10, i11);
                    AddInwardTri(tris, ref ti, verts, i00, i11, i01);
                }
            }

            return new SkyDomeData { Vertices = verts, Uvs = uvs, Triangles = tris };
        }

        internal static Mesh CreateUnityMesh(int lonSegments = 64, int latSegments = 32, bool hemisphere = false)
        {
            SkyDomeData data = BuildSphereData(lonSegments, latSegments, hemisphere);
            var mesh = new Mesh
            {
                name = hemisphere ? "LightGreen 2D Sky Dome (Hemisphere)" : "LightGreen 2D Sky Dome (Full)",
                hideFlags = HideFlags.DontSave,
                vertices = data.Vertices,
                uv = data.Uvs,
                triangles = data.Triangles,
            };
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void AddInwardTri(int[] tris, ref int ti, Vector3[] verts, int a, int b, int c)
        {
            Vector3 ab = verts[b] - verts[a];
            Vector3 ac = verts[c] - verts[a];
            Vector3 cross = Vector3.Cross(ab, ac);
            Vector3 center = verts[a] + verts[b] + verts[c];
            if (Vector3.Dot(cross, center) > 0f)
            {
                tris[ti++] = a;
                tris[ti++] = c;
                tris[ti++] = b;
            }
            else
            {
                tris[ti++] = a;
                tris[ti++] = b;
                tris[ti++] = c;
            }
        }
    }
}
