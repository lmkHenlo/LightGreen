using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Logging;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Presets
{
    /// <summary>A custom 2D equirectangular skyline image found in <c>BepInEx/config/LightGreen.skies/</c>.</summary>
    internal sealed class SkyEntry
    {
        internal string Name;
        internal string FilePath;
    }

    /// <summary>
    /// Catalog of custom 2D equirectangular <c>.jpg</c>/<c>.jpeg</c>/<c>.png</c> skylines (2:1 full-sphere or 4:1
    /// upper-hemisphere) dropped into <c>BepInEx/config/LightGreen.skies/</c>. The folder is polled every 2 seconds on
    /// a worker thread so adding or removing skylines never hitches the game.
    /// </summary>
    internal static class SkyStore
    {
        internal const string OffMode = SkyDomeMesh.OffMode;
        internal const long MaxCustomBytes = 32L * 1024 * 1024;

        internal static string FolderPath => Path.Combine(Paths.ConfigPath, "LightGreen.skies");

        /// <summary>Increments whenever the available custom skyline list changes.</summary>
        internal static int Revision { get; private set; }

        /// <summary>All installed custom skyline names in <c>SkyKey</c> order (A-Z, excluding <c>Off</c>).</summary>
        internal static IReadOnlyList<string> Names => _names;

        private static readonly List<string> _names = new List<string>();
        private static readonly Dictionary<string, SkyEntry> _byName = new Dictionary<string, SkyEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _badFilesLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private struct FolderScan
        {
            internal string Fingerprint;
            internal string[] Files;
            internal Exception Error;
        }

        private static string _folderFingerprint = "";
        private static string[] _lastCustomFiles = Array.Empty<string>();
        private static Task<FolderScan> _folderCheck;
        private static int _folderCheckRevision;
        private static float _nextFolderCheck;
        private static ManualLogSource _log;

        internal static void Load(ManualLogSource log)
        {
            _log = log;
            try
            {
                if (!Directory.Exists(FolderPath)) Directory.CreateDirectory(FolderPath);
            }
            catch (Exception e)
            {
                _log?.LogWarning($"Couldn't create the custom skylines folder ({FolderPath}): {e.Message}");
            }

            FolderScan initial = ScanFolder(FolderPath);
            if (initial.Error != null)
                _log?.LogWarning($"Couldn't list custom skylines in {FolderPath}: {initial.Error.Message}");
            _folderFingerprint = initial.Fingerprint ?? "";
            _lastCustomFiles = initial.Files ?? Array.Empty<string>();
            RebuildIndex();
            _log?.LogInfo($"Skylines: {_names.Count} custom file(s) in LightGreen.skies.");
        }

        internal static void Poll()
        {
            if (_folderCheck != null)
            {
                if (!_folderCheck.IsCompleted) return;
                FolderScan scan = _folderCheck.Result;
                int checkRev = _folderCheckRevision;
                _folderCheck = null;
                if (checkRev != Revision) return;
                if (scan.Error == null && !string.Equals(scan.Fingerprint, _folderFingerprint, StringComparison.Ordinal))
                {
                    _folderFingerprint = scan.Fingerprint ?? "";
                    _lastCustomFiles = scan.Files ?? Array.Empty<string>();
                    _badFilesLogged.Clear();
                    RebuildIndex();
                    _log?.LogInfo($"Custom skylines reloaded: {_names.Count} file(s) in LightGreen.skies.");
                }
                return;
            }

            if (Time.unscaledTime < _nextFolderCheck) return;
            _nextFolderCheck = Time.unscaledTime + 2f;
            string folder = FolderPath;
            _folderCheckRevision = Revision;
            _folderCheck = Task.Run(() => ScanFolder(folder));
        }

        /// <summary>Finds a custom skyline dropped into <c>LightGreen.skies/</c> by filename stem.</summary>
        internal static SkyEntry Find(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            return _byName.TryGetValue(name.Trim(), out SkyEntry entry) ? entry : null;
        }

        /// <summary>Reads the raw JPG/PNG bytes for a custom skyline file, enforcing the 32 MB safety cap.</summary>
        internal static bool TryReadBytes(SkyEntry entry, out byte[] bytes)
        {
            bytes = null;
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                var info = new FileInfo(entry.FilePath);
                if (!info.Exists) return false;
                if (info.Length <= 0 || info.Length > MaxCustomBytes)
                {
                    if (_badFilesLogged.Add(entry.FilePath))
                        _log?.LogWarning($"Skipping custom skyline \"{entry.Name}\": size {info.Length / (1024f * 1024f):0.0} MB exceeds the 32 MB limit.");
                    return false;
                }
                bytes = File.ReadAllBytes(entry.FilePath);
                return bytes.Length > 0;
            }
            catch (Exception e)
            {
                if (_badFilesLogged.Add(entry.FilePath))
                    _log?.LogWarning($"Couldn't read custom skyline \"{entry.Name}\": {e.Message}");
                return false;
            }
        }

        /// <summary>Steps to the next (+1) or previous (-1) skyline choice across <c>Off</c> and installed custom skies.</summary>
        internal static string Step(string current, int dir) => SkyDomeMesh.StepName(current, _names, dir);

        internal static string SanitizeName(string name) => FilterStore.SanitizeName(name);

        internal static void Shutdown()
        {
            _folderCheck = null;
            _names.Clear();
            _byName.Clear();
            _badFilesLogged.Clear();
            _folderFingerprint = "";
            _lastCustomFiles = Array.Empty<string>();
            _nextFolderCheck = 0f;
            Revision = 0;
            _log = null;
        }

        private static void RebuildIndex()
        {
            _names.Clear();
            _byName.Clear();

            foreach (string path in _lastCustomFiles)
            {
                string stem = SanitizeName(Path.GetFileNameWithoutExtension(path)).Trim();
                if (stem.Length == 0) continue;
                if (string.Equals(stem, OffMode, StringComparison.OrdinalIgnoreCase)) continue;
                if (_byName.ContainsKey(stem)) continue;

                var entry = new SkyEntry { Name = stem, FilePath = path };
                _names.Add(entry.Name);
                _byName[entry.Name] = entry;
            }

            Revision++;
        }

        private static FolderScan ScanFolder(string folder)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return new FolderScan { Fingerprint = "", Files = Array.Empty<string>() };

                var files = Directory.EnumerateFiles(folder)
                    .Where(IsImageFile)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var fp = new StringBuilder(files.Length * 48);
                foreach (string f in files)
                {
                    try
                    {
                        var info = new FileInfo(f);
                        fp.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                    }
                    catch
                    {
                        // File disappeared mid-scan; next poll picks up cleanly.
                    }
                }
                return new FolderScan { Fingerprint = fp.ToString(), Files = files };
            }
            catch (Exception e)
            {
                return new FolderScan { Error = e };
            }
        }

        private static bool IsImageFile(string path)
        {
            string ext = Path.GetExtension(path);
            return string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase);
        }
    }
}
