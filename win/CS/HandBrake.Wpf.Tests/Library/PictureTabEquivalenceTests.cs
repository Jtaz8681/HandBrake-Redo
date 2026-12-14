namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.Interop.Interop;
    using HandBrake.Interop.Interop.Interfaces.Model.Picture;
    using HandBrake.Interop.Interop.Json.Presets;

    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Library;
    using HandBrakeWPF.Services.Presets.Factories;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Services.Scan.Model;
    using HandBrakeWPF.ViewModels;
    using HandBrakeWPF.ViewModels.Interfaces;

    using HandBrake.App.Core.Library.Model;

    using Xunit;

    /// <summary>
    /// The Library Monitor's encode task must carry the picture geometry the GUI's Picture tab would encode with for the same
    /// built-in preset and the same scanned title. These tests run the real <see cref="PictureSettingsViewModel"/> through the
    /// two sequences MainViewModel drives it with, and compare its EncodeTask with the one LibraryEncodeTaskBuilder builds.
    /// </summary>
    public class PictureTabEquivalenceTests
    {
        private const string Rows = "Very Fast 480p30 | Fast 720p30 | Fast 1080p30 | Very Fast 1080p30 | Fast 576p25";

        public static IEnumerable<object[]> BuiltInPresetsAndTitles()
        {
            string[] presets = Rows.Split('|').Select(p => p.Trim()).ToArray();
            object[][] titles =
            {
                new object[] { 1920, 960, 1, 1, 0, 0, 0, 0 },       // the Part E test media: 2:1, square pixels, clean borders
                new object[] { 1920, 1080, 1, 1, 0, 0, 0, 0 },      // 16:9 HD
                new object[] { 1440, 1080, 4, 3, 0, 0, 0, 0 },      // anamorphic 4:3 storage, 16:9 display
                new object[] { 720, 576, 16, 15, 2, 2, 0, 0 },      // PAL 16:9 with letterbox detected
                new object[] { 1919, 959, 1, 1, 3, 5, 7, 1 },       // odd sizes and an off-centre crop
            };

            foreach (string preset in presets)
            {
                foreach (object[] title in titles)
                {
                    yield return new object[] { preset }.Concat(title).ToArray();
                }
            }
        }

        private static Preset BuiltInPreset(string name)
        {
            foreach (HBPresetCategory category in HandBrakePresetService.GetBuiltInPresets())
            {
                foreach (HBPreset candidate in category.ChildrenArray)
                {
                    if (candidate.PresetName == name)
                    {
                        Preset preset = JsonPresetFactory.ImportPreset(candidate);
                        preset.IsBuildIn = true;
                        preset.Category = category.PresetName;
                        return preset;
                    }
                }
            }

            throw new InvalidOperationException("There is no built-in preset named '" + name + "'.");
        }

        private static Title Title(int width, int height, int parWidth, int parHeight, int cropTop, int cropBottom, int cropLeft, int cropRight)
        {
            return new Title
            {
                SourcePath = @"Z:\L\M.mkv",
                TitleNumber = 1,
                VideoCodec = "hevc",
                Resolution = new HandBrakeWPF.Model.Picture.Size(width, height),
                ParVal = new HandBrakeWPF.Model.Picture.Size(parWidth, parHeight),
                AutoCropDimensions = new Cropping { Top = cropTop, Bottom = cropBottom, Left = cropLeft, Right = cropRight },
                LooseCropDimensions = new Cropping { Top = cropTop / 2, Bottom = cropBottom / 2, Left = cropLeft / 2, Right = cropRight / 2 },
            };
        }

        private static PictureSettingsViewModel PictureTab()
        {
            return new PictureSettingsViewModel(new FakeStaticPreviewViewModel(), new FakeWindowManager());
        }

        private static void AssertSameGeometry(EncodeTask pictureTab, EncodeTask monitor)
        {
            Assert.True(monitor.Width > 0 && monitor.Height > 0, "the monitor task has no size: " + monitor.Width + "x" + monitor.Height);
            Assert.False(monitor.PixelAspectX == 0 && monitor.PixelAspectY == 0, "the monitor task has a 0:0 PAR");
            Assert.Equal(pictureTab.Width, monitor.Width);
            Assert.Equal(pictureTab.Height, monitor.Height);
            Assert.Equal(pictureTab.PixelAspectX, monitor.PixelAspectX);
            Assert.Equal(pictureTab.PixelAspectY, monitor.PixelAspectY);
            Assert.Equal(pictureTab.DisplayWidth, monitor.DisplayWidth);
            Assert.Equal(pictureTab.Cropping.Top, monitor.Cropping.Top);
            Assert.Equal(pictureTab.Cropping.Bottom, monitor.Cropping.Bottom);
            Assert.Equal(pictureTab.Cropping.Left, monitor.Cropping.Left);
            Assert.Equal(pictureTab.Cropping.Right, monitor.Cropping.Right);
            Assert.Equal(pictureTab.Cropping.CropMode, monitor.Cropping.CropMode);
            Assert.Equal(pictureTab.MaxWidth, monitor.MaxWidth);
            Assert.Equal(pictureTab.MaxHeight, monitor.MaxHeight);
            Assert.Equal(pictureTab.Anamorphic, monitor.Anamorphic);
            Assert.Equal(pictureTab.KeepDisplayAspect, monitor.KeepDisplayAspect);
        }

        /// <summary>
        /// The startup sequence: PresetSelect(preset) on the fresh task while no title is loaded (MainViewModel.PresetSelect),
        /// then SetSource when the scan completes (MainViewModel.SetupTabs).
        /// </summary>
        [Theory]
        [MemberData(nameof(BuiltInPresetsAndTitles))]
        public void Monitor_Task_Equals_The_Picture_Tab_After_Startup_With_A_Remembered_Preset(string presetName, int width, int height, int parWidth, int parHeight, int cropTop, int cropBottom, int cropLeft, int cropRight)
        {
            Preset preset = BuiltInPreset(presetName);
            Title title = Title(width, height, parWidth, parHeight, cropTop, cropBottom, cropLeft, cropRight);

            EncodeTask pictureTabTask = new EncodeTask(preset.Task);
            PictureSettingsViewModel pictureTab = PictureTab();
            pictureTab.SetPreset(preset, pictureTabTask);
            pictureTab.SetSource(new Source(), title, preset, pictureTabTask);

            BuiltEncodeTask monitor = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition { PresetName = presetName }, preset, title, @"Z:\L\M.mkv.hbpart");

            AssertSameGeometry(pictureTabTask, monitor.Task);
        }

        /// <summary>
        /// The interactive sequence: a source is open with one preset, then the user picks another preset (PresetSelect after
        /// the scan), which is when the Picture tab recalculates from the title it already holds.
        /// </summary>
        [Theory]
        [MemberData(nameof(BuiltInPresetsAndTitles))]
        public void Monitor_Task_Equals_The_Picture_Tab_When_The_Preset_Is_Selected_After_The_Scan(string presetName, int width, int height, int parWidth, int parHeight, int cropTop, int cropBottom, int cropLeft, int cropRight)
        {
            Preset remembered = BuiltInPreset("Fast 1080p30");
            Preset preset = BuiltInPreset(presetName);
            Title title = Title(width, height, parWidth, parHeight, cropTop, cropBottom, cropLeft, cropRight);

            EncodeTask pictureTabTask = new EncodeTask(remembered.Task);
            PictureSettingsViewModel pictureTab = PictureTab();
            pictureTab.SetPreset(remembered, pictureTabTask);
            pictureTab.SetSource(new Source(), title, remembered, pictureTabTask);
            pictureTab.SetPreset(preset, pictureTabTask);

            BuiltEncodeTask monitor = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition { PresetName = presetName }, preset, title, @"Z:\L\M.mkv.hbpart");

            AssertSameGeometry(pictureTabTask, monitor.Task);
        }

        [Fact]
        public void Very_Fast_480p30_On_The_Part_E_Title_Resolves_To_The_Geometry_Of_The_Picture_Tab()
        {
            Preset preset = BuiltInPreset("Very Fast 480p30");
            Title title = Title(1920, 960, 1, 1, 0, 0, 0, 0);

            BuiltEncodeTask monitor = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition { PresetName = preset.Name }, preset, title, @"Z:\L\M.mkv.hbpart");

            Assert.Equal(720, monitor.Task.Width);
            Assert.Equal(480, monitor.Task.Height);
            Assert.Equal(4, monitor.Task.PixelAspectX);
            Assert.Equal(3, monitor.Task.PixelAspectY);
            Assert.Equal(960, monitor.Task.DisplayWidth);
            Assert.False(monitor.ExpectSameResolution);
        }

        private sealed class FakeStaticPreviewViewModel : IStaticPreviewViewModel
        {
            public bool IsOpen { get; set; }

            public bool ShowPictureSettingControls { get; set; }

            public System.Windows.Media.Imaging.BitmapSource PreviewImage => null;

            public void UpdatePreviewFrame(Title title, EncodeTask task, Source scannedSource)
            {
            }

            public void PreviousPreview()
            {
            }

            public void NextPreview()
            {
            }

            public void SetPictureSettingsInstance(IPictureSettingsViewModel pictureSettingsViewModel)
            {
            }

            public void Activate()
            {
            }

            public void Deactivate()
            {
            }
        }

        private sealed class FakeWindowManager : IWindowManager
        {
            public bool? ShowDialog<W>(object viewModel) where W : System.Windows.Window, new()
            {
                return null;
            }

            public void ShowWindow<W>(object viewModelInstance) where W : System.Windows.Window, new()
            {
            }
        }
    }
}
