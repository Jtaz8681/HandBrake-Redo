namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;
    using System.Text;
    using System.Threading;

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

        /// <summary>A logging delegate must never decide the outcome of a replace: a throwing sink (disposed writer, full disk) is swallowed and the rollback still runs.</summary>
        [Theory]
        [InlineData(false)]                                                            // e.g. a disposed sink
        [InlineData(true)]                                                             // e.g. the logger's own disk is full
        public void Log_Throwing_During_Rename_Retries_Still_Rolls_Back(bool loggerThrowsIoError)
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Path.Combine(lib.Root, "Movie.mkv");
            Directory.CreateDirectory(final);                                   // a directory where a file must go: every rename attempt fails
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceRequest request = Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.RenameAttempts = 2;
            request.RenameRetryDelayMs = 1;
            request.Log = s => throw (loggerThrowsIoError ? (Exception)new IOException("logger disk full") : new InvalidOperationException("logger down"));

            ReplaceResult r = null;
            Exception thrown = Record.Exception(() => r = SafeReplacer.Replace(request));

            Assert.Null(thrown);
            Assert.Equal(ReplaceOutcome.RolledBack, r.Outcome);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));                 // original restored by the rollback
            Assert.False(File.Exists(backup));                                     // backup consumed by the rollback
            Assert.Equal(OutputBytes, File.ReadAllText(temp));                     // output kept for inspection
        }

        /// <summary>
        /// Anything else that escapes the rename retry loop (here: the retry delay interrupted) must still put the original
        /// back before the exception reaches the caller; the original never stays in the backup folder without a rollback attempt.
        /// </summary>
        [Fact]
        public void Unexpected_Exception_During_Rename_Retries_Still_Rolls_Back_And_Propagates()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Path.Combine(lib.Root, "Movie.mkv");
            Directory.CreateDirectory(final);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            using ManualResetEventSlim firstFailureLogged = new ManualResetEventSlim(false);
            ReplaceRequest request = Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.RenameAttempts = 2;
            request.RenameRetryDelayMs = 30_000;                                   // the interrupt lands inside this delay
            request.Log = s => firstFailureLogged.Set();

            Exception thrown = null;
            Thread worker = new Thread(() => thrown = Record.Exception(() => SafeReplacer.Replace(request)));
            worker.Start();
            Assert.True(firstFailureLogged.Wait(TimeSpan.FromSeconds(10)), "the rename retry loop was never reached");
            worker.Interrupt();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)), "Replace did not return after the interrupt");

            Assert.True(thrown is ThreadInterruptedException, "thrown=" + thrown?.GetType().Name);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));                 // restored by the finally before the exception escaped
            Assert.False(File.Exists(backup));
            Assert.Equal(OutputBytes, File.ReadAllText(temp));
        }

        /// <summary>The scanner records a symlink's own stat, so size + mtime would accept it; a link is never moved to the backup folder.</summary>
        [Fact]
        public void Source_Is_A_Symbolic_Link_Aborts_Before_Anything_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string target = Write(Path.Combine(lib.Root, "target", "real.mkv"), OriginalBytes);
            string link = Path.Combine(lib.Root, "Movie.mkv");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return;                                                             // no symlink privilege on this host
            }

            FileInfo recorded = new FileInfo(link);                                 // what the scanner would have recorded (lstat)
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult r = SafeReplacer.Replace(Request(link, temp, link, backup, recorded.Length, recorded.LastWriteTimeUtc, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Contains("symbolic link", r.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(target, new FileInfo(link).LinkTarget);                    // the link is untouched ...
            Assert.Equal(OriginalBytes, File.ReadAllText(target));                   // ... and so is the file it points to
            Assert.False(File.Exists(backup));
            Assert.Equal(OutputBytes, File.ReadAllText(temp));
        }

        /// <summary>Same size + restored mtime passes the size/mtime checks; the content fingerprint recorded after verification catches it.</summary>
        [Fact]
        public void ExpectedOutputFingerprint_Rejects_A_Same_Size_Same_Mtime_Rewrite_Of_The_Temp()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");
            string recordedFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp);   // taken right after verification
            DateTime recordedMtime = File.GetLastWriteTimeUtc(temp);

            string tampered = new string('X', OutputBytes.Length);                  // same length, different bytes
            File.WriteAllText(temp, tampered);
            File.SetLastWriteTimeUtc(temp, recordedMtime);                           // what a 1-2 s granularity or a restored timestamp reports

            ReplaceRequest mismatch = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            mismatch.ExpectedOutputLastWriteUtc = recordedMtime;
            mismatch.ExpectedOutputFingerprint = recordedFingerprint;
            ReplaceResult aborted = SafeReplacer.Replace(mismatch);

            Assert.Equal(ReplaceOutcome.Aborted, aborted.Outcome);
            Assert.Contains("content changed", aborted.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(OriginalBytes, File.ReadAllText(source));
            Assert.False(File.Exists(backup));
            Assert.Equal(tampered, File.ReadAllText(temp));

            ReplaceRequest match = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            match.ExpectedOutputLastWriteUtc = recordedMtime;
            match.ExpectedOutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp);   // the CURRENT content
            ReplaceResult replaced = SafeReplacer.Replace(match);

            Assert.Equal(ReplaceOutcome.Replaced, replaced.Outcome);
            Assert.Equal(tampered, File.ReadAllText(source));
            Assert.Equal(OriginalBytes, File.ReadAllText(backup));
        }
    }
}
