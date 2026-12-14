namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;

    using Xunit;

    public class LibraryJournalTests
    {
        private static readonly DateTime Stamp = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static string StoreDir() => Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));

        [Fact]
        public void Save_Then_Load_RoundTrips_Job()
        {
            LibraryJournalStore store = new LibraryJournalStore(StoreDir());
            Guid lib = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(lib);
            LibraryJob job = journal.Add(new ScannedFile(@"Z:\lib\Movie.mkv", "Movie.mkv", 1234, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)), "Fast 1080p30", DateTime.UtcNow);
            job.State = JobState.Queued;
            job.QueueTaskId = "abc";
            job.Verification.Passed = true;
            job.Verification.Issues.Add(new VerificationIssue { Message = "ok" });
            store.Save(journal);

            LibraryJournal loaded = store.Load(lib);
            Assert.Single(loaded.Jobs);
            Assert.Equal(JobState.Queued, loaded.Jobs[0].State);
            Assert.Equal("abc", loaded.Jobs[0].QueueTaskId);
            Assert.Equal("Movie.mkv", loaded.Jobs[0].RelativePath);
            Assert.True(loaded.Jobs[0].Verification.Passed);
            Assert.Equal(1234, loaded.Jobs[0].SourceSize);
            Assert.NotEqual(Guid.Empty, loaded.LibraryId);
        }

        [Fact]
        public void Load_Missing_File_Returns_Empty_Journal()
        {
            LibraryJournalStore store = new LibraryJournalStore(StoreDir());
            LibraryJournal journal = store.Load(Guid.NewGuid());
            Assert.Empty(journal.Jobs);
        }

        [Fact]
        public void Load_Corrupt_File_Is_Moved_Aside_And_Does_Not_Throw()
        {
            string dir = StoreDir();
            Guid lib = Guid.NewGuid();
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, lib.ToString("N") + ".journal.json"), "{ this is not json");

            LibraryJournalStore store = new LibraryJournalStore(dir);
            LibraryJournal journal = store.Load(lib);
            Assert.Empty(journal.Jobs);
            Assert.Single(Directory.GetFiles(dir, "*.corrupt-*"));
        }

        [Fact]
        public void Load_Two_Corrupt_Journals_Of_The_Same_Library_Within_One_Second_Are_Both_Preserved()
        {
            string dir = StoreDir();
            Guid lib = Guid.NewGuid();
            Directory.CreateDirectory(dir);
            LibraryJournalStore store = new LibraryJournalStore(dir);
            string path = store.GetJournalPath(lib);

            File.WriteAllText(path, "{ corrupt one");
            Assert.Empty(store.Load(lib).Jobs);
            File.WriteAllText(path, "{ corrupt two");                                // broken again within the same second
            Assert.Empty(store.Load(lib).Jobs);

            Assert.False(File.Exists(path));
            string[] preserved = Directory.GetFiles(dir, lib.ToString("N") + ".journal.json.corrupt-*");
            Assert.Equal(2, preserved.Length);
            Assert.Single(preserved, f => File.ReadAllText(f).Contains("corrupt one"));
            Assert.Single(preserved, f => File.ReadAllText(f).Contains("corrupt two"));
        }

        /// <summary>Fail-stop: a directory where the journal file should be is not "no journal"; Start() must refuse that library instead of re-processing every file.</summary>
        [Fact]
        public void Load_With_A_Directory_At_The_Journal_Path_Throws_InvalidOperationException()
        {
            string dir = StoreDir();
            Guid lib = Guid.NewGuid();
            LibraryJournalStore store = new LibraryJournalStore(dir);
            Directory.CreateDirectory(store.GetJournalPath(lib));                     // File.Exists reports false for it
            Assert.False(File.Exists(store.GetJournalPath(lib)));

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => store.Load(lib));

            Assert.Contains("is a directory", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(store.GetJournalPath(lib), ex.Message);
        }

        [Fact]
        public void Load_Drops_Null_History_Entries_Like_Null_Jobs()
        {
            string dir = StoreDir();
            Guid lib = Guid.NewGuid();
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, lib.ToString("N") + ".journal.json"),
                "{\"SchemaVersion\":1,\"Jobs\":[{\"Id\":\"x\",\"RelativePath\":\"a.mkv\",\"History\":[null,{\"Message\":\"kept\"},null]},null]}");

            LibraryJournal journal = new LibraryJournalStore(dir).Load(lib);

            LibraryJob job = Assert.Single(journal.Jobs);
            JobEvent kept = Assert.Single(job.History);
            Assert.Equal("kept", kept.Message);
        }

        [Fact]
        public void IsProcessed_Own_Output_With_Null_OutputLastWriteUtc_Falls_Back_To_The_Live_Output_Mtime()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Path.Combine(lib.Root, "M.mkv");
            File.WriteAllText(output, new string('y', 4000));
            DateTime written = new DateTime(2026, 6, 1, 10, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(output, written);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 5000, Stamp), "p", Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = 4000;
            done.OutputLastWriteUtc = null;                                        // recovery could not stat the file / older journal
            ScannedFile ourOutput = new ScannedFile(output, "M.mkv", 4000, written);

            Assert.True(JournalIndex.IsProcessed(journal, ourOutput));           // recognised by the live mtime: never re-encode our own output
            Assert.True(JournalIndex.IsProcessed(journal, ourOutput, "other"));

            // The fallback is still an identity check, not a blanket "Completed counts": a changed output is re-evaluated.
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", 4001, written)));
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", 4000, written.AddSeconds(3))));

            // A different path with the same size/mtime is not our output either.
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(Path.Combine(lib.Root, "N.mkv"), "N.mkv", 4000, written)));

            // When the output file is gone there is no mtime to fall back to: not recognised (falls through to the source rule).
            File.Delete(output);
            Assert.False(JournalIndex.IsProcessed(journal, ourOutput));
        }

        [Fact]
        public void IsProcessed_Ignores_DryRun_Skips_And_Changed_Files()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            DateTime mtime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            LibraryJob done = journal.Add(new ScannedFile("a", "a.mkv", 10, mtime), "p", DateTime.UtcNow);
            done.State = JobState.Completed;
            LibraryJob dry = journal.Add(new ScannedFile("b", "b.mkv", 10, mtime), "p", DateTime.UtcNow);
            dry.State = JobState.Skipped;
            dry.DryRun = true;

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 10, mtime)));
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile("a", "a.mkv", 11, mtime)));        // size changed -> new file
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile("b", "b.mkv", 10, mtime)));        // dry-run skip
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile("c", "c.mkv", 10, mtime)));        // never seen
        }

        [Fact]
        public void FindByQueueTaskId_And_ByTempPath_Work_CaseInsensitively()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(@"Z:\Lib\M.mkv", "M.mkv", 1, DateTime.UtcNow), "p", DateTime.UtcNow);
            job.QueueTaskId = "Task-1";
            job.TempOutputPath = @"Z:\Lib\M.mkv.hbpart";
            Assert.Same(job, journal.FindByQueueTaskId("task-1"));
            Assert.Same(job, journal.FindByTempOutputPath(@"z:\lib\m.mkv.hbpart"));
            Assert.Null(journal.FindByTempOutputPath(@"Z:\Lib\Other.mkv.hbpart"));
        }

        [Fact]
        public void Prune_Drops_Old_Skipped_Jobs_But_Never_Active_Or_Failed()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            DateTime now = DateTime.UtcNow;
            LibraryJob oldSkip = journal.Add(new ScannedFile("a", "a.mkv", 1, now), "p", now.AddDays(-40));
            oldSkip.State = JobState.Skipped;
            LibraryJob oldFail = journal.Add(new ScannedFile("b", "b.mkv", 1, now), "p", now.AddDays(-40));
            oldFail.State = JobState.Failed;
            LibraryJob active = journal.Add(new ScannedFile("c", "c.mkv", 1, now), "p", now.AddDays(-40));
            active.State = JobState.Replacing;
            LibraryJob recent = journal.Add(new ScannedFile("d", "d.mkv", 1, now), "p", now.AddDays(-2));
            recent.State = JobState.Skipped;

            journal.Prune(now, TimeSpan.FromDays(30));
            Assert.Equal(3, journal.Jobs.Count);
            Assert.DoesNotContain(journal.Jobs, j => j.RelativePath == "a.mkv");
        }
    }
}
