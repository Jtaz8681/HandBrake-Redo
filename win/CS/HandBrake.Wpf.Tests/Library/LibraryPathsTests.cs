namespace HandBrake.Wpf.Tests.Library
{
    using System;

    using HandBrakeWPF.Services.Library;

    using Xunit;

    public class LibraryPathsTests
    {
        [Fact]
        public void Temp_Path_Sits_Beside_Source_And_Is_Not_A_Media_Extension()
        {
            Assert.Equal(@"Z:\L\Season 1\Movie.mkv.hbpart", LibraryPaths.TempOutputPath(@"Z:\L\Season 1\Movie.mkv", "mkv", p => false));
        }

        [Fact]
        public void Temp_Path_Collisions_Get_A_Unique_Suffix()
        {
            string path = LibraryPaths.TempOutputPath(@"Z:\L\Movie.mkv", "mkv", p => true);
            Assert.StartsWith(@"Z:\L\Movie.mkv.", path);
            Assert.EndsWith(".hbpart", path);
            Assert.NotEqual(@"Z:\L\Movie.mkv.hbpart", path);
        }

        [Fact]
        public void Final_Path_Keeps_The_Stem_And_Swaps_Extension()
        {
            Assert.Equal(@"Z:\L\Movie.mkv", LibraryPaths.FinalOutputPath(@"Z:\L\Movie.avi", "mkv"));
            Assert.Equal(@"Z:\L\Movie.mkv", LibraryPaths.FinalOutputPath(@"Z:\L\Movie.mkv", "mkv"));
        }

        [Fact]
        public void Backup_Path_Mirrors_The_Relative_Path_Under_Backup_Root()
        {
            Assert.Equal(@"Z:\B\Season 1\Movie.mkv", LibraryPaths.BackupPath(@"Z:\B", @"Z:\L", @"Z:\L\Season 1\Movie.mkv"));
        }

        [Fact]
        public void Unique_Backup_Path_Appends_A_Timestamp_When_The_Mirrored_Path_Is_Taken()
        {
            // Never overwrite an existing backup (invariant 7): a collision gets a dated name in the same folder.
            string path = LibraryPaths.UniqueBackupPath(@"Z:\B", @"Z:\L", @"Z:\L\Season 1\Movie.mkv", p => p == @"Z:\B\Season 1\Movie.mkv", new DateTime(2026, 12, 14, 9, 30, 15));
            Assert.Equal(@"Z:\B\Season 1\Movie.20261214093015.mkv", path);
        }

        [Fact]
        public void Unique_Backup_Path_Keeps_The_Mirrored_Path_When_It_Is_Free()
        {
            string path = LibraryPaths.UniqueBackupPath(@"Z:\B", @"Z:\L", @"Z:\L\Season 1\Movie.mkv", p => false, new DateTime(2026, 12, 14, 9, 30, 15));
            Assert.Equal(@"Z:\B\Season 1\Movie.mkv", path);
        }
    }
}
