namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Services.Library.Interfaces;

    /// <summary>
    /// An in-memory ILibraryMonitorService for the view models: settings, per-library journals and a record of every
    /// user action, with no files, queue or UI involved.
    /// </summary>
    public sealed class FakeLibraryMonitorService : ILibraryMonitorService
    {
        public FakeLibraryMonitorService()
        {
            this.Libraries = new List<LibraryDefinition>();
            this.Jobs = new Dictionary<Guid, List<LibraryJob>>();
            this.Calls = new List<string>();
        }

        public List<LibraryDefinition> Libraries { get; }

        public Dictionary<Guid, List<LibraryJob>> Jobs { get; }

        /// <summary>Every action in order: "ScanNow:<libraryId>", "RetryJob:<libraryId>:<jobId>", ...</summary>
        public List<string> Calls { get; }

        public bool IsEnabled { get; set; }

        public bool IsDryRun { get; set; }

        public bool IsRunning { get; set; } = true;

        public bool StartWithWindows { get; set; }

        public bool BackupSpaceBlocked { get; set; }

        public long BackupLimitGb { get; set; }

        public string DefaultBackupRootPath { get; set; } = string.Empty;

        public string BackupUsageText { get; set; } = "Backups: 0 GB";

        public string StatusText { get; set; } = "Monitoring";

        public List<LibraryChangedEventArgs> Changes { get; } = new List<LibraryChangedEventArgs>();

        IReadOnlyList<LibraryDefinition> ILibraryMonitorService.Libraries => this.Libraries;

        public event EventHandler<LibraryChangedEventArgs> Changed;

        public List<LibraryJob> JobsOf(LibraryDefinition library)
        {
            if (!this.Jobs.TryGetValue(library.Id, out List<LibraryJob> jobs))
            {
                jobs = new List<LibraryJob>();
                this.Jobs[library.Id] = jobs;
            }

            return jobs;
        }

        public void RaiseChanged(Guid? libraryId = null, string message = "test")
        {
            this.Changes.Add(new LibraryChangedEventArgs { LibraryId = libraryId, Message = message });
            this.Changed?.Invoke(this, this.Changes[this.Changes.Count - 1]);
        }

        public DateTime? NextScanUtc(Guid libraryId) => null;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void ScanNow(Guid libraryId) => this.Calls.Add("ScanNow:" + libraryId);

        public IReadOnlyList<string> SaveLibrary(LibraryDefinition definition)
        {
            this.Calls.Add("SaveLibrary:" + definition.Name);
            this.Libraries.RemoveAll(l => l.Id == definition.Id);
            this.Libraries.Add(definition);
            return null;
        }

        public bool RemoveLibrary(Guid libraryId)
        {
            this.Calls.Add("RemoveLibrary:" + libraryId);
            return this.Libraries.RemoveAll(l => l.Id == libraryId) > 0;
        }

        public IReadOnlyList<LibraryJob> GetJobs(Guid libraryId) => this.Jobs.TryGetValue(libraryId, out List<LibraryJob> jobs) ? jobs.ToList() : new List<LibraryJob>();

        public void RetryJob(Guid libraryId, string jobId) => this.Calls.Add("RetryJob:" + libraryId + ":" + jobId);

        public void ReplaceAnyway(Guid libraryId, string jobId) => this.Calls.Add("ReplaceAnyway:" + libraryId + ":" + jobId);

        public void DiscardOutput(Guid libraryId, string jobId) => this.Calls.Add("DiscardOutput:" + libraryId + ":" + jobId);

        public void CleanBackupsNow(Guid libraryId) => this.Calls.Add("CleanBackupsNow:" + libraryId);

        public string DeleteAllOutcome { get; set; } = "Deleted 0 backups (0.0 GB).";

        public string DeleteAllBackups(Guid libraryId)
        {
            this.Calls.Add("DeleteAllBackups:" + libraryId);
            return this.DeleteAllOutcome;
        }

        public int CountByState(Guid libraryId, JobState state) => this.GetJobs(libraryId).Count(j => j.State == state);

        public void Dispose()
        {
        }
    }
}
