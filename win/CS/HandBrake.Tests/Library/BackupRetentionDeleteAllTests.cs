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
            BackupRetention.DeleteAll(journal, DateTime.UtcNow, true, s => { });
            Assert.True(File.Exists(backup));
        }
    }
}
