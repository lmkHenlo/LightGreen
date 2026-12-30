using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    /// upper-hemisphere) dropped into <c>BepInEx/config/LightGreen.skies/</c>. The folder is polled on a worker thread
    /// (every 2 s in-hole, 5 s in menus) so adding or removing skylines never hitches the game.
    /// </summary>
    internal static class SkyStore
    {
        internal const string OffMode = SkyDomeMesh.OffMode;
        internal const long MaxCustomBytes = 128L * 1024 * 1024;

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
        private static float _nextFolderCheck = -1f;
        private static ManualLogSource _log;

        internal static void Load(ManualLogSource log)
        {
            _log = log;
            try
            {
                if (!Directory.Exists(FolderPath)) Directory.CreateDirectory(FolderPath);
                SafeFile.EnsureGuide(FolderPath, SafeFile.GuideFileName, SkyDomeMesh.SkylineGuideText);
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

        internal struct ReadResult
        {
            internal byte[] Bytes;
            internal byte[] RawRgb24;
            internal int Width;
            internal int Height;
            internal string Error;
            internal string FallbackReason;
        }

        internal static void Poll(bool active = true)
        {
            if (_folderCheck != null)
            {
                if (!_folderCheck.IsCompleted) return;
                Task<FolderScan> done = _folderCheck;
                int checkRev = _folderCheckRevision;
                _folderCheck = null;
                if (done.Status != TaskStatus.RanToCompletion)
                {
                    CoreLog.FailedOnce("skies:poll", "Couldn't poll custom skylines folder", done.Exception?.GetBaseException());
                    return;
                }
                FolderScan scan = done.Result;
                if (checkRev != Revision) return;
                if (scan.Error != null)
                {
                    CoreLog.FailedOnce("skies:folder", $"Couldn't list custom skylines in {FolderPath}", scan.Error);
                    return;
                }
                if (!string.Equals(scan.Fingerprint, _folderFingerprint, StringComparison.Ordinal))
                {
                    _folderFingerprint = scan.Fingerprint ?? "";
                    _lastCustomFiles = scan.Files ?? Array.Empty<string>();
                    _badFilesLogged.Clear();
                    RebuildIndex();
                    _log?.LogInfo($"Custom skylines reloaded: {_names.Count} file(s) in LightGreen.skies.");
                }
                return;
            }

            float now = Time.unscaledTime;
            if (_nextFolderCheck < 0f)
            {
                _nextFolderCheck = now + 3f;
                return;
            }
            if (now < _nextFolderCheck) return;
            _nextFolderCheck = now + (active ? 2f : 5f);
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

        /// <summary>
        /// Reads and validates a custom skyline file off the main thread (bounded 128 MB stream + PNG/JPEG header
        /// dimension cap against decompression bombs). Touches no Unity APIs.
        /// </summary>
        internal static Task<ReadResult> StartRead(SkyEntry entry, int gpuMaxTextureSize, int systemMemoryMb = 0)
        {
            string name = entry?.Name ?? "";
            string path = entry?.FilePath ?? "";
            return Task.Run(() => ReadAndValidate(name, path, gpuMaxTextureSize, systemMemoryMb));
        }

        internal static void LogBadFileOnce(string path, string message)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(message)) return;
            if (_badFilesLogged.Add(path)) _log?.LogWarning(message);
        }

        private static ReadResult ReadAndValidate(string name, string path, int gpuMaxTextureSize, int systemMemoryMb)
        {
            if (string.IsNullOrEmpty(path)) return new ReadResult { Error = $"Custom skyline \"{name}\" has no file path." };
            try
            {
                if (!File.Exists(path)) return new ReadResult { Error = $"Custom skyline \"{name}\" no longer exists." };
                byte[] bytes = SafeFile.ReadBytes(path, MaxCustomBytes);
                if (bytes.Length == 0)
                    return new ReadResult { Error = $"Skipping custom skyline \"{name}\": the file is empty (0 B)." };
                if (!SkyDomeMesh.TryReadImageSize(bytes, out int w, out int h))
                    return new ReadResult { Error = $"Skipping custom skyline \"{name}\": couldn't read PNG or JPEG image dimensions." };
                if (!SkyDomeMesh.IsSafeImageSize(w, h, gpuMaxTextureSize))
                {
                    int limit = gpuMaxTextureSize > 0 ? Math.Min(SkyDomeMesh.MaxImageDimension, gpuMaxTextureSize) : SkyDomeMesh.MaxImageDimension;
                    string reason = (w > limit || h > limit)
                        ? $"exceeds the {limit} px axis limit"
                        : "exceeds the 16384x8192 pixel budget";
                    return new ReadResult { Error = $"Skipping custom skyline \"{name}\": {w}x{h} px {reason}." };
                }
                string fallbackReason;
                if (!SkyDomeMesh.CanUseOffThreadDecode(w, h, systemMemoryMb))
                {
                    fallbackReason = $"skipped off-thread decode for {w}x{h} px on {systemMemoryMb} MB RAM";
                }
                else if (TryDecodeRgb24OffThread(bytes, w, h, out byte[] rawRgb24, out fallbackReason))
                {
                    return new ReadResult { RawRgb24 = rawRgb24, Width = w, Height = h };
                }
                return new ReadResult { Bytes = bytes, Width = w, Height = h, FallbackReason = fallbackReason };
            }
            catch (Exception e)
            {
                return new ReadResult { Error = $"Couldn't read custom skyline \"{name}\": {e.Message}" };
            }
        }

        /// <summary>
        /// Decodes a validated JPG/PNG off Unity's main thread into a bottom-up <c>RGB24</c> buffer using
        /// <see cref="System.Drawing.Bitmap"/> so Unity only uploads raw pixels instead of stalling the main thread
        /// inside <c>ImageConversion.LoadImage</c>. Returns <c>false</c> on any failure (e.g. Proton without GDI+,
        /// exotic pixel format, or OOM) so the caller falls back cleanly to <c>ImageConversion.LoadImage</c>.
        /// </summary>
        private static bool TryDecodeRgb24OffThread(byte[] encodedBytes, int expectedWidth, int expectedHeight,
            out byte[] rawRgb24, out string fallbackReason)
        {
            rawRgb24 = null;
            fallbackReason = null;
            try
            {
                using (var ms = new MemoryStream(encodedBytes, writable: false))
                using (var bmp = new System.Drawing.Bitmap(ms))
                {
                    if (bmp.Width != expectedWidth || bmp.Height != expectedHeight)
                    {
                        fallbackReason = $"decoded size {bmp.Width}x{bmp.Height} didn't match header {expectedWidth}x{expectedHeight}";
                        return false;
                    }
                    int rowBytes = checked(expectedWidth * 3);
                    int totalBytes = checked(rowBytes * expectedHeight);
                    var raw = new byte[totalBytes];
                    var rowBuf = new byte[rowBytes];

                    var rect = new System.Drawing.Rectangle(0, 0, expectedWidth, expectedHeight);
                    System.Drawing.Imaging.BitmapData data = bmp.LockBits(
                        rect,
                        System.Drawing.Imaging.ImageLockMode.ReadOnly,
                        System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    try
                    {
                        long scan0 = data.Scan0.ToInt64();
                        long stride = data.Stride;
                        if (stride == long.MinValue || Math.Abs(stride) < rowBytes)
                        {
                            fallbackReason = $"unexpected bitmap stride {stride} for row width {rowBytes}";
                            return false;
                        }
                        for (int y = 0; y < expectedHeight; y++)
                        {
                            if (!TextureArt.TryMapBgr24SourceRow(y, expectedHeight, stride, rowBytes, out int srcRow))
                            {
                                fallbackReason = $"invalid bitmap row mapping at y={y} (stride {stride})";
                                return false;
                            }
                            var rowPtr = new IntPtr(scan0 + y * stride);
                            Marshal.Copy(rowPtr, rowBuf, 0, rowBytes);
                            TextureArt.CopyBgr24RowToRgb24Flipped(rowBuf, expectedWidth, srcRow, expectedHeight, raw);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                    rawRgb24 = raw;
                    return true;
                }
            }
            catch (Exception e)
            {
                rawRgb24 = null;
                fallbackReason = $"{e.GetType().Name}: {e.Message}";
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
                if (string.Equals(stem, OffMode, StringComparison.OrdinalIgnoreCase))
                {
                    LogBadFileOnce(path, $"Skipping \"{Path.GetFileName(path)}\" in LightGreen.skies: \"Off\" is reserved.");
                    continue;
                }
                if (_byName.ContainsKey(stem))
                {
                    LogBadFileOnce(path, $"Skipping \"{Path.GetFileName(path)}\" in LightGreen.skies: another skyline already uses the name \"{stem}\".");
                    continue;
                }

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
                var dirInfo = new DirectoryInfo(folder);
                if (!dirInfo.Exists)
                    return new FolderScan { Fingerprint = "", Files = Array.Empty<string>() };

                var matched = new List<FileInfo>();
                foreach (FileInfo info in dirInfo.EnumerateFiles())
                    if (IsImageFile(info.Name)) matched.Add(info);
                matched.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullName, b.FullName));

                var validFiles = new List<string>(matched.Count);
                var fp = new StringBuilder(matched.Count * 48);
                for (int i = 0; i < matched.Count; i++)
                {
                    try
                    {
                        FileInfo info = matched[i];
                        fp.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                        validFiles.Add(info.FullName);
                    }
                    catch
                    {
                        // File disappeared mid-scan; omit from both fingerprint and file list so next poll picks up cleanly.
                    }
                }
                return new FolderScan { Fingerprint = fp.ToString(), Files = validFiles.ToArray() };
            }
            catch (Exception e)
            {
                return new FolderScan { Error = e };
            }
        }

        private static bool IsImageFile(string name) =>
            !SafeFile.IsHiddenOrMetadataFile(name) &&
            (name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }
}
