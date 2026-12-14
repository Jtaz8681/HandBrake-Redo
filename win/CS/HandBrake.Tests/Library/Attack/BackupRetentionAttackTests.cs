namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    /// <summary>The 30-day cleanup is the only code that deletes a user file for good. Attack its preconditions.</summary>
    [Collection("Attack")]
    public class BackupRetentionAttackTests
    {
        private const string OriginalBytes = "ORIGINAL-CONTENT";   // 16 bytes
        private const string OutputBytes = "ENCODED-CONTENT-LONGER"; // 22 bytes

        private static string Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            return path;
        }

        private static void AssertBytes(string expected, string path)
        {
            Assert.True(File.Exists(path), "expected a file at " + path);
            Assert.Equal(expected, File.ReadAllText(path));
        }

        private static (LibraryJournal, LibraryJob) CompletedJob(TempLibrary lib, int ageDays, bool withFinal = true)
        {
            // The backup carries the original's last-write time (File.Move/File.Copy preserve it), so the recorded
            // SourceLastWriteUtc and the backup's on-disk mtime agree - as they do after a real replace.
            DateTime sourceMtime = DateTime.UtcNow;
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            File.SetLastWriteTimeUtc(backup, sourceMtime);
            if (withFinal)
            {
                Write(Path.Combine(lib.Root, "M.mkv"), OutputBytes);
            }

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", OriginalBytes.Length, sourceMtime), "p", DateTime.UtcNow.AddDays(-ageDays));
            job.State = JobState.Completed;
            job.CompletedUtc = DateTime.UtcNow.AddDays(-ageDays);
            job.BackupPath = backup;
            job.SourceSize = OriginalBytes.Length;
            job.FinalOutputPath = Path.Combine(lib.Root, "M.mkv");
            job.OutputSize = OutputBytes.Length;
            job.Verification.Passed = true;
            return (journal, job);
        }

        private static LibraryDefinition Definition => new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true };

        // ------------------------------------------------------------------ HELD-UP CHECKS

        [Fact]
        public void CompletedUtc_In_The_Future_Keeps_The_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, -5);   // CompletedUtc = now + 5 days (clock skew)
            job.CompletedUtc = DateTime.UtcNow.AddDays(5);

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            AssertBytes(OriginalBytes, job.BackupPath);
            Assert.Equal(1, report.Kept);
            Assert.Equal(0, report.Deleted);
        }

        [Fact]
        public void Backup_With_A_Different_Size_Is_Kept()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            File.WriteAllText(job.BackupPath, "something else lives here now");

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            AssertBytes("something else lives here now", job.BackupPath);
            Assert.Equal(1, report.Suspicious);
        }

        [Fact]
        public void Backup_That_Is_A_Directory_Is_Never_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            File.Delete(job.BackupPath);
            Directory.CreateDirectory(job.BackupPath);
            File.WriteAllText(Path.Combine(job.BackupPath, "users-own-file.txt"), "keep");

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.True(Directory.Exists(job.BackupPath));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(job.BackupPath, "users-own-file.txt")));
            Assert.Equal(0, report.Deleted);
        }

        [Fact]
        public void Backup_That_Is_A_Hardlink_Shared_With_The_Library_Deleting_It_Leaves_The_Other_Link_Intact()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            string libraryCopy = Path.Combine(lib.Root, "restored-by-user", "M.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(libraryCopy));
            Assert.True(AttackFs.TryCreateHardlink(libraryCopy, job.BackupPath), "could not create a hardlink on this volume");

            BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.False(File.Exists(job.BackupPath));
            AssertBytes(OriginalBytes, libraryCopy);
        }

        [Fact]
        public void Backup_Mtime_Different_From_The_Recorded_Source_Is_Kept()
        {
            // Before the fix the size check alone decided and this file was deleted (see report). File.Move/File.Copy
            // preserve the source's last-write time, so a genuine backup always carries SourceLastWriteUtc.
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            File.SetLastWriteTimeUtc(job.BackupPath, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));   // not the original's mtime

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.Equal(1, report.Suspicious);
            AssertBytes(OriginalBytes, job.BackupPath);
        }

        // ------------------------------------------------------------------ FINDINGS

        /// <summary>
        /// FINDING: a foreign file of exactly the recorded size sitting at the backup path is deleted. The size
        /// check is the ONLY identity check; the recorded source mtime (which File.Move/File.Copy both preserve)
        /// is available on the job but not compared.
        /// </summary>
        [Fact]
        public void Backup_Is_A_Foreign_File_With_The_Same_Size_And_A_Different_Mtime_Must_Be_Kept()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            string foreign = new string('Z', OriginalBytes.Length);                 // same length, clearly not the original
            File.WriteAllText(job.BackupPath, foreign);
            File.SetLastWriteTimeUtc(job.BackupPath, new DateTime(2030, 6, 5, 4, 3, 2, DateTimeKind.Utc));

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.Equal(1, report.Suspicious);                                    // expected: kept + reported
            AssertBytes(foreign, job.BackupPath);
        }

        /// <summary>
        /// FINDING: retention does not check that the converted output still exists. If the user (or Plex/Sonarr)
        /// removed the converted file from the library, the backup is the ONLY remaining copy and it is still
        /// deleted when the retention period expires.
        /// </summary>
        [Fact]
        public void Final_Output_Missing_Retention_Must_Keep_The_Last_Remaining_Copy()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400, withFinal: false);   // the encode was deleted from the library

            RetentionReport report = BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.Equal(0, report.Deleted);                                        // expected: never delete the last copy
            AssertBytes(OriginalBytes, job.BackupPath);
        }

        /// <summary>
        /// FINDING (bookkeeping): when the backup path is a directory, nothing is deleted but the job is marked
        /// as if the backup had been deleted (BackupDeletedUtc set), so it is never looked at again.
        /// </summary>
        [Fact]
        public void Backup_Path_Being_A_Directory_Must_Not_Be_Recorded_As_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, 400);
            File.Delete(job.BackupPath);
            Directory.CreateDirectory(job.BackupPath);

            BackupRetention.Clean(journal, Definition, DateTime.UtcNow, false, s => { });

            Assert.Null(job.BackupDeletedUtc);
        }
    }
}
