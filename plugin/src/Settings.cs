using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using LightGreen.Presets;
using UnityEngine;
using UnityEngine.InputSystem;

namespace LightGreen
{
    /// <summary>Ambient occlusion cost and detail ([8. Quality] AmbientOcclusionQuality).</summary>
    internal enum AOQuality { Low, Medium, High }

    /// <summary>Planar water reflection quality ([8. Quality] WaterReflectionQuality).</summary>
    internal enum WaterReflectionQuality { Off, Low, Medium, High }

    /// <summary>Where LightGreen's short messages go ([1. General] Notices).</summary>
    internal enum NoticeTarget { Chat, Screen, Off }

    /// <summary>The HUD groups the [9. HUD] section sizes, in its order. The names are the settings' keys.</summary>
    internal enum HudPart
    {
        ProgressBar, HoleMarker, BallMarker, RestartPrompt, ItemBar, PowerMeter, SwingWind, AngleSelector,
        ControlPrompts, NameTags, TeammateMarkers, OtherMarkers, PopupText, Chat, KillFeed, Scoreboard, VoiceChat,
        HoleBanner, TeeOffCountdown, HoleTimer, ObjectiveMessage, StatusMessages, VoteKick, TeamScore, SpeedBoost,
        SpectatorPrompts, QuickChat, Reticles, GiantTimer, WallTimer, Hints,
    }

    /// <summary>LightGreen's settings (BepInEx/config/com.lightgreen.cfg). Each feature adds its own as it's built.</summary>
    internal static class Settings
    {
        private const string SecGeneral = "1. General";
        private const string SecKeys = "2. Keys";
        private const string SecTimeBrightness = "3. Time & Brightness";
        private const string SecWeatherTrails = "4. Weather & Trails";
        private const string SecWorldLens = "5. World & Lens";
        private const string SecLightingNight = "6. Lighting & Night";
        private const string SecPhotoFilters = "7. Photo Filters";
        private const string SecQuality = "8. Quality";
        private const string SecHud = "9. HUD";

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<NoticeTarget> Notices;
        internal static ConfigEntry<float> NoticeDelay;
        internal static ConfigEntry<bool> TimingLog;

        internal static ConfigEntry<Key> ToggleKey;
        internal static ConfigEntry<Key> HudKey;
        internal static ConfigEntry<Key> TimeKey;
        internal static ConfigEntry<Key> WeatherKey;
        internal static ConfigEntry<Key> SkyKey;
        internal static ConfigEntry<Key> FilterKey;
        internal static ConfigEntry<Key> ScreenshotKey;

        internal static ConfigEntry<TimeOfDay> Time;
        internal static ConfigEntry<float> ProgressionMinutes;
        internal static ConfigEntry<float> TransitionSeconds;
        internal static ConfigEntry<float> DayBrightness;
        internal static ConfigEntry<float> NightBrightness;

        internal static ConfigEntry<float> Rain;
        internal static ConfigEntry<float> CartoonRain;
        internal static ConfigEntry<float> Snow;
        internal static ConfigEntry<float> Footprints;
        internal static ConfigEntry<float> FootprintSeconds;
        internal static ConfigEntry<int> FootprintMax;
        internal static ConfigEntry<float> ScorchSeconds;
        internal static ConfigEntry<int> ScorchMax;
        internal static ConfigEntry<float> TireTrackSeconds;
        internal static ConfigEntry<bool> BallTrailColorEnabled;
        internal static ConfigEntry<Color> BallTrailColor;
        internal static ConfigEntry<bool> BallTrailOwnOnly;
        internal static ConfigEntry<bool> BallTrailOverrideTeam;
        internal static ConfigEntry<float> BallTrailSeconds;

        internal static ConfigEntry<float> ShadowTint;
        internal static ConfigEntry<float> ColorGrading;
        internal static ConfigEntry<float> DistanceHaze;
        internal static ConfigEntry<float> WaterTuning;
        internal static ConfigEntry<float> WaterReflectionStrength;
        internal static ConfigEntry<float> IceGlints;
        internal static ConfigEntry<float> LensFlare;
        internal static ConfigEntry<float> TiltShift;
        internal static ConfigEntry<float> PhotoDepthOfField;
        internal static ConfigEntry<float> Vignette;
        internal static ConfigEntry<float> ChromaticAberration;
        internal static ConfigEntry<string> Skyline;
        internal static ConfigEntry<float> SkylineExposure;

        internal static ConfigEntry<float> AmbientOcclusion;
        internal static ConfigEntry<float> EffectLights;
        internal static ConfigEntry<float> BallGlow;
        internal static ConfigEntry<bool> BallGlowOwnOnly;
        internal static ConfigEntry<float> Lightning;
        internal static ConfigEntry<float> Stars;
        internal static ConfigEntry<float> CityNight;

        internal static ConfigEntry<string> Filter;
        internal static ConfigEntry<float> FilterStrength;

        internal static ConfigEntry<bool> Grass;
        internal static ConfigEntry<int> SunShadowResolution;
        internal static ConfigEntry<float> SunShadowDistance;
        internal static ConfigEntry<int> SunShadowCascades;
        internal static ConfigEntry<AOQuality> AmbientOcclusionQuality;
        internal static ConfigEntry<WaterReflectionQuality> WaterReflectionQuality;

        /// <summary>Each HUD group's size in percent, indexed by <see cref="HudPart"/>.</summary>
        internal static ConfigEntry<int>[] Hud;

        /// <summary>Human-readable labels for each [9. HUD] slider in ReConfig / ConfigurationManager, in <see cref="HudPart"/> order.</summary>
        private static readonly string[] HudDisplayNames =
        {
            "Progress Bar", "Hole Marker", "Ball Marker", "Restart Prompt", "Item Bar", "Power Meter", "Swing Wind",
            "Angle Selector", "Control Prompts", "Name Tags", "Teammate Markers", "Other Markers", "Popup Text",
            "Chat", "Kill Feed", "Scoreboard", "Voice Chat", "Hole Banner", "Tee-Off Countdown", "Hole Timer",
            "Objective Message", "Status Messages", "Vote Kick", "Team Score", "Speed Boost", "Spectator Prompts",
            "Quick Chat", "Reticles", "Giant Timer", "Wall Timer", "Hints",
        };

        /// <summary>What each HUD group is, for its setting's description, in <see cref="HudPart"/> order.</summary>
        private static readonly string[] HudDescriptions =
        {
            "Top-left corner: hole progress bar, flag, player portraits, wind readout, and stroke count.",
            "Marker over the hole: distance, flag ring, and off-screen edge arrow.",
            "Marker over your ball: distance, ball ring, and off-screen edge arrow.",
            "\"Hold R to restart\" prompt.",
            "Bottom-right item bar: four slots, item name, and angle badge (or cart seats).",
            "Swing power meter beside the player.",
            "Wind readout beside the power meter while swinging.",
            "Swing angle indicator and angle arc shown while adjusting loft.",
            "Control prompts in the bottom-left, screen center, and over nearby interactables.",
            "Name tags over other players.",
            "Team icons over teammates (team modes).",
            "Objective, ball dispenser, homing-missile warning, ball deflection, and customization icons.",
            "Floating pop-up text over players (hits, knockouts, etc.).",
            "Chat box (at 0, LightGreen's notices fall back to the top-left corner).",
            "Game event messages (knockouts, chip-ins, hole finishes).",
            "Scoreboard (Tab).",
            "Voice chat speaker icons.",
            "Hole name, number, par, flyover banner, and \"Waiting for players\".",
            "Tee-off countdown (5 to 1, \"GOLF!\") at the start of a hole.",
            "Hole countdown, \"Overtime\", and \"Next hole in\" timer.",
            "Match-start objective title.",
            "Gameplay status warnings (out of bounds, ball returned, ahead of ball, auto-balance).",
            "Vote-kick prompt.",
            "Red and blue team scores and pips (team modes).",
            "Sprint stamina wheel.",
            "Spectator previous/next prompts.",
            "Quick chat wheel.",
            "Item crosshairs, interact marker, and lock-on markers (0 hides crosshairs).",
            "Jumbo Burger giant-form countdown.",
            "Wall Staff wall duration countdown.",
            "Game tip pop-ups and tutorial objective box.",
        };

        internal static void Bind(ConfigFile config)
        {
            bool prevSaveOnSet = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            int migrated = 0;
            try
            {
                var m = new ConfigMigrator(config);

                // 1. General
                Enabled = m.Bind(SecGeneral, "Enabled", true, Desc(
                    "Enable LightGreen. When off, the game looks identical to vanilla.",
                    "Enabled"), "General");
                Notices = m.Bind(SecGeneral, "Notices", NoticeTarget.Chat, Desc(
                    "Where key and config change notices appear: Chat (local line, falls back to Screen), Screen (top-left), or Off.",
                    "Change Notices"), "General");
                NoticeDelay = m.Bind(SecGeneral, "NoticeDelay", 0.5f, Desc(
                    "Seconds to wait before posting Chat notices so rapid key presses collapse into one line. 0 posts immediately.",
                    "Chat Notice Delay", new AcceptableValueRange<float>(0f, 2f)), "General");
                TimingLog = m.Bind(SecGeneral, "TimingLog", false, Desc(
                    "Log long frames, LightGreen's frame time, GC activity, and heap size every 10 s (frames over 2 ms always log).",
                    "Frame Timing Log", advanced: true), "General");

                // 2. Keys
                ToggleKey = m.Bind(SecKeys, "ToggleKey", Key.F8, Desc(
                    "Cycle view mode (Shift reverses): on, HUD only, off, on no HUD, off no HUD.",
                    "Cycle View Key"), "Keys");
                HudKey = m.Bind(SecKeys, "HudKey", Key.None, Desc(
                    "Toggle between HUD and no-HUD modes while keeping the current visuals. None disables.",
                    "Toggle HUD Key"), "Keys");
                TimeKey = m.Bind(SecKeys, "TimeKey", Key.F9, Desc(
                    "Cycle time of day (updates Time in [3. Time & Brightness]).",
                    "Time of Day Key"), "Keys");
                WeatherKey = m.Bind(SecKeys, "WeatherKey", Key.F10, Desc(
                    "Cycle weather (clear, rain, cartoon rain, snow) at each mode's last strength.",
                    "Weather Key"), "Keys", "RainKey");
                SkyKey = m.Bind(SecKeys, "SkyKey", Key.I, Desc(
                    "Cycle custom 2D skylines in LightGreen.skies (Shift reverses; updates Skyline in [5. World & Lens]).",
                    "Skyline Key"), null);
                FilterKey = m.Bind(SecKeys, "FilterKey", Key.F11, Desc(
                    "Cycle photo filter (Shift reverses; updates Filter in [7. Photo Filters]).",
                    "Photo Filter Key"), "Keys");
                ScreenshotKey = m.Bind(SecKeys, "ScreenshotKey", Key.P, Desc(
                    "Save a clean HUD-free PNG screenshot to Pictures/Super Battle Golf. None disables.",
                    "Clean Screenshot Key"), null);

                // 3. Time & Brightness
                Time = m.Bind(SecTimeBrightness, "Time", TimeOfDay.HoleDefault, Desc(
                    "Client-only time of day override. HoleDefault keeps each hole's own sun and sky.",
                    "Time of Day"), "TimeOfDay");
                ProgressionMinutes = m.Bind(SecTimeBrightness, "ProgressionMinutes", 0f, Desc(
                    "Minutes for a full day-night cycle. 0 keeps the time fixed.",
                    "Day Cycle (Minutes)", new AcceptableValueRange<float>(0f, 240f)), "TimeOfDay");
                TransitionSeconds = m.Bind(SecTimeBrightness, "TransitionSeconds", 3f, Desc(
                    "Seconds to blend between times of day.",
                    "Transition Blend (Seconds)", new AcceptableValueRange<float>(0f, 30f)), "TimeOfDay");
                DayBrightness = m.Bind(SecTimeBrightness, "DayBrightness", 1f, Desc(
                    "Daylight brightness multiplier for sun, fill light, sky, and haze (lights and glows unchanged).",
                    "Day Brightness", new AcceptableValueRange<float>(0.5f, 1.5f)), "Brightness", "Day");
                NightBrightness = m.Bind(SecTimeBrightness, "NightBrightness", 1f, Desc(
                    "Night brightness multiplier (lower = darker; dusk blends between day and night).",
                    "Night Brightness", new AcceptableValueRange<float>(0.25f, 1.5f)), "Brightness", "Night");

                // 4. Weather & Trails
                Rain = Effect(m, SecWeatherTrails, "Rain", "Rain", 0f, 3f,
                    "Client-only rain streaks, splashes, and overcast sky (one weather active at a time).");
                CartoonRain = Effect(m, SecWeatherTrails, "CartoonRain", "Cartoon Rain", 0f, 3f,
                    "Bold cartoon rain streaks with a soft blue mist (one weather active at a time).");
                Snow = Effect(m, SecWeatherTrails, "Snow", "Snow", 0f, 3f,
                    "Drifting cartoon snowflakes with a pale blue sky (one weather active at a time).");
                Footprints = Effect(m, SecWeatherTrails, "Footprints", "Footprints", 1f, 2f,
                    "Surface-matched shadow footprints on snow, sand, dirt, and volcanic ash (value = darkness).");
                FootprintSeconds = m.Bind(SecWeatherTrails, "FootprintSeconds", 45f, Desc(
                    "Seconds footprints last before fading out (vanilla is ~2 s).",
                    "Footprint Duration (Seconds)", new AcceptableValueRange<float>(2f, 180f)), "Effects");
                FootprintMax = m.Bind(SecWeatherTrails, "FootprintMax", 300, Desc(
                    "Maximum active footprints before the oldest fade out.",
                    "Max Footprints", new AcceptableValueRange<int>(20, 2000)), "Effects");
                ScorchSeconds = m.Bind(SecWeatherTrails, "ScorchSeconds", 5f, Desc(
                    "Seconds explosion scorch and ice blast decals last. 0 = vanilla (5 s scorch, 3 s ice); values above 0 override both.",
                    "Explosion Decal Duration (Seconds)", new AcceptableValueRange<float>(0f, 180f)), "Effects");
                ScorchMax = m.Bind(SecWeatherTrails, "ScorchMax", 60, Desc(
                    "Maximum extended explosion decals active before the oldest fade out.",
                    "Max Explosion Decals", new AcceptableValueRange<int>(10, 300)), "Effects");
                TireTrackSeconds = m.Bind(SecWeatherTrails, "TireTrackSeconds", 20f, Desc(
                    "Seconds golf cart tire tracks last (0 keeps vanilla's ~2 s).",
                    "Cart Tire Track Duration (Seconds)", new AcceptableValueRange<float>(0f, 120f)), "Effects");
                BallTrailSeconds = m.Bind(SecWeatherTrails, "BallTrailSeconds", Core.BallTrailColorMath.VanillaSeconds, Desc(
                    "Seconds airborne golf ball trails stay visible for all balls (0.75 = vanilla, 0 = hidden, up to 15 s). Works even when Ball Trail Custom Color is off.",
                    "Ball Trail Duration (Seconds)", new AcceptableValueRange<float>(Core.BallTrailColorMath.MinSeconds, Core.BallTrailColorMath.MaxSeconds)), null);
                BallTrailColorEnabled = m.Bind(SecWeatherTrails, "BallTrailColorEnabled", false, Desc(
                    "Override the white airborne golf ball trail with Ball Trail Color.",
                    "Ball Trail Custom Color"), null);
                BallTrailColor = m.Bind(SecWeatherTrails, "BallTrailColor", Core.BallTrailColorMath.DefaultColor, Desc(
                    "RGBA color for the white airborne golf ball trail when Ball Trail Custom Color is on.",
                    "Ball Trail Color"), null);
                BallTrailOwnOnly = m.Bind(SecWeatherTrails, "BallTrailOwnOnly", false, Desc(
                    "Only recolor your own golf ball's airborne trail.",
                    "Ball Trail Color: Own Ball Only"), null);
                BallTrailOverrideTeam = m.Bind(SecWeatherTrails, "BallTrailOverrideTeam", false, Desc(
                    "Also override Red/Blue team ball trail colors in team modes (false leaves team trails unchanged).",
                    "Ball Trail Color: Override Team Colors"), null);

                // 5. World & Lens
                ShadowTint = Effect(m, SecWorldLens, "ShadowTint", "Shadow Tint", 1f, 4f,
                    "Tint shadows toward each biome's hue (cool in Snow, warm in Desert).");
                ColorGrading = Effect(m, SecWorldLens, "ColorGrading", "Color Grading", 1f, 3f,
                    "Per-biome and time-of-day white balance, saturation, and contrast.");
                DistanceHaze = Effect(m, SecWorldLens, "DistanceHaze", "Distance Haze", 1f, 4f,
                    "Blend distant terrain toward the horizon color.");
                WaterTuning = Effect(m, SecWorldLens, "WaterTuning", "Water Tuning", 1f, 3f,
                    "Sun highlights on water and water colors that follow the time of day.");
                WaterReflectionStrength = m.Bind(SecWorldLens, "WaterReflectionStrength", 1f, Desc(
                    "Water reflection visibility (0 = subtle/vanilla, 1 = balanced, 2 = near-mirror). At 1 with [8. Quality] WaterReflectionQuality = Off, leaves vanilla strength unchanged.",
                    "Water Reflection Strength", new AcceptableValueRange<float>(0f, 2f)), null);
                IceGlints = Effect(m, SecWorldLens, "IceGlints", "Ice Glints", 1f, 3f,
                    "Sparkle on snow terrain (halved in VR).");
                LensFlare = Effect(m, SecWorldLens, "LensFlare", "Lens Flare", 1f, 4f,
                    "Streaks and ghosts when looking toward a low sun (off in VR).");
                TiltShift = Effect(m, SecWorldLens, "TiltShift", "Overview Tilt-Shift", 1f, 2f,
                    "Miniature blur during the hole-overview flyover (off in VR).");
                PhotoDepthOfField = Effect(m, SecWorldLens, "PhotoDepthOfField", "Photo Depth of Field", 1f, 4f,
                    "Center focus blur in photo mode (off in VR).");
                Vignette = Effect(m, SecWorldLens, "Vignette", "Vignette", 0f, 4f,
                    "Darker screen corners on top of the course's own (off in VR; some [7. Photo Filters] presets add their own).");
                ChromaticAberration = Effect(m, SecWorldLens, "ChromaticAberration", "Chromatic Aberration", 0f, 4f,
                    "Color fringes at the screen edges (off in VR; some [7. Photo Filters] presets add their own).");
                Skyline = m.Bind(SecWorldLens, "Skyline", SkyStore.OffMode, Desc(
                    "Custom 2D skyline from BepInEx/config/LightGreen.skies/ (.jpg or .png equirectangular panorama), or Off (vanilla sky).",
                    "Custom 2D Skyline", new SkyChoices()), null);
                SkylineExposure = m.Bind(SecWorldLens, "SkylineExposure", 1f, Desc(
                    "Brightness multiplier for custom 2D skylines (0.5 = darker, 1 = balanced, 1.5 = brighter).",
                    "Skyline Brightness", new AcceptableValueRange<float>(0.5f, 1.5f)), null);

                // 6. Lighting & Night
                AmbientOcclusion = Effect(m, SecLightingNight, "AmbientOcclusion", "Ambient Occlusion", 1f, 4f,
                    "Soft ambient occlusion in corners and under objects, excluding grass blades (off in VR; quality in [8. Quality]).");
                EffectLights = Effect(m, SecLightingNight, "EffectLights", "Effect Lights", 1f, 4f,
                    "Dynamic lights for explosions, projectiles, abilities, item boxes, geysers, and cart headlights/brake lights (needs Dynamic Lighting).");
                BallGlow = Effect(m, SecLightingNight, "BallGlow", "Ball Glow", 1f, 3f,
                    "Even night glow on golf balls so they stay visible in the dark (off in daylight).");
                BallGlowOwnOnly = m.Bind(SecLightingNight, "BallGlowOwnOnly", false, Desc(
                    "Only glow your own ball instead of every player's ball.",
                    "Ball Glow: Own Ball Only"), "Effects");
                Lightning = Effect(m, SecLightingNight, "Lightning", "Lightning Flashes", 1f, 3f,
                    "Dynamic flickering ground flash from Thunderstorm lightning strikes (needs Dynamic Lighting).");
                Stars = Effect(m, SecLightingNight, "Stars", "Night Stars", 2f, 4f,
                    "Night star brightness on the vanilla skybox; higher values also reveal fainter stars.",
                    " 0 = no stars, 1 = vanilla, 2 = double (default), up to 4.");
                CityNight = Effect(m, SecLightingNight, "CityNight", "City Night Lights", 1f, 4f,
                    "Night City windows, vehicle lights, lampposts, and bloom (lampposts need Dynamic Lighting).");

                // 7. Photo Filters
                Filter = m.Bind(SecPhotoFilters, "Filter", "None", Desc(
                    "Photo filter over the world (HUD excluded): None, a LightGreen.filters.json preset, or a .cube file name.",
                    "Photo Filter", new FilterChoices()), "Filters");
                FilterStrength = m.Bind(SecPhotoFilters, "Strength", 1f, Desc(
                    "Photo filter blend strength (0 = none, 1 = full).",
                    "Filter Strength", new AcceptableValueRange<float>(0f, 1f)), "Filters");

                // 8. Quality
                Grass = m.Bind(SecQuality, "Grass", true, Desc(
                    "Draw grass blades. False hides them for a performance boost and shows terrain color instead.",
                    "Draw Grass Blades"), "Shading");
                SunShadowResolution = m.Bind(SecQuality, "SunShadowResolution", 4096, Desc(
                    "Sun shadow map resolution in pixels (0 = game default).",
                    "Sun Shadow Resolution", new AcceptableValueList<int>(0, 2048, 4096, 8192)), "Quality");
                SunShadowDistance = m.Bind(SecQuality, "SunShadowDistance", 200f, Desc(
                    "Maximum sun shadow distance in meters (0 = game default).",
                    "Sun Shadow Distance (Meters)", new AcceptableValueRange<float>(0f, 500f)), "Quality");
                SunShadowCascades = m.Bind(SecQuality, "SunShadowCascades", 4, Desc(
                    "Sun shadow cascades (1 to 4; higher keeps close shadows sharper at long distances; 0 = game default).",
                    "Sun Shadow Cascades", new AcceptableValueList<int>(0, 1, 2, 3, 4)), "Quality");
                AmbientOcclusionQuality = m.Bind(SecQuality, "AmbientOcclusionQuality", AOQuality.Medium, Desc(
                    "Ambient occlusion mode/resolution: Low = SSAO (fastest), Medium = half-res GTAO, High = full-res GTAO.",
                    "Ambient Occlusion Quality"), "Quality");
                WaterReflectionQuality = m.Bind(SecQuality, "WaterReflectionQuality", LightGreen.WaterReflectionQuality.Off, Desc(
                    "True mirrored planar water reflections: Off = game's built-in reflections (artifact fixes only), Low = quarter-res (1 plane), Medium = half-res (up to 2 planes), High = full-res with shadows (up to 2 planes). Always Off in VR.",
                    "Water Reflection Quality"), null);

                // 9. HUD
                var parts = (HudPart[])Enum.GetValues(typeof(HudPart));
                Hud = new ConfigEntry<int>[parts.Length];
                foreach (HudPart part in parts)
                    Hud[(int)part] = m.Bind(SecHud, part.ToString(), 100, Desc(
                        HudDescriptions[(int)part] + " Scale in percent (0 = hidden, 100 = default).",
                        HudDisplayNames[(int)part], new AcceptableValueRange<int>(0, 100), asPercent: true), "HUD");

                m.DropRemoved(Removed);
                migrated = m.MigratedCount;
            }
            finally
            {
                config.SaveOnConfigSet = prevSaveOnSet;
            }

            try
            {
                config.Save();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"Couldn't save the config file after binding: {e.Message}");
            }

            if (migrated > 0)
                Plugin.Log?.LogInfo($"Migrated {migrated} setting(s) to the reorganized config layout (backup saved as com.lightgreen.cfg.v052.bak).");
        }

        /// <summary>Settings an earlier LightGreen had that no longer exist; removed from the config file on load.</summary>
        private static readonly ConfigDefinition[] Removed =
        {
            new ConfigDefinition("Effects", "FilmGrain"),
            new ConfigDefinition("Quality", "AmbientOcclusionIgnoresGrass"),   // always on now
            new ConfigDefinition("Effects", "Snowfall"),   // removed: not worth its cost
            new ConfigDefinition("HUD", "Strokes"),        // merged into [9. HUD] ProgressBar (the top-left corner)
            new ConfigDefinition("HUD", "Wind"),           // merged into [9. HUD] ProgressBar
        };

        /// <summary>
        /// Standard BepInEx tag read by ReConfig and ConfigurationManager by type/field name for readable display labels,
        /// percent formatting, and advanced-setting grouping (zero effect on <c>com.lightgreen.cfg</c> keys).
        /// </summary>
        private sealed class ConfigurationManagerAttributes
        {
            public string DispName;
            public bool? IsAdvanced;
            public bool ShowRangeAsPercent;
        }

        private static ConfigDescription Desc(
            string description, string dispName, AcceptableValueBase acceptable = null,
            bool advanced = false, bool asPercent = false) =>
            new ConfigDescription(description, acceptable, new ConfigurationManagerAttributes
            {
                DispName = dispName,
                IsAdvanced = advanced ? (bool?)true : null,
                ShowRangeAsPercent = asPercent,
            });

        /// <summary>
        /// An effect's strength, 0 to <paramref name="most"/> (0 = off, 1 = tuned; each has its own most where turning it up
        /// stops making a difference or starts to look broken, flash too hard or cost too much). <paramref name="scale"/>
        /// replaces the usual scale note for an effect whose 1 means something else (Stars: the sky's own).
        /// </summary>
        private static ConfigEntry<float> Effect(ConfigMigrator m, string section, string key, string dispName,
                                                 float value, float most, string description, string scale = null) =>
            m.Bind(section, key, value, Desc(
                description + (scale ?? (most > 2f ? $" 0 = off, 1 = tuned, 2 = double, up to {most:0}." : " 0 = off, 1 = tuned, 2 = max.")),
                dispName, new AcceptableValueRange<float>(0f, most)), "Effects");

        /// <summary>
        /// Binds settings into the numbered sections while transparently migrating any values left in pre-reorganization
        /// sections (BepInEx's <c>OrphanedEntries</c>). New keys always take precedence over old keys, and a one-time
        /// <c>.v052.bak</c> backup is saved before the first migrated value is applied.
        /// </summary>
        private sealed class ConfigMigrator
        {
            private readonly ConfigFile _config;
            private readonly Dictionary<ConfigDefinition, string> _orphans;
            private bool _backedUp;

            internal int MigratedCount { get; private set; }

            internal ConfigMigrator(ConfigFile config)
            {
                _config = config;
                try
                {
                    _orphans = HarmonyLib.Traverse.Create(config).Property("OrphanedEntries")
                        .GetValue<Dictionary<ConfigDefinition, string>>();
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"Couldn't inspect orphaned config entries for migration: {e.Message}");
                }
            }

            internal ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description,
                                            string oldSection, string oldKey = null) =>
                Bind(section, key, defaultValue, new ConfigDescription(description), oldSection, oldKey);

            internal ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, ConfigDescription description,
                                            string oldSection, string oldKey = null)
            {
                bool hadNew = _orphans != null && _orphans.ContainsKey(new ConfigDefinition(section, key));
                ConfigEntry<T> entry = _config.Bind(section, key, defaultValue, description);

                if (_orphans == null || string.IsNullOrEmpty(oldSection)) return entry;
                var oldDef = new ConfigDefinition(oldSection, oldKey ?? key);
                if (!_orphans.TryGetValue(oldDef, out string raw)) return entry;

                _orphans.Remove(oldDef);
                if (hadNew) return entry;

                EnsureBackup();
                try
                {
                    object parsed = TomlTypeConverter.ConvertToValue(raw, typeof(T));
                    if (parsed != null)
                    {
                        entry.BoxedValue = parsed;
                        MigratedCount++;
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"Couldn't migrate [{oldDef.Section}] {oldDef.Key} = \"{raw}\" to [{section}] {key}: {e.Message}");
                }
                return entry;
            }

            internal void DropRemoved(ConfigDefinition[] removed)
            {
                if (_orphans == null) return;
                foreach (ConfigDefinition definition in removed)
                    _orphans.Remove(definition);
            }

            private void EnsureBackup()
            {
                if (_backedUp) return;
                _backedUp = true;
                try
                {
                    string src = _config.ConfigFilePath;
                    string bak = src + ".v052.bak";
                    if (!string.IsNullOrEmpty(src) && File.Exists(src) && !File.Exists(bak))
                        File.Copy(src, bak);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"Couldn't back up config before migration: {e.Message}");
                }
            }
        }
    }
}
