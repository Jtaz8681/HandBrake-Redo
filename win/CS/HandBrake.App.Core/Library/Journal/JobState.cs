namespace HandBrake.App.Core.Library.Journal
{
    public enum JobState
    {
        /// <summary>Seen by the scanner, not yet probed.</summary>
        Discovered = 0,

        /// <summary>Handed to the encode queue (QueueTaskId set) or waiting to be handed over.</summary>
        Queued = 1,

        /// <summary>Encode finished; output is being rescanned and compared.</summary>
        Verifying = 2,

        /// <summary>Original is being moved to backup and output renamed into place. Journaled BEFORE any move.</summary>
        Replacing = 3,

        /// <summary>Output in place, original in backup. Terminal success.</summary>
        Completed = 4,

        /// <summary>Not processed by design (already compliant, dry run, user discarded). Terminal.</summary>
        Skipped = 5,

        /// <summary>Processing failed; original untouched. User may Retry.</summary>
        Failed = 6,

        /// <summary>Needs a human decision; nothing was changed on disk beyond our temp file.</summary>
        Review = 7,

        /// <summary>Output verified, but the backup folder is at the user's size limit. Temp kept; replaced once space is freed.</summary>
        AwaitingBackupSpace = 8,
    }
}
