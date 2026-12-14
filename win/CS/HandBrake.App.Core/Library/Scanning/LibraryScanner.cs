namespace HandBrake.App.Core.Library.Scanning
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    public static class LibraryScanner
    {
        /// <summary>
        /// Enumerates candidate media files. Never throws for inaccessible folders: they are reported via
        /// <paramref name="onAccessError"/> and skipped. Results are sorted by relative path.
        /// </summary>
        public static IReadOnlyList<ScannedFile> Enumerate(LibraryDefinition definition, Action<string> onAccessError = null)
        {
            List<ScannedFile> results = new List<ScannedFile>();

            // An unvalidated definition must never throw: report the empty root exactly like an inaccessible one.
            if (string.IsNullOrWhiteSpace(definition.RootPath))
            {
                onAccessError?.Invoke(definition.RootPath ?? string.Empty);
                return results;
            }

            HashSet<string> extensions = new HashSet<string>(
                (definition.VideoExtensions ?? new List<string>()).Select(e => (e ?? string.Empty).TrimStart('.').ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);

            string root = definition.RootPath.Replace('\\', '/').TrimEnd('/');
            Walk(definition.RootPath, root, 0, definition.MaxDepth, definition.MinimumFileSizeMb, extensions, definition, results, onAccessError);
            results.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
            return results;
        }

        private static void Walk(string directory, string root, int depth, int maxDepth, long minimumSizeMb, HashSet<string> extensions,
            LibraryDefinition definition, List<ScannedFile> results, Action<string> onAccessError)
        {
            // EnumerateFiles is lazy: an I/O error can surface at any MoveNext (a NAS dropping mid-listing), not
            // only on the first call, so the loop itself has to be inside the try. Files already collected are kept.
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    TryAdd(file, root, minimumSizeMb, extensions, definition, results);
                }
            }
            catch (Exception e) when (IsIoError(e))
            {
                onAccessError?.Invoke(directory);
                return;
            }

            if (maxDepth >= 0 && depth >= maxDepth)
            {
                return;
            }

            // Same as above for the directory listing: the enumeration itself is where the error is raised.
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(directory))
                {
                    try
                    {
                        // Skip junctions/symlinks so a link back up the tree cannot loop or escape the library.
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }
                    }
                    catch (Exception e) when (IsIoError(e))
                    {
                        continue;
                    }

                    Walk(sub, root, depth + 1, maxDepth, minimumSizeMb, extensions, definition, results, onAccessError);
                }
            }
            catch (Exception e) when (IsIoError(e))
            {
                onAccessError?.Invoke(directory);
                return;
            }
        }

        private static void TryAdd(string file, string root, long minimumSizeMb, HashSet<string> extensions, LibraryDefinition definition, List<ScannedFile> results)
        {
            string extension = Path.GetExtension(file).TrimStart('.');
            if (!extensions.Contains(extension))
            {
                return;
            }

            string relative = file.Replace('\\', '/').Substring(root.Length).TrimStart('/');
            if (ExclusionFilter.IsExcluded(definition, relative))
            {
                return;
            }

            try
            {
                FileInfo info = new FileInfo(file);
                if (!info.Exists || info.Length < minimumSizeMb * 1024L * 1024L)
                {
                    return;
                }

                // Review hardening: a file symlink is not a candidate (the replacer would otherwise move the link, not the media).
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }

                results.Add(new ScannedFile(info.FullName, relative, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception e) when (IsIoError(e))
            {
                // File vanished or became unreadable between enumeration and stat: ignore this cycle.
            }
        }

        private static bool IsIoError(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException;
        }
    }
}
