using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>
    /// The game's wind, as the HUD wind arrow shows it and the ball flies with it: the direction it blows
    /// toward on the ground (world x, z) and its speed in km/h. The same for every player in a match.
    /// Rain, cartoon rain and snow drift with it.
    /// </summary>
    internal static class GameWind
    {
        private static bool _broken;

        /// <summary>The direction the wind blows toward, world x and z, unit length; zero with no wind.</summary>
        internal static Vector2 Direction
        {
            get
            {
                if (_broken) return Vector2.zero;
                try
                {
                    Vector2 flat = ReadFlatDirection();
                    return flat.sqrMagnitude > 1e-6f ? flat.normalized : Vector2.zero;
                }
                catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
                {
                    _broken = true;
                    CoreLog.FailedOnce("game:wind", "Couldn't read the game's wind; weather will fall straight down", e);
                    return Vector2.zero;
                }
                catch (Exception e)
                {
                    CoreLog.FailedOnce("game:wind:transient", "Temporarily couldn't read the game's wind", e);
                    return Vector2.zero;
                }
            }
        }

        /// <summary>Wind speed in km/h (the game's unit); 0 with no wind, or where the game has none.</summary>
        internal static float SpeedKmh
        {
            get
            {
                if (_broken) return 0f;
                try
                {
                    if (ReadFlatDirection().sqrMagnitude <= 1e-6f) return 0f;
                    return Mathf.Max(0f, ReadSpeed());
                }
                catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
                {
                    _broken = true;
                    CoreLog.FailedOnce("game:wind", "Couldn't read the game's wind; weather will fall straight down", e);
                    return 0f;
                }
                catch (Exception e)
                {
                    CoreLog.FailedOnce("game:wind:transient", "Temporarily couldn't read the game's wind", e);
                    return 0f;
                }
            }
        }

        // Kept out of line so a renamed WindManager member throws inside the caller's try/catch rather than at JIT time.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Vector2 ReadFlatDirection()
        {
            Vector3 d = WindManager.CurrentWindDirection;
            return new Vector2(d.x, d.z);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float ReadSpeed() => WindManager.CurrentWindSpeed;

        internal static void Reset() => _broken = false;
    }
}
