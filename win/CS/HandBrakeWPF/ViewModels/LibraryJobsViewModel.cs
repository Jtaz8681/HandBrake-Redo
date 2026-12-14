// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryJobsViewModel.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The per-file view of one library: every job's state and message, and the manual actions a human needs.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.ViewModels
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Windows;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Library.Interfaces;
    using HandBrakeWPF.ViewModels.Interfaces;

    /// <summary>
    /// One file of the library as the jobs window shows it. A display wrapper: the journal job itself is not bound
    /// directly (it does not notify), every refresh re-creates the rows.
    /// </summary>
    public sealed class LibraryJobRow
    {
        public LibraryJobRow(LibraryJob job)
        {
            this.Job = job;
        }

        public LibraryJob Job { get; }

        public string Id => this.Job.Id;

        /// <summary>The path relative to the watched folder (the full path when the journal has no relative path).</summary>
        public string RelativePath => string.IsNullOrEmpty(this.Job.RelativePath) ? this.Job.SourcePath : this.Job.RelativePath;

        /// <summary>
        /// The File column: the file name (round 2 anomaly 10: the relative path of a deep file was cut off). The
        /// relative path is the cell's tooltip; two files with the same name are told apart by it.
        /// </summary>
        public string DisplayPath
        {
            get
            {
                string path = this.RelativePath;
                if (string.IsNullOrEmpty(path))
                {
                    return string.Empty;
                }

                int separator = path.LastIndexOfAny(new[] { '/', '\\' });
                return separator < 0 || separator == path.Length - 1 ? path : path.Substring(separator + 1);
            }
        }

        public string State
        {
            get
            {
                switch (this.Job.State)
                {
                    case JobState.Discovered:
                        return "Discovered";
                    case JobState.Queued:
                        return "Queued";
                    case JobState.Verifying:
                        return "Verifying";
                    case JobState.Replacing:
                        return "Replacing";
                    case JobState.Completed:
                        return "Completed";
                    case JobState.Skipped:
                        return "Skipped";
                    case JobState.Failed:
                        return "Failed";
                    case JobState.Review:
                        return "Needs review";
                    case JobState.AwaitingBackupSpace:
                        return "Waiting for backup space";
                    default:
                        return this.Job.State.ToString();
                }
            }
        }

        /// <summary>True for the states a human must act on (the "Needs attention" filter).</summary>
        public bool NeedsAttention => this.Job.State == JobState.Failed || this.Job.State == JobState.Review;

        public string SizeMb => this.Job.SourceSize <= 0 ? string.Empty : Math.Round(this.Job.SourceSize / 1024.0 / 1024.0, 1).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        public string Message => this.Job.StatusMessage;

        public string Completed => this.Job.CompletedUtc.HasValue ? this.Job.CompletedUtc.Value.ToLocalTime().ToString("g") : string.Empty;

        public bool HasTemp => !string.IsNullOrEmpty(this.Job.TempOutputPath);

        /// <summary>Retry re-discovers the file (the original is untouched): for failed and reviewed jobs.</summary>
        public bool CanRetry => this.Job.State == JobState.Failed || this.Job.State == JobState.Review;

        /// <summary>The service's own precondition: a reviewed job with a verified output still on disk.</summary>
        public bool CanReplaceAnyway => this.Job.State == JobState.Review && this.Job.OutputSize > 0 && this.HasTemp;

        /// <summary>Discard deletes our temporary output and closes the job: the service's own rule, so the button and the service agree.</summary>
        public bool CanDiscard => QueueHandoffRules.CanDiscardOutput(this.Job);

        public string HistoryText => string.Join(Environment.NewLine, this.Job.History.Select(h => h.TimestampUtc.ToLocalTime().ToString("g") + "  " + StateName(h.State) + "  " + h.Message));

        private static string StateName(JobState state)
        {
            return state == JobState.Review ? "Needs review" : state.ToString();
        }
    }

    /// <summary>
    /// The Library Jobs View Model
    /// </summary>
    public sealed class LibraryJobsViewModel : ViewModelBase, ILibraryJobsViewModel
    {
        public const string FilterAll = "All";
        public const string FilterAttention = "Needs attention";
        public const string FilterWaiting = "Waiting";
        public const string FilterCompleted = "Completed";
        public const string FilterSkipped = "Skipped";

        private const int MaxRows = 2000;

        private readonly ILibraryMonitorService monitor;
        private readonly IErrorService errorService;
        private string filter = FilterAll;
        private LibraryJobRow selectedJob;

        public LibraryJobsViewModel(ILibraryMonitorService monitor, LibraryDefinition library, IErrorService errorService)
        {
            this.monitor = monitor;
            this.Library = library;
            this.errorService = errorService;
            this.Title = library.Name + " - files";
            this.Jobs = new ObservableCollection<LibraryJobRow>();
            this.Filters = new ObservableCollection<string> { FilterAll, FilterAttention, FilterWaiting, FilterCompleted, FilterSkipped };
            this.Refresh();
        }

        public LibraryDefinition Library { get; }

        public ObservableCollection<LibraryJobRow> Jobs { get; }

        public ObservableCollection<string> Filters { get; }

        public LibraryJobRow SelectedJob
        {
            get => this.selectedJob;
            set
            {
                if (ReferenceEquals(value, this.selectedJob))
                {
                    return;
                }

                this.selectedJob = value;
                this.NotifyOfPropertyChange(() => this.SelectedJob);
                this.NotifyOfPropertyChange(() => this.HasSelectedJob);
            }
        }

        public bool HasSelectedJob => this.selectedJob != null;

        public string Filter
        {
            get => this.filter;
            set
            {
                string selected = value ?? FilterAll;
                if (string.Equals(selected, this.filter, StringComparison.Ordinal))
                {
                    return;
                }

                this.filter = selected;
                this.NotifyOfPropertyChange(() => this.Filter);
                this.Refresh();
            }
        }

        public string CountText => this.Jobs.Count + (this.Jobs.Count == 1 ? " file" : " files") + (this.filter == FilterAll ? string.Empty : " (" + this.filter + ")");

        /// <summary>Called by the window manager before the window is shown.</summary>
        public override void Activate()
        {
            this.monitor.Changed += this.OnMonitorChanged;
            this.Refresh();
        }

        /// <summary>Called by the window manager when the window closes: the singleton service must not keep this view model alive.</summary>
        public override void Deactivate()
        {
            this.monitor.Changed -= this.OnMonitorChanged;
        }

        private void OnMonitorChanged(object sender, LibraryChangedEventArgs e)
        {
            // Only this library's changes matter here. Raised on pool threads by the scan cycles as well as on the UI
            // thread: the bound collection may only change on the UI thread, and the scan thread must never wait for it.
            if (e.LibraryId.HasValue && e.LibraryId.Value != this.Library.Id)
            {
                return;
            }

            Application application = Application.Current;
            if (application == null)
            {
                return; // shutting down
            }

            application.Dispatcher.BeginInvoke(new Action(this.Refresh));
        }

        /// <summary>The filtered snapshot of the library's jobs, newest first. Re-creates the rows; the selection is kept by job id.</summary>
        public void Refresh()
        {
            string selectedId = this.selectedJob?.Id;
            IEnumerable<LibraryJob> rows = this.monitor.GetJobs(this.Library.Id);
            if (this.filter == FilterAttention)
            {
                rows = rows.Where(j => j.State == JobState.Failed || j.State == JobState.Review);
            }
            else if (this.filter == FilterWaiting)
            {
                rows = rows.Where(j => j.State == JobState.Discovered || j.State == JobState.Queued);
            }
            else if (this.filter == FilterCompleted)
            {
                rows = rows.Where(j => j.State == JobState.Completed);
            }
            else if (this.filter == FilterSkipped)
            {
                rows = rows.Where(j => j.State == JobState.Skipped);
            }

            List<LibraryJobRow> fresh = rows.Take(MaxRows).Select(j => new LibraryJobRow(j)).ToList();
            this.Jobs.Clear();
            foreach (LibraryJobRow row in fresh)
            {
                this.Jobs.Add(row);
            }

            this.selectedJob = fresh.FirstOrDefault(r => string.Equals(r.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            this.NotifyOfPropertyChange(() => this.SelectedJob);
            this.NotifyOfPropertyChange(() => this.HasSelectedJob);
            this.NotifyOfPropertyChange(() => this.CountText);
        }

        // ---------------------------------------------------------------- manual actions (RelayCommand targets). The service re-checks every precondition.

        public void Retry()
        {
            if (this.selectedJob != null)
            {
                this.monitor.RetryJob(this.Library.Id, this.selectedJob.Id);
            }
        }

        public void ReplaceAnyway()
        {
            LibraryJobRow row = this.selectedJob;
            if (row == null)
            {
                return;
            }

            MessageBoxResult answer = this.errorService.ShowMessageBox(
                "Replace the original with the kept output anyway?" + Environment.NewLine + Environment.NewLine + row.RelativePath + Environment.NewLine + row.Message + Environment.NewLine + Environment.NewLine + "The original is still moved to the backup folder first.",
                "Replace anyway",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
            {
                this.monitor.ReplaceAnyway(this.Library.Id, row.Id);
            }
        }

        public void DiscardOutput()
        {
            LibraryJobRow row = this.selectedJob;
            if (row == null)
            {
                return;
            }

            MessageBoxResult answer = this.errorService.ShowMessageBox(
                "Delete the temporary output of " + row.RelativePath + " and close the job? The original is untouched.",
                "Discard output",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                this.monitor.DiscardOutput(this.Library.Id, row.Id);
            }
        }

        public void CleanBackups() => this.monitor.CleanBackupsNow(this.Library.Id);

        public void DeleteAllBackups()
        {
            MessageBoxResult answer = this.errorService.ShowMessageBox(
                "Delete every backup of verified conversions for '" + this.Library.Name + "' now?" + Environment.NewLine + "Backups that are the only remaining copy of a file are always kept.",
                "Delete all backups",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
            {
                // The service names what it deleted, what it kept and why, and what else fills the backup folder: the
                // backups of a removed library are not this library's to delete, and the user must hear that here.
                string outcome = this.monitor.DeleteAllBackups(this.Library.Id);
                if (!string.IsNullOrEmpty(outcome))
                {
                    this.errorService.ShowMessageBox(outcome, "Delete all backups", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }

        public void OpenSourceFolder()
        {
            LibraryJobRow row = this.selectedJob;
            if (row != null && !string.IsNullOrEmpty(row.Job.SourcePath) && File.Exists(row.Job.SourcePath))
            {
                this.OpenExplorer("/select,\"" + row.Job.SourcePath + "\"");
            }
        }

        public void OpenBackup()
        {
            LibraryJobRow row = this.selectedJob;
            if (row != null && !string.IsNullOrEmpty(row.Job.BackupPath) && File.Exists(row.Job.BackupPath))
            {
                this.OpenExplorer("/select,\"" + row.Job.BackupPath + "\"");
            }
        }

        public void ShowHistory()
        {
            LibraryJobRow row = this.selectedJob;
            if (row == null)
            {
                return;
            }

            string text = row.HistoryText.Length == 0 ? "(no history recorded)" : row.HistoryText;
            this.errorService.ShowMessageBox(text, Path.GetFileName(row.Job.SourcePath), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OpenExplorer(string arguments)
        {
            try
            {
                Process.Start("explorer.exe", arguments);
            }
            catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
            {
                this.errorService.ShowMessageBox("The folder could not be opened: " + e.Message, this.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
