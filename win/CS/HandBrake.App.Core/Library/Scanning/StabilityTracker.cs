namespace HandBrake.App.Core.Library.Scanning
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    public sealed class FileSnapshot
    {
        public FileSnapshot()
        {
        }

        public FileSnapshot(long size, DateTime lastWriteUtc)
        {
            this.Size = size;
            this.LastWriteUtc = lastWriteUtc;
        }

        public long Size { get; set; }

        public DateTime LastWriteUtc { get; set; }
    }

    public sealed class StabilityResult
    {
        public List<ScannedFile> Stable { get; } = new List<ScannedFile>();

        public List<ScannedFile> Deferred { get; } = new List<ScannedFile>();

        public Dictionary<string, FileSnapshot> NextSnapshot { get; } = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A file is stable when the previous scan recorded the same size and last-write time, and the file is at
    /// least stabilityMinutes old. Everything else is deferred (and remembered for the next scan).
    /// </summary>
    public sealed class StabilityTracker
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = false };

        private readonly Dictionary<string, FileSnapshot> previous;

        public StabilityTracker(IDictionary<string, FileSnapshot> previousSnapshot)
        {
            this.previous = new Dictionary<string, FileSnapshot>(previousSnapshot ?? new Dictionary<string, FileSnapshot>(), StringComparer.OrdinalIgnoreCase);
        }

        public StabilityResult Evaluate(IEnumerable<ScannedFile> candidates, int stabilityMinutes, DateTime nowUtc)
        {
            StabilityResult result = new StabilityResult();
            foreach (ScannedFile file in candidates)
            {
                result.NextSnapshot[file.RelativePath] = new FileSnapshot(file.Size, file.LastWriteUtc);

                if (this.previous.TryGetValue(file.RelativePath, out FileSnapshot seen)
                    && seen.Size == file.Size
                    && seen.LastWriteUtc == file.LastWriteUtc
                    && nowUtc - file.LastWriteUtc >= TimeSpan.FromMinutes(stabilityMinutes))
                {
                    result.Stable.Add(file);
                }
                else
                {
                    result.Deferred.Add(file);
                }
            }

            // Remember what this scan saw so a second evaluation on the same tracker (or the next scan
            // after the caller persists NextSnapshot) can recognise an unchanged file.
            this.previous.Clear();
            foreach (KeyValuePair<string, FileSnapshot> entry in result.NextSnapshot)
            {
                this.previous[entry.Key] = entry.Value;
            }

            return result;
        }

        public static Dictionary<string, FileSnapshot> Load(string path)
        {
            if (!File.Exists(path))
            {
                return new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
            }

            Dictionary<string, FileSnapshot> loaded = JsonSerializer.Deserialize<Dictionary<string, FileSnapshot>>(File.ReadAllText(path), JsonOptions)
                                                       ?? new Dictionary<string, FileSnapshot>();
            return new Dictionary<string, FileSnapshot>(loaded, StringComparer.OrdinalIgnoreCase);
        }

        public static void Save(string path, IDictionary<string, FileSnapshot> snapshot)
        {
            // A bare file name has no parent directory and CreateDirectory("") would throw ArgumentException.
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
    }
}
