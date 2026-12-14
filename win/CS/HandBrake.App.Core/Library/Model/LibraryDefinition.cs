namespace HandBrake.App.Core.Library.Model
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// User-facing settings for one watched library. Serialized to libraries.json.
    /// </summary>
    public sealed class LibraryDefinition
    {
        public int SchemaVersion { get; set; } = 1;

        public Guid Id { get; set; } = Guid.NewGuid();

        public string Name { get; set; } = "New Library";

        /// <summary>The folder to watch.</summary>
        public string RootPath { get; set; } = string.Empty;

        /// <summary>How many subfolder levels to descend. 0 = root folder only, N = N levels, -1 = unlimited.</summary>
        public int MaxDepth { get; set; } = -1;

        public bool Enabled { get; set; } = true;

        /// <summary>Name of the HandBrake preset used for conversion (resolved live via IPresetService).</summary>
        public string PresetName { get; set; } = string.Empty;

        /// <summary>File extensions (without dot, case-insensitive) treated as media.</summary>
        public List<string> VideoExtensions { get; set; } = new List<string>
        {
            "mkv", "mp4", "avi", "m4v", "mov", "wmv", "flv", "webm", "mpg", "mpeg", "ts", "m2ts", "vob",
        };

        /// <summary>
        /// Glob patterns (case-insensitive). A file is excluded when a pattern matches its file name, its path
        /// relative to RootPath, or the name of any parent folder up to RootPath (so "Extras" skips everything
        /// inside any folder named Extras). Folder patterns are single folder names; to match a sub-path use a glob
        /// such as */Season 01/Extras/*.
        /// </summary>
        public List<string> ExcludePatterns { get; set; } = new List<string>();

        /// <summary>Files smaller than this are ignored (samples, leftovers).</summary>
        public long MinimumFileSizeMb { get; set; } = 50;

        /// <summary>A file must be unchanged across two scans and at least this old before it is processed.</summary>
        public int StabilityMinutes { get; set; } = 10;

        /// <summary>Skip files that already match the target container/video codec (and audio codecs, if listed).</summary>
        public bool SkipIfAlreadyCompliant { get; set; } = true;

        /// <summary>
        /// Audio codec short names (aac, ac3, eac3, dts, dtshd, truehd, flac, mp3, opus, vorbis, lpcm) considered
        /// compliant when deciding to skip. Empty = audio is not considered.
        /// </summary>
        public List<string> CompliantAudioCodecs { get; set; } = new List<string>();

        /// <summary>Allowed duration difference: max(DurationToleranceSeconds, source * DurationTolerancePercent / 100).</summary>
        public double DurationTolerancePercent { get; set; } = 1.0;

        public double DurationToleranceSeconds { get; set; } = 2.0;

        /// <summary>Root folder where originals are moved after a verified replace. Must not overlap RootPath.</summary>
        public string BackupRootPath { get; set; } = string.Empty;

        public int BackupRetentionDays { get; set; } = 30;

        public bool AutoDeleteBackups { get; set; } = true;

        public int ScanIntervalMinutes { get; set; } = 15;

        public bool ScanOnStartup { get; set; } = true;

        /// <summary>How many of this library's jobs may wait in the encode queue at once (keeps the queue usable).</summary>
        public int MaxQueuedJobs { get; set; } = 1;

        /// <summary>Do not start encodes when the output drive has less free space than this (or source size * 1.2).</summary>
        public long MinimumFreeSpaceGb { get; set; } = 5;

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }
}
