namespace HandBrake.App.Core.Library
{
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
    }
}
