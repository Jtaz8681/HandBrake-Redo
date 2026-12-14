namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.ViewModels;

    using Xunit;

    /// <summary>
    /// The monitor window's rows and switches (no window manager or error service needed). RUN-UNVERIFIED in Docker: the
    /// project compiles on Linux but WPF tests only execute on Windows.
    /// </summary>
    public class LibraryMonitorViewModelTests
    {
        private static LibraryJob Job(FakeLibraryMonitorService monitor, LibraryDefinition library, string name, JobState state)
        {
            LibraryJob job = new LibraryJournal(library.Id).Add(new ScannedFile(@"Z:\L\" + name, name, 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = state;
            monitor.JobsOf(library).Add(job);
            return job;
        }

        [Fact]
        public void Row_Depth_Text_Follows_MaxDepth()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies", PresetName = "Fast 1080p30", MaxDepth = -1 };
            LibraryRow row = new LibraryRow(library, 0, 0, 0, 0, 0);
            Assert.Equal("Unlimited", row.Depth);
            Assert.Equal("Movies", row.Name);
            Assert.Equal(@"Z:\Movies", row.FolderPath);
            Assert.Equal("Fast 1080p30", row.Preset);
            Assert.True(row.Enabled);

            library.MaxDepth = 0;
            Assert.Equal("Root only", row.Depth);
            library.MaxDepth = 2;
            Assert.Equal("2", row.Depth);
        }

        [Fact]
        public void Rows_Follow_The_Service_Libraries_And_Count_Every_State()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            LibraryDefinition movies = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies" };
            LibraryDefinition series = new LibraryDefinition { Name = "Series", RootPath = @"Z:\Series", Enabled = false };
            monitor.Libraries.Add(movies);
            monitor.Libraries.Add(series);
            Job(monitor, movies, "a.mkv", JobState.Discovered);
            Job(monitor, movies, "b.mkv", JobState.Queued);
            Job(monitor, movies, "c.mkv", JobState.Verifying);
            Job(monitor, movies, "d.mkv", JobState.Replacing);
            Job(monitor, movies, "e.mkv", JobState.AwaitingBackupSpace);
            Job(monitor, movies, "f.mkv", JobState.Completed);
            Job(monitor, movies, "g.mkv", JobState.Completed);
            Job(monitor, movies, "h.mkv", JobState.Failed);
            Job(monitor, movies, "i.mkv", JobState.Review);
            Job(monitor, movies, "j.mkv", JobState.Skipped);
            Job(monitor, series, "s01.mkv", JobState.Skipped);

            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, null);

            Assert.Equal("Library Monitor", vm.Title);
            Assert.Equal(2, vm.Libraries.Count);
            LibraryRow row = vm.Libraries.Single(r => r.Name == "Movies");
            Assert.Equal(2, row.Waiting);                                   // Discovered + Queued
            Assert.Equal(3, row.Active);                                    // Verifying + Replacing + AwaitingBackupSpace
            Assert.Equal(2, row.Done);
            Assert.Equal(2, row.Attention);                                 // Failed + Review
            Assert.Equal(1, row.Skipped);
            LibraryRow seriesRow = vm.Libraries.Single(r => r.Name == "Series");
            Assert.False(seriesRow.Enabled);
            Assert.Equal(1, seriesRow.Skipped);
            Assert.False(vm.HasSelectedLibrary);
            Assert.Equal("Monitoring", vm.StatusText);
            Assert.True(vm.IsRunning);
        }

        [Fact]
        public void Refresh_Keeps_Row_Identity_And_Selection_And_Follows_Removal()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            LibraryDefinition movies = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies" };
            monitor.Libraries.Add(movies);
            Job(monitor, movies, "a.mkv", JobState.Discovered);
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, null);
            LibraryRow row = Assert.Single(vm.Libraries);
            vm.SelectedLibrary = row;
            Assert.True(vm.HasSelectedLibrary);

            LibraryDefinition renamed = new LibraryDefinition { Id = movies.Id, Name = "Films", RootPath = @"Z:\Movies" };
            monitor.Libraries[0] = renamed;                                 // SaveLibrary replaces the definition object
            Job(monitor, movies, "b.mkv", JobState.Queued);

            vm.RefreshRows();

            LibraryRow updated = Assert.Single(vm.Libraries);
            Assert.Same(row, updated);                                      // never re-created: the selection survives
            Assert.Same(row, vm.SelectedLibrary);
            Assert.Equal("Films", updated.Name);
            Assert.Equal(2, updated.Waiting);

            monitor.Libraries.Clear();                                      // RemoveLibrary
            vm.RefreshRows();
            Assert.Empty(vm.Libraries);
            Assert.Null(vm.SelectedLibrary);
            Assert.False(vm.HasSelectedLibrary);
        }

        [Fact]
        public void Switches_And_Budget_Write_Through_To_The_Service()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, null);
            Assert.False(vm.MonitoringEnabled);
            Assert.False(vm.BackupSpaceBlocked);
            Assert.Equal("Backups: 0 GB", vm.BackupUsageText);

            vm.MonitoringEnabled = true;
            vm.DryRun = true;
            vm.StartWithWindows = true;
            vm.BackupLimitGb = 20;
            vm.DefaultBackupRootPath = @"Z:\Backups";

            Assert.True(monitor.IsEnabled);
            Assert.True(monitor.IsDryRun);
            Assert.True(monitor.StartWithWindows);
            Assert.Equal(20, monitor.BackupLimitGb);
            Assert.Equal(@"Z:\Backups", monitor.DefaultBackupRootPath);
            Assert.Equal(20, vm.BackupLimitGb);

            monitor.BackupSpaceBlocked = true;                              // the service raised Changed; the view model re-reads
            Assert.True(vm.BackupSpaceBlocked);
        }

        /// <summary>
        /// Round 2 anomaly 3: "Delete all backups" gave no feedback when nothing could be deleted (the backups belonged to a
        /// removed library). The service's outcome text is shown in a message box after the confirmation.
        /// </summary>
        [Fact]
        public void Delete_All_Backups_Shows_The_Outcome_The_Service_Reports()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            FakeErrorService errors = new FakeErrorService();
            LibraryDefinition library = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies" };
            monitor.Libraries.Add(library);
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, errors);
            vm.SelectedLibrary = vm.Libraries.Single();
            monitor.DeleteAllOutcome = "Deleted 0 backups (0.0 GB). 4 other files (3.1 GB) in the backup folder are not recorded in this library's journal; remove them in Explorer to free that space (this command never deletes them).";

            vm.DeleteAllBackups();

            Assert.Contains("DeleteAllBackups:" + library.Id, monitor.Calls);
            Assert.Equal(2, errors.Messages.Count);                           // the confirmation, then the outcome
            Assert.StartsWith("Delete all backups: Delete every backup", errors.Messages[0]);
            Assert.Equal("Delete all backups: " + monitor.DeleteAllOutcome, errors.LastMessage);
        }

        [Fact]
        public void Delete_All_Backups_Cancelled_Neither_Deletes_Nor_Reports()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            FakeErrorService errors = new FakeErrorService { Answer = System.Windows.MessageBoxResult.No };
            LibraryDefinition library = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies" };
            monitor.Libraries.Add(library);
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, errors);
            vm.SelectedLibrary = vm.Libraries.Single();

            vm.DeleteAllBackups();

            Assert.DoesNotContain(monitor.Calls, c => c.StartsWith("DeleteAllBackups:"));
            Assert.Single(errors.Messages);
        }

        /// <summary>
        /// Round 2 anomaly 4: the Limit box committed only on focus loss and silently ignored "3.5". It now commits on every
        /// change (empty = 0), and a text that is not a whole number is flagged visibly while the setting keeps its value.
        /// </summary>
        [Fact]
        public void Limit_Box_Commits_On_Every_Change_And_Flags_A_Non_Integer_Visibly()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, null);
            Assert.Equal("0", vm.BackupLimitText);
            Assert.False(vm.BackupLimitInvalid);

            vm.BackupLimitText = "4";
            Assert.Equal(4, monitor.BackupLimitGb);
            Assert.Equal(4, vm.BackupLimitGb);
            Assert.False(vm.BackupLimitInvalid);

            vm.BackupLimitText = "3.5";                                   // rejected: red border, the limit stays 4
            Assert.True(vm.BackupLimitInvalid);
            Assert.Equal(4, monitor.BackupLimitGb);
            Assert.Equal("4", vm.BackupLimitText);                        // the committed value, not what was typed

            vm.BackupLimitText = "-1";
            Assert.True(vm.BackupLimitInvalid);
            vm.BackupLimitText = "1e3";
            Assert.True(vm.BackupLimitInvalid);
            vm.BackupLimitText = "four";
            Assert.True(vm.BackupLimitInvalid);
            Assert.Equal(4, monitor.BackupLimitGb);

            vm.BackupLimitText = "007";                                   // digits only, leading zeros: still a whole number
            Assert.False(vm.BackupLimitInvalid);
            Assert.Equal(7, monitor.BackupLimitGb);

            vm.BackupLimitText = " 12 ";                                  // surrounding whitespace is tolerated
            Assert.Equal(12, monitor.BackupLimitGb);
            Assert.False(vm.BackupLimitInvalid);

            vm.BackupLimitText = string.Empty;                            // empty = unlimited
            Assert.Equal(0, monitor.BackupLimitGb);
            Assert.False(vm.BackupLimitInvalid);
            vm.BackupLimitText = null;
            Assert.Equal(0, monitor.BackupLimitGb);

            vm.BackupLimitText = "x";
            vm.BackupLimitText = string.Empty;                            // clearing a rejected text clears the flag too
            Assert.False(vm.BackupLimitInvalid);
        }

        /// <summary>The box must not be re-written on every keystroke; it is refreshed when it loses focus (RefreshBackupLimitText).</summary>
        [Fact]
        public void Limit_Text_Is_Not_Echoed_Back_While_Typed_But_Refreshed_On_Focus_Loss()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            LibraryMonitorViewModel vm = new LibraryMonitorViewModel(monitor, null, null, null);
            List<string> raised = new List<string>();
            vm.PropertyChanged += (s, e) => raised.Add(e.PropertyName);

            vm.BackupLimitText = "2";
            Assert.DoesNotContain(nameof(vm.BackupLimitText), raised);   // never echoed back while the box is edited
            Assert.Contains(nameof(vm.BackupLimitGb), raised);           // the committed value and the usage text are announced
            Assert.Contains(nameof(vm.BackupUsageText), raised);

            raised.Clear();
            vm.BackupLimitText = "2.5";
            Assert.Equal(new[] { nameof(vm.BackupLimitInvalid) }, raised);

            raised.Clear();
            vm.RefreshBackupLimitText();
            Assert.Equal(new[] { nameof(vm.BackupLimitText) }, raised);
        }
    }
}
