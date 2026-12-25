using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LightGreen.Core
{
    /// <summary>
    /// Material changes that can be undone. The first time a keyword or property of a material is read
    /// or set through this class, its stock value is remembered; Restore puts every one back. Values
    /// are always computed from the stock ones, so applying again never compounds.
    /// </summary>
    internal sealed class MaterialEdits
    {
        /// <summary>Maximum steady-state seconds between material renderer sweeps after a hole settles.</summary>
        internal const float MaxScanDelay = 45f;

        /// <summary>
        /// Backoff schedule (in seconds) between material renderer sweeps after a hole/biome load:
        /// eager at first (3 s × 3 for late-loading cosmetics/players), then 6 s → 15 s → 45 s steady-state.
        /// </summary>
        internal static float NextScanDelay(int scanIndex)
        {
            if (scanIndex < 3) return 3f;
            if (scanIndex == 3) return 6f;
            if (scanIndex == 4) return 15f;
            return MaxScanDelay;
        }

        private sealed class Stock
        {
            internal Dictionary<string, bool> Keywords;
            internal Dictionary<int, float> Floats;
            internal Dictionary<int, Color> Colors;
            internal Dictionary<int, Vector4> Vectors;
            internal Dictionary<int, float> LastFloats;
            internal Dictionary<int, Color> LastColors;
        }

        private static readonly Dictionary<string, int> PropertyIds = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<int, string> PropertyNames = new Dictionary<int, string>();
        private static readonly Dictionary<(int ShaderId, int PropertyId), bool> IntegerProperties = new Dictionary<(int, int), bool>();

        internal static int RegisterProperty(string property)
        {
            if (!PropertyIds.TryGetValue(property, out int id))
            {
                id = Shader.PropertyToID(property);
                PropertyIds[property] = id;
                PropertyNames[id] = property;
            }
            return id;
        }

        private static int PropId(string property) => RegisterProperty(property);

        private readonly Dictionary<Material, Stock> _stock = new Dictionary<Material, Stock>();
        private readonly List<Material> _deadMaterials = new List<Material>();
        private readonly List<string> _deadNames = new List<string>();

        // The game copies materials at runtime (cosmetics are instanced from their asset), and a copy of an edited
        // material starts out with LightGreen's values; these let the copy be recognised and given its real stock
        // values. First by name: a copy is called "<original> (Instance)", and the original's own stock value is
        // exact. Failing that, by value (instanced copies only): which stock value each value LightGreen wrote replaced.
        private readonly Dictionary<string, Material> _byName = new Dictionary<string, Material>();
        private readonly Dictionary<int, Origins<Color>> _colorOrigins = new Dictionary<int, Origins<Color>>();
        private readonly Dictionary<int, Origins<float>> _floatOrigins = new Dictionary<int, Origins<float>>();

        /// <summary>
        /// Ref-counted latest-written-value lookup mapping each active value LightGreen wrote back to its stock value.
        /// Replacing a material's previous value evicts stale blend frames immediately so continuous day-night cycles
        /// never churn or wipe static entries, while conflicting stocks on the same value remain marked ambiguous.
        /// </summary>
        internal sealed class Origins<T>
        {
            private struct Bucket
            {
                internal T Stock;
                internal int Count;
                internal Dictionary<T, int> Multi;
            }

            private readonly Dictionary<T, Bucket> _buckets = new Dictionary<T, Bucket>();

            internal int Count => _buckets.Count;

            internal void Remember(T value, T stock)
            {
                if (_buckets.Count > 4096) _buckets.Clear();
                if (!_buckets.TryGetValue(value, out Bucket b))
                {
                    _buckets[value] = new Bucket { Stock = stock, Count = 1 };
                    return;
                }
                if (b.Multi == null)
                {
                    if (EqualityComparer<T>.Default.Equals(b.Stock, stock))
                    {
                        b.Count++;
                        _buckets[value] = b;
                        return;
                    }
                    b.Multi = new Dictionary<T, int>
                    {
                        [b.Stock] = b.Count,
                        [stock] = 1,
                    };
                    b.Count = 0;
                    _buckets[value] = b;
                    return;
                }
                b.Multi.TryGetValue(stock, out int c);
                b.Multi[stock] = c + 1;
            }

            internal void Forget(T value, T stock)
            {
                if (!_buckets.TryGetValue(value, out Bucket b)) return;
                if (b.Multi == null)
                {
                    if (!EqualityComparer<T>.Default.Equals(b.Stock, stock)) return;
                    b.Count--;
                    if (b.Count <= 0) _buckets.Remove(value);
                    else _buckets[value] = b;
                    return;
                }
                if (!b.Multi.TryGetValue(stock, out int c)) return;
                if (c <= 1) b.Multi.Remove(stock);
                else b.Multi[stock] = c - 1;
                if (b.Multi.Count == 0)
                {
                    _buckets.Remove(value);
                }
                else if (b.Multi.Count == 1)
                {
                    foreach (KeyValuePair<T, int> only in b.Multi)
                    {
                        b.Stock = only.Key;
                        b.Count = only.Value;
                        b.Multi = null;
                        _buckets[value] = b;
                        break;
                    }
                }
            }

            internal void Replace(T previousValue, T newValue, T stock)
            {
                if (EqualityComparer<T>.Default.Equals(previousValue, newValue)) return;
                Forget(previousValue, stock);
                Remember(newValue, stock);
            }

            internal bool TryGet(T value, out T stock)
            {
                if (_buckets.TryGetValue(value, out Bucket b) && b.Multi == null && b.Count > 0)
                {
                    stock = b.Stock;
                    return true;
                }
                stock = default;
                return false;
            }
        }

        internal int Count => _stock.Count;

        private Stock For(Material m)
        {
            if (!_stock.TryGetValue(m, out Stock s))
            {
                _stock[m] = s = new Stock();
                string name = m.name;
                if (!name.EndsWith(InstanceSuffix, StringComparison.Ordinal) && (!_byName.TryGetValue(name, out Material known) || known == null))
                    _byName[name] = m;
            }
            return s;
        }

        private const string InstanceSuffix = " (Instance)";

        /// <summary>The tracked material a copy was made from, by its name, if there is one.</summary>
        private Material OriginalMaterialOf(Material copy)
        {
            string name = copy.name;
            if (!name.EndsWith(InstanceSuffix, StringComparison.Ordinal)) return null;
            while (name.EndsWith(InstanceSuffix, StringComparison.Ordinal)) name = name.Substring(0, name.Length - InstanceSuffix.Length);
            if (!_byName.TryGetValue(name, out Material original) || original == null || original == copy) return null;
            return _stock.ContainsKey(original) ? original : null;
        }

        internal bool StockKeyword(Material m, string keyword)
        {
            Stock s = For(m);
            if (s.Keywords == null) s.Keywords = new Dictionary<string, bool>();
            if (!s.Keywords.TryGetValue(keyword, out bool on)) s.Keywords[keyword] = on = m.IsKeywordEnabled(keyword);
            return on;
        }

        /// <summary>
        /// True if the material's shader declares the property as an integer (Int), such as the toon
        /// shader's _FresnelEnable and _SnowEnable toggles. Cached per (shader, propertyId) so FindPropertyIndex
        /// doesn't scan the shader's property list on every write.
        /// </summary>
        private static bool IsInteger(Material m, int id)
        {
            Shader shader = m.shader;
            if (shader == null) return false;
            var key = (shader.GetInstanceID(), id);
            if (!IntegerProperties.TryGetValue(key, out bool isInt))
            {
                string propName = PropertyNames.TryGetValue(id, out string name) ? name : "";
                int index = propName.Length > 0 ? shader.FindPropertyIndex(propName) : -1;
                isInt = index >= 0 && shader.GetPropertyType(index) == ShaderPropertyType.Int;
                if (IntegerProperties.Count > 512) IntegerProperties.Clear();
                IntegerProperties[key] = isInt;
            }
            return isInt;
        }

        private static float ReadFloat(Material m, int id) =>
            IsInteger(m, id) ? m.GetInteger(id) : m.GetFloat(id);

        private static void WriteFloat(Material m, int id, float value)
        {
            if (IsInteger(m, id)) m.SetInteger(id, Mathf.RoundToInt(value));
            else m.SetFloat(id, value);
        }

        internal float StockFloat(Material m, string property) => StockFloat(m, PropId(property));

        internal float StockFloat(Material m, int id)
        {
            Stock s = For(m);
            if (s.Floats == null) s.Floats = new Dictionary<int, float>();
            if (!s.Floats.TryGetValue(id, out float v)) s.Floats[id] = v = ReadFloat(m, id);
            return v;
        }

        internal Color StockColor(Material m, string property) => StockColor(m, PropId(property));

        internal Color StockColor(Material m, int id)
        {
            Stock s = For(m);
            if (s.Colors == null) s.Colors = new Dictionary<int, Color>();
            if (!s.Colors.TryGetValue(id, out Color v)) s.Colors[id] = v = m.GetColor(id);
            return v;
        }

        internal Vector4 StockVector(Material m, string property) => StockVector(m, PropId(property));

        internal Vector4 StockVector(Material m, int id)
        {
            Stock s = For(m);
            if (s.Vectors == null) s.Vectors = new Dictionary<int, Vector4>();
            if (!s.Vectors.TryGetValue(id, out Vector4 v)) s.Vectors[id] = v = m.GetVector(id);
            return v;
        }

        internal void SetKeyword(Material m, string keyword, bool on)
        {
            StockKeyword(m, keyword);
            if (m.IsKeywordEnabled(keyword) == on) return;
            if (on) m.EnableKeyword(keyword);
            else m.DisableKeyword(keyword);
        }

        internal void SetFloat(Material m, string property, float value, bool trackOrigin = true) =>
            SetFloat(m, PropId(property), value, trackOrigin);

        internal void SetFloat(Material m, int id, float value, bool trackOrigin = true)
        {
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (s.Floats == null) s.Floats = new Dictionary<int, float>();
            if (!s.Floats.TryGetValue(id, out float stock)) s.Floats[id] = stock = ReadFloat(m, id);
            if (trackOrigin) UpdateOrigin(_floatOrigins, ref s.LastFloats, id, value, stock);
            WriteFloat(m, id, value);
        }

        internal void SetColor(Material m, string property, Color value, bool trackOrigin = true) =>
            SetColor(m, PropId(property), value, trackOrigin);

        internal void SetColor(Material m, int id, Color value, bool trackOrigin = true)
        {
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (s.Colors == null) s.Colors = new Dictionary<int, Color>();
            if (!s.Colors.TryGetValue(id, out Color stock)) s.Colors[id] = stock = m.GetColor(id);
            if (trackOrigin) UpdateOrigin(_colorOrigins, ref s.LastColors, id, value, stock);
            m.SetColor(id, value);
        }

        internal void SetVector(Material m, string property, Vector4 value) => SetVector(m, PropId(property), value);

        internal void SetVector(Material m, int id, Vector4 value)
        {
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (s.Vectors == null) s.Vectors = new Dictionary<int, Vector4>();
            if (!s.Vectors.ContainsKey(id)) s.Vectors[id] = m.GetVector(id);
            m.SetVector(id, value);
        }

        private static void UpdateOrigin<T>(Dictionary<int, Origins<T>> origins, ref Dictionary<int, T> lastWritten, int id, T value, T stock)
        {
            bool equalStock = EqualityComparer<T>.Default.Equals(value, stock);
            if (equalStock)
            {
                if (lastWritten != null && lastWritten.TryGetValue(id, out T prev))
                {
                    if (origins.TryGetValue(id, out Origins<T> byValue)) byValue.Forget(prev, stock);
                    lastWritten.Remove(id);
                }
                return;
            }
            if (!origins.TryGetValue(id, out Origins<T> table)) origins[id] = table = new Origins<T>();
            if (lastWritten == null) lastWritten = new Dictionary<int, T>();
            if (lastWritten.TryGetValue(id, out T prevVal))
            {
                table.Replace(prevVal, value, stock);
            }
            else
            {
                table.Remember(value, stock);
            }
            lastWritten[id] = value;
        }

        /// <summary>
        /// The stock value of a copy's property: the original's (found by name) when the copy holds what LightGreen
        /// set on it, else the one LightGreen's value replaced, if only one did.
        /// </summary>
        private static bool Origin<T>(Dictionary<int, Origins<T>> origins, Dictionary<int, T> originalStock,
            int id, T value, T originalValue, out T stock)
        {
            if (originalStock != null && originalStock.TryGetValue(id, out stock) &&
                EqualityComparer<T>.Default.Equals(value, originalValue))
                return true;
            stock = default;
            return origins.TryGetValue(id, out Origins<T> byValue) && byValue.TryGet(value, out stock);
        }

        internal bool IsTracked(Material m) => _stock.ContainsKey(m);

        private static bool IsInstanceCopy(Material m) => m.name.EndsWith(InstanceSuffix, StringComparison.Ordinal);

        /// <summary>
        /// For a runtime-copied material seen for the first time: if this property holds a value LightGreen wrote to
        /// another material, record the value it replaced as stock. Only runs on "(Instance)" copies so fresh,
        /// untouched map materials can never be falsely adopted.
        /// </summary>
        internal bool AdoptColor(Material m, string property) => AdoptColor(m, PropId(property));

        internal bool AdoptColor(Material m, int id)
        {
            if (!IsInstanceCopy(m)) return false;
            if (!m.HasProperty(id)) return false;
            if (_stock.TryGetValue(m, out Stock existing) && existing.Colors != null && existing.Colors.ContainsKey(id)) return false;
            Material original = OriginalMaterialOf(m);
            Color originalValue = original != null && original.HasProperty(id) ? original.GetColor(id) : default;
            Dictionary<int, Color> origColors = original != null ? _stock[original].Colors : null;
            if (!Origin(_colorOrigins, origColors, id, m.GetColor(id), originalValue, out Color stock)) return false;
            Stock target = For(m);
            if (target.Colors == null) target.Colors = new Dictionary<int, Color>();
            target.Colors[id] = stock;
            return true;
        }

        internal bool AdoptFloat(Material m, string property) => AdoptFloat(m, PropId(property));

        internal bool AdoptFloat(Material m, int id)
        {
            if (!IsInstanceCopy(m)) return false;
            if (!m.HasProperty(id)) return false;
            if (_stock.TryGetValue(m, out Stock existing) && existing.Floats != null && existing.Floats.ContainsKey(id)) return false;
            Material original = OriginalMaterialOf(m);
            float originalValue = original != null && original.HasProperty(id) ? ReadFloat(original, id) : 0f;
            Dictionary<int, float> origFloats = original != null ? _stock[original].Floats : null;
            if (!Origin(_floatOrigins, origFloats, id, ReadFloat(m, id), originalValue, out float stock)) return false;
            Stock target = For(m);
            if (target.Floats == null) target.Floats = new Dictionary<int, float>();
            target.Floats[id] = stock;
            return true;
        }

        /// <summary>Records a keyword's stock state when it's known to differ from the current one.</summary>
        internal void AdoptKeyword(Material m, string keyword, bool stock)
        {
            Stock s = For(m);
            if (s.Keywords == null) s.Keywords = new Dictionary<string, bool>();
            if (!s.Keywords.ContainsKey(keyword)) s.Keywords[keyword] = stock;
        }

        /// <summary>Records a float property's stock value when known directly from its shared source material.</summary>
        internal void AdoptFloat(Material m, string property, float stock) => AdoptFloat(m, PropId(property), stock);

        internal void AdoptFloat(Material m, int id, float stock)
        {
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (s.Floats == null) s.Floats = new Dictionary<int, float>();
            if (!s.Floats.ContainsKey(id)) s.Floats[id] = stock;
        }

        /// <summary>Records a colour property's stock value when known directly from its shared source material.</summary>
        internal void AdoptColor(Material m, string property, Color stock) => AdoptColor(m, PropId(property), stock);

        internal void AdoptColor(Material m, int id, Color stock)
        {
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (s.Colors == null) s.Colors = new Dictionary<int, Color>();
            if (!s.Colors.ContainsKey(id)) s.Colors[id] = stock;
        }

        /// <summary>Forgets materials that were destroyed with their scene (zero LINQ allocations).</summary>
        internal void ForgetDestroyed()
        {
            _deadMaterials.Clear();
            foreach (KeyValuePair<Material, Stock> pair in _stock)
                if (pair.Key == null) _deadMaterials.Add(pair.Key);
            for (int i = 0; i < _deadMaterials.Count; i++)
            {
                Material dead = _deadMaterials[i];
                Stock s = _stock[dead];
                ReleaseOrigins(s);
                _stock.Remove(dead);
            }
            _deadMaterials.Clear();

            _deadNames.Clear();
            foreach (KeyValuePair<string, Material> pair in _byName)
                if (pair.Value == null) _deadNames.Add(pair.Key);
            for (int i = 0; i < _deadNames.Count; i++)
                _byName.Remove(_deadNames[i]);
            _deadNames.Clear();
        }

        private void ReleaseOrigins(Stock s)
        {
            if (s.LastColors != null && s.Colors != null)
            {
                foreach (KeyValuePair<int, Color> pair in s.LastColors)
                    if (s.Colors.TryGetValue(pair.Key, out Color stock) && _colorOrigins.TryGetValue(pair.Key, out Origins<Color> table))
                        table.Forget(pair.Value, stock);
            }
            if (s.LastFloats != null && s.Floats != null)
            {
                foreach (KeyValuePair<int, float> pair in s.LastFloats)
                    if (s.Floats.TryGetValue(pair.Key, out float stock) && _floatOrigins.TryGetValue(pair.Key, out Origins<float> table))
                        table.Forget(pair.Value, stock);
            }
        }

        internal void Restore()
        {
            foreach (KeyValuePair<Material, Stock> pair in _stock)
            {
                Material m = pair.Key;
                if (m == null) continue;
                Stock s = pair.Value;
                if (s.Floats != null)
                    foreach (KeyValuePair<int, float> f in s.Floats) WriteFloat(m, f.Key, f.Value);
                if (s.Colors != null)
                    foreach (KeyValuePair<int, Color> c in s.Colors) m.SetColor(c.Key, c.Value);
                if (s.Vectors != null)
                    foreach (KeyValuePair<int, Vector4> v in s.Vectors) m.SetVector(v.Key, v.Value);
                if (s.Keywords != null)
                {
                    foreach (KeyValuePair<string, bool> k in s.Keywords)
                    {
                        if (m.IsKeywordEnabled(k.Key) == k.Value) continue;
                        if (k.Value) m.EnableKeyword(k.Key);
                        else m.DisableKeyword(k.Key);
                    }
                }
            }
            _stock.Clear();
            _byName.Clear();
            _colorOrigins.Clear();
            _floatOrigins.Clear();
        }
    }
}
