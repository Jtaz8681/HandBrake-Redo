namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Scanning;

    using Xunit;

    [Collection("Attack")]
    public class StabilityTrackerAttackTests
    {
        private static ScannedFile File(string path, long size, DateTime mtime) => new ScannedFile(path, path, size, mtime);

        [Fact]
        public void Future_Mtime_Is_Never_Stable_Until_The_Clock_Reaches_It()
        {
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime future = clock.UtcNow.AddDays(3);            // NAS clock skew / Sonarr "air date" in the future
            List<ScannedFile> candidates = new List<ScannedFile> { File("a.mkv", 100, future) };
            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot>());

            StabilityResult first = tracker.Evaluate(candidates, 10, clock.UtcNow);
            StabilityResult second = tracker.Evaluate(candidates, 10, clock.UtcNow);
            StabilityResult third = tracker.Evaluate(candidates, 10, clock.UtcNow);

            Assert.Empty(first.Stable);
            Assert.Empty(second.Stable);
            Assert.Empty(third.Stable);                            // conservative: never grabbed early (but also: never logged)

            StabilityResult later = tracker.Evaluate(candidates, 10, future.AddMinutes(11));
            Assert.Single(later.Stable);
        }

        [Fact]
        public void Shrink_Back_To_Previous_Size_And_Mtime_After_A_Change_Is_Not_Stable()
        {
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime t1 = clock.UtcNow.AddHours(-2);
            DateTime t2 = clock.UtcNow.AddHours(-1);
            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot>());

            tracker.Evaluate(new List<ScannedFile> { File("a.mkv", 100, t1) }, 10, clock.UtcNow);          // scan 1
            Assert.Empty(tracker.Evaluate(new List<ScannedFile> { File("a.mkv", 150, t2) }, 10, clock.UtcNow).Stable);   // scan 2: changed
            StabilityResult scan3 = tracker.Evaluate(new List<ScannedFile> { File("a.mkv", 100, t1) }, 10, clock.UtcNow);  // scan 3: back to the old identity

            Assert.Empty(scan3.Stable);                            // the intermediate change must still defer the file
            Assert.Single(scan3.Deferred);
        }

        [Fact]
        public void Change_And_Revert_Entirely_Between_Two_Scans_Is_Indistinguishable_Documented_Limit()
        {
            // A file modified and restored (same bytes, same size, same mtime) between two scans looks identical. This is
            // inherent to size+mtime tracking; the identity check in SafeReplacer has the same limit.
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime t1 = clock.UtcNow.AddHours(-2);
            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot>());
            tracker.Evaluate(new List<ScannedFile> { File("a.mkv", 100, t1) }, 10, clock.UtcNow);
            Assert.Single(tracker.Evaluate(new List<ScannedFile> { File("a.mkv", 100, t1) }, 10, clock.UtcNow).Stable);
        }

        [Fact]
        public void Snapshot_RoundTrip_Keeps_Mtime_Exact()
        {
            string path = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"), "snap.json");
            DateTime stamp = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddTicks(1234567);
            StabilityTracker.Save(path, new Dictionary<string, FileSnapshot> { { "x/y.mkv", new FileSnapshot(7, stamp) } });

            Dictionary<string, FileSnapshot> loaded = StabilityTracker.Load(path);
            StabilityResult result = new StabilityTracker(loaded).Evaluate(new List<ScannedFile> { File("p", 7, stamp) , new ScannedFile("p", "x/y.mkv", 7, stamp) }, 0, stamp.AddMinutes(1));

            Assert.Single(result.Stable);
            Assert.Equal(stamp, loaded["x/y.mkv"].LastWriteUtc);
            Assert.Equal(DateTimeKind.Utc, loaded["x/y.mkv"].LastWriteUtc.Kind);
        }
    }

    [Collection("Attack")]
    public class LibraryScannerAttackTests
    {
        private static LibraryDefinition Definition(int depth, long minMb, params string[] excludes) => new LibraryDefinition
        {
            RootPath = string.Empty, MaxDepth = depth, MinimumFileSizeMb = minMb, ExcludePatterns = excludes.ToList(),
        };

        [Fact]
        public void Junction_Loop_Inside_The_Library_Is_Not_Followed()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv", sizeMb: 1);
            lib.Touch("sub/b.mkv", sizeMb: 1);
            string loop = Path.Combine(lib.Root, "loop");
            if (!AttackFs.TryCreateJunction(loop, lib.Root))
            {
                Assert.True(false, "could not create a junction on this host");
            }

            try
            {
                LibraryDefinition def = Definition(-1, 1);
                def.RootPath = lib.Root;
                List<string> listed = LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToList();

                Assert.Equal(new[] { "a.mkv", "sub/b.mkv" }, listed);       // nothing under loop/, and it terminated
            }
            finally
            {
                AttackFs.RemoveLink(loop);
            }
        }

        [Fact]
        public void Junction_To_An_External_Folder_Cannot_Escape_The_Library()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv", sizeMb: 1);
            using TempLibrary outside = new TempLibrary();
            outside.Touch("secret.mkv", sizeMb: 1);
            string link = Path.Combine(lib.Root, "elsewhere");
            Assert.True(AttackFs.TryCreateJunction(link, outside.Root), "could not create a junction on this host");

            try
            {
                LibraryDefinition def = Definition(-1, 1);
                def.RootPath = lib.Root;
                Assert.Equal(new[] { "a.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
            }
            finally
            {
                AttackFs.RemoveLink(link);
            }
        }

        [Fact]
        public void Zero_Byte_Media_File_Is_Ignored_By_The_Default_Minimum_Size()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("empty.mkv", sizeMb: 0);
            lib.Touch("real.mkv", sizeMb: 1);
            LibraryDefinition def = Definition(0, 1);
            def.RootPath = lib.Root;
            Assert.Equal(new[] { "real.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Zero_Byte_Media_File_With_Minimum_Zero_Is_Listed()
        {
            // The validator allows MinimumFileSizeMb = 0 (and even negative values): a 0-byte file is then a candidate.
            using TempLibrary lib = new TempLibrary();
            lib.Touch("empty.mkv", sizeMb: 0);
            LibraryDefinition def = Definition(0, 0);
            def.RootPath = lib.Root;
            Assert.Equal(new[] { "empty.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Path_Longer_Than_260_Chars_Is_Enumerated()
        {
            using TempLibrary lib = new TempLibrary();
            string relative = string.Join("/", Enumerable.Range(1, 8).Select(i => "folder-with-a-long-name-number-" + i));
            string full = lib.Touch(relative + "/deep.mkv", sizeMb: 1);
            Assert.True(full.Length > 260, "test setup: path must exceed MAX_PATH, was " + full.Length);

            LibraryDefinition def = Definition(-1, 1);
            def.RootPath = lib.Root;
            List<string> accessErrors = new List<string>();
            List<string> listed = LibraryScanner.Enumerate(def, accessErrors.Add).Select(f => f.RelativePath).ToList();

            Assert.Empty(accessErrors);
            Assert.Single(listed);
            Assert.Equal("deep.mkv", Path.GetFileName(listed[0]));
        }

        [Fact]
        public void Root_Itself_Is_A_Junction_Still_Enumerates()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv", sizeMb: 1);
            using TempLibrary linkRoot = new TempLibrary();
            string link = Path.Combine(linkRoot.Root, "root-link");
            Assert.True(AttackFs.TryCreateJunction(link, lib.Root), "could not create a junction on this host");
            try
            {
                LibraryDefinition def = Definition(-1, 1);
                def.RootPath = link;
                Assert.Equal(new[] { "a.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
            }
            finally
            {
                AttackFs.RemoveLink(link);
            }
        }

        /// <summary>
        /// Wave 3 re-review: runs on Linux, where File.CreateSymbolicLink needs no elevation (it was a skipped test waiting for an
        /// elevated Windows host). Windows still self-skips: a file symlink needs elevation or Developer Mode there, and the
        /// junction and hardlink variants run instead.
        /// </summary>
        [Fact]
        public void File_Symlink_In_The_Library_Should_Be_Skipped_Like_Directories()
        {
            if (System.OperatingSystem.IsWindows()) { return; }   // file symlinks need elevation / Developer Mode on Windows: the junction and hardlink variants run there

            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv", sizeMb: 1);
            using TempLibrary elsewhere = new TempLibrary();
            string target = elsewhere.Touch("target.mkv", sizeMb: 1);
            string link = Path.Combine(lib.Root, "linked.mkv");
            if (!AttackFs.TryCreateFileSymlink(link, target))
            {
                return;                                                             // this host cannot create a file symlink
            }

            Assert.Equal(target, new FileInfo(link).LinkTarget);                    // precondition: the library entry IS a link

            try
            {
                LibraryDefinition def = Definition(0, 1);
                def.RootPath = lib.Root;
                List<string> listed = LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToList();

                Assert.Equal(new[] { "a.mkv" }, listed);                    // expected: reparse-point files skipped like reparse-point folders
            }
            finally
            {
                AttackFs.RemoveLink(link);
            }
        }
    }
}
