using System;
using System.Runtime.CompilerServices;

namespace LightGreen.Core
{
    /// <summary>
    /// The game's own "Explosion flashes" and "Camera flashes" options (General settings). When the player has turned
    /// them off, LightGreen's flashes are gentle too: a slower rise, half the brightness and no flicker.
    /// </summary>
    internal static class GameFlashes
    {
        private static bool _explosionBroken;
        private static bool _cameraBroken;
        private static bool _lastExplosionOff;
        private static bool _lastCameraOff;

        /// <summary>True when the player turned the game's explosion flashes off. Read each frame; cheap.</summary>
        internal static bool Off
        {
            get
            {
                if (_explosionBroken) return _lastExplosionOff;
                try
                {
                    _lastExplosionOff = ReadExplosionFlashesOff();
                    return _lastExplosionOff;
                }
                catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
                {
                    _explosionBroken = true;
                    CoreLog.FailedOnce("game:flashes", "Couldn't read the game's Explosion flashes setting", e);
                    return _lastExplosionOff;
                }
                catch (Exception e)
                {
                    CoreLog.FailedOnce("game:flashes:transient", "Temporarily couldn't read the game's Explosion flashes setting", e);
                    return _lastExplosionOff;
                }
            }
        }

        /// <summary>True when the player turned the game's camera flashes off. Read each frame; cheap.</summary>
        internal static bool CameraFlashesOff
        {
            get
            {
                if (_cameraBroken) return _lastCameraOff;
                try
                {
                    _lastCameraOff = ReadCameraFlashesOff();
                    return _lastCameraOff;
                }
                catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
                {
                    _cameraBroken = true;
                    CoreLog.FailedOnce("game:cameraflashes", "Couldn't read the game's Camera flashes setting", e);
                    return _lastCameraOff;
                }
                catch (Exception e)
                {
                    CoreLog.FailedOnce("game:cameraflashes:transient", "Temporarily couldn't read the game's Camera flashes setting", e);
                    return _lastCameraOff;
                }
            }
        }

        // Kept out of line so a renamed game setting throws inside the caller's try/catch rather than at JIT time.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadExplosionFlashesOff()
        {
            GameSettings.GeneralSettings general = GameSettings.All?.General;
            return general != null && !general.ExplosionFlashes;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadCameraFlashesOff()
        {
            GameSettings.GeneralSettings general = GameSettings.All?.General;
            return general != null && !general.CameraFlashes;
        }

        internal static void Reset()
        {
            _explosionBroken = false;
            _cameraBroken = false;
            _lastExplosionOff = false;
            _lastCameraOff = false;
        }
    }
}
