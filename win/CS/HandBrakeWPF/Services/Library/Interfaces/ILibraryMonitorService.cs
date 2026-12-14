namespace HandBrakeWPF.Services.Library.Interfaces
{
    using System;
    using System.Collections.Generic;

    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    public sealed class LibraryChangedEventArgs : EventArgs
    {
        public Guid? LibraryId { get; init; }

        public string Message { get; init; }
    }

    public interface ILibraryMonitorService : IDisposable
    {
        bool IsEnabled { get; set; }

        bool IsDryRun { get; set; }

        bool IsRunning { get; }

        bool StartWithWindows { get; set; }

        /// <summary>True while conversions are paused because the backup folder is at the user's limit.</summary>
        bool BackupSpaceBlocked { get; }

        long BackupLimitGb { get; set; }

        string DefaultBackupRootPath { get; set; }

        string BackupUsageText { get; }

        string StatusText { get; }

        IReadOnlyList<LibraryDefinition> Libraries { get; }

        DateTime? NextScanUtc(Guid libraryId);

        event EventHandler<LibraryChangedEventArgs> Changed;

        /// <summary>Loads settings, runs recovery, subscribes to the queue. Idempotent.</summary>
        void Start();

        /// <summary>Unsubscribes and flushes journals. Idempotent.</summary>
        void Stop();

        void ScanNow(Guid libraryId);

        /// <summary>Validates, persists and returns null on success or the error list on failure.</summary>
        IReadOnlyList<string> SaveLibrary(LibraryDefinition definition);

        bool RemoveLibrary(Guid libraryId);

        IReadOnlyList<LibraryJob> GetJobs(Guid libraryId);

        void RetryJob(Guid libraryId, string jobId);

        void ReplaceAnyway(Guid libraryId, string jobId);

        void DiscardOutput(Guid libraryId, string jobId);

        void CleanBackupsNow(Guid libraryId);

        /// <summary>
        /// User action: delete every backup of verified, completed jobs now (last-copy guards still apply). Returns the
        /// outcome for the window to show (what was deleted, what stayed, what else fills the backup folder), or null
        /// when the library is unknown.
        /// </summary>
        string DeleteAllBackups(Guid libraryId);

        int CountByState(Guid libraryId, JobState state);
    }
}
