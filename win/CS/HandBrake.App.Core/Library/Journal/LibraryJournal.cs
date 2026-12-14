namespace HandBrake.App.Core.Library.Journal
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library.Safety;

    public sealed class LibraryJournal
    {
        public LibraryJournal()
        {
        }

        public LibraryJournal(Guid libraryId)
        {
            this.LibraryId = libraryId;
        }

        public int SchemaVersion { get; set; } = 1;

        public Guid LibraryId { get; set; }

        public List<LibraryJob> Jobs { get; set; } = new List<LibraryJob>();

        public LibraryJob Add(ScannedFile file, string presetName, DateTime nowUtc)
        {
            LibraryJob job = new LibraryJob
            {
                LibraryId = this.LibraryId,
                RelativePath = file.RelativePath,
                SourcePath = file.Path,
                SourceSize = file.Size,
                SourceLastWriteUtc = file.LastWriteUtc,
                PresetName = presetName,
                CreatedUtc = nowUtc,
            };
            job.History.Add(new JobEvent { TimestampUtc = nowUtc, State = JobState.Discovered, Message = "Discovered" });
            job.State = JobState.Discovered;
            this.Jobs.Add(job);
            return job;
        }

        public LibraryJob FindById(string jobId) => this.Jobs.FirstOrDefault(j => string.Equals(j.Id, jobId, StringComparison.OrdinalIgnoreCase));

        public LibraryJob FindByQueueTaskId(string queueTaskId) =>
            string.IsNullOrEmpty(queueTaskId) ? null : this.Jobs.FirstOrDefault(j => string.Equals(j.QueueTaskId, queueTaskId, StringComparison.OrdinalIgnoreCase));

        public LibraryJob FindByTempOutputPath(string tempPath) =>
            string.IsNullOrEmpty(tempPath) ? null : this.Jobs.FirstOrDefault(j => string.Equals(j.TempOutputPath, tempPath, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// FIX(review): the dry-run "would convert" record for exactly this file identity, if a previous dry-run cycle
        /// already made one. RunCycle must reuse it instead of appending a new entry every scan.
        /// </summary>
        public LibraryJob FindDryRunSkip(ScannedFile file) =>
            this.Jobs.FirstOrDefault(j => j.State == JobState.Skipped && j.DryRun
                && string.Equals(j.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase)
                && j.SourceSize == file.Size && j.SourceLastWriteUtc == file.LastWriteUtc);

        public IEnumerable<LibraryJob> Active => this.Jobs.Where(j => JournalIndex.IsActive(j.State));

        /// <summary>Removes terminal Skipped entries older than maxAge. Failed/Review/Completed entries are kept (they still reference files).</summary>
        public void Prune(DateTime nowUtc, TimeSpan maxAge)
        {
            this.Jobs.RemoveAll(j => j.State == JobState.Skipped && j.CreatedUtc < nowUtc - maxAge);
        }
    }

    public static class JournalIndex
    {
        public static bool IsActive(JobState state)
        {
            return state == JobState.Discovered || state == JobState.Queued || state == JobState.Verifying || state == JobState.Replacing || state == JobState.AwaitingBackupSpace;
        }

        /// <summary>
        /// A file has been processed when a journal entry exists with the exact same identity (path + size + mtime),
        /// unless that entry is a dry-run skip (which must be re-evaluated in a real run) or a skip decided under a
        /// different preset (<paramref name="presetName"/>, when given).
        /// FIX(review): a file that IS the monitor's own output (size + mtime of a Completed job's final file) is always
        /// processed: re-evaluating it with DecisionEngine risks re-encoding our own encodes generation after generation.
        /// FIX(wave-2 review): when the job has no recorded OutputLastWriteUtc (recovery could not stat the file, older
        /// journal), the output's CURRENT mtime is used, so our own output is recognised instead of re-encoded. That
        /// comparison is the live stat of the file against the scanner's stat of the same file, so it always matches:
        /// without a recorded OutputLastWriteUtc only the path and the size identify the output (any same-size file at the
        /// final path counts as ours, see <see cref="OutputLastWriteUtcOf"/>).
        /// FIX(wave-3 review): when <see cref="LibraryJob.OutputFingerprint"/> is recorded and the live file can be read,
        /// the content fingerprint (<see cref="ReplaceRequest.DefaultSourceFingerprint"/>) is compared as well, which makes
        /// the output rule an identity check again in that case. A journal path that cannot be normalised never matches
        /// and never throws out of the scan.
        /// </summary>
        public static bool IsProcessed(LibraryJournal journal, ScannedFile file, string presetName = null)
        {
            bool ourOutput = journal.Jobs.Any(j =>
                j.State == JobState.Completed
                && j.OutputSize > 0
                && j.OutputSize == file.Size
                && SamePath(j.FinalOutputPath, file.Path)
                && OutputLastWriteUtcOf(j) == file.LastWriteUtc
                && OutputFingerprintMatches(j, file));
            if (ourOutput)
            {
                return true;
            }

            return journal.Jobs.Any(j =>
                string.Equals(j.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase)
                && j.SourceSize == file.Size
                && j.SourceLastWriteUtc == file.LastWriteUtc
                && !(j.State == JobState.Skipped
                     && (j.DryRun || (presetName != null && !string.Equals(j.PresetName, presetName, StringComparison.OrdinalIgnoreCase)))));
        }

        /// <summary>The recorded output mtime; null when it was never recorded and the output is not on disk (any more).</summary>
        private static DateTime? OutputLastWriteUtcOf(LibraryJob job)
        {
            if (job.OutputLastWriteUtc.HasValue)
            {
                return job.OutputLastWriteUtc;
            }

            try
            {
                if (string.IsNullOrEmpty(job.FinalOutputPath) || !File.Exists(job.FinalOutputPath))
                {
                    return null;
                }

                return File.GetLastWriteTimeUtc(job.FinalOutputPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// FIX(wave-3 review): true when the recorded output fingerprint matches the live file's content. Without a recorded
        /// fingerprint (older journal, nothing verified) there is nothing to compare and the size/mtime/path identity stands
        /// on its own; when the file cannot be read for fingerprinting the same applies, so a locked or vanished output is
        /// never handed to the DecisionEngine again because of a read error.
        /// </summary>
        private static bool OutputFingerprintMatches(LibraryJob job, ScannedFile file)
        {
            if (string.IsNullOrEmpty(job.OutputFingerprint))
            {
                return true;
            }

            try
            {
                return string.Equals(ReplaceRequest.DefaultSourceFingerprint(file.Path), job.OutputFingerprint, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return true;
            }
        }

        /// <summary>
        /// FIX(wave-3 review): a journal string that cannot be normalised (NUL character, malformed or too long path from a
        /// hand-edited file) is simply no match. PathTooLongException is an IOException; it must not throw out of the scan.
        /// </summary>
        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            {
                return false;
            }

            try
            {
                return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is ArgumentException || e is IOException)
            {
                return false;
            }
        }
    }
}
