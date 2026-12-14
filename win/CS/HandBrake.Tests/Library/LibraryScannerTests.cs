namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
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
    }
}
