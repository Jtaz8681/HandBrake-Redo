namespace HandBrake.App.Core.Library.Safety
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    public sealed class RetentionReport
    {
        public int Deleted { get; set; }

        public int WouldDelete { get; set; }

        public int Kept { get; set; }

        public int Suspicious { get; set; }

        /// <summary>Backups of Completed jobs that are already gone from disk (user cleaned up); nothing was deleted by us.</summary>
        public int AlreadyGone { get; set; }

        public int Failed { get; set; }

        /// <summary>Bytes of the backups actually deleted (0 in a dry run).</summary>
        public long DeletedBytes { get; set; }

        /// <summary>Bytes of the backups a dry run would delete.</summary>
        public long WouldDeleteBytes { get; set; }
    }

    public static class BackupRetention
    {
        /// <summary>
        /// Deletes backup originals whose job is Completed with a passed verification, whose size still equals the
        /// recorded source size, and which are older than the retention period.
        /// </summary>
        public static RetentionReport Clean(LibraryJournal journal, LibraryDefinition definition, DateTime nowUtc, bool dryRun, Action<string> log)
        {
            RetentionReport report = new RetentionReport();
            if (!definition.AutoDeleteBackups)
            {
                return report;
            }

            foreach (LibraryJob job in journal.Jobs)
            {
                if (!IsEligible(job))
                {
                    continue;
                }

                if (nowUtc - job.CompletedUtc.Value < TimeSpan.FromDays(definition.BackupRetentionDays))
                {
                    report.Kept++;
                    continue;
                }

                TryDelete(job, nowUtc, dryRun, log, report, "Backup deleted after retention period.");
            }

            return report;
        }

        /// <summary>
        /// User-driven "Delete all backups": removes every backup that passes exactly the same safety checks as
        /// <see cref="Clean"/> (Completed job, verification passed, output in place with OutputSize, backup size AND
        /// mtime equal to the recorded original) but ignores the retention period. A dry run only counts.
        /// </summary>
        public static RetentionReport DeleteAll(LibraryJournal journal, DateTime nowUtc, bool dryRun, Action<string> log)
        {
            RetentionReport report = new RetentionReport();
            foreach (LibraryJob job in journal.Jobs)
            {
                if (!IsEligible(job))
                {
                    continue;
                }

                TryDelete(job, nowUtc, dryRun, log, report, "Backup deleted on user request (delete all backups).");
            }

            return report;
        }

        /// <summary>
        /// The files under <paramref name="backupRootPath"/> that no job of the journal records as a backup: backups of a
        /// library that was since removed, files the user put there. They count toward the backup space limit (the meter
        /// measures the folder) but <see cref="DeleteAll"/> never touches them, so "Delete all backups" must say so.
        /// Read-only and never throwing: an unreadable or missing folder reports what could be listed (nothing).
        /// </summary>
        public static (int Count, long Bytes) DescribeUntrackedFiles(string backupRootPath, LibraryJournal journal)
        {
            if (string.IsNullOrWhiteSpace(backupRootPath))
            {
                return (0, 0);
            }

            HashSet<string> recorded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (journal)
            {
                foreach (LibraryJob job in journal.Jobs)
                {
                    if (!string.IsNullOrEmpty(job.BackupPath))
                    {
                        recorded.Add(FullPath(job.BackupPath));
                    }
                }
            }

            int count = 0;
            long bytes = 0;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupRootPath));
                if (!Directory.Exists(root))
                {
                    return (0, 0);
                }

                foreach (string file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    string full = FullPath(file);
                    if (recorded.Contains(full))
                    {
                        continue;
                    }

                    try
                    {
                        count++;
                        bytes += new FileInfo(file).Length;
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        count--;   // vanished between enumeration and stat: nothing to report
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                // Unreadable or malformed folder: report what was listed so far, never an exception out of a user action.
            }

            return (count, bytes);
        }

        /// <summary>
        /// What "Delete all backups" did, for the status line and the message box: how many backups went, how much that
        /// freed, what stayed and why, and how much of the backup folder is not this library's to delete.
        /// </summary>
        public static string DescribeDeleteAllOutcome(RetentionReport report, int untrackedCount, long untrackedBytes, bool dryRun)
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            if (dryRun)
            {
                text.Append("Dry run: ").Append(Plural(report.WouldDelete, "backup")).Append(" (").Append(Gigabytes(report.WouldDeleteBytes)).Append(") would be deleted; nothing was deleted.");
            }
            else
            {
                text.Append("Deleted ").Append(Plural(report.Deleted, "backup")).Append(" (").Append(Gigabytes(report.DeletedBytes)).Append(").");
            }

            if (report.Failed > 0)
            {
                text.Append(' ').Append(Plural(report.Failed, "backup")).Append(" could not be deleted (see the activity log).");
            }

            if (report.Suspicious > 0)
            {
                text.Append(' ').Append(Plural(report.Suspicious, "backup")).Append(" kept: the converted output is not in place, or the file differs from the recorded original.");
            }

            if (untrackedCount > 0)
            {
                text.Append(' ').Append(Plural(untrackedCount, "other file")).Append(" (").Append(Gigabytes(untrackedBytes)).Append(") in the backup folder are not recorded in this library's journal; remove them in Explorer to free that space (this command never deletes them).");
            }

            return text.ToString();
        }

        private static string Plural(int count, string noun)
        {
            return count + " " + noun + (count == 1 ? string.Empty : "s");
        }

        private static string Gigabytes(long bytes)
        {
            return (Math.Max(0, bytes) / 1073741824.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }

        private static string FullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return path;   // a corrupt journal path describes nothing on disk: compared verbatim, so it matches nothing
            }
        }

        /// <summary>A backup may only ever be considered for deletion for a Completed, verified, tracked and dated job.</summary>
        private static bool IsEligible(LibraryJob job)
        {
            return job.State == JobState.Completed && job.Verification.Passed && !string.IsNullOrEmpty(job.BackupPath) && job.CompletedUtc.HasValue;
        }

        /// <summary>
        /// The single guard chain shared by <see cref="Clean"/> and <see cref="DeleteAll"/> so the two paths can never drift
        /// apart. Returns true only when the backup file was actually deleted (not in a dry run). A dry run is side-effect
        /// free: it only counts (WouldDelete / Suspicious / AlreadyGone) and never writes BackupDeletedUtc or History.
        /// </summary>
        private static bool TryDelete(LibraryJob job, DateTime nowUtc, bool dryRun, Action<string> log, RetentionReport report, string reason)
        {
            // FIX(review): the backup is only redundant while the verified output is still in place. If the library no
            // longer has it (user/Plex/Sonarr removed it), this is the LAST copy: never delete it.
            if (string.IsNullOrEmpty(job.FinalOutputPath) || job.OutputSize <= 0 || !ExistsWithSize(job.FinalOutputPath, job.OutputSize))
            {
                report.Suspicious++;
                RecordHistory(job, nowUtc, dryRun, "Backup retention skipped: the converted output is not in place; the backup is the only remaining copy.");
                return false;
            }

            if (Directory.Exists(job.BackupPath))
            {
                // FIX(review): something else occupies the path; never treat it as "already deleted".
                report.Suspicious++;
                RecordHistory(job, nowUtc, dryRun, "Backup retention skipped: a folder occupies the backup path; it was not touched.");
                return false;
            }

            FileInfo backup;
            try
            {
                backup = new FileInfo(job.BackupPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                report.Suspicious++;
                RecordHistory(job, nowUtc, dryRun, "Backup retention skipped: the backup path could not be inspected (" + e.Message + ").");
                return false;
            }

            if (!backup.Exists)
            {
                // already gone (user cleaned up); stop tracking it
                report.AlreadyGone++;
                if (!dryRun)
                {
                    job.BackupDeletedUtc = nowUtc;
                }
                RecordHistory(job, nowUtc, dryRun, "Backup retention: the backup is already gone; it is no longer tracked.");
                return false;
            }

            // FIX(review): File.Move and File.Copy both preserve the last-write time, so a genuine backup carries the
            // recorded source mtime. Size alone would delete any foreign file of the same length. (2 s tolerance = FAT resolution.)
            if (backup.Length != job.SourceSize
                || Math.Abs((backup.LastWriteTimeUtc - job.SourceLastWriteUtc).TotalSeconds) > 2)
            {
                // Something other than our original is at that path. Never delete it.
                report.Suspicious++;
                RecordHistory(job, nowUtc, dryRun, "Backup retention skipped: file size or modification time differs from the recorded original.");
                return false;
            }

            if (dryRun)
            {
                report.WouldDelete++;
                report.WouldDeleteBytes += backup.Length;
                return false;
            }

            try
            {
                long bytes = backup.Length;
                backup.Delete();
                job.BackupDeletedUtc = nowUtc;
                job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = reason });
                report.Deleted++;
                report.DeletedBytes += bytes;
                log?.Invoke("Deleted backup " + job.BackupPath + ": " + reason);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                report.Failed++;
                // FIX(wave-3 review): a backup that should be gone but is still there must leave a trace in the journal,
                // not only in the log: the next Clean run reports it again and the UI shows why it is still there.
                RecordHistory(job, nowUtc, dryRun, "Backup retention: the backup could not be deleted (" + e.Message + ").");
                log?.Invoke("Could not delete backup " + job.BackupPath + ": " + e.Message);
                return false;
            }
        }

        /// <summary>History events are journal writes too: skipped during a dry run so that it stays side-effect free.</summary>
        private static void RecordHistory(LibraryJob job, DateTime nowUtc, bool dryRun, string message)
        {
            if (dryRun)
            {
                return;
            }

            job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = message });
        }

        private static bool ExistsWithSize(string path, long size)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            try
            {
                FileInfo info = new FileInfo(path);
                return info.Exists && info.Length == size;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                // FIX(wave-3 re-review): a corrupt journal path (e.g. a NUL character) makes FileInfo throw before it can answer;
                // it describes nothing on disk, which is "false", never an exception out of the retention run.
                return false;
            }
        }
    }
}
