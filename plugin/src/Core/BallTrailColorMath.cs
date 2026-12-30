using System;
using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>
    /// Pure color parsing, override eligibility, and exact comparison helpers for LightGreen's airborne golf ball
    /// trail color override (<c>[4. Weather &amp; Trails]</c> <c>BallTrailColor</c>, <c>BallTrailOwnOnly</c>,
    /// <c>BallTrailOverrideTeam</c>). Tested offline without Unity runtime dependencies.
    /// </summary>
    internal static class BallTrailColorMath
    {
        internal const string DefaultValue = "Default";

        /// <summary>
        /// Parses a user-configured trail color (<c>Default</c>/<c>None</c>/<c>Vanilla</c>, a named preset, or
        /// <c>#RGB</c>/<c>#RRGGBB</c>/<c>#RRGGBBAA</c> hex with optional leading <c>#</c>).
        /// </summary>
        internal static bool TryParseColor(string input, out Color color, out bool isDefault, out string error)
        {
            color = Color.white;
            isDefault = true;
            error = null;

            if (string.IsNullOrWhiteSpace(input)) return true;

            string trimmed = input.Trim();
            if (trimmed.Equals(DefaultValue, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Vanilla", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (TryNamedColor(trimmed, out Color named))
            {
                color = named;
                isDefault = false;
                return true;
            }

            if (TryHexColor(trimmed, out Color hex))
            {
                color = hex;
                isDefault = false;
                return true;
            }

            error = $"Unknown ball trail color '{trimmed}' (use Default, a named color like Mint/Cyan/Red, or hex like #A8DCAB).";
            return false;
        }

        /// <summary>
        /// Determines whether a ball's airborne trail should be overridden based on custom color presence,
        /// own-ball-only filtering, and team-color preservation.
        /// </summary>
        internal static bool ShouldOverride(
            bool hasCustomColor, bool ownOnly, bool isLocalBall, bool overrideTeam, bool hasTeamColor)
        {
            if (!hasCustomColor) return false;
            if (ownOnly && !isLocalBall) return false;
            if (hasTeamColor && !overrideTeam) return false;
            return true;
        }

        /// <summary>True when two sRGB colors match to 8-bit channel precision.</summary>
        internal static bool SameColor(Color a, Color b)
        {
            Color32 ca = a;
            Color32 cb = b;
            return ca.r == cb.r && ca.g == cb.g && ca.b == cb.b && ca.a == cb.a;
        }

        /// <summary>
        /// True when a team color update transitioned an overridden trail back to vanilla/team colors, so alive
        /// particles must be retinted to the updated stock color immediately.
        /// </summary>
        internal static bool ShouldRetintLiveParticlesToStock(bool wasOverridden, bool nowOverridden) =>
            wasOverridden && !nowOverridden;

        /// <summary>
        /// True when <c>ProjectileTrail.Initialize</c> (called during <c>Hittable.Awake</c>, before <c>Start</c>'s
        /// <c>SetTeam</c>) may track and snapshot a ball trail immediately. When <c>TeamPatch</c> is unavailable,
        /// tracking is deferred to post-<c>Start</c> <c>Apply</c> so temporary Awake white never overwrites team color.
        /// </summary>
        internal static bool ShouldTrackAtInit(bool teamHookLive) => teamHookLive;

        private static bool TryNamedColor(string name, out Color color)
        {
            switch (name.ToLowerInvariant())
            {
                case "white":   color = new Color(1f, 1f, 1f, 1f); return true;
                case "red":     color = new Color(1f, 0.22f, 0.22f, 1f); return true;
                case "orange":  color = new Color(1f, 0.52f, 0.12f, 1f); return true;
                case "gold":    color = new Color(1f, 0.80f, 0.20f, 1f); return true;
                case "yellow":  color = new Color(1f, 0.94f, 0.24f, 1f); return true;
                case "green":   color = new Color(0.24f, 0.88f, 0.34f, 1f); return true;
                case "mint":    color = new Color(168f / 255f, 220f / 255f, 171f / 255f, 1f); return true;
                case "cyan":    color = new Color(0f, 1f, 1f, 1f); return true;
                case "blue":    color = new Color(0.24f, 0.56f, 1f, 1f); return true;
                case "purple":  color = new Color(0.66f, 0.32f, 1f, 1f); return true;
                case "magenta": color = new Color(1f, 0.22f, 0.82f, 1f); return true;
                case "pink":    color = new Color(1f, 0.45f, 0.78f, 1f); return true;
                case "black":   color = new Color(0f, 0f, 0f, 1f); return true;
                default:
                    color = Color.white;
                    return false;
            }
        }

        private static bool TryHexColor(string s, out Color color)
        {
            color = Color.white;
            int offset = s.Length > 0 && s[0] == '#' ? 1 : 0;
            int len = s.Length - offset;
            if (len != 3 && len != 6 && len != 8) return false;

            if (len == 3)
            {
                int r = HexNibble(s[offset]);
                int g = HexNibble(s[offset + 1]);
                int b = HexNibble(s[offset + 2]);
                if (r < 0 || g < 0 || b < 0) return false;
                color = new Color((r * 17) / 255f, (g * 17) / 255f, (b * 17) / 255f, 1f);
                return true;
            }

            int rb = HexByte(s, offset);
            int gb = HexByte(s, offset + 2);
            int bb = HexByte(s, offset + 4);
            int ab = len == 8 ? HexByte(s, offset + 6) : 255;
            if (rb < 0 || gb < 0 || bb < 0 || ab < 0) return false;

            color = new Color(rb / 255f, gb / 255f, bb / 255f, ab / 255f);
            return true;
        }

        private static int HexByte(string s, int i)
        {
            int hi = HexNibble(s[i]);
            int lo = HexNibble(s[i + 1]);
            return hi < 0 || lo < 0 ? -1 : (hi << 4) | lo;
        }

        private static int HexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }
}
