namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.Collections.Generic;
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
    /// Adversarial re-review of the Wave 2 FIX pass (c9346f238..3e77b8427): every fix is attacked at its new seams. Tests whose
    /// name ended in "_Observed" pinned a gap that was still open after that fix; the gaps were closed in Wave 3 and those
    /// tests were inverted to assert the FIXED behaviour. Tests with "_Documented_Limit" pin a consciously accepted limitation.
    /// Tests guarded by an environment / privilege check self-skip (early return) when the host cannot create the precondition
    /// (symlink privilege, non-root POSIX user).
    /// </summary>
    [Collection("Attack")]
    public class Wave2FixAttackTests
    {
        private const long Kb = 1024;

        private const string Original = "original-bytes";        // 14 bytes

        private const string Converted = "converted-bytes";      // 15 bytes

        private static readonly DateTime Stamp = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        [DllImport("libc", SetLastError = true)]
        private static extern uint geteuid();

        private static bool IsRootOnLinux()
        {
            return !OperatingSystem.IsWindows() && geteuid() == 0;
        }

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

        /// <summary>Tries to create a file or directory symlink; false when the host cannot (no privilege / no symlink support).</summary>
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
        private static LibraryJob CompletedJob(LibraryJournal journal, TempLibrary lib, string name, DateTime completedUtc, bool verified = true)
        {
            string final = Write(Path.Combine(lib.Root, name + ".mkv"), "converted-bytes");
            string backup = Write(Path.Combine(lib.Root, "_b", name + ".mkv"), Original, Stamp);
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "orig-" + name + ".mkv"), "orig-" + name + ".mkv", Original.Length, Stamp);
            job.State = JobState.Completed;
            job.CompletedUtc = completedUtc;
            job.FinalOutputPath = final;
            job.OutputSize = "converted-bytes".Length;
            job.BackupPath = backup;
            job.SourceSize = Original.Length;
            job.SourceLastWriteUtc = Stamp;
            job.Verification.Passed = verified;
            return job;
        }

        // ------------------------------------------------------------------ 1. SafeReplacer try/finally: everything after the original moved to backup

        private static ReplaceRequest RenameAlwaysFails(string source, string temp, string backup, TempLibrary lib)
        {
            string final = Path.Combine(lib.Root, "orig.mkv.out");
            Directory.CreateDirectory(final);                                   // a directory where a file must go: every rename attempt fails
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

        /// <summary>
        /// The logger throws on every retry AND something (Sonarr re-downloading the episode) re-occupies the source path between
        /// the failed renames and the rollback. Expected: no exception, NeedsReview, the original is intact in the backup folder,
        /// the temp is kept. The caller learns that the rollback failed from the outcome, never from a stray exception.
        /// </summary>
        [Fact]
        public void Replacer_Throwing_Logger_And_A_Reoccupied_Source_Path_During_The_Retries_Is_NeedsReview_With_The_Original_In_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            int logCalls = 0;
            request.Log = s =>
            {
                logCalls++;
                if (!File.Exists(source))
                {
                    File.WriteAllText(source, "RE-DOWNLOADED-BY-SONARR");     // the race the finally-rollback must survive
                }

                throw new InvalidOperationException("logger down");
            };

            ReplaceResult result = null;
            Exception thrown = Record.Exception(() => result = SafeReplacer.Replace(request));

            Assert.Null(thrown);
            Assert.Equal(3, logCalls);                                           // the throwing logger never stopped the retries
            Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
            Assert.Contains("could not be restored", result.Message);
            Assert.Contains("occupied", result.Message);
            Assert.True(result.BackupExists);
            Assert.False(result.OriginalAtSourcePath);                           // the occupant is not our original
            Assert.True(result.TempExists);
            Assert.Equal(Original, File.ReadAllText(backup));                    // the original is preserved, nothing was deleted
            Assert.Equal("RE-DOWNLOADED-BY-SONARR", File.ReadAllText(source));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>Rollback IO failure: the backup vanished during the retries (NAS went offline). NeedsReview names the reason; nothing else moves.</summary>
        [Fact]
        public void Replacer_Backup_Disappearing_During_The_Retries_Rolls_Back_To_NeedsReview_Saying_The_Backup_Is_Missing()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.Log = s => { if (File.Exists(backup)) { File.Delete(backup); } };

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
            Assert.Contains("backup file is missing", result.Message);
            Assert.False(result.BackupExists);
            Assert.False(result.OriginalAtSourcePath);
            Assert.Equal(Converted, File.ReadAllText(temp));                     // the output is still there for a human
            Assert.Empty(Directory.GetFiles(Path.Combine(lib.Root, "_b")));     // nothing was created in the backup folder
        }

        /// <summary>
        /// A corrupt negative retry delay is ignored by the loop's own guard (delay &gt; 0), so it cannot become the unexpected
        /// exception of this loop: the three attempts run without sleeping and the rollback still puts the original back.
        /// </summary>
        [Fact]
        public void Replacer_Negative_Retry_Delay_Is_Ignored_And_The_Rollback_Still_Runs()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.RenameRetryDelayMs = -5;
            int logCalls = 0;
            request.Log = s => logCalls++;

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.RolledBack, result.Outcome);
            Assert.Equal(3, logCalls);
            Assert.Equal(Original, File.ReadAllText(source));
            Assert.False(File.Exists(backup));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// The one realistic non-IO exception inside the loop is an interrupted retry delay (shutdown, thread pool teardown).
        /// It must propagate only AFTER the finally put the original back.
        /// </summary>
        [Fact]
        public void Replacer_Interrupted_Retry_Delay_Throws_Out_Of_The_Loop_Only_After_The_Original_Is_Back_In_Place()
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

            Assert.True(thrown is ThreadInterruptedException, "thrown=" + thrown?.GetType().Name);
            Assert.Equal(Original, File.ReadAllText(source));                    // restored by the finally before the exception escaped
            Assert.False(File.Exists(backup));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// Wave 3 fix: an exception escaping the retry loop combined with a FAILED rollback. The original is only in the
        /// backup folder, so the caller must learn where it is from the exception itself: it is rethrown wrapped in an
        /// InvalidOperationException that names the rollback error and the backup path, with the original exception as the
        /// InnerException. (Before: the rollback error computed inside the finally was discarded with the stack unwinding.)
        /// </summary>
        [Fact]
        public void Replacer_Escaping_Exception_With_A_Failed_Rollback_Names_The_Backup_Folder_In_The_Exception()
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
                if (!File.Exists(source))
                {
                    File.WriteAllText(source, "RE-DOWNLOADED-BY-SONARR");         // the rollback will find the source path occupied
                }

                firstFailureLogged.Set();
            };

            Exception thrown = RunInterrupted(request, firstFailureLogged);

            Assert.True(thrown is InvalidOperationException, "thrown=" + thrown?.GetType().Name + " " + thrown?.Message);
            InvalidOperationException wrapped = (InvalidOperationException)thrown;
            Assert.IsType<ThreadInterruptedException>(wrapped.InnerException);  // the real cause is kept
            Assert.StartsWith("Replace failed (", wrapped.Message);
            Assert.Contains("). The original could not be restored (", wrapped.Message);
            Assert.Contains("occupied", wrapped.Message);                        // the rollback error computed inside the finally
            Assert.EndsWith("). The original is in the backup folder: " + backup, wrapped.Message);
            Assert.True(File.Exists(backup));
            Assert.Equal(Original, File.ReadAllText(backup));                    // the ONLY copy of the original
            Assert.Equal("RE-DOWNLOADED-BY-SONARR", File.ReadAllText(source));
            Assert.Equal(Converted, File.ReadAllText(temp));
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

        /// <summary>The volume probe itself failing inside RestoreOriginal (the NAS went offline between step 4 and the rollback) is reported, never thrown.</summary>
        [Fact]
        public void Replacer_Volume_Probe_Throwing_Inside_The_Rollback_Is_NeedsReview_And_The_Original_Stays_In_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            int probes = 0;
            request.SameVolume = (a, b) =>
            {
                probes++;
                if (probes == 1)
                {
                    return true;                                               // step 4: same volume, the move succeeds
                }

                throw new IOException("NAS offline");                          // rollback: the probe fails
            };

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(2, probes);
            Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
            Assert.Contains("NAS offline", result.Message);
            Assert.True(result.BackupExists);
            Assert.Equal(Original, File.ReadAllText(backup));
            Assert.False(File.Exists(source));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// Step 5 under attack: the original is rewritten between the identity check (step 2) and the backup move (step 4), so
        /// the file that lands in the backup folder is not the recorded original. The replacer must stop BEFORE the replace and
        /// keep everything: NeedsReview, the (modified) file preserved in backup, the temp kept, nothing deleted.
        /// </summary>
        [Fact]
        public void Replacer_Source_Rewritten_Under_The_Replacer_Between_The_Identity_Check_And_The_Backup_Move_Is_NeedsReview_Nothing_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.FinalOutputPath = source;                                   // the rename itself would succeed: step 5 must stop it
            request.SameVolume = (a, b) => { File.AppendAllText(source, "!"); return true; };   // TOCTOU: one byte appended right before the move

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
            Assert.Contains("Backup does not match the original", result.Message);
            Assert.True(result.BackupExists);
            Assert.Equal(Original + "!", File.ReadAllText(backup));              // preserved, not deleted, not installed
            Assert.False(File.Exists(source));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>
        /// Wave 3 fix: NeedsReview is what the operator sees (the monitor stores result.Message as the job status), so every
        /// NeedsReview message names the backup folder. Covered: step 4 (inconsistent move), step 5 (backup does not match the
        /// original), step 6 (rename failed and the rollback failed) and the post-check (final size unexpected).
        /// </summary>
        [Fact]
        public void Replacer_NeedsReview_Messages_Name_The_Backup_Path()
        {
            // Step 6: the rename never succeeds and the rollback finds the source path occupied.
            using (TempLibrary lib = new TempLibrary())
            {
                string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
                string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
                string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
                ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
                request.Log = s => { if (!File.Exists(source)) { File.WriteAllText(source, "occupant"); } };   // the rollback cannot restore

                ReplaceResult result = SafeReplacer.Replace(request);

                Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
                Assert.True(result.BackupExists);
                Assert.EndsWith(" The original is kept at: " + backup, result.Message);
            }

            // Step 5: the original is rewritten under the replacer between the identity check and the backup move.
            using (TempLibrary lib = new TempLibrary())
            {
                string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
                string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
                string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
                ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
                request.FinalOutputPath = source;
                request.SameVolume = (a, b) => { File.AppendAllText(source, "!"); return true; };

                ReplaceResult result = SafeReplacer.Replace(request);

                Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
                Assert.Contains("Backup does not match the original", result.Message);
                Assert.EndsWith(" The original is kept at: " + backup, result.Message);
                Assert.Equal(Original + "!", File.ReadAllText(backup));
            }

            // Post-check: the temp is rewritten (other length) after step 1, so the renamed final file has the wrong size.
            using (TempLibrary lib = new TempLibrary())
            {
                string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
                string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
                string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
                ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
                request.FinalOutputPath = source;
                request.SameVolume = (a, b) => { File.WriteAllText(temp, "short"); return true; };   // step 4 probe: the output shrinks under us

                ReplaceResult result = SafeReplacer.Replace(request);

                Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
                Assert.Contains("final file size is unexpected", result.Message);
                Assert.EndsWith(" The original is kept at: " + backup, result.Message);
                Assert.Equal("short", File.ReadAllText(source));
                Assert.Equal(Original, File.ReadAllText(backup));
            }

            // Step 4: the source vanishes between the identity check and the move (copy fails, nothing at the source path).
            using (TempLibrary lib = new TempLibrary())
            {
                string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
                string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
                string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
                ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
                request.SameVolume = (a, b) => { File.Delete(source); return false; };   // cross-volume path: File.Copy now fails

                ReplaceResult result = SafeReplacer.Replace(request);

                Assert.Equal(ReplaceOutcome.NeedsReview, result.Outcome);
                Assert.Contains("Moving the original to backup failed inconsistently", result.Message);
                Assert.Contains(backup, result.Message);                           // the operator learns where to look
                Assert.False(File.Exists(backup));
                Assert.Equal(Converted, File.ReadAllText(temp));
            }
        }

        /// <summary>
        /// A volume probe that throws an IO error in step 4 escapes the catch handler (the handler calls the probe again for its
        /// cleanup decision): the caller gets an exception, but the original was never moved. Only reachable with a custom probe;
        /// DefaultSameVolume (Path.GetPathRoot) cannot throw an IO error.
        /// </summary>
        [Fact]
        public void Replacer_Volume_Probe_Throwing_In_Step_4_Escapes_As_An_Exception_Before_Anything_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");
            ReplaceRequest request = RenameAlwaysFails(source, temp, backup, lib);
            request.SameVolume = (a, b) => throw new IOException("probe down");

            Exception thrown = Record.Exception(() => SafeReplacer.Replace(request));

            Assert.IsType<IOException>(thrown);
            Assert.Equal("probe down", thrown.Message);
            Assert.Equal(Original, File.ReadAllText(source));                    // nothing moved
            Assert.False(File.Exists(backup));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        // ------------------------------------------------------------------ 2. ExpectedOutputFingerprint and a symlinked TEMP

        /// <summary>
        /// .NET 10 Linux: FileInfo reports a symlink's OWN length (the target path length) and mtime, so the size check refuses a
        /// symlinked temp as a side effect, while the fingerprint (FileStream) and File.Exists follow the link. Nothing moves.
        /// </summary>
        [Fact]
        public void Replacer_Temp_Is_A_Symlink_Size_Check_Sees_The_Links_Own_Length_Fingerprint_Sees_The_Target_Aborts_Net10_Linux()
        {
            if (OperatingSystem.IsWindows())
            {
                return;                                                         // Windows stat semantics for file symlinks differ; see the Observed test
            }

            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string target = Write(Path.Combine(lib.Root, "elsewhere", "encode.mkv"), Converted, Stamp);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, target, false))
            {
                return;
            }

            string recordedFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp);   // what the monitor records after verification (follows the link)
            Assert.Equal(ReplaceRequest.DefaultSourceFingerprint(target), recordedFingerprint);
            Assert.NotEqual(Converted.Length, new FileInfo(temp).Length);          // the link's own length, not the content's

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,                            // what the encoder really produced
                ExpectedOutputFingerprint = recordedFingerprint,
                ExpectedOutputLastWriteUtc = File.GetLastWriteTimeUtc(temp),
                FinalOutputPath = source,
                BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"),
                RenameRetryDelayMs = 1,
            });

            Assert.Equal(ReplaceOutcome.Aborted, result.Outcome);
            Assert.Contains("Temporary output size changed (" + new FileInfo(temp).Length + " bytes", result.Message);
            Assert.Equal(Original, File.ReadAllText(source));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
            Assert.Equal(target, new FileInfo(temp).LinkTarget);                 // the link is untouched
            Assert.Equal(Converted, File.ReadAllText(target));
        }

        /// <summary>
        /// Wave 3 fix (was OBSERVED, contrived): when the recorded output size happens to equal what FileInfo reports for the LINK
        /// and no fingerprint / mtime is recorded, step 1 used to accept a symlinked temp and File.Move installed the LINK as the
        /// library file: the library entry became a pointer into another folder. Step 1 now refuses a temp with LinkTarget != null
        /// just like step 2 does for the source: Aborted, nothing moves, the link is untouched.
        /// </summary>
        [Fact]
        public void Replacer_Temp_Is_A_Symlink_Aborts_And_The_Link_Is_Not_Moved_Into_The_Library()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string target = Write(Path.Combine(lib.Root, "elsewhere", "encode.mkv"), Converted, Stamp);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, target, false))
            {
                return;
            }

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = new FileInfo(temp).Length,                  // whatever the stat of the link says: the size check cannot catch it
                FinalOutputPath = source,
                BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"),
                RenameRetryDelayMs = 1,
            });

            Assert.True(result.Outcome == ReplaceOutcome.Aborted, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Contains("symbolic link", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Original, File.ReadAllText(source));                    // the original is untouched ...
            Assert.Null(new FileInfo(source).LinkTarget);                        // ... and the library entry is still the regular file
            Assert.Equal(target, new FileInfo(temp).LinkTarget);                 // the link itself is untouched
            Assert.Equal(Converted, File.ReadAllText(target));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));    // nothing was moved to the backup folder
        }

        /// <summary>Null or empty fingerprint is skipped by design: the same-size/same-mtime rewrite is then invisible to the mtime check alone.</summary>
        [Fact]
        public void Replacer_Empty_ExpectedOutputFingerprint_Is_Skipped_By_Design_Same_Size_Same_Mtime_Rewrite_Passes_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            DateTime recordedMtime = File.GetLastWriteTimeUtc(temp);
            string tampered = new string('X', Converted.Length);
            File.WriteAllText(temp, tampered);
            File.SetLastWriteTimeUtc(temp, recordedMtime);

            ReplaceRequest request = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = Converted.Length, ExpectedOutputLastWriteUtc = recordedMtime,
                ExpectedOutputFingerprint = string.Empty,
                FinalOutputPath = source, BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"), RenameRetryDelayMs = 1,
            };

            ReplaceResult result = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.Replaced, result.Outcome);
            Assert.Equal(tampered, File.ReadAllText(source));                    // documented: no fingerprint, no protection against this
        }

        /// <summary>A fingerprint recorded for a file of ANOTHER size is caught by the size check first; a fingerprint of the right size but different content by the content check.</summary>
        [Fact]
        public void Replacer_Output_Fingerprint_Recorded_For_A_Different_File_Or_Size_Aborts_Before_Anything_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            string other = Write(Path.Combine(lib.Root, "other.bin"), Converted + "-longer");
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");

            ReplaceRequest wrongSizeFile = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp, TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length, ExpectedOutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(other),
                FinalOutputPath = source, BackupPath = backup, RenameRetryDelayMs = 1,
            };
            ReplaceResult sizeFirst = SafeReplacer.Replace(wrongSizeFile);
            Assert.Equal(ReplaceOutcome.Aborted, sizeFirst.Outcome);
            Assert.Contains("content changed", sizeFirst.Message);              // fingerprint of a different file (same size check passes: temp is still the right size)
            Assert.False(File.Exists(backup));

            ReplaceRequest wrongCase = new ReplaceRequest
            {
                SourcePath = source, SourceSize = Original.Length, SourceLastWriteUtc = Stamp, TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length, ExpectedOutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(temp).ToUpperInvariant(),
                FinalOutputPath = source, BackupPath = backup, RenameRetryDelayMs = 1,
            };
            Assert.Equal(ReplaceOutcome.Replaced, SafeReplacer.Replace(wrongCase).Outcome);   // hex case is not part of the identity
        }

        // ------------------------------------------------------------------ 3. Symlink abort at step 2

        /// <summary>A dangling source symlink is refused before anything moves (.NET 10 Linux: FileInfo.Exists is true for a dangling link, so the LinkTarget check fires; elsewhere "no longer exists").</summary>
        [Fact]
        public void Replacer_Source_Is_A_Dangling_Symlink_Aborts_Nothing_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            if (!TryCreateSymlink(Path.Combine(lib.Root, "M.mkv"), Path.Combine(lib.Root, "missing-target.mkv"), false))
            {
                return;
            }

            string link = Path.Combine(lib.Root, "M.mkv");
            FileInfo recorded = new FileInfo(link);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = link, SourceSize = recorded.Length, SourceLastWriteUtc = recorded.LastWriteTimeUtc,
                TempOutputPath = temp, ExpectedOutputSize = Converted.Length, FinalOutputPath = link, BackupPath = backup, RenameRetryDelayMs = 1,
            });

            Assert.Equal(ReplaceOutcome.Aborted, result.Outcome);
            Assert.True(result.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase) || result.Message.Contains("no longer exists", StringComparison.OrdinalIgnoreCase), result.Message);
            Assert.NotNull(new FileInfo(link).LinkTarget);                     // the link is untouched
            Assert.False(File.Exists(backup));
            Assert.Equal(Converted, File.ReadAllText(temp));
        }

        /// <summary>A source reached through a symlinked DIRECTORY (junction on Windows) is a regular file: LinkTarget of the file itself is null, so it is replaced normally.</summary>
        [Fact]
        public void Replacer_Source_Inside_A_Symlinked_Directory_Is_A_Regular_File_And_Is_Replaced()
        {
            using TempLibrary lib = new TempLibrary();
            string realDir = Path.Combine(lib.Root, "real");
            string source = Write(Path.Combine(realDir, "M.mkv"), Original, Stamp);
            string dirLink = Path.Combine(lib.Root, "link");
            if (OperatingSystem.IsWindows())
            {
                if (!AttackFs.TryCreateJunction(dirLink, realDir))
                {
                    return;
                }
            }
            else if (!TryCreateSymlink(dirLink, realDir, true))
            {
                return;
            }

            string viaLink = Path.Combine(dirLink, "M.mkv");
            Assert.Null(new FileInfo(viaLink).LinkTarget);                       // the file is not a link; only its parent folder is
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = viaLink, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = Converted.Length, FinalOutputPath = viaLink, BackupPath = backup, RenameRetryDelayMs = 1,
            });

            Assert.True(result.Outcome == ReplaceOutcome.Replaced, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Equal(Converted, File.ReadAllText(Path.Combine(realDir, "M.mkv")));   // the real file behind the link was replaced
            Assert.Equal(Original, File.ReadAllText(backup));
        }

        /// <summary>A symlink/junction to a DIRECTORY as the source path is not a file: aborted before anything moves.</summary>
        [Fact]
        public void Replacer_Source_Path_Is_A_Symlinked_Directory_Aborts_Nothing_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string realDir = Path.Combine(lib.Root, "real");
            Write(Path.Combine(realDir, "keep.mkv"), Original, Stamp);
            string dirLink = Path.Combine(lib.Root, "link");
            if (OperatingSystem.IsWindows())
            {
                if (!AttackFs.TryCreateJunction(dirLink, realDir))
                {
                    return;
                }
            }
            else if (!TryCreateSymlink(dirLink, realDir, true))
            {
                return;
            }

            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            string backup = Path.Combine(lib.Root, "_b", "M.mkv");
            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = dirLink, SourceSize = Original.Length, SourceLastWriteUtc = Stamp,
                TempOutputPath = temp, ExpectedOutputSize = Converted.Length, FinalOutputPath = dirLink, BackupPath = backup, RenameRetryDelayMs = 1,
            });

            Assert.Equal(ReplaceOutcome.Aborted, result.Outcome);
            Assert.Equal(Original, File.ReadAllText(Path.Combine(realDir, "keep.mkv")));
            Assert.False(File.Exists(backup));
        }

        // ------------------------------------------------------------------ 4. IsProcessed live-mtime fallback

        /// <summary>
        /// Without a recorded output mtime the fallback compares the live mtime of the file with the scanner's stat of the SAME
        /// file, so it always matches: any file of the recorded size at the final path counts as our output. Conservative (never
        /// re-encodes), but it is no longer an identity check. Part C records OutputLastWriteUtc after every replace, so only
        /// journals written before that (or a recovery that could not stat the file) are affected.
        /// </summary>
        [Fact]
        public void IsProcessed_Without_A_Recorded_Output_Mtime_Any_Same_Size_File_At_The_Final_Path_Counts_As_Our_Output_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = "converted".Length;
            done.OutputLastWriteUtc = null;

            Write(output, "tampered!", Stamp.AddDays(50));                        // another file, same size, any mtime
            ScannedFile foreign = new ScannedFile(output, "M.mkv", "tampered!".Length, Stamp.AddDays(50));

            Assert.True(JournalIndex.IsProcessed(journal, foreign));              // documented: path + size is all that is left
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "tampered!".Length + 1, Stamp.AddDays(50))));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void IsProcessed_With_Null_Or_Empty_FinalOutputPath_Never_Throws_And_Falls_Back_To_The_Source_Identity(string finalPath)
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = finalPath;
            done.OutputSize = 9;
            done.OutputLastWriteUtc = null;

            ScannedFile sameAsSource = new ScannedFile(Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            ScannedFile unrelated = new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 9, Stamp.AddDays(1));

            Assert.True(JournalIndex.IsProcessed(journal, sameAsSource));         // the source-identity rule still applies
            Assert.False(JournalIndex.IsProcessed(journal, unrelated));           // no output identity, no match, no exception
        }

        /// <summary>
        /// Wave 3 fix (was OBSERVED): a journal string containing a NUL character (hand-edited, or \u0000 in JSON) reached
        /// Path.GetFullPath through SamePath, which threw ArgumentException out of IsProcessed, i.e. out of the scan. SamePath
        /// now returns false for a path that cannot be normalised: the entry simply does not match, nothing throws.
        /// </summary>
        [Theory]
        [InlineData("/lib/\0.mkv", "/lib/M.mkv")]     // the journal's final output path
        [InlineData("\0", "/lib/M.mkv")]              // nothing but the NUL
        [InlineData("/lib/M.mkv", "/lib/\0.mkv")]     // the scanned path (hand-built ScannedFile)
        public void IsProcessed_With_A_Nul_Character_In_FinalOutputPath_Is_Not_Processed_And_Does_Not_Throw(string finalPath, string scannedPath)
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, "/lib/orig-M.mkv", "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = finalPath;
            done.OutputSize = 7;
            done.OutputLastWriteUtc = Stamp;

            bool processed = true;
            Exception thrown = Record.Exception(() => processed = JournalIndex.IsProcessed(journal, new ScannedFile(scannedPath, "M.mkv", 7, Stamp)));

            Assert.Null(thrown);
            Assert.False(processed);                                             // a path that cannot be normalised never matches
        }

        // ------------------------------------------------------------------ 4b. OutputFingerprint identity

        /// <summary>
        /// Wave 3: OutputFingerprint makes the output rule an identity check again. Without a recorded OutputLastWriteUtc the
        /// live mtime of the file is compared with the scanner's stat of the same file (always equal), so only path + size
        /// identified our output (see the Documented_Limit above). With the fingerprint recorded, a same-size tampered file at
        /// the final path is no longer taken for ours.
        /// </summary>
        [Fact]
        public void IsProcessed_With_A_Recorded_OutputFingerprint_A_Same_Size_Tampered_Output_Is_Not_Our_Output()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = "converted".Length;
            done.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(output);   // recorded after verification
            done.OutputLastWriteUtc = null;

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, File.GetLastWriteTimeUtc(output))));   // ours
            done.OutputFingerprint = done.OutputFingerprint.ToUpperInvariant();
            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, File.GetLastWriteTimeUtc(output))));   // hex case is not identity

            const string tampered = "tampered!";                                // same length, other content
            Assert.Equal("converted".Length, tampered.Length);
            Write(output, tampered, Stamp.AddDays(50));
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", tampered.Length, Stamp.AddDays(50))));   // not ours any more
        }

        /// <summary>The fingerprint also closes the coarse-mtime hole: same size, same reported mtime as recorded, other content.</summary>
        [Fact]
        public void IsProcessed_Output_Fingerprint_Guards_A_Recorded_OutputLastWriteUtc_And_Falls_Back_When_The_File_Cannot_Be_Read()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = Job(journal, Path.Combine(lib.Root, "orig-M.mkv"), "orig-M.mkv", 5, Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = "converted".Length;
            done.OutputLastWriteUtc = Stamp.AddDays(1);
            done.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(output);

            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, Stamp.AddDays(1))));

            Write(output, "tampered!", Stamp.AddDays(1));                        // same size, same reported mtime (FAT / restored stamp)
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, Stamp.AddDays(1))));

            File.Delete(output);                                                // nothing to fingerprint: the recorded identity stands on its own
            Assert.True(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, Stamp.AddDays(1))));
        }

        // ------------------------------------------------------------------ 5. BackupSpaceBudget boundaries

        [Theory]
        [InlineData(10L, 10L, 0L, true)]      // used == limit, nothing to add
        [InlineData(5L, 10L, 5L, true)]       // incoming == limit - used exactly (boundary)
        [InlineData(5L, 10L, 6L, false)]      // one byte over
        [InlineData(10L, 10L, 1L, false)]     // used == limit, the replace adds the original -> blocked
        [InlineData(11L, 10L, 0L, false)]     // over the limit
        [InlineData(long.MaxValue, long.MaxValue, 0L, true)]
        [InlineData(0L, long.MaxValue, long.MaxValue, true)]   // no addition anywhere, so no overflow
        [InlineData(long.MaxValue - 1, long.MaxValue, 1L, true)]
        [InlineData(0L, 10L, -1L, false)]     // negative incoming
        [InlineData(-1L, 10L, 1L, false)]     // negative used
        [InlineData(-1L, 0L, 1L, true)]       // unlimited: negative used cannot be "over no limit"
        [InlineData(long.MinValue, 0L, long.MinValue, true)]   // unlimited, garbage values: still no wrap-around into a limit
        public void Budget_Boundary_Table_Fail_Closed(long used, long limit, long incoming, bool expected)
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = used, LimitBytes = limit, IncomingBytes = incoming };
            Assert.Equal(expected, budget.CanAccept);
            Assert.Equal(limit == 0, budget.IsUnlimited);
            Assert.True(budget.FreeBytes >= 0L);                                 // never negative, never wraps
        }

        /// <summary>Unlimited with a negative (corrupt) used value is accepted and described as a negative number: cosmetic, nothing can be over "no limit". A negative limit is described as paused.</summary>
        [Fact]
        public void Budget_Unlimited_With_Negative_Used_Describes_A_Negative_Number_Documented_Limit()
        {
            BackupSpaceBudget unlimited = new BackupSpaceBudget { UsedBytes = -5, LimitBytes = 0 };
            Assert.Equal("-0.0 GB used (no limit)", unlimited.DescribeUsed());
            Assert.Equal("-1.0 GB used (no limit)", new BackupSpaceBudget { UsedBytes = -1073741824L, LimitBytes = 0 }.DescribeUsed());
            Assert.Equal("Backup space limit reached (-0.0 GB used (no limit)). Clear backups to continue converting.", unlimited.DescribeBlocked());

            BackupSpaceBudget negativeLimit = new BackupSpaceBudget { UsedBytes = -5, LimitBytes = -1 };
            Assert.Equal("Backup space limit reached (0.0 GB used (invalid negative limit; converting is paused)). Clear backups to continue converting.", negativeLimit.DescribeBlocked());
        }

        // ------------------------------------------------------------------ 6. BackupSpaceMeter roots

        [Fact]
        public void Meter_Root_Variants_Trailing_Slashes_Dot_Segments_And_Case_Fold_To_One_Measurement()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "a.bin"), 10 * Kb);

            string[] variants =
            {
                root, root + "/", root + "//", root + "/.", root + "/./", root + "/./.",
                Path.Combine(lib.Root, ".", "backup"), Path.Combine(lib.Root, "backup", "..", "backup"),
                root.ToUpperInvariant(),
            };

            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(variants));
            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar }));
        }

        [Fact]
        public void Meter_Root_That_Is_A_File_Is_Skipped_And_Counts_As_Zero()
        {
            using TempLibrary lib = new TempLibrary();
            string file = WriteBytes(Path.Combine(lib.Root, "not-a-folder"), 10 * Kb);
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "a.bin"), 10 * Kb);

            Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new[] { file }));
            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { file, root }));   // the real root is still measured
        }

        /// <summary>
        /// Wave 3 fix (was DOCUMENTED LIMIT): nested backup roots of two libraries (D:\Backups and D:\Backups\B) describe the
        /// same bytes. After normalisation the roots are sorted by length and a root nested under an already accepted root is
        /// skipped, so the files of the inner root are counted once whatever the order, spelling or case of the roots.
        /// </summary>
        [Fact]
        public void Meter_Nested_Backup_Roots_Are_Counted_Once()
        {
            using TempLibrary lib = new TempLibrary();
            string outer = Path.Combine(lib.Root, "backups");
            string inner = Path.Combine(outer, "library-b");
            WriteBytes(Path.Combine(inner, "a.bin"), 100);
            WriteBytes(Path.Combine(outer, "b.bin"), 40);

            Assert.Equal(140L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer }));
            Assert.Equal(140L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer, inner }));
            Assert.Equal(140L, BackupSpaceMeter.MeasureUsedBytes(new[] { inner, outer }));                                   // order does not matter
            Assert.Equal(140L, BackupSpaceMeter.MeasureUsedBytes(new[] { inner + "/", outer + Path.DirectorySeparatorChar, inner.ToUpperInvariant(), outer }));   // spelling and case neither
            Assert.Equal(140L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer, Path.Combine(outer, "library-b"), Path.Combine(outer, "library-b", "deeper") }));   // three levels

            // A sibling that merely shares the prefix is still its own root ("backups" vs "backups-old").
            string sibling = Path.Combine(lib.Root, "backups-old");
            WriteBytes(Path.Combine(sibling, "c.bin"), 10);
            Assert.Equal(150L, BackupSpaceMeter.MeasureUsedBytes(new[] { outer, sibling }));
        }

        /// <summary>A root that is itself a directory symlink (junction on Windows) is followed and measured; it is not folded with the path of its target.</summary>
        [Fact]
        public void Meter_Root_That_Is_A_Directory_Symlink_Is_Followed_And_Not_Folded_With_Its_Target_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string real = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(real, "a.bin"), 100);
            string link = Path.Combine(lib.Root, "backup-link");
            if (OperatingSystem.IsWindows())
            {
                if (!AttackFs.TryCreateJunction(link, real))
                {
                    return;
                }
            }
            else if (!TryCreateSymlink(link, real, true))
            {
                return;
            }

            Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { link }));
            Assert.Equal(100L, BackupSpaceMeter.MeasureUsedBytes(new[] { link, link + Path.DirectorySeparatorChar }));
            Assert.Equal(200L, BackupSpaceMeter.MeasureUsedBytes(new[] { link, real }));   // same bytes, two spellings, two roots
        }

        /// <summary>
        /// Windows-style roots on the Linux runner: GetFullPath treats them as relative names, they do not exist, they count as
        /// zero and never throw. On Windows the same strings would be normalised to "C:\Backups" / "\\server\share\backups" (the
        /// trailing separator is removed on every OS) and measured when reachable. An UNREACHABLE UNC share is indistinguishable
        /// from an empty backup root here (Directory.Exists is false for both): the meter fails open, the replacer's
        /// CreateDirectory/Move in step 3/4 fails closed before anything moves.
        /// </summary>
        [Fact]
        public void Meter_Windows_Style_And_Unc_Roots_Do_Not_Throw_And_Count_As_Zero_On_Linux()
        {
            if (OperatingSystem.IsWindows())
            {
                return;                                                         // the Windows semantics are reasoned about in the summary
            }

            Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new[] { @"C:\Backups\", @"\\server\share\backups\", @"\\server\share\backups" }));
            Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new string[] { null, string.Empty, "   ", "\0" }));
        }

        // ------------------------------------------------------------------ 7. BackupRetention dry run / failed delete

        /// <summary>The whole journal is byte-identical after dry runs of Clean and DeleteAll across EVERY branch (would-delete, kept, suspicious x3, already-gone, ineligible), and after Clean with auto-delete off.</summary>
        [Fact]
        public void Retention_Dry_Run_Leaves_The_Entire_Journal_Byte_Identical_Across_Every_Branch()
        {
            using TempLibrary lib = new TempLibrary();
            DateTime now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob deletable = CompletedJob(journal, lib, "old", now.AddDays(-40));
            LibraryJob young = CompletedJob(journal, lib, "young", now.AddDays(-1));
            LibraryJob outputMissing = CompletedJob(journal, lib, "no-output", now.AddDays(-40));
            File.Delete(outputMissing.FinalOutputPath);
            LibraryJob gone = CompletedJob(journal, lib, "gone", now.AddDays(-40));
            File.Delete(gone.BackupPath);
            LibraryJob dirAtBackupPath = CompletedJob(journal, lib, "dir", now.AddDays(-40));
            File.Delete(dirAtBackupPath.BackupPath);
            Directory.CreateDirectory(dirAtBackupPath.BackupPath);
            LibraryJob foreign = CompletedJob(journal, lib, "foreign", now.AddDays(-40));
            File.SetLastWriteTimeUtc(foreign.BackupPath, Stamp.AddHours(3));   // same size, another mtime: not our original
            LibraryJob unverified = CompletedJob(journal, lib, "unverified", now.AddDays(-40), verified: false);
            string before = Snapshot(journal);
            Dictionary<string, int> eventsBefore = journal.Jobs.ToDictionary(j => j.Id, j => j.History.Count);

            RetentionReport clean = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, now, true, s => { });

            Assert.Equal(0, clean.Deleted);
            Assert.Equal(1, clean.WouldDelete);                                 // old
            Assert.Equal(1, clean.Kept);                                        // young
            Assert.Equal(3, clean.Suspicious);                                  // no-output, dir, foreign
            Assert.Equal(1, clean.AlreadyGone);                                 // gone
            Assert.Equal(0, clean.Failed);
            Assert.Equal(before, Snapshot(journal));

            RetentionReport all = BackupRetention.DeleteAll(journal, now, true, s => { });

            Assert.Equal(0, all.Deleted);
            Assert.Equal(2, all.WouldDelete);                                   // old + young (age ignored)
            Assert.Equal(0, all.Kept);
            Assert.Equal(3, all.Suspicious);
            Assert.Equal(1, all.AlreadyGone);
            Assert.Equal(0, all.Failed);
            Assert.Equal(before, Snapshot(journal));

            RetentionReport off = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = false }, now, false, s => { });

            Assert.Equal(0, off.Deleted + off.WouldDelete + off.Kept + off.Suspicious + off.AlreadyGone + off.Failed);
            Assert.Equal(before, Snapshot(journal));

            foreach (LibraryJob job in journal.Jobs)
            {
                Assert.Null(job.BackupDeletedUtc);
                Assert.Equal(eventsBefore[job.Id], job.History.Count);
                Assert.Equal(JobState.Completed, job.State);
            }

            Assert.All(new[] { deletable, young, foreign, unverified }, j => Assert.Equal(Original, File.ReadAllText(j.BackupPath)));
            Assert.True(Directory.Exists(dirAtBackupPath.BackupPath));
            Assert.Empty(Directory.GetFiles(lib.Root, "*.corrupt-*"));
        }

        /// <summary>
        /// Real run whose delete fails (backup folder made read-only as a non-root user): Failed++, the backup is intact,
        /// BackupDeletedUtc stays null, and the failure is recorded in the job's History (Wave 3 fix: it used to be a log line
        /// only, so the journal kept no trace of a backup that should have been gone).
        /// </summary>
        [Fact]
        public void Retention_Real_Run_With_A_Failing_Delete_Reports_Failed_And_Keeps_The_Backup_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;                                                         // needs POSIX permissions as a non-root user
            }

            using TempLibrary lib = new TempLibrary();
            DateTime now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = CompletedJob(journal, lib, "old", now.AddDays(-40));
            int eventsBefore = job.History.Count;
            string backupDir = Path.GetDirectoryName(job.BackupPath);
            File.SetUnixFileMode(backupDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                RetentionReport report = BackupRetention.DeleteAll(journal, now, false, s => { });

                Assert.Equal(0, report.Deleted);
                Assert.Equal(0, report.WouldDelete);
                Assert.Equal(1, report.Failed);
                Assert.Equal(Original, File.ReadAllText(job.BackupPath));
                Assert.Null(job.BackupDeletedUtc);
                Assert.Equal(eventsBefore + 1, job.History.Count);               // the failed delete leaves a journal trace
                JobEvent failure = job.History[job.History.Count - 1];
                Assert.Equal(JobState.Completed, failure.State);
                Assert.Equal(now, failure.TimestampUtc);
                Assert.StartsWith("Backup retention: the backup could not be deleted (", failure.Message);
                Assert.EndsWith(").", failure.Message);
                this.output.WriteLine("executed as uid " + geteuid() + ": the read-only backup folder made backup.Delete() fail (Failed=" + report.Failed + "): " + failure.Message);
            }
            finally
            {
                File.SetUnixFileMode(backupDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Assert.Equal(1, BackupRetention.DeleteAll(journal, now, false, s => { }).Deleted);   // works once the folder is writable again
            Assert.False(File.Exists(job.BackupPath));
            Assert.Equal(now, job.BackupDeletedUtc);
            Assert.Equal(eventsBefore + 2, job.History.Count);                   // ... and that success is the only other event
        }

        // ------------------------------------------------------------------ 8. RecoveryService AwaitingBackupSpace branch

        [Fact]
        public void AwaitingBackupSpace_Temp_Path_Is_A_Directory_Goes_To_Review_And_The_Directory_Is_Not_Touched()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "keep.txt"), "x");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.Verification.Passed = true;
            job.Attempt = 2;
            job.QueueTaskId = "stale";

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.Equal("The verified output disappeared while waiting for backup space.", job.StatusMessage);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(2, job.Attempt);
            Assert.Equal(0, report.Requeued);
            Assert.Equal("x", File.ReadAllText(Path.Combine(temp, "keep.txt")));   // never deleted (it is not ours to delete)
        }

        /// <summary>
        /// Wave 3 fix (was OBSERVED, .NET 10 Linux): File.Exists is true for a DANGLING symlink, so a job whose temp became a
        /// dangling link used to stay AwaitingBackupSpace until the replacer aborted on the size check. A symbolic link is never
        /// our verified output (SafeReplacer refuses one at step 1 as well), so the job goes to Review and the link is left
        /// untouched. On Windows File.Exists is false for a dangling link and the "disappeared" branch applies.
        /// </summary>
        [Fact]
        public void AwaitingBackupSpace_Temp_Is_A_Dangling_Symlink_Goes_To_Review()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            using TempLibrary lib = new TempLibrary();
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, Path.Combine(lib.Root, "vanished.mkv"), false))
            {
                return;
            }

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.OutputSize = Converted.Length;
            job.Verification.Passed = true;
            job.QueueTaskId = "stale";

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.True(File.Exists(temp), "precondition: .NET 10 Linux reports a dangling link as existing");
            Assert.Equal(JobState.Review, job.State);
            Assert.Contains("symbolic link", job.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Null(job.QueueTaskId);
            Assert.Equal(Path.Combine(lib.Root, "vanished.mkv"), new FileInfo(temp).LinkTarget);   // the link is untouched
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));                     // nothing was moved or created
        }

        /// <summary>A temp that is a symlink to a REAL file (any OS that can create one) is not our verified output either: Review, link untouched, target untouched.</summary>
        [Fact]
        public void AwaitingBackupSpace_Temp_Is_A_Symlink_To_A_Real_File_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            string target = Write(Path.Combine(lib.Root, "elsewhere", "encode.mkv"), Converted);
            string temp = Path.Combine(lib.Root, "M.mkv.hbpart");
            if (!TryCreateSymlink(temp, target, false))
            {
                return;
            }

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.OutputSize = Converted.Length;
            job.Verification.Passed = true;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.Contains("symbolic link", job.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(target, new FileInfo(temp).LinkTarget);
            Assert.Equal(Converted, File.ReadAllText(target));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>
        /// Two consecutive Recovers keep the job out of every Part-C selection: ReconcileQueue (plan 5152: Queued with a QueueTaskId),
        /// the in-flight count (5177: Queued/Verifying/Replacing) and TryQueueNext (5183: Discovered or Queued without QueueTaskId).
        /// A Discovered sibling is what gets picked; the waiting job is still IsActive, so it is not re-discovered either.
        /// </summary>
        [Fact]
        public void AwaitingBackupSpace_Two_Restarts_Never_Match_The_Part_C_Queue_Selection()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob waiting = Job(journal, Path.Combine(lib.Root, "M.mkv"), "M.mkv", 4, Stamp);
            waiting.State = JobState.AwaitingBackupSpace;
            waiting.QueueTaskId = "stale";
            waiting.TempOutputPath = temp;
            LibraryJob discovered = Job(journal, Path.Combine(lib.Root, "N.mkv"), "N.mkv", 4, Stamp);

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            waiting.QueueTaskId = "stale-again";
            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.AwaitingBackupSpace, waiting.State);
            Assert.Null(waiting.QueueTaskId);
            Assert.Equal(Converted, File.ReadAllText(temp));
            Assert.True(JournalIndex.IsActive(waiting.State));
            Assert.Contains(journal.Active, j => j == waiting);

            Assert.DoesNotContain(journal.Jobs, j => j.State == JobState.Queued && !string.IsNullOrEmpty(j.QueueTaskId));   // ReconcileQueue (plan 5152)
            Assert.Equal(0, journal.Jobs.Count(j => j.State == JobState.Queued || j.State == JobState.Verifying || j.State == JobState.Replacing));   // in-flight (5177)
            LibraryJob next = journal.Jobs.Where(j => j.State == JobState.Discovered || (j.State == JobState.Queued && string.IsNullOrEmpty(j.QueueTaskId)))
                                         .OrderBy(j => j.CreatedUtc).FirstOrDefault();                           // TryQueueNext (5183)
            Assert.Same(discovered, next);
            Assert.Equal(2, waiting.History.Count(h => h.Message == "Still waiting for backup space after restart."));
        }

        // ------------------------------------------------------------------ 9. LibraryJournalStore.Load

        private static LibraryJournalStore Store(TempLibrary lib)
        {
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Directory.CreateDirectory(store.Directory);
            return store;
        }

        [Fact]
        public void Store_Load_Zero_Byte_Journal_Is_Set_Aside_As_Corrupt_And_Starts_Fresh()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = Store(lib);
            Guid id = Guid.NewGuid();
            File.WriteAllBytes(store.GetJournalPath(id), new byte[0]);

            LibraryJournal journal = store.Load(id);

            Assert.NotNull(journal);
            Assert.Empty(journal.Jobs);
            Assert.Equal(id, journal.LibraryId);
            Assert.False(File.Exists(store.GetJournalPath(id)));
            string aside = Assert.Single(Directory.GetFiles(store.Directory, Path.GetFileName(store.GetJournalPath(id)) + ".corrupt-*"));
            Assert.Equal(0, new FileInfo(aside).Length);                          // the empty file is kept for diagnosis
        }

        [Fact]
        public void Store_Load_Valid_Json_Without_Jobs_Is_An_Empty_Journal_And_The_File_Stays()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = Store(lib);
            Guid id = Guid.NewGuid();
            File.WriteAllText(store.GetJournalPath(id), "{\"SchemaVersion\":1}");

            LibraryJournal journal = store.Load(id);

            Assert.Empty(journal.Jobs);
            Assert.Equal(id, journal.LibraryId);
            Assert.True(File.Exists(store.GetJournalPath(id)));                   // nothing was set aside
            Assert.Empty(Directory.GetFiles(store.Directory, "*.corrupt-*"));
        }

        [Fact]
        public void Store_Load_Jobs_As_Object_Instead_Of_Array_Is_Set_Aside_And_Starts_Fresh()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = Store(lib);
            Guid id = Guid.NewGuid();
            File.WriteAllText(store.GetJournalPath(id), "{\"SchemaVersion\":1,\"Jobs\":{}}");

            LibraryJournal journal = store.Load(id);

            Assert.Empty(journal.Jobs);
            Assert.False(File.Exists(store.GetJournalPath(id)));
            Assert.Single(Directory.GetFiles(store.Directory, "*.corrupt-*"));
        }

        /// <summary>The JSON literal "null" deserialises to a null journal: a fresh one is returned, but the file is not set aside (it is overwritten by the next Save).</summary>
        [Fact]
        public void Store_Load_Json_Null_Literal_Starts_Fresh_Without_Setting_The_File_Aside_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = Store(lib);
            Guid id = Guid.NewGuid();
            File.WriteAllText(store.GetJournalPath(id), "null");

            LibraryJournal journal = store.Load(id);

            Assert.Empty(journal.Jobs);
            Assert.True(File.Exists(store.GetJournalPath(id)));
            Assert.Empty(Directory.GetFiles(store.Directory, "*.corrupt-*"));
        }

        /// <summary>
        /// The journal vanishes between the directory probe and the open (user deletion, sync tool): Load never throws, never
        /// reads a half-written file, and returns either the full journal or the first-run empty one.
        /// </summary>
        [Fact]
        public void Store_Load_While_The_Journal_Is_Deleted_Under_It_Neither_Throws_Nor_Returns_A_Half_Journal()
        {
            if (System.OperatingSystem.IsWindows())
            {
                return;   // Windows refuses to delete a file that is open, so the delete-under-read race cannot be staged here
            }

            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = Store(lib);
            Guid id = Guid.NewGuid();
            string path = store.GetJournalPath(id);
            string json = JsonSerializer.Serialize(new LibraryJournal(id) { Jobs = new List<LibraryJob> { new LibraryJob { Id = "a", RelativePath = "a.mkv" } } });
            Random rng = new Random(12345);
            int loaded = 0;

            for (int i = 0; i < 200; i++)
            {
                File.WriteAllText(path + ".tmp", json);
                File.Move(path + ".tmp", path, true);                            // atomic publish: never a partial file to read
                Exception background = null;
                Thread deleter = new Thread(() =>
                {
                    try
                    {
                        Thread.Sleep(rng.Next(0, 2));
                        File.Delete(path);                                       // no-op when it is already gone
                    }
                    catch (Exception e)
                    {
                        background = e;
                    }
                });
                deleter.Start();
                LibraryJournal result = null;
                Exception failure = Record.Exception(() => result = store.Load(id));
                deleter.Join();

                Assert.Null(failure);
                Assert.Null(background);
                Assert.NotNull(result);
                Assert.InRange(result.Jobs.Count, 0, 1);
                loaded += result.Jobs.Count;
                Assert.Empty(Directory.GetFiles(store.Directory, "*.corrupt-*"));
                foreach (string leftover in new[] { path, path + ".tmp" })
                {
                    if (File.Exists(leftover))
                    {
                        File.Delete(leftover);
                    }
                }
            }

            this.output?.WriteLine("fully loaded " + loaded + " / 200 iterations (the rest were first-run empties)");
        }

        private readonly Xunit.Abstractions.ITestOutputHelper output;

        public Wave2FixAttackTests(Xunit.Abstractions.ITestOutputHelper output)
        {
            this.output = output;
        }
    }
}
