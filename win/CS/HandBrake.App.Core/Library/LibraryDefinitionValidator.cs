namespace HandBrake.App.Core.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    public sealed class ValidationResult
    {
        public List<string> Errors { get; } = new List<string>();

        public List<string> Warnings { get; } = new List<string>();
    }

    public static class LibraryDefinitionValidator
    {
        public static IReadOnlyList<string> Validate(LibraryDefinition definition)
        {
            return ValidateDetailed(definition).Errors;
        }

        public static ValidationResult ValidateDetailed(LibraryDefinition definition)
        {
            ValidationResult result = new ValidationResult();
            if (definition == null)
            {
                result.Errors.Add("Definition is null.");
                return result;
            }

            if (string.IsNullOrWhiteSpace(definition.Name))
            {
                result.Errors.Add("Name must not be empty.");
            }

            if (string.IsNullOrWhiteSpace(definition.RootPath) || !Path.IsPathFullyQualified(definition.RootPath))
            {
                result.Errors.Add("Root folder must be an absolute path.");
            }

            if (string.IsNullOrWhiteSpace(definition.BackupRootPath) || !Path.IsPathFullyQualified(definition.BackupRootPath))
            {
                result.Errors.Add("Backup folder must be an absolute path.");
            }
            else if (!string.IsNullOrWhiteSpace(definition.RootPath))
            {
                if (IsInside(definition.BackupRootPath, definition.RootPath))
                {
                    result.Errors.Add("Backup folder must not be inside the watched folder (it would be scanned and re-converted).");
                }
                else if (IsInside(definition.RootPath, definition.BackupRootPath))
                {
                    result.Errors.Add("Watched folder must not be inside the backup folder.");
                }
            }

            if (string.IsNullOrWhiteSpace(definition.PresetName))
            {
                result.Errors.Add("A preset must be selected.");
            }

            if (definition.ScanIntervalMinutes < 1)
            {
                result.Errors.Add("Scan interval must be at least 1 minute.");
            }

            if (definition.BackupRetentionDays < 1)
            {
                result.Errors.Add("Backup retention must be at least 1 day.");
            }

            if (definition.MaxQueuedJobs < 1)
            {
                result.Errors.Add("At least one queued job must be allowed.");
            }

            if (definition.StabilityMinutes < 0)
            {
                result.Errors.Add("Stability window cannot be negative.");
            }

            if (definition.MinimumFileSizeMb < 0)
            {
                result.Errors.Add("Minimum file size cannot be negative.");
            }

            if (definition.MaxDepth < -1)
            {
                result.Errors.Add("Folder depth must be -1 (unlimited), 0 (root only) or a positive number.");
            }

            if (definition.VideoExtensions == null || definition.VideoExtensions.Count == 0)
            {
                result.Errors.Add("At least one video extension is required.");
            }

            if (!string.IsNullOrWhiteSpace(definition.RootPath) && !string.IsNullOrWhiteSpace(definition.BackupRootPath)
                && !string.Equals(Path.GetPathRoot(definition.RootPath), Path.GetPathRoot(definition.BackupRootPath), StringComparison.OrdinalIgnoreCase))
            {
                result.Warnings.Add("Backup folder is not on the same volume as the library; replacing will copy + verify instead of renaming (slower).");
            }

            return result;
        }

        /// <summary>True when candidate is equal to or nested under parent (case-insensitive, separator-insensitive).</summary>
        public static bool IsInside(string candidate, string parent)
        {
            string c = Normalize(candidate);
            string p = Normalize(parent);
            return c.Equals(p, StringComparison.OrdinalIgnoreCase) || c.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Cross-library check: a watched folder that overlaps another library's watched folder (equal, or nested either
        /// way) makes both libraries discover the same file, and the second one then encodes the first one's output (each
        /// journal only knows its own jobs). An exclude pattern is the supported way to give a sub-folder its own preset.
        /// </summary>
        /// <param name="definition">The library being saved.</param>
        /// <param name="others">Every other library (the library's own previous copy is skipped by id).</param>
        public static IReadOnlyList<string> ValidateAgainstOthers(LibraryDefinition definition, IEnumerable<LibraryDefinition> others)
        {
            List<string> errors = new List<string>();
            if (definition == null || string.IsNullOrWhiteSpace(definition.RootPath))
            {
                return errors;
            }

            foreach (LibraryDefinition other in others ?? Enumerable.Empty<LibraryDefinition>())
            {
                if (other == null || other.Id == definition.Id || string.IsNullOrWhiteSpace(other.RootPath))
                {
                    continue;
                }

                if (IsInside(definition.RootPath, other.RootPath) || IsInside(other.RootPath, definition.RootPath))
                {
                    errors.Add("Watched folder overlaps library '" + other.Name + "' (" + other.RootPath + "): the same file would be converted twice. Exclude the sub-folder here or give it its own library without overlap.");
                }
            }

            return errors;
        }

        private static string Normalize(string path)
        {
            string full = Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
            return full;
        }
    }
}
