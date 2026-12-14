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

        public Func<string, string> SourceFingerprint { get; set; }

        /// <summary>SHA-256 over the first and last 64 KB of a file (cheap for any size) as a hex string.</summary>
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
            FileInfo temp = new FileInfo(r.TempOutputPath);
            if (!temp.Exists)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Temporary output is missing.", r);
            }

            if (temp.Length != r.ExpectedOutputSize)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted,
                    string.Format("Temporary output size changed ({0} bytes, expected {1}).", temp.Length, r.ExpectedOutputSize), r);
            }

            if (r.ExpectedOutputLastWriteUtc.HasValue && temp.LastWriteTimeUtc != r.ExpectedOutputLastWriteUtc.Value)
            {
                // FIX(review): same length, different bytes (rewritten between verification and replace).
                return ReplaceResult.Make(ReplaceOutcome.Aborted,
                    string.Format("Temporary output was modified after verification ({0:u}, recorded {1:u}).", temp.LastWriteTimeUtc, r.ExpectedOutputLastWriteUtc.Value), r);
            }

            // 2. Identity check: the source must be the exact file the job was created for.
            FileInfo source = new FileInfo(r.SourcePath);
            if (!source.Exists)
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Source file no longer exists.", r);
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
            bool finalIsSource = SamePath(r.FinalOutputPath, r.SourcePath);
            if (!finalIsSource && File.Exists(r.FinalOutputPath))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "A different file already exists at the destination path.", r);
            }

            if (File.Exists(r.BackupPath))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Backup path already exists; refusing to overwrite it.", r);
            }

            string backupDirectory = Path.GetDirectoryName(r.BackupPath);
            try
            {
                Directory.CreateDirectory(backupDirectory);
            }
            catch (Exception e) when (IsIoError(e))
            {
                return ReplaceResult.Make(ReplaceOutcome.Aborted, "Could not create the backup folder: " + e.Message, r);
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
                    return ReplaceResult.Make(ReplaceOutcome.NeedsReview, "Moving the original to backup failed inconsistently: " + e.Message, r);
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
                return ReplaceResult.Make(ReplaceOutcome.NeedsReview, "Backup does not match the original after the move; stopping before replace.", r);
            }

            // 6. Rename the output into place (same folder as the source, therefore same volume, therefore atomic).
            bool renamed = false;
            Exception lastError = null;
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
                    r.Log?.Invoke(string.Format("Rename attempt {0}/{1} failed: {2}", attempt, r.RenameAttempts, e.Message));
                    if (attempt < r.RenameAttempts && r.RenameRetryDelayMs > 0)
                    {
                        System.Threading.Thread.Sleep(r.RenameRetryDelayMs);
                    }
                }
            }

            if (!renamed)
            {
                // Rollback: put the original back. Nothing is deleted here in any branch.
                string rollback = RestoreOriginal(r);
                if (rollback == null)
                {
                    return ReplaceResult.Make(ReplaceOutcome.RolledBack,
                        "Could not rename the output into place (" + lastError?.Message + "). The original was restored; the output was kept as the temporary file.", r);
                }

                return ReplaceResult.Make(ReplaceOutcome.NeedsReview,
                    "Could not rename the output into place (" + lastError?.Message + ") and the original could not be restored: " + rollback, r);
            }

            // 7. Post-check: the final file must have the expected size.
            if (!ReplaceResult.ExistsWithSize(r.FinalOutputPath, r.ExpectedOutputSize))
            {
                return ReplaceResult.Make(ReplaceOutcome.NeedsReview, "Replaced, but the final file size is unexpected. The original is kept in the backup folder.", r);
            }

            return ReplaceResult.Make(ReplaceOutcome.Replaced, "Replaced.", r);
        }

        /// <summary>Returns null on success, otherwise a description of why the original could not be restored.</summary>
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
            catch (Exception e) when (IsIoError(e))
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
