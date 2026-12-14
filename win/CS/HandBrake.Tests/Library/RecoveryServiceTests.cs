namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    public class RecoveryServiceTests
    {
        private static LibraryJob Job(LibraryJournal journal, TempLibrary lib, string name, long size, DateTime mtime) =>
            journal.Add(new ScannedFile(Path.Combine(lib.Root, name), name, size, mtime), "p", DateTime.UtcNow);

        [Fact]
        public void Replacing_With_Final_In_Place_Becomes_Completed()
        {
            using TempLibrary lib = new TempLibrary();
            File.WriteAllText(Path.Combine(lib.Root, "M.mkv"), "new");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 3, DateTime.UtcNow);
            job.State = JobState.Replacing; job.FinalOutputPath = Path.Combine(lib.Root, "M.mkv"); job.OutputSize = 3;
            job.BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"); job.SourceSize = 4; job.SourceSize = 4;
            // FIX(review): once the swap has happened, the protocol guarantees the original is in the backup folder; recovery now requires it.
            Directory.CreateDirectory(Path.Combine(lib.Root, "_b"));
            File.WriteAllText(Path.Combine(lib.Root, "_b", "M.mkv"), "orig");

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Completed, job.State);
            Assert.Equal(1, report.Resolved);
        }

        [Fact]
        public void Replacing_Interrupted_Before_Rename_Restores_Original_From_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            File.WriteAllText(backup, "orig");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Replacing; job.BackupPath = backup; job.FinalOutputPath = Path.Combine(lib.Root, "M.mkv");
            job.TempOutputPath = Path.Combine(lib.Root, "M.mkv.hbpart");

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            Assert.Equal("orig", File.ReadAllText(Path.Combine(lib.Root, "M.mkv")));   // original back
            Assert.False(File.Exists(backup));
            Assert.Equal(1, report.OriginalsRestored);
        }

        [Fact]
        public void Replacing_Interrupted_Before_Move_Marks_Failed_With_Original_Intact()
        {
            using TempLibrary lib = new TempLibrary();
            File.WriteAllText(Path.Combine(lib.Root, "M.mkv"), "orig");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Replacing;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            Assert.Equal("orig", File.ReadAllText(Path.Combine(lib.Root, "M.mkv")));
        }

        [Fact]
        public void Encoding_With_Our_Temp_File_Requeues_And_Removes_Temp()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            File.WriteAllText(temp, "partial");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Queued; job.QueueTaskId = "gone"; job.TempOutputPath = temp;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Queued, job.State);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(1, job.Attempt);
            Assert.False(File.Exists(temp));
        }

        [Fact]
        public void Encoding_Interrupted_Too_Often_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Queued; job.QueueTaskId = "gone"; job.Attempt = 3;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
        }

        // FIX(wave-5 review): an encode stopped by closing the application is not a failed attempt.
        [Fact]
        public void Encode_Stopped_By_Closing_The_App_Requeues_Without_Spending_An_Attempt()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            File.WriteAllText(temp, "partial");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Queued; job.QueueTaskId = "gone"; job.TempOutputPath = temp; job.Attempt = 1; job.StoppedAtShutdown = true;

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Queued, job.State);
            Assert.Equal(1, job.Attempt);                       // the ordinary close cost nothing
            Assert.Equal(1, report.Requeued);
            Assert.Null(job.QueueTaskId);
            Assert.False(job.StoppedAtShutdown);                // consumed: the next handover starts from a clean flag
            Assert.False(File.Exists(temp));                    // the partial output is still removed
        }

        [Fact]
        public void Encode_Stopped_By_Closing_The_App_Never_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Queued; job.QueueTaskId = "gone"; job.Attempt = RecoveryService.MaxAttempts; job.StoppedAtShutdown = true;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Queued, job.State);
            Assert.Equal(RecoveryService.MaxAttempts, job.Attempt);
        }

        [Fact]
        public void Temp_Files_Not_Ours_Are_Never_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            string notOurs = Path.Combine(lib.Root, "M.mkv.backup");
            File.WriteAllText(notOurs, "keep");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Queued; job.QueueTaskId = "gone"; job.TempOutputPath = notOurs;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal("keep", File.ReadAllText(notOurs));
        }

        [Fact]
        public void Terminal_Jobs_Are_Not_Touched()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.Completed;
            int changes = 0;
            RecoveryService.Recover(journal, DateTime.UtcNow, s => changes++);
            Assert.Equal(JobState.Completed, job.State);
            Assert.Equal(0, changes);
        }

        [Fact]
        public void AwaitingBackupSpace_Stays_Awaiting_Keeps_Temp_And_Does_Not_Bump_Attempt()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            File.WriteAllText(temp, "verified-output");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.AwaitingBackupSpace; job.QueueTaskId = "stale"; job.TempOutputPath = temp; job.Attempt = 1;
            job.Verification.Passed = true;
            job.Verification.OutputDurationSeconds = 42;
            job.FinalOutputPath = Path.Combine(lib.Root, "M.mkv");
            int events = job.History.Count;

            // Restart 1: nothing failed, so the job must keep its state (never Queued: the queue handoff would re-encode it).
            RecoveryReport first = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            Assert.Equal(JobState.AwaitingBackupSpace, job.State);
            Assert.Equal(temp, job.TempOutputPath);                       // the verified output is kept for the replace retry
            Assert.Equal("verified-output", File.ReadAllText(temp));
            Assert.Equal(job.FinalOutputPath, Path.Combine(lib.Root, "M.mkv"));
            Assert.True(job.Verification.Passed);                          // the verification result is kept
            Assert.Equal(42, job.Verification.OutputDurationSeconds);
            Assert.Equal(1, job.Attempt);                                   // nothing failed: no attempt bump
            Assert.Null(job.QueueTaskId);                                   // a stale queue task is never resurrected
            Assert.Equal(events + 1, job.History.Count);
            Assert.Equal(0, first.Requeued);

            // Restart 2: the same job recovered again must be treated identically (never as an interrupted encode).
            RecoveryReport second = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            Assert.Equal(JobState.AwaitingBackupSpace, job.State);
            Assert.Equal(temp, job.TempOutputPath);
            Assert.True(File.Exists(temp));
            Assert.True(job.Verification.Passed);
            Assert.Equal(1, job.Attempt);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(0, second.Requeued);
            Assert.Equal(0, second.Resolved);
        }

        [Fact]
        public void AwaitingBackupSpace_With_Missing_Temp_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, DateTime.UtcNow);
            job.State = JobState.AwaitingBackupSpace; job.QueueTaskId = "stale"; job.TempOutputPath = Path.Combine(lib.Root, "gone.mkv.hbpart"); job.Attempt = 1;
            job.Verification.Passed = true;

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);                     // the verified output is gone: a human must look
            Assert.Equal("The verified output disappeared while waiting for backup space.", job.StatusMessage);
            Assert.Equal(1, job.Attempt);                                   // still not a failed encoding attempt
            Assert.Null(job.QueueTaskId);
            Assert.Equal(0, report.Requeued);

            // An empty temp path is the same situation.
            LibraryJob noPath = Job(journal, lib, "N.mkv", 4, DateTime.UtcNow);
            noPath.State = JobState.AwaitingBackupSpace; noPath.TempOutputPath = "";
            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            Assert.Equal(JobState.Review, noPath.State);
        }
    }
}
