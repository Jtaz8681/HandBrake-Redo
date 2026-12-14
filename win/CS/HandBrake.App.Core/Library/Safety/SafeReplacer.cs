namespace HandBrake.App.Core.Library.Safety
{
    using System;
    using System.IO;

    public enum ReplaceOutcome
    {
        /// <summary>Output renamed into place; original sits in the backup folder.</summary>
        Replaced,

        /// <summary>Precondition failed. Nothing on disk changed. Original untouched.</summary>
        Aborted,

        /// <summary>Original was moved to backup, final rename failed, original moved BACK. Temp output still exists.</summary>
        RolledBack,

        /// <summary>Unexpected state after the move. Original is in backup (or restored); a human must look. Nothing is deleted.</summary>
        NeedsReview,
    }

    public sealed class ReplaceRequest
    {
        public string SourcePath { get; set; }

        public long SourceSize { get; set; }

        public DateTime SourceLastWriteUtc { get; set; }

        public string TempOutputPath { get; set; }

        public long ExpectedOutputSize { get; set; }

        /// <summary>FIX(review): last-write time of the temp recorded right after verification. Checked in step 1 when set.</summary>
        public DateTime? ExpectedOutputLastWriteUtc { get; set; }

        public string FinalOutputPath { get; set; }

        public string BackupPath { get; set; }

        public int RenameAttempts { get; set; } = 5;

        public int RenameRetryDelayMs { get; set; } = 2000;

        /// <summary>Overridable for tests. Default: same drive root = same volume (atomic rename).</summary>
        public Func<string, string, bool> SameVolume { get; set; } = DefaultSameVolume;

        /// <summary>
        /// FIX(review): optional content fingerprint of the source (e.g. SHA-256 of first+last 64 KB) computed at job
        /// creation and compared again before the move. Size+mtime alone cannot tell a same-length re-download that
        /// carries the same timestamp (Sonarr "Change file date") from the file the job was created for.
        /// </summary>
        public string ExpectedSourceFingerprint { get; set; }

        /// <summary>Optional content fingerprint of the verified temp output (recorded by the monitor after verification). Checked in step 1 next to the mtime.</summary>
        public string ExpectedOutputFingerprint { get; set; }

        public Func<string, string> SourceFingerprint { get; set; }

        /// <summary>
        /// SHA-256 over the first and last 64 KB of a file (cheap for any size) as a hex string.
        /// LIMITATION: only the first and the last 64 KB are hashed, so files larger than 128 KB have a blind spot in the
        /// middle (an in-place edit there is not seen). It still catches every re-download or re-mux, because a media
        /// rewrite changes the container head/tail as well as size or mtime; it is a cheap identity check, not a full hash.
        /// </summary>
        public static string DefaultSourceFingerprint(string path)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                long length = stream.Length;
                int head = (int)Math.Min(65536, length);
                byte[] buffer = new byte[head];
                int read = 0;
                while (read < head)
                {
                    int n = stream.Read(buffer, read, head - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                sha.TransformFinalBlock(buffer, 0, read);
                string headHash = BitConverter.ToString(sha.Hash).Replace("-", string.Empty);
                sha.Initialize();

                if (length > head)
                {
                    int tail = (int)Math.Min(65536, length - head);
                    stream.Seek(-tail, SeekOrigin.End);
                    byte[] tailBuffer = new byte[tail];
                    int tailRead = 0;
                    while (tailRead < tail)
                    {
                        int n = stream.Read(tailBuffer, tailRead, tail - tailRead);
                        if (n <= 0)
                        {
                            break;
                        }

                        tailRead += n;
                    }

                    sha.TransformFinalBlock(tailBuffer, 0, tailRead);
                    return headHash + BitConverter.ToString(sha.Hash).Replace("-", string.Empty);
                }

                return headHash;
            }
        }

        public Action<string> Log { get; set; }

        public static bool DefaultSameVolume(string a, string b) =>
            string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);
    }

    public sealed class ReplaceResult
    {
        public ReplaceOutcome Outcome { get; private set; }

        public string Message { get; private set; }

        public bool OriginalAtSourcePath { get; private set; }

        public bool BackupExists { get; private set; }

        public bool TempExists { get; private set; }

        public bool FinalExists { get; private set; }

        internal static ReplaceResult Make(ReplaceOutcome outcome, string message, ReplaceRequest r)
        {
            return new ReplaceResult
            {
                Outcome = outcome,
                Message = message,
                OriginalAtSourcePath = ExistsWithSize(r.SourcePath, r.SourceSize),
                BackupExists = File.Exists(r.BackupPath),
                TempExists = File.Exists(r.TempOutputPath),
                FinalExists = File.Exists(r.FinalOutputPath),
            };
        }

        internal static bool ExistsWithSize(string path, long size)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                return info.Exists && info.Length == size;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                // FIX(wave-3 re-review): a corrupt journal path (e.g. a NUL character) makes FileInfo throw before it can answer;
                // it describes nothing on disk, which is "false", never an exception out of Replace.
                return false;
            }
        }
    }

    /// <summary>
    /// The only code in the application that moves an original media file. See the replace protocol in the plan;
    /// every abort path leaves the original exactly where it was.
    /// </summary>
    public static class SafeReplacer
    {
        public static ReplaceResult Replace(ReplaceRequest r)
        {
            // 1. The output must exist and be exactly the size we recorded after the encode.
            FileInfo temp;
            try
            {
                temp = new FileInfo(r.TempOutputPath);
            }
            catch (Exception e) when (IsIoError(e) || e is ArgumentException)
            {
                // FIX(wave-3 re-review): a corrupt journal path (NUL character) comes back as an Aborted result, not an exception.
                return ReplaceResult.Make(ReplaceOutcome.Aborted, r.TempOutputPath + " cannot be inspected: " + e.Message, r);
            }

            if (!temp.Exists)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output is missing.", r);
            }

            if (temp.Length != r.ExpectedOutputSize)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted,
                    string.Format("Temporary output size changed ({0} bytes, expected {1}).", temp.Length, r.ExpectedOutputSize), r);
            }

            // FIX(wave-3 review): File.Move installs the LINK itself, so a symlinked temp would turn the library entry into a
            // pointer into another folder while the original ends up in the backup folder. A symbolic link is never our verified
            // output (the same rule step 2 applies to the source).
            string tempLinkTarget;
            try
            {
                tempLinkTarget = temp.LinkTarget;
            }
            catch (Exception e) when (IsIoError(e))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output could not be inspected: " + e.Message, r);
            }

            if (tempLinkTarget != null)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output is a symbolic link; refusing to install it.", r);
            }

            // Review hardening: the mtime check cannot see a same-size rewrite on coarse-timestamp volumes (FAT/exFAT/SMB);
            // a content fingerprint of the verified output closes that gap for the price of at most 128 KB of reads.
            if (!string.IsNullOrEmpty(r.ExpectedOutputFingerprint))
            {
                string actualOutputFingerprint;
                try
                {
                    actualOutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(r.TempOutputPath);
                }
                catch (Exception e) when (IsIoError(e))
                {
                    return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output could not be read back: " + e.Message, r);
                }

                if (!string.Equals(actualOutputFingerprint, r.ExpectedOutputFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output content changed after verification.", r);
                }
            }

            if (r.ExpectedOutputLastWriteUtc.HasValue && temp.LastWriteTimeUtc != r.ExpectedOutputLastWriteUtc.Value)
            {
                // FIX(review): same length, different bytes (rewritten between verification and replace).
                return ReplaceResult.Make(ReplaceOutcome.Aborted,
                    string.Format("Temporary output was modified after verification ({0:u}, recorded {1:u}).", temp.LastWriteTimeUtc, r.ExpectedOutputLastWriteUtc.Value), r);
            }

            // 2. Identity check: the source must be the exact file the job was created for.
            FileInfo source;
            try
            {
                source = new FileInfo(r.SourcePath);
            }
            catch (Exception e) when (IsIoError(e) || e is ArgumentException)
            {
                // FIX(wave-3 re-review): a corrupt journal path (NUL character) comes back as an Aborted result, not an exception.
                return ReplaceResult.Make(ReplaceOutcome.Aborted, r.SourcePath + " cannot be inspected: " + e.Message, r);
            }

            if (!source.Exists)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Source file no longer exists.", r);
            }

            // FIX(wave-2 review): the scanner records a symlink's OWN size/mtime, so the identity check below would accept it
            // and the link (not the file) would end up in the backup folder. A symbolic link is never replaced.
            string sourceLinkTarget;
            try
            {
                sourceLinkTarget = source.LinkTarget;
            }
            catch (Exception e) when (IsIoError(e))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Source file could not be inspected: " + e.Message, r);
            }

            if (sourceLinkTarget != null)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Source is a symbolic link; refusing to replace it.", r);
            }

            if (source.Length != r.SourceSize || source.LastWriteTimeUtc != r.SourceLastWriteUtc)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted,
                    "Source file changed since the job was created (size or modification time differ). It will not be replaced.", r);
            }

            if (!string.IsNullOrEmpty(r.ExpectedSourceFingerprint) && r.SourceFingerprint != null)
            {
                // FIX(review): content check closes the same-size/same-mtime hole of the identity rule.
                string actual;
                try
                {
                    actual = r.SourceFingerprint(r.SourcePath);
                }
                catch (Exception e) when (IsIoError(e))
                {
                    return ReplaceResult.Make(ReplaceOutcome.Aborted, "Source file could not be read for the identity check: " + e.Message, r);
                }

                if (!string.Equals(actual, r.ExpectedSourceFingerprint, StringComparison.Ordinal))
                {
                    return ReplaceResult.Make(ReplaceOutcome.Aborted,
                        "Source file content changed since the job was created (fingerprint differs). It will not be replaced.", r);
                }
            }

            // 3. Conflicts must be detected BEFORE anything moves.
            bool finalIsSource;
            try
            {
                finalIsSource = SamePath(r.FinalOutputPath, r.SourcePath);
            }
            catch (Exception e) when (IsIoError(e) || e is ArgumentException)
            {
                // FIX(wave-3 re-review): a corrupt journal path (NUL character) comes back as an Aborted result, not an exception.
                return ReplaceResult.Make(ReplaceOutcome.Aborted, r.FinalOutputPath + " cannot be inspected: " + e.Message, r);
            }

            if (!finalIsSource && File.Exists(r.FinalOutputPath))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "A different file already exists at the destination path.", r);
            }

            if (File.Exists(r.BackupPath))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Backup path already exists; refusing to overwrite it.", r);
            }

            string backupDirectory;
            try
            {
                // FIX(wave-3 re-review): the backup path is normalised here, while nothing has moved, so that a corrupt journal
                // path (NUL character) is refused as Aborted instead of throwing out of File.Move at step 4 (File.Exists answers
                // false for it, so step 3 alone did not stop it).
                _ = Path.GetFullPath(r.BackupPath);
                backupDirectory = Path.GetDirectoryName(r.BackupPath);
                Directory.CreateDirectory(backupDirectory);
            }
            catch (Exception e) when (IsIoError(e))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Could not create the backup folder: " + e.Message, r);
            }
            catch (Exception e) when (e is ArgumentException)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "The backup path is not valid; refusing to replace: " + e.Message, r);
            }

            // 4. Move the original to backup. Same volume = atomic rename; otherwise copy -> verify -> delete.
            try
            {
                if (r.SameVolume(r.SourcePath, r.BackupPath))
                {
                    File.Move(r.SourcePath, r.BackupPath);
                }
                else
                {
                    File.Copy(r.SourcePath, r.BackupPath, false);
                    if (!ReplaceResult.ExistsWithSize(r.BackupPath, r.SourceSize))
                    {
                        TryDelete(r.BackupPath);
                        return ReplaceResult.Make(ReplaceOutcome.Aborted, "Backup copy did not match the original size; original left in place.", r);
                    }

                    File.Delete(r.SourcePath);
                }
            }
            catch (Exception e) when (IsIoError(e))
            {
                // Source is still in place (rename failed before moving, or copy step failed). Remove any partial backup copy.
                if (!ReplaceResult.ExistsWithSize(r.SourcePath, r.SourceSize))
                {
                    // The original is not at its source path any more and we cannot confirm it is in the backup folder either:
                    // name the folder so the operator knows where to look first.
                    return ReplaceResult.Make(ReplaceOutcome.NeedsReview,
                        "Moving the original to backup failed inconsistently: " + e.Message + ". The original is not at its source path; check the backup folder: " + r.BackupPath, r);
                }

                if (!r.SameVolume(r.SourcePath, r.BackupPath) && File.Exists(r.BackupPath))
                {
                    TryDelete(r.BackupPath);
                }

                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Could not move the original to the backup folder: " + e.Message, r);
            }

            // 5. The backup must be there with the original's size before we continue.
            if (!ReplaceResult.ExistsWithSize(r.BackupPath, r.SourceSize))
            {
                return ReplaceResult.Make(ReplaceOutcome.NeedsReview,
                    "Backup does not match the original after the move; stopping before replace." + KeptAt(r), r);
            }

            // 6. Rename the output into place (same folder as the source, therefore same volume, therefore atomic).
            // The rollback runs from a finally: whatever escapes the loop (a broken logger, an interrupted retry delay),
            // the original must never stay in the backup folder without a rollback attempt. An exception that is not an IO
            // error is held (not swallowed) and rethrown after the finally, so its stack trace is the original one.
            bool renamed = false;
            Exception lastError = null;
            Exception escaping = null;
            string rollbackError = null;
            try
            {
                for (int attempt = 1; attempt <= Math.Max(1, r.RenameAttempts); attempt++)
                {
                    try
                    {
                        File.Move(r.TempOutputPath, r.FinalOutputPath);
                        renamed = true;
                        break;
                    }
                    catch (Exception e) when (IsIoError(e))
                    {
                        lastError = e;
                        SafeLog(r, string.Format("Rename attempt {0}/{1} failed: {2}", attempt, r.RenameAttempts, e.Message));
                        if (attempt < r.RenameAttempts && r.RenameRetryDelayMs > 0)
                        {
                            System.Threading.Thread.Sleep(r.RenameRetryDelayMs);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                escaping = e;
            }
            finally
            {
                if (!renamed)
                {
                    // Rollback: put the original back. Nothing is deleted here in any branch.
                    rollbackError = RestoreOriginal(r);
                }
            }

            if (escaping != null)
            {
                if (rollbackError == null)
                {
                    // The original is back in place: the exception is not ours to reinterpret.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(escaping).Throw();
                }

                // FIX(wave-3 review): the exception escaped the loop AND the rollback failed, so the caller must learn from the
                // exception where the original is (the journal's BackupPath is the only other record).
                // FIX(wave-3 re-review): only say "in the backup folder" while the backup is really there; after a rollback whose
                // backup vanished the original is nowhere on disk and the exception must say that instead.
                throw new InvalidOperationException(
                    "Replace failed (" + escaping.Message + "). The original could not be restored (" + rollbackError + "). " + LocationSentence(r, "The original is in the backup folder: " + r.BackupPath),
                    escaping);
            }

            if (!renamed)
            {
                if (rollbackError == null)
                {
                    return ReplaceResult.Make(ReplaceOutcome.RolledBack,
                        "Could not rename the output into place (" + lastError?.Message + "). The original was restored; the output was kept as the temporary file.", r);
                }

                return ReplaceResult.Make(ReplaceOutcome.NeedsReview,
                    "Could not rename the output into place (" + lastError?.Message + ") and the original could not be restored: " + rollbackError + "." + KeptAt(r), r);
            }

            // 7. Post-check: the final file must have the expected size.
            if (!ReplaceResult.ExistsWithSize(r.FinalOutputPath, r.ExpectedOutputSize))
            {
                return ReplaceResult.Make(ReplaceOutcome.NeedsReview,
                    "Replaced, but the final file size is unexpected." + KeptAt(r), r);
            }

            return ReplaceResult.Make(ReplaceOutcome.Replaced, "Replaced.", r);
        }

        /// <summary>
        /// FIX(wave-3 review): the monitor stores result.Message as the job status, which is all the operator sees. A NeedsReview
        /// outcome means the original sits in the backup folder, so the message names it.
        /// FIX(wave-3 re-review): the sentence is about the disk, not about the protocol. When the backup is missing (a rollback
        /// that found nothing to restore) the original is not on disk anywhere and the message says so, instead of pointing
        /// the operator at an empty folder while telling them the original is safe.
        /// </summary>
        private static string KeptAt(ReplaceRequest r)
        {
            return " " + LocationSentence(r, "The original is kept at: " + r.BackupPath);
        }

        /// <summary>
        /// FIX(wave-3 re-review): where the original is, as a statement of fact checked at the time the message is built:
        /// <paramref name="whenBackupExists"/> while the backup is really there, otherwise an explicit "not on disk anywhere;
        /// do not delete anything" that names the path the operator would otherwise search.
        /// </summary>
        private static string LocationSentence(ReplaceRequest r, string whenBackupExists)
        {
            if (!File.Exists(r.BackupPath))
            {
                return "The backup is missing (" + r.BackupPath + "): the original is not on disk anywhere; do not delete anything.";
            }

            return whenBackupExists;
        }

        /// <summary>
        /// FIX(wave-2 review): logging must never decide the outcome of a replace. Every exception thrown by the delegate
        /// (disposed sink, full disk, a buggy formatter) is swallowed here; it is the logger's failure, not the replace's.
        /// </summary>
        private static void SafeLog(ReplaceRequest r, string message)
        {
            try
            {
                r.Log?.Invoke(message);
            }
            catch (Exception)
            {
                // Deliberately ignored: see the summary.
            }
        }

        /// <summary>
        /// Returns null on success, otherwise a description of why the original could not be restored. Never throws: it
        /// runs from a finally, where an exception would replace the one already escaping.
        /// </summary>
        private static string RestoreOriginal(ReplaceRequest r)
        {
            try
            {
                if (!File.Exists(r.BackupPath))
                {
                    return "backup file is missing";
                }

                if (File.Exists(r.SourcePath))
                {
                    return "source path is occupied";
                }

                if (r.SameVolume(r.SourcePath, r.BackupPath))
                {
                    File.Move(r.BackupPath, r.SourcePath);
                }
                else
                {
                    File.Copy(r.BackupPath, r.SourcePath, false);
                    if (!ReplaceResult.ExistsWithSize(r.SourcePath, r.SourceSize))
                    {
                        TryDelete(r.SourcePath);
                        return "restored copy did not match the original size";
                    }

                    File.Delete(r.BackupPath);
                }

                return ReplaceResult.ExistsWithSize(r.SourcePath, r.SourceSize) ? null : "restored file size does not match";
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }

        private static bool SamePath(string a, string b)
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\', '/'),
                Path.GetFullPath(b).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception e) when (IsIoError(e))
            {
                // Best effort cleanup only.
            }
        }

        private static bool IsIoError(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException;
        }
    }
}
