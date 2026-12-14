namespace HandBrake.App.Core.Library.Safety
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;

    /// <summary>
    /// How much backup space is in use and whether an incoming original fits under the user's limit.
    /// Fail-closed (Wave 2 review): only exactly LimitBytes == 0 means "no limit"; a negative limit, a negative incoming
    /// size or an overflowing sum blocks, so conversions pause and the user notices instead of the budget silently opening.
    /// </summary>
    public sealed class BackupSpaceBudget
    {
        public long UsedBytes { get; set; }

        /// <summary>0 = unlimited. Any other non-positive value is invalid and blocks (never "unlimited").</summary>
        public long LimitBytes { get; set; }

        /// <summary>Bytes the next replace will add to the backup folder (the original's size).</summary>
        public long IncomingBytes { get; set; }

        public bool IsUnlimited => this.LimitBytes == 0;

        /// <summary>Written without any addition so that no combination of values can wrap around and un-block the budget.</summary>
        public bool CanAccept => this.IsUnlimited
            || (this.LimitBytes > 0 && this.IncomingBytes >= 0 && this.UsedBytes >= 0 && this.UsedBytes <= this.LimitBytes && this.IncomingBytes <= this.LimitBytes - this.UsedBytes);

        /// <summary>Space left under the limit; long.MaxValue when unlimited, 0 when the limit is reached or invalid.</summary>
        public long FreeBytes => this.IsUnlimited
            ? long.MaxValue
            : (this.LimitBytes > 0 && this.UsedBytes >= 0 && this.UsedBytes < this.LimitBytes ? this.LimitBytes - this.UsedBytes : 0);

        public string DescribeUsed()
        {
            if (this.IsUnlimited)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:F1} GB used (no limit)", this.UsedBytes / 1073741824.0);
            }

            if (this.LimitBytes < 0)
            {
                // A negative limit cannot come from the UI; it is a damaged settings file. Say so instead of "-0.0 GB".
                return string.Format(CultureInfo.InvariantCulture, "{0:F1} GB used (invalid negative limit; converting is paused)", Math.Max(0, this.UsedBytes) / 1073741824.0);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0:F1} GB of {1:F1} GB used", this.UsedBytes / 1073741824.0, this.LimitBytes / 1073741824.0);
        }

        public string DescribeBlocked()
        {
            return string.Format(CultureInfo.InvariantCulture, "Backup space limit reached ({0}). Clear backups to continue converting.", this.DescribeUsed());
        }
    }

    public static class BackupSpaceMeter
    {
        /// <summary>
        /// Sums the size of every file under each distinct backup root. Unreadable folders are skipped, never fatal.
        /// Roots are normalised (full path, trailing separator removed) before they are de-duplicated, a root nested under an
        /// already accepted root is folded into it (the outer root enumerates those files anyway, so the inner root would
        /// count them twice), and a malformed root is skipped on its own instead of aborting the measurement of every other root.
        /// </summary>
        public static long MeasureUsedBytes(IEnumerable<string> roots)
        {
            long total = 0;
            List<string> distinct = new List<string>();
            foreach (string raw in roots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string root;
                try
                {
                    // Path.GetFullPath keeps a trailing separator on Unix, so "root" and "root/" must be folded together here.
                    root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
                {
                    // Malformed root (illegal characters, too long): counts as zero on its own; the other roots are still measured.
                    continue;
                }

                if (!distinct.Contains(root, StringComparer.OrdinalIgnoreCase))
                {
                    distinct.Add(root);
                }
            }

            // FIX(wave-3 review): nested backup roots of two libraries (D:\Backups and D:\Backups\B) describe the same bytes.
            // Shortest first, then skip any root that lies under an already accepted root.
            // FIX(wave-3 re-review): ... but only under an accepted root that can actually be enumerated. The measurement fails
            // open (counts zero) for a root it cannot list, so folding a readable inner root under an unreadable outer one hid
            // the inner root's bytes as well; such an inner root is measured on its own.
            distinct.Sort((a, b) => a.Length.CompareTo(b.Length));
            List<string> outermost = new List<string>();
            foreach (string root in distinct)
            {
                bool nested = false;
                foreach (string accepted in outermost)
                {
                    if (IsNestedUnder(root, accepted) && CanEnumerate(accepted))
                    {
                        nested = true;
                        break;
                    }
                }

                if (!nested)
                {
                    outermost.Add(root);
                }
            }

            foreach (string root in outermost)
            {
                try
                {
                    if (!Directory.Exists(root))
                    {
                        continue;
                    }

                    foreach (string file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                        {
                            // File vanished between enumeration and stat: nothing to count.
                        }
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
                {
                    // Root unreadable: counts as zero; the validator already rejected overlapping roots.
                }
            }

            return total;
        }

        /// <summary>
        /// FIX(wave-3 re-review): whether <paramref name="root"/> lies under the already accepted root <paramref name="accepted"/>
        /// and must therefore be folded into it. The prefix is the accepted root itself when it already ends in a directory
        /// separator: a ROOT path (a backup drive "E:\", a share "\\nas\backup\") keeps its trailing separator through
        /// normalisation (Path.TrimEndingDirectorySeparator does not trim a root), so appending another one produced "E\\",
        /// which matched nothing, and "E:\Backups" was measured a second time next to "E:\".
        /// </summary>
        public static bool IsNestedUnder(string root, string accepted)
        {
            string prefix = Path.EndsInDirectorySeparator(accepted) ? accepted : accepted + Path.DirectorySeparatorChar;
            return root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// FIX(wave-3 re-review): whether the root's own directory can be opened for listing. The first MoveNext forces the open
        /// (the enumerator is lazy), so an unreadable root (POSIX mode without read permission, a revoked share) is detected
        /// here and is then not used as a fold target. Never throws.
        /// </summary>
        private static bool CanEnumerate(string root)
        {
            try
            {
                using (IEnumerator<string> entries = Directory.EnumerateFiles(root).GetEnumerator())
                {
                    entries.MoveNext();
                }

                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return false;
            }
        }
    }
}
