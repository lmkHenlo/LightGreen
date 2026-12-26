using System;
using System.IO;
using System.Text;

namespace LightGreen.Core
{
    /// <summary>
    /// Reading and writing LightGreen's own files. Reads are capped in size, so a wrong or huge file is refused instead
    /// of freezing the game while it's read. Writes go to a file beside the real one first and then take its place, so
    /// a crash or power cut mid-write leaves the old file whole rather than a cut-off one.
    /// </summary>
    internal static class SafeFile
    {
        /// <summary>The most a settings file (presets, filters) may be.</summary>
        internal const long MaxSettingsBytes = 4L * 1024 * 1024;

        /// <summary>The most a .cube file may be: a 129-point cube, the largest LightGreen reads, is about 60 MB.</summary>
        internal const long MaxCubeBytes = 96L * 1024 * 1024;

        /// <summary>Filename for the plain-text instructions written into LightGreen's custom folders.</summary>
        internal const string GuideFileName = "HOW_TO_USE.txt";

        /// <summary>
        /// Writes a plain-text guide file into <paramref name="folder"/> if it does not already exist. Returns true
        /// when the file was created; existing files are left untouched so user notes are preserved.
        /// </summary>
        internal static bool EnsureGuide(string folder, string fileName, string content)
        {
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(fileName)) return false;
            string path = Path.Combine(folder, fileName);
            if (File.Exists(path)) return false;
            WriteText(path, content ?? "");
            return true;
        }

        /// <summary>
        /// True for hidden dotfiles and macOS AppleDouble resource-fork files (such as <c>._foo.cube</c> or
        /// <c>._sky.png</c> unpacked from macOS ZIP archives on Windows) that custom folder scans should skip.
        /// </summary>
        internal static bool IsHiddenOrMetadataFile(string fileName) =>
            string.IsNullOrWhiteSpace(fileName) || fileName[0] == '.';

        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        /// <summary>The whole file as text. Throws <see cref="InvalidDataException"/> when it's over <paramref name="maxBytes"/>.</summary>
        internal static string ReadText(string path, long maxBytes)
        {
            using (StreamReader reader = OpenText(path, maxBytes)) return reader.ReadToEnd();
        }

        /// <summary>Reads a binary file up to <paramref name="maxBytes"/> using a single open and bounded stream.</summary>
        internal static byte[] ReadBytes(string path, long maxBytes)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (stream.CanSeek)
                {
                    long len = stream.Length;
                    if (len > maxBytes) throw TooBig(len, maxBytes);
                    if (len == 0) return Array.Empty<byte>();
                    var buf = new byte[(int)len];
                    int offset = 0;
                    while (offset < buf.Length)
                    {
                        int n = stream.Read(buf, offset, buf.Length - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                    if (offset < buf.Length)
                    {
                        Array.Resize(ref buf, offset);
                        return buf;
                    }
                    // Probe 1 extra byte to catch concurrent file growth past initial length or maxBytes.
                    int extra = stream.ReadByte();
                    if (extra < 0) return buf;
                    if (len + 1 > maxBytes) throw TooBig(len + 1, maxBytes);
                    using (var ms = new MemoryStream(buf.Length + 4096))
                    {
                        ms.Write(buf, 0, buf.Length);
                        ms.WriteByte((byte)extra);
                        using (var bounded = new BoundedStream(stream, maxBytes - (len + 1)))
                            bounded.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
                using (var bounded = new BoundedStream(stream, maxBytes))
                using (var ms = new MemoryStream(4096))
                {
                    bounded.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        /// <summary>Reads UTF-8 text from any stream (including non-seekable streams) up to <paramref name="maxBytes"/>.</summary>
        internal static string ReadStreamBounded(Stream stream, long maxBytes)
        {
            using (var reader = new StreamReader(new BoundedStream(stream, maxBytes), Encoding.UTF8, true, 1 << 16, leaveOpen: true))
                return reader.ReadToEnd();
        }

        /// <summary>The file for reading line by line, size-checked on the opened stream and bounded while reading.</summary>
        internal static StreamReader OpenText(string path, long maxBytes)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                if (stream.CanSeek && stream.Length > maxBytes)
                    throw TooBig(stream.Length, maxBytes);
                return new StreamReader(new BoundedStream(stream, maxBytes), Encoding.UTF8, true, 1 << 16);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:0.##} KB";
            return $"{bytes} B";
        }

        internal static string TooBigMessage(long length, long maxBytes)
        {
            string actual = FormatSize(length);
            string limit = FormatSize(maxBytes);
            if (actual == limit)
                return $"the file is over {limit} ({length} B); LightGreen reads files up to {limit}";
            return $"the file is {actual}; LightGreen reads files up to {limit}";
        }

        private static InvalidDataException TooBig(long length, long maxBytes) =>
            new InvalidDataException(TooBigMessage(length, maxBytes));

        /// <summary>Read-only stream wrapper that stops a growing file or special stream from exceeding <see cref="_max"/> bytes.</summary>
        private sealed class BoundedStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _max;
            private long _read;

            internal BoundedStream(Stream inner, long max)
            {
                _inner = inner;
                _max = max;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _inner.Read(buffer, offset, count);
                if (n > 0)
                {
                    _read += n;
                    if (_read > _max) throw TooBig(_read, _max);
                }
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Picks a non-colliding file path in <paramref name="folder"/> (<c>stem.ext</c>, then <c>stem_2.ext</c>, ...).
        /// </summary>
        internal static string UniquePath(string folder, string stem, string extension, Func<string, bool> exists = null)
        {
            Func<string, bool> check = exists ?? File.Exists;
            string candidate = Path.Combine(folder, stem + extension);
            if (!check(candidate)) return candidate;
            for (int i = 2; i < 10000; i++)
            {
                candidate = Path.Combine(folder, $"{stem}_{i}{extension}");
                if (!check(candidate)) return candidate;
            }
            return Path.Combine(folder, $"{stem}_{Guid.NewGuid():N}{extension}");
        }

        /// <summary>Writes the file whole or not at all: flushed to a unique temp file first, then atomically swapped in.</summary>
        internal static void WriteText(string path, string text)
        {
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                byte[] bytes = Utf8.GetBytes(text ?? "");
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                try
                {
                    File.Replace(temp, path, null);
                    return;
                }
                catch (FileNotFoundException)
                {
                    try
                    {
                        File.Move(temp, path);
                        return;
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Target appeared between Replace and Move; retry atomic replace once.
                        File.Replace(temp, path, null);
                        return;
                    }
                }
                catch (PlatformNotSupportedException)
                {
                    // File systems that cannot swap files in one step: copy over from the flushed temp file.
                    File.Copy(temp, path, true);
                    TryDelete(temp);
                }
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup of the temporary file.
            }
        }
    }
}
