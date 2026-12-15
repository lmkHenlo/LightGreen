using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Dynamic lights from gameplay effects and active objects: explosions (mine, rocket, orbital laser, fireball,
    /// overloaded railgun, electromagnet shield break) light the ground and players around them with shadows; muzzle
    /// flashes, hits, bursts, camera flashes, armed mine blinks and item box spawns/pickups pop; active item boxes
    /// softly light the ground beneath them; trails, burning players, shields, charged clubs, flying fireballs,
    /// railgun overloads, switcheroo projectiles/tethers, rocket driver thrusters, lava geysers and golf cart
    /// headlights at night carry moving lights with them.
    ///
    /// Pooled VFX pass through VfxPersistentData.TryGetPooledVfxInternal followed by PoolableParticleSystem.Play(bool),
    /// while non-pooled projectiles, equipment, vehicles and geysers are tracked via isolated Harmony postfixes.
    /// When the player has turned off the game's "Explosion flashes" option, flashes rise more slowly and reach half
    /// brightness; camera flashes also soften in VR.
    /// </summary>
    internal sealed class EffectLights : IFeature, IMapAware
    {
        private readonly LightPool _pool;
        private readonly EnvironmentController _environment;

        internal EffectLights(LightPool pool, EnvironmentController environment = null)
        {
            _pool = pool;
            _environment = environment;
            _instance = this;
        }

        public string Name => "Effect lights";

        internal static void ApplyPatches(Harmony harmony, ManualLogSource log)
        {
            new PatchModule(typeof(PoolPatch), "Hook: Effects pooled").TryApply(harmony, log);
            new PatchModule(typeof(PlayedPatch), "Hook: Effects played").TryApply(harmony, log);
            new PatchModule(typeof(FireballPatch), "Hook: Fireballs").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadStartPatch), "Hook: Railgun overload start").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadProgressPatch), "Hook: Railgun overload progress").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadEndPatch), "Hook: Railgun overload end").TryApply(harmony, log);
            new PatchModule(typeof(RailgunSetTeamPatch), "Hook: Railgun team colour").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooPatch), "Hook: Switcheroo projectiles").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooTetherDataPatch), "Hook: Switcheroo tethers").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooTetherAnticipationPatch), "Hook: Switcheroo tether anticipation").TryApply(harmony, log);
            new PatchModule(typeof(GolfCartHeadlightsPatch), "Hook: Golf cart headlights").TryApply(harmony, log);
            new PatchModule(typeof(MineBlinkPatch), "Hook: Armed mine blinks").TryApply(harmony, log);
            new PatchModule(typeof(RocketDriverPatch), "Hook: Rocket driver thrusters").TryApply(harmony, log);
            new PatchModule(typeof(GeyserAnticipationPatch), "Hook: Lava geyser anticipation").TryApply(harmony, log);
            new PatchModule(typeof(GeyserEruptionPatch), "Hook: Lava geyser eruption").TryApply(harmony, log);
            new PatchModule(typeof(GeyserStopPatch), "Hook: Lava geyser stop").TryApply(harmony, log);
            new PatchModule(typeof(ItemBoxPatch), "Hook: Item boxes").TryApply(harmony, log);
        }

        public void Apply()
        {
            float strength = Settings.EffectLights.Value;
            if (!GameEvents.InHole || strength <= 0f)
            {
                Restore();
                return;
            }
            Update(_pool, strength);
        }

        public void OnBiomeChanged()
        {
            Restore();
            ClearTracked();
        }

        public void OnHoleChanged()
        {
            _pending.Clear();
            _incoming.Clear();
            _active.Clear();
            PruneTracked();
        }

        /// <summary>One effect type's light.</summary>
        private sealed class EffectLook
        {
            internal Color Color;
            internal float Intensity;   // at strength 1
            internal float Range;       // metres
            internal float Seconds;     // how long a flash lasts; for a trail, how long it fades after the effect stops
            internal bool Shadows;
            internal bool Follows;      // a trail or sustained VFX: the light rides with the effect while it plays
            internal bool VrSoft;       // soften in VR as well as when GameFlashes.Off (e.g. flash camera)
            internal bool TeamBlueRailgun;   // swap to RailgunBlue when parented to a Blue-team player
            internal float HeightOffset = 0.5f;   // vertical lift above the effect so it lights the ground without clipping close surfaces
            internal float Priority;
        }

        private const int MaxTracked = 64;
        private const int MaxItemBoxes = 128;
        private const float ItemBoxLightDistance = 100f;

        private static readonly Color Fire = new Color(1f, 0.58f, 0.28f);
        private static readonly Color FireballTravel = new Color(1f, 0.46f, 0.14f);
        private static readonly Color FireballBlue = new Color(0.35f, 0.68f, 1f);
        private static readonly Color Lava = new Color(1f, 0.42f, 0.16f);
        private static readonly Color Flash = new Color(1f, 0.82f, 0.55f);
        private static readonly Color Laser = new Color(0.62f, 0.8f, 1f);
        private static readonly Color RailgunWarm = new Color(1f, 0.54f, 0.2f);
        private static readonly Color RailgunHot = new Color(1f, 0.82f, 0.48f);
        private static readonly Color RailgunBlue = new Color(0.5f, 0.82f, 1f);
        private static readonly Color RailgunBlueHot = new Color(0.82f, 0.95f, 1f);
        private static readonly Color Shield = new Color(0.45f, 0.78f, 1f);
        private static readonly Color ShieldTint = new Color(0.18f, 0.52f, 1f);
        private static readonly Color WarmPlayerTint = new Color(1f, 0.36f, 0.08f);
        private static readonly Color Storm = new Color(0.18f, 0.68f, 1f);
        private static readonly Color CameraFlash = new Color(1f, 0.85f, 0.62f);
        private static readonly Color Ice = new Color(0.55f, 0.85f, 1f);
        private static readonly Color IceImpact = new Color(0.24f, 0.68f, 1f);
        private static readonly Color Arcane = new Color(0.72f, 0.45f, 1f);
        private static readonly Color Emerald = new Color(0.4f, 1f, 0.65f);
        private static readonly Color Cyan = new Color(0.55f, 0.9f, 1f);
        private static readonly Color BoxRegular = new Color(0.68f, 0.56f, 1f);
        private static readonly Color BoxMobility = new Color(1f, 0.48f, 0.45f);
        private static readonly Color BoxJump = new Color(1f, 0.78f, 0.25f);
        private static readonly Color MineRed = new Color(1f, 0.3f, 0.15f);
        private static readonly Color MineBlinkFallback = new Color(1f, 0.18f, 0.12f);
        private static readonly Color WallGold = new Color(1f, 0.78f, 0.45f);
        private static readonly Color Headlight = new Color(1f, 0.96f, 0.86f);
        private static readonly Vector3 LeftLampFallback = new Vector3(-0.64f, 0.85f, 1.25f);
        private static readonly Vector3 RightLampFallback = new Vector3(0.64f, 0.85f, 1.25f);
        private static readonly Vector3 CenterLampLocal = new Vector3(0f, 0.85f, 1.4f);
        private static readonly Quaternion HeadlightLeftRot = Quaternion.Euler(2f, -2f, 0f);
        private static readonly Quaternion HeadlightRightRot = Quaternion.Euler(2f, 2f, 0f);
        private static readonly Quaternion HeadlightCenterRot = Quaternion.Euler(2f, 0f, 0f);
        /// <summary>Remote carts within this many metres of the camera get both headlights; farther, one centred beam.</summary>
        private const float DualBeamDistance = 60f;
        private static readonly EffectLook MineBlinkLook = new EffectLook
        {
            Color = MineBlinkFallback,
            Intensity = 3f,
            Range = 3.5f,
            Seconds = 0.16f,
            Priority = 0.9f,
        };

        private static readonly Dictionary<VfxType, EffectLook> Looks = new Dictionary<VfxType, EffectLook>
        {
            // Explosions: the largest, with shadows.
            [VfxType.MineExplosion] = new EffectLook { Color = Fire, Intensity = 14f, Range = 14f, Seconds = 0.45f, Shadows = true, Priority = 3f },
            [VfxType.RocketLauncherRocketExplosion] = new EffectLook { Color = Fire, Intensity = 14f, Range = 15f, Seconds = 0.45f, Shadows = true, Priority = 3f },
            [VfxType.OrbitalLaserExplosion] = new EffectLook { Color = Laser, Intensity = 18f, Range = 20f, Seconds = 0.7f, Shadows = true, Priority = 3f },
            [VfxType.FireballGroundedExplosion] = new EffectLook { Color = Fire, Intensity = 14f, Range = 14f, Seconds = 0.45f, Shadows = true, Priority = 3f },
            [VfxType.FireballAerialExplosion] = new EffectLook { Color = Fire, Intensity = 14f, Range = 14f, Seconds = 0.45f, Shadows = true, Priority = 3f },
            [VfxType.RailgunOverloadExplosion] = new EffectLook { Color = RailgunWarm, Intensity = 16f, Range = 16f, Seconds = 0.55f, Shadows = true, Priority = 3f },
            [VfxType.ElectromagnetShieldBreak] = new EffectLook { Color = Shield, Intensity = 14f, Range = 14f, Seconds = 0.45f, Shadows = true, Priority = 3f },

            // Shots, beams, impacts and bursts: brief, no shadows.
            [VfxType.RocketLauncherMuzzle] = new EffectLook { Color = Flash, Intensity = 6f, Range = 6f, Seconds = 0.12f, Priority = 2f },
            [VfxType.RocketLauncherBackBlast] = new EffectLook { Color = Flash, Intensity = 5f, Range = 6f, Seconds = 0.15f, Priority = 2f },
            [VfxType.DuelingPistolMuzzle] = new EffectLook { Color = Flash, Intensity = 5f, Range = 4f, Seconds = 0.08f, Priority = 2f },
            [VfxType.FreezeBombMuzzle] = new EffectLook { Color = Ice, Intensity = 4f, Range = 4f, Seconds = 0.12f, Priority = 2f },
            [VfxType.FreezeBombImpact] = new EffectLook { Color = IceImpact, Intensity = 5.5f, Range = 7.5f, Seconds = 0.35f, HeightOffset = 0.9f, Priority = 2f },
            [VfxType.IceFrozenEntityBreak] = new EffectLook { Color = Ice, Intensity = 4.5f, Range = 5.5f, Seconds = 0.25f, Priority = 1.4f },
            [VfxType.FreezeBombPlatformBreak] = new EffectLook { Color = Ice, Intensity = 4.5f, Range = 5.5f, Seconds = 0.25f, Priority = 1.4f },
            [VfxType.RailgunShoot] = new EffectLook { Color = RailgunWarm, Intensity = 8f, Range = 8f, Seconds = 0.15f, Priority = 2f },
            [VfxType.RailgunShootEnd] = new EffectLook { Color = RailgunWarm, Intensity = 10f, Range = 11f, Seconds = 0.25f, Priority = 2.2f },
            [VfxType.RailgunPlayerHit] = new EffectLook { Color = RailgunWarm, Intensity = 7f, Range = 7f, Seconds = 0.2f, Priority = 2f },
            [VfxType.RailgunGolfCartHit] = new EffectLook { Color = RailgunWarm, Intensity = 7f, Range = 7f, Seconds = 0.2f, Priority = 2f },
            [VfxType.RailgunItemHit] = new EffectLook { Color = RailgunWarm, Intensity = 7f, Range = 7f, Seconds = 0.2f, Priority = 2f },
            [VfxType.OrbitalLaserEnd] = new EffectLook { Color = Laser, Intensity = 10f, Range = 14f, Seconds = 0.35f, Priority = 2.5f },
            [VfxType.OrbitalLaserRemoteActivation] = new EffectLook { Color = Laser, Intensity = 3f, Range = 4f, Seconds = 0.2f, Priority = 1.2f },
            [VfxType.ElectromagnetShieldHit] = new EffectLook { Color = Shield, Intensity = 7f, Range = 7f, Seconds = 0.18f, Priority = 2f },
            [VfxType.ElectromagnetShieldEnd] = new EffectLook { Color = Shield, Intensity = 4f, Range = 5f, Seconds = 0.2f, Priority = 1.2f },
            [VfxType.FlashCameraActivation] = new EffectLook { Color = CameraFlash, Intensity = 12f, Range = 12f, Seconds = 0.15f, VrSoft = true, Priority = 2.5f },
            [VfxType.FireBurningStart] = new EffectLook { Color = WarmPlayerTint, Intensity = 3.5f, Range = 7f, Seconds = 0.25f, HeightOffset = 1.5f, Priority = 1.8f },
            [VfxType.FireballActivation] = new EffectLook { Color = Fire, Intensity = 5f, Range = 5f, Seconds = 0.25f, Priority = 1.5f },
            [VfxType.RocketDriverRegularHit] = new EffectLook { Color = Fire, Intensity = 6f, Range = 6f, Seconds = 0.25f, Priority = 1.8f },
            [VfxType.RocketDriverGolfCartHit] = new EffectLook { Color = Fire, Intensity = 7f, Range = 7f, Seconds = 0.25f, Priority = 1.8f },
            [VfxType.RocketDriverPlayerLaunch] = new EffectLook { Color = Fire, Intensity = 7f, Range = 8f, Seconds = 0.3f, Priority = 1.8f },
            [VfxType.LavaSpitterSpawn] = new EffectLook { Color = Lava, Intensity = 6f, Range = 7f, Seconds = 0.25f, Priority = 1.5f },
            [VfxType.LavaSpitterGroundImpact] = new EffectLook { Color = Lava, Intensity = 10f, Range = 10f, Seconds = 0.35f, Priority = 2f },
            [VfxType.LavaSpitterAerialImpact] = new EffectLook { Color = Lava, Intensity = 10f, Range = 10f, Seconds = 0.35f, Priority = 2f },
            [VfxType.LavaImpactSmall] = new EffectLook { Color = Lava, Intensity = 2.5f, Range = 3.5f, Seconds = 0.2f, Priority = 0.9f },
            [VfxType.LavaImpactMedium] = new EffectLook { Color = Lava, Intensity = 4f, Range = 5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.LavaImpactLarge] = new EffectLook { Color = Lava, Intensity = 7f, Range = 8f, Seconds = 0.35f, Priority = 1.5f },
            [VfxType.SwitcherooMuzzle] = new EffectLook { Color = Arcane, Intensity = 5f, Range = 5f, Seconds = 0.12f, Priority = 2f },
            [VfxType.SwitcherooImpact] = new EffectLook { Color = Arcane, Intensity = 7f, Range = 7f, Seconds = 0.25f, Priority = 2f },
            [VfxType.SwitcherooTeleport] = new EffectLook { Color = Arcane, Intensity = 9f, Range = 9f, Seconds = 0.35f, Priority = 2f },
            [VfxType.SwitcherooTetherRingSpawn] = new EffectLook { Color = Arcane, Intensity = 5f, Range = 5.5f, Seconds = 0.25f, Priority = 1.5f },
            [VfxType.SwitcherooTetherBreak] = new EffectLook { Color = Arcane, Intensity = 5f, Range = 5.5f, Seconds = 0.25f, Priority = 1.5f },
            [VfxType.MineArmedStart] = new EffectLook { Color = MineRed, Intensity = 1.8f, Range = 3f, Seconds = 0.25f, Priority = 1.2f },
            [VfxType.WallSpawn] = new EffectLook { Color = WallGold, Intensity = 5f, Range = 7f, Seconds = 0.3f, Priority = 1.5f },
            [VfxType.WallDestroy] = new EffectLook { Color = WallGold, Intensity = 5f, Range = 7f, Seconds = 0.3f, Priority = 1.5f },
            [VfxType.CheckpointActivation] = new EffectLook { Color = Emerald, Intensity = 6f, Range = 7f, Seconds = 0.4f, Priority = 1.5f },
            [VfxType.JumpPadActivation] = new EffectLook { Color = Cyan, Intensity = 5f, Range = 6f, Seconds = 0.25f, Priority = 1.3f },
            [VfxType.ItemBoxSpawn] = new EffectLook { Color = BoxRegular, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.ItemBoxAcquire] = new EffectLook { Color = BoxRegular, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.MobilityBoxSpawn] = new EffectLook { Color = BoxMobility, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.MobilityBoxAcquire] = new EffectLook { Color = BoxMobility, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.JumpBoxSpawn] = new EffectLook { Color = BoxJump, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },
            [VfxType.JumpBoxAcquire] = new EffectLook { Color = BoxJump, Intensity = 4f, Range = 4.5f, Seconds = 0.25f, Priority = 1f },

            // Trails and sustained effects: a moving light while the effect plays.
            [VfxType.RocketLauncherRocketTrail] = new EffectLook { Color = Fire, Intensity = 4f, Range = 6f, Seconds = 0.25f, Follows = true, Priority = 1f },
            [VfxType.RocketDriverTrail] = new EffectLook { Color = WarmPlayerTint, Intensity = 1.9f, Range = 5f, Seconds = 0.25f, Follows = true, HeightOffset = 0.9f, Priority = 1f },
            [VfxType.FreezeBombTrail] = new EffectLook { Color = Ice, Intensity = 2.5f, Range = 4f, Seconds = 0.25f, Follows = true, Priority = 1f },
            [VfxType.LavaSpitterProjectile] = new EffectLook { Color = Lava, Intensity = 3.5f, Range = 5.5f, Seconds = 0.25f, Follows = true, Priority = 1f },
            [VfxType.FireBurningIdle] = new EffectLook { Color = WarmPlayerTint, Intensity = 2.2f, Range = 6.5f, Seconds = 0.25f, Follows = true, HeightOffset = 1.6f, Priority = 1.3f },
            [VfxType.OrbitalLaserAnticipation] = new EffectLook { Color = Laser, Intensity = 8f, Range = 11f, Seconds = 0.3f, Follows = true, Priority = 2f },
            [VfxType.ElectromagnetShield] = new EffectLook { Color = ShieldTint, Intensity = 1.6f, Range = 6.5f, Seconds = 0.25f, Follows = true, HeightOffset = 1.6f, Priority = 1.2f },
            [VfxType.RailgunChargeUpEquipment] = new EffectLook { Color = RailgunWarm, Intensity = 5.5f, Range = 6.5f, Seconds = 0.25f, Follows = true, TeamBlueRailgun = true, Priority = 1.4f },
            [VfxType.ThunderstormStrikeAnticipation] = new EffectLook { Color = Storm, Intensity = 5f, Range = 7f, Seconds = 0.2f, Follows = true, Priority = 2.2f },
            [VfxType.SwingOverchargedClub] = new EffectLook { Color = WarmPlayerTint, Intensity = 1.4f, Range = 5f, Seconds = 0.2f, Follows = true, HeightOffset = 0.9f, Priority = 0.9f },
            [VfxType.JumboBurgerGiantSwingOverchargedClub] = new EffectLook { Color = WarmPlayerTint, Intensity = 2.0f, Range = 6.5f, Seconds = 0.2f, Follows = true, HeightOffset = 1.4f, Priority = 0.9f },
        };

        /// <summary>A light being shown: where, which look, since when.</summary>
        private sealed class Active
        {
            internal EffectLook Look;
            internal Color Color;
            internal float Intensity;
            internal float Range;
            internal Vector3 Position;
            internal Transform Follow;
            internal PoolableParticleSystem Effect;
            internal float Start;
            internal bool HasPlayed;
            internal float Stopped = -1f;   // trails: when the effect stopped playing
        }

        private struct RailgunTeamState
        {
            internal RailgunEquipmentVfx Vfx;
            internal bool IsBlueTeam;
        }

        private struct RailgunState
        {
            internal RailgunEquipmentVfx Vfx;
            internal float Progress;
            internal bool IsBlueTeam;
        }

        private struct CartState
        {
            internal GolfCartVfx Cart;
            internal MeshRenderer[] ConeRenderers;
            internal Light[] StockLights;
            internal Transform LeftLamp;
            internal Transform RightLamp;
            internal bool VanillaHidden;
        }

        private struct TetherState
        {
            internal SwitcherooTetherVfx Vfx;
            internal Transform User;
            internal Transform Target;
            internal Vector3 UserOffset;
            internal Vector3 TargetOffset;
            internal bool Anticipation;
        }

        private struct ThrusterState
        {
            internal RocketDriverEquipmentVfx Vfx;
            internal float Power;
        }

        private struct GeyserState
        {
            internal GeyserVfx Vfx;
            internal bool Erupting;
        }

        private struct ItemBoxState
        {
            internal ItemSpawnerVisuals Visuals;
            internal ItemSpawnerVisualType Type;
        }

        private struct MineState
        {
            internal MineVfx Vfx;
            internal Color Color;
            internal float Pitch;
        }

        /// <summary>Pooled VFX instances checked out with a mapped light, waiting for Play(bool) after positioning.</summary>
        private readonly Dictionary<int, EffectLook> _pending = new Dictionary<int, EffectLook>();
        /// <summary>Effects seen by the play/blink postfixes since the last frame (only while EffectLights is active).</summary>
        private readonly List<Active> _incoming = new List<Active>();
        private readonly List<Active> _active = new List<Active>();
        private bool _listening;

        // Tracked continuous objects (kept current even while toggled off, so toggling back on mid-hole lights them up).
        private readonly List<Fireball> _fireballs = new List<Fireball>();
        private readonly List<RailgunState> _railguns = new List<RailgunState>();
        private readonly List<RailgunTeamState> _railgunTeams = new List<RailgunTeamState>();
        private readonly List<SwitcherooProjectile> _switcheroos = new List<SwitcherooProjectile>();
        private readonly List<TetherState> _tethers = new List<TetherState>();
        private readonly List<CartState> _headlights = new List<CartState>();
        private readonly List<ThrusterState> _thrusters = new List<ThrusterState>();
        private readonly List<GeyserState> _geysers = new List<GeyserState>();
        private readonly List<ItemBoxState> _itemBoxes = new List<ItemBoxState>();
        private readonly List<MineState> _mines = new List<MineState>();

        // The one EffectLights (made by the plugin), for the static patches.
        private static EffectLights _instance;

        /// <summary>Records pooled VFX instances whose VfxType has a light entry before the caller positions and plays them.</summary>
        [HarmonyPatch(typeof(VfxPersistentData), "TryGetPooledVfxInternal")]
        internal static class PoolPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Effect lights pool hook");

            private static void Postfix(VfxType vfxType, ref PoolableParticleSystem particleSystem, bool __result)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || !lights._listening || !__result || particleSystem == null) return;
                    if (!Looks.TryGetValue(vfxType, out EffectLook look)) return;
                    if (lights._pending.Count > 512) lights._pending.Clear();
                    lights._pending[particleSystem.GetInstanceID()] = look;
                }
                catch (Exception e)
                {
                    Guard.Fail(e);   // never let a light break the game's effect pool
                }
            }
        }

        /// <summary>Spawns the light when a tracked pooled VFX begins playing (after positioning and any Play(delay)).</summary>
        [HarmonyPatch(typeof(PoolableParticleSystem), nameof(PoolableParticleSystem.Play), new[] { typeof(bool) })]
        internal static class PlayedPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Effect lights hook");

            private static void Postfix(PoolableParticleSystem __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || !lights._listening || __instance == null) return;
                    int id = __instance.GetInstanceID();
                    if (!lights._pending.TryGetValue(id, out EffectLook look)) return;
                    lights._pending.Remove(id);
                    Color color = look.Color;
                    if (look.TeamBlueRailgun)
                    {
                        PlayerInfo player = __instance.GetComponentInParent<PlayerInfo>();
                        if (player != null && player.GetEffectiveTeam() == Team.Blue) color = RailgunBlue;
                    }
                    lights._incoming.Add(new Active
                    {
                        Look = look,
                        Color = color,
                        Intensity = look.Intensity,
                        Range = look.Range,
                        Position = __instance.transform.position,
                        Follow = look.Follows ? __instance.transform : null,
                        Effect = look.Follows ? __instance : null,
                        Start = Time.time,
                    });
                }
                catch (Exception e)
                {
                    Guard.Fail(e);   // never let a light break the game's effect
                }
            }
        }

        /// <summary>Tracks Fireball projectiles through overhead charging and flight.</summary>
        [HarmonyPatch(typeof(Fireball), "Awake")]
        internal static class FireballPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Fireball light hook");

            private static void Postfix(Fireball __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.TrackFireball(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(RailgunEquipmentVfx), nameof(RailgunEquipmentVfx.OnStartOverload))]
        internal static class RailgunOverloadStartPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Railgun overload start hook");

            private static void Postfix(RailgunEquipmentVfx __instance, Team team)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.SetRailgunOverload(__instance, 0f, addIfMissing: true, isBlueTeam: team == Team.Blue, updateTeam: true);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(RailgunEquipmentVfx), nameof(RailgunEquipmentVfx.SetOverloadProgress))]
        internal static class RailgunOverloadProgressPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Railgun overload progress hook");

            private static void Postfix(RailgunEquipmentVfx __instance, float progress)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.SetRailgunOverload(__instance, progress, addIfMissing: progress > 0.01f, isBlueTeam: false, updateTeam: false);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(RailgunEquipmentVfx), nameof(RailgunEquipmentVfx.OnEndOverload))]
        internal static class RailgunOverloadEndPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Railgun overload end hook");

            private static void Postfix(RailgunEquipmentVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.RemoveRailgunOverload(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(RailgunEquipmentVfx), nameof(RailgunEquipmentVfx.SetTeam))]
        internal static class RailgunSetTeamPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Railgun team colour hook");

            private static void Postfix(RailgunEquipmentVfx __instance, Team team)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.SetRailgunTeam(__instance, team == Team.Blue);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>Tracks flying Switcheroo projectiles (not routed through the VFX pool).</summary>
        [HarmonyPatch(typeof(SwitcherooProjectile), "Awake")]
        internal static class SwitcherooPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Switcheroo projectile light hook");

            private static void Postfix(SwitcherooProjectile __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.TrackSwitcheroo(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(SwitcherooTetherVfx), nameof(SwitcherooTetherVfx.SetData))]
        internal static class SwitcherooTetherDataPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Switcheroo tether light hook");

            private static void Postfix(SwitcherooTetherVfx __instance, Transform user, Transform target, Vector3 userOffset, Vector3 targetOffset)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.TrackTether(__instance, user, target, userOffset, targetOffset);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(SwitcherooTetherVfx), nameof(SwitcherooTetherVfx.SetAnticipationShown))]
        internal static class SwitcherooTetherAnticipationPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Switcheroo tether anticipation hook");

            private static void Postfix(SwitcherooTetherVfx __instance, bool shown)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.SetTetherAnticipation(__instance, shown);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>Tracks golf carts with headlights turned on so they cast forward cones in dark scenes.</summary>
        [HarmonyPatch(typeof(GolfCartVfx), nameof(GolfCartVfx.SetHeadlightsOn))]
        internal static class GolfCartHeadlightsPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Golf cart headlights hook");

            private static void Postfix(GolfCartVfx __instance, bool active)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.SetCartHeadlights(__instance, active);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>Tracks armed landmines as they blink so their ground light matches MineVfx.emission 1:1.</summary>
        [HarmonyPatch(typeof(MineVfx), "PlayArmedBlink")]
        internal static class MineBlinkPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Armed mine blink hook");

            private static void Postfix(MineVfx __instance, bool soundOnly, float normalizedSoundPitch, Color ___litColor)
            {
                if (Guard.Broken || soundOnly) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    float pitch = Mathf.Clamp01(normalizedSoundPitch);
                    Color blinkColor = NormalizeHdr(___litColor, MineBlinkFallback);
                    if (MineEmission != null)
                    {
                        if (GameEvents.InHole) lights.TrackMine(__instance, blinkColor, pitch);
                        return;
                    }
                    if (!lights._listening) return;
                    lights._incoming.Add(new Active
                    {
                        Look = MineBlinkLook,
                        Color = blinkColor,
                        Intensity = Mathf.Lerp(0.75f, 1.35f, pitch),
                        Range = Mathf.Lerp(2f, 2.8f, pitch),
                        Position = __instance.transform.position,
                        Start = Time.time,
                    });
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>Tracks active Rocket Driver thrusters while their thrust power is non-zero.</summary>
        [HarmonyPatch(typeof(RocketDriverEquipmentVfx), nameof(RocketDriverEquipmentVfx.SetThrusterPower))]
        internal static class RocketDriverPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Rocket driver thruster hook");

            private static void Postfix(RocketDriverEquipmentVfx __instance, float interpolation)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.SetThrusterPower(__instance, interpolation);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(GeyserVfx), nameof(GeyserVfx.PlayAnticipation))]
        internal static class GeyserAnticipationPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Lava geyser anticipation hook");

            private static void Postfix(GeyserVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.SetGeyserState(__instance, erupting: false);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(GeyserVfx), nameof(GeyserVfx.PlayEruption))]
        internal static class GeyserEruptionPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Lava geyser eruption hook");

            private static void Postfix(GeyserVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null || !GameEvents.InHole) return;
                    lights.SetGeyserState(__instance, erupting: true);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(GeyserVfx), nameof(GeyserVfx.StopEruption))]
        internal static class GeyserStopPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Lava geyser stop hook");

            private static void Postfix(GeyserVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.RemoveGeyser(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>Tracks active item boxes on the course so each casts a soft ground glow in its own colour.</summary>
        [HarmonyPatch(typeof(ItemSpawnerVisuals), "Awake")]
        internal static class ItemBoxPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Item box light hook");

            private static void Postfix(ItemSpawnerVisuals __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.TrackItemBox(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        private void TrackFireball(Fireball fireball)
        {
            for (int i = _fireballs.Count - 1; i >= 0; i--)
            {
                if (_fireballs[i] == fireball) return;
                if (_fireballs[i] == null) _fireballs.RemoveAt(i);
            }
            if (_fireballs.Count < MaxTracked) _fireballs.Add(fireball);
        }

        private void SetRailgunTeam(RailgunEquipmentVfx vfx, bool isBlueTeam)
        {
            for (int i = _railguns.Count - 1; i >= 0; i--)
            {
                if (_railguns[i].Vfx == vfx)
                {
                    RailgunState state = _railguns[i];
                    state.IsBlueTeam = isBlueTeam;
                    _railguns[i] = state;
                }
                else if (_railguns[i].Vfx == null) _railguns.RemoveAt(i);
            }
            for (int i = _railgunTeams.Count - 1; i >= 0; i--)
            {
                if (_railgunTeams[i].Vfx == vfx)
                {
                    RailgunTeamState state = _railgunTeams[i];
                    state.IsBlueTeam = isBlueTeam;
                    _railgunTeams[i] = state;
                    return;
                }
                if (_railgunTeams[i].Vfx == null) _railgunTeams.RemoveAt(i);
            }
            if (_railgunTeams.Count < MaxTracked)
                _railgunTeams.Add(new RailgunTeamState { Vfx = vfx, IsBlueTeam = isBlueTeam });
        }

        private bool KnownRailgunBlueTeam(RailgunEquipmentVfx vfx)
        {
            for (int i = _railgunTeams.Count - 1; i >= 0; i--)
            {
                if (_railgunTeams[i].Vfx == vfx) return _railgunTeams[i].IsBlueTeam;
                if (_railgunTeams[i].Vfx == null) _railgunTeams.RemoveAt(i);
            }
            return false;
        }

        private void SetRailgunOverload(RailgunEquipmentVfx vfx, float progress, bool addIfMissing, bool isBlueTeam, bool updateTeam)
        {
            for (int i = _railguns.Count - 1; i >= 0; i--)
            {
                if (_railguns[i].Vfx == vfx)
                {
                    RailgunState state = _railguns[i];
                    state.Progress = progress;
                    if (updateTeam) state.IsBlueTeam = isBlueTeam;
                    _railguns[i] = state;
                    return;
                }
                if (_railguns[i].Vfx == null) _railguns.RemoveAt(i);
            }
            if (addIfMissing && _railguns.Count < MaxTracked)
            {
                bool blue = updateTeam ? isBlueTeam : KnownRailgunBlueTeam(vfx);
                _railguns.Add(new RailgunState { Vfx = vfx, Progress = progress, IsBlueTeam = blue });
            }
        }

        private void RemoveRailgunOverload(RailgunEquipmentVfx vfx)
        {
            for (int i = _railguns.Count - 1; i >= 0; i--)
            {
                if (_railguns[i].Vfx == vfx || _railguns[i].Vfx == null) _railguns.RemoveAt(i);
            }
        }

        private void TrackSwitcheroo(SwitcherooProjectile projectile)
        {
            for (int i = _switcheroos.Count - 1; i >= 0; i--)
            {
                if (_switcheroos[i] == projectile) return;
                if (_switcheroos[i] == null) _switcheroos.RemoveAt(i);
            }
            if (_switcheroos.Count < MaxTracked) _switcheroos.Add(projectile);
        }

        private void TrackTether(SwitcherooTetherVfx vfx, Transform user, Transform target, Vector3 userOffset, Vector3 targetOffset)
        {
            for (int i = _tethers.Count - 1; i >= 0; i--)
            {
                if (_tethers[i].Vfx == vfx)
                {
                    _tethers[i] = new TetherState
                    {
                        Vfx = vfx,
                        User = user,
                        Target = target,
                        UserOffset = userOffset,
                        TargetOffset = targetOffset,
                        Anticipation = false,
                    };
                    return;
                }
                if (_tethers[i].Vfx == null) _tethers.RemoveAt(i);
            }
            if (user != null && target != null && _tethers.Count < MaxTracked)
            {
                _tethers.Add(new TetherState
                {
                    Vfx = vfx,
                    User = user,
                    Target = target,
                    UserOffset = userOffset,
                    TargetOffset = targetOffset,
                });
            }
        }

        private void SetTetherAnticipation(SwitcherooTetherVfx vfx, bool shown)
        {
            for (int i = _tethers.Count - 1; i >= 0; i--)
            {
                if (_tethers[i].Vfx == vfx)
                {
                    TetherState state = _tethers[i];
                    state.Anticipation = shown;
                    _tethers[i] = state;
                    return;
                }
                if (_tethers[i].Vfx == null) _tethers.RemoveAt(i);
            }
        }

        private void SetCartHeadlights(GolfCartVfx cart, bool active)
        {
            for (int i = _headlights.Count - 1; i >= 0; i--)
            {
                if (_headlights[i].Cart == cart)
                {
                    if (!active)
                    {
                        CartState existing = _headlights[i];
                        SetCartVanillaVisible(ref existing, visible: true);
                        _headlights.RemoveAt(i);
                    }
                    return;
                }
                if (_headlights[i].Cart == null) _headlights.RemoveAt(i);
            }
            if (!active || _headlights.Count >= MaxTracked) return;
            GameObject container = cart.HeadlightsContainer;
            MeshRenderer[] allRenderers = container != null ? container.GetComponentsInChildren<MeshRenderer>(true) : null;
            Light[] allLights = container != null ? container.GetComponentsInChildren<Light>(true) : null;
            Transform left = null, right = null;
            List<MeshRenderer> enabledRenderers = null;
            if (allRenderers != null)
            {
                for (int r = 0; r < allRenderers.Length; r++)
                {
                    MeshRenderer mr = allRenderers[r];
                    if (mr == null) continue;
                    string name = mr.gameObject.name;
                    if (name.IndexOf("Left", StringComparison.OrdinalIgnoreCase) >= 0) left = mr.transform;
                    else if (name.IndexOf("Right", StringComparison.OrdinalIgnoreCase) >= 0) right = mr.transform;
                    if (mr.enabled)
                    {
                        if (enabledRenderers == null) enabledRenderers = new List<MeshRenderer>(allRenderers.Length);
                        enabledRenderers.Add(mr);
                    }
                }
            }
            List<Light> enabledLights = null;
            if (allLights != null)
            {
                for (int l = 0; l < allLights.Length; l++)
                {
                    Light lt = allLights[l];
                    if (lt != null && lt.enabled)
                    {
                        if (enabledLights == null) enabledLights = new List<Light>(allLights.Length);
                        enabledLights.Add(lt);
                    }
                }
            }
            _headlights.Add(new CartState
            {
                Cart = cart,
                ConeRenderers = enabledRenderers != null ? enabledRenderers.ToArray() : null,
                StockLights = enabledLights != null ? enabledLights.ToArray() : null,
                LeftLamp = left,
                RightLamp = right,
            });
        }

        private static void SetCartVanillaVisible(ref CartState state, bool visible)
        {
            if (visible && !state.VanillaHidden) return;
            state.VanillaHidden = !visible;
            if (state.ConeRenderers != null)
            {
                for (int i = 0; i < state.ConeRenderers.Length; i++)
                {
                    MeshRenderer mr = state.ConeRenderers[i];
                    if (mr != null && mr.enabled != visible) mr.enabled = visible;
                }
            }
            if (state.StockLights != null)
            {
                for (int i = 0; i < state.StockLights.Length; i++)
                {
                    Light lt = state.StockLights[i];
                    if (lt != null && lt.enabled != visible) lt.enabled = visible;
                }
            }
        }

        private void SetThrusterPower(RocketDriverEquipmentVfx vfx, float interpolation)
        {
            bool active = interpolation > 0.02f && GameEvents.InHole;
            for (int i = _thrusters.Count - 1; i >= 0; i--)
            {
                if (_thrusters[i].Vfx == vfx)
                {
                    if (!active) _thrusters.RemoveAt(i);
                    else
                    {
                        ThrusterState state = _thrusters[i];
                        state.Power = interpolation;
                        _thrusters[i] = state;
                    }
                    return;
                }
                if (_thrusters[i].Vfx == null) _thrusters.RemoveAt(i);
            }
            if (active && _thrusters.Count < MaxTracked)
                _thrusters.Add(new ThrusterState { Vfx = vfx, Power = interpolation });
        }

        private void SetGeyserState(GeyserVfx vfx, bool erupting)
        {
            for (int i = _geysers.Count - 1; i >= 0; i--)
            {
                if (_geysers[i].Vfx == vfx)
                {
                    GeyserState state = _geysers[i];
                    state.Erupting = erupting;
                    _geysers[i] = state;
                    return;
                }
                if (_geysers[i].Vfx == null) _geysers.RemoveAt(i);
            }
            if (_geysers.Count < MaxTracked && IsLavaGeyser(vfx))
                _geysers.Add(new GeyserState { Vfx = vfx, Erupting = erupting });
        }

        private void RemoveGeyser(GeyserVfx vfx)
        {
            for (int i = _geysers.Count - 1; i >= 0; i--)
            {
                if (_geysers[i].Vfx == vfx || _geysers[i].Vfx == null) _geysers.RemoveAt(i);
            }
        }

        private static readonly FieldInfo GeyserTypeField = AccessTools.Field(typeof(Geyser), "type");
        private static readonly FieldInfo ItemBoxTypeField = AccessTools.Field(typeof(ItemSpawnerVisuals), "type");
        private static readonly AccessTools.FieldRef<MineVfx, float> MineEmission = TryBindMineEmission();

        private static AccessTools.FieldRef<MineVfx, float> TryBindMineEmission()
        {
            try { return AccessTools.FieldRefAccess<MineVfx, float>("emission"); }
            catch (Exception) { return null; }
        }

        private void TrackMine(MineVfx vfx, Color color, float pitch)
        {
            for (int i = _mines.Count - 1; i >= 0; i--)
            {
                if (_mines[i].Vfx == vfx)
                {
                    MineState state = _mines[i];
                    state.Color = color;
                    state.Pitch = pitch;
                    _mines[i] = state;
                    return;
                }
                if (_mines[i].Vfx == null) _mines.RemoveAt(i);
            }
            if (_mines.Count < MaxTracked)
                _mines.Add(new MineState { Vfx = vfx, Color = color, Pitch = pitch });
        }

        private void TrackItemBox(ItemSpawnerVisuals visuals)
        {
            for (int i = _itemBoxes.Count - 1; i >= 0; i--)
            {
                if (_itemBoxes[i].Visuals == visuals) return;
                if (_itemBoxes[i].Visuals == null) _itemBoxes.RemoveAt(i);
            }
            if (_itemBoxes.Count >= MaxItemBoxes) return;
            ItemSpawnerVisualType type = ItemBoxTypeField != null
                ? (ItemSpawnerVisualType)ItemBoxTypeField.GetValue(visuals)
                : ItemSpawnerVisualType.Regular;
            _itemBoxes.Add(new ItemBoxState { Visuals = visuals, Type = type });
        }

        private static Color ItemBoxColor(ItemSpawnerVisualType type)
        {
            switch (type)
            {
                case ItemSpawnerVisualType.Mobility: return BoxMobility;
                case ItemSpawnerVisualType.Jump: return BoxJump;
                default: return BoxRegular;
            }
        }

        private static bool IsLavaGeyser(GeyserVfx vfx)
        {
            if (vfx is MetalGeyserVfx) return true;
            if (GeyserTypeField == null) return false;
            Geyser parent = vfx.GetComponentInParent<Geyser>();
            return parent != null && (GeyserType)GeyserTypeField.GetValue(parent) == GeyserType.FreezeBombLava;
        }

        private static Color NormalizeHdr(Color color, Color fallback)
        {
            float peak = Mathf.Max(color.r, Mathf.Max(color.g, color.b));
            if (peak < 0.01f) return fallback;
            if (peak > 1f) return new Color(color.r / peak, color.g / peak, color.b / peak, 1f);
            return new Color(color.r, color.g, color.b, 1f);
        }

        private void Update(LightPool pool, float strength)
        {
            _listening = true;

            if (_incoming.Count > 0)
            {
                _active.AddRange(_incoming);
                _incoming.Clear();
            }

            if (_active.Count > 0)
            {
                bool gentle = GameFlashes.Off;
                bool cameraFlashesOff = GameFlashes.CameraFlashesOff;
                bool vr = Vr.IsRunning;
                float now = Time.time;
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    Active a = _active[i];
                    if (now < a.Start) continue;   // a delayed effect hasn't started yet
                    float level;
                    Vector3 position = a.Position;
                    if (a.Look.Follows)
                    {
                        if (a.Stopped < 0f)
                        {
                            bool playing = a.Effect != null && a.Effect.isActiveAndEnabled && a.Effect.IsPlaying;
                            if (playing)
                            {
                                a.HasPlayed = true;
                                if (a.Follow != null) a.Position = position = a.Follow.position;
                            }
                            else if (!a.HasPlayed)
                            {
                                // A delayed trail may start in the coroutine phase later this frame; drop it if it never plays.
                                if (a.Effect == null || now - a.Start > 0.1f) _active.RemoveAt(i);
                                continue;
                            }
                            else
                            {
                                a.Stopped = now;
                            }
                        }
                        // Full while the trail plays (after a short rise), then out over Seconds; never past 30 s.
                        level = Mathf.Clamp01((now - a.Start) / 0.05f);
                        if (a.Stopped >= 0f) level *= 1f - (now - a.Stopped) / a.Look.Seconds;
                        if ((a.Stopped >= 0f && level <= 0f) || now - a.Start > 30f) { _active.RemoveAt(i); continue; }
                        if (level <= 0f) continue;
                    }
                    else
                    {
                        // A flash: up in 30 ms, then down along a curve that drops fast and tails off. Gentle (the
                        // game's explosion flashes off, or VrSoft when CameraFlashes is off or in VR): up over 0.1 s,
                        // half as bright, lasting half as long again.
                        float age = now - a.Start;
                        bool soft = gentle || (a.Look.VrSoft && (vr || cameraFlashesOff));
                        float seconds = soft ? a.Look.Seconds * 1.5f : a.Look.Seconds;
                        if (age >= seconds) { _active.RemoveAt(i); continue; }
                        float fall = 1f - age / seconds;
                        level = soft
                            ? 0.5f * Mathf.SmoothStep(0f, 1f, age / 0.1f) * fall * fall
                            : Mathf.Clamp01(age / 0.03f) * fall * fall;
                    }

                    pool.Request(new LightRequest
                    {
                        Position = position + Vector3.up * a.Look.HeightOffset,   // above the effect, so the ground it sits on is lit
                        Color = a.Color,
                        Intensity = a.Intensity * strength * level,
                        Range = a.Range,
                        Shadows = a.Look.Shadows,
                        Priority = a.Look.Priority,
                    });
                }
            }

            UpdateFireballs(pool, strength);
            UpdateRailguns(pool, strength);
            UpdateSwitcheroos(pool, strength);
            UpdateTethers(pool, strength);
            UpdateHeadlights(pool, strength);
            UpdateThrusters(pool, strength);
            UpdateGeysers(pool, strength);
            UpdateMines(pool, strength);
            UpdateItemBoxes(pool, strength);
        }

        private void UpdateFireballs(LightPool pool, float strength)
        {
            if (_fireballs.Count == 0) return;
            bool steady = GameFlashes.Off || Vr.IsRunning;
            float t = Time.time;
            for (int i = _fireballs.Count - 1; i >= 0; i--)
            {
                Fireball fb = _fireballs[i];
                if (fb == null || !fb.isActiveAndEnabled) { _fireballs.RemoveAt(i); continue; }
                bool flying = fb.NetworkisInitialized;
                bool blueTeam = fb.Networkshooter != null && fb.Networkshooter.GetEffectiveTeam() == Team.Blue;
                float flicker = steady ? 1f : 0.92f + 0.08f * Mathf.Sin(t * 23f + i * 1.7f) * Mathf.Cos(t * 13f);
                pool.Request(new LightRequest
                {
                    Position = fb.transform.position,
                    Color = blueTeam ? FireballBlue : FireballTravel,
                    Intensity = (flying ? 36f : 12f) * flicker * strength,
                    Range = flying ? 26f : 12f,
                    Shadows = flying,
                    Priority = flying ? 2.4f : 1.5f,
                });
            }
        }

        private void UpdateRailguns(LightPool pool, float strength)
        {
            for (int i = _railguns.Count - 1; i >= 0; i--)
            {
                RailgunState state = _railguns[i];
                if (state.Vfx == null || !state.Vfx.isActiveAndEnabled) { _railguns.RemoveAt(i); continue; }
                float p = Mathf.Clamp01(state.Progress);
                Transform anchor = state.Vfx.VisualCenter != null ? state.Vfx.VisualCenter : state.Vfx.transform;
                Color start = state.IsBlueTeam ? RailgunBlue : RailgunWarm;
                Color peak = state.IsBlueTeam ? RailgunBlueHot : RailgunHot;
                pool.Request(new LightRequest
                {
                    Position = anchor.position,
                    Color = Color.Lerp(start, peak, p),
                    Intensity = Mathf.Lerp(3f, 12f, p) * strength,
                    Range = Mathf.Lerp(5f, 10f, p),
                    Priority = 2f,
                });
            }
        }

        private void UpdateSwitcheroos(LightPool pool, float strength)
        {
            for (int i = _switcheroos.Count - 1; i >= 0; i--)
            {
                SwitcherooProjectile proj = _switcheroos[i];
                if (proj == null || !proj.isActiveAndEnabled) { _switcheroos.RemoveAt(i); continue; }
                pool.Request(new LightRequest
                {
                    Position = proj.transform.position,
                    Color = Arcane,
                    Intensity = 4.5f * strength,
                    Range = 6.5f,
                    Priority = 1.3f,
                });
            }
        }

        private void UpdateTethers(LightPool pool, float strength)
        {
            for (int i = _tethers.Count - 1; i >= 0; i--)
            {
                TetherState t = _tethers[i];
                if (t.Vfx == null || !t.Vfx.isActiveAndEnabled || t.User == null || t.Target == null)
                {
                    _tethers.RemoveAt(i);
                    continue;
                }
                float intensity = (t.Anticipation ? 6f : 3.5f) * strength;
                float priority = t.Anticipation ? 1.6f : 1.2f;
                pool.Request(new LightRequest
                {
                    Position = t.User.TransformPoint(t.UserOffset),
                    Color = Arcane,
                    Intensity = intensity,
                    Range = 5.5f,
                    Priority = priority,
                });
                pool.Request(new LightRequest
                {
                    Position = t.Target.TransformPoint(t.TargetOffset),
                    Color = Arcane,
                    Intensity = intensity,
                    Range = 5.5f,
                    Priority = priority,
                });
            }
        }

        private void UpdateHeadlights(LightPool pool, float strength)
        {
            if (_headlights.Count == 0) return;
            if (!pool.CanRender)
            {
                RestoreCartHeadlights();
                return;
            }
            float dark = _environment != null ? Mathf.Lerp(0.2f, 1f, Mathf.InverseLerp(0f, 0.45f, _environment.Darkness)) : 1f;
            GolfCartVfx localCartVfx = null;
            PlayerInfo local = GameManager.LocalPlayerInfo;
            if (local != null && local.ActiveGolfCartSeat.IsValid())
                localCartVfx = local.ActiveGolfCartSeat.golfCart.Vfx;
            Camera camera = GameManager.Camera;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            bool haveEye = camera != null;

            for (int i = _headlights.Count - 1; i >= 0; i--)
            {
                CartState state = _headlights[i];
                GolfCartVfx cart = state.Cart;
                if (cart == null || !cart.isActiveAndEnabled || cart.HeadlightsContainer == null || !cart.HeadlightsAreOn)
                {
                    SetCartVanillaVisible(ref state, visible: true);
                    _headlights.RemoveAt(i);
                    continue;
                }
                SetCartVanillaVisible(ref state, visible: false);
                _headlights[i] = state;

                Transform tr = cart.transform;
                Quaternion baseRot = Quaternion.LookRotation(tr.forward, tr.up);
                bool isLocal = cart == localCartVfx;
                // Nearby carts get the real left/right pair; far ones (where the two beams merge anyway) one centred
                // beam, so a big lobby doesn't spend the whole light pool on headlights.
                bool dual = isLocal || !haveEye || (tr.position - eye).sqrMagnitude <= DualBeamDistance * DualBeamDistance;
                if (dual)
                {
                    Vector3 forwardBias = tr.forward * 0.15f;
                    Vector3 leftPos = (state.LeftLamp != null ? state.LeftLamp.position : tr.TransformPoint(LeftLampFallback)) + forwardBias;
                    Vector3 rightPos = (state.RightLamp != null ? state.RightLamp.position : tr.TransformPoint(RightLampFallback)) + forwardBias;
                    float intensity = 95f * dark * strength;
                    pool.Request(new LightRequest
                    {
                        Position = leftPos,
                        Color = Headlight,
                        Intensity = intensity,
                        Range = 48f,
                        SpotAngle = 56f,
                        HasRotation = true,
                        Rotation = baseRot * HeadlightLeftRot,
                        Shadows = isLocal,
                        Priority = isLocal ? 1.8f : 1.4f,
                    });
                    pool.Request(new LightRequest
                    {
                        Position = rightPos,
                        Color = Headlight,
                        Intensity = intensity,
                        Range = 48f,
                        SpotAngle = 56f,
                        HasRotation = true,
                        Rotation = baseRot * HeadlightRightRot,
                        Shadows = isLocal,
                        Priority = isLocal ? 1.8f : 1.35f,
                    });
                }
                else
                {
                    pool.Request(new LightRequest
                    {
                        Position = tr.TransformPoint(CenterLampLocal),
                        Color = Headlight,
                        Intensity = 135f * dark * strength,
                        Range = 44f,
                        SpotAngle = 62f,
                        HasRotation = true,
                        Rotation = baseRot * HeadlightCenterRot,
                        Shadows = false,
                        Priority = 1.3f,
                    });
                }
            }
        }

        private void UpdateThrusters(LightPool pool, float strength)
        {
            for (int i = _thrusters.Count - 1; i >= 0; i--)
            {
                ThrusterState t = _thrusters[i];
                if (t.Vfx == null || !t.Vfx.isActiveAndEnabled) { _thrusters.RemoveAt(i); continue; }
                float p = Mathf.Clamp01(t.Power);
                pool.Request(new LightRequest
                {
                    Position = t.Vfx.transform.position + Vector3.up * 0.9f,
                    Color = WarmPlayerTint,
                    Intensity = Mathf.Lerp(0.8f, 1.9f, p) * strength,
                    Range = Mathf.Lerp(4.5f, 6.5f, p),
                    Priority = 1.1f,
                });
            }
        }

        private void UpdateGeysers(LightPool pool, float strength)
        {
            for (int i = _geysers.Count - 1; i >= 0; i--)
            {
                GeyserState g = _geysers[i];
                if (g.Vfx == null || !g.Vfx.isActiveAndEnabled) { _geysers.RemoveAt(i); continue; }
                pool.Request(new LightRequest
                {
                    Position = g.Vfx.transform.position + Vector3.up * (g.Erupting ? 1.5f : 0.8f),
                    Color = Lava,
                    Intensity = (g.Erupting ? 7f : 2.5f) * strength,
                    Range = g.Erupting ? 9f : 5f,
                    Priority = 1.2f,
                });
            }
        }

        private void UpdateMines(LightPool pool, float strength)
        {
            if (_mines.Count == 0 || MineEmission == null) return;
            for (int i = _mines.Count - 1; i >= 0; i--)
            {
                MineState m = _mines[i];
                if (m.Vfx == null || !m.Vfx.isActiveAndEnabled) { _mines.RemoveAt(i); continue; }
                float em = Mathf.Clamp01(MineEmission(m.Vfx));
                if (em <= 0.01f) continue;
                pool.Request(new LightRequest
                {
                    Position = m.Vfx.transform.position + Vector3.up * 0.35f,
                    Color = m.Color,
                    Intensity = Mathf.Lerp(0.75f, 1.35f, m.Pitch) * em * strength,
                    Range = Mathf.Lerp(2f, 2.8f, m.Pitch),
                    Priority = 0.9f,
                });
            }
        }

        private void UpdateItemBoxes(LightPool pool, float strength)
        {
            if (_itemBoxes.Count == 0) return;
            Camera camera = GameManager.Camera;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            bool haveEye = camera != null;
            float maxDistSq = ItemBoxLightDistance * ItemBoxLightDistance;
            for (int i = _itemBoxes.Count - 1; i >= 0; i--)
            {
                ItemBoxState box = _itemBoxes[i];
                if (box.Visuals == null) { _itemBoxes.RemoveAt(i); continue; }
                if (!box.Visuals.isActiveAndEnabled || !box.Visuals.HasBox) continue;
                Vector3 pos = box.Visuals.EffectSourcePosition;
                if (haveEye && (pos - eye).sqrMagnitude > maxDistSq) continue;
                pool.Request(new LightRequest
                {
                    Position = pos,
                    Color = ItemBoxColor(box.Type),
                    Intensity = 1.4f * strength,
                    Range = 4.2f,
                    Priority = 0.55f,
                });
            }
        }

        private void RestoreCartHeadlights()
        {
            for (int i = _headlights.Count - 1; i >= 0; i--)
            {
                CartState state = _headlights[i];
                if (state.Cart == null)
                {
                    _headlights.RemoveAt(i);
                    continue;
                }
                SetCartVanillaVisible(ref state, visible: true);
                _headlights[i] = state;
            }
        }

        private void ClearTracked()
        {
            RestoreCartHeadlights();
            _fireballs.Clear();
            _railguns.Clear();
            _railgunTeams.Clear();
            _switcheroos.Clear();
            _tethers.Clear();
            _headlights.Clear();
            _thrusters.Clear();
            _geysers.Clear();
            _mines.Clear();
            // ItemSpawnerVisuals.Awake can run during scene load before BiomeChanged fires; prune destroyed boxes rather than wiping live ones.
            for (int i = _itemBoxes.Count - 1; i >= 0; i--)
                if (_itemBoxes[i].Visuals == null) _itemBoxes.RemoveAt(i);
        }

        private void PruneTracked()
        {
            for (int i = _fireballs.Count - 1; i >= 0; i--)
                if (_fireballs[i] == null || !_fireballs[i].isActiveAndEnabled) _fireballs.RemoveAt(i);
            for (int i = _railguns.Count - 1; i >= 0; i--)
                if (_railguns[i].Vfx == null || !_railguns[i].Vfx.isActiveAndEnabled) _railguns.RemoveAt(i);
            for (int i = _railgunTeams.Count - 1; i >= 0; i--)
                if (_railgunTeams[i].Vfx == null) _railgunTeams.RemoveAt(i);
            for (int i = _switcheroos.Count - 1; i >= 0; i--)
                if (_switcheroos[i] == null || !_switcheroos[i].isActiveAndEnabled) _switcheroos.RemoveAt(i);
            for (int i = _tethers.Count - 1; i >= 0; i--)
                if (_tethers[i].Vfx == null || !_tethers[i].Vfx.isActiveAndEnabled) _tethers.RemoveAt(i);
            for (int i = _headlights.Count - 1; i >= 0; i--)
            {
                CartState state = _headlights[i];
                if (state.Cart == null || !state.Cart.isActiveAndEnabled || state.Cart.HeadlightsContainer == null || !state.Cart.HeadlightsAreOn)
                {
                    SetCartVanillaVisible(ref state, visible: true);
                    _headlights.RemoveAt(i);
                }
            }
            for (int i = _thrusters.Count - 1; i >= 0; i--)
                if (_thrusters[i].Vfx == null || !_thrusters[i].Vfx.isActiveAndEnabled) _thrusters.RemoveAt(i);
            for (int i = _geysers.Count - 1; i >= 0; i--)
                if (_geysers[i].Vfx == null || !_geysers[i].Vfx.isActiveAndEnabled) _geysers.RemoveAt(i);
            for (int i = _mines.Count - 1; i >= 0; i--)
                if (_mines[i].Vfx == null || !_mines[i].Vfx.isActiveAndEnabled) _mines.RemoveAt(i);
            for (int i = _itemBoxes.Count - 1; i >= 0; i--)
                if (_itemBoxes[i].Visuals == null) _itemBoxes.RemoveAt(i);
        }

        public void Restore()
        {
            _listening = false;
            _pending.Clear();
            _incoming.Clear();
            _active.Clear();
            RestoreCartHeadlights();
        }
    }
}
