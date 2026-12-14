// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryMonitorViewModel.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The Library Monitor View Model: the libraries, their counts, the master switches and the backup budget.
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
    using System.Windows.Media;

    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Library.Interfaces;
    using HandBrakeWPF.Services.Presets.Interfaces;
    using HandBrakeWPF.Utilities.FileDialogs;
    using HandBrakeWPF.ViewModels.Interfaces;
    using HandBrakeWPF.Views;

    /// <summary>
    /// One library in the monitor window's list. Updated in place (never re-created on a refresh) so the user's selection
    /// survives the refreshes that follow every scan.
    /// </summary>
    public sealed class LibraryRow : PropertyChangedBase
    {
        public LibraryRow(LibraryDefinition definition, int waiting, int active, int done, int attention, int skipped)
        {
            this.Definition = definition;
            this.Waiting = waiting;
            this.Active = active;
            this.Done = done;
            this.Attention = attention;
            this.Skipped = skipped;
        }

        public LibraryDefinition Definition { get; private set; }

        public string Name => this.Definition.Name;

        public string FolderPath => this.Definition.RootPath;

        public string Depth => this.Definition.MaxDepth < 0 ? "Unlimited" : this.Definition.MaxDepth == 0 ? "Root only" : this.Definition.MaxDepth.ToString();

        public string Preset => this.Definition.PresetName;

        public bool Enabled => this.Definition.Enabled;

        /// <summary>Seen by the scanner or waiting in the pool / encode queue (Discovered + Queued).</summary>
        public int Waiting { get; private set; }

        /// <summary>Encode done, being verified, replaced or held for backup space.</summary>
        public int Active { get; private set; }

        public int Done { get; private set; }

        /// <summary>Failed + Review: a human must look.</summary>
        public int Attention { get; private set; }

        public int Skipped { get; private set; }

        public void Update(LibraryDefinition definition, int waiting, int active, int done, int attention, int skipped)
        {
            this.Definition = definition;
            this.Waiting = waiting;
            this.Active = active;
            this.Done = done;
            this.Attention = attention;
            this.Skipped = skipped;

            // LibraryDefinition itself does not notify, so every derived column is refreshed here.
            foreach (string property in new[] { nameof(this.Definition), nameof(this.Name), nameof(this.FolderPath), nameof(this.Depth), nameof(this.Preset), nameof(this.Enabled), nameof(this.Waiting), nameof(this.Active), nameof(this.Done), nameof(this.Attention), nameof(this.Skipped) })
            {
                this.OnPropertyChanged(property);
            }
        }
    }

    /// <summary>
    /// The Library Monitor View Model
    /// </summary>
    public sealed class LibraryMonitorViewModel : ViewModelBase, ILibraryMonitorViewModel
    {
        private readonly ILibraryMonitorService monitor;
        private readonly IPresetService presets;
        private readonly IWindowManager windowManager;
        private readonly IErrorService errorService;
        private LibraryRow selectedLibrary;

        public LibraryMonitorViewModel(ILibraryMonitorService monitor, IPresetService presets, IWindowManager windowManager, IErrorService errorService)
        {
            this.monitor = monitor;
            this.presets = presets;
            this.windowManager = windowManager;
            this.errorService = errorService;
            this.Title = "Library Monitor";
            this.Libraries = new ObservableCollection<LibraryRow>();
            this.RefreshRows();
        }

        public ObservableCollection<LibraryRow> Libraries { get; }

        public LibraryRow SelectedLibrary
        {
            get => this.selectedLibrary;
            set
            {
                if (ReferenceEquals(value, this.selectedLibrary))
                {
                    return;
                }

                this.selectedLibrary = value;
                this.NotifyOfPropertyChange(() => this.SelectedLibrary);
                this.NotifyOfPropertyChange(() => this.HasSelectedLibrary);
            }
        }

        public bool HasSelectedLibrary => this.selectedLibrary != null;

        // ---------------------------------------------------------------- master switches (persisted by the service)

        public bool MonitoringEnabled
        {
            get => this.monitor.IsEnabled;
            set
            {
                if (value == this.monitor.IsEnabled)
                {
                    return;
                }

                this.monitor.IsEnabled = value;
                this.NotifyOfPropertyChange(() => this.MonitoringEnabled);
                this.NotifyOfPropertyChange(() => this.StatusText);
            }
        }

        public bool DryRun
        {
            get => this.monitor.IsDryRun;
            set
            {
                if (value == this.monitor.IsDryRun)
                {
                    return;
                }

                this.monitor.IsDryRun = value;
                this.NotifyOfPropertyChange(() => this.DryRun);
                this.NotifyOfPropertyChange(() => this.StatusText);
            }
        }

        public bool StartWithWindows
        {
            get => this.monitor.StartWithWindows;
            set
            {
                if (value == this.monitor.StartWithWindows)
                {
                    return;
                }

                this.monitor.StartWithWindows = value;
                this.NotifyOfPropertyChange(() => this.StartWithWindows);
            }
        }

        public bool IsRunning => this.monitor.IsRunning;

        public string StatusText => this.monitor.StatusText;

        // ---------------------------------------------------------------- backup budget (invariant 12)

        public bool BackupSpaceBlocked => this.monitor.BackupSpaceBlocked;

        public string BackupUsageText => this.monitor.BackupUsageText;

        /// <summary>Red while conversions are paused at the limit, green otherwise.</summary>
        public Brush BackupUsageBrush => this.monitor.BackupSpaceBlocked
            ? new SolidColorBrush(Color.FromRgb(0xc6, 0x28, 0x28))
            : new SolidColorBrush(Color.FromRgb(0x1a, 0x7f, 0x37));

        public long BackupLimitGb
        {
            get => this.monitor.BackupLimitGb;
            set
            {
                if (value == this.monitor.BackupLimitGb)
                {
                    return;
                }

                this.monitor.BackupLimitGb = value;
                this.NotifyOfBackupState();
            }
        }

        /// <summary>Tooltip of the Limit box while its text is not a whole number of gigabytes (an instance property so the view can bind it).</summary>
        public string BackupLimitInvalidToolTip { get; } = "Whole gigabytes only (0 = unlimited). The limit keeps its previous value until this is a whole number.";   // property, not const: WPF bindings cannot resolve fields

        /// <summary>
        /// The Limit (GB) box as text (display only: OneWay). The box is committed explicitly by the view on focus loss
        /// or Enter through <see cref="TryCommitBackupLimitText"/> — a TwoWay binding fought that: a PropertyChanged-triggered
        /// update re-read the committed value after every keystroke (turning "3.5" into 35 GB), and a LostFocus-triggered
        /// update re-transferred the source text over what the user had typed.
        /// </summary>
        public string BackupLimitText => this.monitor.BackupLimitGb.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Commits the text of the Limit box. An empty text means 0 = unlimited, a whole number is the limit (canonical text
        /// returned). Anything else (3.5, -1, text) is rejected visibly (<see cref="BackupLimitInvalid"/>: red border and
        /// tooltip), the setting keeps its value and the box keeps what was typed so the user can correct it.
        /// </summary>
        /// <returns>True when the text was committed; false when it was rejected.</returns>
        public bool TryCommitBackupLimitText(string text, out string canonicalText)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                this.BackupLimitInvalid = false;
                this.BackupLimitGb = 0;
                canonicalText = this.BackupLimitText;
                this.NotifyOfPropertyChange(() => this.BackupLimitText);   // echo the canonical text ("007" -> "7")
                return true;
            }

            if (long.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long gigabytes))
            {
                this.BackupLimitInvalid = false;
                this.BackupLimitGb = gigabytes;
                canonicalText = this.BackupLimitText;
                this.NotifyOfPropertyChange(() => this.BackupLimitText);   // echo the canonical text ("007" -> "7")
                return true;
            }

            this.BackupLimitInvalid = true;
            canonicalText = this.BackupLimitText;
            return false;
        }

        private bool backupLimitInvalid;

        /// <summary>True while the Limit box holds something that is not a whole number of gigabytes.</summary>
        public bool BackupLimitInvalid
        {
            get => this.backupLimitInvalid;
            private set
            {
                if (value == this.backupLimitInvalid)
                {
                    return;
                }

                this.backupLimitInvalid = value;
                this.NotifyOfPropertyChange(() => this.BackupLimitInvalid);
            }
        }

        public string DefaultBackupRootPath
        {
            get => this.monitor.DefaultBackupRootPath;
            set
            {
                if (string.Equals(value ?? string.Empty, this.monitor.DefaultBackupRootPath ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                this.monitor.DefaultBackupRootPath = value;
                this.NotifyOfBackupState();
            }
        }

        public void BrowseDefaultBackup()
        {
            FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Select the default backup folder", SelectedPath = this.DefaultBackupRootPath };
            bool? result = dialog.ShowDialog();
            if (result == true && !string.IsNullOrEmpty(dialog.SelectedPath))
            {
                this.DefaultBackupRootPath = dialog.SelectedPath;
            }
        }

        private void NotifyOfBackupState()
        {
            this.NotifyOfPropertyChange(() => this.BackupLimitGb);
            this.NotifyOfPropertyChange(() => this.DefaultBackupRootPath);
            this.NotifyOfPropertyChange(() => this.BackupUsageText);
            this.NotifyOfPropertyChange(() => this.BackupSpaceBlocked);
            this.NotifyOfPropertyChange(() => this.BackupUsageBrush);
            this.NotifyOfPropertyChange(() => this.StatusText);
        }

        // ---------------------------------------------------------------- lifecycle: follow the service while the window is open

        /// <summary>Called by the window manager before the window is shown.</summary>
        public override void Activate()
        {
            this.monitor.Changed += this.OnMonitorChanged;
            this.RefreshRows();
        }

        /// <summary>Called by the window manager when the window closes: the singleton service must not keep this view model alive.</summary>
        public override void Deactivate()
        {
            this.monitor.Changed -= this.OnMonitorChanged;
        }

        private void OnMonitorChanged(object sender, LibraryChangedEventArgs e)
        {
            // Raised on pool threads by the scan cycles as well as on the UI thread. The collections below are bound to
            // the window, so they may only change on the UI thread, and the scan thread must never wait for the UI.
            Application application = Application.Current;
            if (application == null)
            {
                return; // shutting down
            }

            application.Dispatcher.BeginInvoke(new Action(this.RefreshRows));
        }

        /// <summary>Rebuilds the rows in place: an existing row keeps its identity, so the selected library stays selected.</summary>
        public void RefreshRows()
        {
            Dictionary<Guid, LibraryRow> existing = this.Libraries.ToDictionary(r => r.Definition.Id);
            HashSet<Guid> seen = new HashSet<Guid>();
            foreach (LibraryDefinition definition in this.monitor.Libraries)
            {
                seen.Add(definition.Id);
                this.Counts(definition.Id, out int waiting, out int active, out int done, out int attention, out int skipped);
                if (existing.TryGetValue(definition.Id, out LibraryRow row))
                {
                    row.Update(definition, waiting, active, done, attention, skipped);
                }
                else
                {
                    this.Libraries.Add(new LibraryRow(definition, waiting, active, done, attention, skipped));
                }
            }

            for (int i = this.Libraries.Count - 1; i >= 0; i--)
            {
                if (!seen.Contains(this.Libraries[i].Definition.Id))
                {
                    if (ReferenceEquals(this.Libraries[i], this.selectedLibrary))
                    {
                        // Its library is gone from the service: Edit / Remove / Scan now / Files must not act on it, so the
                        // selection goes before the row does. The grid's SelectedItem binding alone is not enough: this
                        // runs before any view is attached (Activate) and without one in tests.
                        this.SelectedLibrary = null;
                    }

                    this.Libraries.RemoveAt(i);
                }
            }

            this.NotifyOfPropertyChange(() => this.MonitoringEnabled);
            this.NotifyOfPropertyChange(() => this.DryRun);
            this.NotifyOfPropertyChange(() => this.StartWithWindows);
            this.NotifyOfPropertyChange(() => this.IsRunning);
            this.NotifyOfBackupState();
        }

        private void Counts(Guid libraryId, out int waiting, out int active, out int done, out int attention, out int skipped)
        {
            waiting = this.monitor.CountByState(libraryId, JobState.Discovered) + this.monitor.CountByState(libraryId, JobState.Queued);
            active = this.monitor.CountByState(libraryId, JobState.Verifying)
                     + this.monitor.CountByState(libraryId, JobState.Replacing)
                     + this.monitor.CountByState(libraryId, JobState.AwaitingBackupSpace);
            done = this.monitor.CountByState(libraryId, JobState.Completed);
            attention = this.monitor.CountByState(libraryId, JobState.Failed) + this.monitor.CountByState(libraryId, JobState.Review);
            skipped = this.monitor.CountByState(libraryId, JobState.Skipped);
        }

        // ---------------------------------------------------------------- actions (RelayCommand targets)

        public void AddLibrary()
        {
            this.Edit(null);
        }

        public void EditLibrary()
        {
            if (this.selectedLibrary != null)
            {
                this.Edit(this.selectedLibrary.Definition);
            }
        }

        private void Edit(LibraryDefinition existing)
        {
            LibraryEditViewModel editor = new LibraryEditViewModel(this.presets, this.monitor, existing);
            bool? result = this.windowManager.ShowDialog<LibraryEditView>(editor);
            if (result != true)
            {
                return;
            }

            // The dialog validated the definition itself; what is left are the checks against the other libraries.
            IReadOnlyList<string> errors = this.monitor.SaveLibrary(editor.Definition);
            if (errors != null && errors.Count > 0)
            {
                this.errorService.ShowMessageBox(string.Join(Environment.NewLine, errors), "Library not saved", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        public void RemoveLibrary()
        {
            if (this.selectedLibrary == null)
            {
                return;
            }

            LibraryDefinition definition = this.selectedLibrary.Definition;
            MessageBoxResult answer = this.errorService.ShowMessageBox(
                "Remove the library '" + definition.Name + "' from the monitor?" + Environment.NewLine + "Its files, journal and backups are not touched.",
                "Remove library",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                this.monitor.RemoveLibrary(definition.Id);
            }
        }

        public void ScanNow()
        {
            if (this.selectedLibrary != null)
            {
                this.monitor.ScanNow(this.selectedLibrary.Definition.Id);
            }
        }

        public void OpenJobs()
        {
            LibraryRow row = this.selectedLibrary;
            if (row == null)
            {
                return;
            }

            LibraryJobsViewModel jobs = new LibraryJobsViewModel(this.monitor, row.Definition, this.errorService);

            // The window manager shows one window per view type: when a jobs window is already open for another library,
            // point that window at this library instead of silently re-activating the wrong one.
            LibraryJobsView open = Application.Current?.Windows.OfType<LibraryJobsView>().FirstOrDefault();
            if (open != null)
            {
                (open.DataContext as IViewModelBase)?.Deactivate();
                open.DataContext = jobs;
                jobs.Activate();
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }

                open.Activate();
                return;
            }

            this.windowManager.ShowWindow<LibraryJobsView>(jobs);
        }

        public void OpenBackupFolder()
        {
            if (this.selectedLibrary == null || string.IsNullOrEmpty(this.selectedLibrary.Definition.BackupRootPath) || !Directory.Exists(this.selectedLibrary.Definition.BackupRootPath))
            {
                return;
            }

            try
            {
                Process.Start("explorer.exe", "\"" + this.selectedLibrary.Definition.BackupRootPath + "\"");
            }
            catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
            {
                this.errorService.ShowMessageBox("The backup folder could not be opened: " + e.Message, "Library Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        public void DeleteAllBackups()
        {
            if (this.selectedLibrary == null)
            {
                return;
            }

            LibraryDefinition definition = this.selectedLibrary.Definition;
            MessageBoxResult answer = this.errorService.ShowMessageBox(
                "Delete every backup of verified conversions for '" + definition.Name + "' now?" + Environment.NewLine + "Backups that are the only remaining copy of a file are always kept.",
                "Delete all backups",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
            {
                // The service names what it deleted, what it kept and why, and what else fills the backup folder (the
                // backups of a removed library are not this library's to delete): the user must not be left guessing
                // why the limit is still reached after "Delete all backups".
                string outcome = this.monitor.DeleteAllBackups(definition.Id);
                if (!string.IsNullOrEmpty(outcome))
                {
                    this.errorService.ShowMessageBox(outcome, "Delete all backups", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }
    }
}
