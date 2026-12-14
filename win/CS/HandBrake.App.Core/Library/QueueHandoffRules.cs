namespace HandBrake.App.Core.Library
{
    using System;
    using System.Collections.Generic;

    using System.Linq;

    using HandBrake.App.Core.Library.Journal;

    /// <summary>
    /// Pure decisions of the Library Monitor's queue handoff. They depend on the journal only (no queue, no UI), so they
    /// are unit tested in the engine suite and the WPF service just applies them.
    /// </summary>
    public static class QueueHandoffRules
    {
        /// <summary>
        /// Consecutive failed title scans (scanner busy, probe preempted or timed out) after which a waiting job goes to
        /// Review instead of waiting for the next scan: the handover always serves the oldest waiting job first, so one
        /// file that can never be scanned would block the whole library.
        /// </summary>
        public const int MaxProbeFailures = 3;

        /// <summary>True when the job's title scan failed too often and a human must look at the file.</summary>
        public static bool ProbeFailuresExhausted(LibraryJob job)
        {
            return job != null && job.ProbeFailures >= MaxProbeFailures;
        }

        /// <summary>
        /// A job holds one of the library's <c>MaxQueuedJobs</c> slots only while it owns an encode-queue task or is being
        /// verified/replaced. A Queued job WITHOUT a QueueTaskId is in the pool waiting for its handover (what
        /// ReconcileQueue and RecoveryService.RecoverInterrupted produce): counting it would make a re-queued job block its
        /// own handover forever, and with the default cap of 1 every other job of the library with it.
        /// </summary>
        public static bool HoldsQueueSlot(LibraryJob job)
        {
            if (job == null)
            {
                return false;
            }

            return (job.State == JobState.Queued && !string.IsNullOrEmpty(job.QueueTaskId))
                   || job.State == JobState.Verifying
                   || job.State == JobState.Replacing;
        }

        /// <summary>The number of the library's jobs that currently hold a queue slot.</summary>
        public static int CountInFlight(LibraryJournal journal)
        {
            return journal?.Jobs.Count(HoldsQueueSlot) ?? 0;
        }

        /// <summary>
        /// True when the job holds an output the user may discard: a job that is not running and still owns a temporary
        /// output (Needs review, Failed with the output kept for inspection, or parked waiting for backup space). Every
        /// other job has nothing to discard, whatever its TempOutputPath says: a Completed job still records the temp
        /// path its output was renamed from, and "discarding" it would journal a false 'output discarded' over a
        /// successful replace. The jobs window's button and the service's own precondition are this one rule.
        /// </summary>
        public static bool CanDiscardOutput(LibraryJob job)
        {
            if (job == null || string.IsNullOrWhiteSpace(job.TempOutputPath))
            {
                return false;
            }

            return job.State == JobState.Review
                   || job.State == JobState.Failed
                   || job.State == JobState.AwaitingBackupSpace;
        }

        /// <summary>
        /// True when a library OTHER than <paramref name="self"/> has an active job (discovered, queued, verifying,
        /// replacing or waiting for backup space) for the same source file (case-insensitive path). One source is never
        /// encoded by two libraries at once: the second encode is wasted, the replacer aborts it, and with a
        /// same-extension preset library B would encode library A's output.
        /// </summary>
        public static bool IsSourceActiveElsewhere(IEnumerable<LibraryJournal> journals, LibraryJournal self, string sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath))
            {
                return false;
            }

            return (journals ?? Enumerable.Empty<LibraryJournal>()).Any(j =>
                !ReferenceEquals(j, self)
                && j.Jobs.Any(x => JournalIndex.IsActive(x.State) && string.Equals(x.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
