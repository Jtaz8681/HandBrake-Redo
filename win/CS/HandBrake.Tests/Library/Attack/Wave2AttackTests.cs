namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Threading;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;
    using HandBrake.App.Core.Library.Verification;

    using Xunit;

    /// <summary>
    /// Wave 2 adversarial scenarios (B1-B6, B9) as regression tests for the Wave 2 review fixes. Tests that originally
    /// asserted a DEFECT (suffix "_Observed") were inverted to assert the FIXED behaviour when the fix landed; tests that
    /// document a limitation or a conservative behaviour keep their assertions. Tests guarded by an environment /
    /// privilege check self-skip (early return) when the host cannot create the precondition (symlink privilege, non-root
    /// POSIX user, second volume via HB_TEST_OTHER_VOLUME).
    /// </summary>
    [Collection("Attack")]
    public class Wave2AttackTests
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

        private static string WriteBytes(string path, long size, DateTime? mtime = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[size]);
            if (mtime.HasValue)
            {
                File.SetLastWriteTimeUtc(path, mtime.Value);
            }

            return path;
        }

        private static LibraryJob Job(LibraryJournal journal, TempLibrary lib, string name, long size, DateTime mtime) =>
            journal.Add(new ScannedFile(Path.Combine(lib.Root, name), name, size, mtime), "p", DateTime.UtcNow);

        /// <summary>A Completed, verified job whose output and backup are on disk and consistent with the recorded identity.</summary>
        private static (LibraryJournal Journal, LibraryJob Job) CompletedJob(TempLibrary lib, string name, string outputBytes, string originalBytes, DateTime? completedUtc = null)
        {
            string final = Write(Path.Combine(lib.Root, name), outputBytes);
            string backup = Write(Path.Combine(lib.Root, "_b", name), originalBytes, Stamp);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(Path.Combine(lib.Root, "orig-" + name), "orig-" + name, originalBytes.Length, Stamp), "p", Stamp);
            job.State = JobState.Completed;
            job.CompletedUtc = completedUtc ?? Stamp;
            job.FinalOutputPath = final;
            job.OutputSize = outputBytes.Length;
            job.BackupPath = backup;
            job.SourceSize = originalBytes.Length;
            job.SourceLastWriteUtc = Stamp;
            job.Verification.Passed = true;
            return (journal, job);
        }

        private static void CreateHardLink(string link, string target)
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.StartsWith("exit=0", AttackFs.Cmd("mklink /H \"" + link + "\" \"" + target + "\""));
                return;
            }

            ProcessStartInfo psi = new ProcessStartInfo("ln") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(target);
            psi.ArgumentList.Add(link);
            using (Process p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                Assert.True(p.WaitForExit(10000), "ln did not exit");
                Assert.True(p.ExitCode == 0, "ln failed: " + output);
            }
        }

        // ------------------------------------------------------------------ 1. AwaitingBackupSpace recovery (was the IMPORTANT defect: own recovery branch now)

        /// <summary>
        /// B7 step 0 / B9 step 4: a job waiting for backup space must stay AwaitingBackupSpace across restarts. Routing it
        /// through the interrupted-encode path parked it as Queued with a .hbpart temp, which the NEXT restart deleted as
        /// an interrupted encode; recovery now keeps the state, so the verified output survives any number of restarts.
        /// </summary>
        [Fact]
        public void AwaitingBackupSpace_Second_Recover_Keeps_State_Temp_Verification_And_Attempt()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "verified-output");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.QueueTaskId = null;
            job.TempOutputPath = temp;
            job.Attempt = 1;
            job.Verification.Passed = true;

            // Restart 1: nothing failed; the job keeps its state, temp path, verification and attempt count.
            RecoveryReport first = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            Assert.Equal(JobState.AwaitingBackupSpace, job.State);
            Assert.Equal(temp, job.TempOutputPath);
            Assert.True(job.Verification.Passed);
            Assert.Equal(1, job.Attempt);
            Assert.Equal(0, first.Requeued);

            // Restart 2: identical treatment; the verified output is still there.
            RecoveryReport second = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            Assert.Equal(JobState.AwaitingBackupSpace, job.State);
            Assert.True(File.Exists(temp));                     // the VERIFIED output survived both restarts
            Assert.Equal("verified-output", File.ReadAllText(temp));
            Assert.Equal(temp, job.TempOutputPath);
            Assert.True(job.Verification.Passed);
            Assert.Equal(1, job.Attempt);                         // never counted as a failed encoding attempt
            Assert.Equal(0, second.Requeued);
        }

        [Fact]
        public void AwaitingBackupSpace_Must_Keep_State_Temp_Verification_And_Attempt_Across_Two_Restarts()
        {
            using TempLibrary lib = new TempLibrary();
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "verified-output");
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = temp;
            job.Attempt = 1;
            job.Verification.Passed = true;

            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });
            RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.AwaitingBackupSpace, job.State);
            Assert.Equal("verified-output", File.ReadAllText(temp));
            Assert.Equal(temp, job.TempOutputPath);
            Assert.True(job.Verification.Passed);
            Assert.Equal(1, job.Attempt);
            Assert.Null(job.QueueTaskId);
        }

        /// <summary>Plan B9 step 4: missing temp while waiting -> Review (a human must look), not Queued with a dangling temp path that the queue would re-encode.</summary>
        [Fact]
        public void AwaitingBackupSpace_With_Missing_Temp_Goes_To_Review()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", 4, Stamp);
            job.State = JobState.AwaitingBackupSpace;
            job.TempOutputPath = Path.Combine(lib.Root, "gone.mkv.hbpart");
            job.Verification.Passed = true;
            int attemptBefore = job.Attempt;

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Review, job.State);
            Assert.Equal("The verified output disappeared while waiting for backup space.", job.StatusMessage);
            Assert.Equal(Path.Combine(lib.Root, "gone.mkv.hbpart"), job.TempOutputPath);   // kept for diagnosis; nothing is re-queued
            Assert.Equal(attemptBefore, job.Attempt);          // not a failed encoding attempt
            Assert.Equal(0, report.Requeued);
        }

        // ------------------------------------------------------------------ 2. BackupSpaceBudget

        [Fact]
        public void Budget_Over_Limit_With_No_Incoming_Original_Cannot_Accept()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 100, LimitBytes = 50, IncomingBytes = 0 };
            Assert.False(budget.CanAccept);
            Assert.Equal(0L, budget.FreeBytes);
            Assert.False(budget.IsUnlimited);
        }

        /// <summary>The sum is never computed any more: a negative IncomingBytes (or an overflow) must not un-block an over-limit budget.</summary>
        [Theory]
        [InlineData(100L, 50L, -200L)]                        // negative incoming
        [InlineData(long.MaxValue, 50L, long.MaxValue)]       // overflow would wrap negative
        public void Budget_Negative_Or_Overflowing_Incoming_Bytes_Fail_Closed(long used, long limit, long incoming)
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = used, LimitBytes = limit, IncomingBytes = incoming };
            Assert.False(budget.CanAccept);
            Assert.False(budget.IsUnlimited);
            Assert.Equal(0L, budget.FreeBytes);
        }

        /// <summary>"0 = unlimited" is implemented as LimitBytes == 0: a corrupt negative limit blocks (fail-closed), it never disables the budget.</summary>
        [Fact]
        public void Budget_Negative_Limit_Blocks_Fail_Closed()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 500, LimitBytes = -1, IncomingBytes = 1000 };
            Assert.False(budget.IsUnlimited);
            Assert.False(budget.CanAccept);
            Assert.Equal(0L, budget.FreeBytes);
            Assert.DoesNotContain("no limit", budget.DescribeUsed());
        }

        [Fact]
        public void Budget_DescribeUsed_With_Zero_Used_Exact_Strings()
        {
            Assert.Equal("0.0 GB used (no limit)", new BackupSpaceBudget { UsedBytes = 0, LimitBytes = 0 }.DescribeUsed());
            Assert.Equal("0.0 GB of 50.0 GB used", new BackupSpaceBudget { UsedBytes = 0, LimitBytes = 50L * 1073741824L }.DescribeUsed());

            // A sub-gigabyte limit keeps its fraction: a 500 MB limit reads "0.5 GB" (F0 rounded it down to "0 GB").
            Assert.Equal("0.0 GB of 0.5 GB used", new BackupSpaceBudget { UsedBytes = 0, LimitBytes = 500L * 1024 * 1024 }.DescribeUsed());
        }

        // ------------------------------------------------------------------ 3. BackupSpaceMeter

        [Fact]
        public void Meter_Does_Not_Follow_A_Directory_Symlink_Inside_The_Backup_Root()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "real.bin"), 10 * Kb);
            string outside = Path.Combine(lib.Root, "elsewhere");       // e.g. the library root itself
            WriteBytes(Path.Combine(outside, "huge.bin"), 300 * Kb);
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "link-to-elsewhere"), outside);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return;                                                 // no symlink privilege on this host
            }

            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root }));
            Assert.Equal(300 * Kb, new FileInfo(Path.Combine(outside, "huge.bin")).Length);
        }

        /// <summary>
        /// Path.GetFullPath keeps a trailing separator on Unix, so "root" and "root/" used to survive Distinct() and the same
        /// folder was measured twice (two libraries sharing one backup root, one entered with a trailing slash, doubled the
        /// used space). Roots are now normalised before de-duplication.
        /// </summary>
        [Fact]
        public void Meter_Root_With_A_Trailing_Separator_Is_Counted_Once()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "real.bin"), 10 * Kb);

            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root, root }));
            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root, root + Path.DirectorySeparatorChar }));
        }

        [Fact]
        public void Meter_Roots_Differing_By_A_Dot_Segment_Are_Counted_Once()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "real.bin"), 10 * Kb);

            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root, Path.Combine(lib.Root, ".", "backup") }));
        }

        [Fact]
        public void Meter_Skips_An_Unreadable_SubDirectory_Without_Throwing_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;                                                 // needs POSIX permissions as a non-root user
            }

            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "a.bin"), 10 * Kb);
            string locked = Path.Combine(root, "locked");
            WriteBytes(Path.Combine(locked, "secret.bin"), 100 * Kb);
            File.SetUnixFileMode(locked, UnixFileMode.None);
            try
            {
                Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root }));   // unreadable counts as zero, never fatal
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        [Fact]
        public void Meter_Tolerates_Files_Vanishing_During_Measurement()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            const int count = 1500;
            List<string> files = new List<string>();
            for (int i = 0; i < count; i++)
            {
                files.Add(WriteBytes(Path.Combine(root, "f" + i.ToString("D5", CultureInfo.InvariantCulture) + ".bin"), 1024));
            }

            Assert.Equal(count * 1024L, BackupSpaceMeter.MeasureUsedBytes(new[] { root }));

            Exception background = null;
            Thread deleter = new Thread(() =>
            {
                try
                {
                    foreach (string file in files)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception e)
                {
                    background = e;
                }
            });
            deleter.Start();
            long during = -1;
            Exception failure = Record.Exception(() => during = BackupSpaceMeter.MeasureUsedBytes(new[] { root }));   // files vanish under the enumerator
            deleter.Join();

            Assert.Null(failure);
            Assert.Null(background);
            Assert.InRange(during, 0L, count * 1024L);
            Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new[] { root }));
        }

        /// <summary>Path.GetFullPath used to run outside the try/catch, so one malformed root aborted the measurement of ALL roots; it is now skipped on its own.</summary>
        [Fact]
        public void Meter_With_A_Malformed_Root_Skips_It_And_Measures_The_Others()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "backup");
            WriteBytes(Path.Combine(root, "a.bin"), 10 * Kb);

            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { root, "bad\0path" }));   // no throw; the valid root is measured
            Assert.Equal(10 * Kb, BackupSpaceMeter.MeasureUsedBytes(new[] { "bad\0path", root }));   // also when the malformed root comes first
            Assert.Equal(0L, BackupSpaceMeter.MeasureUsedBytes(new[] { "bad\0path" }));
        }

        // ------------------------------------------------------------------ 4. BackupRetention.DeleteAll

        [Fact]
        public void DeleteAll_Backup_Path_Is_A_Directory_Is_Counted_Suspicious_And_Never_Deleted()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, "M.mkv", "converted", "original-bytes");
            File.Delete(job.BackupPath);
            Write(Path.Combine(job.BackupPath, "users-own-file.txt"), "keep");

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });

            Assert.Equal("keep", File.ReadAllText(Path.Combine(job.BackupPath, "users-own-file.txt")));
            Assert.Equal(0, report.Deleted);
            Assert.Equal(1, report.Suspicious);
            Assert.Null(job.BackupDeletedUtc);
        }

        [Fact]
        public void DeleteAll_Backup_Is_A_Hardlink_Shared_With_The_Library_Library_Copy_Survives()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, "M.mkv", "converted", "original-bytes");
            string libraryCopy = Path.Combine(lib.Root, "restored-by-user", "M.mkv");
            File.Delete(job.BackupPath);
            libraryCopy = Write(libraryCopy, "original-bytes", Stamp);
            CreateHardLink(job.BackupPath, libraryCopy);
            Assert.Equal(Stamp, File.GetLastWriteTimeUtc(job.BackupPath));

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });

            Assert.Equal(1, report.Deleted);
            Assert.False(File.Exists(job.BackupPath));
            Assert.Equal("original-bytes", File.ReadAllText(libraryCopy));    // the other link is untouched
            Assert.Equal("converted", File.ReadAllText(job.FinalOutputPath));
        }

        [Fact]
        public void DeleteAll_Output_Present_But_Truncated_Keeps_The_Backup_As_The_Last_Copy()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, "M.mkv", "converted-0123456789", "original-bytes");
            File.WriteAllText(job.FinalOutputPath, "converted");               // same file name, truncated later

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });

            Assert.Equal("original-bytes", File.ReadAllText(job.BackupPath));
            Assert.Equal(0, report.Deleted);
            Assert.Equal(1, report.Suspicious);
            Assert.Null(job.BackupDeletedUtc);
        }

        [Fact]
        public void DeleteAll_Dry_Run_Counts_WouldDelete_And_Deletes_Nothing()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, "M.mkv", "converted", "original-bytes");
            int events = job.History.Count;

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, true, s => { });

            Assert.Equal("original-bytes", File.ReadAllText(job.BackupPath));
            Assert.Equal(1, report.WouldDelete);
            Assert.Equal(0, report.Deleted);
            Assert.Null(job.BackupDeletedUtc);
            Assert.Equal(events, job.History.Count);
        }

        /// <summary>Dry run promises "only counts": the already-gone and suspicious branches only count (AlreadyGone / Suspicious), they never write to the journal.</summary>
        [Fact]
        public void DeleteAll_Dry_Run_Never_Mutates_The_Journal_For_Already_Gone_And_Suspicious_Backups()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob gone) = CompletedJob(lib, "a.mkv", "converted", "original-bytes");
            File.Delete(gone.BackupPath);
            (LibraryJournal _, LibraryJob suspicious) = CompletedJob(lib, "b.mkv", "converted", "original-bytes");
            journal.Jobs.Add(suspicious);
            File.Delete(suspicious.FinalOutputPath);                            // output gone -> last copy, suspicious
            int eventsBefore = suspicious.History.Count;

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, true, s => { });

            Assert.Null(gone.BackupDeletedUtc);                                 // not written during a DRY RUN
            Assert.Equal(eventsBefore, suspicious.History.Count);               // no history event during a DRY RUN
            Assert.Equal(1, report.AlreadyGone);                                // ... only counted
            Assert.Equal(1, report.Suspicious);
            Assert.Equal(0, report.WouldDelete);
            Assert.Equal(0, report.Deleted);
        }

        [Fact]
        public void DeleteAll_Ignores_Age_Future_CompletedUtc_Deletes_Only_Eligible_Jobs()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob future) = CompletedJob(lib, "a.mkv", "converted", "original-bytes", DateTime.UtcNow.AddDays(10));
            (LibraryJournal _, LibraryJob unverified) = CompletedJob(lib, "b.mkv", "converted", "original-bytes", DateTime.UtcNow.AddDays(10));
            journal.Jobs.Add(unverified);
            unverified.Verification.Passed = false;
            (LibraryJournal _, LibraryJob undated) = CompletedJob(lib, "c.mkv", "converted", "original-bytes", DateTime.UtcNow.AddDays(10));
            journal.Jobs.Add(undated);
            undated.CompletedUtc = null;
            (LibraryJournal _, LibraryJob failed) = CompletedJob(lib, "d.mkv", "converted", "original-bytes", DateTime.UtcNow.AddDays(10));
            journal.Jobs.Add(failed);
            failed.State = JobState.Failed;

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });

            Assert.Equal(1, report.Deleted);
            Assert.False(File.Exists(future.BackupPath));
            Assert.Equal("original-bytes", File.ReadAllText(unverified.BackupPath));
            Assert.Equal("original-bytes", File.ReadAllText(undated.BackupPath));
            Assert.Equal("original-bytes", File.ReadAllText(failed.BackupPath));
        }

        /// <summary>
        /// Linux: a backup that is a symlink is judged by the LINK's own size/mtime (lstat), which never match the recorded
        /// original, so it is reported Suspicious and kept; the target is never touched. Conservative and safe (documented
        /// limitation: such a backup is never cleaned up automatically).
        /// </summary>
        [Fact]
        public void DeleteAll_Backup_That_Is_A_Symlink_Is_Suspicious_And_Kept_Target_Survives()
        {
            using TempLibrary lib = new TempLibrary();
            (LibraryJournal journal, LibraryJob job) = CompletedJob(lib, "M.mkv", "converted", Original);
            string target = Path.Combine(lib.Root, "elsewhere", "real.mkv");
            File.Delete(job.BackupPath);
            target = Write(target, Original, Stamp);
            try
            {
                File.CreateSymbolicLink(job.BackupPath, target);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return;
            }

            RetentionReport report = BackupRetention.DeleteAll(journal, DateTime.UtcNow, false, s => { });

            Assert.Equal(0, report.Deleted);
            Assert.Equal(1, report.Suspicious);
            Assert.Null(job.BackupDeletedUtc);
            Assert.NotNull(new FileInfo(job.BackupPath).LinkTarget);                        // the link is still there ...
            Assert.Equal(Original, File.ReadAllText(target));                                 // ... and so is the file it points to
        }

        // ------------------------------------------------------------------ 5. Fingerprints

        /// <summary>
        /// Only the first and last 64 KB are hashed. For media files this misses an in-place edit of the middle (e.g. a
        /// remux tool rewriting a track in place) but a re-download always rewrites the container head/tail as well.
        /// </summary>
        [Fact]
        public void Fingerprint_Ignores_Changes_In_The_Middle_Of_A_200KB_File_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string path = Path.Combine(lib.Root, "big.bin");
            byte[] data = new byte[200 * Kb];
            new Random(1).NextBytes(data);
            File.WriteAllBytes(path, data);
            string before = ReplaceRequest.DefaultSourceFingerprint(path);
            Assert.Equal(128, before.Length);                                  // head hash + tail hash

            data[100 * Kb] ^= 0xFF;                                            // middle: outside the first/last 64 KB
            File.WriteAllBytes(path, data);
            Assert.Equal(before, ReplaceRequest.DefaultSourceFingerprint(path));   // NOT seen by the identity check

            data[10] ^= 0xFF;                                                  // head
            File.WriteAllBytes(path, data);
            Assert.NotEqual(before, ReplaceRequest.DefaultSourceFingerprint(path));
        }

        [Theory]
        [InlineData(1L)]
        [InlineData(64 * 1024L)]        // exactly 64 KB: one hash covering the whole file
        [InlineData(100 * 1024L)]       // < 128 KB: head 64 K + tail (size - 64 K) cover every byte
        [InlineData(128 * 1024L)]       // boundary: still fully covered
        public void Fingerprint_Covers_Every_Byte_Of_Files_Up_To_128KB(long size)
        {
            using TempLibrary lib = new TempLibrary();
            string path = Path.Combine(lib.Root, "f.bin");
            byte[] data = new byte[size];
            new Random(2).NextBytes(data);
            File.WriteAllBytes(path, data);
            string before = ReplaceRequest.DefaultSourceFingerprint(path);
            Assert.Equal(size <= 64 * Kb ? 64 : 128, before.Length);

            foreach (int offset in new[] { 0, (int)(size / 2), (int)(size - 1) })
            {
                byte[] changed = (byte[])data.Clone();
                changed[offset] ^= 0xFF;
                File.WriteAllBytes(path, changed);
                Assert.NotEqual(before, ReplaceRequest.DefaultSourceFingerprint(path));
            }
        }

        [Fact]
        public void Fingerprint_Blind_Spot_Starts_At_128KB_Plus_One_Byte_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string path = Path.Combine(lib.Root, "f.bin");
            byte[] data = new byte[128 * Kb + 1];
            File.WriteAllBytes(path, data);
            string before = ReplaceRequest.DefaultSourceFingerprint(path);
            data[64 * Kb] = 0xFF;                                              // the single uncovered byte
            File.WriteAllBytes(path, data);
            Assert.Equal(before, ReplaceRequest.DefaultSourceFingerprint(path));
        }

        [Fact]
        public void Fingerprint_Of_An_Empty_File_Is_The_Sha256_Of_Nothing_And_Does_Not_Throw()
        {
            using TempLibrary lib = new TempLibrary();
            string path = Path.Combine(lib.Root, "empty.bin");
            File.WriteAllBytes(path, new byte[0]);

            string fingerprint = ReplaceRequest.DefaultSourceFingerprint(path);

            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                Assert.Equal(BitConverter.ToString(sha.ComputeHash(new byte[0])).Replace("-", string.Empty), fingerprint);
            }

            Assert.Equal(64, fingerprint.Length);
        }

        // ------------------------------------------------------------------ 6. ExpectedOutputLastWriteUtc granularity

        /// <summary>
        /// Same size + same reported mtime = accepted by the size/mtime checks. On a volume with coarse mtime granularity
        /// (FAT/exFAT 2 s, some SMB shares 1 s) or after a tool restored the timestamp, a same-length rewrite between
        /// verification and replace passes those checks when no ExpectedOutputFingerprint was recorded (documented residual
        /// limit); with the fingerprint recorded, step 1 aborts (see SafeReplacerTests).
        /// </summary>
        [Fact]
        public void Temp_Rewritten_With_The_Same_Size_And_The_Same_Reported_Mtime_Passes_The_Mtime_Check_Without_A_Fingerprint_Documented_Limit()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "M.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), "verified-encode");
            DateTime recorded = File.GetLastWriteTimeUtc(temp);
            Assert.Equal("tampered-encode".Length, "verified-encode".Length);         // same length, different content
            File.WriteAllBytes(temp, Encoding.ASCII.GetBytes("tampered-encode"));   // same length, different content
            File.SetLastWriteTimeUtc(temp, recorded);                               // what a 1-2 s granularity or a restored timestamp reports

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = "verified-encode".Length,
                ExpectedOutputLastWriteUtc = recorded,
                FinalOutputPath = Path.Combine(lib.Root, "M.mkv"),
                BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"),
            });

            Assert.True(result.Outcome == ReplaceOutcome.Replaced, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Equal("tampered-encode", File.ReadAllText(Path.Combine(lib.Root, "M.mkv")));   // installed although the verified bytes changed
            Assert.Equal(Original, File.ReadAllText(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>
        /// A logging delegate that throws (full disk, disposed sink) is swallowed and the rollback runs: the caller gets a
        /// RolledBack result with the original back in place, never an exception with the original stranded in the backup
        /// folder.
        /// </summary>
        [Fact]
        public void Replacer_Throwing_Log_Delegate_During_The_Rename_Retries_Still_Rolls_Back()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string final = Path.Combine(lib.Root, "orig.mkv.out");                  // a directory forces every rename attempt to fail
            Directory.CreateDirectory(final);
            string backup = Path.Combine(lib.Root, "_b", "orig.mkv");

            ReplaceResult result = null;
            Exception thrown = Record.Exception(() => result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,
                FinalOutputPath = final,
                BackupPath = backup,
                RenameAttempts = 2,
                RenameRetryDelayMs = 1,
                Log = s => throw new InvalidOperationException("logger down"),
            }));

            Assert.Null(thrown);
            Assert.True(result.Outcome == ReplaceOutcome.RolledBack, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Equal(Original, File.ReadAllText(source));                       // the original is back in place ...
            Assert.False(File.Exists(backup));                                       // ... the backup was consumed by the rollback
            Assert.Equal(Converted, File.ReadAllText(temp));                         // ... and the output was kept as the temp
        }

        /// <summary>
        /// Linux, backup folder on another file system (NAS/tmpfs mount): DefaultSameVolume says "same" ("/" == "/") and relies on
        /// File.Move. On .NET 10 File.Move falls back to copy + delete across devices, so the replace succeeds. That
        /// copy is not atomic: a crash in the middle leaves a partial file at the backup path and the original in place
        /// (Recovery -> Failed; a retry then aborts on "Backup path already exists" until the partial file is removed).
        /// </summary>
        [Fact]
        public void Replacer_Backup_Folder_On_Another_File_System_Is_Handled_By_File_Move()
        {
            string other = Environment.GetEnvironmentVariable("HB_TEST_OTHER_VOLUME");
            if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(other) || !Directory.Exists(other))
            {
                return;
            }

            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "orig.mkv"), Original, Stamp);
            string temp = Write(Path.Combine(lib.Root, "orig.mkv.hbpart"), Converted);
            string backup = Path.Combine(other, "orig-" + Guid.NewGuid().ToString("N") + ".mkv");

            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = source,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,
                FinalOutputPath = Path.Combine(lib.Root, "orig.mkv"),
                BackupPath = backup,
                RenameRetryDelayMs = 1,
            });

            Assert.True(result.Outcome == ReplaceOutcome.Replaced, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Equal(Original, File.ReadAllText(backup));
            Assert.Equal(Converted, File.ReadAllText(Path.Combine(lib.Root, "orig.mkv")));
            Assert.False(File.Exists(temp));
        }

        /// <summary>
        /// Linux: a symlinked source. FileInfo reports the LINK's own size (target path length) and mtime, which is also what
        /// the scanner records, so the identity check alone would pass and the link (not the file) would be moved to the
        /// backup folder: a "backup" that is only a symlink to the original still sitting at its target path. The replacer
        /// now refuses a symbolic link before anything moves.
        /// </summary>
        [Fact]
        public void Replacer_Source_Is_A_Symlink_Aborts_Nothing_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string target = Write(Path.Combine(lib.Root, "target", "real.mkv"), Original, Stamp);
            string link = Path.Combine(lib.Root, "M.mkv");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return;
            }

            // What the scanner would have recorded: the link's own stat (lstat), not the target's.
            FileInfo recorded = new FileInfo(link);
            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = link,
                SourceSize = recorded.Length,
                SourceLastWriteUtc = recorded.LastWriteTimeUtc,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,
                FinalOutputPath = link,
                BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"),
                RenameRetryDelayMs = 1,
            });

            Assert.True(result.Outcome == ReplaceOutcome.Aborted, "outcome=" + result.Outcome + " msg=" + result.Message + " link len=" + recorded.Length + " mtime=" + recorded.LastWriteTimeUtc.ToString("o"));
            Assert.Contains("symbolic link", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Original, File.ReadAllText(target));                     // the real original is untouched
            Assert.Equal(target, new FileInfo(link).LinkTarget);                   // the library entry is still the link ...
            Assert.Equal(Converted, File.ReadAllText(temp));                       // ... the output is still the temp ...
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));     // ... and nothing was moved to the backup folder
        }

        /// <summary>Symlinked source with the TARGET's identity recorded (hand-written journal): the identity check refuses it.</summary>
        [Fact]
        public void Replacer_Source_Is_A_Symlink_Recorded_With_The_Target_Identity_Aborts_Nothing_Moves()
        {
            using TempLibrary lib = new TempLibrary();
            string target = Write(Path.Combine(lib.Root, "target", "real.mkv"), Original, Stamp);
            string link = Path.Combine(lib.Root, "M.mkv");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return;
            }

            string temp = Write(Path.Combine(lib.Root, "M.mkv.hbpart"), Converted);
            ReplaceResult result = SafeReplacer.Replace(new ReplaceRequest
            {
                SourcePath = link,
                SourceSize = Original.Length,
                SourceLastWriteUtc = Stamp,
                TempOutputPath = temp,
                ExpectedOutputSize = Converted.Length,
                FinalOutputPath = link,
                BackupPath = Path.Combine(lib.Root, "_b", "M.mkv"),
                RenameRetryDelayMs = 1,
            });

            Assert.True(result.Outcome == ReplaceOutcome.Aborted, "outcome=" + result.Outcome + " msg=" + result.Message);
            Assert.Contains("symbolic link", result.Message);
            Assert.Equal(Original, File.ReadAllText(target));
            Assert.Equal(Converted, File.ReadAllText(temp));
            Assert.False(File.Exists(Path.Combine(lib.Root, "_b", "M.mkv")));
        }

        /// <summary>Backup on another file system: .NET 10 File.Move copies + deletes, so the restore succeeds (Failed, original back).</summary>
        [Fact]
        public void Recovery_Restores_The_Original_From_A_Backup_On_Another_File_System_With_Identical_Bytes()
        {
            string other = Environment.GetEnvironmentVariable("HB_TEST_OTHER_VOLUME");
            if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(other) || !Directory.Exists(other))
            {
                return;
            }

            using TempLibrary lib = new TempLibrary();
            string backup = Write(Path.Combine(other, "orig-" + Guid.NewGuid().ToString("N") + ".mkv"), Original, Stamp);
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = Job(journal, lib, "M.mkv", Original.Length, Stamp);
            job.State = JobState.Replacing;
            job.BackupPath = backup;
            job.FinalOutputPath = Path.Combine(lib.Root, "M.mkv");
            job.TempOutputPath = Path.Combine(lib.Root, "M.mkv.hbpart");

            RecoveryReport report = RecoveryService.Recover(journal, DateTime.UtcNow, s => { });

            Assert.Equal(JobState.Failed, job.State);
            Assert.Equal(1, report.OriginalsRestored);
            Assert.Equal(Original, File.ReadAllText(Path.Combine(lib.Root, "M.mkv")));
            Assert.False(File.Exists(backup));
        }

        // ------------------------------------------------------------------ 7. JournalIndex.IsProcessed

        /// <summary>
        /// Own-output recognition used to need OutputLastWriteUtc: a Completed job without it (recovery could not stat the
        /// file, older journal) was not recognised and our own encode was handed to DecisionEngine again. It now falls
        /// back to the live mtime of the final output; it is still an identity check (size + mtime + path).
        /// </summary>
        [Fact]
        public void IsProcessed_Own_Output_With_Null_OutputLastWriteUtc_Falls_Back_To_The_Live_Output_Mtime()
        {
            using TempLibrary lib = new TempLibrary();
            string output = Write(Path.Combine(lib.Root, "M.mkv"), "converted", Stamp.AddDays(1));
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob done = journal.Add(new ScannedFile(Path.Combine(lib.Root, "M.mkv"), "M.mkv", 5000, Stamp), "p", Stamp);
            done.State = JobState.Completed;
            done.FinalOutputPath = output;
            done.OutputSize = "converted".Length;
            done.OutputLastWriteUtc = null;
            ScannedFile ourOutput = new ScannedFile(output, "M.mkv", "converted".Length, Stamp.AddDays(1));

            Assert.True(JournalIndex.IsProcessed(journal, ourOutput));      // recognised by the live mtime: never re-encode our own output
            Assert.True(JournalIndex.IsProcessed(journal, ourOutput, "p"));
            Assert.True(JournalIndex.IsProcessed(journal, ourOutput, "other"));   // recognised under any preset

            // Still an identity check: a different size or mtime at the same path is not our output.
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length + 1, Stamp.AddDays(1))));
            Assert.False(JournalIndex.IsProcessed(journal, new ScannedFile(output, "M.mkv", "converted".Length, Stamp.AddDays(2))));

            // Output gone: no mtime to fall back to; the file falls through to the source-identity rule.
            File.Delete(output);
            Assert.False(JournalIndex.IsProcessed(journal, ourOutput));
            Assert.False(JournalIndex.IsProcessed(journal, ourOutput, "p"));
        }

        [Fact]
        public void IsProcessed_Skip_Under_Preset_A_Is_Reevaluated_Under_Preset_B_Preset_Compare_Ignores_Case()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob skipped = journal.Add(new ScannedFile("/lib/a.mkv", "a.mkv", 10, Stamp), "Fast 1080p30", Stamp);
            skipped.State = JobState.Skipped;
            ScannedFile file = new ScannedFile("/lib/a.mkv", "a.mkv", 10, Stamp);

            Assert.True(JournalIndex.IsProcessed(journal, file, "Fast 1080p30"));
            Assert.True(JournalIndex.IsProcessed(journal, file, "FAST 1080P30"));
            Assert.False(JournalIndex.IsProcessed(journal, file, "Fast 1080p60"));     // decided under another preset
            Assert.True(JournalIndex.IsProcessed(journal, file));                       // no preset given: a skip counts as processed
            Assert.True(JournalIndex.IsProcessed(journal, file, null));
            Assert.False(JournalIndex.IsProcessed(journal, file, ""));                   // an empty preset name is "another preset"
        }

        [Fact]
        public void IsProcessed_DryRun_Skip_Is_Reevaluated_Under_Any_Preset()
        {
            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob dry = journal.Add(new ScannedFile("/lib/b.mkv", "b.mkv", 10, Stamp), "Fast 1080p30", Stamp);
            dry.State = JobState.Skipped;
            dry.DryRun = true;
            ScannedFile file = new ScannedFile("/lib/b.mkv", "b.mkv", 10, Stamp);

            Assert.False(JournalIndex.IsProcessed(journal, file, "Fast 1080p30"));
            Assert.False(JournalIndex.IsProcessed(journal, file, "Fast 1080p60"));
            Assert.False(JournalIndex.IsProcessed(journal, file));

            // ... followed by a real Completed job for the same file: processed under every preset, the dry-run entry is inert.
            LibraryJob done = journal.Add(file, "Fast 1080p30", Stamp);
            done.State = JobState.Completed;
            Assert.True(JournalIndex.IsProcessed(journal, file));
            Assert.True(JournalIndex.IsProcessed(journal, file, "Fast 1080p30"));
            Assert.True(JournalIndex.IsProcessed(journal, file, "Fast 1080p60"));
        }

        // ------------------------------------------------------------------ 8. OutputVerifier

        [Fact]
        public void Verifier_Extra_Audio_Track_Is_A_Warning_Not_A_Failure()
        {
            VerificationResult r = OutputVerifier.Compare(
                Media("h264", 100, 0, 0), Media("hevc", 100, 1, 0), Expectation(100, 0, 0), DateTime.UtcNow);

            Assert.True(r.Passed);
            VerificationIssue issue = Assert.Single(r.Issues);
            Assert.True(issue.IsWarning);
            Assert.Contains("extra", issue.Message);
        }

        [Theory]
        [InlineData(100, -5, false)]        // negative output duration = truncated
        [InlineData(-5, 0, false)]          // negative source duration: tolerance floor is the absolute 2 s
        [InlineData(-5, -5, true)]          // garbage in, identical garbage out: passes (documented)
        public void Verifier_Negative_Durations_Never_Produce_A_False_Pass_Except_For_Equal_Garbage(double source, double output, bool expectedPass)
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", source, 1, 0), Media("hevc", output, 1, 0), Expectation(source, 1, 0), DateTime.UtcNow);
            Assert.Equal(expectedPass, r.Passed);
            Assert.DoesNotContain(r.Issues, i => i.Message.Contains("NaN", StringComparison.Ordinal) || i.Message.Contains("Infinity", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(1.9, true)]             // within the 2 s absolute floor
        [InlineData(2.5, false)]
        public void Verifier_Zero_Source_Duration_Uses_The_Absolute_Tolerance_Floor(double outputSeconds, bool expectedPass)
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 0, 1, 0), Media("hevc", outputSeconds, 1, 0), Expectation(0, 1, 0), DateTime.UtcNow);
            Assert.Equal(expectedPass, r.Passed);
        }

        /// <summary>ProbedMedia.Audio is a List with a default, but JSON ("Audio": null) yields null; Compare reports the missing tracks instead of throwing.</summary>
        [Fact]
        public void Verifier_Null_Audio_Or_Subtitle_Lists_Are_Treated_As_Empty()
        {
            ProbedMedia noAudio = new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 100, Width = 1920, Height = 1080, Audio = null, Subtitles = new List<ProbedTrack>() };
            VerificationResult audio = OutputVerifier.Compare(Media("h264", 100, 1, 0), noAudio, Expectation(100, 1, 0), DateTime.UtcNow);
            Assert.False(audio.Passed);
            Assert.Contains(audio.Issues, i => !i.IsWarning && i.Message.Contains("Audio tracks: expected 1, output has 0.", StringComparison.Ordinal));

            ProbedMedia noSubtitles = Media("hevc", 100, 1, 0);
            noSubtitles.Subtitles = null;
            VerificationResult subtitles = OutputVerifier.Compare(Media("h264", 100, 1, 0), noSubtitles, Expectation(100, 1, 0), DateTime.UtcNow);
            Assert.True(subtitles.Passed);                                   // zero subtitles expected, none probed
            Assert.Empty(subtitles.Issues);
        }

        private static ProbedMedia Media(string codec, double seconds, int audio, int subs) => new ProbedMedia
        {
            VideoCodec = codec, DurationSeconds = seconds, Width = 1920, Height = 1080, TitleCount = 1,
            Audio = Enumerable.Range(0, audio).Select(_ => new ProbedTrack { Codec = "aac" }).ToList(),
            Subtitles = Enumerable.Range(0, subs).Select(_ => new ProbedTrack { Codec = "srt" }).ToList(),
        };

        private static VerificationExpectation Expectation(double sourceSeconds, int audio, int subs) => new VerificationExpectation
        {
            TargetEncoderShortName = "x265", ExpectedAudioTracks = audio, ExpectedSubtitleTracks = subs, ExpectSameResolution = true,
            SourceWidth = 1920, SourceHeight = 1080, DurationToleranceSeconds = 2, DurationTolerancePercent = 1, SourceDurationSeconds = sourceSeconds,
        };

        // ------------------------------------------------------------------ 9. DecisionEngine

        [Fact]
        public void Engine_Unknown_Compliant_Audio_Codec_Names_Never_Match_And_Cannot_Cause_A_False_Skip()
        {
            ScannedFile file = new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp);
            ProbedMedia probe = Media("hevc", 100, 1, 0);

            Decision known = DecisionEngine.Evaluate(Definition(new[] { "aac", "not-a-codec", "XYZ" }), file, probe, "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, known.Kind);                           // unknown names are inert

            Decision onlyUnknown = DecisionEngine.Evaluate(Definition(new[] { "xyz" }), file, probe, "x265", "mkv");
            Assert.Equal(DecisionKind.Convert, onlyUnknown.Kind);
            Assert.Contains("audio", onlyUnknown.Reason);

            Decision padded = DecisionEngine.Evaluate(Definition(new[] { " AAC " }), file, probe, "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, padded.Kind);

            Decision nullEntry = DecisionEngine.Evaluate(Definition(new[] { "aac", null, "" }), file, probe, "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, nullEntry.Kind);
        }

        /// <summary>JSON ("Audio": null) yields a null list; the engine decides (no tracks = nothing non-compliant) instead of throwing ArgumentNullException from Enumerable.All.</summary>
        [Fact]
        public void Engine_Null_Audio_List_Is_Treated_As_Empty()
        {
            ScannedFile file = new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp);
            ProbedMedia probe = new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 100, TitleCount = 1, Audio = null, Subtitles = new List<ProbedTrack>() };

            Assert.Equal(DecisionKind.Skip, DecisionEngine.Evaluate(Definition(new[] { "aac" }), file, probe, "x265", "mkv").Kind);     // no tracks to judge: compliant
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Definition(new[] { "aac" }), file, probe, "x265", "mp4").Kind);  // the container still decides
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Definition(new string[0]), file, probe, "x265", "mp4").Kind);  // Audio is never touched without an audio rule
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Definition(new string[0]), file, probe, "x264", "mkv").Kind);  // the reason string never enumerates a null list
        }

        [Fact]
        public void Engine_Encoder_Short_Name_And_Source_Codec_Are_Case_And_Whitespace_Insensitive()
        {
            Assert.True(VideoCodecFamily.IsCompliant("H.265", "x265"));
            Assert.True(VideoCodecFamily.IsCompliant("hevc", " X265 "));
            Assert.True(VideoCodecFamily.IsCompliant("HEVC", "X265"));
            Assert.Equal("hevc", VideoCodecFamily.GetFamilyForEncoder("X265_10BIT"));
            Assert.Null(VideoCodecFamily.GetFamilyForEncoder("x265_12bit"));       // unknown encoder -> never compliant (conservative)
            Assert.False(VideoCodecFamily.IsCompliant("hevc", "x265_12bit"));

            ScannedFile file = new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp);
            Assert.Equal(DecisionKind.Skip, DecisionEngine.Evaluate(Definition(new string[0]), file, Media("HEVC", 100, 0, 0), "X265", "MKV").Kind);
        }

        private static LibraryDefinition Definition(string[] audioCodecs) => new LibraryDefinition
        {
            RootPath = "/lib",
            SkipIfAlreadyCompliant = true,
            CompliantAudioCodecs = audioCodecs.ToList(),
        };

        // ------------------------------------------------------------------ 10. LibraryJournalStore.Load

        /// <summary>Windows sharing violation: Load() fails stop with InvalidOperationException (inner IOException); it never returns an empty journal.</summary>
        [Fact]
        public void Store_Load_While_Another_Process_Holds_The_Journal_Open_Fails_Stop_WindowsOnly()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;                                                   // POSIX has no sharing violations
            }

            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Guid id = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(id);
            journal.Add(new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp), "p", Stamp);
            store.Save(journal);

            using (File.Open(store.GetJournalPath(id), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => store.Load(id));
                Assert.IsAssignableFrom<IOException>(ex.InnerException);
                Assert.ThrowsAny<Exception>(() => store.Save(journal));
            }

            Assert.Single(store.Load(id).Jobs);                           // readable again once the lock is released
        }

        /// <summary>
        /// File.Exists reports false for a directory at the journal path, which used to be indistinguishable from "no journal":
        /// Load returned an empty journal and the monitor would have run the library as if it had never been processed.
        /// Load now fails stop with InvalidOperationException.
        /// </summary>
        [Fact]
        public void Store_Load_With_A_Directory_At_The_Journal_Path_Throws_InvalidOperationException()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Guid id = Guid.NewGuid();
            Directory.CreateDirectory(store.GetJournalPath(id));

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => store.Load(id));

            Assert.Contains("is a directory", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.ThrowsAny<Exception>(() => store.Save(new LibraryJournal(id)));   // the directory blocks Save as well
        }

        [Fact]
        public void Store_Load_With_An_Unreadable_Journal_File_Throws_InvalidOperationException_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;
            }

            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Guid id = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(id);
            journal.Add(new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp), "p", Stamp);
            store.Save(journal);
            File.SetUnixFileMode(store.GetJournalPath(id), UnixFileMode.None);
            try
            {
                InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => store.Load(id));
                Assert.IsAssignableFrom<UnauthorizedAccessException>(ex.InnerException);
            }
            finally
            {
                File.SetUnixFileMode(store.GetJournalPath(id), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        /// <summary>
        /// File.Exists swallows the permission error, so an unreadable journal FOLDER used to be indistinguishable from "no
        /// journal": Load returned an empty journal and the monitor would have run as if the library had never been processed.
        /// Load now fails stop with InvalidOperationException (the open call itself tells "missing" from "unreadable").
        /// </summary>
        [Fact]
        public void Store_Load_With_An_Unreadable_Journal_Directory_Fails_Stop_NonRoot()
        {
            if (OperatingSystem.IsWindows() || IsRootOnLinux())
            {
                return;
            }

            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Guid id = Guid.NewGuid();
            LibraryJournal journal = new LibraryJournal(id);
            journal.Add(new ScannedFile("/lib/M.mkv", "M.mkv", 10, Stamp), "p", Stamp);
            store.Save(journal);
            File.SetUnixFileMode(store.Directory, UnixFileMode.None);
            try
            {
                LibraryJournal loaded = null;
                InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => loaded = store.Load(id));

                Assert.Contains("could not be read", ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Null(loaded);                                      // never an empty "new library"
            }
            finally
            {
                File.SetUnixFileMode(store.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Assert.Single(store.Load(id).Jobs);
        }

        /// <summary>Wave-1 hardening filtered null JOBS; null HISTORY entries are dropped as well so no consumer ever sees a null event.</summary>
        [Fact]
        public void Store_Load_Drops_Null_History_Entries()
        {
            using TempLibrary lib = new TempLibrary();
            LibraryJournalStore store = new LibraryJournalStore(Path.Combine(lib.Root, "journal"));
            Guid id = Guid.NewGuid();
            Directory.CreateDirectory(store.Directory);
            File.WriteAllText(store.GetJournalPath(id), "{\"SchemaVersion\":1,\"Jobs\":[{\"Id\":\"x\",\"RelativePath\":\"a.mkv\",\"History\":[null]}]}");

            LibraryJournal journal = store.Load(id);

            Assert.NotNull(journal);
            LibraryJob job = Assert.Single(journal.Jobs);
            Assert.DoesNotContain(job.History, h => h == null);
            Assert.Empty(job.History);
        }
    }
}
