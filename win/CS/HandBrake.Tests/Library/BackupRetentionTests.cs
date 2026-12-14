namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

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

        /// <summary>A dry run promises \"only counts\": it must not write BackupDeletedUtc or history events, whatever branch a backup lands in.</summary>
        [Fact]
        public void Dry_Run_Never_Touches_The_Journal_For_Gone_Suspicious_Or_Deletable_Backups()
        {
            using TempLibrary lib = new TempLibrary();
            DateTime now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
            (LibraryJournal journal, LibraryJob deletable) = NamedCompletedJob(lib, "a", now.AddDays(-40));
            (LibraryJournal _, LibraryJob gone) = NamedCompletedJob(lib, "b", now.AddDays(-40));
            journal.Jobs.Add(gone);
            File.Delete(gone.BackupPath);                                           // already gone (user cleaned up)
            (LibraryJournal _, LibraryJob suspicious) = NamedCompletedJob(lib, "c", now.AddDays(-40));
            journal.Jobs.Add(suspicious);
            File.Delete(suspicious.FinalOutputPath);                                // output gone -> last copy
            (LibraryJournal _, LibraryJob foreign) = NamedCompletedJob(lib, "d", now.AddDays(-40));
            journal.Jobs.Add(foreign);
            File.WriteAllText(foreign.BackupPath, new string('x', 4));          // size/mtime differ from the recorded original
            File.SetLastWriteTimeUtc(foreign.BackupPath, DateTime.UtcNow.AddDays(1));
            List<LibraryJob> jobs = new List<LibraryJob> { deletable, gone, suspicious, foreign };
            Dictionary<string, int> eventsBefore = jobs.ToDictionary(j => j.Id, j => j.History.Count);
            List<string> statusBefore = jobs.Select(j => j.StatusMessage).ToList();

            RetentionReport report = BackupRetention.DeleteAll(journal, now, true, s => { });

            Assert.Equal(1, report.WouldDelete);
            Assert.Equal(1, report.AlreadyGone);
            Assert.Equal(2, report.Suspicious);
            Assert.Equal(0, report.Deleted);
            foreach (LibraryJob job in jobs)
            {
                Assert.Null(job.BackupDeletedUtc);
                Assert.Equal(eventsBefore[job.Id], job.History.Count);
                Assert.Equal(JobState.Completed, job.State);
            }

            Assert.Equal(statusBefore, jobs.Select(j => j.StatusMessage).ToList());
            Assert.Equal("original-bytes", File.ReadAllText(deletable.BackupPath));
            Assert.Equal("original-bytes", File.ReadAllText(suspicious.BackupPath));
            Assert.Equal("xxxx", File.ReadAllText(foreign.BackupPath));        // the foreign file is untouched as well
        }

        [Fact]
        public void Real_Run_Records_An_Already_Gone_Backup_And_Suspicious_Skips_In_The_Journal()
        {
            using TempLibrary lib = new TempLibrary();
            DateTime now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
            (LibraryJournal journal, LibraryJob gone) = NamedCompletedJob(lib, "b", now.AddDays(-40));
            File.Delete(gone.BackupPath);
            (LibraryJournal _, LibraryJob suspicious) = NamedCompletedJob(lib, "c", now.AddDays(-40));
            journal.Jobs.Add(suspicious);
            File.Delete(suspicious.FinalOutputPath);

            RetentionReport report = BackupRetention.DeleteAll(journal, now, false, s => { });

            Assert.Equal(1, report.AlreadyGone);
            Assert.Equal(now, gone.BackupDeletedUtc);                               // stop tracking it ...
            Assert.Contains(gone.History, h => h.TimestampUtc == now && h.Message.Contains("already gone", StringComparison.OrdinalIgnoreCase));   // ... and say so
            Assert.Equal(1, report.Suspicious);
            Assert.Null(suspicious.BackupDeletedUtc);
            Assert.Contains(suspicious.History, h => h.TimestampUtc == now && h.Message.Contains("only remaining copy", StringComparison.OrdinalIgnoreCase));
        }

        private static (LibraryJournal, LibraryJob) NamedCompletedJob(TempLibrary lib, string name, DateTime completedUtc)
        {
            string final = Path.Combine(lib.Root, name + ".mkv");
            string backup = Path.Combine(lib.Root, "_b", name + ".mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            File.WriteAllText(backup, "original-bytes");
            File.WriteAllText(final, "converted-bytes");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "orig-" + name + ".mkv"), "orig-" + name + ".mkv", 14, File.GetLastWriteTimeUtc(backup)), "p", completedUtc);
            job.State = JobState.Completed;
            job.CompletedUtc = completedUtc;
            job.FinalOutputPath = final;
            job.OutputSize = "converted-bytes".Length;
            job.BackupPath = backup;
            job.SourceSize = 14;
            job.SourceLastWriteUtc = File.GetLastWriteTimeUtc(backup);
            job.Verification.Passed = true;
            return (journal, job);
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
