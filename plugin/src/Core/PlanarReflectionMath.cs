using System;
using System.Collections.Generic;
using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>Resolved planar reflection quality settings and RenderTexture dimensions.</summary>
    internal struct PlanarQualitySpec
    {
        internal bool Enabled;
        internal int Downscale;
        internal int MaxPlanarGroups;
        internal bool RenderShadows;
        internal int Width;
        internal int Height;
    }

    /// <summary>One live water reflection plane evaluated for elevation clustering and slice assignment.</summary>
    internal struct PlaneCandidate
    {
        internal float Height;
        internal Vector3 BoundsCenter;
        internal Vector3 BoundsSize;
        internal bool Visible;

        internal PlaneCandidate(float height, Vector3 boundsCenter, Vector3 boundsSize, bool visible)
        {
            Height = height;
            BoundsCenter = boundsCenter;
            BoundsSize = boundsSize;
            Visible = visible;
        }
    }

    /// <summary>One assigned mirrored planar reflection camera slot and its target slice in <c>_SSPRTexResult</c>.</summary>
    internal struct PlanarSlot
    {
        internal int SliceIndex;
        internal float Height;
    }

    /// <summary>Projection and render decision after preflighting oblique/base culling parameters.</summary>
    internal enum PlanarProjectionAction
    {
        SkipRender,
        UseBase,
        UseOblique,
    }

    /// <summary>
    /// Pure reflection matrix, oblique clip-plane, elevation clustering, slice partitioning, and water reflection
    /// fade rules kept free of Unity scene/URP state so every edge case is verified offline in <c>tests/Tests.cs</c>.
    /// </summary>
    internal static class PlanarReflectionMath
    {
        internal const int TotalSlices = 32;
        internal const float DefaultElevationTolerance = 0.25f;
        internal const float DefaultClipOffset = 0.05f;
        internal const float MinObliqueHeightClearance = 0.05f;
        internal const float MaxReflectionFade = 0.90f;
        internal const float TunedPlanarFade = 0.55f;

        private struct ElevationGroup
        {
            internal float Height;
            internal float BestArea;
            internal float TotalScore;
            internal int AssignedSlice;
        }

        private static readonly List<ElevationGroup> Groups = new List<ElevationGroup>(16);
        private static readonly List<int> GroupOrder = new List<int>(16);
        private static int[] _planeGroupMap = Array.Empty<int>();

        /// <summary>
        /// Resolves <c>WaterReflectionQuality</c> (<c>0=Off</c>, <c>1=Low</c>, <c>2=Medium</c>, <c>3=High</c>) and
        /// VR safety into concrete planar reflection parameters, matching <c>ScreenSpacePlanarReflections</c>'s
        /// ceil-rounded texture size formula <c>(dim + downscale - 1) / downscale</c>.
        /// </summary>
        internal static PlanarQualitySpec ResolveQuality(
            int qualityTier, bool vr, int screenWidth, int screenHeight, int maxTextureSize = 16384)
        {
            int maxDim = Math.Max(1, maxTextureSize);
            if (vr || qualityTier <= 0)
            {
                return new PlanarQualitySpec
                {
                    Enabled = false,
                    Downscale = 0,
                    MaxPlanarGroups = 0,
                    RenderShadows = false,
                    Width = 0,
                    Height = 0,
                };
            }

            int downscale;
            int maxPlanes;
            bool shadows;
            if (qualityTier == 1)
            {
                downscale = 4;
                maxPlanes = 1;
                shadows = false;
            }
            else if (qualityTier == 2)
            {
                downscale = 2;
                maxPlanes = 2;
                shadows = false;
            }
            else
            {
                downscale = 1;
                maxPlanes = 2;
                shadows = true;
            }

            int safeW = Math.Max(1, screenWidth);
            int safeH = Math.Max(1, screenHeight);
            int rtW = Math.Min(maxDim, Math.Max(1, (safeW + downscale - 1) / downscale));
            int rtH = Math.Min(maxDim, Math.Max(1, (safeH + downscale - 1) / downscale));

            return new PlanarQualitySpec
            {
                Enabled = true,
                Downscale = downscale,
                MaxPlanarGroups = maxPlanes,
                RenderShadows = shadows,
                Width = rtW,
                Height = rtH,
            };
        }

        /// <summary>
        /// Exact horizontal reflection matrix across <c>y = planeY</c>: involution (<c>R^2 = I</c>), determinant
        /// <c>-1</c>, leaves points on <c>y = planeY</c> fixed.
        /// </summary>
        internal static Matrix4x4 BuildHorizontalReflectionMatrix(float planeY)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.m11 = -1f;
            m.m13 = 2f * planeY;
            return m;
        }

        /// <summary>Mirrors a world-space position across <c>y = planeY</c>.</summary>
        internal static Vector3 MirrorPosition(Vector3 camPos, float planeY) =>
            new Vector3(camPos.x, 2f * planeY - camPos.y, camPos.z);

        /// <summary>
        /// Computes proper upright (<c>det = +1</c>) camera forward/up axes matching a horizontal mirror across
        /// <c>y = planeY</c>: pitches <paramref name="forward"/> upward (<c>(fx, -fy, fz)</c>) while keeping
        /// <paramref name="up"/> in the upright hemisphere (<c>(-ux, +uy, -uz)</c>) so <c>right = (rx, -ry, rz)</c>
        /// without a 180-degree camera roll.
        /// </summary>
        internal static bool TryGetMirroredAxes(Vector3 forward, Vector3 up, out Vector3 reflForward, out Vector3 reflUp)
        {
            reflForward = new Vector3(forward.x, -forward.y, forward.z);
            reflUp = new Vector3(-up.x, up.y, -up.z);
            float fLenSq = reflForward.sqrMagnitude;
            float uLenSq = reflUp.sqrMagnitude;
            if (fLenSq < 1e-8f || uLenSq < 1e-8f ||
                float.IsNaN(fLenSq) || float.IsInfinity(fLenSq) ||
                float.IsNaN(uLenSq) || float.IsInfinity(uLenSq))
            {
                reflForward = Vector3.forward;
                reflUp = Vector3.up;
                return false;
            }
            reflForward /= Mathf.Sqrt(fLenSq);
            reflUp /= Mathf.Sqrt(uLenSq);
            if (Vector3.Cross(reflUp, reflForward).sqrMagnitude < 1e-8f)
            {
                reflForward = Vector3.forward;
                reflUp = Vector3.up;
                return false;
            }
            return true;
        }

        /// <summary>
        /// True when LightGreen should keep ownership of its self-allocated <c>_SSPRTexResult</c> after a graphics
        /// settings apply (in-game SSR remained <c>Off</c> and <c>ScreenSpacePlanarReflections</c> still holds the
        /// same RenderTexture reference).
        /// </summary>
        internal static bool ShouldRetainOwnedResultRt(bool ssprExists, bool ssprEnabled, bool sameRenderTextureReference) =>
            ssprExists && !ssprEnabled && sameRenderTextureReference;

        /// <summary>
        /// True when <c>ScreenSpacePlanarReflections.UpdateQuality()</c> just overwrote <c>downscale</c> (only occurs
        /// when in-game SSR is enabled), so LightGreen's previous downscale override flag can be cleared.
        /// </summary>
        internal static bool ShouldClearDownscaleOverride(bool ssprExists, bool ssprEnabled) =>
            ssprExists && ssprEnabled;

        /// <summary>
        /// Computes the camera-space oblique near-clip plane <c>(nx, ny, nz, d)</c> for <c>y &gt;= planeY - clipOffset</c>.
        /// Returns <c>false</c> when the camera is below or within <see cref="MinObliqueHeightClearance"/> of the water
        /// surface, or if the transformed plane is degenerate/non-finite.
        /// </summary>
        internal static bool TryCalculateObliqueClipPlane(
            Matrix4x4 reflectionViewMatrix, float planeY, float cameraY, float clipOffset, out Vector4 clipPlane)
        {
            clipPlane = default;
            if (float.IsNaN(planeY) || float.IsNaN(cameraY) || float.IsInfinity(planeY) || float.IsInfinity(cameraY))
                return false;
            if (cameraY - planeY < MinObliqueHeightClearance)
                return false;

            float offset = float.IsNaN(clipOffset) || float.IsInfinity(clipOffset) ? 0f : clipOffset;
            Vector3 worldPos = new Vector3(0f, planeY - offset, 0f);
            Vector3 cPos = reflectionViewMatrix.MultiplyPoint(worldPos);
            Vector3 cNormal = reflectionViewMatrix.MultiplyVector(Vector3.up);
            float lenSq = cNormal.sqrMagnitude;
            if (lenSq < 1e-8f || float.IsNaN(lenSq) || float.IsInfinity(lenSq))
                return false;

            cNormal /= Mathf.Sqrt(lenSq);
            float d = -Vector3.Dot(cPos, cNormal);
            if (float.IsNaN(d) || float.IsInfinity(d))
                return false;

            clipPlane = new Vector4(cNormal.x, cNormal.y, cNormal.z, d);
            return true;
        }

        /// <summary>
        /// Clusters visible below-camera water planes within <paramref name="elevationTolerance"/>, assigns the
        /// highest-priority groups to top planar slices (<c>totalSlices - 1 - slot</c>), and assigns any remaining
        /// visible groups to bottom SSPR slices (<c>0 .. ssprCount - 1</c>) when <paramref name="allowSsprOverflow"/>
        /// is true. Non-visible, above-camera, and excess planes receive slice <c>-1</c>.
        /// </summary>
        internal static void GroupAndAssignSlices(
            IReadOnlyList<PlaneCandidate> planes,
            Vector3 camPos,
            int maxPlanarGroups,
            bool allowSsprOverflow,
            int totalSlices,
            float elevationTolerance,
            List<PlanarSlot> planarSlotsOut,
            List<float> ssprHeightsOut,
            int[] planeSlicesOut,
            out int ssprCount)
        {
            planarSlotsOut.Clear();
            ssprHeightsOut?.Clear();
            ssprCount = 0;
            if (planes == null || planeSlicesOut == null) return;

            int count = Math.Min(planes.Count, planeSlicesOut.Length);
            for (int i = 0; i < count; i++) planeSlicesOut[i] = -1;
            if (count == 0 || totalSlices <= 0) return;

            int clampedMaxPlanar = Math.Max(0, Math.Min(maxPlanarGroups, totalSlices));
            float tol = Math.Max(0f, elevationTolerance);

            if (_planeGroupMap.Length < count) _planeGroupMap = new int[count];
            Groups.Clear();
            GroupOrder.Clear();

            for (int i = 0; i < count; i++)
            {
                PlaneCandidate p = planes[i];
                if (!p.Visible || p.Height >= camPos.y || float.IsNaN(p.Height) || float.IsInfinity(p.Height))
                {
                    _planeGroupMap[i] = -1;
                    continue;
                }

                float area = Math.Max(1f, Math.Abs(p.BoundsSize.x) * Math.Abs(p.BoundsSize.z));
                float distSq = SquaredDistanceToBounds(camPos, p.BoundsCenter, p.BoundsSize);
                float score = area / Math.Max(4f, distSq);

                int matchedGroup = -1;
                float bestDiff = float.MaxValue;
                for (int g = 0; g < Groups.Count; g++)
                {
                    float diff = Math.Abs(Groups[g].Height - p.Height);
                    if (diff <= tol && diff < bestDiff)
                    {
                        bestDiff = diff;
                        matchedGroup = g;
                    }
                }

                if (matchedGroup < 0)
                {
                    matchedGroup = Groups.Count;
                    Groups.Add(new ElevationGroup
                    {
                        Height = p.Height,
                        BestArea = area,
                        TotalScore = score,
                        AssignedSlice = -1,
                    });
                    GroupOrder.Add(matchedGroup);
                }
                else
                {
                    ElevationGroup grp = Groups[matchedGroup];
                    grp.TotalScore += score;
                    if (area > grp.BestArea)
                    {
                        grp.BestArea = area;
                        grp.Height = p.Height;
                    }
                    Groups[matchedGroup] = grp;
                }
                _planeGroupMap[i] = matchedGroup;
            }

            // Sort group indices descending by priority score (insertion sort — tiny N, zero allocations).
            for (int i = 1; i < GroupOrder.Count; i++)
            {
                int key = GroupOrder[i];
                float keyScore = Groups[key].TotalScore;
                int j = i - 1;
                while (j >= 0 && Groups[GroupOrder[j]].TotalScore < keyScore)
                {
                    GroupOrder[j + 1] = GroupOrder[j];
                    j--;
                }
                GroupOrder[j + 1] = key;
            }

            int planarAssigned = Math.Min(clampedMaxPlanar, GroupOrder.Count);
            int maxSspr = allowSsprOverflow ? Math.Max(0, totalSlices - planarAssigned) : 0;

            for (int rank = 0; rank < GroupOrder.Count; rank++)
            {
                int gIdx = GroupOrder[rank];
                ElevationGroup grp = Groups[gIdx];
                if (rank < planarAssigned)
                {
                    int slice = totalSlices - 1 - rank;
                    grp.AssignedSlice = slice;
                    planarSlotsOut.Add(new PlanarSlot { SliceIndex = slice, Height = grp.Height });
                }
                else if (ssprCount < maxSspr)
                {
                    grp.AssignedSlice = ssprCount++;
                    ssprHeightsOut?.Add(grp.Height);
                }
                else
                {
                    grp.AssignedSlice = -1;
                }
                Groups[gIdx] = grp;
            }

            for (int i = 0; i < count; i++)
            {
                int gIdx = _planeGroupMap[i];
                if (gIdx >= 0) planeSlicesOut[i] = Groups[gIdx].AssignedSlice;
            }
        }

        /// <summary>
        /// Computes <c>Water 2.0</c>'s <c>_ReflectionFade</c> from stock fade and <c>WaterReflectionStrength</c>
        /// (<c>0..2</c>). When planar mode is off, strength <c>1</c> preserves stock verbatim; when planar mode is
        /// active, strength <c>0</c> = stock, <c>1</c> = tuned <see cref="TunedPlanarFade"/>, <c>2</c> = <see cref="MaxReflectionFade"/>.
        /// </summary>
        internal static float ComputeReflectionFade(float stockFade, float strengthSetting, bool planarActive)
        {
            float stock = float.IsNaN(stockFade) || float.IsInfinity(stockFade) ? 0.25f : Mathf.Clamp01(stockFade);
            float s = float.IsNaN(strengthSetting) || float.IsInfinity(strengthSetting) ? 1f : Mathf.Clamp(strengthSetting, 0f, 2f);
            if (!planarActive)
            {
                if (s <= 1f) return stock * s;
                return Mathf.Lerp(stock, Math.Max(stock, MaxReflectionFade), s - 1f);
            }
            float mid = Math.Max(stock, TunedPlanarFade);
            if (s <= 1f) return Mathf.Lerp(stock, mid, s);
            return Mathf.Lerp(mid, Math.Max(mid, MaxReflectionFade), s - 1f);
        }

        /// <summary>
        /// Selects the reflection camera's <see cref="CameraType"/>. URP 17's <c>RenderSingleCameraInternal</c> only
        /// reads <c>UniversalAdditionalCameraData</c> when <c>IsGameCamera(cam)</c> is true (<c>Game</c> or <c>VR</c>);
        /// using <c>CameraType.Game</c> when SBG's clean Secondary Camera Renderer (index 1) exists ensures URP
        /// executes Renderer 1, honours <c>renderShadows</c>/<c>renderPostProcessing = false</c>, and clears Renderer
        /// 1's pass queue every render. When Renderer 1 is absent, <c>CameraType.Reflection</c> lets HTraceAO skip
        /// the reflection camera on Renderer 0.
        /// </summary>
        internal static CameraType ResolveReflectionCameraType(bool hasSecondaryRenderer) =>
            hasSecondaryRenderer ? CameraType.Game : CameraType.Reflection;

        /// <summary>
        /// Mirrors URP 17's <c>UniversalRenderPipeline.IsGameCamera</c>: only <c>Game</c> and <c>VR</c> cameras pass
        /// <c>UniversalAdditionalCameraData</c> to <c>GetRenderer</c>; all other camera types execute
        /// <c>UniversalRenderPipeline.asset.scriptableRenderer</c> (Renderer 0).
        /// </summary>
        internal static bool UsesAdditionalCameraDataRenderer(CameraType cameraType) =>
            cameraType == CameraType.Game || cameraType == CameraType.VR;

        /// <summary>
        /// True when <c>SkylineRenderPass</c> should enqueue and record for the given camera: LightGreen's active
        /// planar reflection camera or the main gameplay camera, never auxiliary <c>Game</c> cameras such as Driving
        /// Range's TV camera.
        /// </summary>
        internal static bool ShouldRecordSkylineForCamera(
            bool isReflectionCamera, CameraType cameraType, bool hasMainCamera, bool isMainCamera)
        {
            if (isReflectionCamera) return true;
            if (cameraType != CameraType.Game) return false;
            return !hasMainCamera || isMainCamera;
        }

        /// <summary>
        /// Chooses whether to render with the oblique matrix, fall back to the non-oblique base matrix, or skip
        /// <c>Camera.Render()</c> entirely when culling parameters would fail (preventing URP's early return from
        /// leaving enqueued passes un-cleared in <c>m_ActiveRenderPassQueue</c>).
        /// </summary>
        internal static PlanarProjectionAction ResolvePlanarProjectionAction(
            bool obliqueCalculated, bool obliqueFinite, bool obliqueCullable, bool baseCullable)
        {
            if (obliqueCalculated && obliqueFinite && obliqueCullable)
                return PlanarProjectionAction.UseOblique;
            return baseCullable ? PlanarProjectionAction.UseBase : PlanarProjectionAction.SkipRender;
        }

        private static float SquaredDistanceToBounds(Vector3 point, Vector3 center, Vector3 size)
        {
            Vector3 half = new Vector3(Math.Abs(size.x) * 0.5f, Math.Abs(size.y) * 0.5f, Math.Abs(size.z) * 0.5f);
            float dx = Math.Max(0f, Math.Abs(point.x - center.x) - half.x);
            float dy = Math.Max(0f, Math.Abs(point.y - center.y) - half.y);
            float dz = Math.Max(0f, Math.Abs(point.z - center.z) - half.z);
            return dx * dx + dy * dy + dz * dz;
        }
    }
}
