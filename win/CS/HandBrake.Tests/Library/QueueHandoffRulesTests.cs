namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;

    using Xunit;

    public class QueueHandoffRulesTests
    {
        private const int MaxProbeFailures = 3;

        private static LibraryJob Job(LibraryJournal journal, string name, JobState state, string queueTaskId = null)
        {
            LibraryJob job = journal.Add(new ScannedFile(@"Z:\L\" + name, name, 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.State = state;
            job.QueueTaskId = queueTaskId;
            return job;
        }

        [Fact]
        public void Queued_Job_Without_A_Task_Is_In_The_Pool_And_Holds_No_Slot()
        {
            // The state ReconcileQueue and RecoverInterrupted produce: waiting for its handover. With the default cap of 1 it
            // used to block its own handover (and the whole library) forever.
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            Job(journal, "M.mkv", JobState.Queued, null);

            Assert.Equal(0, QueueHandoffRules.CountInFlight(journal));
        }

        [Fact]
        public void Queued_Job_With_A_Task_Holds_A_Slot()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            Job(journal, "M.mkv", JobState.Queued, "task-1");

            Assert.Equal(1, QueueHandoffRules.CountInFlight(journal));
        }

        [Fact]
        public void Verifying_And_Replacing_Hold_A_Slot()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            Job(journal, "A.mkv", JobState.Verifying, "task-1");
            Job(journal, "B.mkv", JobState.Replacing, "task-2");

            Assert.Equal(2, QueueHandoffRules.CountInFlight(journal));
        }

        [Fact]
        public void Other_States_Hold_No_Slot()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            Job(journal, "A.mkv", JobState.Discovered, "stale");
            Job(journal, "B.mkv", JobState.Completed, "task-1");
            Job(journal, "C.mkv", JobState.Skipped, null);
            Job(journal, "D.mkv", JobState.Failed, null);
            Job(journal, "E.mkv", JobState.Review, "task-2");
            Job(journal, "F.mkv", JobState.AwaitingBackupSpace, "task-3");

            Assert.Equal(0, QueueHandoffRules.CountInFlight(journal));
        }

        [Fact]
        public void Mixed_Journal_Counts_Only_Jobs_That_Hold_A_Queue_Task()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            Job(journal, "A.mkv", JobState.Queued, "task-1");
            Job(journal, "B.mkv", JobState.Queued, null);
            Job(journal, "C.mkv", JobState.Discovered, null);
            Job(journal, "D.mkv", JobState.Replacing, "task-2");
            Job(journal, "E.mkv", JobState.Queued, null);

            Assert.Equal(2, QueueHandoffRules.CountInFlight(journal));
            Assert.False(QueueHandoffRules.HoldsQueueSlot(null));
            Assert.Equal(0, QueueHandoffRules.CountInFlight(null));
        }

        // ---------------------------------------------------------------- one source, one encode (wave 5 review finding 5)

        [Fact]
        public void Source_Active_In_Another_Library_Is_Detected()
        {
            LibraryJournal a = new LibraryJournal(Guid.NewGuid());
            LibraryJournal b = new LibraryJournal(Guid.NewGuid());
            Job(b, "M.mkv", JobState.Discovered, null);

            Assert.True(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\M.mkv"));
        }

        [Fact]
        public void Own_Job_Is_Not_Another_Library()
        {
            LibraryJournal a = new LibraryJournal(Guid.NewGuid());
            Job(a, "M.mkv", JobState.Queued, "task-1");

            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a }, a, @"Z:\L\M.mkv"));
        }

        [Fact]
        public void Terminal_Job_In_Another_Library_Does_Not_Block()
        {
            LibraryJournal a = new LibraryJournal(Guid.NewGuid());
            LibraryJournal b = new LibraryJournal(Guid.NewGuid());
            Job(b, "A.mkv", JobState.Completed, "t1");
            Job(b, "B.mkv", JobState.Failed, null);
            Job(b, "C.mkv", JobState.Skipped, null);
            Job(b, "D.mkv", JobState.Review, "t2");

            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\A.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\B.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\C.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\D.mkv"));
        }

        [Fact]
        public void Source_Match_Is_Case_Insensitive_And_Path_Exact()
        {
            LibraryJournal a = new LibraryJournal(Guid.NewGuid());
            LibraryJournal b = new LibraryJournal(Guid.NewGuid());
            Job(b, "M.mkv", JobState.Verifying, "t1");

            Assert.True(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"z:\l\m.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\M2.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, @"Z:\L\Sub\M.mkv"));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(new[] { a, b }, a, null));
            Assert.False(QueueHandoffRules.IsSourceActiveElsewhere(null, a, @"Z:\L\M.mkv"));
        }

        // ---------------------------------------------------------------- preempted / timed-out title scans wait, capped (wave 5 re-review minor 2)

        [Fact]
        public void Probe_Failures_Wait_Until_The_Limit_Then_Review()
        {
            // A busy, preempted or timed-out title scan is not a verdict on the file: the job waits (Discovered) for
            // MaxProbeFailures - 1 cycles, then goes to Review so it cannot block the library's handover forever.
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, "M.mkv", JobState.Discovered);

            Assert.Equal(3, QueueHandoffRules.MaxProbeFailures);
            Assert.Equal(MaxProbeFailures, QueueHandoffRules.MaxProbeFailures);
            Assert.False(QueueHandoffRules.ProbeFailuresExhausted(job));            // a fresh job has never failed
            for (int failures = 1; failures < QueueHandoffRules.MaxProbeFailures; failures++)
            {
                job.ProbeFailures = failures;
                Assert.False(QueueHandoffRules.ProbeFailuresExhausted(job));
            }

            job.ProbeFailures = QueueHandoffRules.MaxProbeFailures;
            Assert.True(QueueHandoffRules.ProbeFailuresExhausted(job));
            job.ProbeFailures = QueueHandoffRules.MaxProbeFailures + 5;
            Assert.True(QueueHandoffRules.ProbeFailuresExhausted(job));
            Assert.False(QueueHandoffRules.ProbeFailuresExhausted(null));
        }

        [Fact]
        public void Probe_Failures_Survive_A_Restart_And_Older_Journals_Start_At_Zero()
        {
            // The count must persist across restarts, otherwise an unscannable file waits forever (each start resets it).
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            LibraryJournalStore store = new LibraryJournalStore(dir);
            Guid lib = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(lib);
            LibraryJob job = Job(journal, "M.mkv", JobState.Discovered);
            job.ProbeFailures = 2;
            store.Save(journal);

            LibraryJob loaded = Assert.Single(store.Load(lib).Jobs);
            Assert.Equal(2, loaded.ProbeFailures);
            Assert.False(QueueHandoffRules.ProbeFailuresExhausted(loaded));   // one more chance after the restart
            loaded.ProbeFailures++;
            Assert.True(QueueHandoffRules.ProbeFailuresExhausted(loaded));

            // A journal written before the field existed has no ProbeFailures: the job starts counting at zero.
            Guid old = Guid.NewGuid();
            File.WriteAllText(store.GetJournalPath(old), "{\"SchemaVersion\":1,\"Jobs\":[{\"Id\":\"x\",\"RelativePath\":\"a.mkv\"}]}");
            LibraryJob oldJob = Assert.Single(store.Load(old).Jobs);
            Assert.Equal(0, oldJob.ProbeFailures);
            Assert.False(QueueHandoffRules.ProbeFailuresExhausted(oldJob));
        }

        // ---------------------------------------------------------------- discard output (wave 6 review finding 2)

        private static LibraryJob Temp(LibraryJob job, string path)
        {
            job.TempOutputPath = path;
            return job;
        }

        [Fact]
        public void Output_Is_Discardable_For_Review_Failed_And_Backup_Space_Wait_Only_With_A_Temp()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            const string temp = @"Z:\L\M.mkv.hbpart";

            // The three states that can hold a temporary output, with one recorded.
            Assert.True(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "A.mkv", JobState.Review), temp)));
            Assert.True(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "B.mkv", JobState.Failed), temp)));
            Assert.True(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "C.mkv", JobState.AwaitingBackupSpace), temp)));

            // A failed encode deletes its output: nothing recorded, nothing to discard.
            Assert.False(QueueHandoffRules.CanDiscardOutput(Job(journal, "D.mkv", JobState.Review)));
            Assert.False(QueueHandoffRules.CanDiscardOutput(Job(journal, "E.mkv", JobState.Failed)));
            Assert.False(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "F.mkv", JobState.Review), "   ")));

            // Provenance fields that look like an output are not one.
            LibraryJob noTemp = Job(journal, "G.mkv", JobState.Review, "task-1");
            noTemp.OutputSize = 10;
            noTemp.UserApprovedReplace = true;
            Assert.False(QueueHandoffRules.CanDiscardOutput(noTemp));
        }

        [Fact]
        public void Completed_And_Skipped_Jobs_Have_Nothing_To_Discard_Even_With_A_Recorded_Temp()
        {
            // A Completed job still records the temp path its output was renamed from. Discarding it used to wipe the
            // record and journal Completed -> Skipped 'Output discarded by user; original untouched.' over a successful
            // replace (the converted file is in place, the original in the backup folder).
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob completed = Temp(Job(journal, "A.mkv", JobState.Completed, "task-1"), @"Z:\L\A.mkv.hbpart");
            LibraryJob skipped = Temp(Job(journal, "B.mkv", JobState.Skipped), @"Z:\L\B.mkv.hbpart");
            LibraryJob discovered = Temp(Job(journal, "C.mkv", JobState.Discovered), @"Z:\L\C.mkv.hbpart");

            Assert.False(QueueHandoffRules.CanDiscardOutput(completed));
            Assert.False(QueueHandoffRules.CanDiscardOutput(skipped));
            Assert.False(QueueHandoffRules.CanDiscardOutput(discovered));

            // Active jobs: the encode is writing that file. It is never a discard target.
            Assert.False(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "D.mkv", JobState.Queued, "task-2"), @"Z:\L\D.mkv.hbpart")));
            Assert.False(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "E.mkv", JobState.Verifying, "task-3"), @"Z:\L\E.mkv.hbpart")));
            Assert.False(QueueHandoffRules.CanDiscardOutput(Temp(Job(journal, "F.mkv", JobState.Replacing, "task-4"), @"Z:\L\F.mkv.hbpart")));
            Assert.False(QueueHandoffRules.CanDiscardOutput(null));
        }

        [Fact]
        public void Discard_Rule_Survives_The_Journal_Round_Trip()
        {
            // The service decides from the loaded journal: the recorded temp path must still count as discarable after a restart.
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            LibraryJournalStore store = new LibraryJournalStore(dir);
            Guid lib = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(lib);
            Temp(Job(journal, "M.mkv", JobState.Review), Path.Combine(dir, "M.mkv.hbpart"));
            Temp(Job(journal, "N.mkv", JobState.Completed), Path.Combine(dir, "N.mkv.hbpart"));
            store.Save(journal);

            LibraryJournal loaded = store.Load(lib);
            Assert.True(QueueHandoffRules.CanDiscardOutput(Assert.Single(loaded.Jobs, j => j.RelativePath == "M.mkv")));
            Assert.False(QueueHandoffRules.CanDiscardOutput(Assert.Single(loaded.Jobs, j => j.RelativePath == "N.mkv")));
        }
    }
}
