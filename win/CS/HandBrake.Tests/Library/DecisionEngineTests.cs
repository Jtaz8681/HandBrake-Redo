namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.App.Core.Library.Model;

    using Xunit;

    public class DecisionEngineTests
    {
        private static ProbedMedia Media(string codec, double minutes = 90, params string[] audio) => new ProbedMedia
        {
            VideoCodec = codec, DurationSeconds = minutes * 60, Width = 1920, Height = 1080, TitleCount = 1,
            Audio = audio.Select(a => new ProbedTrack { Codec = a }).ToList(),
        };

        private static LibraryDefinition Target(string encoder, string ext, params string[] audio) => new LibraryDefinition
        {
            PresetName = "p", CompliantAudioCodecs = audio.ToList(),
        };

        [Fact]
        public void Hevc_In_Mkv_With_X265_Target_Is_Skipped_As_Compliant()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision d = DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("hevc", audio: "aac"), "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, d.Kind);
            Assert.Contains("Already", d.Reason);
        }

        [Fact]
        public void H264_Source_With_X265_Target_Converts()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("h264"), "x265", "mkv").Kind);
        }

        [Fact]
        public void Right_Codec_Wrong_Container_Converts()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.avi", "M.avi", 1, DateTime.UtcNow);
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("hevc"), "x265", "mkv").Kind);
        }

        [Fact]
        public void NonCompliant_Audio_Converts_Even_When_Video_Matches()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision d = DecisionEngine.Evaluate(Target("x265", "mkv", "aac", "ac3"), file, Media("hevc", audio: new[] { "aac", "dts" }), "x265", "mkv");
            Assert.Equal(DecisionKind.Convert, d.Kind);
            Assert.Contains("audio", d.Reason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Empty_Audio_List_Ignores_Audio()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Assert.Equal(DecisionKind.Skip, DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("hevc", audio: "dts"), "x265", "mkv").Kind);
        }

        /// <summary>A probe deserialised from JSON with \"Audio\": null must decide, not throw (Enumerable.All on a null source).</summary>
        [Fact]
        public void Null_Audio_List_Is_Treated_As_Empty()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            ProbedMedia probe = new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 5400, Width = 1920, Height = 1080, TitleCount = 1, Audio = null, Subtitles = new List<ProbedTrack>() };

            Decision audioRule = DecisionEngine.Evaluate(Target("x265", "mkv", "aac"), file, probe, "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, audioRule.Kind);                           // no tracks, so nothing is non-compliant
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv", "aac"), file, probe, "x265", "mp4").Kind);
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv"), file, probe, "x265", "mp4").Kind);   // without an audio rule Audio is never touched
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv"), file, probe, "x264", "mkv").Kind);   // the reason never enumerates a null list
        }

        [Fact]
        public void Skip_Disabled_Always_Converts()
        {
            LibraryDefinition def = Target("x265", "mkv");
            def.SkipIfAlreadyCompliant = false;
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(def, file, Media("hevc"), "x265", "mkv").Kind);
        }

        /// <summary>Round 2 anomaly 6: a compliant file with skip-compliant off read "Will convert: " with nothing after it.</summary>
        [Fact]
        public void Skip_Disabled_And_Already_Compliant_Says_Why_It_Converts()
        {
            LibraryDefinition def = Target("x265", "mkv");
            def.SkipIfAlreadyCompliant = false;
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision d = DecisionEngine.Evaluate(def, file, Media("hevc"), "x265", "mkv");
            Assert.Equal(DecisionKind.Convert, d.Kind);
            Assert.Equal("re-encode requested (skip-compliant is off)", d.Reason);

            // With something to change the reasons name it, as before.
            Decision container = DecisionEngine.Evaluate(def, file, Media("hevc"), "x265", "mp4");
            Assert.Equal("container mkv -> mp4", container.Reason);
        }

        /// <summary>
        /// Round 2 blocker (anomaly 1): with hardware decoding on, the probe carries the decoder's name (hevc_amf from the
        /// AMD decoder, h264_qsv from Intel's). The decision must see the stream codec: a hevc file with an x264 target
        /// converts, an h264 file with an x264 target is skipped when skip-compliant is on.
        /// </summary>
        [Theory]
        [InlineData("hevc_amf")]
        [InlineData("hevc_qsv")]
        [InlineData("hevc_nvdec")]
        public void Hardware_Decoder_Named_Source_Is_Decided_By_Its_Stream_Codec(string probeCodec)
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision convert = DecisionEngine.Evaluate(Target("x264", "mkv"), file, Media(probeCodec), "x264", "mkv");
            Assert.Equal(DecisionKind.Convert, convert.Kind);
            Assert.Equal("video hevc -> h264", convert.Reason);     // the stream name, never the decoder's
            Assert.DoesNotContain("_amf", convert.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("_qsv", convert.Reason, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(DecisionKind.Convert, DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("h264_amf"), "x265", "mkv").Kind);
        }

        [Theory]
        [InlineData("h264_amf")]
        [InlineData("h264_qsv")]
        public void Hardware_Decoder_Named_Compliant_Source_Is_Skipped(string probeCodec)
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision d = DecisionEngine.Evaluate(Target("x264", "mkv"), file, Media(probeCodec), "x264", "mkv");
            Assert.Equal(DecisionKind.Skip, d.Kind);
            Assert.Equal("Already mkv/h264", d.Reason);

            Assert.Equal(DecisionKind.Skip, DecisionEngine.Evaluate(Target("nvenc_h265", "mkv"), file, Media("hevc_amf"), "nvenc_h265", "mkv").Kind);
        }

        [Fact]
        public void Unreadable_Or_MultiTitle_Sources_Go_To_Review()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Assert.Equal(DecisionKind.Review, DecisionEngine.Evaluate(Target("x265", "mkv"), file, null, "x265", "mkv").Kind);
            ProbedMedia noVideo = Media(null);
            Assert.Equal(DecisionKind.Review, DecisionEngine.Evaluate(Target("x265", "mkv"), file, noVideo, "x265", "mkv").Kind);
            ProbedMedia multi = Media("h264");
            multi.TitleCount = 2;
            Assert.Equal(DecisionKind.Review, DecisionEngine.Evaluate(Target("x265", "mkv"), file, multi, "x265", "mkv").Kind);
        }

        [Theory]
        [InlineData("x264", "h264", true)]
        [InlineData("x265", "hevc", true)]
        [InlineData("x265_10bit", "HEVC", true)]
        [InlineData("nvenc_h265", "h265", true)]
        [InlineData("svt_av1", "av1", true)]
        [InlineData("mpeg2", "mpeg2video", true)]
        [InlineData("x265", "h264", false)]
        [InlineData("x265", "av01", false)]     // unknown source name -> never compliant
        [InlineData("some_future_encoder", "h264", false)]
        public void Codec_Family_Mapping(string encoder, string sourceCodec, bool compliant)
        {
            Assert.Equal(compliant, VideoCodecFamily.IsCompliant(sourceCodec, encoder));
        }

        /// <summary>
        /// A hardware-decoded scan reports the DECODER's codec name ("hevc_cuvid"); the decision must treat it as
        /// the stream codec family (hevc) — end-to-end round 2 blocker: with hardware decoding on, every compliant
        /// file was "would convert" instead of *Skipped*.
        /// </summary>
        [Fact]
        public void Hardware_Decoder_Codec_Name_Decides_Like_The_Stream_Codec()
        {
            ScannedFile file = new ScannedFile(@"Z:\L\M.mkv", "M.mkv", 1, DateTime.UtcNow);
            Decision skipped = DecisionEngine.Evaluate(Target("x265", "mkv"), file, Media("hevc_cuvid", audio: "aac"), "x265", "mkv");
            Assert.Equal(DecisionKind.Skip, skipped.Kind);                    // same decision as Media("hevc")
            Assert.Contains("Already", skipped.Reason);

            // hevc_amf is still hevc, so it converts against an x264 target; the reason names the stream codec (the same
            // normaliser as MediaProber.Map), never the decoder.
            Decision convert = DecisionEngine.Evaluate(Target("x264", "mkv"), file, Media("hevc_amf"), "x264", "mkv");
            Assert.Equal(DecisionKind.Convert, convert.Kind);
            Assert.Contains("video hevc -> h264", convert.Reason);
        }
    }
}
