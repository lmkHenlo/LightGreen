using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// The [9. HUD] section: each HUD group drawn at its own size, 0–100 %, 0 hiding it. Only you see it.
    /// <para>
    /// Screen elements are found from the game's HUD components on the active HUD canvases, a few times after each
    /// scene or hole loads (never on a timer: a search of the whole scene once a second made the game hitch).
    /// Singleton HUD components are read directly (O(1)) and only the few non-singleton types are queried per canvas;
    /// intermediate post-load checks (1 s, 3 s) skip when the HUD canvases haven't changed, while the final 6 s check
    /// always runs. Just before the HUD is drawn each frame (<see cref="Canvas.willRenderCanvases"/>, after the game has moved and animated it) each is scaled toward
    /// the side of the screen it's anchored to (<see cref="HudMath.Edge"/>): the item bar keeps its bottom-right
    /// corner, the progress bar its top-left. Elements that follow something on screen (crosshairs, lock-on markers)
    /// shrink about their own centre instead. What the game sets is read back every frame before it's scaled, so its
    /// own animations (the power meter's pop, the angle arc sliding to the centre) carry on, at the new size.
    /// </para>
    /// <para>
    /// A group can sit inside another (the stroke count and wind inside the progress bar, the swing wind inside the power
    /// meter). The outer one is scaled whole, its own graphics with it; the inner one is placed as if the outer one were
    /// at the game's size, then set against the outer one as scaled, so each keeps its own size and place. A container
    /// stretched over the whole screen isn't scaled itself: its children are, each toward its own side.
    /// </para>
    /// <para>
    /// The markers over the hole, balls and teammates, the name tags and the pop-up words are sized by the game every
    /// frame from their distance; those are scaled in patches (<see cref="HudPatches"/>) right after the game sizes them.
    /// </para>
    /// The lock-on markers and giant-form timers come and go; they're the children of their managers, looked at each
    /// frame. The hole's beam and the aim line aren't changed. Restore puts every element back as the game last set it.
    /// </summary>
    internal sealed class HudScaler
    {
        /// <summary>Whether the [9. HUD] sizes (or no-HUD override) apply: LightGreen enabled and ToggleKey not at off.</summary>
        internal static bool Active { get; private set; }

        /// <summary>Whether ToggleKey is in a no-HUD mode (hides all HUD groups; Chat stays visible only while a LightGreen notice fades out).</summary>
        internal static bool HideAll { get; private set; }

        /// <summary>Cached once per frame in <see cref="SetState"/> / <see cref="OnWillRenderCanvases"/> so per-marker hooks skip O(31) config scans.</summary>
        internal static bool HasAnyOverrideCached { get; private set; }

        /// <summary>While HideAll is active, keeps Chat at its [9. HUD] size until LightGreen's latest chat notice finishes fading.</summary>
        private static bool _keepChat;

        /// <summary>Updates Active, HideAll and chat grace visibility during Update(), restoring markers before PreLateUpdate when leaving no-HUD.</summary>
        internal static void SetState(bool active, bool hideAll, bool keepChat = false)
        {
            bool leavingHideAll = HideAll && (!hideAll || !active);
            Active = active;
            HideAll = active && hideAll;
            _keepChat = HideAll && keepChat;
            HasAnyOverrideCached = Active && HasAnyOverride();
            if (leavingHideAll) HudPatches.RestoreMarkers();
        }

        /// <summary>A HUD group's scale now: hidden while HideAll (except Chat during its notice fade), its setting while active, 1 otherwise.</summary>
        internal static float Scale(HudPart part) =>
            !Active ? 1f : HideAll && (part != HudPart.Chat || !_keepChat) ? HudMath.Hidden : HudMath.Scale(Settings.Hud[(int)part].Value);

        /// <summary>Whether a HUD group is hidden now (HideAll except Chat during its notice fade, or its setting at 0 while active).</summary>
        internal static bool Hides(HudPart part) =>
            Active && ((HideAll && (part != HudPart.Chat || !_keepChat)) || Settings.Hud[(int)part].Value <= 0);

        /// <summary>Whether a HUD group is explicitly hidden by its own [9. HUD] setting (ignoring HideAll).</summary>
        internal static bool HidesBySetting(HudPart part) =>
            Active && Settings.Hud[(int)part].Value <= 0;

        /// <summary>One element to scale, its group, and the other group's element it sits inside, if any.</summary>
        private struct Target
        {
            internal Transform Piece;
            internal HudPart Part;
            internal Transform Outer;   // the nearest other group's element above it, scaled before it; null if none
            internal HudPart OuterPart; // that element's group
            internal bool AboutPivot;   // shrinks about its own pivot (it follows something on screen)
            internal int Depth;         // how deep in the hierarchy: outer elements are scaled first
        }

        /// <summary>A piece as the game last set it, and as LightGreen last set it.</summary>
        private struct Held
        {
            internal Vector3 BasePosition, BaseScale, Position, Scale;
        }

        private readonly struct Container
        {
            internal readonly HudPart Part;
            internal readonly Transform Holder;
            internal readonly bool SplitTimerBars;

            internal Container(HudPart part, Transform holder, bool splitTimerBars = false)
            {
                Part = part;
                Holder = holder;
                SplitTimerBars = splitTimerBars;
            }
        }

        private readonly List<Target> _targets = new List<Target>();
        private readonly Dictionary<Transform, Held> _held = new Dictionary<Transform, Held>();
        /// <summary>Containers whose children come and go (world interact prompts, lock-on markers, timer bars), and their group.</summary>
        private readonly List<Container> _containers = new List<Container>();
        private readonly Dictionary<Transform, TimerBarUi> _timerBars = new Dictionary<Transform, TimerBarUi>();
        private readonly HashSet<int> _logged = new HashSet<int>();

        /// <summary>After a scene or hole loads the HUD may still be building: looked at immediately, then again after these delays.</summary>
        private static readonly float[] ScanDelays = { 0f, 0.2f, 1f, 3f, 6f };
        private int _scansLeft;
        private float _nextScan;
        private float _lastScan = -10f;
        private bool _wasActive;
        private bool _wasHideAll;
        private bool _hooked;
        private bool _broken;
        /// <summary>The next look goes through the HUD whatever happened (a load, or a piece destroyed).</summary>
        private bool _fullNext = true;
        /// <summary>The HUD's canvases at the last full look, and the count of objects under each then.</summary>
        private readonly List<Transform> _canvases = new List<Transform>();
        private readonly List<int> _canvasCounts = new List<int>();
        // Scratch collections reused across scans so full HUD looks don't churn garbage.
        private readonly List<Target> _scanTargets = new List<Target>();
        private readonly HashSet<Transform> _scanClaimed = new HashSet<Transform>();
        private readonly Dictionary<Transform, HudPart> _scanPartOf = new Dictionary<Transform, HudPart>();
        private readonly HashSet<Transform> _scanNow = new HashSet<Transform>();
        private readonly List<Transform> _scanStale = new List<Transform>();
        private static readonly List<Root> ScanRoots = new List<Root>();
        private static readonly List<Transform> ScanBars = new List<Transform>();
        private static readonly List<WindInfoUi> ScanWinds = new List<WindInfoUi>();
        private static readonly List<SpeedBoostWheelUi> ScanSpeedBoosts = new List<SpeedBoostWheelUi>();
        private static readonly List<Reticle> ScanReticles = new List<Reticle>();

        internal void Hook()
        {
            if (_hooked) return;
            Canvas.willRenderCanvases += OnWillRenderCanvases;
            _hooked = true;
        }

        internal void Unhook()
        {
            if (!_hooked) return;
            Canvas.willRenderCanvases -= OnWillRenderCanvases;
            _hooked = false;
            Active = false;
            HideAll = false;
            HasAnyOverrideCached = false;
            _keepChat = false;
            _wasActive = false;
            _wasHideAll = false;
            RestoreAll();
        }

        /// <summary>Looks for the HUD again, a few times over the next seconds (a new scene or hole).</summary>
        internal void Rescan()
        {
            _scansLeft = ScanDelays.Length;
            _nextScan = Time.unscaledTime + ScanDelays[0];
            _fullNext = true;
            // Drop cached scene transforms when inactive or at default 100 % so map/hole changes never retain old scene objects.
            if (!Active || !HasAnyOverride()) ClearCache();
        }

        private static bool HasAnyOverride()
        {
            if (HideAll) return true;
            var hud = Settings.Hud;
            for (int i = 0; i < hud.Length; i++)
                if (hud[i].Value != 100) return true;
            return false;
        }

        private static readonly int Timing = WorkTiming.Part("HUD sizes");

        private void OnWillRenderCanvases()
        {
            if (_broken) return;
            long start = WorkTiming.Now;
            try
            {
                bool hasOverride = Active && HasAnyOverride();
                HasAnyOverrideCached = hasOverride;
                if (!hasOverride)
                {
                    if (_held.Count > 0 || HudPatches.HasScaledMarkers) RestoreHeld();
                    _wasActive = false;
                    _wasHideAll = false;
                    return;
                }
                if (!_wasActive)
                {
                    _wasActive = true;
                    // Reuse cached targets across F8 Off toggles on the same hole (chat notices change canvas.hierarchyCount,
                    // so don't force a rescan unless the cache was cleared on hole/biome change or a target went null).
                    if (_targets.Count == 0)
                    {
                        Rescan();
                        _nextScan = 0f;
                    }
                }
                else if (HudMath.ShouldRescanForHideAll(HideAll, _wasHideAll, _targets.Count))
                {
                    // F8 / Clean Screenshot entered in a lobby/menu after Scan() cleared non-hole targets.
                    Rescan();
                    _nextScan = 0f;
                }
                else if (!HideAll && _wasHideAll && !GameEvents.InHole)
                {
                    // Exiting F8 / Clean Screenshot in a lobby/menu: restore menu UI and return to idle.
                    RestoreAll();
                }
                _wasHideAll = HideAll;
                if (Time.unscaledTime >= _nextScan) Scan();

                bool gone = false;
                foreach (Target target in _targets)
                {
                    if (target.Piece == null) gone = true;
                    else Apply(target);
                }
                foreach (Container container in _containers)
                {
                    if (container.Holder == null) { gone = true; continue; }
                    // By index: a foreach over a Transform makes a new enumerator each frame.
                    Transform holder = container.Holder;
                    for (int c = 0; c < holder.childCount; c++)
                    {
                        Transform child = holder.GetChild(c);
                        if (!child.gameObject.activeInHierarchy)
                        {
                            if (_held.ContainsKey(child)) Restore(child);
                            continue;
                        }
                        HudPart part = container.SplitTimerBars ? CachedTimerBarPart(child) : container.Part;
                        Apply(new Target { Piece = child, Part = part, AboutPivot = true });
                    }
                }
                // Something was destroyed: look again, at most every two seconds.
                if (gone && _scansLeft == 0 && Time.unscaledTime >= _lastScan + 2f)
                {
                    _nextScan = 0f;
                    _fullNext = true;
                }
            }
            catch (Exception e)
            {
                _broken = true;
                Plugin.Log.LogError($"[FAILED] HUD sizes: {e}\nThe HUD is back at the game's size until the game restarts.");
                try { RestoreAll(); } catch { /* nothing more to do */ }
            }
            finally
            {
                WorkTiming.Add(Timing, start);
            }
        }

        // ---- Finding the HUD -------------------------------------------------------------------------------

        private readonly struct Root
        {
            internal readonly HudPart Part;
            internal readonly Transform Transform;
            internal readonly bool AboutPivot;
            internal readonly bool Own;   // its own piece even inside another element of the same group
            internal readonly bool Whole; // scaled whole even if it stretches over the screen

            internal Root(HudPart part, Transform transform, bool aboutPivot, bool own = false, bool whole = false)
            {
                Part = part;
                Transform = transform;
                AboutPivot = aboutPivot;
                Own = own;
                Whole = whole;
            }
        }

        private void Scan()
        {
            if (!GameEvents.InHole && !HideAll)
            {
                RestoreAll();
                _lastScan = Time.unscaledTime;
                _nextScan = float.PositiveInfinity;
                _scansLeft = 0;
                return;
            }
            _lastScan = Time.unscaledTime;
            if (_scansLeft > 0) _scansLeft--;
            _nextScan = _scansLeft > 0
                ? Time.unscaledTime + ScanDelays[ScanDelays.Length - _scansLeft] - ScanDelays[ScanDelays.Length - _scansLeft - 1]
                : float.PositiveInfinity;

            // Later looks after a load: skip the intermediate ones (0.2 s, 1 s, 3 s) if the HUD canvases haven't
            // changed, but keep the initial 0 s and final 6 s looks unconditional.
            if (!_fullNext && _scansLeft > 0 && Unchanged()) return;
            _fullNext = false;

            _containers.Clear();
            try
            {
                List<Root> roots = FindRoots(_containers, _canvases);
                _canvasCounts.Clear();
                foreach (Transform canvas in _canvases) _canvasCounts.Add(canvas.hierarchyCount);
                roots = Expand(Deduplicate(roots));

                _scanTargets.Clear();
                _scanClaimed.Clear();
                _scanPartOf.Clear();
                foreach (Root root in roots)
                {
                    _scanClaimed.Add(root.Transform);
                    _scanPartOf[root.Transform] = root.Part;
                }
                foreach (Root root in roots)
                    _scanTargets.Add(new Target
                    {
                        Piece = root.Transform, Part = root.Part, AboutPivot = root.AboutPivot,
                        Outer = Outer(root.Transform, _scanClaimed, _scanPartOf, out HudPart outerPart), OuterPart = outerPart,
                        Depth = Depth(root.Transform),
                    });
                // Outer elements first: an inner one is placed against its outer one as scaled this frame.
                _scanTargets.Sort((a, b) => a.Depth.CompareTo(b.Depth));

                // Pieces no longer scaled (a group split differently, or gone) go back as the game had them.
                // Keep active dynamic container children (lock-on reticles, giant-form timers) so a scan doesn't pop them back to 100%.
                _scanNow.Clear();
                foreach (Target target in _scanTargets) _scanNow.Add(target.Piece);
                foreach (Container container in _containers)
                {
                    Transform holder = container.Holder;
                    if (holder == null) continue;
                    for (int c = 0; c < holder.childCount; c++) _scanNow.Add(holder.GetChild(c));
                }
                _scanStale.Clear();
                foreach (Transform piece in _held.Keys)
                    if (piece == null || !_scanNow.Contains(piece)) _scanStale.Add(piece);
                foreach (Transform piece in _scanStale) Restore(piece);

                _targets.Clear();
                _targets.AddRange(_scanTargets);

                foreach (Root root in roots)
                    if (_logged.Add(root.Transform.GetInstanceID()))
                        Plugin.Log.LogInfo($"HUD: {root.Part} is {Path(root.Transform)}.");
            }
            finally
            {
                ScanRoots.Clear();
                ScanBars.Clear();
                ScanWinds.Clear();
                ScanSpeedBoosts.Clear();
                ScanReticles.Clear();
                _scanTargets.Clear();
                _scanClaimed.Clear();
                _scanPartOf.Clear();
                _scanNow.Clear();
                _scanStale.Clear();
            }
        }

        /// <summary>The HUD's canvases are the ones of the last full look, each with as many objects under it.</summary>
        private bool Unchanged()
        {
            if (_canvases.Count == 0) return false;
            for (int i = 0; i < _canvases.Count; i++)
            {
                Transform canvas = _canvases[i];
                if (canvas == null || !canvas.gameObject.activeInHierarchy || canvas.hierarchyCount != _canvasCounts[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// Each HUD group's element(s), from the game's HUD components: singletons are read directly (O(1)) and only
        /// the few non-singleton types are queried on the HUD's canvases, avoiding walking thousands of Image/Text
        /// MonoBehaviours (which measured 6.7-13 ms on load). Containers of pieces that come and go are added to
        /// <paramref name="containers"/>.
        /// </summary>
        private static List<Root> FindRoots(List<Container> containers, List<Transform> canvases)
        {
            canvases.Clear();
            ScanRoots.Clear();
            ScanBars.Clear();

            void Add(HudPart part, Transform transform, bool aboutPivot = false, bool own = false, bool whole = false)
            {
                if (transform != null) ScanRoots.Add(new Root(part, transform, aboutPivot, own, whole));
            }
            void AddAll(HudPart part, IEnumerable<Transform> transforms)
            {
                foreach (Transform transform in transforms) Add(part, transform);
            }

            foreach (Transform canvas in HudCanvases()) canvases.Add(canvas);
            if (canvases.Count == 0) return ScanRoots;

            bool InCanvases(Transform t)
            {
                if (t == null) return false;
                for (int i = 0; i < canvases.Count; i++)
                    if (t.IsChildOf(canvases[i])) return true;
                return false;
            }

            // Direct O(1) lookup for the SingletonBehaviour / SingletonNetworkBehaviour HUD components,
            // scoped to the active gameplay HUD canvases so lobby/menu UI isn't scaled when gameplay HUD is inactive.
            if (HoleProgressBarUi.HasInstance && HoleProgressBarUi.Instance != null && InCanvases(HoleProgressBarUi.Instance.transform))
            {
                Transform bar = HoleProgressBarUi.Instance.transform;
                Add(HudPart.ProgressBar, bar);
                ScanBars.Add(bar);
            }
            if (Hotkeys.HasInstance && Hotkeys.Instance != null && InCanvases(Hotkeys.Instance.transform))
            {
                Hotkeys hotkeys = Hotkeys.Instance;
                Add(HudPart.ItemBar, Member(hotkeys, "inventoryGroup"));
                Add(HudPart.ItemBar, Member(hotkeys, "inventoryPitchGroup"));
                Add(HudPart.ItemBar, Member(hotkeys, "cycleLeftButtonPrompt"));
                Add(HudPart.ItemBar, Member(hotkeys, "cycleRightButtonPrompt"));
                AddAll(HudPart.ItemBar, Members(hotkeys, "hotkeyUis"));
                Add(HudPart.AngleSelector, Member(hotkeys, "swingGroup"));
                Add(HudPart.AngleSelector, Member(hotkeys, "swingButtonPromptsGroup"));
                AddAll(HudPart.AngleSelector, Members(hotkeys, "swingButtonPrompts"));
            }
            if (SwingPitchUi.HasInstance && SwingPitchUi.Instance != null && InCanvases(SwingPitchUi.Instance.transform))
                Add(HudPart.AngleSelector, SwingPitchUi.Instance.transform, aboutPivot: true, own: true);
            if (SwingPowerBarUi.HasInstance && SwingPowerBarUi.Instance != null && InCanvases(SwingPowerBarUi.Instance.transform))
                Add(HudPart.PowerMeter, SwingPowerBarUi.Instance.transform);
            if (ButtonPromptManager.HasInstance && ButtonPromptManager.Instance != null && InCanvases(ButtonPromptManager.Instance.transform))
            {
                ButtonPromptManager prompts = ButtonPromptManager.Instance;
                Add(HudPart.ControlPrompts, Member(prompts, "leftCorner"));
                Add(HudPart.ControlPrompts, Member(prompts, "center"));
                // World-space interact prompts ([E] Jumbo Burger, [E] Activate) are pooled and positioned over targets
                // every frame by TargetReticleUi, so each active child is scaled about its own pivot.
                Transform worldPrompts = Member(prompts, "world");
                if (worldPrompts != null) containers.Add(new Container(HudPart.ControlPrompts, worldPrompts));
            }
            if (TextChatUi.HasInstance && TextChatUi.Instance != null && InCanvases(TextChatUi.Instance.transform))
                Add(HudPart.Chat, TextChatUi.Instance.transform);
            if (InfoFeed.HasInstance && InfoFeed.Instance != null && InCanvases(InfoFeed.Instance.transform))
                Add(HudPart.KillFeed, InfoFeed.Instance.transform);
            if (Scoreboard.HasInstance && Scoreboard.Instance != null && InCanvases(Scoreboard.Instance.transform))
                Add(HudPart.Scoreboard, Scoreboard.Instance.transform);
            if (VoiceChatIndicatorsHud.HasInstance && VoiceChatIndicatorsHud.Instance != null && InCanvases(VoiceChatIndicatorsHud.Instance.transform))
                Add(HudPart.VoiceChat, VoiceChatIndicatorsHud.Instance.transform);
            if (HoleInfoUi.HasInstance && HoleInfoUi.Instance != null && InCanvases(HoleInfoUi.Instance.transform))
                Add(HudPart.HoleBanner, HoleInfoUi.Instance.transform);
            // Whole: HoleOverviewCameraUi lazily instantiates the biome's HoleOverviewBannerUi under its "All" child
            // after load; scaling the root whole keeps the banner scaled/hidden from its very first frame without a flash.
            if (HoleOverviewCameraUi.HasInstance && HoleOverviewCameraUi.Instance != null && InCanvases(HoleOverviewCameraUi.Instance.transform))
                Add(HudPart.HoleBanner, HoleOverviewCameraUi.Instance.transform, whole: true);
            if (TeeOffCountdown.HasInstance && TeeOffCountdown.Instance != null && InCanvases(TeeOffCountdown.Instance.transform))
                Add(HudPart.TeeOffCountdown, TeeOffCountdown.Instance.transform);
            if (MatchEndCountdown.HasInstance && MatchEndCountdown.Instance != null && InCanvases(MatchEndCountdown.Instance.transform))
                Add(HudPart.HoleTimer, MatchEndCountdown.Instance.transform);
            if (NextMatchCountdown.HasInstance && NextMatchCountdown.Instance != null && InCanvases(NextMatchCountdown.Instance.transform))
                Add(HudPart.HoleTimer, NextMatchCountdown.Instance.transform);
            if (GameObjectiveMessageUi.HasInstance && GameObjectiveMessageUi.Instance != null && InCanvases(GameObjectiveMessageUi.Instance.transform))
                Add(HudPart.ObjectiveMessage, GameObjectiveMessageUi.Instance.transform);
            if (OutOfBoundsMessage.HasInstance && OutOfBoundsMessage.Instance != null && InCanvases(OutOfBoundsMessage.Instance.transform))
                Add(HudPart.StatusMessages, OutOfBoundsMessage.Instance.transform);
            if (BallStatusMessage.HasInstance && BallStatusMessage.Instance != null && InCanvases(BallStatusMessage.Instance.transform))
                Add(HudPart.StatusMessages, BallStatusMessage.Instance.transform);
            if (AheadOfBallMessage.HasInstance && AheadOfBallMessage.Instance != null && InCanvases(AheadOfBallMessage.Instance.transform))
                Add(HudPart.StatusMessages, AheadOfBallMessage.Instance.transform);
            if (TeamAutoBalanceMessageUi.HasInstance && TeamAutoBalanceMessageUi.Instance != null && InCanvases(TeamAutoBalanceMessageUi.Instance.transform))
                Add(HudPart.StatusMessages, TeamAutoBalanceMessageUi.Instance.transform);
            if (VoteKickUi.HasInstance && VoteKickUi.Instance != null && InCanvases(VoteKickUi.Instance.transform))
                Add(HudPart.VoteKick, VoteKickUi.Instance.transform);
            if (TeamProgressUi.HasInstance && TeamProgressUi.Instance != null && InCanvases(TeamProgressUi.Instance.transform))
                Add(HudPart.TeamScore, TeamProgressUi.Instance.transform);
            if (SpectatorButtonPrompts.HasInstance && SpectatorButtonPrompts.Instance != null && InCanvases(SpectatorButtonPrompts.Instance.transform))
                Add(HudPart.SpectatorPrompts, SpectatorButtonPrompts.Instance.transform);
            if (LockOnTargetUiManager.HasInstance && LockOnTargetUiManager.Instance != null && InCanvases(LockOnTargetUiManager.Instance.transform))
                containers.Add(new Container(HudPart.Reticles, LockOnTargetUiManager.Instance.transform));
            if (TimerBarUiManager.HasInstance && TimerBarUiManager.Instance != null && InCanvases(TimerBarUiManager.Instance.transform))
                containers.Add(new Container(HudPart.GiantTimer, TimerBarUiManager.Instance.transform, splitTimerBars: true));
            if (RestartPrompt.HasInstance && RestartPrompt.Instance != null && InCanvases(RestartPrompt.Instance.transform))
                Add(HudPart.RestartPrompt, RestartPrompt.Instance.transform);
            if (TargetReticleUi.HasInstance && TargetReticleUi.Instance != null && InCanvases(TargetReticleUi.Instance.transform))
                Add(HudPart.Reticles, TargetReticleUi.Instance.transform, aboutPivot: true);
            if (TutorialPromptUi.HasInstance && TutorialPromptUi.Instance != null && InCanvases(TutorialPromptUi.Instance.transform))
                Add(HudPart.Hints, TutorialPromptUi.Instance.transform);
            if (TutorialObjectiveUi.HasInstance && TutorialObjectiveUi.Instance != null && InCanvases(TutorialObjectiveUi.Instance.transform))
                Add(HudPart.Hints, TutorialObjectiveUi.Instance.transform);
            if (QuickChat.HasInstance && QuickChat.Instance != null)
            {
                Transform quickChat = Member(QuickChat.Instance, "quickChat");
                if (quickChat != null && InCanvases(quickChat)) Add(HudPart.QuickChat, quickChat, whole: true);
            }
            if (ReticleManager.HasInstance && ReticleManager.Instance != null)
            {
                Transform disallowed = Member(ReticleManager.Instance, "disallowedReticle");
                if (disallowed != null && InCanvases(disallowed)) Add(HudPart.Reticles, disallowed, aboutPivot: true);
            }

            // Typed queries for the non-singleton HUD components (and all Reticles, even if sibling or reparented):
            // Unity filters by class ID in C++ instead of marshalling thousands of Image/TMP_Text MonoBehaviours.
            for (int i = 0; i < canvases.Count; i++)
            {
                ScanReticles.Clear();
                canvases[i].GetComponentsInChildren(true, ScanReticles);
                for (int r = 0; r < ScanReticles.Count; r++)
                    if (ScanReticles[r] != null) Add(HudPart.Reticles, ScanReticles[r].transform, aboutPivot: true);

                ScanWinds.Clear();
                canvases[i].GetComponentsInChildren(true, ScanWinds);
                for (int w = 0; w < ScanWinds.Count; w++)
                {
                    WindInfoUi wind = ScanWinds[w];
                    if (wind == null) continue;
                    bool inBar = false;
                    for (int b = 0; b < ScanBars.Count; b++)
                        if (wind.transform.IsChildOf(ScanBars[b])) { inBar = true; break; }
                    if (!inBar) Add(HudPart.SwingWind, wind.transform);
                }

                ScanSpeedBoosts.Clear();
                canvases[i].GetComponentsInChildren(true, ScanSpeedBoosts);
                for (int s = 0; s < ScanSpeedBoosts.Count; s++)
                    if (ScanSpeedBoosts[s] != null) Add(HudPart.SpeedBoost, ScanSpeedBoosts[s].transform);
            }
            ScanReticles.Clear();
            ScanWinds.Clear();
            ScanSpeedBoosts.Clear();
            ScanBars.Clear();

            return ScanRoots;
        }

        /// <summary>The HUD's canvases: the gameplay screen-space UI (the one shown, or the Driving Range's).</summary>
        private static IEnumerable<Transform> HudCanvases()
        {
            if (GameplayScreenspaceUiCanvas.HasInstance && GameplayScreenspaceUiCanvas.Instance != null &&
                GameplayScreenspaceUiCanvas.Instance.gameObject.activeInHierarchy)
            {
                yield return GameplayScreenspaceUiCanvas.Instance.transform.root;
                yield break;
            }
            var seen = new HashSet<Transform>();
            foreach (GameplayScreenspaceUiCanvas canvas in
                     Object.FindObjectsByType<GameplayScreenspaceUiCanvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (canvas != null && seen.Add(canvas.transform.root)) yield return canvas.transform.root;
            if (seen.Count > 0) yield break;
            // Not found by its component: the progress bar's canvas instead.
            if (HoleProgressBarUi.HasInstance && HoleProgressBarUi.Instance != null &&
                HoleProgressBarUi.Instance.gameObject.activeInHierarchy)
            {
                yield return HoleProgressBarUi.Instance.transform.root;
                yield break;
            }
            foreach (HoleProgressBarUi bar in Object.FindObjectsByType<HoleProgressBarUi>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (bar != null && seen.Add(bar.transform.root)) yield return bar.transform.root;
        }

        /// <summary>Drops an element found twice, or inside another element of the same group.</summary>
        private static List<Root> Deduplicate(List<Root> roots)
        {
            var kept = new List<Root>();
            var seen = new HashSet<Transform>();
            foreach (Root root in roots)
            {
                if (!seen.Add(root.Transform)) continue;
                bool inside = false;
                if (!root.Own)
                    foreach (Root other in roots)
                        if (other.Part == root.Part && other.Transform != root.Transform && root.Transform.IsChildOf(other.Transform))
                        {
                            inside = true;
                            break;
                        }
                if (!inside) kept.Add(root);
            }
            return kept;
        }

        /// <summary>
        /// A container stretched over its whole parent (the screen, usually) isn't scaled itself, or everything in it
        /// would slide toward the middle: its children are, each toward its own side. Up to three levels deep.
        /// </summary>
        private static List<Root> Expand(List<Root> roots)
        {
            var claimed = new HashSet<Transform>();
            foreach (Root root in roots) claimed.Add(root.Transform);
            var result = new List<Root>();
            foreach (Root root in roots)
            {
                if (root.Whole) result.Add(root);
                else Expand(root.Part, root.Transform, root.AboutPivot, 0, claimed, result);
            }
            return result;
        }

        private static void Expand(HudPart part, Transform transform, bool aboutPivot, int depth, HashSet<Transform> claimed, List<Root> result)
        {
            if (depth < 3 && transform is RectTransform rect && transform.childCount > 0 &&
                HudMath.Stretched(rect.anchorMin.x, rect.anchorMax.x) && HudMath.Stretched(rect.anchorMin.y, rect.anchorMax.y))
            {
                // A child that is another group's element is that group's.
                foreach (Transform child in transform)
                    if (!claimed.Contains(child)) Expand(part, child, aboutPivot, depth + 1, claimed, result);
                return;
            }
            result.Add(new Root(part, transform, aboutPivot));
        }

        /// <summary>The nearest other group's element above this one, or null.</summary>
        private static Transform Outer(Transform transform, HashSet<Transform> claimed, Dictionary<Transform, HudPart> partOf,
            out HudPart part)
        {
            part = default;
            for (Transform t = transform.parent; t != null; t = t.parent)
                if (claimed.Contains(t))
                {
                    part = partOf[t];
                    return t;
                }
            return null;
        }

        private static int Depth(Transform transform)
        {
            int depth = 0;
            for (Transform t = transform.parent; t != null; t = t.parent) depth++;
            return depth;
        }

        // ---- Scaling ---------------------------------------------------------------------------------------

        /// <summary>
        /// Scales one element toward its still point. An element inside another group's element (the stroke count
        /// and wind inside the progress bar, the swing wind inside the power meter) moves with the outer one, which is
        /// scaled whole, but keeps its own size: its still point goes where the outer one's scaling takes it, and its
        /// size is undone back to its own setting. With the outer one hidden there's nothing to follow, and it stays where
        /// it is with the outer one at the game's size.
        /// </summary>
        private void Apply(Target target)
        {
            Transform piece = target.Piece;
            float k = Scale(target.Part);
            Held outerHeld = default;
            bool outerScaled = target.Outer != null && _held.TryGetValue(target.Outer, out outerHeld);
            bool known = _held.TryGetValue(piece, out Held held);
            if (HudMath.CanSkipHudApply(known, outerScaled, k)) return;   // nothing to do and nothing to put back

            Vector3 position = piece.localPosition, scale = piece.localScale;
            // What the game set since our last frame becomes the base.
            bool basePosChanged = !known || !Same(position, held.Position);
            bool baseScaleChanged = !known || !SameScale(scale, held.Scale);
            if (basePosChanged) held.BasePosition = position;
            if (baseScaleChanged) held.BaseScale = scale;

            if (!outerScaled && Mathf.Approximately(k, 1f))
            {
                piece.localPosition = held.BasePosition;
                piece.localScale = held.BaseScale;
                _held.Remove(piece);
                return;
            }

            // Its scale in its parent: its own, undone through the outer element's scale when that moves it along.
            bool follow = outerScaled && !Hides(target.OuterPart);
            Vector3 factor = Vector3.one * k;
            if (follow) factor = Vector3.Scale(factor, Divide(outerHeld.BaseScale, target.Outer.localScale));
            Vector3 newScale = Vector3.Scale(held.BaseScale, factor);
            Vector3 newPosition = held.BasePosition;
            if (!target.AboutPivot && StillPoint(piece, held, target.Outer != null, out Vector3 still))
                newPosition = new Vector3(HudMath.Toward(held.BasePosition.x, still.x, factor.x),
                    HudMath.Toward(held.BasePosition.y, still.y, factor.y), HudMath.Toward(held.BasePosition.z, still.z, factor.z));
            // The outer element hidden: where it would be with the outer one at the game's size.
            if (outerScaled && !follow) AgainstOuter(target, outerHeld, ref newPosition, ref newScale);

            bool wrotePos = !Same(position, newPosition);
            bool wroteScale = !SameScale(scale, newScale);
            if (wrotePos) piece.localPosition = newPosition;
            if (wroteScale) piece.localScale = newScale;
            if (!known || basePosChanged || baseScaleChanged || wrotePos || wroteScale)
            {
                held.Position = wrotePos ? piece.localPosition : position;
                held.Scale = wroteScale ? piece.localScale : scale;
                _held[piece] = held;
            }
        }

        /// <summary>
        /// Turns a position and scale in the piece's parent, worked out as if the outer element were at the game's
        /// size, into the ones that give the same result with the outer element as scaled now. The outer element and
        /// what lies between are taken as unrotated, as the HUD is.
        /// </summary>
        private void AgainstOuter(Target target, Held o, ref Vector3 position, ref Vector3 scale)
        {
            Transform outer = target.Outer, parent = target.Piece.parent;
            Vector3 now = outer.localPosition, nowScale = outer.localScale;
            // The piece's parent in the outer element's own space: x_outer = a + b * x_parent (unchanged by its scale).
            Vector3 a = parent == outer ? Vector3.zero : outer.InverseTransformPoint(parent.position);
            Vector3 b = parent == outer ? Vector3.one : Divide(parent.lossyScale, outer.lossyScale);
            // Where the piece's pivot lands in the outer element's parent with the outer element at the game's size …
            Vector3 wanted = o.BasePosition + Vector3.Scale(o.BaseScale, a + Vector3.Scale(b, position));
            // … and the local position that lands there with it as scaled now.
            position = Divide(wanted - now - Vector3.Scale(nowScale, a), Vector3.Scale(nowScale, b));
            scale = Vector3.Scale(scale, Divide(o.BaseScale, nowScale));
        }

        private static Vector3 Divide(Vector3 a, Vector3 b) =>
            new Vector3(b.x != 0f ? a.x / b.x : a.x, b.y != 0f ? a.y / b.y : a.y, b.z != 0f ? a.z / b.z : a.z);

        /// <summary>
        /// The point in the piece's parent that stays put, from its base (as the game set it), not as scaled. On the
        /// screen: on its own rectangle, at the side it's anchored to. Inside another group's element: the point of its
        /// rectangle nearest where it's attached (its anchor on the outer one), so a readout hanging below the power
        /// meter's corner keeps its top edge there and grows downward, not up into the meter.
        /// </summary>
        private static bool StillPoint(Transform piece, Held held, bool inner, out Vector3 still)
        {
            still = default;
            if (!(piece is RectTransform rect)) return false;
            Rect r = rect.rect;
            if (inner && rect.parent is RectTransform parent && rect.localRotation == Quaternion.identity)
            {
                Rect p = parent.rect;
                Vector2 anchor = (rect.anchorMin + rect.anchorMax) * 0.5f;
                var attach = new Vector2(p.xMin + p.width * anchor.x, p.yMin + p.height * anchor.y);
                float x0 = held.BasePosition.x + held.BaseScale.x * r.xMin, x1 = held.BasePosition.x + held.BaseScale.x * r.xMax;
                float y0 = held.BasePosition.y + held.BaseScale.y * r.yMin, y1 = held.BasePosition.y + held.BaseScale.y * r.yMax;
                still = new Vector3(Mathf.Clamp(attach.x, Mathf.Min(x0, x1), Mathf.Max(x0, x1)),
                    Mathf.Clamp(attach.y, Mathf.Min(y0, y1), Mathf.Max(y0, y1)), held.BasePosition.z);
                return true;
            }
            var local = new Vector3(r.xMin + r.width * HudMath.Edge(rect.anchorMin.x, rect.anchorMax.x),
                r.yMin + r.height * HudMath.Edge(rect.anchorMin.y, rect.anchorMax.y), 0f);
            still = held.BasePosition + rect.localRotation * Vector3.Scale(held.BaseScale, local);
            return true;
        }

        private void Restore(Transform piece)
        {
            if (piece != null && _held.TryGetValue(piece, out Held held))
            {
                // Only if the game hasn't set it since: then the game's value stands.
                if (Same(piece.localPosition, held.Position)) piece.localPosition = held.BasePosition;
                if (SameScale(piece.localScale, held.Scale)) piece.localScale = held.BaseScale;
            }
            _held.Remove(piece);
        }

        private void RestoreHeld()
        {
            foreach (Transform piece in new List<Transform>(_held.Keys)) Restore(piece);
            _held.Clear();
            HudPatches.RestoreMarkers();
        }

        private void ClearCache()
        {
            _targets.Clear();
            _containers.Clear();
            _timerBars.Clear();
            _canvases.Clear();
            _canvasCounts.Clear();
        }

        internal void RestoreAll()
        {
            RestoreHeld();
            ClearCache();
        }

        private static bool Same(Vector3 a, Vector3 b) =>
            HudMath.Same(a.x, b.x) && HudMath.Same(a.y, b.y) && HudMath.Same(a.z, b.z);

        private static bool SameScale(Vector3 a, Vector3 b) =>
            HudMath.SameScale(a.x, b.x) && HudMath.SameScale(a.y, b.y) && HudMath.SameScale(a.z, b.z);

        // ---- Helpers ---------------------------------------------------------------------------------------

        private static readonly AccessTools.FieldRef<TimerBarUi, TimerBarUiSettings> TimerBarSettings = FindTimerBarSettings();

        private static AccessTools.FieldRef<TimerBarUi, TimerBarUiSettings> FindTimerBarSettings()
        {
            FieldInfo field = AccessTools.Field(typeof(TimerBarUi), "settings");
            if (field != null && typeof(TimerBarUiSettings).IsAssignableFrom(field.FieldType))
                return AccessTools.FieldRefAccess<TimerBarUi, TimerBarUiSettings>(field);
            CoreLog.Source?.LogWarning("HUD: TimerBarUi.settings isn't in this game version; wall timers will use GiantTimer.");
            return null;
        }

        private HudPart CachedTimerBarPart(Transform child)
        {
            if (TimerBarSettings == null || !TimerBarUiManager.HasInstance) return HudPart.GiantTimer;
            if (!_timerBars.TryGetValue(child, out TimerBarUi bar))
            {
                if (_timerBars.Count >= 256) _timerBars.Clear();
                child.TryGetComponent(out bar);
                _timerBars[child] = bar;
            }
            if (bar == null) return HudPart.GiantTimer;
            return HudMath.IsWallTimerSettings(TimerBarSettings(bar), TimerBarUiManager.WallStaffWallTimerSettings)
                ? HudPart.WallTimer
                : HudPart.GiantTimer;
        }

        private static readonly Dictionary<string, FieldInfo> Fields = new Dictionary<string, FieldInfo>();

        private static object Read(object owner, string field)
        {
            Type type = owner.GetType();
            string key = type.FullName + "." + field;
            if (!Fields.TryGetValue(key, out FieldInfo info))
            {
                info = AccessTools.Field(type, field);
                Fields[key] = info;
                if (info == null) Plugin.LogChange("hud:missing:" + key, $"HUD: {type.Name}.{field} isn't in this game version; that piece keeps the game's size.");
            }
            return info?.GetValue(owner);
        }

        private static Transform AsTransform(object value) =>
            value is Component component && component != null ? component.transform :
            value is GameObject gameObject && gameObject != null ? gameObject.transform : null;

        /// <summary>A component or GameObject field of a game component, as a transform.</summary>
        private static Transform Member(object owner, string field) => AsTransform(Read(owner, field));

        /// <summary>A list or array field of a game component, as transforms.</summary>
        private static IEnumerable<Transform> Members(object owner, string field)
        {
            if (!(Read(owner, field) is IEnumerable items)) yield break;
            foreach (object item in items)
            {
                Transform transform = AsTransform(item);
                if (transform != null) yield return transform;
            }
        }

        private static string Path(Transform transform)
        {
            var parts = new List<string>();
            for (Transform t = transform; t != null; t = t.parent) parts.Insert(0, t.name);
            return string.Join("/", parts);
        }
    }
}
