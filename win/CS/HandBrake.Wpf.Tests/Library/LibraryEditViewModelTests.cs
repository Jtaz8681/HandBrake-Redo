namespace HandBrake.Wpf.Tests.Library
{
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.ViewModels;

    using Xunit;

    /// <summary>
    /// The pure logic of the add / edit library dialog (no window, no dialog result). RUN-UNVERIFIED in Docker: the
    /// project compiles on Linux but WPF tests only execute on Windows.
    /// </summary>
    public class LibraryEditViewModelTests
    {
        [Fact]
        public void New_Library_Starts_Unlimited_And_Takes_The_Monitor_Default_Backup_Folder()
        {
            FakeLibraryMonitorService monitor = new FakeLibraryMonitorService { DefaultBackupRootPath = @"Z:\Backups" };

            LibraryEditViewModel vm = new LibraryEditViewModel(null, monitor);

            Assert.True(vm.UnlimitedDepth);
            Assert.False(vm.CanSetDepth);
            Assert.Equal(-1, vm.Definition.MaxDepth);
            Assert.Equal(@"Z:\Backups", vm.Definition.BackupRootPath);
            Assert.Empty(vm.PresetNames);                                   // no preset service: nothing to choose, Save refuses
            Assert.Equal(string.Empty, vm.ValidationText);
            Assert.False(vm.HasValidationText);
        }

        [Fact]
        public void Depth_Switch_Moves_Between_Unlimited_And_A_Number()
        {
            LibraryEditViewModel vm = new LibraryEditViewModel(null, null);

            vm.UnlimitedDepth = false;
            Assert.True(vm.CanSetDepth);
            Assert.Equal(0, vm.Definition.MaxDepth);                        // root only by default
            Assert.Equal(0, vm.Depth);

            vm.Depth = 3;
            Assert.Equal(3, vm.Definition.MaxDepth);

            vm.UnlimitedDepth = true;
            Assert.False(vm.CanSetDepth);
            Assert.Equal(-1, vm.Definition.MaxDepth);
            Assert.Equal(0, vm.Depth);                                      // the number box shows 0 while unlimited

            vm.Depth = 7;                                                   // ignored while unlimited
            Assert.Equal(-1, vm.Definition.MaxDepth);
        }

        [Fact]
        public void Unticking_Unlimited_Reannounces_Depth_And_Restores_The_Last_Number()
        {
            // The text box binds Depth. The switch used to reset MaxDepth without re-announcing Depth, so the box kept
            // showing the typed value (3) while Save stored 0.
            LibraryEditViewModel vm = new LibraryEditViewModel(null, null);
            int depthAnnouncements = 0;
            vm.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(LibraryEditViewModel.Depth)) depthAnnouncements++; };

            vm.UnlimitedDepth = false;
            vm.Depth = 3;
            int before = depthAnnouncements;

            vm.UnlimitedDepth = true;
            Assert.Equal(-1, vm.Definition.MaxDepth);
            Assert.Equal(0, vm.Depth);                                       // the box now shows 0, not 3
            Assert.Equal(1, depthAnnouncements - before);                    // the switch re-announced Depth

            vm.UnlimitedDepth = false;
            Assert.Equal(3, vm.Depth);                                       // and the last number comes back
            Assert.Equal(3, vm.Definition.MaxDepth);
            Assert.Equal(2, depthAnnouncements - before);                    // once per switch
        }

        [Fact]
        public void Editing_An_Existing_Depth_Remembers_It_Across_An_Unlimited_Toggle()
        {
            LibraryDefinition live = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies", MaxDepth = 2 };

            LibraryEditViewModel vm = new LibraryEditViewModel(null, null, live);
            Assert.False(vm.UnlimitedDepth);
            vm.UnlimitedDepth = true;
            vm.UnlimitedDepth = false;

            Assert.Equal(2, vm.Definition.MaxDepth);
        }

        [Fact]
        public void Editing_Copies_The_Schema_Version()
        {
            // Saving through the dialog used to rewrite the definition with SchemaVersion 1 whatever was stored.
            LibraryDefinition live = new LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies", PresetName = "Fast 1080p30" };
            live.SchemaVersion = 7;

            Assert.Equal(7, new LibraryEditViewModel(null, null, live).Definition.SchemaVersion);
        }

        [Fact]
        public void List_Texts_Split_On_Semicolon_Comma_And_Whitespace()
        {
            LibraryEditViewModel vm = new LibraryEditViewModel(null, null);

            vm.VideoExtensionsText = "mkv; mp4,avi";
            vm.ExcludePatternsText = "Extras;*.sample.mkv\nSamples";
            vm.CompliantAudioText = "aac, eac3 dts";

            Assert.Equal(new[] { "mkv", "mp4", "avi" }, vm.Definition.VideoExtensions);
            Assert.Equal(new[] { "Extras", "*.sample.mkv", "Samples" }, vm.Definition.ExcludePatterns);
            Assert.Equal(new[] { "aac", "eac3", "dts" }, vm.Definition.CompliantAudioCodecs);   // spaces separate codec names
            Assert.Equal("mkv; mp4; avi", vm.VideoExtensionsText);
            Assert.Equal("aac, eac3, dts", vm.CompliantAudioText);

            vm.ExcludePatternsText = "*/Season 01/Extras/*;Extras";               // but never a glob pattern: it may contain spaces
            Assert.Equal(new[] { "*/Season 01/Extras/*", "Extras" }, vm.Definition.ExcludePatterns);

            vm.ExcludePatternsText = " ; , ";
            Assert.Empty(vm.Definition.ExcludePatterns);
            vm.ExcludePatternsText = null;
            Assert.Empty(vm.Definition.ExcludePatterns);
        }

        [Fact]
        public void Editing_Changes_A_Copy_Never_The_Live_Definition()
        {
            // VideoExtensions = { "mkv" } would ADD to the 13 default extensions (a collection initializer calls Add on the
            // existing list); replace the list so "unchanged" below means exactly one extension.
            LibraryDefinition live = new LibraryDefinition
            {
                Name = "Movies",
                RootPath = @"Z:\Movies",
                BackupRootPath = @"Z:\Backups",
                PresetName = "Fast 1080p30",
                MaxDepth = 2,
                VideoExtensions = new List<string> { "mkv" },
            };

            LibraryEditViewModel vm = new LibraryEditViewModel(null, null, live);

            Assert.Equal(live.Id, vm.Definition.Id);
            Assert.Equal("Movies", vm.Definition.Name);
            Assert.Equal(2, vm.Definition.MaxDepth);
            Assert.False(vm.UnlimitedDepth);
            Assert.Equal("Edit library 'Movies'", vm.Title);

            vm.Definition.Name = "Films";
            vm.Definition.VideoExtensions.Add("mp4");
            vm.UnlimitedDepth = true;

            Assert.Equal("Movies", live.Name);
            Assert.Equal(2, live.MaxDepth);
            Assert.Equal(new[] { "mkv" }, live.VideoExtensions);           // the lists are copies too
            Assert.Equal(new[] { "mkv", "mp4" }, vm.Definition.VideoExtensions);   // ... that the edit really changed
        }

        [Fact]
        public void Save_Refuses_An_Invalid_Definition_And_Shows_Every_Error()
        {
            LibraryEditViewModel vm = new LibraryEditViewModel(null, null);   // empty definition
            vm.Definition.Name = " ";
            vm.Definition.PresetName = string.Empty;

            vm.Save();                                                       // returns before any window is touched

            Assert.True(vm.HasValidationText);
            Assert.Contains("Name must not be empty.", vm.ValidationText);
            Assert.Contains("Root folder must be an absolute path.", vm.ValidationText);
            Assert.Contains("Backup folder must be an absolute path.", vm.ValidationText);
            Assert.Contains("A preset must be selected.", vm.ValidationText);
        }

        [Fact]
        public void Save_Reports_A_Backup_Folder_Inside_The_Watched_Folder()
        {
            LibraryEditViewModel vm = new LibraryEditViewModel(null, null);
            vm.Definition.Name = "Movies";
            vm.Definition.RootPath = @"Z:\Movies";
            vm.Definition.BackupRootPath = @"Z:\Movies\backups";
            vm.Definition.PresetName = "Fast 1080p30";

            vm.Save();

            Assert.Contains("Backup folder must not be inside the watched folder", vm.ValidationText);
        }

        // ---------------------------------------------------------------- preset picker (wave 6 review finding 1)

        [Fact]
        public void Preset_Names_Come_From_The_Categories_The_Preset_Service_Nests_Them_In()
        {
            // The real PresetService keeps every categorised preset (all of them) inside a PresetDisplayCategory in Presets.
            // Reading Presets.OfType<Preset>() alone found nothing, so the dialog's preset box was EMPTY and no library
            // could be saved ('A preset must be selected.').
            FakePresetService presets = new FakePresetService();
            presets.AddCategory("General", true, "Fast 1080p30", "HQ 720p30Surround");
            presets.AddCategory("My Presets", false, "Nightly");
            presets.Presets.Add(new Preset { Name = "Loose", Category = string.Empty });       // no category: top level

            List<string> names = LibraryEditViewModel.PresetNamesOf(presets);

            Assert.Equal(new[] { "Fast 1080p30", "HQ 720p30Surround", "Loose", "Nightly" }, names);   // every preset, alphabetical
            Assert.Equal(names, new LibraryEditViewModel(presets, null).PresetNames);
        }

        [Fact]
        public void Preset_Names_Are_Unique_Ignoring_Case_And_Skip_Nameless_Entries()
        {
            FakePresetService presets = new FakePresetService();
            presets.AddCategory("General", true, "Fast 1080p30");
            presets.AddCategory("Broken", false, null, string.Empty);
            presets.Presets.Add(new Preset { Name = "fast 1080p30" });                            // listed twice, once uncategorised

            Assert.Equal(new[] { "Fast 1080p30" }, LibraryEditViewModel.PresetNamesOf(presets));
            Assert.Empty(LibraryEditViewModel.PresetNamesOf(null));                                 // no preset service: nothing to choose
            Assert.Empty(LibraryEditViewModel.PresetNamesOf(new FakePresetService()));             // no presets loaded
        }
    }
}
