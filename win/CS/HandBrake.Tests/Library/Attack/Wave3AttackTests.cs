namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text.Json;
    using System.Threading;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    /// <summary>
    /// W3 adversarial review (3e77b8427..3d94e8432): every Wave 3 fix is attacked at its new seam. Tests whose name ends in
    /// "_Observed" pin a gap that is still open after Wave 3 (they assert the CURRENT behaviour so they can be inverted when the
    /// gap is closed); "_Documented_Limit" pins a consciously accepted limitation. Tests guarded by an environment / privilege
    /// check self-skip (early return) when the host cannot create the precondition (symlink privilege, non-root POSIX user).
    /// </summary>
    [Collection("Attack")]
    public class Wave3AttackTests
    {
        private const string Original = "original-bytes";        // 14 bytes

        private const string Converted = "converted-bytes";      // 15 bytes

        private static readonly DateTime Stamp = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static readonly DateTime Now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

        [DllImport("libc", SetLastError = true)]
        private static extern uint geteuid();

        private static bool IsRootOnLinux()
        {
            return !OperatingSystem.IsWindows() && geteuid() == 0;
        }

        private readonly Xunit.Abstractions.ITestOutputHelper output;

        public Wave3AttackTests(Xunit.Abstractions.ITestOutputHelper output)
        {
            this.output = output;
        }

        // ------------------------------------------------------------------ helpers (same shapes as Wave2FixAttackTests)

        private static string Write(string path, string text, DateTime? mtime = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            if (mtime.HasValue)
            {
                File.SetLastWriteTimeUtc(path, mtime.Value);
            }

            return path;
        }

        private static string WriteBytes(string path, long size)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[size]);
            return path;
        }

        /// <summary>Managed symlink creation (no elevation on Linux); false when the host cannot create one.</summary>
        private static bool TryCreateSymlink(string link, string target, bool directory)
        {
            try
            {
                if (directory)
                {
                    Directory.CreateSymbolicLink(link, target);
                }
                else
                {
                    File.CreateSymbolicLink(link, target);
                }

                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return false;
            }
        }

        private static LibraryJob Job(LibraryJournal journal, string sourcePath, string relativePath, long size, DateTime mtime) =>
            journal.Add(new ScannedFile(sourcePath, relativePath, size, mtime), "p", Stamp);

        private static string Snapshot(LibraryJournal journal) => JsonSerializer.Serialize(journal);

        /// <summary>A Completed, verified job whose output and backup are on disk and consistent with the recorded identity.</summary>
        private static LibraryJob CompletedJob(LibraryJournal journal, TempLibrary lib, string name, DateTime completedUtc)
        {
            string final = Write(Path.Combine(lib.Root, name + ".mkv"), Converted);
            string backup = Write(Path.Combine(lib.Root, "_b", name + ".mkv"), Original, Stamp);
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "orig-" + name + ".mkv"), "orig-" + name + ".mkv", Original.Length, Stamp);
            job.State = JobState.Completed;
            job.CompletedUtc = completedUtc;
            job.FinalOutputPath = final;
            job.OutputSize = Converted.Length;
            job.BackupPath = backup;
            job.SourceSize = Original.Length;
            job.SourceLastWriteUtc = Stamp;
            job.Verification.Passed = true;
            return job;
        }

        /// <summary>A request whose every rename attempt fails (a directory sits at the final path), so the rollback branch always runs.</summary>
        private static ReplaceRequest RenameAlwaysFails(string source, string temp, string backup, TempLibrary lib)
        {
            string final = Path.Combine(lib.Root, "orig.mkv.out");
            Directory.CreateDirectory(final);
            return new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,
                FinalOutputPath = final,
                BackupPath = backup,
                RenameAttempts = 3,
                RenameRetryDelayMs = 1,
            };
        }

        /// <summary>Runs Replace on a worker thread and interrupts it while it sleeps between the first and the second rename attempt.</summary>
        private static Exception RunInterrupted(ReplaceRequest request, ManualResetEventSlim firstFailureLogged)
        {
            Exception thrown = null;
            Thread worker = new Thread(() => thrown = Record.Exception(() => SafeReplacer.Replace(request)));
            worker.Start();
            Assert.True(firstFailureLogged.Wait(TimeSpan.FromSeconds(10)), "the rename retry loop was never reached");
            worker.Interrupt();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)), "Replace did not return after the interrupt");
            return thrown;
        }

        // ================================================================== 1. SafeReplacer step 1: symlinked temp

        /// <summary>
        /// Hunt 1: the LinkTarget check sits AFTER the size check, so a symlinked temp is only refused by it when the size check
        /// passes. Construct: the recorded output size is whatever the stat of the LINK reports, the recorded mtime is the link's
        /// own mtime, no fingerprint. Size and mtime checks pass, the fingerprint check is skipped: the LinkTarget check alone must
        /// refuse the link (Aborted before anything moves), with the "symbolic link" reason rather than a size/mtime reason.
        /// </summary>
        [Fact]
        public void Step1_Symlinked_Temp_Whose_Link_Length_And_Mtime_Match_The_Recorded_Values_Aborts_Before_Anything_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string target = Write(Path.Combine(lib.Root, "elsewhere", "encode.mkv"), Converted, Stamp);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, target, false))
            {
                return;
            }

            // What a verifier would have recorded from the (already swapped) temp path: its stat'ed length and mtime.
            FileInfo recorded = new FileInfo(temp);
            Assert.Equal(Path.Combine(lib.Root, "elsewhere", "encode.mkv"), recorded.LinkTarget);   // precondition: it is a link
            this.output.WriteLine("link length=" + recorded.Length + " content length=" + Converted.Length + " link mtime=" + recorded.LastWriteTimeUtc.ToString("O"));

            ReplaceRequest noFingerprint = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = recorded.Length, ExpectedOutputLastWriteUtc = recorded.LastWriteTimeUtc,
                FinalOutputPath = source, BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"), RenameRetryDelayMs = 1,
            };

            ReplaceResult result = SafeReplacer.Replace(noFingerprint);

            Assert.True(result.Outcome == ReplaceOutcome.Aborted, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Contains("symbolic link", result.Message, StringComparison.OrdinalIgnoreCase);       // refused as a LINK, not as a size/mtime mismatch
            Assert.Equal(Original, File.ReadAllText(source));                                            // the original is untouched
            Assert.Null(new FileInfo(source).LinkTarget);                                                // and the library entry is still the regular file
            Assert.Equal(target, new FileInfo(temp).LinkTarget);                                         // the link itself is untouched
            Assert.Equal(Converted, File.ReadAllText(target));                                           // so is the file it points at
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));                            // nothing was moved to the backup folder

            // Same attack WITH a fingerprint recorded (FileStream follows the link, so the fingerprint of the target is what
            // the verifier recorded): size, fingerprint and mtime all pass; the LinkTarget check still fires first.
            ReplaceRequest withFingerprint = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = recorded.Length, ExpectedOutputLastWriteUtc = recorded.LastWriteTimeUtc,
                ExpectedOutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp),
                FinalOutputPath = source, BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"), RenameRetryDelayMs = 1,
            };

            ReplaceResult result2 = SafeReplacer.Replace(withFingerprint);

            Assert.True(result2.Outcome == ReplaceOutcome.Aborted, "outcome=" + result2.Outcome + " msg=" + result2.Message);
            Assert.Contains("symbolic link", result2.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Original, File.ReadAllText(source));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>A DANGLING link at the temp path (.NET 10 Linux: FileInfo.Exists is true, Length is the link's own length) is refused as a link when the size happens to match, else as "missing"/"size changed". Either way: Aborted, nothing moves.</summary>
        [Fact]
        public void Step1_Dangling_Symlinked_Temp_Aborts_Nothing_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, Path.Combine(lib.Root, "vanished.mkv"), false))
            {
                return;
            }

            FileInfo recorded = new FileInfo(temp);
            ReplaceRequest request = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = recorded.Length, ExpectedOutputLastWriteUtc = recorded.LastWriteTimeUtc,
                FinalOutputPath = source, BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"), RenameRetryDelayMs = 1,
            };

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.True(result.Outcome == ReplaceOutcome.Aborted, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.True(
                result.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase) || result.Message.Contains("missing", StringComparison.OrdinalIgnoreCase),
                result.Message);
            Assert.Equal(Original, File.ReadAllText(source));
            Assert.NotNull(new FileInfo(temp).LinkTarget);                                                 // the link is untouched
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        // ================================================================== 2. Exception wrapping around the rollback

        /// <summary>
        /// Hunt 2: an exception escaping the retry loop AND the volume probe throwing inside the rollback (the NAS goes offline between
        /// step 4 and the finally). Expected: one wrapped InvalidOperationException whose InnerException is the original, whose
        /// message carries the rollback error and the backup path, and from which a caller WITHOUT a journal can recover the original.
        /// </summary>
        [Fact]
        public void Escaping_Loop_Exception_And_A_Volume_Probe_Throwing_Inside_The_Rollback_Is_Wrapped_With_The_Backup_Path()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.RenameRetryDelayMs = 30_000;
            int probes = 0;
            request.SameVolume = (a, b) =>
            {
                probes++;
                if (probes == 1)
                {
                    return true;                                               // step 4: same volume, the move to backup succeeds
                }

                throw new IOException("NAS offline");                          // rollback: the probe fails inside RestoreOriginal
            };
            using ManualResetEventSlim firstFailureLogged = new ManualResetEventSlim(false);
            request.Log = s => firstFailureLogged.Set();

            Exception thrown = RunInterrupted(request, firstFailureLogged);

            Assert.Equal(2, probes);
            InvalidOperationException wrapped = Assert.IsType<InvalidOperationException>(thrown);
            Assert.IsType<ThreadInterruptedException>(wrapped.InnerException);                 // the original is kept as the inner exception
            this.output.WriteLine("inner stack trace:\n" + wrapped.InnerException.StackTrace);
            Assert.Contains("SafeReplacer.Replace", wrapped.InnerException.StackTrace);         // ... with its own stack, not a fresh one
            Assert.StartsWith("Replace failed (", wrapped.Message);
            Assert.Contains("could not be restored (NAS offline)", wrapped.Message);             // the rollback error computed inside the finally
            Assert.Contains("The original is in the backup folder: " + backup, wrapped.Message);
            Assert.False(File.Exists(source));                                                  // the source path is free
            Assert.Equal(Converted, File.ReadAllText(temp));                                     // the output is kept

            // A caller that has no journal at all recovers from the message alone:
            const string marker = "The original is in the backup folder: ";
            string learned = wrapped.Message.Substring(wrapped.Message.IndexOf(marker, StringComparison.Ordinal) + marker.Length);
            Assert.Equal(backup, learned);
            Assert.Equal(Original, File.ReadAllText(learned));                                   // the ONLY copy of the original is where the message says
            File.Move(learned, source);                                                          // the manual rollback the message asks for
            Assert.Equal(Original, File.ReadAllText(source));
        }

        /// <summary>Hunt 2: with a SUCCESSFUL rollback the escaping exception is rethrown unwrapped through ExceptionDispatchInfo: same type, original throw site still on the stack.</summary>
        [Fact]
        public void Escaping_Loop_Exception_With_A_Successful_Rollback_Rethrows_The_Original_With_Its_Stack_Intact()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.RenameRetryDelayMs = 30_000;
            using ManualResetEventSlim firstFailureLogged = new ManualResetEventSlim(false);
            request.Log = s => firstFailureLogged.Set();

            Exception thrown = RunInterrupted(request, firstFailureLogged);

            Assert.IsType<ThreadInterruptedException>(thrown);                                  // neither wrapped nor replaced
            this.output.WriteLine("rethrown stack trace:\n" + thrown.StackTrace);
            Assert.Contains("End of stack trace from previous location", thrown.StackTrace);     // ExceptionDispatchInfo rethrow marker
            Assert.Contains("SafeReplacer.Replace", thrown.StackTrace);                          // the throw site is still on the stack
            Assert.Equal(Original, File.ReadAllText(source));                                    // restored by the finally before the exception escaped
            Assert.False(File.Exists(backup));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// Wave 3 re-review fix (was OBSERVED, minor, message only): after a rollback whose backup has VANISHED (the original is
        /// nowhere on disk) the NeedsReview message used to end with "The original is kept at: &lt;backup&gt;" because Wave 3
        /// appended KeptAt unconditionally, contradicting its own first half. The location sentence now reflects the disk: the
        /// backup path when the backup is there, "The backup is missing (...): the original is not on disk anywhere; do not
        /// delete anything." when it is not.
        /// </summary>
        [Fact]
        public void NeedsReview_After_A_Rollback_Whose_Backup_Is_Missing_Says_The_Backup_Is_Missing()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.Log = s => { if (File.Exists(backup)) { File.Delete(backup); } };          // the backup vanishes during the retries

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
            Assert.Contains("backup file is missing", result.Message);                        // the rollback error, as before
            Assert.False(result.BackupExists);
            Assert.False(result.OriginalAtSourcePath);                                         // the original is NOWHERE: the message must say so
            Assert.Contains("The backup is missing (" + backup + "): the original is not on disk anywhere; do not delete anything.", result.Message);
            Assert.DoesNotContain("is kept at", result.Message, StringComparison.OrdinalIgnoreCase);   // nothing points at the empty folder
            this.output.WriteLine("message: " + result.Message);
        }

        /// <summary>Wave 3 re-review fix (was OBSERVED, minor, message only): the same truthful sentence in the wrapped exception when the loop exception and the vanished backup coincide.</summary>
        [Fact]
        public void Escaping_Loop_Exception_And_A_Vanished_Backup_Is_Wrapped_Saying_The_Backup_Is_Missing()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.RenameRetryDelayMs = 30_000;
            using ManualResetEventSlim firstFailureLogged = new ManualResetEventSlim(false);
            request.Log = s =>
            {
                if (File.Exists(backup))
                {
                    File.Delete(backup);
                }

                firstFailureLogged.Set();
            };

            Exception thrown = RunInterrupted(request, firstFailureLogged);

            InvalidOperationException wrapped = Assert.IsType<InvalidOperationException>(thrown);
            Assert.Contains("could not be restored (backup file is missing)", wrapped.Message);
            Assert.False(File.Exists(backup));
            Assert.Contains("The backup is missing (" + backup + "): the original is not on disk anywhere; do not delete anything.", wrapped.Message);
            Assert.DoesNotContain("is in the backup folder", wrapped.Message, StringComparison.OrdinalIgnoreCase);   // nothing claims there is something there
            this.output.WriteLine("message: " + wrapped.Message);
        }

        // ================================================================== 3. IsProcessed / OutputFingerprint

        /// <summary>
        /// Hunt 3: a Completed job whose fingerprint was recorded for a 300 MB output is compared against a same-size tampered file.
        /// Only the first and the last 64 KB are read (head + tail windows), so the answer is "not ours" and arrives well under 2 s.
        /// A change in the middle of the file is the documented blind spot of the fingerprint (pinned below for the same file).
        /// </summary>
        [Fact]
        public void IsProcessed_Fingerprint_Of_A_300MB_Output_Still_Sees_A_Same_Size_Tamper_And_Reads_Only_Head_And_Tail()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Path.Combine(lib.Root, "big.mkv");
            const long Size = 300L * 1024 * 1024;
            using (FileStream fs = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(Size);                                               // sparse: only head and tail hold data
                byte[] chunk = new byte[65536];
                new Random(7).NextBytes(chunk);
                fs.Position = 0;
                fs.Write(chunk, 0, chunk.Length);
                fs.Seek(-65536, SeekOrigin.End);
                fs.Write(chunk, 0, chunk.Length);
            }

            Assert.Equal(Size, new FileInfo(output).Length);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-big.mkv"), "orig-big.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = Size;
            done.OutputLastWriteUtc = File.GetLastWriteTimeUtc(output);
            done.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(output);   // recorded after verification
            ScannedFile scanned = new ScannedFile(output, "big.mkv", Size, done.OutputLastWriteUtc.Value);

            Stopwatch sw = Stopwatch.StartNew();
            bool ours = JournalIndex.IsProcessed(journal, scanned);
            sw.Stop();
            Assert.True(ours);
            this.output.WriteLine("untampered 300 MB: IsProcessed=" + ours + " in " + sw.ElapsedMilliseconds + " ms");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), "IsProcessed took " + sw.Elapsed);

            // Tamper the LAST byte and put the recorded mtime back: same size, same reported mtime, other content.
            int last = 0;
            using (FileStream fs = new FileStream(output, FileMode.Open, FileAccess.Read | FileAccess.Write, FileShare.None))
            {
                fs.Seek(-1, SeekOrigin.End);
                last = fs.ReadByte();
                fs.Seek(-1, SeekOrigin.End);
                fs.WriteByte((byte)(last ^ 0xFF));
            }

            File.SetLastWriteTimeUtc(output, done.OutputLastWriteUtc.Value);
            sw.Restart();
            bool stillOurs = JournalIndex.IsProcessed(journal, scanned);
            sw.Stop();
            Assert.False(stillOurs);                                              // the fingerprint refuses it
            this.output.WriteLine("tail-tampered 300 MB: IsProcessed=" + stillOurs + " in " + sw.ElapsedMilliseconds + " ms");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), "IsProcessed took " + sw.Elapsed);

            // Restore the tail, tamper the MIDDLE instead (documented blind spot: not part of the identity).
            using (FileStream fs = new FileStream(output, FileMode.Open, FileAccess.Read | FileAccess.Write, FileShare.None))
            {
                fs.Seek(-1, SeekOrigin.End);
                fs.WriteByte((byte)(last ^ 0xFF ^ 0xFF));
                fs.Seek(Size / 2, SeekOrigin.Begin);
                int middle = fs.ReadByte();
                fs.Seek(Size / 2, SeekOrigin.Begin);
                fs.WriteByte((byte)(middle ^ 0xFF));
            }

            File.SetLastWriteTimeUtc(output, done.OutputLastWriteUtc.Value);
            Assert.True(JournalIndex.IsProcessed(journal, scanned));               // Documented_Limit: the middle 300 MB - 128 KB are not hashed
        }

        /// <summary>Hunt 3: with OutputFingerprint null and mtime null only path + size identify the output (pinned as a documented limit by Wave 2); Wave 3 changes nothing there.</summary>
        [Fact]
        public void IsProcessed_With_A_Null_Fingerprint_Still_Falls_Back_To_Path_And_Size_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = Converted.Length;
            done.OutputFingerprint = null;
            done.OutputLastWriteUtc = null;

            Write(output, "tampered!", Stamp.AddDays(50));                          // same size, other content, other mtime

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", Converted.Length, Stamp.AddDays(50))));   // documented: path + size is all there is
        }

        /// <summary>Hunt 3: an output that exists but cannot be opened for fingerprinting (mode 000, non-root) falls back to the recorded identity instead of throwing or re-evaluating.</summary>
        [Fact]
        public void IsProcessed_Fingerprint_Of_An_Unreadable_Output_Falls_Back_To_The_Recorded_Identity_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;                                                              // needs POSIX permissions as a non-root user
            }

            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = Converted.Length;
            done.OutputLastWriteUtc = Stamp.AddDays(1);
            done.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(output);

            Write(output, "tampered!", Stamp.AddDays(1));                           // same size, same mtime, other content
            File.SetUnixFileMode(output, UnixFileMode.None);
            bool processedWhileUnreadable = false;
            try
            {
                Assert.ThrowsAny<UnauthorizedAccessException>(() => ReplaceRequest.DefaultSourceFingerprint(output));   // precondition: unreadable

                Exception thrown = Record.Exception(() => processedWhileUnreadable = JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", Converted.Length, Stamp.AddDays(1))));

                Assert.Null(thrown);
                // Conservative by design: an unreadable output is never handed back to the DecisionEngine because of a read error.
                Assert.True(processedWhileUnreadable);
                this.output.WriteLine("executed as uid " + geteuid() + ": unreadable tampered output -> IsProcessed=" + processedWhileUnreadable + " (falls back to the recorded identity)");
            }
            finally
            {
                File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // Readable again: the same tampered file is now recognised as NOT ours.
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", Converted.Length, Stamp.AddDays(1))));
            Assert.Equal("tampered!", File.ReadAllText(output));                    // untouched
        }

        // ================================================================== 4. BackupSpaceMeter nested roots

        /// <summary>Hunt 4: a prefix sibling (B2 next to B) is never folded; nesting is matched case-insensitively and after normalisation.</summary>
        [Fact]
        public void Meter_Prefix_Sibling_Roots_Are_Not_Folded_And_Nesting_Folds_Case_Insensitively()
        {
            using TempLibrary lib = new TempLibrary();
            string b = Path.Combine(lib.Root, "B");
            string b2 = Path.Combine(lib.Root, "B2");
            string bChild = Path.Combine(b, "child");
            WriteBytes(Path.Combine(b, "a.bin"), 100);
            WriteBytes(Path.Combine(bChild, "a.bin"), 30);
            WriteBytes(Path.Combine(b2, "a.bin"), 500);

            Assert.Equal(130L, BackupSpaceMeter.MeasureUsedBytes(new[] { b }));
            Assert.Equal(500L, BackupSpaceMeter.MeasureUsedBytes(new[] { b2 }));
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { b, b2 }));                                   // B2 is a sibling, not nested
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { b2, b }));
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { b, bChild, b2 }));                            // B\child is folded into B
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { bChild, b2, b }));
            // The nested root is folded whatever its case (lexical, case-insensitive). The SIBLING keeps its real spelling here:
            // this runner's file system is case-sensitive, so an upper-cased path that must still be MEASURED would not resolve.
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { b, bChild.ToUpperInvariant(), b2, b.ToUpperInvariant() }));
            Assert.Equal(630L, BackupSpaceMeter.MeasureUsedBytes(new[] { b + "/", bChild + Path.DirectorySeparatorChar, b2 }));
        }

        /// <summary>
        /// Wave 3 re-review fix (was OBSERVED, minor, fail-open direction): the nested-root fold was purely lexical. An outer root
        /// that cannot be enumerated (mode 011: listable no, traversable yes) counts as zero by design, and the inner root folded
        /// under it was never measured although it was perfectly readable. A root now folds only under an accepted root whose
        /// enumeration probe succeeds; otherwise it is measured on its own.
        /// </summary>
        [Fact]
        public void Meter_Unreadable_Outer_Root_Does_Not_Hide_A_Readable_Inner_Root()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;                                                              // needs POSIX permissions as a non-root user
            }

            using TempLibrary lib = new TempLibrary();
            string outer = Path.Combine(lib.Root, "backups");
            string inner = Path.Combine(outer, "library-b");
            WriteBytes(Path.Combine(inner, "a.bin"), 100);
            File.SetUnixFileMode(outer, UnixFileMode.UserExecute);
            try
            {
                Assert.True(Directory.Exists(outer));                                // the root is there ...
                Assert.True(File.Exists(Path.Combine(inner, "a.bin")));              // ... its child is reachable ...
                Assert.ThrowsAny<UnauthorizedAccessException>(() => Directory.GetFiles(outer));   // ... but the root cannot be listed

                Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { inner }));   // alone: measured
                Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer }));      // alone: fails open, counts as zero (by design)
                Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer, inner })); // the readable inner root is measured on its own
                Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { inner, outer })); // whatever the order
                this.output.WriteLine("executed as uid " + geteuid() + ": outer+inner measured 100 bytes");
            }
            finally
            {
                File.SetUnixFileMode(outer, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // Readable again: the fold applies and the bytes are counted exactly once.
            Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer, inner }));
        }

        /// <summary>
        /// Wave 3 re-review fix (was OBSERVED): the fold built its prefix as accepted + DirectorySeparatorChar. For a ROOT path (a backup
        /// drive "E:\" or a share "\\nas\backup") .NET's TrimEndingDirectorySeparator keeps the trailing separator (PathInternal.IsRoot),
        /// so the prefix became "E\\" and no root could ever be nested under a drive / share root: "E:\Backups" was measured again.
        /// The prefix is now the root itself when it already ends in a separator. The Windows strings are only meaningful to
        /// Path.EndsInDirectorySeparator on Windows (only there is "\" a separator), so they are asserted there; the "/" root of
        /// this OS takes the same code path and is asserted everywhere.
        /// </summary>
        [Fact]
        public void Meter_Root_Prefix_For_A_Drive_Or_Share_Root_Folds_Nested_Roots()
        {
            if (OperatingSystem.IsWindows())
            {
                // The plain strings the plan names. Before the fix the prefix was "C\\" + "\" and a share root's likewise, so
                // neither ever folded anything and "C:\Backups" was measured next to "C:\".
                Assert.True(BackupSpaceMeter.IsNestedUnder("C:\\Backups", "C:\\"), "a drive root must fold its children");
                Assert.True(BackupSpaceMeter.IsNestedUnder("c:\\backups\\library-b", "C:\\"), "whatever the case");
                Assert.True(BackupSpaceMeter.IsNestedUnder("\\\\server\\share\\library-b", "\\\\server\\share\\"), "a share root must fold its children");
                Assert.False(BackupSpaceMeter.IsNestedUnder("D:\\Backups", "C:\\"), "another drive is not nested");
                Assert.True(BackupSpaceMeter.IsNestedUnder("C:\\Backups\\B", "C:\\Backups"), "an ordinary folder keeps folding");
                Assert.False(BackupSpaceMeter.IsNestedUnder("C:\\Backups2", "C:\\Backups"), "a prefix sibling is still not nested");
                return;
            }

            string root = Path.GetPathRoot(Path.GetTempPath());                     // "/" on this OS: the one root it has
            this.output.WriteLine("root=" + root + " normalised=" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
            Assert.Equal("/", root);
            Assert.Equal("/", Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));    // a root keeps its trailing separator ...
            Assert.True(Path.EndsInDirectorySeparator(root));                               // ... so appending another one doubles it

            Assert.True(BackupSpaceMeter.IsNestedUnder(root + "Backups", root), "the file-system root must fold its children");   // was: prefix "//"
            Assert.True(BackupSpaceMeter.IsNestedUnder("/backups/library-b", "/backups"));      // an ordinary folder keeps folding ...
            Assert.False(BackupSpaceMeter.IsNestedUnder("/backups2", "/backups"));              // ... and a prefix sibling is still not nested
        }

        // ================================================================== 5. BackupRetention: failed deletes leave a trace, dry run stays inert

        /// <summary>
        /// Hunt 5: a real run whose delete fails for TWO backups records one History event per job, reports Failed == 2, leaves both
        /// backups intact and BackupDeletedUtc null; the subsequent dry runs (Clean and DeleteAll) leave the journal byte-identical.
        /// </summary>
        [Fact]
        public void Retention_Two_Failed_Deletes_Record_Two_History_Events_And_A_Later_Dry_Run_Is_Byte_Identical_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;                                                              // needs POSIX permissions as a non-root user
            }

            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob a = CompletedJob(journal, lib, "a", Now.AddDays(-40));
            LibraryJob b = CompletedJob(journal, lib, "b", Now.AddDays(-40));
            int eventsA = a.History.Count;
            int eventsB = b.History.Count;
            string backupDir = Path.GetDirectoryName(a.BackupPath);
            File.SetUnixFileMode(backupDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                RetentionReport real = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, Now, false, s => { });

                Assert.Equal(0, real.Deleted + real.WouldDelete + real.Kept + real.Suspicious + real.AlreadyGone);
                Assert.Equal(2, real.Failed);
                Assert.Equal(Original, File.ReadAllText(a.BackupPath));              // both backups intact
                Assert.Equal(Original, File.ReadAllText(b.BackupPath));
                Assert.Null(a.BackupDeletedUtc);
                Assert.Null(b.BackupDeletedUtc);
                Assert.Equal(eventsA + 1, a.History.Count);                           // one trace per failed job
                Assert.Equal(eventsB + 1, b.History.Count);
                Assert.StartsWith("Backup retention: the backup could not be deleted (", a.History[a.History.Count - 1].Message);
                Assert.StartsWith("Backup retention: the backup could not be deleted (", b.History[b.History.Count - 1].Message);
                Assert.Equal(JobState.Completed, a.History[a.History.Count - 1].State);

                string before = Snapshot(journal);
                RetentionReport dryAll = BackupRetention.DeleteAll(journal, Now, true, s => { });
                RetentionReport dryClean = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, Now, true, s => { });

                Assert.Equal(2, dryAll.WouldDelete);
                Assert.Equal(0, dryAll.Failed);
                Assert.Equal(2, dryClean.WouldDelete);
                Assert.Equal(0, dryClean.Failed);
                Assert.Equal(before, Snapshot(journal));                              // byte-identical: the dry run never mutates
                Assert.Equal(Original, File.ReadAllText(a.BackupPath));
                Assert.Equal(Original, File.ReadAllText(b.BackupPath));

                // A second real run that fails again adds exactly one event per job (no storm within one run).
                RetentionReport again = BackupRetention.DeleteAll(journal, Now.AddMinutes(15), false, s => { });
                Assert.Equal(2, again.Failed);
                Assert.Equal(eventsA + 2, a.History.Count);
                Assert.Equal(eventsB + 2, b.History.Count);
                this.output.WriteLine("executed as uid " + geteuid() + ": Failed=" + real.Failed + " then " + again.Failed + ", events per job " + eventsA + " -> " + a.History.Count);
            }
            finally
            {
                File.SetUnixFileMode(backupDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Assert.Equal(2, BackupRetention.DeleteAll(journal, Now.AddMinutes(30), false, s => { }).Deleted);   // works once the folder is writable again
            Assert.False(File.Exists(a.BackupPath));
            Assert.False(File.Exists(b.BackupPath));
        }

        // ================================================================== 6. RecoveryService: AwaitingBackupSpace with a link at the temp path

        /// <summary>Hunt 6: the temp path became a symlink to the SOURCE itself (the original media file). Review, and above all the source is untouched.</summary>
        [Fact]
        public void AwaitingBackupSpace_Temp_Is_A_Symlink_To_The_Source_Itself_Goes_To_Review_And_The_Source_Survives()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, source, false))
            {
                return;
            }

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, source, "M.mkv", Original.Length, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.OutputSize = Original.Length;                                        // the stat of the link equals the source: nothing else would catch it
            job.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp);   // the verifier's fingerprint (follows the link) also matches
            job.OutputLastWriteUtc = File.GetLastWriteTimeUtc(temp);
            job.Verification.Passed = true;
            job.QueueTaskId = "stale";

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.Contains("symbolic link", job.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(source, new FileInfo(temp).LinkTarget);                     // the link is left untouched ...
            Assert.Equal(Original, File.ReadAllText(source));                         // ... and so is the file it points at
            Assert.Empty(Directory.GetFiles(lib.Root, "*.mkv", SearchOption.AllDirectories).Where(f => f != source));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));

            // Defence in depth: a Retry that ignores the Review state still stops at SafeReplacer step 1.
            ReplaceResult later = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = new FileInfo(temp).Length, ExpectedOutputFingerprint = job.OutputFingerprint,
                FinalOutputPath = source, BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"), RenameRetryDelayMs = 1,
            });
            Assert.Equal(ReplaceOutcome.Aborted, later.Outcome);
            Assert.Equal(Original, File.ReadAllText(source));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>Hunt 6: a directory link (junction on Windows, directory symlink elsewhere) at the temp path goes to Review and nothing behind it is touched.</summary>
        [Fact]
        public void AwaitingBackupSpace_Temp_Is_A_Directory_Link_Goes_To_Review_And_Nothing_Behind_It_Is_Touched()
        {
            using TempLibrary lib = new TempLibrary();
            string realDir = Path.Combine(lib.Root, "real");
            string kept = Write(Path.Combine(realDir, "encode.mkv"), Converted);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            bool created = OperatingSystem.IsWindows() ? AttackFs.TryCreateJunction(temp, realDir) : TryCreateSymlink(temp, realDir, true);
            if (!created)
            {
                return;
            }

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "M.mkv"), "M.mkv", Original.Length, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.OutputSize = Converted.Length;
            job.Verification.Passed = true;
            job.QueueTaskId = "stale";

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.True(
                job.StatusMessage.Contains("symbolic link", StringComparison.OrdinalIgnoreCase) || job.StatusMessage.Contains("disappeared", StringComparison.OrdinalIgnoreCase),
                job.StatusMessage);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(Converted, File.ReadAllText(kept));                          // the real directory behind the link is untouched
            Assert.NotNull(new DirectoryInfo(temp).LinkTarget);                       // the link is still a link
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        // ================================================================== 7. Journal strings that cannot be normalised, reaching the OTHER consumers

        /// <summary>
        /// Wave 3 re-review fix (was OBSERVED): Wave 3 made JournalIndex.SamePath tolerate a journal path with a NUL character,
        /// but the same journal strings flow into RecoveryService.Recover (startup), BackupRetention.Clean and SafeReplacer.Replace,
        /// whose FileInfo / Path.GetFullPath call sites were not given the same guard, so a NUL in a journal path threw
        /// ArgumentException out of Recover / Clean / Replace. Every consumer now treats an uninspectable path as "not there"
        /// (recovery, retention) or as an Aborted result (the replacer, before anything moves). The scan itself never threw.
        /// Pinned per field.
        /// </summary>
        [Theory]
        [InlineData("TempOutputPath", "none", "none", "none", "none")]            // replacer step 1: new FileInfo(temp)
        [InlineData("SourcePath", "none", "none", "none", "none")]               // replacer step 2: new FileInfo(source)
        [InlineData("BackupPath", "none", "none", "none", "none")]               // recovery: ExistsWithSize(backup) on a Replacing job
        [InlineData("FinalOutputPath", "none", "none", "none", "none")]          // recovery, retention, replacer step 3
        public void Journal_Path_With_A_Nul_Character_Never_Escapes_Recovery_Retention_Or_The_Replacer(
            string field, string expectRecovery, string expectRetention, string expectIsProcessed, string expectReplacer)
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string final = Write(Path.Combine(lib.Root, "orig.mkv.out"), Converted);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, source, "orig.mkv", Original.Length, Stamp);
            job.State = JobState.Replacing;
            job.SourcePath = source;
            job.FinalOutputPath = final;
            job.TempOutputPath = temp;
            job.BackupPath = backup;
            job.OutputSize = Converted.Length;
            job.OutputLastWriteUtc = Stamp;
            job.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp);
            job.SourceFingerprint = ReplaceRequest.DefaultSourceFingerprint(source);
            job.Verification.Passed = true;
            typeof(LibraryJob).GetProperty(field).SetValue(job, "/lib/\0.mkv");

            Exception fromRecovery = Record.Exception(() => RecoveryService.Recover(journal, Now, s => { }));
            job.State = JobState.Completed;
            job.CompletedUtc = Now.AddDays(-40);
            job.Verification.Passed = true;
            Exception fromRetention = Record.Exception(() => BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, Now, false, s => { }));
            Exception fromIsProcessed = Record.Exception(() => JournalIndex.IsProcessed(journal, new ScannedFile(source, "orig.mkv", Original.Length, Stamp)));
            Exception fromReplacer = Record.Exception(() => SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = job.SourcePath ?? source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = job.TempOutputPath ?? temp, ExpectedOutputSize = Converted.Length,
                FinalOutputPath = job.FinalOutputPath ?? final, BackupPath = job.BackupPath ?? backup, RenameRetryDelayMs = 1,
            }));

            this.output.WriteLine(
                field + ": recovery=" + Describe(fromRecovery) + " | retention=" + Describe(fromRetention) + " | isProcessed=" + Describe(fromIsProcessed) + " | replacer=" + Describe(fromReplacer));

            AssertExpected(expectIsProcessed, fromIsProcessed, "IsProcessed");       // Wave 3 fix: never throws
            AssertExpected(expectRecovery, fromRecovery, "Recover");
            AssertExpected(expectRetention, fromRetention, "Clean");
            AssertExpected(expectReplacer, fromReplacer, "Replace");
            Assert.Equal(Original, File.ReadAllText(source));                        // whatever the outcome, nothing was lost
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// Wave 3 re-review fix (found while applying the per-field guard above): with a VALID final path that does not exist yet
        /// and a BackupPath carrying a NUL, the replacer used to get past step 3 (File.Exists answers false, the folder name is
        /// cut off before the NUL) and throw ArgumentException out of File.Move at step 4. Refused at step 3 now: Aborted, nothing moves.
        /// </summary>
        [Fact]
        public void Replacer_Backup_Path_With_A_Nul_Character_Aborts_At_Step_3_Instead_Of_Throwing_At_Step_4()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string final = Path.Combine(lib.Root, "orig.mkv.out");                  // does not exist: step 3 lets a valid request through
            Assert.False(File.Exists(final));

            ReplaceResult result = null;
            Exception thrown = Record.Exception(() => result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = Converted.Length,
                FinalOutputPath = final, BackupPath = "/lib/\0.mkv", RenameRetryDelayMs = 1,
            }));

            this.output.WriteLine("replacer=" + Describe(thrown) + " outcome=" + result?.Outcome + " msg=" + result?.Message);
            Assert.True(thrown == null, "Replace threw " + Describe(thrown));
            Assert.Equal(ReplaceOutcome.Aborted, result.Outcome);
            Assert.Contains("backup path is not valid", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Original, File.ReadAllText(source));                        // the original is untouched
            Assert.Equal(Converted, File.ReadAllText(temp));                         // so is the temp
            Assert.False(File.Exists(final));
            Assert.Empty(Directory.GetFiles(lib.Root, "*", SearchOption.AllDirectories).Where(f => f != source && f != temp));   // no backup was created anywhere
        }

        private static void AssertExpected(string expected, Exception actual, string site)
        {
            if (expected == "none")
            {
                Assert.True(actual == null, site + " threw " + Describe(actual));
            }
            else
            {
                Assert.True(actual != null && actual.GetType().Name == expected, site + " expected " + expected + " but got " + Describe(actual));
            }
        }

        private static string Describe(Exception e)
        {
            return e == null ? "none" : e.GetType().Name + "(" + e.Message + ")";
        }

        // ================================================================== 8. Path helpers this OS exposes to the meter (evidence for the Observed root-prefix test)

        [Fact]
        public void Path_Facts_For_The_Meter_Root_Prefix()
        {
            this.output.WriteLine(
                "TrimEndingDirectorySeparator(\"/\")=" + Path.TrimEndingDirectorySeparator("/") +
                " GetFullPath(\"//\")=" + Path.GetFullPath("//") +
                " TrimEndingDirectorySeparator(\"//\")=" + Path.TrimEndingDirectorySeparator("//") +
                " GetPathRoot(\"\")=" + (Path.GetPathRoot(string.Empty) ?? "null"));
            Assert.Equal("/", Path.TrimEndingDirectorySeparator("/"));
        }
    }
}
