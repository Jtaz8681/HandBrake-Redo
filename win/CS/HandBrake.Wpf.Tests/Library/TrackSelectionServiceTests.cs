namespace HandBrake.Wpf.Tests.Library
{
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;

    using HandBrakeWPF.Model.Audio;
    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.Interfaces;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Encode.Model.Models;
    using HandBrakeWPF.Services.Scan.Model;

    using Xunit;

    public class TrackSelectionServiceTests
    {
        private static Title TitleWithAudio(params (string lang, int codec)[] tracks)
        {
            Title title = new Title { SourcePath = @"Z:\L\M.mkv", TitleNumber = 1 };
            foreach ((string lang, int codec) in tracks)
            {
                title.AudioTracks.Add(new Audio { TrackNumber = title.AudioTracks.Count + 1, LanguageCode = lang, Language = lang, Codec = codec });
            }

            return title;
        }

        [Fact]
        public void Audio_None_Selects_Nothing()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            svc.SetupAudioTracks(task, TitleWithAudio(("eng", 0x100), ("deu", 0x100)).AudioTracks, new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.None }, OutputFormat.Mkv);
            Assert.Empty(task.AudioTracks);
        }

        [Fact]
        public void Audio_FirstMatch_AnyLanguage_Selects_One_Track()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            AudioBehaviours behaviours = new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.FirstMatch, SelectedTrackDefaultBehaviour = AudioTrackDefaultsMode.FirstTrack };
            behaviours.SelectedLanguages.Add(HandBrake.Interop.Interop.HandBrakeLanguagesHelper.AnyLanguage);
            svc.SetupAudioTracks(task, TitleWithAudio(("eng", 0x100), ("deu", 0x100)).AudioTracks, behaviours, OutputFormat.Mkv);
            Assert.Single(task.AudioTracks);
        }

        [Fact]
        public void Audio_AllMatching_AnyLanguage_Selects_Every_Source_Track()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            AudioBehaviours behaviours = new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.AllMatching, SelectedTrackDefaultBehaviour = AudioTrackDefaultsMode.FirstTrack };
            behaviours.SelectedLanguages.Add(HandBrake.Interop.Interop.HandBrakeLanguagesHelper.AnyLanguage);
            svc.SetupAudioTracks(task, TitleWithAudio(("eng", 0x100), ("deu", 0x100), ("jpn", 0x100)).AudioTracks, behaviours, OutputFormat.Mkv);
            Assert.Equal(3, task.AudioTracks.Count);
        }

        [Fact]
        public void Subtitles_None_Selects_Nothing()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            svc.SetupSubtitleTracks(task, new List<Subtitle>(), new SubtitleBehaviours(), OutputFormat.Mkv);
            Assert.Empty(task.SubtitleTracks);
        }
    }
}
