namespace HandBrake.Tests.Library.Attack
{
    using System;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    [Collection("Attack")]
    public class MiscAttackTests
    {
        private const string OriginalBytes = "ORIGINAL-CONTENT";

        [Theory]
        [InlineData(@"Z:\lib\sub", @"Z:\lib", true)]
        [InlineData(@"Z:\lib\", @"Z:\lib", true)]               // trailing separator
        [InlineData(@"z:\LIB\sub", @"Z:\lib", true)]            // case
        [InlineData(@"Z:\lib\..\lib2", @"Z:\lib", false)]       // the validator must not be fooled by ..
        [InlineData(@"Z:\library", @"Z:\lib", false)]           // sibling with a common prefix
        [InlineData(@"Z:\lib", @"Y:\lib", false)]
        public void Validator_IsInside_Is_Not_Fooled_By_Separators_Case_Or_DotDot(string candidate, string parent, bool expected)
        {
            if (!System.OperatingSystem.IsWindows() && (candidate.Contains('\\') || parent.Contains('\\'))) { return; }   // backslash drive paths are Windows-only
            Assert.Equal(expected, LibraryDefinitionValidator.IsInside(candidate, parent));
        }

        /// <summary>"Replace anyway" completes a job whose verification FAILED; retention must then never delete that backup.</summary>
        [Fact]
        public void Retention_Never_Deletes_The_Backup_Of_A_Completed_Job_Whose_Verification_Failed()
        {
            using TempLibrary lib = new TempLibrary();
            string backup = Path2.Write(System.IO.Path.Combine(lib.Root, "_b", "M.mkv"), OriginalBytes);
            System.IO.File.WriteAllText(System.IO.Path.Combine(lib.Root, "M.mkv"), "encode-the-user-accepted");

            LibraryJournal journal = new LibraryJournal(Guid.NewGuid());
            LibraryJob job = journal.Add(new ScannedFile(System.IO.Path.Combine(lib.Root, "M.mkv"), "M.mkv", OriginalBytes.Length, DateTime.UtcNow), "p", DateTime.UtcNow.AddDays(-400));
            job.State = JobState.Completed;
            job.CompletedUtc = DateTime.UtcNow.AddDays(-400);
            job.BackupPath = backup;
            job.SourceSize = OriginalBytes.Length;
            job.Verification.Passed = false;                      // user clicked "Replace anyway"
            job.UserApprovedReplace = true;

            RetentionReport report = BackupRetention.Clean(journal, new LibraryDefinition { BackupRetentionDays = 30, AutoDeleteBackups = true }, DateTime.UtcNow, false, s => { });

            Assert.Equal(0, report.Deleted);
            Assert.Equal(OriginalBytes, System.IO.File.ReadAllText(backup));
        }

        /// <summary> Premise of the retention mtime check: both branches of the replace protocol keep the original's last-write time.</summary>
        [Fact]
        public void Move_And_Copy_Preserve_The_Original_LastWrite_Utc()
        {
            using TempLibrary lib = new TempLibrary();
            DateTime stamp = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            string source = Path2.Write(System.IO.Path.Combine(lib.Root, "a", "M.mkv"), OriginalBytes);
            System.IO.File.SetLastWriteTimeUtc(source, stamp);

            string copied = System.IO.Path.Combine(lib.Root, "b", "M.mkv");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(copied));
            System.IO.File.Copy(source, copied, false);
            Assert.Equal(stamp, System.IO.File.GetLastWriteTimeUtc(copied));

            string moved = System.IO.Path.Combine(lib.Root, "c", "M.mkv");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(moved));
            System.IO.File.Move(source, moved);
            Assert.Equal(stamp, System.IO.File.GetLastWriteTimeUtc(moved));
        }

        private static class Path2
        {
            public static string Write(string path, string text)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                System.IO.File.WriteAllText(path, text);
                return path;
            }
        }
    }
}
