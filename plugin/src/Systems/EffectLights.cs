using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering;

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
            new PatchModule(typeof(PoolReturnPatch), "Hook: Effects returned to pool").TryApply(harmony, log);
            new PatchModule(typeof(FireballPatch), "Hook: Fireballs").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadStartPatch), "Hook: Railgun overload start").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadProgressPatch), "Hook: Railgun overload progress").TryApply(harmony, log);
            new PatchModule(typeof(RailgunOverloadEndPatch), "Hook: Railgun overload end").TryApply(harmony, log);
            new PatchModule(typeof(RailgunSetTeamPatch), "Hook: Railgun team colour").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooPatch), "Hook: Switcheroo projectiles").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooTetherDataPatch), "Hook: Switcheroo tethers").TryApply(harmony, log);
            new PatchModule(typeof(SwitcherooTetherAnticipationPatch), "Hook: Switcheroo tether anticipation").TryApply(harmony, log);
            new PatchModule(typeof(GolfCartAwakePatch), "Hook: Golf carts").TryApply(harmony, log);
            new PatchModule(typeof(GolfCartHeadlightsPatch), "Hook: Golf cart headlights").TryApply(harmony, log);
            new PatchModule(typeof(GolfCartBurningPatch), "Hook: Golf cart burning").TryApply(harmony, log);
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
            _followEffectIds.Clear();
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
        private const int MaxActiveVfx = 256;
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
        private static readonly Color TailRed = new Color(1f, 0.08f, 0.05f);
        private static readonly Color BrakeRed = new Color(1f, 0.05f, 0.03f);
        private static readonly Vector3 LeftLampFallback = new Vector3(-0.64f, 0.85f, 1.25f);
        private static readonly Vector3 RightLampFallback = new Vector3(0.64f, 0.85f, 1.25f);
        private static readonly Vector3 CenterLampLocal = new Vector3(0f, 0.85f, 1.4f);
        private static readonly Vector3 LeftTailLocal = new Vector3(-0.643f, 0.83f, -1.40f);
        private static readonly Vector3 RightTailLocal = new Vector3(0.643f, 0.83f, -1.40f);
        private static readonly Vector3 CenterTailLocal = new Vector3(0f, 0.83f, -1.52f);
        private static readonly Quaternion HeadlightLeftRot = Quaternion.Euler(2f, -2f, 0f);
        private static readonly Quaternion HeadlightRightRot = Quaternion.Euler(2f, 2f, 0f);
        private static readonly Quaternion HeadlightCenterRot = Quaternion.Euler(2f, 0f, 0f);
        // Aimed 18° up so the bottom of the spot cone stays above flat ground behind the cart, and ±12° outward to the sides.
        private static readonly Quaternion TailLeftRot = Quaternion.Euler(-18f, 12f, 0f);
        private static readonly Quaternion TailRightRot = Quaternion.Euler(-18f, -12f, 0f);
        private static readonly Quaternion TailCenterRot = Quaternion.Euler(-18f, 0f, 0f);
        // Stronger reversing/braking beam pitched 20° up so its longer 14 m range still clears flat ground behind the cart.
        private static readonly Quaternion BrakeLeftRot = Quaternion.Euler(-20f, 10f, 0f);
        private static readonly Quaternion BrakeRightRot = Quaternion.Euler(-20f, -10f, 0f);
        private static readonly Quaternion BrakeCenterRot = Quaternion.Euler(-20f, 0f, 0f);
        private static readonly int EmissiveTexId = Shader.PropertyToID("_EmissiveTex");
        private static readonly int BurningEnableId = Shader.PropertyToID("_BurningEnable");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int SurfaceId = Shader.PropertyToID("_Surface");
        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
        private static readonly int SrcBlendAlphaId = Shader.PropertyToID("_SrcBlendAlpha");
        private static readonly int DstBlendAlphaId = Shader.PropertyToID("_DstBlendAlpha");
        private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
        private static readonly int CullId = Shader.PropertyToID("_Cull");
        private const string EmissiveKeyword = "_EMISSIVEENABLE_ON";
        private const string UnlitShaderName = "Universal Render Pipeline/Unlit";
        /// <summary>Remote carts within this many metres of the camera get both headlights; farther, one centred beam.</summary>
        private const float DualBeamDistance = 60f;
        private const float DualRearDistance = 45f;
        private const float TailLightDistance = 60f;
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
        private struct Active
        {
            internal EffectLook Look;
            internal Color Color;
            internal float Intensity;
            internal float Range;
            internal Vector3 Position;
            internal Transform Follow;
            internal PoolableParticleSystem Effect;
            internal int EffectId;
            internal float Start;
            internal bool HasPlayed;
            internal float Stopped;   // trails: when the effect stopped playing (< 0 while active)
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
            internal GolfCartInfo Info;
            internal GolfCartMovement Movement;
            internal MeshRenderer BodyRenderer;
            internal bool ComponentsResolved;
            internal bool BodySearched;
            internal Texture OrigEmissiveTex;
            internal bool LensOverridden;
            internal bool LensBraking;
            internal int LensGeneration;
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
        private readonly HashSet<int> _followEffectIds = new HashSet<int>();
        private bool _listening;
        private bool _anyCartOverridden;

        // Tracked continuous objects (kept current even while toggled off, so toggling back on mid-hole lights them up).
        private readonly List<Fireball> _fireballs = new List<Fireball>();
        private readonly List<RailgunState> _railguns = new List<RailgunState>();
        private readonly List<RailgunTeamState> _railgunTeams = new List<RailgunTeamState>();
        private readonly List<SwitcherooProjectile> _switcheroos = new List<SwitcherooProjectile>();
        private readonly List<TetherState> _tethers = new List<TetherState>();
        private readonly List<CartState> _carts = new List<CartState>();
        private readonly List<ThrusterState> _thrusters = new List<ThrusterState>();
        private readonly List<GeyserState> _geysers = new List<GeyserState>();
        private readonly List<ItemBoxState> _itemBoxes = new List<ItemBoxState>();
        private readonly List<MineState> _mines = new List<MineState>();
        private readonly MaterialPropertyBlock _cartLensBlock = new MaterialPropertyBlock();
        private RenderTexture _cartTailEmissive;
        private RenderTexture _cartBrakeEmissive;
        private Texture2D _cartTailPatch;
        private Texture2D _cartBrakePatch;
        private Material _cartLensMat;
        private int _cartLensGeneration;
        private float _nextCartLensRetry;
        private bool _cartLensFailed;
        private Action<Active> _releaseDroppedFollow;
        private readonly bool[] _subFailed = new bool[9];

        // The one EffectLights (made by the plugin), for the static patches.
        private static EffectLights _instance;

        internal static void ResetStatics()
        {
            EffectLights inst = _instance;
            _instance = null;
            inst?.Destroy();
        }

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
                    if (look.Follows) lights.RetireFollowEffect(__instance, id);
                    if (lights._incoming.Count >= MaxActiveVfx) return;
                    lights._incoming.Add(new Active
                    {
                        Look = look,
                        Color = color,
                        Intensity = look.Intensity,
                        Range = look.Range,
                        Position = __instance.transform.position,
                        Follow = look.Follows ? __instance.transform : null,
                        Effect = look.Follows ? __instance : null,
                        EffectId = look.Follows ? id : 0,
                        Start = Time.time,
                        Stopped = -1f,
                    });
                    if (look.Follows) lights._followEffectIds.Add(id);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);   // never let a light break the game's effect
                }
            }
        }

        /// <summary>Cleans up pending checkouts and retires sustained following lights when a pooled VFX returns to its pool.</summary>
        [HarmonyPatch(typeof(PoolableParticleSystem), nameof(PoolableParticleSystem.ReturnToPool))]
        internal static class PoolReturnPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Effect lights pool return hook");

            private static void Postfix(PoolableParticleSystem __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    if (lights._pending.Count == 0 && lights._followEffectIds.Count == 0) return;
                    int id = __instance.GetInstanceID();
                    if (lights._pending.Count > 0) lights._pending.Remove(id);
                    if (lights._followEffectIds.Count > 0 && lights._followEffectIds.Contains(id))
                        lights.RetireFollowEffect(__instance, id);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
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

        /// <summary>Tracks every golf cart on spawn so tail and brake lights work in daytime as well as at night.</summary>
        [HarmonyPatch(typeof(GolfCartVfx), "Awake")]
        internal static class GolfCartAwakePatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Golf cart light hook");

            private static void Postfix(GolfCartVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.TrackCart(__instance);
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

        /// <summary>Re-applies LightGreen's taillight lens texture right after GolfCartVfx pushes burning MPB properties.</summary>
        [HarmonyPatch(typeof(GolfCartVfx), "UpdateBurningProps")]
        internal static class GolfCartBurningPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Golf cart burning lens hook");

            private static void Postfix(GolfCartVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    EffectLights lights = _instance;
                    if (lights == null || __instance == null) return;
                    lights.ReapplyCartLensAfterBurn(__instance);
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
                    if (!lights._listening || lights._incoming.Count >= MaxActiveVfx) return;
                    lights._incoming.Add(new Active
                    {
                        Look = MineBlinkLook,
                        Color = blinkColor,
                        Intensity = Mathf.Lerp(0.75f, 1.35f, pitch),
                        Range = Mathf.Lerp(2f, 2.8f, pitch),
                        Position = __instance.transform.position,
                        Start = Time.time,
                        Stopped = -1f,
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

        private void TrackCart(GolfCartVfx cart)
        {
            for (int i = _carts.Count - 1; i >= 0; i--)
            {
                if (_carts[i].Cart == cart) return;
                if (_carts[i].Cart == null) _carts.RemoveAt(i);
            }
            if (_carts.Count >= MaxTracked) return;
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
            GolfCartInfo info = cart.GetComponentInParent<GolfCartInfo>();
            _carts.Add(new CartState
            {
                Cart = cart,
                Info = info,
                Movement = info != null ? info.Movement : cart.GetComponentInParent<GolfCartMovement>(),
                BodyRenderer = FindCartBodyRenderer(info),
                ComponentsResolved = true,
                BodySearched = info != null,
                ConeRenderers = enabledRenderers != null ? enabledRenderers.ToArray() : null,
                StockLights = enabledLights != null ? enabledLights.ToArray() : null,
                LeftLamp = left,
                RightLamp = right,
            });
        }

        private static MeshRenderer FindCartBodyRenderer(GolfCartInfo info)
        {
            if (info == null) return null;
            MeshRenderer[] renderers = info.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr != null && mr.gameObject.name == "Golf_Cart_01") return mr;
            }
            return null;
        }

        private void RetireFollowEffect(PoolableParticleSystem effect, int id)
        {
            if (!_followEffectIds.Contains(id)) return;
            float now = Time.time;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                Active a = _active[i];
                if (a.Look.Follows && a.EffectId == id && a.Effect == effect && a.Stopped < 0f)
                {
                    a.Stopped = now;
                    _active[i] = a;
                }
            }
            for (int i = _incoming.Count - 1; i >= 0; i--)
            {
                Active a = _incoming[i];
                if (a.Look.Follows && a.EffectId == id && a.Effect == effect) _incoming.RemoveAt(i);
            }
            ReleaseFollowIdIfUnused(id);
        }

        private void ReleaseFollowIdIfUnused(int id)
        {
            if (id == 0 || !_followEffectIds.Contains(id)) return;
            for (int i = 0; i < _active.Count; i++)
                if (_active[i].Look.Follows && _active[i].EffectId == id && _active[i].Stopped < 0f) return;
            for (int i = 0; i < _incoming.Count; i++)
                if (_incoming[i].Look.Follows && _incoming[i].EffectId == id && _incoming[i].Stopped < 0f) return;
            _followEffectIds.Remove(id);
        }

        private void ReapplyCartLensAfterBurn(GolfCartVfx cart)
        {
            for (int i = 0; i < _carts.Count; i++)
            {
                CartState state = _carts[i];
                if (state.Cart != cart) continue;
                if (!state.LensOverridden || state.BodyRenderer == null) return;
                RenderTexture wanted = state.LensBraking ? _cartBrakeEmissive : _cartTailEmissive;
                if (wanted == null || !wanted.IsCreated()) return;
                state.BodyRenderer.GetPropertyBlock(_cartLensBlock);
                _cartLensBlock.SetTexture(EmissiveTexId, wanted);
                state.BodyRenderer.SetPropertyBlock(_cartLensBlock);
                state.LensGeneration = _cartLensGeneration;
                _carts[i] = state;
                return;
            }
        }

        private void EnsureCartLensTextures(Texture srcTex)
        {
            if (_cartLensFailed || srcTex == null) return;
            if (_cartTailEmissive != null && _cartBrakeEmissive != null &&
                _cartTailEmissive.IsCreated() && _cartBrakeEmissive.IsCreated())
                return;
            if (!TextureArt.ShouldRetryAfterCooldown(Time.unscaledTime, _nextCartLensRetry)) return;

            // Release stale targets if a GPU device reset / Alt-Tab invalidated them.
            if (_cartTailEmissive != null) { _cartTailEmissive.Release(); UnityEngine.Object.Destroy(_cartTailEmissive); _cartTailEmissive = null; }
            if (_cartBrakeEmissive != null) { _cartBrakeEmissive.Release(); UnityEngine.Object.Destroy(_cartBrakeEmissive); _cartBrakeEmissive = null; }

            const int size = TextureArt.CartLensAtlasSize;
            RenderTexture prev = RenderTexture.active;
            RenderTexture tailRt = null;
            RenderTexture brakeRt = null;
            try
            {
                if (_cartLensMat == null)
                {
                    Shader shader = Shader.Find(UnlitShaderName);
                    if (shader == null)
                    {
                        _cartLensFailed = true;
                        CoreLog.FailedOnce("cart:lens-shader", $"Couldn't find shader '{UnlitShaderName}' for cart taillight lenses", null);
                        return;
                    }
                    _cartLensMat = new Material(shader)
                    {
                        name = "LightGreen Cart Lens Composite",
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    // Stock Golf_Cart_01 emissive texels over the taillight UV island [439..463, 399..424] are black,
                    // so premultiplied alpha (Blend One OneMinusSrcAlpha) matches v0.6.0's Max(er, lens * mask).
                    _cartLensMat.SetFloat(SurfaceId, 1f);
                    _cartLensMat.SetFloat(SrcBlendId, (float)BlendMode.One);
                    _cartLensMat.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
                    _cartLensMat.SetFloat(SrcBlendAlphaId, (float)BlendMode.One);
                    _cartLensMat.SetFloat(DstBlendAlphaId, (float)BlendMode.OneMinusSrcAlpha);
                    _cartLensMat.SetFloat(ZWriteId, 0f);
                    _cartLensMat.SetFloat(CullId, (float)CullMode.Off);
                    _cartLensMat.SetColor(BaseColorId, Color.white);
                }

                if (_cartTailPatch == null)
                    _cartTailPatch = CreateCartLensPatchTexture("LightGreen Cart Tail Patch", braking: false);
                if (_cartBrakePatch == null)
                    _cartBrakePatch = CreateCartLensPatchTexture("LightGreen Cart Brake Patch", braking: true);

                tailRt = CreateCartLensTarget("LightGreen Cart Tail Emissive", size);
                brakeRt = CreateCartLensTarget("LightGreen Cart Brake Emissive", size);
                if (tailRt == null || brakeRt == null)
                {
                    if (tailRt != null) { tailRt.Release(); UnityEngine.Object.Destroy(tailRt); tailRt = null; }
                    if (brakeRt != null) { brakeRt.Release(); UnityEngine.Object.Destroy(brakeRt); brakeRt = null; }
                    _nextCartLensRetry = Time.unscaledTime + 1f;
                    CoreLog.FailedOnce("cart:lens-rt", "Couldn't create GPU RenderTexture targets for golf cart tail light lenses; will retry", null);
                    return;
                }

                // Pure GPU copy (hardware sRGB -> linear ARGBHalf) + single 25x26 HDR quad composite: zero ReadPixels.
                Graphics.Blit(srcTex, tailRt);
                bool tailOk = CompositeCartLensPatch(tailRt, _cartTailPatch, size);

                Graphics.Blit(srcTex, brakeRt);
                bool brakeOk = tailOk && CompositeCartLensPatch(brakeRt, _cartBrakePatch, size);

                if (!tailOk || !brakeOk)
                {
                    tailRt.Release(); UnityEngine.Object.Destroy(tailRt); tailRt = null;
                    brakeRt.Release(); UnityEngine.Object.Destroy(brakeRt); brakeRt = null;
                    _cartLensFailed = true;
                    CoreLog.FailedOnce("cart:lens-pass", $"Shader pass 0 unavailable on '{UnlitShaderName}' for golf cart tail light lenses", null);
                    return;
                }

                RenderTexture.active = null;
                tailRt.GenerateMips();
                brakeRt.GenerateMips();
                _cartTailEmissive = tailRt;
                _cartBrakeEmissive = brakeRt;
                _cartLensGeneration++;
                _nextCartLensRetry = 0f;
                tailRt = null;
                brakeRt = null;
            }
            catch (Exception e)
            {
                _cartLensFailed = true;
                if (tailRt != null) { tailRt.Release(); UnityEngine.Object.Destroy(tailRt); }
                if (brakeRt != null) { brakeRt.Release(); UnityEngine.Object.Destroy(brakeRt); }
                CoreLog.FailedOnce("cart:lens", "Couldn't build golf cart tail light lens textures", e);
            }
            finally
            {
                RenderTexture.active = prev;
            }
        }

        private static Texture2D CreateCartLensPatchTexture(string name, bool braking)
        {
            var tex = new Texture2D(TextureArt.CartLensWidth, TextureArt.CartLensHeight, TextureFormat.RGBAHalf, false, linear: true)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
                hideFlags = HideFlags.HideAndDontSave,
            };
            tex.SetPixels(TextureArt.BuildCartLensPatch(braking));
            tex.Apply(false, makeNoLongerReadable: true);
            return tex;
        }

        private static RenderTexture CreateCartLensTarget(string name, int size)
        {
            var rt = new RenderTexture(size, size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = name,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                useMipMap = true,
                autoGenerateMips = false,
                hideFlags = HideFlags.DontSave,
            };
            if (!rt.Create())
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                return null;
            }
            return rt;
        }

        private bool CompositeCartLensPatch(RenderTexture target, Texture2D patch, int size)
        {
            RenderTexture.active = target;
            _cartLensMat.SetTexture(BaseMapId, patch);
            GL.PushMatrix();
            try
            {
                // Target-aware pixel matrix: (0,0) bottom-left -> (size,size) top-right across all graphics APIs.
                GL.LoadPixelMatrix(0f, size, 0f, size);
                if (!_cartLensMat.SetPass(0)) return false;
                float x0 = TextureArt.CartLensMinX;
                float x1 = TextureArt.CartLensMaxX + 1;
                float y0 = TextureArt.CartLensMinY;
                float y1 = TextureArt.CartLensMaxY + 1;
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0f, 0f); GL.Vertex3(x0, y0, 0f);
                GL.TexCoord2(1f, 0f); GL.Vertex3(x1, y0, 0f);
                GL.TexCoord2(1f, 1f); GL.Vertex3(x1, y1, 0f);
                GL.TexCoord2(0f, 1f); GL.Vertex3(x0, y1, 0f);
                GL.End();
                return true;
            }
            finally
            {
                GL.PopMatrix();
            }
        }

        private void ApplyCartLens(ref CartState state, bool active, bool braking, bool lensTargetsReady)
        {
            if (!TextureArt.ShouldApplyCartLens(
                    active, state.LensOverridden, state.LensBraking, braking, lensTargetsReady,
                    state.LensGeneration, _cartLensGeneration))
                return;
            if (!active || state.BodyRenderer == null)
            {
                RestoreCartLens(ref state);
                return;
            }
            Material mat = state.BodyRenderer.sharedMaterial;
            if (mat == null || !mat.HasProperty(EmissiveTexId) || !mat.IsKeywordEnabled(EmissiveKeyword))
            {
                RestoreCartLens(ref state);
                return;
            }
            Texture matTex = mat.GetTexture(EmissiveTexId);
            if (matTex != null && matTex != _cartTailEmissive && matTex != _cartBrakeEmissive)
                state.OrigEmissiveTex = matTex;
            Texture srcTex = state.OrigEmissiveTex != null ? state.OrigEmissiveTex : matTex;
            if (!lensTargetsReady && srcTex != null && srcTex != _cartTailEmissive && srcTex != _cartBrakeEmissive)
                EnsureCartLensTextures(srcTex);
            RenderTexture wanted = braking ? _cartBrakeEmissive : _cartTailEmissive;
            if (wanted == null || !wanted.IsCreated()) return;
            state.BodyRenderer.GetPropertyBlock(_cartLensBlock);
            if (_cartLensBlock.GetTexture(EmissiveTexId) != wanted)
            {
                _cartLensBlock.SetTexture(EmissiveTexId, wanted);
                state.BodyRenderer.SetPropertyBlock(_cartLensBlock);
            }
            state.LensOverridden = true;
            state.LensBraking = braking;
            state.LensGeneration = _cartLensGeneration;
            _anyCartOverridden = true;
        }

        private void RestoreCartLens(ref CartState state)
        {
            if (!state.LensOverridden) return;
            state.LensOverridden = false;
            state.LensBraking = false;
            state.LensGeneration = 0;
            if (state.BodyRenderer == null) return;
            state.BodyRenderer.GetPropertyBlock(_cartLensBlock);
            bool burning = (_cartLensBlock.HasInt(BurningEnableId) && _cartLensBlock.GetInt(BurningEnableId) != 0) ||
                           (_cartLensBlock.HasFloat(BurningEnableId) && _cartLensBlock.GetFloat(BurningEnableId) > 0f);
            if (!burning)
            {
                state.BodyRenderer.SetPropertyBlock(null);
                return;
            }
            Texture restoreTex = state.OrigEmissiveTex != null ? state.OrigEmissiveTex : Texture2D.blackTexture;
            _cartLensBlock.SetTexture(EmissiveTexId, restoreTex);
            state.BodyRenderer.SetPropertyBlock(_cartLensBlock);
        }

        private void SetCartHeadlights(GolfCartVfx cart, bool active)
        {
            if (active)
            {
                TrackCart(cart);
                return;
            }
            for (int i = _carts.Count - 1; i >= 0; i--)
            {
                if (_carts[i].Cart == cart)
                {
                    CartState existing = _carts[i];
                    SetCartVanillaVisible(ref existing, visible: true);
                    RestoreCartLens(ref existing);
                    _carts[i] = existing;
                    return;
                }
                if (_carts[i].Cart == null) _carts.RemoveAt(i);
            }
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
        private static readonly AccessTools.FieldRef<GolfCartMovement, int> CartForwardInput = TryBindCartForwardInput();

        private static AccessTools.FieldRef<MineVfx, float> TryBindMineEmission()
        {
            try { return AccessTools.FieldRefAccess<MineVfx, float>("emission"); }
            catch (Exception) { return null; }
        }

        private static AccessTools.FieldRef<GolfCartMovement, int> TryBindCartForwardInput()
        {
            try { return AccessTools.FieldRefAccess<GolfCartMovement, int>("forwardInput"); }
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

        private void ReleaseDroppedFollow(Active dropped)
        {
            if (dropped.Look.Follows) ReleaseFollowIdIfUnused(dropped.EffectId);
        }

        private void Update(LightPool pool, float strength)
        {
            _listening = true;

            if (_incoming.Count > 0)
            {
                int room = Math.Max(0, MaxActiveVfx - _active.Count);
                if (_incoming.Count > room)
                {
                    if (_releaseDroppedFollow == null) _releaseDroppedFollow = ReleaseDroppedFollow;
                    QueuePolicy.DropIncomingOverflow(_incoming, room, _releaseDroppedFollow);
                }
                for (int i = 0; i < _incoming.Count; i++) _active.Add(_incoming[i]);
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
                    float level;
                    Vector3 position = a.Position;
                    if (a.Look.Follows)
                    {
                        bool mutated = false;
                        if (a.Stopped < 0f)
                        {
                            bool playing = a.Effect != null && a.Effect.isActiveAndEnabled && a.Effect.IsPlaying;
                            if (playing)
                            {
                                if (!a.HasPlayed) { a.HasPlayed = true; mutated = true; }
                                if (a.Follow != null) { a.Position = position = a.Follow.position; mutated = true; }
                            }
                            else if (!a.HasPlayed)
                            {
                                // A delayed trail may start in the coroutine phase later this frame; drop it if it never plays.
                                if (a.Effect == null || now - a.Start > 0.1f)
                                {
                                    int dropId = a.EffectId;
                                    _active.RemoveAt(i);
                                    ReleaseFollowIdIfUnused(dropId);
                                }
                                continue;
                            }
                            else
                            {
                                a.Stopped = now;
                                mutated = true;
                                _active[i] = a;
                                ReleaseFollowIdIfUnused(a.EffectId);
                                mutated = false;
                            }
                        }
                        if (mutated) _active[i] = a;
                        // Full while the trail plays (after a short rise), then out over Seconds; never past 30 s.
                        level = Mathf.Clamp01((now - a.Start) / 0.05f);
                        if (a.Stopped >= 0f) level *= 1f - (now - a.Stopped) / a.Look.Seconds;
                        if ((a.Stopped >= 0f && level <= 0f) || now - a.Start > 30f)
                        {
                            int dropId = a.EffectId;
                            _active.RemoveAt(i);
                            ReleaseFollowIdIfUnused(dropId);
                            continue;
                        }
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

            if (!_subFailed[0]) { try { UpdateFireballs(pool, strength); } catch (Exception e) { FailSub(0, "Fireballs", e); } }
            if (!_subFailed[1]) { try { UpdateRailguns(pool, strength); } catch (Exception e) { FailSub(1, "Railguns", e); } }
            if (!_subFailed[2]) { try { UpdateSwitcheroos(pool, strength); } catch (Exception e) { FailSub(2, "Switcheroos", e); } }
            if (!_subFailed[3]) { try { UpdateTethers(pool, strength); } catch (Exception e) { FailSub(3, "Tethers", e); } }
            if (!_subFailed[4]) { try { UpdateCartLights(pool, strength); } catch (Exception e) { FailSub(4, "Golf carts", e); } }
            if (!_subFailed[5]) { try { UpdateThrusters(pool, strength); } catch (Exception e) { FailSub(5, "Rocket thrusters", e); } }
            if (!_subFailed[6]) { try { UpdateGeysers(pool, strength); } catch (Exception e) { FailSub(6, "Lava geysers", e); } }
            if (!_subFailed[7]) { try { UpdateMines(pool, strength); } catch (Exception e) { FailSub(7, "Landmines", e); } }
            if (!_subFailed[8]) { try { UpdateItemBoxes(pool, strength); } catch (Exception e) { FailSub(8, "Item boxes", e); } }
        }

        private void FailSub(int index, string label, Exception e)
        {
            _subFailed[index] = true;
            CoreLog.Source?.LogError($"[FAILED] Effect lights ({label}): {e}\n{label} lighting is off until the game restarts; other effect lights carry on.");
            if (index == 4)
            {
                try { RestoreCartHeadlights(); }
                catch { /* best-effort restore after cart lighting failure */ }
            }
        }

        private const float FireballLightDistance = 75f;

        private void UpdateFireballs(LightPool pool, float strength)
        {
            if (_fireballs.Count == 0) return;
            Camera camera = GameManager.Camera;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            bool haveEye = camera != null;
            float maxDistSq = FireballLightDistance * FireballLightDistance;
            bool steady = GameFlashes.Off || Vr.IsRunning;
            float t = Time.time;
            for (int i = _fireballs.Count - 1; i >= 0; i--)
            {
                Fireball fb = _fireballs[i];
                if (fb == null || !fb.isActiveAndEnabled) { _fireballs.RemoveAt(i); continue; }
                Vector3 pos = fb.transform.position;
                if (haveEye && (pos - eye).sqrMagnitude > maxDistSq) continue;
                bool flying = fb.NetworkisInitialized;
                bool blueTeam = fb.Networkshooter != null && fb.Networkshooter.GetEffectiveTeam() == Team.Blue;
                float flicker = steady ? 1f : 0.92f + 0.08f * Mathf.Sin(t * 23f + i * 1.7f) * Mathf.Cos(t * 13f);
                pool.Request(new LightRequest
                {
                    Position = pos,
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

        private void UpdateCartLights(LightPool pool, float strength)
        {
            if (_carts.Count == 0) return;
            if (!pool.CanRender)
            {
                RestoreCartHeadlights();
                return;
            }
            float nightFactor = _environment != null ? Mathf.InverseLerp(0f, 0.45f, _environment.Darkness) : 1f;
            float dark = Mathf.Lerp(0.2f, 1f, nightFactor);
            GolfCartVfx localCartVfx = null;
            PlayerInfo local = GameManager.LocalPlayerInfo;
            if (local != null && local.ActiveGolfCartSeat.IsValid())
                localCartVfx = local.ActiveGolfCartSeat.golfCart.Vfx;
            Camera camera = GameManager.Camera;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            bool haveEye = camera != null;
            bool lensTargetsReady = _cartTailEmissive != null && _cartBrakeEmissive != null &&
                                    _cartTailEmissive.IsCreated() && _cartBrakeEmissive.IsCreated();

            for (int i = _carts.Count - 1; i >= 0; i--)
            {
                CartState state = _carts[i];
                GolfCartVfx cart = state.Cart;
                if (cart == null)
                {
                    _carts.RemoveAt(i);
                    continue;
                }
                if (!cart.isActiveAndEnabled)
                {
                    SetCartVanillaVisible(ref state, visible: true);
                    RestoreCartLens(ref state);
                    _carts[i] = state;
                    continue;
                }
                if (!state.ComponentsResolved)
                {
                    state.ComponentsResolved = true;
                    state.Info = cart.GetComponentInParent<GolfCartInfo>();
                    state.Movement = state.Info != null ? state.Info.Movement : cart.GetComponentInParent<GolfCartMovement>();
                }
                if (!state.BodySearched && state.Info != null)
                {
                    state.BodySearched = true;
                    state.BodyRenderer = FindCartBodyRenderer(state.Info);
                }

                bool headlightsOn = cart.HeadlightsContainer != null && cart.HeadlightsAreOn;
                SetCartVanillaVisible(ref state, visible: !headlightsOn);
                if (headlightsOn) _anyCartOverridden = true;

                Transform tr = cart.transform;
                bool isLocal = cart == localCartVfx;
                float distSq = haveEye ? (tr.position - eye).sqrMagnitude : 0f;

                if (headlightsOn)
                {
                    Quaternion baseRot = Quaternion.LookRotation(tr.forward, tr.up);
                    // Nearby carts get the real left/right pair; far ones (where the two beams merge anyway) one centred
                    // beam, so a big lobby doesn't spend the whole light pool on headlights.
                    bool dual = isLocal || !haveEye || distSq <= DualBeamDistance * DualBeamDistance;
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

                // Rear tail lights (occupied or headlights on) and bright crimson brake lights (day & night):
                // both 3D lenses glow via per-renderer emissive override, while dynamic spots aim straight back
                // and slightly to the sides (pitched up so they don't paint cones onto flat ground).
                bool hasDriver = state.Info != null && state.Info.TryGetDriver(out _);
                bool braking = hasDriver && state.Movement != null && CartForwardInput != null && CartForwardInput(state.Movement) < 0;
                ApplyCartLens(ref state, active: headlightsOn, braking: braking, lensTargetsReady: lensTargetsReady);
                _carts[i] = state;
                if (!hasDriver && !headlightsOn) continue;

                Quaternion rearBase = Quaternion.LookRotation(-tr.forward, tr.up);
                bool dualRear = isLocal || !haveEye || distSq <= DualRearDistance * DualRearDistance;
                if (braking)
                {
                    float brakeIntensity = Mathf.Lerp(32f, 65f, nightFactor) * strength;
                    if (dualRear)
                    {
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(LeftTailLocal),
                            Color = BrakeRed,
                            Intensity = brakeIntensity,
                            Range = 14f,
                            SpotAngle = 46f,
                            HasRotation = true,
                            Rotation = rearBase * BrakeLeftRot,
                            Priority = isLocal ? 1.65f : 1.3f,
                        });
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(RightTailLocal),
                            Color = BrakeRed,
                            Intensity = brakeIntensity,
                            Range = 14f,
                            SpotAngle = 46f,
                            HasRotation = true,
                            Rotation = rearBase * BrakeRightRot,
                            Priority = isLocal ? 1.65f : 1.25f,
                        });
                    }
                    else
                    {
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(CenterTailLocal),
                            Color = BrakeRed,
                            Intensity = brakeIntensity * 1.25f,
                            Range = 15f,
                            SpotAngle = 48f,
                            HasRotation = true,
                            Rotation = rearBase * BrakeCenterRot,
                            Priority = 1.15f,
                        });
                    }
                }
                else
                {
                    float tailIntensity = Mathf.Lerp(1.6f, 2.8f, nightFactor) * strength;
                    if (dualRear)
                    {
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(LeftTailLocal),
                            Color = TailRed,
                            Intensity = tailIntensity,
                            Range = 4.5f,
                            SpotAngle = 52f,
                            HasRotation = true,
                            Rotation = rearBase * TailLeftRot,
                            Priority = isLocal ? 1.25f : 1.0f,
                        });
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(RightTailLocal),
                            Color = TailRed,
                            Intensity = tailIntensity,
                            Range = 4.5f,
                            SpotAngle = 52f,
                            HasRotation = true,
                            Rotation = rearBase * TailRightRot,
                            Priority = isLocal ? 1.2f : 0.95f,
                        });
                    }
                    else if (!haveEye || distSq <= TailLightDistance * TailLightDistance)
                    {
                        pool.Request(new LightRequest
                        {
                            Position = tr.TransformPoint(CenterTailLocal),
                            Color = TailRed,
                            Intensity = tailIntensity * 1.25f,
                            Range = 4.8f,
                            SpotAngle = 54f,
                            HasRotation = true,
                            Rotation = rearBase * TailCenterRot,
                            Priority = 0.9f,
                        });
                    }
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
            float darkScale = _environment != null ? GpuPolicy.ItemBoxDaylightScale(_environment.Darkness) : 1f;
            if (darkScale <= 0f) return;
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
                    Intensity = 1.4f * darkScale * strength,
                    Range = 4.2f,
                    Priority = 0.55f,
                });
            }
        }

        private void RestoreCartHeadlights()
        {
            if (!_anyCartOverridden) return;
            _anyCartOverridden = false;
            for (int i = _carts.Count - 1; i >= 0; i--)
            {
                CartState state = _carts[i];
                if (state.Cart == null)
                {
                    _carts.RemoveAt(i);
                    continue;
                }
                SetCartVanillaVisible(ref state, visible: true);
                RestoreCartLens(ref state);
                _carts[i] = state;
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
            _thrusters.Clear();
            _geysers.Clear();
            _mines.Clear();
            // GolfCartVfx.Awake and ItemSpawnerVisuals.Awake can run during scene load before BiomeChanged fires;
            // prune destroyed entries rather than wiping live ones.
            for (int i = _carts.Count - 1; i >= 0; i--)
                if (_carts[i].Cart == null) _carts.RemoveAt(i);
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
            for (int i = _carts.Count - 1; i >= 0; i--)
            {
                CartState state = _carts[i];
                if (state.Cart == null)
                {
                    _carts.RemoveAt(i);
                }
                else if (!state.Cart.isActiveAndEnabled || state.Cart.HeadlightsContainer == null || !state.Cart.HeadlightsAreOn)
                {
                    SetCartVanillaVisible(ref state, visible: true);
                    RestoreCartLens(ref state);
                    _carts[i] = state;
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
            _followEffectIds.Clear();
            RestoreCartHeadlights();
        }

        internal void Destroy()
        {
            Restore();
            ClearTracked();
            _carts.Clear();
            _itemBoxes.Clear();
            if (_cartTailEmissive != null) { _cartTailEmissive.Release(); UnityEngine.Object.Destroy(_cartTailEmissive); _cartTailEmissive = null; }
            if (_cartBrakeEmissive != null) { _cartBrakeEmissive.Release(); UnityEngine.Object.Destroy(_cartBrakeEmissive); _cartBrakeEmissive = null; }
            if (_cartTailPatch != null) { UnityEngine.Object.Destroy(_cartTailPatch); _cartTailPatch = null; }
            if (_cartBrakePatch != null) { UnityEngine.Object.Destroy(_cartBrakePatch); _cartBrakePatch = null; }
            if (_cartLensMat != null) { UnityEngine.Object.Destroy(_cartLensMat); _cartLensMat = null; }
            _cartLensGeneration = 0;
            _nextCartLensRetry = 0f;
            _cartLensFailed = false;
        }
    }
}
