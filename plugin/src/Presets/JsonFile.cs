using System;
using System.IO;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Presets
{
    /// <summary>
    /// One of LightGreen's JSON settings files in BepInEx/config (the presets, the photo filters): read with a size
    /// limit, written whole or not at all (<see cref="SafeFile"/>), backed up before LightGreen replaces it with newer
    /// defaults, and checked at most once a second for edits saved while the game runs.
    /// </summary>
    internal sealed class JsonFile
    {
        private static readonly DateTime MissingWriteTime = DateTime.FromFileTimeUtc(0);

        internal readonly string Path;
        private readonly float _initialOffset;
        private DateTime _readWriteTime;
        private float _nextCheck = -1f;

        internal JsonFile(string path, float initialCheckOffset = 0f)
        {
            Path = path;
            _initialOffset = Math.Max(0f, initialCheckOffset);
        }

        internal bool Exists => File.Exists(Path);

        /// <summary>The file parsed into a tree (see <see cref="Json.Parse"/>); remembers its time only once read succeeds.</summary>
        internal object Read()
        {
            DateTime writeTime = File.GetLastWriteTimeUtc(Path);
            object tree = Json.Parse(SafeFile.ReadText(Path, SafeFile.MaxSettingsBytes));
            _readWriteTime = writeTime;
            return tree;
        }

        internal void Write(object value) => SafeFile.WriteText(Path, Json.Serialize(value));

        /// <summary>A copy of the file as it is, named after its version (".v3.bak"); returns its path.</summary>
        internal string Backup(int version)
        {
            string backup = Path + $".v{version}.bak";
            File.Copy(Path, backup, true);
            return backup;
        }

        /// <summary>True, at most once a second, when the file was saved since it was last read.</summary>
        internal bool Edited()
        {
            float now = Time.unscaledTime;
            if (_nextCheck < 0f)
            {
                _nextCheck = now + _initialOffset;
                if (_initialOffset > 0f) return false;
            }
            if (now < _nextCheck) return false;
            _nextCheck = now + 1f;
            return IsDirtyOnDisk();
        }

        /// <summary>True when the file on disk has a different write time than the last successful <see cref="Read"/>.</summary>
        internal bool IsDirtyOnDisk()
        {
            DateTime written = File.GetLastWriteTimeUtc(Path);
            return written != MissingWriteTime && written != _readWriteTime;
        }

        /// <summary>Takes the file as it is now as seen, after a reload that failed, so the same error isn't logged each second.</summary>
        internal void Seen()
        {
            DateTime written = File.GetLastWriteTimeUtc(Path);
            _readWriteTime = written != MissingWriteTime ? written : default;
        }
    }
}
