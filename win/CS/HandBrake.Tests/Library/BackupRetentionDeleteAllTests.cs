namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    public class BackupRetentionDeleteAllTests
    {
        private static (LibraryJournal, LibraryJob, string) Completed(TempLibrary lib, string name, bool outputInPlace = true)
        {
            string final = Path.Combine(lib.Root, name);
            if (outputInPlace)
            {
                File.WriteAllText(final, "converted-" + name);
            }

            string backup = Path.Combine(lib.Root, "_b", name);
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            File.WriteAllText(backup, "original-" + name);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(final, name, 8, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Completed;
            job.CompletedUtc = DateTime.UtcNow;
            job.FinalOutputPath = final;
            job.OutputSize = outputInPlace ? new FileInfo(final).Length : 0;
            job.BackupPath = backup;
            job.SourceSize = new FileInfo(backup).Length;
            job.SourceLastWriteUtc = File.GetLastWriteTimeUtc(backup);
            job.Verification.Passed = true;
            return (journal, job, backup);
        }

        [Fact]
        public void DeleteAll_Removes_Backups_Of_Verified_Completed_Jobs_Regardless_Of_Age()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job, string backup) = Completed(lib, "a.mkv");
            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });
            Assert.False(File.Exists(backup));
            Assert.Equal(1, report.Deleted);
            Assert.NotNull(job.BackupDeletedUtc);
        }

        [Fact]
        public void DeleteAll_Never_Removes_The_Last_Copy_When_The_Output_Is_Gone()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job, string backup) = Completed(lib, "a.mkv", outputInPlace: false);
            BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });
            Assert.Equal("original-a.mkv", File.ReadAllText(backup));
        }

        [Fact]
        public void DeleteAll_Skips_Unverified_Failed_And_Foreign_Files()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob unverified, string backup) = Completed(lib, "a.mkv");
            unverified.Verification.Passed = false;
            LibraryJob failed = Completed(lib, "b.mkv").Item2;
            journal.Jobs.Add(failed);
            failed.State = JobState.Failed;
            (LibraryJournal _, LibraryJob foreign, string backup3) = Completed(lib, "c.mkv");
            journal.Jobs.Add(foreign);
            File.WriteAllText(backup3, "x");                       // same size is forced below, so only the mtime can mark it foreign
            File.SetLastWriteTimeUtc(backup3, foreign.SourceLastWriteUtc.AddHours(-1));   // outside the 2 s FAT tolerance of the guard
            foreign.SourceSize = 1;

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(backup));
            Assert.True(File.Exists(failed.BackupPath));
            Assert.True(File.Exists(backup3));
            Assert.Equal(0, report.Deleted);
        }

        [Fact]
        public void DeleteAll_Dry_Run_Deletes_Nothing()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job, string backup) = Completed(lib, "a.mkv");
            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, true, s => { });
            Assert.True(File.Exists(backup));
            Assert.Equal(1, report.WouldDelete);
            Assert.Equal(new FileInfo(backup).Length, report.WouldDeleteBytes);
            Assert.Equal(0, report.DeletedBytes);
        }

        [Fact]
        public void DeleteAll_Reports_The_Bytes_It_Freed()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob _, string backupA) = Completed(lib, "a.mkv");
            LibraryJob jobB = Completed(lib, "b.mkv").Item2;
            journal.Jobs.Add(jobB);
            long bytesBefore = new FileInfo(backupA).Length + new FileInfo(jobB.BackupPath).Length;
            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });
            Assert.Equal(2, report.Deleted);
            Assert.Equal(bytesBefore, report.DeletedBytes);
        }

        /// <summary>
        /// Round 2 anomaly 3: backups of a library that was since removed count toward the limit but cannot be deleted
        /// from the UI. The helper names them (count and bytes) so the command can say what it could not delete.
        /// </summary>
        [Fact]
        public void Untracked_Files_Are_The_Backup_Folder_Minus_The_Journal_Recorded_Backups()
        {
            using TempLibrary lib = new TempLibrary();
            string backupRoot = Path.Combine(lib.Root, "backups");
            (LibraryJournal journal, LibraryJob _, string backupA) = Completed(lib, "a.mkv");
            Directory.CreateDirectory(backupRoot);
            string recorded = Path.Combine(backupRoot, "Show", "a.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(recorded));
            File.WriteAllBytes(recorded, new byte[3 * 1024 * 1024]);
            journal.Jobs[0].BackupPath = recorded;

            string orphan = Path.Combine(backupRoot, "Show", "b.mkv");          // a removed library's backup
            Directory.CreateDirectory(Path.Combine(backupRoot, "other"));
            File.WriteAllBytes(orphan, new byte[5 * 1024 * 1024 + 123]);
            string nested = Path.Combine(backupRoot, "other", "notes.txt");     // something the user put there
            File.WriteAllBytes(nested, new byte[1000]);
            string gone = Path.Combine(backupRoot, "Show", "c.mkv");            // recorded but never created: nothing on disk
            LibraryJob pending = Completed(lib, "c.mkv").Item2;
            pending.BackupPath = gone;
            journal.Jobs.Add(pending);

            (int count, long bytes) = BackupRetention.DescribeUntrackedFiles(backupRoot, journal);

            Assert.Equal(2, count);
            Assert.Equal(5 * 1024 * 1024 + 123 + 1000, bytes);

            // Every file gone from the folder: nothing to report. A missing or blank folder: nothing, no exception.
            Assert.Equal((0, 0L), BackupRetention.DescribeUntrackedFiles(Path.Combine(lib.Root, "nope"), journal));
            Assert.Equal((0, 0L), BackupRetention.DescribeUntrackedFiles(null, journal));
            Assert.Equal((0, 0L), BackupRetention.DescribeUntrackedFiles("   ", journal));
            Assert.True(File.Exists(orphan));                                    // read-only: nothing was deleted
        }

        [Fact]
        public void Untracked_Files_Reports_Nothing_When_Every_File_In_The_Folder_Is_Recorded()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob _, string _) = Completed(lib, "a.mkv");
            Assert.Equal((0, 0L), BackupRetention.DescribeUntrackedFiles(Path.Combine(lib.Root, "_b"), journal));   // the only file is this job's backup
        }

        [Fact]
        public void Outcome_Text_Names_What_Was_Deleted_And_What_Stayed()
        {
            RetentionReport report = new RetentionReport { Deleted = 4, DeletedBytes = 3L * 1073741824 + 200 * 1024 * 1024 };
            string text = BackupRetention.DescribeDeleteAllOutcome(report, 2, 183L * 1024 * 1024 + 155 * 1024 + 999, false);
            Assert.Equal("Deleted 4 backups (3.2 GB). 2 other files (0.2 GB) in the backup folder are not recorded in this library's journal; remove them in Explorer to free that space (this command never deletes them).", text);

            Assert.Equal("Deleted 1 backup (0.0 GB).", BackupRetention.DescribeDeleteAllOutcome(new RetentionReport { Deleted = 1 }, 0, 0, false));
            Assert.Equal("Deleted 0 backups (0.0 GB).", BackupRetention.DescribeDeleteAllOutcome(new RetentionReport(), 0, 0, false));
            Assert.Equal(
                "Deleted 2 backups (0.0 GB). 1 backup could not be deleted (see the activity log). 1 backup kept: the converted output is not in place, or the file differs from the recorded original.",
                BackupRetention.DescribeDeleteAllOutcome(new RetentionReport { Deleted = 2, Failed = 1, Suspicious = 1 }, 0, 0, false));
            Assert.Equal(
                "Dry run: 3 backups (1.5 GB) would be deleted; nothing was deleted. 1 other file (2.0 GB) in the backup folder are not recorded in this library's journal; remove them in Explorer to free that space (this command never deletes them).",
                BackupRetention.DescribeDeleteAllOutcome(new RetentionReport { WouldDelete = 3, WouldDeleteBytes = 1610612736L }, 1, 2L * 1073741824, true));
        }
    }
}
