namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;
    using System.Text;

    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    public class SafeReplacerTests
    {
        private const string OriginalBytes = "ORIGINAL-CONTENT";
        private const string OutputBytes = "ENCODED-CONTENT-LONGER";

        private static string Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            return path;
        }

        private static ReplaceRequest Request(string source, string temp, string final, string backup, long sourceSize, DateTime mtime, long outputSize) => new ReplaceRequest
        {
            SourcePath = source, SourceSize = sourceSize, SourceLastWriteUtc = mtime, TempOutputPath = temp, ExpectedOutputSize = outputSize,
            FinalOutputPath = final, BackupPath = backup, RenameAttempts = 1, RenameRetryDelayMs = 0,
        };

        [Fact]
        public void Happy_Path_Same_Extension()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);
            Assert.Equal(OutputBytes, File.ReadAllText(source));                 // new file in place
            Assert.Equal(OriginalBytes, File.ReadAllText(backup));               // original preserved
            Assert.False(File.Exists(temp));                                     // temp consumed
        }

        [Fact]
        public void Happy_Path_New_Extension()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Path.Combine(lib.Root, "Movie.mkv");
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);
            Assert.False(File.Exists(source));
            Assert.Equal(OutputBytes, File.ReadAllText(final));
            Assert.Equal(OriginalBytes, File.ReadAllText(backup));
        }

        [Fact]
        public void Source_Size_Changed_Aborts_And_Touches_Nothing()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes + "X");   // grew after the job was created
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, File.GetLastWriteTimeUtc(source), OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Equal(OriginalBytes + "X", File.ReadAllText(source));
            Assert.Equal(OutputBytes, File.ReadAllText(temp));
            Assert.False(File.Exists(backup));
        }

        [Fact]
        public void Source_Mtime_Changed_Aborts()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");
            DateTime recorded = File.GetLastWriteTimeUtc(source).AddMinutes(-5);

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, recorded, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));
            Assert.False(File.Exists(backup));
        }

        [Fact]
        public void Missing_Or_Wrong_Size_Temp_Aborts()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult missing = SafeReplacer.Replace(Request(source, Path.Combine(lib.Root, "nope.hbpart"), source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));
            Assert.Equal(ReplaceOutcome.Aborted, missing.Outcome);

            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            ReplaceResult wrongSize = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length + 1));
            Assert.Equal(ReplaceOutcome.Aborted, wrongSize.Outcome);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));
            Assert.Equal(OutputBytes, File.ReadAllText(temp));
        }

        [Fact]
        public void Existing_Backup_Path_Is_Never_Overwritten()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Write(Path.Combine(lib.Root, "_backup", "Movie.mkv"), "PRECIOUS-OLDER-BACKUP");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Equal("PRECIOUS-OLDER-BACKUP", File.ReadAllText(backup));
            Assert.Equal(OriginalBytes, File.ReadAllText(source));
        }

        [Fact]
        public void Existing_Final_Path_With_Different_Name_Aborts_Before_Moving_Original()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Write(Path.Combine(lib.Root, "Movie.mkv"), "UNRELATED-EXISTING-FILE");
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Equal("UNRELATED-EXISTING-FILE", File.ReadAllText(final));
            Assert.Equal(OriginalBytes, File.ReadAllText(source));
        }

        [Fact]
        public void Rename_Failure_Rolls_Back_Original_From_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Path.Combine(lib.Root, "Movie.mkv");
            Directory.CreateDirectory(final);                                   // a directory where a file must go: rename will fail
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.RolledBack, r.Outcome);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));                 // original restored
            Assert.False(File.Exists(backup));                                     // backup consumed by the rollback
            Assert.Equal(OutputBytes, File.ReadAllText(temp));                     // output kept for inspection
        }

        [Fact]
        public void Cross_Volume_Path_Copies_Verifies_Then_Deletes_Source()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.SameVolume = (a, b) => false;                                   // force the copy branch on one disk

            ReplaceResult r = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);
            Assert.Equal(OutputBytes, File.ReadAllText(source));
            Assert.Equal(OriginalBytes, File.ReadAllText(backup));
        }
    }
}
