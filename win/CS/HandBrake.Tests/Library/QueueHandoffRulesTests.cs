namespace HandBrake.Tests.Library
{
    using System;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;

    using Xunit;

    public class QueueHandoffRulesTests
    {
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
    }
}
