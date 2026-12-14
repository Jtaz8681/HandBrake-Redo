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
        public void Sibling_Folder_Sharing_Prefix_Has_No_Errors()
        {
            // "library" starts with "lib" but is a sibling, not a child: the overlap check must be segment-aware.
            string root = Path.Combine(Path.GetTempPath(), "hbval", "lib");
            string backup = Path.Combine(Path.GetTempPath(), "hbval", "library");
            Assert.Empty(LibraryDefinitionValidator.Validate(Valid(root, backup)));
        }

        [Theory]
        [InlineData("lib/sub", "lib", true)]                  // nested one level
        [InlineData("lib/sub/deep", "lib", true)]             // nested deeper
        [InlineData("lib/", "lib", true)]                     // equal once the trailing separator is trimmed
        [InlineData("lib/sub/", "lib/", true)]                // trailing separators on both sides
        [InlineData("LIB/Sub", "lib", true)]                  // differing case
        [InlineData("other/../lib/sub", "lib", true)]         // '..' segments are collapsed
        [InlineData("lib", "lib/sub", false)]                 // parent longer than candidate
        [InlineData("library", "lib", false)]                 // sibling sharing a prefix is not inside
        [InlineData("lib", "other/lib", false)]               // same leaf name under a different parent
        public void IsInside_Is_Separator_Case_And_DotDot_Insensitive(string candidate, string parent, bool expected)
        {
            string temp = Path.GetTempPath().Replace('\\', '/').TrimEnd('/');
            Assert.Equal(expected, LibraryDefinitionValidator.IsInside(temp + "/" + candidate, temp + "/" + parent));
        }

        [Theory]
        [InlineData(@"C:\hbval\lib\sub\", @"C:\hbval\lib", true)]
        [InlineData(@"c:\HBVAL\LIB\SUB", @"C:\hbval\lib", true)]
        [InlineData(@"C:\hbval\lib\..\lib\sub", @"C:\hbval\lib", true)]
        [InlineData(@"C:\hbval\lib", @"C:\hbval\lib\sub", false)]
        [InlineData(@"D:\hbval\lib\sub", @"C:\hbval\lib", false)]
        public void IsInside_Handles_Drive_Letter_Paths(string candidate, string parent, bool expected)
        {
            if (!System.OperatingSystem.IsWindows()) { return; }   // drive-letter roots are Windows-only; self-skips on the Linux Docker runner
            Assert.Equal(expected, LibraryDefinitionValidator.IsInside(candidate, parent));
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

        [Fact]
        public void Same_Volume_Produces_No_Warnings_On_Linux()
        {
            // Linux counterpart of the test above: both folders under the same temp root share the "/" volume.
            string root = Path.Combine(Path.GetTempPath(), "hbval", "lib");
            string backup = Path.Combine(Path.GetTempPath(), "hbval", "backup");
            Assert.Empty(LibraryDefinitionValidator.ValidateDetailed(Valid(root, backup)).Warnings);
        }

        // ---------------------------------------------------------------- cross-library overlap (wave 5 review finding 5)

        private static LibraryDefinition Library(string name, string root)
        {
            LibraryDefinition library = Valid(root, Path.Combine(Path.GetTempPath(), "hbval", "backup-" + name));
            library.Name = name;
            return library;
        }

        [Fact]
        public void Nested_Root_Of_Another_Library_Is_Rejected()
        {
            // Both libraries would discover the same file and the inner one would encode the outer one's output.
            string root = Path.Combine(Path.GetTempPath(), "hboverlap", "lib");
            LibraryDefinition outer = Library("Outer", root);
            LibraryDefinition inner = Library("Inner", Path.Combine(root, "4K"));

            Assert.Contains(LibraryDefinitionValidator.ValidateAgainstOthers(inner, new[] { outer }), e => e.Contains("overlaps library 'Outer'"));
            Assert.Contains(LibraryDefinitionValidator.ValidateAgainstOthers(outer, new[] { inner }), e => e.Contains("overlaps library 'Inner'"));
        }

        [Fact]
        public void Equal_Root_Of_Another_Library_Is_Rejected()
        {
            string root = Path.Combine(Path.GetTempPath(), "hboverlap", "lib");
            LibraryDefinition a = Library("A", root);
            LibraryDefinition b = Library("B", root);

            Assert.Single(LibraryDefinitionValidator.ValidateAgainstOthers(b, new[] { a }));
        }

        [Fact]
        public void Disjoint_Or_Sibling_Roots_Are_Accepted()
        {
            string root = Path.Combine(Path.GetTempPath(), "hboverlap", "lib");
            LibraryDefinition a = Library("A", root);
            LibraryDefinition sibling = Library("Sibling", root + "rary");   // shares a prefix, not a segment

            Assert.Empty(LibraryDefinitionValidator.ValidateAgainstOthers(sibling, new[] { a }));
            Assert.Empty(LibraryDefinitionValidator.ValidateAgainstOthers(Library("B", Path.Combine(Path.GetTempPath(), "hboverlap", "other")), new[] { a }));
        }

        [Fact]
        public void The_Library_Itself_And_Empty_Lists_Are_Accepted()
        {
            string root = Path.Combine(Path.GetTempPath(), "hboverlap", "lib");
            LibraryDefinition a = Library("A", root);

            // Saving an existing library: its own previous copy is skipped by id.
            LibraryDefinition edited = new LibraryDefinition { Id = a.Id, Name = "A", RootPath = root, BackupRootPath = a.BackupRootPath, PresetName = a.PresetName };
            Assert.Empty(LibraryDefinitionValidator.ValidateAgainstOthers(edited, new[] { a }));
            Assert.Empty(LibraryDefinitionValidator.ValidateAgainstOthers(a, null));
            Assert.Empty(LibraryDefinitionValidator.ValidateAgainstOthers(null, new[] { a }));
        }
    }
}
