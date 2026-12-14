namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Verification;

    using Xunit;

    public class OutputVerifierTests
    {
        private static ProbedMedia Media(string codec, double seconds, int audio, int subs, int width = 1920, int height = 1080) => new ProbedMedia
        {
            VideoCodec = codec, DurationSeconds = seconds, Width = width, Height = height, TitleCount = 1,
            Audio = Enumerable.Range(0, audio).Select(_ => new ProbedTrack { Codec = "aac" }).ToList(),
            Subtitles = Enumerable.Range(0, subs).Select(_ => new ProbedTrack { Codec = "srt" }).ToList(),
        };

        private static VerificationExpectation Expectation(double sourceSeconds, string encoder = "x265") => new VerificationExpectation
        {
            TargetEncoderShortName = encoder, ExpectedAudioTracks = 2, ExpectedSubtitleTracks = 1, ExpectSameResolution = true,
            SourceWidth = 1920, SourceHeight = 1080, DurationToleranceSeconds = 2, DurationTolerancePercent = 1, SourceDurationSeconds = sourceSeconds,
        };

        [Fact]
        public void Faithful_Output_Passes()
        {
            VerificationResult r = OutputVerifier.Compare(Media("hevc", 5400, 2, 1), Media("hevc", 5399, 2, 1), Expectation(5400), DateTime.UtcNow);
            Assert.True(r.Passed);
            Assert.Empty(r.Issues.Where(i => !i.IsWarning));
        }

        [Fact]
        public void Truncated_Output_Fails_On_Duration()
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 3000, 2, 1), Expectation(5400), DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message.Contains("duration", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Wrong_Video_Codec_Fails()
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("h264", 5400, 2, 1), Expectation(5400), DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message.Contains("codec", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Round 2 blocker (anomaly 1): the output probe runs with hardware decoding on, so libhb names the decoder
        /// (h264_amf, hevc_qsv), not the stream. A faithful output must still pass, and a real mismatch must still fail.
        /// </summary>
        [Theory]
        [InlineData("h264_amf")]
        [InlineData("h264_qsv")]
        [InlineData("h264_nvdec")]
        public void Output_Probed_With_A_Hardware_Decoder_Name_Passes(string probedAs)
        {
            VerificationExpectation e = Expectation(5400);
            e.TargetEncoderShortName = "x264";
            VerificationResult r = OutputVerifier.Compare(Media("hevc_amf", 5400, 2, 1), Media(probedAs, 5400, 2, 1), e, DateTime.UtcNow);
            Assert.True(r.Passed);
            Assert.Empty(r.Issues.Where(i => !i.IsWarning));
        }

        [Fact]
        public void Output_Probed_With_A_Hardware_Decoder_Name_Still_Fails_A_Real_Mismatch()
        {
            VerificationExpectation e = Expectation(5400);
            e.TargetEncoderShortName = "x264";
            VerificationResult r = OutputVerifier.Compare(Media("hevc_amf", 5400, 2, 1), Media("hevc_amf", 5400, 2, 1), e, DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message == "Video codec is 'hevc' but the preset targets 'x264'.");   // the stream name, never the decoder's
        }

        [Fact]
        public void Missing_Audio_Or_Subtitle_Tracks_Fail()
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 5400, 1, 1), Expectation(5400), DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message.Contains("audio", StringComparison.OrdinalIgnoreCase));

            VerificationResult r2 = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 5400, 2, 0), Expectation(5400), DateTime.UtcNow);
            Assert.False(r2.Passed);
            Assert.Contains(r2.Issues, i => !i.IsWarning && i.Message.Contains("subtitle", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Extra_Tracks_Are_Warnings_Not_Errors()
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 5400, 3, 2), Expectation(5400), DateTime.UtcNow);
            Assert.True(r.Passed);
            Assert.Contains(r.Issues, i => i.IsWarning);
        }

        [Fact]
        public void Resolution_Change_Fails_Only_When_Not_Expected()
        {
            VerificationExpectation e = Expectation(5400);
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 5400, 2, 1, 1280, 720), e, DateTime.UtcNow);
            Assert.False(r.Passed);

            e.ExpectSameResolution = false;
            VerificationResult r2 = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("hevc", 5400, 2, 1, 1280, 720), e, DateTime.UtcNow);
            Assert.True(r2.Passed);
        }

        [Fact]
        public void Unreadable_Output_Fails()
        {
            VerificationResult r = OutputVerifier.Compare(Media("h264", 5400, 2, 1), null, Expectation(5400), DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message.Contains("could not be read", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Duration_Tolerance_Is_The_Larger_Of_Absolute_And_Percent()
        {
            // 2 hour source: 1% = 72s tolerance beats the 2s absolute tolerance.
            VerificationExpectation e = Expectation(7200);
            Assert.True(OutputVerifier.Compare(Media("h264", 7200, 2, 1), Media("hevc", 7200 - 60, 2, 1), e, DateTime.UtcNow).Passed);
            Assert.False(OutputVerifier.Compare(Media("h264", 7200, 2, 1), Media("hevc", 7200 - 120, 2, 1), e, DateTime.UtcNow).Passed);
        }

        /// <summary>ProbedMedia.Audio / Subtitles have defaults, but JSON (\"Audio\": null) yields null; the verifier must report an issue, not throw.</summary>
        [Fact]
        public void Null_Audio_Or_Subtitle_Lists_Are_Treated_As_Empty()
        {
            VerificationExpectation e = Expectation(5400);
            VerificationResult noAudio = OutputVerifier.Compare(Media("h264", 5400, 2, 1), new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 5400, Width = 1920, Height = 1080, Audio = null, Subtitles = new List<ProbedTrack>() }, e, DateTime.UtcNow);
            Assert.False(noAudio.Passed);
            Assert.Contains(noAudio.Issues, i => !i.IsWarning && i.Message.Contains("Audio tracks: expected 2, output has 0.", StringComparison.Ordinal));

            VerificationResult noSubtitles = OutputVerifier.Compare(Media("h264", 5400, 2, 1), new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 5400, Width = 1920, Height = 1080, Audio = new List<ProbedTrack>(), Subtitles = null }, e, DateTime.UtcNow);
            Assert.False(noSubtitles.Passed);
            Assert.Contains(noSubtitles.Issues, i => !i.IsWarning && i.Message.Contains("Subtitle tracks: expected 1, output has 0.", StringComparison.Ordinal));

            // Nothing expected and nothing probed: a pass, not an exception.
            VerificationExpectation none = new VerificationExpectation { TargetEncoderShortName = "x265", ExpectedAudioTracks = 0, ExpectedSubtitleTracks = 0, ExpectSameResolution = true, SourceWidth = 1920, SourceHeight = 1080, SourceDurationSeconds = 5400 };
            VerificationResult empty = OutputVerifier.Compare(Media("h264", 5400, 0, 0), new ProbedMedia { VideoCodec = "hevc", DurationSeconds = 5400, Width = 1920, Height = 1080, Audio = null, Subtitles = null }, none, DateTime.UtcNow);
            Assert.True(empty.Passed);
            Assert.Empty(empty.Issues);
        }

        /// <summary>
        /// With hardware decoding enabled the GUI scan decodes previews through the hardware decoder, so the probed
        /// codec name is the DECODER's ("h264_amf" for an x264 encode, "hevc_amf" for an x265 one) — end-to-end
        /// round 2 blocker: every encode failed verification with "Video codec is 'h264_amf' but the preset targets
        /// 'x264'". Verification must pass those names against the matching preset.
        /// </summary>
        [Fact]
        public void Hardware_Decoder_Codec_Names_Pass_Against_The_Matching_Preset()
        {
            VerificationResult h264 = OutputVerifier.Compare(Media("h264", 5400, 2, 1), Media("h264_amf", 5399, 2, 1), Expectation(5400, "x264"), DateTime.UtcNow);
            Assert.True(h264.Passed);
            Assert.Empty(h264.Issues.Where(i => !i.IsWarning));

            VerificationResult hevc = OutputVerifier.Compare(Media("hevc", 5400, 2, 1), Media("hevc_amf", 5399, 2, 1), Expectation(5400, "x265"), DateTime.UtcNow);
            Assert.True(hevc.Passed);
            Assert.Empty(hevc.Issues.Where(i => !i.IsWarning));
        }

        /// <summary>A hardware-decoder name of the WRONG family must still fail verification (the fix is not a blanket pass).</summary>
        [Fact]
        public void Hardware_Decoder_Codec_Name_Of_The_Wrong_Family_Still_Fails()
        {
            VerificationResult r = OutputVerifier.Compare(Media("hevc", 5400, 2, 1), Media("hevc_amf", 5399, 2, 1), Expectation(5400, "x264"), DateTime.UtcNow);
            Assert.False(r.Passed);
            Assert.Contains(r.Issues, i => !i.IsWarning && i.Message.Contains("codec", StringComparison.OrdinalIgnoreCase));
        }
    }
}
