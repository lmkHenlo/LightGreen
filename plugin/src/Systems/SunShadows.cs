using System.Collections.Generic;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace LightGreen.Systems
{
    /// <summary>
    /// Sharper and longer sun shadows: a bigger shadow map, a longer shadow distance and cascade splits
    /// re-spread over it. The game swaps its pipeline asset when graphics settings change, so this
    /// follows whichever asset is active and applies again. Each asset's stock values are remembered and
    /// put back on Restore. Nothing is written to disk.
    /// </summary>
    internal sealed class SunShadows : IFeature
    {
        public string Name => "Sun shadows";

        /// <summary>On a hole; off a hole, the game's own values.</summary>
        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            Update();
        }

        private sealed class Stock
        {
            internal int Resolution;
            internal float Distance;
            internal int Cascades;
            internal float Split2;
            internal Vector2 Split3;
            internal Vector3 Split4;
        }

        private static readonly Vector2 DefaultSplit3 = new Vector2(0.1f, 0.3f);
        private static readonly Vector3 DefaultSplit4 = new Vector3(0.067f, 0.2f, 0.467f);

        private readonly Dictionary<UniversalRenderPipelineAsset, Stock> _stock = new Dictionary<UniversalRenderPipelineAsset, Stock>();
        private UniversalRenderPipelineAsset _appliedTo;
        private int _appliedResolution = -1;
        private float _appliedDistance = -1f;
        private int _appliedCascades = -1;

        /// <summary>
        /// The game re-applied its graphics settings: GameSettings.GraphicsSettings.Apply() writes the game's own shadow
        /// resolution to the active URP asset when shadows are enabled right before raising OnGraphicsQualityApply, so
        /// capture that directly as the new stock resolution (even if it now equals what LightGreen had overridden it to).
        /// </summary>
        internal void OnGameApplied()
        {
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            if (asset != null && asset.supportsMainLightShadows && _stock.TryGetValue(asset, out Stock stock))
                stock.Resolution = asset.mainLightShadowmapResolution;
            _appliedTo = null;
        }

        private void Update()
        {
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            if (asset == null) return;
            if (!asset.supportsMainLightShadows)
            {
                _appliedTo = asset;
                return;
            }
            GpuPolicy.CapSunShadowOverride(
                Settings.SunShadowResolution.Value, Settings.SunShadowDistance.Value, Vr.IsRunning,
                out int resolution, out float distance);
            int cascades = Settings.SunShadowCascades.Value;
            if (asset == _appliedTo && resolution == _appliedResolution && Mathf.Approximately(distance, _appliedDistance) && cascades == _appliedCascades) return;

            if (!_stock.TryGetValue(asset, out Stock stock))
            {
                stock = new Stock
                {
                    Resolution = asset.mainLightShadowmapResolution,
                    Distance = asset.shadowDistance,
                    Cascades = asset.shadowCascadeCount,
                    Split2 = asset.cascade2Split,
                    Split3 = asset.cascade3Split,
                    Split4 = asset.cascade4Split,
                };
                _stock[asset] = stock;
            }

            asset.mainLightShadowmapResolution = resolution > 0 ? Mathf.Max(resolution, stock.Resolution) : stock.Resolution;
            asset.shadowCascadeCount = cascades > 0 ? Mathf.Clamp(cascades, 1, 4) : stock.Cascades;
            if (distance > 0f && distance > stock.Distance)
            {
                asset.shadowDistance = distance;
                // Keep the nearest cascade about as many metres deep as the game's, so close shadows stay
                // as sharp as before while the far ones reach further.
                float ratio = stock.Distance / distance;
                float base2 = stock.Split2 > 0.01f && stock.Split2 < 0.99f ? stock.Split2 : 0.4f;
                Vector2 base3 = stock.Split3.x > 0.001f && stock.Split3.y > stock.Split3.x ? stock.Split3 : DefaultSplit3;
                Vector3 base4 = stock.Split4.x > 0.001f && stock.Split4.y > stock.Split4.x && stock.Split4.z > stock.Split4.y
                    ? stock.Split4
                    : DefaultSplit4;
                asset.cascade2Split = Mathf.Clamp(base2 * ratio, 0.02f, 0.9f);
                float s3x = Mathf.Clamp(base3.x * ratio, 0.02f, 0.45f);
                float s3y = Mathf.Clamp(base3.y * ratio, s3x + 0.03f, 0.9f);
                asset.cascade3Split = new Vector2(s3x, s3y);
                float s4x = Mathf.Clamp(base4.x * ratio, 0.02f, 0.3f);
                float s4y = Mathf.Clamp(base4.y * Mathf.Sqrt(ratio), s4x + 0.03f, 0.6f);
                float s4z = Mathf.Clamp(base4.z * Mathf.Sqrt(ratio), s4y + 0.05f, 0.9f);
                asset.cascade4Split = new Vector3(s4x, s4y, s4z);
            }
            else
            {
                RestoreSplits(asset, stock);
            }

            Plugin.LogChange("shadows:" + asset.name, $"Sun shadows on {asset.name}: {asset.mainLightShadowmapResolution} px, {asset.shadowDistance:0} m, {asset.shadowCascadeCount} cascades " +
                               $"(game: {stock.Resolution} px, {stock.Distance:0} m, {stock.Cascades} cascades).");
            _appliedTo = asset;
            _appliedResolution = resolution;
            _appliedDistance = distance;
            _appliedCascades = cascades;
        }

        private static void RestoreSplits(UniversalRenderPipelineAsset asset, Stock stock)
        {
            asset.shadowDistance = stock.Distance;
            asset.cascade2Split = stock.Split2;
            asset.cascade3Split = stock.Split3;
            asset.cascade4Split = stock.Split4;
        }

        public void Restore()
        {
            if (_stock.Count == 0) return;
            foreach (KeyValuePair<UniversalRenderPipelineAsset, Stock> pair in _stock)
            {
                if (pair.Key == null) continue;
                pair.Key.mainLightShadowmapResolution = pair.Value.Resolution;
                pair.Key.shadowCascadeCount = pair.Value.Cascades;
                RestoreSplits(pair.Key, pair.Value);
            }
            _stock.Clear();
            _appliedTo = null;
            _appliedResolution = -1;
            _appliedDistance = -1f;
            _appliedCascades = -1;
        }
    }
}
