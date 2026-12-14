namespace HandBrake.App.Core.Library.Safety
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library.Journal;

    public sealed class RecoveryReport
    {
        public int Resolved { get; set; }

        public int OriginalsRestored { get; set; }

        public int Requeued { get; set; }
    }

    /// <summary>
    /// Runs once at startup for every journal. Rules:
    ///  - Replacing + final in place with the expected size -> Completed (the crash happened after the swap).
    ///  - Replacing + backup present, final missing -> move the backup back, mark Failed (original restored).
    ///  - Replacing + source still present -> nothing moved yet, mark Failed.
    ///  - Queued/Verifying/Discovered with an interrupted encode -> remove OUR temp file, clear QueueTaskId,
    ///    requeue (max 3 attempts) or Review.
    ///  - AwaitingBackupSpace -> nothing failed; KEEP the state, keep the verified temp, verification and attempt count,
    ///    clear QueueTaskId, and only go to Review when the verified temp is gone or is a symbolic link. Never Queued: the
    ///    queue handoff re-encodes a Queued job and would orphan the verified output (plan B9 step 4 / B7 step 0).
    /// Only files ending in ".hbpart" at a journal-recorded temp path are ever deleted here.
    /// </summary>
    public static class RecoveryService
    {
        public const int MaxAttempts = 3;

        public static RecoveryReport Recover(LibraryJournal journal, DateTime nowUtc, Action<string> log)
        {
            RecoveryReport report = new RecoveryReport();
            foreach (LibraryJob job in journal.Jobs)
            {
                switch (job.State)
                {
                    case JobState.Replacing:
                        RecoverReplacing(job, nowUtc, log, report);
                        report.Resolved++;
                        break;

                    case JobState.Queued:
                    case JobState.Verifying:
                        RecoverInterrupted(job, nowUtc, log, report);
                        break;

                    case JobState.AwaitingBackupSpace:
                        RecoverAwaitingBackupSpace(job, nowUtc, log);
                        break;
                }
            }

            return report;
        }

        private static void RecoverReplacing(LibraryJob job, DateTime nowUtc, Action<string> log, RecoveryReport report)
        {
            bool finalInPlace = job.OutputSize > 0 && ExistsWithSize(job.FinalOutputPath, job.OutputSize);
            if (finalInPlace && ExistsWithSize(job.BackupPath, job.SourceSize))
            {
                // FIX(review): the protocol moves the original to the backup BEFORE the output is renamed into place, so a
                // finished swap always has both. Size alone cannot tell our output from the untouched original when
                // OutputSize == SourceSize; requiring the backup removes that false "Completed".
                job.Transition(JobState.Completed, "Recovered after restart: the replacement had already completed.", nowUtc);
                job.CompletedUtc = nowUtc;
                job.OutputLastWriteUtc = SafeGetLastWriteTimeUtc(job.FinalOutputPath);   // FIX(review): identity of our own output
                log?.Invoke("Recovered completed replace for " + job.SourcePath);
                return;
            }

            if (finalInPlace)
            {
                job.Transition(JobState.Review, "An output with the expected size is in place but the backup of the original is missing; nothing was changed. Inspect both before retrying.", nowUtc);
                return;
            }

            // FIX(review): the temp was consumed by a rename into a DIFFERENT final path (new extension), so the swap happened
            // even though OutputSize cannot confirm it. Moving the backup back would create a duplicate original.
            if (!string.IsNullOrEmpty(job.TempOutputPath) && !File.Exists(job.TempOutputPath)
                && !string.IsNullOrEmpty(job.FinalOutputPath) && File.Exists(job.FinalOutputPath)
                && !SamePath(job.SourcePath, job.FinalOutputPath))
            {
                job.Transition(JobState.Review, "An output exists at the final path and the temporary file is gone; the original was kept in the backup folder. Inspect both before retrying.", nowUtc);
                return;
            }

            bool backupPresent = ExistsWithSize(job.BackupPath, job.SourceSize);
            if (backupPresent)
            {
                // Original is in backup, output never made it into place: put the original back.
                if (ExistsWithSize(job.SourcePath, job.SourceSize))
                {
                    job.Transition(JobState.Review, "Both the original and its backup exist; nothing was changed. Inspect both before retrying.", nowUtc);
                    return;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(job.SourcePath));
                    File.Move(job.BackupPath, job.SourcePath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    job.Transition(JobState.Review, "Original is in the backup folder but could not be moved back: " + e.Message, nowUtc);
                    return;
                }

                job.BackupPath = null;
                report.OriginalsRestored++;
                job.Transition(jobStateForInterrupted(job), "Interrupted during replace; the original was restored. Output kept at " + job.TempOutputPath, nowUtc);
                return;
            }

            if (ExistsWithSize(job.SourcePath, job.SourceSize))
            {
                job.Transition(JobState.Failed, "Interrupted before the original was moved; nothing was changed.", nowUtc);
                return;
            }

            job.Transition(JobState.Review,
                string.Format("Inconsistent state after restart. Source: {0} | temp: {1} | backup: {2}", job.SourcePath, job.TempOutputPath, job.BackupPath), nowUtc);
        }

        private static JobState jobStateForInterrupted(LibraryJob job)
        {
            return JobState.Failed;
        }

        private static DateTime? SafeGetLastWriteTimeUtc(string path)
        {
            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return null;
            }
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            {
                return false;
            }

            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        private static void RecoverAwaitingBackupSpace(LibraryJob job, DateTime nowUtc, Action<string> log)
        {
            // A job parked here holds a VERIFIED output for an external condition. It must keep that state across restarts
            // with its .hbpart temp intact: never through RecoverInterrupted (deletes temps, re-encodes) and never parked
            // as Queued without a QueueTaskId (the queue handoff re-encodes such jobs and orphans the verified temp).
            // The monitor's RetryAwaitingBackupSpace performs the replace once space allows.
            job.QueueTaskId = null;
            if (string.IsNullOrEmpty(job.TempOutputPath) || !File.Exists(job.TempOutputPath))
            {
                job.Transition(JobState.Review, "The verified output disappeared while waiting for backup space.", nowUtc);
                log?.Invoke("Verified output of " + job.SourcePath + " disappeared while waiting for backup space; sent to review.");
                return;
            }

            // FIX(wave-3 review): .NET 10 Linux reports File.Exists == true for a DANGLING symlink, and a link that resolves is
            // not our verified output either (SafeReplacer refuses one at step 1). A symbolic link at the temp path is never
            // the file the encoder produced: the job goes to Review and the link is left untouched.
            string tempLinkTarget;
            try
            {
                tempLinkTarget = new FileInfo(job.TempOutputPath).LinkTarget;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                job.Transition(JobState.Review, "The verified output could not be inspected while waiting for backup space (" + e.Message + ").", nowUtc);
                log?.Invoke("Verified output of " + job.SourcePath + " could not be inspected; sent to review.");
                return;
            }

            if (tempLinkTarget != null)
            {
                job.Transition(JobState.Review, "The verified output is a symbolic link, not the file the encoder produced; it was left untouched. Inspect it before retrying.", nowUtc);
                log?.Invoke("Verified output of " + job.SourcePath + " is a symbolic link; sent to review.");
                return;
            }

            job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = job.State, Message = "Still waiting for backup space after restart." });
            log?.Invoke("Still waiting for backup space after restart: " + job.SourcePath);
        }

        private static void RecoverInterrupted(LibraryJob job, DateTime nowUtc, Action<string> log, RecoveryReport report)
        {
            // Only ever remove a temp file we created (recorded in the journal with our suffix).
            if (!string.IsNullOrEmpty(job.TempOutputPath) && job.TempOutputPath.EndsWith(".hbpart", StringComparison.OrdinalIgnoreCase) && File.Exists(job.TempOutputPath))
            {
                try
                {
                    File.Delete(job.TempOutputPath);
                    log?.Invoke("Removed interrupted output " + job.TempOutputPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    job.Transition(JobState.Review, "Interrupted output could not be removed (" + e.Message + ").", nowUtc);
                    return;
                }
            }

            job.QueueTaskId = null;
            job.TempOutputPath = null;
            job.Verification = new VerificationResult();
            if (job.StoppedAtShutdown)
            {
                // FIX(wave-5 review): the application was closed while this encode ran. That is not a failed attempt: three
                // ordinary closes must not send the job to Review. The flag is consumed here and cleared when the job is
                // handed to the queue again.
                job.StoppedAtShutdown = false;
                job.Transition(JobState.Queued, "Stopped by the application closing; resumed after restart.", nowUtc);
                report.Requeued++;
                return;
            }

            if (job.Attempt >= MaxAttempts)
            {
                job.Transition(JobState.Review, string.Format("Encoding was interrupted {0} times; manual attention needed.", job.Attempt), nowUtc);
                return;
            }

            job.Attempt++;
            job.Transition(JobState.Queued, string.Format("Resumed after restart (attempt {0}).", job.Attempt), nowUtc);
            report.Requeued++;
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
                // it describes nothing on disk, which is "false", never an exception out of startup recovery.
                return false;
            }
        }
    }
}
