namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    /// <summary>Pre-arranged crash states for Replacing jobs, plus the deletion guards for interrupted encodes.</summary>
    [Collection("Attack")]
    public class RecoveryServiceAttackTests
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

        private static LibraryJob ReplacingJob(LibraryJournal journal, TempLibrary lib, string name, string finalExtension, long outputSize)
        {
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, name), name, OriginalBytes.Length, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)), "p", DateTime.UtcNow);
            job.State = JobState.Replacing;
            job.FinalOutputPath = Path.Combine(lib.Root, Path.GetFileNameWithoutExtension(name) + finalExtension);
            job.TempOutputPath = Path.Combine(lib.Root, name + ".hbpart");
            job.BackupPath = Path.Combine(lib.Root, "_b", name);
            job.OutputSize = outputSize;
            job.Verification.Passed = true;
            return job;
        }

        // ------------------------------------------------------------------ crash-state matrix (same extension)

        [Fact]
        public void Crash_After_Swap_Final_In_Place_And_Backup_Present_Becomes_Completed()
        {
            using TempLibrary lib = new TempLibrary();
            string final = Write(Path.Combine(lib.Root, "M.mkv"), OutputBytes);
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Completed, job.State);
            AssertBytes(OutputBytes, final);
            AssertBytes(OriginalBytes, backup);
        }

        [Fact]
        public void Crash_After_Move_Backup_Only_Restores_Original_With_Identical_Bytes()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), OutputBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            AssertBytes(OriginalBytes, Path.Combine(lib.Root, "M.mkv"));
            Assert.False(File.Exists(backup));
            AssertBytes(OutputBytes, temp);
            Assert.Equal(1, report.OriginalsRestored);
        }

        [Fact]
        public void Crash_Before_Move_Source_Only_Marks_Failed_With_Original_Intact()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            AssertBytes(OriginalBytes, source);
        }

        [Fact]
        public void Crash_With_Nothing_On_Disk_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.Empty(Directory.GetFiles(lib.Root, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public void Crash_With_Both_Source_And_Backup_Goes_To_Review_And_Touches_Nothing()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), OriginalBytes);
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            AssertBytes(OriginalBytes, source);
            AssertBytes(OriginalBytes, backup);
        }

        [Fact]
        public void Crash_With_Backup_Of_The_Wrong_Size_Goes_To_Review_And_Leaves_That_File_Alone()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), "PARTIAL-COPY");   // 12 bytes != 16
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            AssertBytes("PARTIAL-COPY", backup);                      // neither moved nor deleted
            Assert.False(File.Exists(Path.Combine(lib.Root, "M.mkv"))); // nothing invented at the source path
        }

        [Fact]
        public void Crash_With_Backup_Present_And_Source_Path_Occupied_By_Another_File_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            string source = Write(Path.Combine(lib.Root, "M.mkv"), "SONARR-PUT-THIS-HERE");   // 20 bytes != 16
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            AssertBytes("SONARR-PUT-THIS-HERE", source);
            AssertBytes(OriginalBytes, backup);
        }

        [Fact]
        public void Crash_With_Backup_Present_And_Source_Folder_Gone_Recreates_The_Folder_And_Restores()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);
            job.SourcePath = Path.Combine(lib.Root, "gone", "M.mkv");

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            AssertBytes(OriginalBytes, job.SourcePath);
            Assert.False(File.Exists(backup));
        }

        // ------------------------------------------------------------------ FINDINGS

        [Fact]
        public void Crash_After_Swap_New_Extension_Final_In_Place_Becomes_Completed_Original_Kept()
        {
            using TempLibrary lib = new TempLibrary();
            string final = Write(Path.Combine(lib.Root, "M.mkv"), OutputBytes);
            string backup = Write(Path.Combine(lib.Root, "_b", "M.avi"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.avi", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Completed, job.State);
            AssertBytes(OutputBytes, final);
            AssertBytes(OriginalBytes, backup);
        }

        [Fact]
        public void Crash_With_Backup_Present_And_Source_Path_Is_A_Directory_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            Directory.CreateDirectory(Path.Combine(lib.Root, "M.mkv"));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", OutputBytes.Length);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            AssertBytes(OriginalBytes, backup);
            Assert.True(Directory.Exists(Path.Combine(lib.Root, "M.mkv")));
        }

        /// <summary>
        /// FINDING: "final in place" is detected by size alone. When the output size equals the source size (remux,
        /// or simply coincidence) and the crash happened BEFORE the original was moved, the original at the source
        /// path is mistaken for the finished output and the job is marked Completed: nothing was converted, the
        /// journal says it was, the temp stays orphaned and the file is never re-evaluated.
        /// FIX validated: Completed now also requires the backup (the protocol always creates it before the swap);
        /// a size-matching final without backup goes to Review.
        /// </summary>
        [Fact]
        public void Crash_Before_The_Move_When_OutputSize_Equals_SourceSize_Must_Not_Become_Completed()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), "abcd");       // 4 bytes, untouched original
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "wxyz");   // 4 bytes, our encode
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", 4);
            job.SourceSize = 4;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.NotEqual(JobState.Completed, job.State);               // the false "Completed" is gone
            Assert.Equal(JobState.Review, job.State);                      // a human looks; nothing was touched
            AssertBytes("abcd", source);                     // the original is still in place, unconverted
            AssertBytes("wxyz", temp);
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>
        /// FINDING: with OutputSize = 0 the recovery cannot recognise its own finished output (new-extension replace,
        /// temp already consumed by the rename). It moves the backup back next to the output, so the library ends up
        /// with the original AND the converted copy, and the original is re-queued for another encode.
        /// </summary>
        [Fact]
        public void OutputSize_Zero_With_Output_Already_In_Place_Must_Not_Resurrect_A_Duplicate_Original()
        {
            using TempLibrary lib = new TempLibrary();
            string final = Write(Path.Combine(lib.Root, "M.mkv"), OutputBytes);              // rename happened
            string backup = Write(Path.Combine(lib.Root, "_b", "M.avi"), OriginalBytes);     // original in backup
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.avi", ".mkv", 0);                 // OutputSize = 0 (corrupt/legacy entry)

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);                      // expected: ask, do not create a duplicate
            Assert.False(File.Exists(Path.Combine(lib.Root, "M.avi")));    // expected: original NOT resurrected beside the output
            AssertBytes(OriginalBytes, Path.Combine(lib.Root, "_b", "M.avi"));
            AssertBytes(OutputBytes, final);
        }

        [Fact]
        public void OutputSize_Zero_With_Output_In_Place_Same_Extension_Goes_To_Review_Nothing_Lost()
        {
            using TempLibrary lib = new TempLibrary();
            string final = Write(Path.Combine(lib.Root, "M.mkv"), OutputBytes);
            string backup = Write(Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = ReplacingJob(journal, lib, "M.mkv", ".mkv", 0);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            AssertBytes(OutputBytes, final);
            AssertBytes(OriginalBytes, backup);
        }

        // ------------------------------------------------------------------ deletion guards for interrupted encodes

        [Theory]
        [InlineData("M.mkv.backup")]
        [InlineData("M.mkv")]
        [InlineData("M.mkv.hbpart.txt")]
        [InlineData("M.mkv.HBPART.bak")]
        public void Queued_Temp_Path_That_Is_Not_Ours_Is_Never_Deleted(string tempName)
        {
            using TempLibrary lib = new TempLibrary();
            string notOurs = Write(Path.Combine(lib.Root, tempName), "KEEP-ME");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Queued;
            job.QueueTaskId = "gone";
            job.TempOutputPath = notOurs;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            AssertBytes("KEEP-ME", notOurs);
            Assert.Equal(JobState.Queued, job.State);
            Assert.Null(job.TempOutputPath);
        }

        [Fact]
        public void Queued_Temp_Path_Pointing_At_The_Original_Never_Deletes_The_Original()
        {
            using TempLibrary lib = new TempLibrary();
            string original = Write(Path.Combine(lib.Root, "M.mkv"), OriginalBytes);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(original, "M.mkv", OriginalBytes.Length, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Queued;
            job.QueueTaskId = "gone";
            job.TempOutputPath = original;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            AssertBytes(OriginalBytes, original);
            Assert.Equal(JobState.Queued, job.State);
        }

        [Fact]
        public void Queued_Temp_Path_Is_A_Directory_Named_hbpart_Is_Not_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            string dir = Path.Combine(lib.Root, "M.mkv.hbpart");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "inner.txt"), "x");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Queued;
            job.QueueTaskId = "gone";
            job.TempOutputPath = dir;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.True(Directory.Exists(dir));
            Assert.Equal("x", File.ReadAllText(Path.Combine(dir, "inner.txt")));
        }

        [Fact]
        public void Verifying_State_Removes_Our_Temp_And_Requeues()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "partial");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Verifying;
            job.QueueTaskId = "gone";
            job.TempOutputPath = temp;
            job.Verification.Passed = true;

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.False(File.Exists(temp));
            Assert.Equal(JobState.Queued, job.State);
            Assert.False(job.Verification.Passed);
            Assert.Equal(1, report.Requeued);
        }

        [Fact]
        public void Terminal_States_Are_Never_Touched_Even_With_Temp_Paths_Set()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "x");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = JobState.Completed;
            job.TempOutputPath = temp;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Completed, job.State);
            AssertBytes("x", temp);
        }
    }
}
