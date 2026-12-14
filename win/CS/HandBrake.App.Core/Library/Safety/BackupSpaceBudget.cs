namespace HandBrake.App.Core.Library.Safety
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    /// <summary>How much backup space is in use and whether an incoming original fits under the user's limit.</summary>
    public sealed class BackupSpaceBudget
    {
        public long UsedBytes { get; set; }

        /// <summary>0 = unlimited.</summary>
        public long LimitBytes { get; set; }

        /// <summary>Bytes the next replace will add to the backup folder (the original's size).</summary>
        public long IncomingBytes { get; set; }

        public bool IsUnlimited => this.LimitBytes <= 0;

        public bool CanAccept => this.IsUnlimited || this.UsedBytes + this.IncomingBytes <= this.LimitBytes;

        public long FreeBytes => this.IsUnlimited ? long.MaxValue : Math.Max(0, this.LimitBytes - this.UsedBytes);

        public string DescribeUsed()
        {
            if (this.IsUnlimited)
            {
                return string.Format("{0:F1} GB used (no limit)", this.UsedBytes / 1073741824.0);
            }

            return string.Format("{0:F1} GB of {1:F0} GB used", this.UsedBytes / 1073741824.0, this.LimitBytes / 1073741824.0);
        }

        public string DescribeBlocked()
        {
            return string.Format("Backup space limit reached ({0}). Clear backups to continue converting.", this.DescribeUsed());
        }
    }

    public static class BackupSpaceMeter
    {
        /// <summary>Sums the size of every file under each distinct backup root. Unreadable folders are skipped, never fatal.</summary>
        public static long MeasureUsedBytes(IEnumerable<string> roots)
        {
            long total = 0;
            IEnumerable<string> distinct = (roots ?? Enumerable.Empty<string>())
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string root in distinct)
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
    }
}
