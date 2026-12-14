namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    /// <summary>Adversarial scenarios against the only code that is allowed to move an original.</summary>
    [Collection("Attack")]
    public class SafeReplacerAttackTests
    {
        private const string OriginalBytes = "ORIGINAL-CONTENT";        // 16 bytes
        private const string OutputBytes = "ENCODED-CONTENT-LONGER";    // 22 bytes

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

        private static void AssertBytes(string expected, string path)
        {
            Assert.True(File.Exists(path), "expected a file at " + path);
            Assert.Equal(expected, File.ReadAllText(path));
        }

        private static void AssertOriginalSurvivesSomewhere(string original, params string[] candidates)
        {
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate) && File.ReadAllText(candidate) == original)
                {
                    return;
                }
            }

            Assert.True(false, "The original content no longer exists at any of: " + string.Join(", ", candidates));
        }

        // ------------------------------------------------------------------ FINDINGS

        /// <summary>
        /// DOCUMENTED LIMIT (fails on the plan's code, see report): the identity check is (size, mtime) only. A same-name file
        /// with different content but identical length and last-write time passes the check: it is moved to the backup folder
        /// and replaced by an encode of the OLD file. Not destroyed, but the library now holds an encode of a file that no
        /// longer exists, and retention deletes the "backup" after 30 days because its size matches.
        /// </summary>
        [Fact]
        public void SameName_SameSize_SameMtime_But_Different_Content_Without_Fingerprint_Is_Replaced()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime recorded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(source, recorded);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            const string upgraded = "UPGRADED-RELEASE";
            Assert.Equal(OriginalBytes.Length, upgraded.Length);
            File.WriteAllText(source, upgraded);
            File.SetLastWriteTimeUtc(source, recorded);

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, recorded, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);              // observed on the plan's code (unsafe: wrong file replaced)
            Assert.Equal(OutputBytes, File.ReadAllText(source));           // an encode of the OLD content is now in the library
            AssertBytes(upgraded, backup);                                 // the upgraded file itself is preserved in the backup
        }

        /// <summary>FIX validated: with a content fingerprint recorded at job creation, the same attack is refused.</summary>
        [Fact]
        public void SameName_SameSize_SameMtime_But_Different_Content_With_Fingerprint_Must_Not_Be_Replaced()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime recorded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(source, recorded);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, recorded, OutputBytes.Length);
            request.ExpectedSourceFingerprint = ReplaceRequest.DefaultSourceFingerprint(source);   // recorded when the job was created
            request.SourceFingerprint = ReplaceRequest.DefaultSourceFingerprint;

            const string upgraded = "UPGRADED-RELEASE";
            File.WriteAllText(source, upgraded);
            File.SetLastWriteTimeUtc(source, recorded);

            ReplaceResult r = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            Assert.Equal(upgraded, File.ReadAllText(source));
            Assert.False(File.Exists(backup));
            AssertBytes(OutputBytes, temp);
        }

        [Fact]
        public void Fingerprint_Distinguishes_Same_Size_Files_And_Is_Stable_Across_A_Rename()
        {
            using TempLibrary lib = new TempLibrary();
            string a = Write(Path.Combine(lib.Root, "a.bin"), OriginalBytes);
            string b = Write(Path.Combine(lib.Root, "b.bin"), "UPGRADED-RELEASE");   // same length, different content
            string fa = ReplaceRequest.DefaultSourceFingerprint(a);
            Assert.NotEqual(fa, ReplaceRequest.DefaultSourceFingerprint(b));

            string moved = Path.Combine(lib.Root, "moved.bin");
            File.Move(a, moved);                                                     // exactly what SafeReplacer does to the original
            Assert.Equal(fa, ReplaceRequest.DefaultSourceFingerprint(moved));

            // Larger than the 64 KB head window: a change in the LAST byte must change the fingerprint too.
            string big = Path.Combine(lib.Root, "big.bin");
            byte[] bytes = new byte[200 * 1024];
            new Random(1).NextBytes(bytes);
            File.WriteAllBytes(big, bytes);
            string fbig = ReplaceRequest.DefaultSourceFingerprint(big);
            bytes[bytes.Length - 1] ^= 0xFF;
            File.WriteAllBytes(big, bytes);
            Assert.NotEqual(fbig, ReplaceRequest.DefaultSourceFingerprint(big));
        }

        /// <summary>
        /// DOCUMENTED LIMIT (fails on the plan's code, see report): only the temp's SIZE is checked. Content rewritten between
        /// verification and replace with the same length is installed into the library as if it were the verified output.
        /// </summary>
        [Fact]
        public void Temp_Replaced_With_Same_Size_Different_Content_Without_Mtime_Check_Is_Installed()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            string garbage = new string('X', OutputBytes.Length);
            File.WriteAllText(temp, garbage);

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);              // observed on the plan's code (unsafe: unverified bytes installed)
            AssertBytes(garbage, source);
            AssertBytes(OriginalBytes, backup);
        }

        /// <summary>FIX validated: when the temp's last-write time is recorded at verification time, a same-length rewrite is refused.</summary>
        [Fact]
        public void Temp_Replaced_With_Same_Size_Different_Content_With_Mtime_Check_Must_Not_Be_Installed()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.ExpectedOutputLastWriteUtc = File.GetLastWriteTimeUtc(temp);   // recorded right after verification
            System.Threading.Thread.Sleep(50);                                      // make sure the rewrite gets a later timestamp

            string garbage = new string('X', OutputBytes.Length);
            File.WriteAllText(temp, garbage);

            ReplaceResult r = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes(garbage, temp);
            Assert.False(File.Exists(backup));
        }

        // ------------------------------------------------------------------ HELD-UP CHECKS (expected to pass)

        [Fact]
        public void SameName_Different_Content_Different_Size_Or_Mtime_Aborts()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime recorded = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            // same length, different mtime
            File.WriteAllText(source, "UPGRADED-RELEASE");
            File.SetLastWriteTimeUtc(source, recorded.AddSeconds(1));
            ReplaceResult a = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, recorded, OutputBytes.Length));
            Assert.Equal(ReplaceOutcome.Aborted, a.Outcome);
            Assert.Equal("UPGRADED-RELEASE", File.ReadAllText(source));
            Assert.False(File.Exists(backup));

            // different length, recorded mtime
            File.WriteAllText(source, "UPGRADED-RELEASE-LONGER");
            File.SetLastWriteTimeUtc(source, recorded);
            ReplaceResult b = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, recorded, OutputBytes.Length));
            Assert.Equal(ReplaceOutcome.Aborted, b.Outcome);
            Assert.Equal("UPGRADED-RELEASE-LONGER", File.ReadAllText(source));
            Assert.False(File.Exists(backup));
        }

        [Fact]
        public void Temp_Replaced_With_Different_Size_After_Verification_Aborts()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            File.WriteAllText(temp, "PARTIAL");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes("PARTIAL", temp);
            Assert.False(File.Exists(backup));
        }

        [Fact]
        public void Backup_Path_Exists_As_A_Directory_Aborts_Without_Touching_Source()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");
            Directory.CreateDirectory(backup);                                 // File.Exists() is false for a directory

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes(OutputBytes, temp);
            Assert.True(Directory.Exists(backup));
            Assert.Empty(Directory.GetFiles(backup));
            Assert.Empty(Directory.GetDirectories(backup));
        }

        [Fact]
        public void Stale_Partial_Backup_At_The_Backup_Path_Is_Never_Overwritten()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Write(Path.Combine(lib.Root, "_backup", "Movie.mkv"), "PART");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes("PART", backup);
            AssertBytes(OriginalBytes, source);
        }

        /// <summary>Cross-volume: the copy cannot even open the source (sharing violation). No partial backup may remain.</summary>
        [Fact]
        public void Cross_Volume_Copy_Fails_Before_Writing_Leaves_No_Partial_Backup()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.SameVolume = (a, b) => false;

            ReplaceResult r;
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                r = SafeReplacer.Replace(request);
            }

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            Assert.False(File.Exists(backup));
            if (Directory.Exists(Path.GetDirectoryName(backup)))
            {
                Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(backup)));    // no partial copy left behind
            }
        }

        /// <summary>Cross-volume: copy succeeds but the source cannot be deleted (Plex holds it). Original must stay, copy must not be a stray.</summary>
        [Fact]
        public void Cross_Volume_Source_Delete_Fails_After_Copy_Keeps_Original_And_No_Stray_Copy()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.SameVolume = (a, b) => false;

            ReplaceResult r;
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))   // readable, not deletable
            {
                r = SafeReplacer.Replace(request);
            }

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            Assert.False(File.Exists(backup));                                              // the copy was cleaned up
            AssertBytes(OutputBytes, temp);
        }

        // ------------------------------------------------------------------ race injection through the retry/log seam

        /// <summary>
        /// Plex holds OUR TEMP open while, in the same window, Sonarr re-imports the episode at the (now free) source path.
        /// Injected through the rename retry loop: attempt 1 fails on the locked temp, the Log callback drops the
        /// re-imported file at the final path and releases the lock, attempt 2 fails on the occupied destination.
        /// </summary>
        [Fact]
        public void Final_Path_Reoccupied_Between_Move_And_Rename_Ends_In_NeedsReview_With_Nothing_Lost()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");
            string reimported = "SONARR-REIMPORTED-EPISODE";

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.RenameAttempts = 2;
            FileStream hold = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read);   // rename needs DELETE access -> fails
            bool injected = false;
            request.Log = m =>
            {
                if (!injected)
                {
                    injected = true;
                    File.WriteAllText(source, reimported);   // Sonarr puts a NEW file where the original was
                    hold.Dispose();                            // Plex lets go of the temp
                }
            };

            ReplaceResult r = SafeReplacer.Replace(request);
            if (hold.CanRead)
            {
                hold.Dispose();
            }

            Assert.True(injected, "the race was not injected");
            Assert.Equal(ReplaceOutcome.NeedsReview, r.Outcome);
            AssertBytes(reimported, source);                           // the re-imported file is untouched
            AssertBytes(OriginalBytes, backup);                        // the original is safe in the backup folder
            AssertBytes(OutputBytes, temp);                            // our output is kept
        }

        /// <summary>Cross-volume with the backup *directory* replaced by a file: must abort before anything moves.</summary>
        [Fact]
        public void Cross_Volume_Backup_Directory_Is_A_File_Aborts_Without_Touching_Source()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");
            Write(Path.Combine(lib.Root, "_backup"), "this is a file where a directory should be");

            ReplaceRequest request = Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length);
            request.SameVolume = (a, b) => false;

            ReplaceResult r = SafeReplacer.Replace(request);

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes("this is a file where a directory should be", Path.Combine(lib.Root, "_backup"));
        }

        /// <summary>Plex holds the original without FileShare.Delete: the first move must fail and nothing may change.</summary>
        [Fact]
        public void Source_Held_Open_By_Another_Process_Aborts_Without_Moving()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult r;
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));
            }

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            Assert.False(File.Exists(backup));
            AssertBytes(OutputBytes, temp);
        }

        /// <summary>New-extension replace with an unrelated locked file already at the final path: abort before moving the original.</summary>
        [Fact]
        public void Final_Path_Occupied_By_A_Locked_Unrelated_File_Aborts_Before_Moving_Original()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Write(Path.Combine(lib.Root, "Movie.mkv"), "UNRELATED-EXISTING-FILE");
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceResult r;
            using (new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                r = SafeReplacer.Replace(Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length));
            }

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes("UNRELATED-EXISTING-FILE", final);
            Assert.False(File.Exists(backup));
        }

        /// <summary>New-extension replace where the final path is a DIRECTORY: File.Exists() is false, so the original IS moved and then restored.</summary>
        [Fact]
        public void Final_Path_Is_A_Directory_Original_Is_Restored_And_Output_Kept()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.avi"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.avi.hbpart"), OutputBytes);
            string final = Path.Combine(lib.Root, "Movie.mkv");
            Directory.CreateDirectory(final);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.avi");

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, final, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.RolledBack, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes(OutputBytes, temp);
            Assert.False(File.Exists(backup));
        }

        /// <summary>A nonsensical request (temp == source) must never lose the original.</summary>
        [Fact]
        public void Temp_Path_Equal_To_Source_Path_Never_Loses_The_Original()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string backup = Path.Combine(lib.Root, "_backup", "Movie.mkv");

            ReplaceResult r = SafeReplacer.Replace(Request(source, source, source, backup, OriginalBytes.Length, mtime, OriginalBytes.Length));

            Assert.NotEqual(ReplaceOutcome.Replaced, r.Outcome);
            AssertBytes(OriginalBytes, source);
        }

        /// <summary>Backup == temp: must abort (the backup path exists), nothing moves.</summary>
        [Fact]
        public void Backup_Path_Equal_To_Temp_Path_Aborts()
        {
            using TempLibrary lib = new TempLibrary();
            string source = Write(Path.Combine(lib.Root, "Movie.mkv"), OriginalBytes);
            DateTime mtime = File.GetLastWriteTimeUtc(source);
            string temp = Write(Path.Combine(lib.Root, "Movie.mkv.hbpart"), OutputBytes);

            ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, temp, OriginalBytes.Length, mtime, OutputBytes.Length));

            Assert.Equal(ReplaceOutcome.Aborted, r.Outcome);
            AssertBytes(OriginalBytes, source);
            AssertBytes(OutputBytes, temp);
        }

        /// <summary>Sonarr "Use Hardlinks instead of Copy": the library entry and the torrent entry are the same data. Replacing the library entry must leave the torrent's entry untouched.</summary>
        [Fact]
        public void Source_Is_A_Hardlink_The_Other_Link_Survives()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            using TempLibrary lib = new TempLibrary();
            string torrentFile = Write(Path.Combine(lib.Root, "torrent", "Movie.mkv"), OriginalBytes);
            string source = Path.Combine(lib.Root, "lib", "Movie.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(source));
            Assert.True(AttackFs.TryCreateHardlink(source, torrentFile), "could not create a hardlink on this volume");
            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(source);
                string temp = Write(Path.Combine(lib.Root, "lib", "Movie.mkv.hbpart"), OutputBytes);
                string backup = Path.Combine(lib.Root, "_backup", "lib", "Movie.mkv");

                ReplaceResult r = SafeReplacer.Replace(Request(source, temp, source, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

                Assert.Equal(ReplaceOutcome.Replaced, r.Outcome);
                AssertBytes(OutputBytes, source);              // library has the encode
                AssertBytes(OriginalBytes, backup);            // original preserved
                AssertBytes(OriginalBytes, torrentFile);       // seeding entry untouched
            }
            finally
            {
                AttackFs.RemoveLink(source);                   // drop the extra link before TempLibrary deletes the tree
            }
        }

        /// <summary>
        /// Wave 3 re-review: runs on Linux, where File.CreateSymbolicLink needs no elevation (it was a skipped test waiting for an
        /// elevated Windows host). Windows still self-skips: a file symlink needs elevation or Developer Mode there, and the
        /// hardlink and junction variants run instead.
        /// </summary>
        [Fact]
        public void Source_Is_A_Symlink_The_Target_Survives()
        {
            if (System.OperatingSystem.IsWindows()) { return; }   // file symlinks need elevation / Developer Mode on Windows: the hardlink and junction variants run there

            using TempLibrary lib = new TempLibrary();
            string target = Write(Path.Combine(lib.Root, "elsewhere", "Movie.mkv"), OriginalBytes);
            string link = Path.Combine(lib.Root, "lib", "Movie.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(link));
            if (!AttackFs.TryCreateFileSymlink(link, target))
            {
                return;                                                             // this host cannot create a file symlink
            }

            Assert.Equal(target, new FileInfo(link).LinkTarget);                    // precondition: the library entry IS a link

            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(link);
                string temp = Write(Path.Combine(lib.Root, "lib", "Movie.mkv.hbpart"), OutputBytes);
                string backup = Path.Combine(lib.Root, "_backup", "lib", "Movie.mkv");

                ReplaceResult r = SafeReplacer.Replace(Request(link, temp, link, backup, OriginalBytes.Length, mtime, OutputBytes.Length));

                AssertBytes(OriginalBytes, target);             // the real file is never destroyed
                AssertOriginalSurvivesSomewhere(OriginalBytes, target, backup);
                _ = r;
            }
            finally
            {
                AttackFs.RemoveLink(link);
            }
        }
    }
}
