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
                if (job.State != JobState.Completed || !job.Verification.Passed || string.IsNullOrEmpty(job.BackupPath) || !job.CompletedUtc.HasValue)
                {
                    continue;
                }

                if (nowUtc - job.CompletedUtc.Value < TimeSpan.FromDays(definition.BackupRetentionDays))
                {
                    report.Kept++;
                    continue;
                }

                // FIX(review): the backup is only redundant while the verified output is still in place. If the library no
                // longer has it (user/Plex/Sonarr removed it), this is the LAST copy: never delete it.
                if (string.IsNullOrEmpty(job.FinalOutputPath) || job.OutputSize <= 0 || !ExistsWithSize(job.FinalOutputPath, job.OutputSize))
                {
                    report.Suspicious++;
                    job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = "Backup retention skipped: the converted output is not in place; the backup is the only remaining copy." });
                    continue;
                }

                if (Directory.Exists(job.BackupPath))
                {
                    // FIX(review): something else occupies the path; never treat it as "already deleted".
                    report.Suspicious++;
                    continue;
                }

                FileInfo backup;
                try
                {
                    backup = new FileInfo(job.BackupPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
                {
                    report.Suspicious++;
                    continue;
                }

                if (!backup.Exists)
                {
                    job.BackupDeletedUtc = nowUtc;   // already gone (user cleaned up); stop tracking it
                    continue;
                }

                // FIX(review): File.Move and File.Copy both preserve the last-write time, so a genuine backup carries the
                // recorded source mtime. Size alone would delete any foreign file of the same length. (2 s tolerance = FAT resolution.)
                if (backup.Length != job.SourceSize
                    || Math.Abs((backup.LastWriteTimeUtc - job.SourceLastWriteUtc).TotalSeconds) > 2)
                {
                    // Something other than our original is at that path. Never delete it.
                    report.Suspicious++;
                    job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = "Backup retention skipped: file size or modification time differs from the recorded original." });
                    continue;
                }

                if (dryRun)
                {
                    report.WouldDelete++;
                    continue;
                }

                try
                {
                    backup.Delete();
                    job.BackupDeletedUtc = nowUtc;
                    job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = "Backup deleted after retention period." });
                    report.Deleted++;
                    log?.Invoke("Deleted expired backup " + job.BackupPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    report.Failed++;
                    log?.Invoke("Could not delete backup " + job.BackupPath + ": " + e.Message);
                }
            }

            return report;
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
        }
    }
}
