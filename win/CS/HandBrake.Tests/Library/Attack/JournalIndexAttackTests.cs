namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;

    using Xunit;

    /// <summary>Orderings of journal entries that could make the monitor re-queue a converted file or ignore an unprocessed one.</summary>
    [Collection("Attack")]
    public class JournalIndexAttackTests
    {
        private static readonly DateTime Mtime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

        // ------------------------------------------------------------------ HELD-UP CHECKS

        [Fact]
        public void DryRun_Skip_Followed_By_Completed_For_The_Same_File_Is_Processed()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob dry = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            dry.State = JobState.Skipped;
            dry.DryRun = true;
            LibraryJob done = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            done.State = JobState.Completed;

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 10, Mtime)));
        }

        [Fact]
        public void Completed_Followed_By_DryRun_Skip_For_The_Same_File_Is_Processed()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            done.State = JobState.Completed;
            LibraryJob dry = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            dry.State = JobState.Skipped;
            dry.DryRun = true;

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 10, Mtime)));
        }

        [Fact]
        public void DryRun_Skip_Alone_Is_Reevaluated()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob dry = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            dry.State = JobState.Skipped;
            dry.DryRun = true;

            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 10, Mtime)));
        }

        [Fact]
        public void Failed_Job_With_A_Changed_Source_Is_Reevaluated()
        {
            // Sonarr upgraded the file after a "source changed" failure: the new file has a new identity.
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob failed = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "p", Now);
            failed.State = JobState.Failed;

            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 12, Mtime.AddHours(1))));
        }

        [Fact]
        public void Prune_Never_Removes_Completed_Entries_That_Still_Reference_A_Backup()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = journal.Add(new ScannedFile("a", "a.mkv", 1, Now), "p", Now.AddDays(-400));
            done.State = JobState.Completed;
            done.BackupPath = @"Z:\b\a.mkv";
            LibraryJob review = journal.Add(new ScannedFile("b", "b.mkv", 1, Now), "p", Now.AddDays(-400));
            review.State = JobState.Review;

            journal.Prune(Now, TimeSpan.FromDays(30));

            Assert.Equal(2, journal.Jobs.Count);
        }

        // ------------------------------------------------------------------ FINDINGS

        /// <summary>
        /// FINDING: dry-run skip entries are re-evaluated every cycle (by design) but RunCycle then calls journal.Add
        /// again, so one new Skipped/DryRun entry is appended per file per scan interval (96/day) for as long as
        /// dry run stays on. Prune only removes them after 30 days: ~2,900 entries per file in the journal at steady
        /// state, all re-written (and shown in the UI) on every save.
        /// FIX validated: RunCycle must consult LibraryJournal.FindDryRunSkip(file) before journal.Add (second loop below).
        /// </summary>
        [Fact]
        public void Repeated_DryRun_Cycles_Do_Not_Accumulate_Duplicate_Skipped_Entries()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            ScannedFile file = new ScannedFile("a", "a.mkv", 10, Mtime);

            // (a) Exactly what the plan's LibraryMonitorService.RunCycle does: 3 entries after 3 cycles.
            for (int cycle = 0; cycle < 3; cycle++)
            {
                if (JournalIndex.IsProcessed(journal, file))
                {
                    continue;
                }

                LibraryJob job = journal.Add(file, "p", Now.AddMinutes(15 * cycle));
                job.DryRun = true;
                job.Transition(JobState.Skipped, "Dry run: would convert", Now.AddMinutes(15 * cycle));
                job.CompletedUtc = Now.AddMinutes(15 * cycle);
                journal.Prune(Now.AddMinutes(15 * cycle), TimeSpan.FromDays(30));
            }

            Assert.Equal(3, journal.Jobs.Count(j => j.RelativePath == "a.mkv"));   // observed on the plan's code

            // (b) With the fix: the existing dry-run record is reused, nothing new is appended.
            for (int cycle = 3; cycle < 6; cycle++)
            {
                if (JournalIndex.IsProcessed(journal, file) || journal.FindDryRunSkip(file) != null)
                {
                    continue;
                }

                LibraryJob job = journal.Add(file, "p", Now.AddMinutes(15 * cycle));
                job.DryRun = true;
                job.Transition(JobState.Skipped, "Dry run: would convert", Now.AddMinutes(15 * cycle));
            }

            Assert.Equal(3, journal.Jobs.Count(j => j.RelativePath == "a.mkv"));   // no growth
            Assert.NotNull(journal.FindDryRunSkip(file));
        }

        /// <summary>
        /// FINDING: the monitor does not recognise its OWN output. After a Completed same-extension replace the file
        /// at the path has (OutputSize, OutputLastWriteUtc), which no journal entry matches, so it is re-evaluated by
        /// DecisionEngine every time. If the compliance check does not recognise the output (SkipIfAlreadyCompliant
        /// = false, an unmapped codec name, or audio not in CompliantAudioCodecs) the file is converted AGAIN, and
        /// again: each generation is moved to a fresh backup and deleted by retention 30 days later, so after 30 days
        /// only a multi-generation lossy encode remains.
        /// FIX validated: IsProcessed now also matches a Completed job's output identity (size + mtime + final path).
        /// </summary>
        [Fact]
        public void Monitor_Own_Completed_Output_Must_Be_Recognised_As_Processed()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = journal.Add(new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1000, Mtime), "p", Now);
            done.State = JobState.Completed;
            done.FinalOutputPath = @"Z:\L\M.mkv";
            done.OutputSize = 700;
            done.OutputLastWriteUtc = Mtime.AddDays(1);        // set by LibraryMonitorService.Replace after the swap
            done.Verification.Passed = true;

            ScannedFile ourOutput = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 700, Mtime.AddDays(1));

            Assert.True(JournalIndex.IsProcessed(journal, ourOutput));   // never auto-convert a file we produced

            // ...but a different file at the same path (Sonarr upgrade) is still evaluated.
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 900, Mtime.AddDays(2))));
            // ...and a user-restored original (source identity again) is NOT swallowed by the output rule.
            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1000, Mtime)), "documents: a restored original still matches the Completed job's SOURCE identity (see report)");
        }

        /// <summary>
        /// FINDING: "processed" ignores which preset a Skipped entry was evaluated against. Switching the library's
        /// preset (e.g. x265 -> AV1) leaves every "Already compliant" file ignored until Prune drops the entry (<= 30 days).
        /// FIX validated: IsProcessed takes the current preset name; skips decided under another preset are re-evaluated.
        /// </summary>
        [Fact]
        public void Skipped_Under_A_Different_Preset_Must_Be_Reevaluated()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob skipped = journal.Add(new ScannedFile("a", "a.mkv", 10, Mtime), "H.265 MKV 1080p", Now);
            skipped.State = JobState.Skipped;                  // "Already mkv/hevc"
            skipped.CompletedUtc = Now;

            // The user now edits the library to use the "AV1 MKV 2160p" preset. The file is still hevc -> should convert.
            ScannedFile unchangedFile = new ScannedFile("a", "a.mkv", 10, Mtime);

            Assert.False(JournalIndex.IsProcessed(journal, unchangedFile, "AV1 MKV 2160p"));
            Assert.True(JournalIndex.IsProcessed(journal, unchangedFile, "H.265 MKV 1080p"));   // same preset: still processed
        }

        /// <summary>
        /// FINDING: a hand-edited / partially-written journal containing a null job entry makes LibraryJournalStore.Load
        /// throw NullReferenceException (only JsonException is caught), which propagates out of LibraryMonitorService.Start().
        /// </summary>
        [Fact]
        public void Store_Load_With_A_Null_Job_Entry_Does_Not_Throw()
        {
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Guid lib = Guid.NewGuid();
            Directory.CreateDirectory(dir);
            LibraryJournalStore store = new LibraryJournalStore(dir);
            File.WriteAllText(store.GetJournalPath(lib), "{\"SchemaVersion\":1,\"Jobs\":[null]}");

            LibraryJournal journal = store.Load(lib);          // expected: corrupt journal is set aside, empty journal returned

            Assert.Equal(lib, journal.LibraryId);
            Assert.Empty(journal.Jobs);
        }

        [Fact]
        public void Store_Load_With_An_Empty_Object_Does_Not_Throw()
        {
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Guid lib = Guid.NewGuid();
            Directory.CreateDirectory(dir);
            LibraryJournalStore store = new LibraryJournalStore(dir);
            File.WriteAllText(store.GetJournalPath(lib), "{}");

            LibraryJournal journal = store.Load(lib);

            Assert.Empty(journal.Jobs);
        }
    }
}
