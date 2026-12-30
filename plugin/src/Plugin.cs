using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using LightGreen.Core;
using LightGreen.Presets;
using LightGreen.Systems;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace LightGreen
{
    /// <summary>
    /// LightGreen's entry point: settings (reloaded when the config file is saved), hotkeys (<c>ToggleKey</c>,
    /// <c>HudKey</c>, <c>TimeKey</c>, <c>WeatherKey</c>, <c>SkyKey</c>, <c>FilterKey</c>, and <c>ScreenshotKey</c>) and
    /// the local notices they post, clean HUD-free screenshots, and the feature host, which runs each feature and
    /// switches off any that fails, putting the game back as it was. LightGreen uses no shaders of its own: everything
    /// is done with the game's shaders, URP's built-in effects and the game's own systems.
    ///
    /// Phase 1 (world look): time of day, colour grading, distance haze, lens flare, tilt-shift, photo depth of
    /// field, vignette, chromatic aberration, shadow tint, water tuning, ice glints, sharper sun shadows.
    /// Phase 2 (light): ambient occlusion (the game's HTrace AO, grass left out), grass toggle, effect lights, ball
    /// glow, lightning, City night.
    /// Phase 3 (weather): footprints on snow, sand, dirt and volcanic ash, and rain without the wet look.
    /// Later additions: snow and cartoon rain (one weather at a time, each with its sky), 48 built-in photo filters
    /// (colour lookup tables built off-thread at runtime, plus custom .cube files), the [9. HUD] sizes and no-HUD views,
    /// the night sky (moon, brighter stars, weather cloud, City glow), custom 2D equirectangular skylines, clean
    /// screenshots, longer-lasting explosion scorch decals and golf cart tire tracks, vanilla SSPR artifact fixes and
    /// opt-in mirrored planar water reflections, and configurable airborne golf ball trail colour and duration.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.lightgreen";
        public const string Name = "LightGreen";
        public const string Version = "0.6.2";

        /// <summary>
        /// The Unity version of the game build LightGreen is made for (Super Battle Golf 1.5.1-868). A different
        /// one means the game has updated, which is when hooks and material names are most likely to change.
        /// </summary>
        internal const string ExpectedUnity = "6000.3.27f2";

        internal static ManualLogSource Log;
        private static Plugin _instance;

        private readonly FeatureHost _features = new FeatureHost();
        private readonly EnvironmentController _environment = new EnvironmentController();
        private SkylineSystem _skyline;
        private PlanarReflections _planarReflections;
        private readonly SunShadows _shadows = new SunShadows();
        private readonly GrassToggle _grass = new GrassToggle();
        private AmbientOcclusion _occlusion;
        private EffectLights _effectLights;
        private readonly LightPool _lightPool = new LightPool();
        private VolumeLayer _volumes;
        private readonly PhotoFilter _filter = new PhotoFilter();
        private Rain _rain;
        private Snow _snow;
        private CartoonRain _cartoonRain;
        private readonly Footprints _footprints = new Footprints();
        private readonly ScorchMarks _scorchMarks = new ScorchMarks();
        private readonly TireTracks _tireTracks = new TireTracks();
        private readonly BallTrailColor _ballTrailColor = new BallTrailColor();
        private readonly HudScaler _hud = new HudScaler();
        private Harmony _harmony;

        /// <summary>ToggleKey's steps: LightGreen on; HUD only; off; LightGreen with no HUD; vanilla with no HUD.</summary>
        private enum View { On, HudOnly, Off, OnNoHud, OffNoHud }
        private const int ViewCount = 5;

        private View _view = View.On;
        private View _lastVanillaHudView = View.Off;
        private bool VisualsOn => _view == View.On || _view == View.OnNoHud;
        private bool HideAllHud => _view == View.OnNoHud || _view == View.OffNoHud;
        private float _nextConfigCheck;
        private DateTime _configWriteTime;
        /// <summary>A key press changed a setting and the file isn't saved yet: it is, <see cref="SaveDelay"/> after the last.</summary>
        private bool _savePending;
        private float _saveDue;
        private int _saveRetries;
        private const int MaxSaveRetries = 5;
        private bool _inOwnWrite;
        private bool _reloadingConfig;
        private bool _suppressNotices;
        private bool _dirtyTime, _dirtyWeather, _dirtySky, _dirtyFilter;
        private TimeOfDay _pendingTime;
        private WeatherKind _pendingWeatherKind;
        private float _pendingWeatherStrength;
        private string _pendingSky;
        private string _pendingFilter;
        private EventHandler _onTimeChanged, _onSkyChanged, _onFilterChanged, _onEnabledChanged;
        private EventHandler<SettingChangedEventArgs> _onConfigSettingChanged;
        /// <summary>BepInEx rewrites the whole config file on each change (1.9-5.1 ms an F11 press); key presses save once, after this.</summary>
        private const float SaveDelay = 0.5f;
        private string _filterChoicesWritten;   // the filter list last written to the config file
        private int _filterRevisionSeen;
        private string _skyChoicesWritten;
        private int _skyRevisionSeen;
        private NoticeOverlay _noticeOverlay;
        private static readonly DateTime MissingFileTime = DateTime.FromFileTimeUtc(0);
        // Chat messages waiting out General.NoticeDelay: the latest text of each kind, in the order the kinds came.
        private readonly Dictionary<string, string> _pendingNotices = new Dictionary<string, string>();
        private readonly List<string> _pendingKinds = new List<string>();
        private float _noticesDueAt;
        // Time.timeAsDouble deadline until which Chat stays visible in no-HUD modes so LightGreen's notice can fade out.
        private double _chatVisibleUntil;
        private bool _capturingScreenshot;

        private void Awake()
        {
            useGUILayout = false;
            _instance = this;
            Log = Logger;
            CoreLog.Source = Logger;
            PresetStore.Load(Log);
            FilterStore.Load(Log);
            SkyStore.Load(Log);
            Settings.Bind(Config);
            _filterChoicesWritten = string.Join(", ", FilterChoices.Current());   // Bind just wrote these
            _filterRevisionSeen = FilterStore.Revision;
            _skyChoicesWritten = string.Join(", ", SkyChoices.Current());
            _skyRevisionSeen = SkyStore.Revision;
            GameEvents.Hook(Log);
            _harmony = new Harmony(Guid);

            // The weather's share of the sky, then the time of day: the others take its sun, sky and colours.
            _volumes = new VolumeLayer(_environment, _filter);
            _features.Add(new WeatherSky(_environment));
            _features.Add(_environment);
            _skyline = new SkylineSystem(_environment);
            _features.Add(_skyline);  // after EnvironmentController (uses its sun/darkness/weather state and skybox override)
            _features.Add(_filter);   // before the volumes, which take its colour table
            _features.Add(_volumes);
            var materials = new MaterialTuner(_environment);
            _planarReflections = new PlanarReflections(materials);
            materials.SetPlanarActiveCheck(() => _planarReflections.IsPlanarActive);
            _features.Add(materials);
            _features.Add(_planarReflections);
            _features.Add(_shadows);
            // GrassToggle runs before AmbientOcclusion so AO knows this frame whether grass is hidden.
            _features.Add(_grass);
            _occlusion = new AmbientOcclusion(_grass);
            _features.Add(_occlusion);
            // The lights: each asks the pool for this frame's lights, then the pool hands them out.
            _effectLights = new EffectLights(_lightPool, _environment);
            _features.Add(_effectLights);
            _features.Add(new LightningLights(_lightPool));
            _features.Add(new CityNight(_lightPool, _environment, materials));
            _features.Add(new BallGlow(_environment));
            _features.Add(_lightPool);
            // Weather.
            _rain = new Rain(_environment);
            _features.Add(_rain);
            _cartoonRain = new CartoonRain(_environment);
            _features.Add(_cartoonRain);
            _snow = new Snow(_environment);
            _features.Add(_snow);
            _features.Add(_footprints);
            _features.Add(_scorchMarks);
            _features.Add(_tireTracks);
            _features.Add(_ballTrailColor);

            EffectLights.ApplyPatches(_harmony, Log);
            PlanarReflections.ApplyPatches(_harmony, Log);
            new PatchModule(typeof(LightningLights.StrikePatch), "Hook: Lightning strikes").TryApply(_harmony, Log);
            new PatchModule(typeof(Footprints.StepPatch), "Hook: Footsteps").TryApply(_harmony, Log);
            new PatchModule(typeof(Footprints.EffectPatch), "Hook: Footprint effects").TryApply(_harmony, Log);
            new PatchModule(typeof(ScorchMarks.EffectPatch), "Hook: Scorch marks").TryApply(_harmony, Log);
            new PatchModule(typeof(ScorchMarks.DecalEnablePatch), "Hook: Scorch decal enable").TryApply(_harmony, Log);
            new PatchModule(typeof(ScorchMarks.DecalUpdatePatch), "Hook: Scorch decal update").TryApply(_harmony, Log);
            new PatchModule(typeof(TireTracks.TrackPatch), "Hook: Golf cart tire tracks").TryApply(_harmony, Log);
            new PatchModule(typeof(TireTracks.UpdateMeshPatch), "Hook: Golf cart tire track culling").TryApply(_harmony, Log);
            BallTrailColor.ApplyPatches(_harmony, Log);
            FallingWeather.CameraHooked =
                new PatchModule(typeof(FallingWeather.CameraPostPatch), "Hook: Weather camera sync").TryApply(_harmony, Log);
            GrassToggle.Hooked = new PatchModule(typeof(GrassToggle.DrawPatch), "Hook: Grass drawing").TryApply(_harmony, Log);
            GrassFreeDepth.GrassHooked =
                new PatchModule(typeof(GrassFreeDepth.GrassPatch), "Hook: Grass material").TryApply(_harmony, Log);
            GrassFreeDepth.HTraceHooked =
                new PatchModule(typeof(GrassFreeDepth.HTracePatch), "Hook: Ambient occlusion depth").TryApply(_harmony, Log);
            new PatchModule(typeof(AmbientOcclusion.RendererFeaturePatch), "Hook: Ambient occlusion keyword").TryApply(_harmony, Log);
            new PatchModule(typeof(AmbientOcclusion.MotionVectorsPatch), "Hook: Ambient occlusion motion vectors").TryApply(_harmony, Log);
            new PatchModule(typeof(HudPatches.MarkerPatch), "Hook: HUD markers").TryApply(_harmony, Log);
            new PatchModule(typeof(HudPatches.NameTagPatch), "Hook: HUD name tags").TryApply(_harmony, Log);
            new PatchModule(typeof(HudPatches.PopupPatch), "Hook: HUD pop-up words").TryApply(_harmony, Log);
            BallGlow.Hooked = new PatchModule(typeof(BallGlow.AwakePatch), "Hook: Balls made").TryApply(_harmony, Log);
            new PatchModule(typeof(ConfigSavePatch), "Hook: Config saves").TryApply(_harmony, Log);
            _hud.Hook();

            // A new map or hole: each feature that holds the old one's things lets go of them (IMapAware).
            GameEvents.BiomeChanged += biome =>
            {
                Log.LogInfo($"Biome: {biome}.");
                ForgetLogged("hole:");
                HudPatches.PruneMarkers();
                _features.OnBiomeChanged();
                _hud.Rescan();
            };
            GameEvents.HoleChanged += () =>
            {
                HudPatches.PruneMarkers();
                _hud.Rescan();
                _features.OnHoleChanged();
            };
            GameEvents.GraphicsSettingsApplied += _shadows.OnGameApplied;
            GameEvents.GraphicsSettingsApplied += _lightPool.OnGraphicsSettingsApplied;
            GameEvents.GraphicsSettingsApplied += _planarReflections.OnGraphicsSettingsApplied;
            PresetStore.Reloaded += _environment.OnPresetsReloaded;
            _onTimeChanged = (_, __) => Notify("time", $"Time of day: {Settings.Time.Value}");
            _onSkyChanged = (_, __) => Notify("skyline", $"Skyline: {Settings.Skyline.Value}");
            _onFilterChanged = (_, __) => Notify("filter", $"Filter: {Settings.Filter.Value}");
            _onEnabledChanged = (_, __) =>
                Log.LogInfo(Settings.Enabled.Value ? "Enabled." : "Disabled ([1. General] Enabled = false): the game's own look.");
            _onConfigSettingChanged = OnConfigSettingChanged;
            Settings.Time.SettingChanged += _onTimeChanged;
            Settings.Skyline.SettingChanged += _onSkyChanged;
            Settings.Filter.SettingChanged += _onFilterChanged;
            Settings.Enabled.SettingChanged += _onEnabledChanged;
            Config.SettingChanged += _onConfigSettingChanged;
            // One weather at a time (Weather.Start); each change says what's falling now.
            Weather.Start(notice => Notify("weather", notice));

            if (Application.unityVersion != ExpectedUnity)
                Log.LogWarning($"The game runs Unity {Application.unityVersion}; this LightGreen was made for {ExpectedUnity} " +
                               "(Super Battle Golf 1.5.1-868). The game may have updated: some effects may not work until LightGreen does too.");

            string hudKeyNote = Settings.HudKey.Value != Key.None ? $", {Settings.HudKey.Value} toggles HUD/no HUD" : "";
            string shotKeyNote = Settings.ScreenshotKey.Value != Key.None ? $", {Settings.ScreenshotKey.Value} saves a clean HUD-free screenshot" : "";
            Log.LogInfo($"{Name} {Version} loaded: {Application.productName} {Application.version}, Unity {Application.unityVersion}. " +
                        $"{_features.Count} features. {Settings.ToggleKey.Value} steps views (on, HUD only, off, on no HUD, off no HUD; Shift goes back){hudKeyNote}, " +
                        $"{Settings.TimeKey.Value} changes the time of day, {Settings.WeatherKey.Value} steps the weather (clear, rain, cartoon rain, snow), " +
                        $"{Settings.SkyKey.Value} steps skylines (Shift goes back), {Settings.FilterKey.Value} changes the photo filter{shotKeyNote}." +
                        (Settings.Enabled.Value ? "" : " (Off: [1. General] Enabled = false.)"));
        }

        private static readonly int HousekeepingTiming = WorkTiming.Part("Keys and config");

        private void Update()
        {
            WorkTiming.LogLongFrames = Settings.TimingLog.Value;
            WorkTiming.NextFrame();
            long start = WorkTiming.Now;
            try
            {
                if (!_capturingScreenshot && _pendingKinds.Count > 0 && Time.unscaledTime >= _noticesDueAt) FlushNotices();
                if (_savePending && Time.unscaledTime >= _saveDue) SaveNow();
                bool pollFast = Settings.Enabled.Value && GameEvents.InHole;
                ReloadConfigIfEdited();
                PresetStore.Poll();
                FilterStore.Poll(pollFast);
                if (FilterStore.Revision != _filterRevisionSeen) SyncFilterChoices();
                SkyStore.Poll(pollFast);
                if (SkyStore.Revision != _skyRevisionSeen) SyncSkyChoices();
                Vr.Poll();
                ReadKeys();
            }
            catch (Exception e)
            {
                CoreLog.FailedOnce("plugin:housekeeping", "LightGreen housekeeping hit an unexpected error", e);
            }
            WorkTiming.Add(HousekeepingTiming, start);

            if (Settings.Enabled.Value && VisualsOn) _features.Apply();
            else _features.Restore();
            // The [HUD] sizes (or no-HUD override) are applied just before the HUD is drawn (HudScaler).
            SyncHudState();
        }

        private void SyncHudState()
        {
            if (_capturingScreenshot)
            {
                HudScaler.SetState(active: true, hideAll: true, keepChat: false);
                return;
            }
            bool enabled = Settings.Enabled.Value;
            bool hideAll = enabled && HideAllHud;
            if (!hideAll) _chatVisibleUntil = 0d;
            bool chatOpen = hideAll && CheckChatOpen();
            bool keepChat = hideAll && (Time.timeAsDouble < _chatVisibleUntil || chatOpen);
            HudScaler.SetState(enabled && _view != View.Off, hideAll, keepChat);
        }

        private static string ViewLabel(View view)
        {
            switch (view)
            {
                case View.On: return "on";
                case View.HudOnly: return "HUD only";
                case View.Off: return "off";
                case View.OnNoHud: return "on, no HUD";
                case View.OffNoHud: return "off, no HUD";
                default: return "on";
            }
        }

        private void ReadKeys()
        {
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null || !Settings.Enabled.Value) return;
            // Ignore Ctrl/Alt-modified combos (third-party overlays/OS shortcuts); Shift is used for reverse stepping.
            if (keyboard.ctrlKey.isPressed || keyboard.altKey.isPressed) return;
            bool toggle = Pressed(keyboard, Settings.ToggleKey.Value);
            bool hud = Pressed(keyboard, Settings.HudKey.Value);
            bool screenshot = !_capturingScreenshot && Pressed(keyboard, Settings.ScreenshotKey.Value);
            bool visuals = VisualsOn;
            bool time = visuals && Pressed(keyboard, Settings.TimeKey.Value);
            bool weather = visuals && Pressed(keyboard, Settings.WeatherKey.Value);
            bool sky = visuals && Pressed(keyboard, Settings.SkyKey.Value);
            bool filter = visuals && Pressed(keyboard, Settings.FilterKey.Value);
            if (!toggle && !hud && !screenshot && !time && !weather && !sky && !filter) return;
            if (TypingInUi()) return;
            if (toggle)
            {
                bool back = keyboard.shiftKey.isPressed;
                int step = back ? -1 : 1;
                _view = (View)(((int)_view + step + ViewCount) % ViewCount);
                if (_view == View.HudOnly) _lastVanillaHudView = View.HudOnly;
                else if (_view == View.Off || _view == View.OffNoHud) _lastVanillaHudView = View.Off;
                // Sync HUD flags before Notify so NoticeDelay = 0 reflects the new HUD/chat visibility immediately.
                SyncHudState();
                string state = ViewLabel(_view);
                Log.LogInfo(state + (back ? " (ToggleKey with Shift)" : ""));
                Notify("toggle", state);
            }
            else if (hud)
            {
                switch (_view)
                {
                    case View.On:
                        _view = View.OnNoHud;
                        break;
                    case View.OnNoHud:
                        _view = View.On;
                        break;
                    case View.HudOnly:
                        _lastVanillaHudView = View.HudOnly;
                        _view = View.OffNoHud;
                        break;
                    case View.Off:
                        _lastVanillaHudView = View.Off;
                        _view = View.OffNoHud;
                        break;
                    case View.OffNoHud:
                        _view = _lastVanillaHudView;
                        break;
                }
                SyncHudState();
                string state = ViewLabel(_view);
                Log.LogInfo(state + " (HudKey)");
                Notify("toggle", state);
            }
            if (time && VisualsOn)
            {
                TimeOfDay before = Settings.Time.Value;
                if (OwnWrite(() => { EnvironmentController.StepTime(); return Settings.Time.Value != before; }))
                {
                    _dirtyTime = true;
                    _pendingTime = Settings.Time.Value;
                }
                Log.LogInfo($"Time of day: {Settings.Time.Value}");
            }
            if (weather && VisualsOn)
            {
                WeatherKind before = Weather.Current;
                float beforeStrength = Weather.Strength;
                if (OwnWrite(() => { Weather.Step(); return Weather.Current != before || Weather.Strength != beforeStrength; }))
                {
                    _dirtyWeather = true;
                    _pendingWeatherKind = Weather.Current;
                    _pendingWeatherStrength = Weather.Strength;
                }
                Log.LogInfo($"{Weather.Notice()} (WeatherKey).");
            }
            if (sky && VisualsOn)
            {
                bool back = keyboard.shiftKey.isPressed;
                string before = Settings.Skyline.Value;
                string next = SkyStore.Step(before, back ? -1 : 1);
                if (OwnWrite(() => { Settings.Skyline.Value = next; return !string.Equals(before, Settings.Skyline.Value, StringComparison.Ordinal); }))
                {
                    _dirtySky = true;
                    _pendingSky = Settings.Skyline.Value;
                }
                else if (SkyStore.Names.Count == 0)
                {
                    Notify("skyline", "Skyline: Off (add .jpg/.png files to BepInEx/config/LightGreen.skies)");
                }
                Log.LogInfo($"Skyline: {Settings.Skyline.Value} (SkyKey{(back ? " with Shift" : "")}).");
            }
            if (filter && VisualsOn)
            {
                bool back = keyboard.shiftKey.isPressed;
                string before = Settings.Filter.Value;
                string next = PhotoFilter.Step(before, back ? -1 : 1);
                // Applied immediately in memory and written once after SaveDelay (OwnWrite).
                if (OwnWrite(() => { Settings.Filter.Value = next; return !string.Equals(before, Settings.Filter.Value, StringComparison.Ordinal); }))
                {
                    _dirtyFilter = true;
                    _pendingFilter = Settings.Filter.Value;
                }
                Log.LogInfo($"Photo filter: {Settings.Filter.Value} (FilterKey{(back ? " with Shift" : "")}).");
            }
            if (screenshot)
            {
                _capturingScreenshot = true;
                StartCoroutine(CaptureCleanScreenshot());
            }
        }

        private static string ScreenshotFolder()
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            return !string.IsNullOrWhiteSpace(pictures)
                ? Path.Combine(pictures, "Super Battle Golf")
                : Path.Combine(Paths.GameRootPath, "Screenshots");
        }

        private readonly HashSet<string> _recentScreenshots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private IEnumerator CaptureCleanScreenshot()
        {
            string fullPath = null;
            string fileName = null;
            try
            {
                try
                {
                    string folder = ScreenshotFolder();
                    Directory.CreateDirectory(folder);
                    if (_recentScreenshots.Count > 64) _recentScreenshots.Clear();
                    fullPath = SafeFile.UniquePath(
                        folder,
                        "LightGreen_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff"),
                        ".png",
                        p => _recentScreenshots.Contains(p) || File.Exists(p));
                    _recentScreenshots.Add(fullPath);
                    fileName = Path.GetFileName(fullPath);
                    SyncHudState();
                    ScreenCapture.CaptureScreenshot(fullPath);
                }
                catch (Exception e)
                {
                    fullPath = null;
                    Log.LogWarning($"Couldn't save clean screenshot: {e.Message}");
                    Notify("screenshot", "Couldn't save screenshot");
                }
                if (fullPath != null) yield return new WaitForEndOfFrame();
            }
            finally
            {
                _capturingScreenshot = false;
                SyncHudState();
            }

            if (fullPath != null)
            {
                Log.LogInfo($"Clean screenshot saved: {fullPath}");
                Notify("screenshot", $"Saved {fileName}");
            }
        }

        private static bool _chatOpenBroken;

        /// <summary>Kept out of line so a game update renaming TextChatUi.IsOpen throws inside CheckChatOpen's try/catch.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsChatOpen() => TextChatUi.IsOpen;

        private static bool CheckChatOpen()
        {
            if (_chatOpenBroken) return false;
            try
            {
                return IsChatOpen();
            }
            catch (Exception e)
            {
                _chatOpenBroken = true;
                CoreLog.FailedOnce("keys:chat", "Couldn't check whether the chat box is open", e);
                return false;
            }
        }

        /// <summary>True when the player is typing in chat, a uGUI input field, or an IMGUI text box (e.g. config overlays).</summary>
        private static bool TypingInUi()
        {
            if (CheckChatOpen()) return true;
            try
            {
                int imguiControl = GUIUtility.keyboardControl;
                if (imguiControl != 0)
                {
                    try
                    {
                        if (GUIUtility.QueryStateObject(typeof(TextEditor), imguiControl) != null) return true;
                    }
                    catch (KeyNotFoundException)
                    {
                        // Unity's GUIStateObjects.QueryStateObject indexes its dictionary directly and throws when a
                        // non-text IMGUI control (button, slider, toggle) owns keyboardControl.
                    }
                }
                EventSystem events = EventSystem.current;
                GameObject selected = events != null ? events.currentSelectedGameObject : null;
                if (selected == null) return false;
                if (selected.TryGetComponent(out TMP_InputField tmp) && tmp.isFocused) return true;
                if (selected.TryGetComponent(out InputField legacy) && legacy.isFocused) return true;
            }
            catch (Exception e)
            {
                CoreLog.FailedOnce("keys:typing", "Couldn't check whether a chat or text box is open", e);
            }
            return false;
        }

        /// <summary>
        /// Tracks in-process BepInEx ConfigFile.Save() calls for LightGreen's own config (e.g. ReConfig batch-saving with
        /// SaveOnConfigSet = false) so ReloadConfigIfEdited doesn't redundantly reload edits already in memory.
        /// </summary>
        [HarmonyPatch(typeof(ConfigFile), nameof(ConfigFile.Save))]
        private static class ConfigSavePatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Config save hook");

            private static void Postfix(ConfigFile __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    Plugin plugin = _instance;
                    if (plugin == null || !ReferenceEquals(__instance, plugin.Config)) return;
                    plugin.RecordOwnConfigWrite();
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        private void RecordOwnConfigWrite()
        {
            try
            {
                if (System.IO.File.Exists(Config.ConfigFilePath))
                    _configWriteTime = System.IO.File.GetLastWriteTimeUtc(Config.ConfigFilePath);
            }
            catch
            {
                // Ignored: the regular poll will catch up if needed.
            }
        }

        /// <summary>
        /// Fallback for in-game config editors that save synchronously via SaveOnConfigSet if ConfigSavePatch isn't active.
        /// </summary>
        private void OnConfigSettingChanged(object sender, SettingChangedEventArgs args)
        {
            if (_inOwnWrite || _reloadingConfig || !Config.SaveOnConfigSet) return;
            RecordOwnConfigWrite();
        }

        /// <summary>
        /// Makes a hotkey change in memory with immediate disk writes suppressed, scheduling one debounced save
        /// (<see cref="SaveDelay"/> after the last change). Returns true when a setting actually changed.
        /// </summary>
        private bool OwnWrite(Func<bool> change)
        {
            bool saving = Config.SaveOnConfigSet;
            Config.SaveOnConfigSet = false;
            _inOwnWrite = true;
            bool changed;
            try
            {
                changed = change();
            }
            finally
            {
                _inOwnWrite = false;
                Config.SaveOnConfigSet = saving;
            }
            if (!changed) return false;
            _savePending = true;
            _saveRetries = 0;
            _saveDue = Time.unscaledTime + SaveDelay;
            return true;
        }

        /// <summary>
        /// Writes the config file now, preserving any external edit made during the debounce window before applying the
        /// pending hotkey changes, and records the new timestamp as LightGreen's own write.
        /// </summary>
        private void SaveNow(bool allowRetry = true)
        {
            _savePending = false;
            bool dirtyTime = _dirtyTime, dirtyWeather = _dirtyWeather, dirtySky = _dirtySky, dirtyFilter = _dirtyFilter;
            try
            {
                if (_configWriteTime != default && System.IO.File.Exists(Config.ConfigFilePath))
                {
                    DateTime onDisk = System.IO.File.GetLastWriteTimeUtc(Config.ConfigFilePath);
                    if (onDisk != _configWriteTime)
                    {
                        bool saving = Config.SaveOnConfigSet;
                        Config.SaveOnConfigSet = false;
                        _reloadingConfig = true;
                        _inOwnWrite = true;
                        _suppressNotices = true;
                        try
                        {
                            Config.Reload();
                            if (dirtyTime) Settings.Time.Value = _pendingTime;
                            if (dirtyWeather) ApplyPendingWeather();
                            if (dirtySky) Settings.Skyline.Value = _pendingSky;
                            if (dirtyFilter) Settings.Filter.Value = _pendingFilter;
                        }
                        finally
                        {
                            _suppressNotices = false;
                            _inOwnWrite = false;
                            _reloadingConfig = false;
                            Config.SaveOnConfigSet = saving;
                        }
                    }
                }
                Config.Save();
                _dirtyTime = _dirtyWeather = _dirtySky = _dirtyFilter = false;
                _saveRetries = 0;
                _configWriteTime = System.IO.File.GetLastWriteTimeUtc(Config.ConfigFilePath);
            }
            catch (System.IO.IOException e) when (allowRetry && _saveRetries < MaxSaveRetries)
            {
                _saveRetries++;
                _savePending = true;
                _saveDue = Time.unscaledTime + SaveDelay;
                Log.LogWarning($"Couldn't save the config file ({e.Message}); retrying ({_saveRetries}/{MaxSaveRetries}).");
            }
            catch (Exception e)
            {
                _dirtyTime = _dirtyWeather = _dirtySky = _dirtyFilter = false;
                _saveRetries = 0;
                Log.LogWarning($"Couldn't save the config file: {e}");
            }
        }

        private void ApplyPendingWeather()
        {
            Settings.Rain.Value = _pendingWeatherKind == WeatherKind.Rain ? _pendingWeatherStrength : 0f;
            Settings.CartoonRain.Value = _pendingWeatherKind == WeatherKind.CartoonRain ? _pendingWeatherStrength : 0f;
            Settings.Snow.Value = _pendingWeatherKind == WeatherKind.Snow ? _pendingWeatherStrength : 0f;
        }

        private static readonly System.Collections.Generic.Dictionary<string, string> Logged =
            new System.Collections.Generic.Dictionary<string, string>();

        /// <summary>
        /// Logs a status line only when it says something new for its key, so switching LightGreen off and on
        /// (ToggleKey) doesn't repeat it. Keys starting "hole:" are forgotten when the biome changes.
        /// </summary>
        internal static void LogChange(string key, string message)
        {
            if (Logged.TryGetValue(key, out string last) && last == message) return;
            Logged[key] = message;
            Log.LogInfo(message);
        }

        private static void ForgetLogged(string prefix)
        {
            var keys = new System.Collections.Generic.List<string>(Logged.Keys);
            foreach (string key in keys)
                if (key.StartsWith(prefix, StringComparison.Ordinal)) Logged.Remove(key);
        }

        // Keys the keyboard in use doesn't have (the Input System throws for them), found once and then skipped, so a
        // wrong key in the config costs nothing each frame. Looked at again when the keyboard changes.
        private static readonly HashSet<Key> MissingKeys = new HashSet<Key>();
        private static Keyboard _keysFor;

        private static bool Pressed(Keyboard keyboard, Key key)
        {
            if (key == Key.None) return false;
            if (keyboard != _keysFor)
            {
                _keysFor = keyboard;
                MissingKeys.Clear();
            }
            if (MissingKeys.Contains(key)) return false;
            try
            {
                return keyboard[key].wasPressedThisFrame;
            }
            catch (Exception e) when (e is ArgumentException || e is IndexOutOfRangeException || e is InvalidOperationException)
            {
                MissingKeys.Add(key);
                Log.LogWarning($"The key {key} isn't on this keyboard ({keyboard.displayName}); pick another in the [2. Keys] settings ({e.GetType().Name}).");
                return false;
            }
        }

        /// <summary>
        /// Keeps Filters.Filter's list in the config file (the dropdown in r2modman and other config editors) in step with
        /// the filters LightGreen has loaded, saving the file when a filter is added, removed or renamed.
        /// </summary>
        private void SyncFilterChoices()
        {
            _filterRevisionSeen = FilterStore.Revision;
            string choices = string.Join(", ", FilterChoices.Current());
            if (choices == _filterChoicesWritten) return;
            _filterChoicesWritten = choices;
            try
            {
                // Take in an edit to the file first, so saving doesn't write over it (not while a key press's
                // change waits to be saved: reloading would put the old value back).
                if (_configWriteTime != default && !_savePending)
                {
                    _nextConfigCheck = 0f;
                    ReloadConfigIfEdited();
                }
                SaveNow();
            }
            catch (Exception e)
            {
                Log.LogWarning($"Couldn't update the photo filter list in the config file: {e}");
            }
        }

        private void SyncSkyChoices()
        {
            _skyRevisionSeen = SkyStore.Revision;
            string choices = string.Join(", ", SkyChoices.Current());
            if (choices == _skyChoicesWritten) return;
            _skyChoicesWritten = choices;
            try
            {
                if (_configWriteTime != default && !_savePending)
                {
                    _nextConfigCheck = 0f;
                    ReloadConfigIfEdited();
                }
                SaveNow();
            }
            catch (Exception e)
            {
                Log.LogWarning($"Couldn't update the skyline list in the config file: {e}");
            }
        }

        /// <summary>Settings changed in the config file while playing take effect within a second.</summary>
        private void ReloadConfigIfEdited()
        {
            // A key press's change not saved yet: the file is still the old one, so it isn't an edit to take in.
            if (_savePending) return;
            if (Time.unscaledTime < _nextConfigCheck) return;
            _nextConfigCheck = Time.unscaledTime + 1f;
            try
            {
                DateTime written = System.IO.File.GetLastWriteTimeUtc(Config.ConfigFilePath);
                if (written == MissingFileTime) return;
                if (_configWriteTime == default)
                {
                    _configWriteTime = written;
                    return;
                }
                if (written == _configWriteTime) return;
                _reloadingConfig = true;
                try
                {
                    Config.Reload();
                }
                finally
                {
                    _reloadingConfig = false;
                }
                // Reloading can rewrite the file (BepInEx saves the values back), which would look like
                // another edit a second later: take the time after the reload.
                _configWriteTime = System.IO.File.GetLastWriteTimeUtc(Config.ConfigFilePath);
                Log.LogInfo("Config reloaded.");
            }
            catch (Exception e)
            {
                Log.LogWarning($"Couldn't reload the config: {e}");
            }
        }

        /// <summary>
        /// Says what a key or a config edit changed, where General.Notices says. For the chat, each kind of message
        /// (time, filter, weather, toggle) keeps only its latest text until no change has come for General.NoticeDelay
        /// seconds, so stepping through filters posts one line, and a time change then a filter change post two.
        /// </summary>
        private void Notify(string kind, string text)
        {
            if (_suppressNotices) return;
            switch (Settings.Notices.Value)
            {
                case NoticeTarget.Off:
                    return;
                case NoticeTarget.Screen:
                    ShowOnScreen(text);
                    return;
            }
            if (!_pendingNotices.ContainsKey(kind)) _pendingKinds.Add(kind);
            _pendingNotices[kind] = text;
            _noticesDueAt = Time.unscaledTime + Settings.NoticeDelay.Value;
            if (Settings.NoticeDelay.Value <= 0f) FlushNotices();
        }

        /// <summary>Posts the waiting messages to the chat; any the chat can't take go to the top-left corner.</summary>
        private void FlushNotices()
        {
            var onScreen = new List<string>();
            bool postedToChat = false;
            foreach (string kind in _pendingKinds)
            {
                string text = _pendingNotices[kind];
                // With the chat box hidden by [HUD] Chat = 0, show in the corner instead. In no-HUD modes with Chat > 0,
                // post to chat and keep it visible until the notice finishes fading out.
                if (HudScaler.HidesBySetting(HudPart.Chat) || !ChatNotices.TryPost(text)) onScreen.Add(text);
                else postedToChat = true;
            }
            _pendingKinds.Clear();
            _pendingNotices.Clear();
            if (postedToChat && HideAllHud)
            {
                _chatVisibleUntil = Time.timeAsDouble + ChatNotices.FadeDuration();
                SyncHudState();
            }
            if (onScreen.Count > 0) ShowOnScreen(string.Join("  ·  ", onScreen));
        }

        private void ShowOnScreen(string text)
        {
            if (_noticeOverlay == null)
            {
                _noticeOverlay = gameObject.AddComponent<NoticeOverlay>();
                _noticeOverlay.Init(this);
            }
            _noticeOverlay.Show("LightGreen: " + text, Time.unscaledTime + 2.5f);
        }

        /// <summary>
        /// Dedicated IMGUI overlay enabled only while a 2.5 s corner notice is actively visible, so Unity skips
        /// native→managed OnGUI event dispatches completely during normal gameplay and menus.
        /// </summary>
        private sealed class NoticeOverlay : MonoBehaviour
        {
            private Plugin _owner;
            private string _text;
            private float _until;
            private GUIStyle _style;

            internal void Init(Plugin owner)
            {
                useGUILayout = false;
                _owner = owner;
                enabled = false;
            }

            internal void Show(string formattedText, float until)
            {
                _text = formattedText;
                _until = until;
                enabled = true;
            }

            private void OnGUI()
            {
                if (_owner == null || _text == null || Time.unscaledTime > _until)
                {
                    _text = null;
                    enabled = false;
                    return;
                }
                if (_owner._capturingScreenshot) return;
                float scale = Screen.height / 1080f;
                if (_style == null) _style = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, richText = false };
                _style.fontSize = Mathf.RoundToInt(22 * scale);
                var rect = new Rect(24 * scale, 24 * scale, 900 * scale, 40 * scale);
                _style.normal.textColor = new Color(0f, 0f, 0f, 0.7f);
                GUI.Label(new Rect(rect.x + 2, rect.y + 2, rect.width, rect.height), _text, _style);
                _style.normal.textColor = Color.white;
                GUI.Label(rect, _text, _style);
            }
        }

        private void OnDestroy()
        {
            StopAllCoroutines();
            if (_noticeOverlay != null) { Destroy(_noticeOverlay); _noticeOverlay = null; }
            _capturingScreenshot = false;
            if (_savePending) SaveNow(allowRetry: false);   // the last key press's change, when the game quits within the delay
            _instance = null;
            PresetStore.Reloaded -= _environment.OnPresetsReloaded;
            if (Settings.Time != null && _onTimeChanged != null) Settings.Time.SettingChanged -= _onTimeChanged;
            if (Settings.Skyline != null && _onSkyChanged != null) Settings.Skyline.SettingChanged -= _onSkyChanged;
            if (Settings.Filter != null && _onFilterChanged != null) Settings.Filter.SettingChanged -= _onFilterChanged;
            if (Settings.Enabled != null && _onEnabledChanged != null) Settings.Enabled.SettingChanged -= _onEnabledChanged;
            if (Config != null && _onConfigSettingChanged != null) Config.SettingChanged -= _onConfigSettingChanged;
            Weather.Stop();
            _features.RestoreAll();
            _volumes?.Destroy();
            _skyline?.Destroy();
            _planarReflections?.Destroy();
            _filter.Destroy();
            _occlusion?.Destroy();
            _effectLights?.Destroy();
            _lightPool.Destroy();
            _rain?.Destroy();
            _snow?.Destroy();
            _cartoonRain?.Destroy();
            _footprints.Destroy();
            _scorchMarks.Destroy();
            _tireTracks.Destroy();
            _ballTrailColor.Destroy();
            ParticleLayer.DestroyShared();
            _hud.Unhook();
            _harmony?.UnpatchSelf();
            GameEvents.GraphicsSettingsApplied -= _shadows.OnGameApplied;
            GameEvents.GraphicsSettingsApplied -= _lightPool.OnGraphicsSettingsApplied;
            if (_planarReflections != null) GameEvents.GraphicsSettingsApplied -= _planarReflections.OnGraphicsSettingsApplied;
            GameEvents.Unhook();
            PresetStore.Shutdown();
            FilterStore.Shutdown();
            FilterChoices.Invalidate();
            SkyStore.Shutdown();
            SkyChoices.Invalidate();
            EffectLights.ResetStatics();
            LightningLights.ResetStatics();
            BallGlow.ResetStatics();
            GrassFreeDepth.ResetStatics();
            GrassToggle.ResetStatics();
            TireTracks.ResetStatics();
            BallTrailColor.ResetStatics();
            FallingWeather.ResetStatics();
            PlanarReflections.ResetStatics();
            GameFlashes.Reset();
            GameWind.Reset();
            Vr.Reset();
            _recentScreenshots.Clear();
            Logged.Clear();
            MissingKeys.Clear();
            _keysFor = null;
            _chatOpenBroken = false;
            CoreLog.Reset();
            Log = null;
        }
    }
}
