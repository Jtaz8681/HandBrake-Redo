namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    public class BackupRetentionTests
    {
        private static (LibraryJournal, LibraryJob) CompletedJob(TempLibrary lib, int ageDays, bool verified = true, long backupSize = 4)
        {
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            File.WriteAllText(backup, new string('x', (int)backupSize));
            // FIX(review): a Completed job always has its verified output in place (the swap puts it there before Completed
            // is journaled); retention now refuses to delete a backup while the output is missing.
            string final = Path.Combine(lib.Root, "M.mkv");
            File.WriteAllText(final, new string('y', 6));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, DateTime.UtcNow), "p", DateTime.UtcNow.AddDays(-ageDays));
            job.State = JobState.Completed;
            job.CompletedUtc = DateTime.UtcNow.AddDays(-ageDays);
            job.BackupPath = backup;
            job.SourceSize = 4;
            job.FinalOutputPath = final;
            job.OutputSize = 6;
            job.Verification.Passed = verified;
            return (journal, job);
        }

        [Fact]
        public void Old_Backup_Of_A_Verified_Completed_Job_Is_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 40);
            RetentionReport report = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });
            Assert.False(File.Exists(job.BackupPath));
            Assert.NotNull(job.BackupDeletedUtc);
            Assert.Equal(1, report.Deleted);
        }

        [Fact]
        public void Young_Backup_Is_Kept()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 29);
            BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(job.BackupPath));
        }

        [Fact]
        public void Dry_Run_Deletes_Nothing()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 40);
            RetentionReport report = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, true, s => { });
            Assert.True(File.Exists(job.BackupPath));
            Assert.Equal(1, report.WouldDelete);
        }

        [Fact]
        public void AutoDelete_Off_Keeps_Everything()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = false }, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(job.BackupPath));
        }

        [Fact]
        public void Unverified_Or_Failed_Jobs_Never_Lose_Backups()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400, verified: false);
            BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(job.BackupPath));

            job.State = JobState.Failed;
            job.Verification.Passed = true;
            BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(job.BackupPath));
        }

        [Fact]
        public void Backup_With_Unexpected_Size_Is_Kept_And_Reported()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400, backupSize: 99);   // something else is at that path now
            RetentionReport report = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });
            Assert.True(File.Exists(job.BackupPath));
            Assert.Equal(1, report.Suspicious);
        }
    }
}
