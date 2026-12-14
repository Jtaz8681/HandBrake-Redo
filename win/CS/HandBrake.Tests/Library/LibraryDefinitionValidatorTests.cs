namespace HandBrake.Tests.Library
{
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Model;

    using Xunit;

    public class LibraryDefinitionValidatorTests
    {
        private static LibraryDefinition Valid(string root, string backup) => new LibraryDefinition
        {
            Name = "Movies", RootPath = root, BackupRootPath = backup, PresetName = "Fast 1080p30", MaxDepth = 1,
        };

        [Fact]
        public void Valid_Definition_Has_No_Errors()
        {
            string root = Path.Combine(Path.GetTempPath(), "hbval", "lib");
            string backup = Path.Combine(Path.GetTempPath(), "hbval", "backup");
            Assert.Empty(LibraryDefinitionValidator.Validate(Valid(root, backup)));
        }

        [Theory]
        [InlineData("")]       // missing root
        [InlineData("relative/path")]
        public void Root_Must_Be_Absolute_NonEmpty_Path(string root)
        {
            var errors = LibraryDefinitionValidator.Validate(Valid(root, Path.Combine(Path.GetTempPath(), "b")));
            Assert.Contains(errors, e => e.Contains("Root folder"));
        }

        [Fact]
        public void Backup_Inside_Root_Is_Rejected()
        {
            string root = Path.Combine(Path.GetTempPath(), "hbval", "lib");
            Assert.Contains(LibraryDefinitionValidator.Validate(Valid(root, Path.Combine(root, "_backups"))),
                e => e.Contains("must not be inside"));
        }

        [Fact]
        public void Root_Inside_Backup_Is_Rejected()
        {
            string backup = Path.Combine(Path.GetTempPath(), "hbval", "backup");
            Assert.Contains(LibraryDefinitionValidator.Validate(Valid(Path.Combine(backup, "lib"), backup)),
                e => e.Contains("must not be inside"));
        }

        [Fact]
        public void Preset_Interval_Retention_Are_Validated()
        {
            LibraryDefinition def = Valid(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "b"));
            def.PresetName = "";
            def.ScanIntervalMinutes = 0;
            def.BackupRetentionDays = 0;
            def.MaxQueuedJobs = 0;
            var errors = LibraryDefinitionValidator.Validate(def);
            Assert.Contains(errors, e => e.Contains("preset", System.StringComparison.OrdinalIgnoreCase));
            Assert.Contains(errors, e => e.Contains("interval", System.StringComparison.OrdinalIgnoreCase));
            Assert.Contains(errors, e => e.Contains("retention", System.StringComparison.OrdinalIgnoreCase));
            Assert.Contains(errors, e => e.Contains("queued", System.StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Negative_Minimum_Size_Is_Rejected()
        {
            LibraryDefinition def = Valid(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "b"));
            def.MinimumFileSizeMb = -1;
            Assert.Contains(LibraryDefinitionValidator.Validate(def), e => e.Contains("size", System.StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Different_Volumes_Produce_A_Warning_Not_An_Error()
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // drive-letter roots are Windows-only; self-skips on the Linux Docker runner
            var result = LibraryDefinitionValidator.ValidateDetailed(Valid(@"Z:\lib", @"Y:\backup"));
            Assert.Empty(result.Errors);
            Assert.Contains(result.Warnings, w => w.Contains("same volume", System.StringComparison.OrdinalIgnoreCase));
        }
    }
}
