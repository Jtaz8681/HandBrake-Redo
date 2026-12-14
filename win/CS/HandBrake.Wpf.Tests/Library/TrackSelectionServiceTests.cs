namespace HandBrake.Wpf.Tests.Library
{
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;

    using HandBrakeWPF.Model.Audio;
    using HandBrakeWPF.Model.Subtitles;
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
            // ChannelLayout: a real scan always emits one (libhb's title JSON names every audio track's layout), and the
            // audio-track model hands it to libhb (AutoNameTrack → hb_audio_name_generate_s dereferences it).
            Title title = new Title { SourcePath = @"Z:\L\M.mkv", TitleNumber = 1 };
            foreach ((string lang, int codec) in tracks)
            {
                title.AudioTracks.Add(new Audio { TrackNumber = title.AudioTracks.Count + 1, LanguageCode = lang, Language = lang, Codec = codec, ChannelLayout = "stereo" });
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

        [Fact]
        public void Audio_Delegates_Override_The_Behaviours()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            AudioBehaviours behaviours = new AudioBehaviours { SelectedBehaviour = AudioBehaviourModes.None };   // name passthru off, automatic naming None
            Title title = TitleWithAudio(("eng", 0x100));
            title.AudioTracks[0].Name = "Director's Commentary";

            svc.AddAudioTrack(task, title.AudioTracks, behaviours, OutputFormat.Mkv, null, () => true, () => AudioTrackNamingBehaviour.All);

            AudioTrack track = Assert.Single(task.AudioTracks);
            Assert.Equal(AudioTrackNamingBehaviour.All, track.TrackNamingBehaviour());   // the delegate, not the behaviours (None)
            Assert.True(track.PassthruTracks());                                          // the delegate, not behaviours.AudioTrackNamePassthru (false)
            track.TrackName = string.Empty;
            track.PassthruTrackName();
            Assert.Equal("Director's Commentary", track.TrackName);
        }

        [Fact]
        public void Audio_Delegate_Is_Read_Every_Time_Not_Once_When_The_Track_Is_Added()
        {
            // The ViewModels pass delegates that read their live behaviours (the defaults panel replaces that object);
            // a track added before the change must follow the new value.
            ITrackSelectionService svc = new TrackSelectionService();
            EncodeTask task = new EncodeTask();
            Title title = TitleWithAudio(("eng", 0x100));
            title.AudioTracks[0].Name = "Director's Commentary";
            bool passthru = false;

            svc.AddAudioTrack(task, title.AudioTracks, new AudioBehaviours(), OutputFormat.Mkv, null, () => passthru, null);

            AudioTrack track = Assert.Single(task.AudioTracks);
            track.TrackName = string.Empty;
            track.PassthruTrackName();
            Assert.Equal(string.Empty, track.TrackName);

            passthru = true;
            track.PassthruTrackName();
            Assert.Equal("Director's Commentary", track.TrackName);
        }

        [Fact]
        public void Audio_Without_Delegates_The_Behaviours_Decide()
        {
            // The Library Monitor passes no delegates: the behaviours argument is the single source of truth.
            ITrackSelectionService svc = new TrackSelectionService();
            Title title = TitleWithAudio(("eng", 0x100));
            title.AudioTracks[0].Name = "Director's Commentary";

            EncodeTask off = new EncodeTask();
            svc.AddAudioTrack(off, title.AudioTracks, new AudioBehaviours(), OutputFormat.Mkv, null);
            AudioTrack track = Assert.Single(off.AudioTracks);
            Assert.Equal(AudioTrackNamingBehaviour.None, track.TrackNamingBehaviour());
            Assert.False(track.PassthruTracks());
            track.TrackName = string.Empty;
            track.PassthruTrackName();
            Assert.Equal(string.Empty, track.TrackName);

            EncodeTask on = new EncodeTask();
            svc.AddAudioTrack(on, title.AudioTracks, new AudioBehaviours { AudioTrackNamePassthru = true }, OutputFormat.Mkv, null);
            Assert.True(Assert.Single(on.AudioTracks).PassthruTracks());
        }

        [Fact]
        public void Subtitle_Delegate_Overrides_The_Behaviours()
        {
            ITrackSelectionService svc = new TrackSelectionService();
            Subtitle source = new Subtitle { TrackNumber = 1, Language = "English", LanguageCode = "eng", Name = "Commentary", SubtitleType = SubtitleType.UTF8Sub };

            EncodeTask plain = new EncodeTask();
            svc.AddSubtitleTrack(plain, new List<Subtitle> { source }, new SubtitleBehaviours(), OutputFormat.Mkv, source);
            Assert.Null(Assert.Single(plain.SubtitleTracks).Name);                     // behaviours say no passthru

            EncodeTask delegated = new EncodeTask();
            svc.AddSubtitleTrack(delegated, new List<Subtitle> { source }, new SubtitleBehaviours(), OutputFormat.Mkv, source, () => true);
            Assert.Equal("Commentary", Assert.Single(delegated.SubtitleTracks).Name);  // the delegate says yes
        }
    }
}
