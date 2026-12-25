using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;

namespace LightGreen.Presets
{
    /// <summary>
    /// Dropdown choices for <c>[5. World &amp; Lens] Skyline</c>: <c>Off</c> plus any custom <c>.jpg</c>/<c>.png</c>
    /// skylines installed in <c>BepInEx/config/LightGreen.skies/</c>. Accepts any non-empty name so user files added
    /// while playing aren't reset.
    /// </summary>
    internal sealed class SkyChoices : AcceptableValueList<string>
    {
        private static int _cachedRevision = -1;
        private static string[] _cachedValues;
        private static string _cachedDescription;

        internal SkyChoices() : base(Current()) { }

        public override string[] AcceptableValues => Current();

        public override bool IsValid(object value) => value is string name && name.Trim().Length > 0;

        public override object Clamp(object value) =>
            value is string name && name.Trim().Length > 0 ? name : SkyStore.OffMode;

        public override string ToDescriptionString()
        {
            string[] values = Current();
            if (_cachedDescription != null) return _cachedDescription;
            _cachedDescription = "# Acceptable values: " + string.Join(", ", values.Select(SkyStore.SanitizeName).Where(n => n.Length > 0));
            return _cachedDescription;
        }

        internal static void Invalidate()
        {
            _cachedRevision = -1;
            _cachedValues = null;
            _cachedDescription = null;
        }

        internal static string[] Current()
        {
            int rev = SkyStore.Revision;
            if (_cachedValues != null && _cachedRevision == rev) return _cachedValues;
            var names = new List<string> { SkyStore.OffMode };
            if (rev > 0) names.AddRange(SkyStore.Names);
            _cachedValues = names.ToArray();
            _cachedDescription = null;
            _cachedRevision = rev;
            return _cachedValues;
        }
    }
}
