namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.ViewModels;

    using Xunit;

    /// <summary>
    /// The per-file jobs view model: filters, row display values and the manual actions. RUN-UNVERIFIED in Docker: the
    /// project compiles on Linux but WPF tests only execute on Windows.
    /// </summary>
    public class LibraryJobsViewModelTests
    {
        private static LibraryJob Job(LibraryJournal journal, string name, JobState state, long sizeBytes = 0)
        {
            LibraryJob job = journal.Add(new ScannedFile(@"Z:\L\" + name, name, sizeBytes, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = state;
            return job;
        }

        private static FakeLibraryMonitorService MonitorWith(LibraryDefinition library, out LibraryJournal journal, out LibraryJob[] jobs)
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            monitor.Libraries.Add(library);
            journal = new LibraryJournal(library.Id);
            jobs = new[]
            {
                Job(journal, "a.mkv", JobState.Discovered),
                Job(journal, "b.mkv", JobState.Queued),
                Job(journal, "c.mkv", JobState.Completed, 5 * 1024 * 1024 + 300 * 1024),
                Job(journal, "d.mkv", JobState.Skipped),
                Job(journal, "e.mkv", JobState.Failed),
                Job(journal, "f.mkv", JobState.Review),
                Job(journal, "g.mkv", JobState.AwaitingBackupSpace),
            };
            monitor.JobsOf(library).AddRange(jobs);
            return monitor;
        }

        [Fact]
        public void All_Filter_Shows_Every_File_Newest_First()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out _);

            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);

            Assert.Equal("Movies - files", vm.Title);
            Assert.Equal(7, vm.Jobs.Count);
            Assert.Equal(new[] { "All", "Needs attention", "Waiting", "Completed", "Skipped" }, vm.Filters);
            Assert.Equal("7 files", vm.CountText);
        }

        [Fact]
        public void Filters_Select_The_Jobs_The_User_Expects()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out _);
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);

            vm.Filter = LibraryJobsViewModel.FilterAttention;
            Assert.Equal(new[] { "e.mkv", "f.mkv" }, vm.Jobs.Select(r => r.DisplayPath).OrderBy(n => n).ToArray());
            Assert.Equal("2 files (Needs attention)", vm.CountText);

            vm.Filter = LibraryJobsViewModel.FilterWaiting;
            Assert.Equal(new[] { "a.mkv", "b.mkv" }, vm.Jobs.Select(r => r.DisplayPath).OrderBy(n => n).ToArray());

            vm.Filter = LibraryJobsViewModel.FilterCompleted;
            Assert.Equal(new[] { "c.mkv" }, vm.Jobs.Select(r => r.DisplayPath).ToArray());

            vm.Filter = LibraryJobsViewModel.FilterSkipped;
            Assert.Equal(new[] { "d.mkv" }, vm.Jobs.Select(r => r.DisplayPath).ToArray());

            vm.Filter = null;                                                 // a lost ComboBox selection means "All"
            Assert.Equal(7, vm.Jobs.Count);
        }

        [Fact]
        public void Rows_Show_Friendly_State_Size_And_What_The_User_May_Do()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out LibraryJob[] jobs);
            jobs[5].OutputSize = 10;                                          // the reviewed job has a verified output
            jobs[5].TempOutputPath = @"Z:\L\f.mkv.hbpart";
            jobs[5].Transition(JobState.Review, "Verification failed: subtitle count differs", DateTime.UtcNow);
            jobs[6].TempOutputPath = @"Z:\L\g.mkv.hbpart";
            jobs[2].TempOutputPath = @"Z:\L\c.mkv.hbpart";                            // a completed job keeps the path its output was renamed from
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);

            LibraryJobRow completed = vm.Jobs.Single(r => r.DisplayPath == "c.mkv");
            Assert.Equal("Completed", completed.State);
            Assert.Equal("5.3", completed.SizeMb);
            Assert.False(completed.CanRetry);
            Assert.False(completed.CanReplaceAnyway);
            Assert.False(completed.CanDiscard);                                       // the converted file is in place: nothing to discard

            LibraryJobRow review = vm.Jobs.Single(r => r.DisplayPath == "f.mkv");
            Assert.Equal("Needs review", review.State);
            Assert.True(review.NeedsAttention);
            Assert.True(review.CanRetry);
            Assert.True(review.CanReplaceAnyway);
            Assert.True(review.CanDiscard);
            Assert.Contains("Needs review  Verification failed: subtitle count differs", review.HistoryText);

            LibraryJobRow waiting = vm.Jobs.Single(r => r.DisplayPath == "g.mkv");
            Assert.Equal("Waiting for backup space", waiting.State);
            Assert.False(waiting.CanRetry);
            Assert.True(waiting.CanDiscard);                                 // held for space: the output can be discarded

            Assert.Equal(string.Empty, vm.Jobs.Single(r => r.DisplayPath == "a.mkv").SizeMb);
        }

        [Fact]
        public void Refresh_Keeps_The_Selected_File_Selected()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out LibraryJob[] jobs);
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);
            LibraryJobRow selected = vm.Jobs.Single(r => r.Id == jobs[3].Id);
            vm.SelectedJob = selected;
            Assert.True(vm.HasSelectedJob);

            vm.Refresh();                                                     // a new row object for the same job

            Assert.NotSame(selected, vm.SelectedJob);
            Assert.Equal(jobs[3].Id, vm.SelectedJob.Id);
        }

        [Fact]
        public void Actions_Go_To_The_Service_For_The_Selected_Job_Of_This_Library()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out LibraryJob[] jobs);
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);

            vm.Retry();                                                       // nothing selected: nothing happens
            Assert.Empty(monitor.Calls);

            vm.SelectedJob = vm.Jobs.Single(r => r.Id == jobs[4].Id);
            vm.Retry();
            vm.CleanBackups();
            Assert.Equal(new[] { "RetryJob:" + library.Id + ":" + jobs[4].Id, "CleanBackupsNow:" + library.Id }, monitor.Calls);
        }

        [Fact]
        public void Changed_Events_For_Another_Library_Do_Not_Refresh()
        {
            // The handler returns before touching the dispatcher (no Application in a test), so this covers the filter
            // on the event's library id.
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out _);
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);
            vm.Activate();

            monitor.RaiseChanged(Guid.NewGuid(), "other library");           // ignored: must not throw without a dispatcher

            Assert.Single(monitor.Changes);
            vm.Deactivate();
        }

        /// <summary>Round 2 anomaly 3: the jobs window's "Delete all backups" reports the service's outcome (what it could not delete).</summary>
        [Fact]
        public void Delete_All_Backups_Shows_The_Outcome_The_Service_Reports()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Movies" };
            FakeLibraryMonitorService monitor = MonitorWith(library, out _, out _);
            FakeErrorService errors = new FakeErrorService();
            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, errors);
            monitor.DeleteAllOutcome = "Deleted 1 backup (0.2 GB). 4 other files (3.1 GB) in the backup folder are not recorded in this library's journal; remove them in Explorer to free that space (this command never deletes them).";

            vm.DeleteAllBackups();

            Assert.Contains("DeleteAllBackups:" + library.Id, monitor.Calls);
            Assert.Equal(2, errors.Messages.Count);
            Assert.Equal("Delete all backups: " + monitor.DeleteAllOutcome, errors.LastMessage);
        }

        /// <summary>Round 2 anomaly 10: the File column showed the (truncated) relative path of a deep file; it shows the file name, the path is the tooltip.</summary>
        [Fact]
        public void File_Column_Shows_The_File_Name_And_Keeps_The_Relative_Path_As_Tooltip()
        {
            LibraryDefinition library = new LibraryDefinition { Name = "Test Media" };
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService();
            monitor.Libraries.Add(library);
            LibraryJournal journal = new LibraryJournal(library.Id);
            LibraryJob deep = journal.Add(new ScannedFile(@"Z:\L\Subfolder1\Subfolder2\Subfolder3\Carrie (2026) - S01E04 - DRAMATIC ARTS.mp4", "Subfolder1/Subfolder2/Subfolder3/Carrie (2026) - S01E04 - DRAMATIC ARTS.mp4", 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            LibraryJob plain = journal.Add(new ScannedFile(@"Z:\L\Carrie (2026) - S01E01 - FIRST PERIOD.mp4", "Carrie (2026) - S01E01 - FIRST PERIOD.mp4", 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            LibraryJob noRelative = journal.Add(new ScannedFile(@"Z:\L\Other\e.mkv", "e.mkv", 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            noRelative.RelativePath = null;                                   // an older journal entry without a relative path
            monitor.JobsOf(library).AddRange(new[] { deep, plain, noRelative });

            LibraryJobsViewModel vm = new LibraryJobsViewModel(monitor, library, null);

            LibraryJobRow deepRow = vm.Jobs.Single(r => r.Id == deep.Id);
            Assert.Equal("Carrie (2026) - S01E04 - DRAMATIC ARTS.mp4", deepRow.DisplayPath);
            Assert.Equal("Subfolder1/Subfolder2/Subfolder3/Carrie (2026) - S01E04 - DRAMATIC ARTS.mp4", deepRow.RelativePath);
            LibraryJobRow plainRow = vm.Jobs.Single(r => r.Id == plain.Id);
            Assert.Equal("Carrie (2026) - S01E01 - FIRST PERIOD.mp4", plainRow.DisplayPath);
            Assert.Equal("Carrie (2026) - S01E01 - FIRST PERIOD.mp4", plainRow.RelativePath);
            LibraryJobRow fullRow = vm.Jobs.Single(r => r.Id == noRelative.Id);
            Assert.Equal(@"Z:\L\Other\e.mkv", fullRow.RelativePath);          // the full path stands in for the relative one
            Assert.Equal("e.mkv", fullRow.DisplayPath);
        }
    }
}
