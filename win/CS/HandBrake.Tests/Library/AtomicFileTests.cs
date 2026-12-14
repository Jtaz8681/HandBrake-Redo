namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library;

    using Xunit;

    public class AtomicFileTests
    {
        private static string NewPath() => Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"), "journal.json");

        [Fact]
        public void First_Write_Creates_File_And_Leaves_No_Temp()
        {
            string path = NewPath();
            AtomicFile.WriteAllText(path, "first");
            Assert.Equal("first", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void Second_Write_Replaces_Content_And_Leaves_No_Temp()
        {
            string path = NewPath();
            AtomicFile.WriteAllText(path, "old");
            AtomicFile.WriteAllText(path, "new");
            Assert.Equal("new", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void Stale_Temp_From_An_Interrupted_Write_Is_Consumed()
        {
            string path = NewPath();
            AtomicFile.WriteAllText(path, "old");
            File.WriteAllText(path + ".tmp", "garbage from an interrupted write");
            AtomicFile.WriteAllText(path, "new");
            Assert.Equal("new", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void Failed_Write_Never_Damages_The_Previous_Journal()
        {
            string path = NewPath();
            AtomicFile.WriteAllText(path, "old");

            // Make the temp slot unusable: the write must fail, and the last good journal must survive untouched.
            Directory.CreateDirectory(path + ".tmp");
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));
            Assert.Equal("old", File.ReadAllText(path));
        }
    }
}
