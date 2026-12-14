namespace HandBrake.Wpf.Tests.Library
{
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Model.Audio;
    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Encode.Model.Models;
    using HandBrakeWPF.Services.Library;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Services.Scan.Model;

    using Xunit;

    public class LibraryEncodeTaskBuilderTests
    {
        private static Preset Preset()
        {
            // Picture settings as every built-in preset carries them: no fixed size, automatic crop/PAR, keep the display aspect.
            EncodeTask task = new EncodeTask { OutputFormat = OutputFormat.Mkv, Width = 0, Height = 0, PointToPointMode = PointToPointMode.Chapters, Anamorphic = HandBrake.Interop.Interop.Interfaces.Model.Picture.Anamorphic.Automatic, KeepDisplayAspect = true };
            AudioBehaviours audio = new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.AllMatching, SelectedTrackDefaultBehaviour = AudioTrackDefaultsMode.FirstTrack };
            audio.SelectedLanguages.Add(HandBrake.Interop.Interop.HandBrakeLanguagesHelper.AnyLanguage);
            return new Preset { Name = "Lib Preset", Task = task, AudioTrackBehaviours = audio, SubtitleTrackBehaviours = new HandBrakeWPF.Model.Subtitles.SubtitleBehaviours() };
        }

        private static Title Title(int width = 1920, int height = 960)
        {
            // ChannelLayout: a probed title always carries one (libhb names every audio track's layout in its title JSON),
            // and AudioTrack.AutoNameTrack hands it to libhb, which dereferences it.
            // Resolution/ParVal/crop: a probed title always carries its picture geometry (TitleFactory), which the builder resolves.
            Title title = new Title
            {
                SourcePath = @"Z:\L\Movie.avi",
                TitleNumber = 1,
                VideoCodec = "h264",
                Resolution = new HandBrakeWPF.Model.Picture.Size(width, height),
                ParVal = new HandBrakeWPF.Model.Picture.Size(1, 1),
                AutoCropDimensions = new HandBrake.Interop.Interop.Interfaces.Model.Picture.Cropping(),
                LooseCropDimensions = new HandBrake.Interop.Interop.Interfaces.Model.Picture.Cropping(),
            };
            title.AudioTracks.Add(new Audio { TrackNumber = 1, Codec = 0x100, LanguageCode = "eng", ChannelLayout = "stereo" });
            title.AudioTracks.Add(new Audio { TrackNumber = 2, Codec = 0x100, LanguageCode = "deu", ChannelLayout = "stereo" });
            return title;
        }

        private static Preset BuiltInPreset(string name)
        {
            foreach (var category in HandBrake.Interop.Interop.HandBrakePresetService.GetBuiltInPresets())
            {
                foreach (var candidate in category.ChildrenArray)
                {
                    if (candidate.PresetName == name)
                    {
                        return HandBrakeWPF.Services.Presets.Factories.JsonPresetFactory.ImportPreset(candidate);
                    }
                }
            }

            throw new System.InvalidOperationException("No built-in preset named " + name);
        }

        [Fact]
        public void Build_Sets_Source_Title_Destination_And_Tracks()
        {
            LibraryEncodeTaskBuilder builder = new LibraryEncodeTaskBuilder(new TrackSelectionService());
            BuiltEncodeTask built = builder.Build(new LibraryDefinition { PresetName = "Lib Preset" }, Preset(), Title(), @"Z:\L\Movie.avi.hbpart");

            Assert.Equal(@"Z:\L\Movie.avi", built.Task.Source);
            Assert.Equal(@"Z:\L\Movie.avi.hbpart", built.Task.Destination);
            Assert.Equal(1, built.Task.Title);
            Assert.Equal(2, built.Task.AudioTracks.Count);
            Assert.Equal(2, built.ExpectedAudioTracks);
            Assert.Equal(0, built.ExpectedSubtitleTracks);
            Assert.True(built.ExpectSameResolution);
            Assert.Equal("mkv", built.ContainerExtension);
        }

        [Fact]
        public void Building_Twice_Does_Not_Mutate_The_Preset()
        {
            LibraryEncodeTaskBuilder builder = new LibraryEncodeTaskBuilder(new TrackSelectionService());
            Preset preset = Preset();
            builder.Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");
            BuiltEncodeTask second = builder.Build(new LibraryDefinition(), preset, Title(), @"Z:\L\b.hbpart");
            Assert.Equal(2, second.Task.AudioTracks.Count);
            Assert.Empty(preset.Task.AudioTracks);   // the preset's template must stay untouched
            Assert.Equal(2, second.Task.AudioTracks.Count(t => t.ScannedTrack != null));
        }

        [Fact]
        public void Resizing_Preset_Turns_Off_Resolution_Expectation()
        {
            // The GUI sizes a preset from its limits (MaxWidth/MaxHeight), never from Width/Height on the template: the
            // built-in presets carry none, and JsonPresetFactory never sets them.
            Preset preset = Preset();
            preset.Task.MaxWidth = 1280;
            preset.Task.MaxHeight = 720;
            preset.Task.OptimalSize = true;
            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");
            // "Optimal size" fills the 1280x720 limit; the 2:1 source keeps its display aspect through a 9:8 PAR (1440x720 display).
            Assert.Equal(1280, built.Task.Width);
            Assert.Equal(720, built.Task.Height);
            Assert.Equal(9, built.Task.PixelAspectX);
            Assert.Equal(8, built.Task.PixelAspectY);
            Assert.Equal(1440, built.Task.DisplayWidth);
            Assert.False(built.ExpectSameResolution);
        }

        [Fact]
        public void Resizing_Preset_Turns_Off_Resolution_Expectation_Crop()
        {
            Preset preset = Preset();
            preset.Task.Cropping = new HandBrake.Interop.Interop.Interfaces.Model.Picture.Cropping { Top = 10, Bottom = 10, Left = 0, Right = 0, CropMode = (int)HandBrakeWPF.Model.Picture.CropMode.Custom };
            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");
            Assert.Equal(1920, built.Task.Width);
            Assert.Equal(940, built.Task.Height);
            Assert.Equal(10, built.Task.Cropping.Top);
            Assert.Equal(10, built.Task.Cropping.Bottom);
            Assert.False(built.ExpectSameResolution);
        }

        [Fact]
        public void Built_In_480p_Preset_Resolves_To_A_Real_Size_And_PAR_For_A_1920x960_Title()
        {
            Preset preset = BuiltInPreset("Very Fast 480p30");

            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");

            Assert.True(built.Task.Width > 0 && built.Task.Height > 0, "Width/Height must be resolved for the title (the -12 failure had width=:height=:)");
            Assert.False(built.Task.PixelAspectX == 0 && built.Task.PixelAspectY == 0, "PAR must not be 0:0");
            Assert.Equal(720, built.Task.Width);
            Assert.Equal(480, built.Task.Height);
            Assert.Equal(4, built.Task.PixelAspectX);
            Assert.Equal(3, built.Task.PixelAspectY);
            Assert.Equal(960, built.Task.DisplayWidth);
            Assert.Equal(720, built.Task.MaxWidth);
            Assert.Equal(480, built.Task.MaxHeight);
            Assert.True(built.Task.OptimalSize);
            Assert.False(built.ExpectSameResolution);   // 720x480 is not the source's 1920x960: the verifier must not demand it

            // The preset template stays untouched: the geometry belongs to the built task only.
            Assert.Null(preset.Task.Width);
            Assert.Null(preset.Task.Height);
        }

        [Fact]
        public void Built_In_1080p_Preset_On_A_1920x960_Title_Keeps_The_Source_Size_And_Expects_It_Back()
        {
            Preset preset = BuiltInPreset("Fast 1080p30");

            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");

            Assert.Equal(1920, built.Task.Width);
            Assert.Equal(960, built.Task.Height);
            Assert.Equal(1, built.Task.PixelAspectX);
            Assert.Equal(1, built.Task.PixelAspectY);
            Assert.True(built.ExpectSameResolution);
        }

        [Fact]
        public void Padding_Turns_Off_The_Resolution_Expectation_Even_When_The_Size_Is_Unchanged()
        {
            Preset preset = Preset();
            preset.Task.Padding.Set(10, 10, 0, 0, "black", HandBrakeWPF.Model.Filters.PaddingMode.Custom);

            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");

            Assert.Equal(1920, built.Task.Width);
            Assert.Equal(960, built.Task.Height);
            Assert.False(built.ExpectSameResolution);   // the pad filter makes the stored frame 1920x980
        }

        [Fact]
        public void A_Title_Without_Picture_Geometry_Is_Refused_With_A_Clear_Message()
        {
            Title title = Title();
            title.Resolution = null;

            System.InvalidOperationException error = Assert.Throws<System.InvalidOperationException>(
                () => new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), Preset(), title, @"Z:\L\a.hbpart"));

            Assert.Contains("no picture geometry", error.Message);
        }

        [Fact]
        public void Expected_Subtitle_Count_Ignores_The_Foreign_Audio_Search_Pseudo_Track()
        {
            Preset preset = Preset();
            preset.SubtitleTrackBehaviours.AddForeignAudioScanTrack = true;
            preset.SubtitleTrackBehaviours.SelectedBehaviour = HandBrakeWPF.Model.Subtitles.SubtitleBehaviourModes.AllMatching;
            preset.SubtitleTrackBehaviours.SelectedBurnInBehaviour = HandBrakeWPF.Model.Subtitles.SubtitleBurnInBehaviourModes.None;
            preset.SubtitleTrackBehaviours.SelectedLanguages.Add(HandBrake.Interop.Interop.HandBrakeLanguagesHelper.AnyLanguage);

            Title title = Title();
            title.Subtitles.Add(new Subtitle { TrackNumber = 1, Language = "English", LanguageCode = "eng", SubtitleType = SubtitleType.UTF8Sub });

            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, title, @"Z:\L\a.hbpart");

            Assert.Equal(2, built.Task.SubtitleTracks.Count);   // the Foreign Audio Search pseudo-track plus the real subtitle
            Assert.Contains(built.Task.SubtitleTracks, t => t.SourceTrack != null && t.SourceTrack.IsFakeForeignAudioScanTrack && !t.Burned);
            Assert.Equal(1, built.ExpectedSubtitleTracks);
        }
    }
}
