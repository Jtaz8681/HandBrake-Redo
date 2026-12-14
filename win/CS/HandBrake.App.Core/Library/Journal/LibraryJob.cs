namespace HandBrake.App.Core.Library.Journal
{
    using System;
    using System.Collections.Generic;

    using HandBrake.App.Core.Library.Decisions;

    public sealed class JobEvent
    {
        public DateTime TimestampUtc { get; set; }

        public JobState State { get; set; }

        public string Message { get; set; }
    }

    public sealed class VerificationIssue
    {
        public string Message { get; set; }

        public bool IsWarning { get; set; }
    }

    public sealed class VerificationResult
    {
        public bool Passed { get; set; }

        public List<VerificationIssue> Issues { get; set; } = new List<VerificationIssue>();

        public DateTime VerifiedUtc { get; set; }

        public double SourceDurationSeconds { get; set; }

        public double OutputDurationSeconds { get; set; }
    }

    /// <summary>
    /// One file's journey. Everything needed to recover after a crash is on this object:
    /// identity of the source, paths and sizes of temp/final/backup, and the state at the time of the crash.
    /// </summary>
    public sealed class LibraryJob
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public Guid LibraryId { get; set; }

        public string RelativePath { get; set; }

        public string SourcePath { get; set; }

        /// <summary>Size and mtime captured when the job was created. Checked again right before replacing.</summary>
        public long SourceSize { get; set; }

        public DateTime SourceLastWriteUtc { get; set; }

        public string TempOutputPath { get; set; }

        public string FinalOutputPath { get; set; }

        public string BackupPath { get; set; }

        public long OutputSize { get; set; }

        public DateTime? OutputLastWriteUtc { get; set; }

        /// <summary>SHA-256 over the first and last 64 KB of the source, recorded at job creation and re-checked before replace.</summary>
        public string SourceFingerprint { get; set; }

        /// <summary>SHA-256 over the first and last 64 KB of the verified temp output, recorded after verification and re-checked before replace (closes the coarse-mtime gap on FAT/exFAT/SMB).</summary>
        public string OutputFingerprint { get; set; }

        /// <summary>Scan facts of the source file at decision time (duration, codecs, tracks).</summary>
        public ProbedMedia SourceProbe { get; set; }

        public string QueueTaskId { get; set; }

        public DateTime? QueuedUtc { get; set; }

        public JobState State { get; set; } = JobState.Discovered;

        public string StatusMessage { get; set; }

        public string PresetName { get; set; }

        /// <summary>JSON snapshot of the preset's EncodeTask at queue time, for provenance only.</summary>
        public string PresetTaskJson { get; set; }

        public VerificationResult Verification { get; set; } = new VerificationResult();

        public int ExpectedAudioTracks { get; set; }

        public int ExpectedSubtitleTracks { get; set; }

        /// <summary>True when the preset neither crops/rescales nor rotates, so the verified output must keep the source resolution (set at queue time from the built task).</summary>
        public bool ExpectSameResolution { get; set; }

        public int Attempt { get; set; }

        /// <summary>
        /// How many times in a row the title scan right before queueing could not scan the file (the shared scanner was
        /// busy, the probe was preempted by the user's own scan, or it timed out). The job waits and is re-evaluated by
        /// the next scan; from <see cref="QueueHandoffRules.MaxProbeFailures"/> on it goes to Review, because it is the
        /// oldest waiting job and would otherwise hold back every other file of the library.
        /// </summary>
        public int ProbeFailures { get; set; }

        /// <summary>
        /// Set by the monitor's Stop() when the application was closed while this job's encode was running, so the next
        /// start's recovery requeues the job without spending an attempt (an ordinary close is not a failed encode).
        /// </summary>
        public bool StoppedAtShutdown { get; set; }

        public bool DryRun { get; set; }

        public bool UserApprovedReplace { get; set; }

        public DateTime CreatedUtc { get; set; }

        public DateTime? CompletedUtc { get; set; }

        public DateTime? BackupDeletedUtc { get; set; }

        public List<JobEvent> History { get; set; } = new List<JobEvent>();

        public void Transition(JobState newState, string message, DateTime nowUtc)
        {
            this.State = newState;
            this.StatusMessage = message;
            this.History.Add(new JobEvent { TimestampUtc = nowUtc, State = newState, Message = message });
        }
    }
}
