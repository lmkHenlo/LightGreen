using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;

namespace LightGreen.Presets
{
    /// <summary>
    /// The choices for Filters.Filter: None and every filter LightGreen has loaded, read afresh each time. BepInEx writes
    /// them into the config file as "# Acceptable values:", which r2modman and in-game config editors show as a dropdown.
    /// Unlike BepInEx's own list it accepts any name, so a filter added while playing, or typed by hand, isn't reset to
    /// None; a name that isn't a filter shows no filter and is reported in the log.
    /// </summary>
    internal sealed class FilterChoices : AcceptableValueList<string>
    {
        private static int _cachedRevision = -1;
        private static string[] _cachedValues;
        private static string _cachedDescription;

        internal FilterChoices() : base(Current()) { }

        public override string[] AcceptableValues => Current();

        public override bool IsValid(object value) => value is string name && name.Trim().Length > 0;

        public override object Clamp(object value) =>
            value is string name && name.Trim().Length > 0 ? name : FilterStore.NoFilter;

        public override string ToDescriptionString()
        {
            string[] values = Current();
            if (_cachedDescription != null) return _cachedDescription;
            _cachedDescription = "# Acceptable values: " + string.Join(", ", values.Select(FilterStore.SanitizeName).Where(n => n.Length > 0));
            return _cachedDescription;
        }

        internal static void Invalidate()
        {
            _cachedRevision = -1;
            _cachedValues = null;
            _cachedDescription = null;
        }

        /// <summary>None, then the loaded filters in F11 order (the built-in ones until the filters file is read).</summary>
        internal static string[] Current()
        {
            int rev = FilterStore.Revision;
            if (_cachedValues != null && _cachedRevision == rev) return _cachedValues;
            var names = new List<string> { FilterStore.NoFilter };
            if (rev > 0) names.AddRange(FilterStore.Names);
            else names.AddRange(DefaultFilters.Create().filters.Select(f => f.name));
            _cachedValues = names.ToArray();
            _cachedDescription = null;
            _cachedRevision = rev;
            return _cachedValues;
        }
    }
}
