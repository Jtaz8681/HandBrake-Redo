namespace HandBrake.App.Core.Library.Safety
{
    using System;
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
                return false;
            }

            try
            {
                backup.Delete();
                job.BackupDeletedUtc = nowUtc;
                job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = reason });
                report.Deleted++;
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
