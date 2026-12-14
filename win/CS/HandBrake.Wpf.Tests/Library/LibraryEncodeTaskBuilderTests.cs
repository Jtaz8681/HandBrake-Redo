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
            EncodeTask task = new EncodeTask { OutputFormat = OutputFormat.Mkv, Width = 0, Height = 0, PointToPointMode = PointToPointMode.Chapters };
            AudioBehaviours audio = new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.AllMatching, SelectedTrackDefaultBehaviour = AudioTrackDefaultsMode.FirstTrack };
            audio.SelectedLanguages.Add(HandBrake.Interop.Interop.HandBrakeLanguagesHelper.AnyLanguage);
            return new Preset { Name = "Lib Preset", Task = task, AudioTrackBehaviours = audio, SubtitleTrackBehaviours = new HandBrakeWPF.Model.Subtitles.SubtitleBehaviours() };
        }

        private static Title Title()
        {
            // ChannelLayout: a probed title always carries one (libhb names every audio track's layout in its title JSON),
            // and AudioTrack.AutoNameTrack hands it to libhb, which dereferences it.
            Title title = new Title { SourcePath = @"Z:\L\Movie.avi", TitleNumber = 1, VideoCodec = "h264" };
            title.AudioTracks.Add(new Audio { TrackNumber = 1, Codec = 0x100, LanguageCode = "eng", ChannelLayout = "stereo" });
            title.AudioTracks.Add(new Audio { TrackNumber = 2, Codec = 0x100, LanguageCode = "deu", ChannelLayout = "stereo" });
            return title;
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
            Preset preset = Preset();
            preset.Task.Width = 1280;
            preset.Task.Height = 720;
            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");
            Assert.False(built.ExpectSameResolution);
        }

        [Fact]
        public void Resizing_Preset_Turns_Off_Resolution_Expectation_Crop()
        {
            Preset preset = Preset();
            preset.Task.Cropping = new HandBrake.Interop.Interop.Interfaces.Model.Picture.Cropping { Top = 10, Bottom = 10, Left = 0, Right = 0 };
            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition(), preset, Title(), @"Z:\L\a.hbpart");
            Assert.False(built.ExpectSameResolution);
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
