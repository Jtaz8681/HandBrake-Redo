namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Scanning;

    using Xunit;

    public class LibraryScannerTests
    {
        private static LibraryDefinition Definition(int depth, params string[] excludes) => new LibraryDefinition
        {
            RootPath = string.Empty, MaxDepth = depth, MinimumFileSizeMb = 1, ExcludePatterns = excludes.ToList(),
        };

        [Fact]
        public void Depth_Zero_Returns_Only_Root_Files()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv");
            lib.Touch("sub/b.mkv");
            LibraryDefinition def = Definition(0);
            def.RootPath = lib.Root;
            List<ScannedFile> files = LibraryScanner.Enumerate(def).ToList();
            Assert.Equal(new[] { "a.mkv" }, files.Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Depth_One_Includes_One_Subfolder_Level()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv");
            lib.Touch("sub/b.mkv");
            lib.Touch("sub/deep/c.mkv");
            LibraryDefinition def = Definition(1);
            def.RootPath = lib.Root;
            List<ScannedFile> files = LibraryScanner.Enumerate(def).ToList();
            Assert.Equal(new[] { "a.mkv", "sub/b.mkv" }, files.Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Depth_Two_Includes_Exactly_Two_Levels()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("root.mkv");
            lib.Touch("l1/one.mkv");
            lib.Touch("l1/l2/two.mkv");
            lib.Touch("l1/l2/l3/three.mkv");
            LibraryDefinition def = Definition(2);
            def.RootPath = lib.Root;
            Assert.Equal(
                new[] { "l1/l2/two.mkv", "l1/one.mkv", "root.mkv" },
                LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Depth_Unlimited_Descends_Fully()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv");
            lib.Touch("x/y/z/c.mkv");
            LibraryDefinition def = Definition(-1);
            def.RootPath = lib.Root;
            Assert.Equal(2, LibraryScanner.Enumerate(def).Count);
        }

        [Fact]
        public void Only_Listed_Extensions_And_Size_Above_Minimum()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("a.mkv");
            lib.Touch("b.txt");
            lib.Touch("tiny.mp4", sizeMb: 0);
            LibraryDefinition def = Definition(-1);
            def.RootPath = lib.Root;
            Assert.Equal(new[] { "a.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
        }

        [Fact]
        public void Excludes_By_Folder_Name_File_Glob_And_Relative_Path()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("Movie.mkv");
            lib.Touch("Extras/Feature.mkv");
            lib.Touch("Movie.sample.mkv");
            lib.Touch("Season 01/Ep.mkv");
            LibraryDefinition def = Definition(-1, "Extras", "*.sample.*", "Season 01/Ep.mkv");
            def.RootPath = lib.Root;
            Assert.Equal(new[] { "Movie.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
        }

        [Theory]
        [InlineData("b/c", false)]      // a folder pattern is a single folder name, never a partial path
        [InlineData("*/b/c/*", true)]   // to match a sub-path, the user has to supply a glob
        public void MultiSegment_Partial_Path_Needs_A_Glob(string pattern, bool excluded)
        {
            Assert.Equal(excluded, ExclusionFilter.IsExcluded(Definition(-1, pattern), "a/b/c/d.mkv"));
        }

        [Theory]
        [InlineData("****************************************")]                      // 40 consecutive '*': matches outright
        [InlineData("****************************************z")]                   // 40 consecutive '*' with a trailing absent literal
        [InlineData("*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*z")]  // repeated '*a' + absent literal: backtracks exponentially without the timeout
        public void Pathological_Glob_Pattern_Does_Not_Hang(string pattern)
        {
            // Every pattern is evaluated per file and per parent folder on every scan, so a user glob must never
            // stall the monitor: each row has to return well inside 5 s (a timeout counts as not excluded).
            string name = new string('a', 296) + ".mkv";   // 300 characters
            Stopwatch stopwatch = Stopwatch.StartNew();
            ExclusionFilter.IsExcluded(Definition(-1, pattern), name);
            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"IsExcluded took {stopwatch.ElapsedMilliseconds} ms");
        }

        [Fact]
        public void Files_Are_Sorted_And_Carry_Size_And_Timestamp()
        {
            using TempLibrary lib = new TempLibrary();
            DateTime stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            lib.Touch("z.mkv", sizeMb: 1, lastWriteUtc: stamp);
            lib.Touch("a.mkv", sizeMb: 1, lastWriteUtc: stamp);
            LibraryDefinition def = Definition(0);
            def.RootPath = lib.Root;
            List<ScannedFile> files = LibraryScanner.Enumerate(def).ToList();
            Assert.Equal("a.mkv", files[0].RelativePath);
            Assert.Equal(1L * 1024 * 1024, files[0].Size);
            Assert.Equal(stamp, files[0].LastWriteUtc);
        }

        [Fact]
        public void Missing_Root_Is_Reported_And_Returns_Empty()
        {
            string root = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"), "does-not-exist");
            LibraryDefinition def = Definition(-1);
            def.RootPath = root;
            List<string> reported = new List<string>();
            Assert.Empty(LibraryScanner.Enumerate(def, reported.Add));
            Assert.Equal(new[] { root }, reported);
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public void Empty_Root_Is_Reported_And_Returns_Empty(string rootPath)
        {
            LibraryDefinition def = Definition(-1);
            def.RootPath = rootPath;
            List<string> reported = new List<string>();
            Assert.Empty(LibraryScanner.Enumerate(def, reported.Add));
            Assert.Equal(new[] { string.Empty }, reported);
        }

        [Fact]
        public void Symlink_Dir_And_File_Are_Skipped()
        {
            using TempLibrary lib = new TempLibrary();
            lib.Touch("real.mkv");

            string outside = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(outside, "linkeddir"));
            File.WriteAllBytes(Path.Combine(outside, "linked.mkv"), new byte[2 * 1024 * 1024]);
            File.WriteAllBytes(Path.Combine(outside, "linkeddir", "inner.mkv"), new byte[2 * 1024 * 1024]);
            try
            {
                try
                {
                    Directory.CreateSymbolicLink(Path.Combine(lib.Root, "linkdir"), Path.Combine(outside, "linkeddir"));
                    File.CreateSymbolicLink(Path.Combine(lib.Root, "link.mkv"), Path.Combine(outside, "linked.mkv"));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    return; // Windows without the symlink privilege (or a file system without symlinks): nothing to assert here.
                }

                LibraryDefinition def = Definition(-1);
                def.RootPath = lib.Root;
                Assert.Equal(new[] { "real.mkv" }, LibraryScanner.Enumerate(def).Select(f => f.RelativePath).ToArray());
            }
            finally
            {
                try { Directory.Delete(outside, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
