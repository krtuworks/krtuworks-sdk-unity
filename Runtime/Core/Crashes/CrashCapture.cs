#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The engine's way to take a picture of the game now (Unity: the frame being shown, scaled down).</summary>
    public interface ICrashCapture
    {
        /// <summary>The screen as a PNG, JPEG or WebP picture of at most 1920 pixels on its longest side; null when it cannot be taken.</summary>
        Task<byte[]?> ScreenshotAsync();

        /// <summary>A small picture (at most 640 pixels on its longest side, at most 512 KB) for the frame sequence; null when it cannot be taken.</summary>
        Task<byte[]?> FrameAsync();
    }

    /// <summary>A crash folder the engine left behind: its name, when it was written and what its dump starts with.</summary>
    public sealed class CrashDump
    {
        public string Id = "";
        public DateTimeOffset At;
        public long Bytes;
        /// <summary>The first four bytes of the dump file (empty when there is none).</summary>
        public byte[] Head = Array.Empty<byte>();
    }

    /// <summary>Where a platform leaves native crash dumps for the next launch (Windows: the player's crash folders).</summary>
    public interface ICrashDumpSource
    {
        /// <summary>The crash folders that exist now, oldest first.</summary>
        Task<IReadOnlyList<CrashDump>> FindAsync();

        /// <summary>The whole dump of a folder; null when it is gone or too big.</summary>
        Task<byte[]?> ReadAsync(string id);

        /// <summary>Removes the folder.</summary>
        Task DiscardAsync(string id);
    }

    /// <summary>
    /// The crash folders of Unity's Windows player: one folder per crash, each with a <c>crash.dmp</c>, in
    /// <c>%TEMP%\Company\Product\Crashes</c>.
    /// </summary>
    public sealed class CrashFolderSource : ICrashDumpSource
    {
        internal const long MaxDumpBytes = 50L * 1024 * 1024;
        const string DumpFile = "crash.dmp";
        readonly string root;

        public CrashFolderSource(string root)
        {
            this.root = root;
        }

        /// <summary>A crash folder is named like the engine names it and lies directly under the root: nothing else is ever read or removed.</summary>
        string? FolderOf(string id) => id.StartsWith("Crash_", StringComparison.Ordinal) && Path.GetFileName(id) == id ? Path.Combine(root, id) : null;

        public Task<IReadOnlyList<CrashDump>> FindAsync() => Task.Run<IReadOnlyList<CrashDump>>(() =>
        {
            var found = new List<CrashDump>();
            if (!Directory.Exists(root)) return found;
            foreach (var folder in new DirectoryInfo(root).GetDirectories("Crash_*"))
            {
                var dump = new FileInfo(Path.Combine(folder.FullName, DumpFile));
                var head = Array.Empty<byte>();
                if (dump.Exists)
                {
                    try
                    {
                        using var stream = dump.OpenRead();
                        var read = new byte[4];
                        var n = stream.Read(read, 0, 4);
                        head = read.Take(n).ToArray();
                    }
                    catch (IOException) { /* an unreadable dump is judged by its empty head */ }
                }
                found.Add(new CrashDump
                {
                    Id = folder.Name,
                    At = new DateTimeOffset(dump.Exists ? dump.LastWriteTimeUtc : folder.CreationTimeUtc, TimeSpan.Zero),
                    Bytes = dump.Exists ? dump.Length : 0,
                    Head = head,
                });
            }
            return found.OrderBy(d => d.At).ToList();
        });

        public Task<byte[]?> ReadAsync(string id) => Task.Run<byte[]?>(() =>
        {
            var folder = FolderOf(id);
            if (folder == null) return null;
            var dump = new FileInfo(Path.Combine(folder, DumpFile));
            if (!dump.Exists || dump.Length > MaxDumpBytes) return null;
            try { return File.ReadAllBytes(dump.FullName); }
            catch (IOException) { return null; }
        });

        public Task DiscardAsync(string id) => Task.Run(() =>
        {
            var folder = FolderOf(id);
            if (folder == null || !Directory.Exists(folder)) return;
            try { Directory.Delete(folder, true); }
            catch (IOException) { /* the player's own folder may be busy; the SDK has it marked handled */ }
            catch (UnauthorizedAccessException) { /* same */ }
        });
    }
}
