namespace HandBrake.Tests.Library
{
    using System;

    using HandBrake.App.Core.Library.Decisions;

    using Xunit;

    /// <summary>
    /// libhb names a title after the DECODER it used for the preview decode (libhb/scan.c sets
    /// title->video_codec_name = vid_info.name), so with hardware decoding enabled — the app default, with
    /// EnableAmfDecSupport / EnableNvDecSupport on — the source codec arrives as "h264_amf", "hevc_qsv" or
    /// "h264_cuvid": the decoder's FFmpeg name, not the stream codec. A software scan (EthosMediaManagerCLI --scan) reports
    /// "h264"/"hevc" for the same files. The family of a hardware-decoder name must therefore be the family of the
    /// plain stream codec — otherwise every file is "would convert" and every verification fails with
    /// "Video codec is 'h264_amf' but the preset targets 'x264'" (end-to-end round 2, blocker).
    /// </summary>
    public class VideoCodecFamilyTests
    {
        [Theory]
        [InlineData("h264_amf", "h264")]
        [InlineData("hevc_amf", "hevc")]
        [InlineData("h264_cuvid", "h264")]
        [InlineData("hevc_cuvid", "hevc")]
        [InlineData("h264_nvdec", "h264")]
        [InlineData("hevc_nvdec", "hevc")]
        [InlineData("h264_qsv", "h264")]
        [InlineData("hevc_qsv", "hevc")]
        [InlineData("h264_d3d11va", "h264")]
        [InlineData("hevc_d3d11va", "hevc")]
        [InlineData("h264_mf", "h264")]
        [InlineData("hevc_mf", "hevc")]
        [InlineData("h264_vaapi", "h264")]
        [InlineData("hevc_vaapi", "hevc")]
        [InlineData("h264_vt", "h264")]
        [InlineData("hevc_vt", "hevc")]
        [InlineData("av1_qsv", "av1")]
        [InlineData("H264_AMF", "h264")]                 // case-insensitive, like the rest of the mapping
        [InlineData(" hevc_amf ", "hevc")]               // whitespace around the name is tolerated
        public void Hardware_Decoder_Names_Map_To_The_Stream_Codec_Family(string sourceCodec, string family)
        {
            Assert.Equal(family, VideoCodecFamily.GetFamilyForSourceCodec(sourceCodec));
        }

        /// <summary>Regression pins: a software scan's names must keep mapping exactly as before the fix.</summary>
        [Theory]
        [InlineData("h264", "h264")]
        [InlineData("hevc", "hevc")]
        [InlineData("h265", "hevc")]
        [InlineData("avc", "h264")]
        [InlineData("avc1", "h264")]
        [InlineData("mpeg2", "mpeg2")]
        [InlineData("mpeg2video", "mpeg2")]
        [InlineData("mpeg4", "mpeg4")]
        [InlineData("av1", "av1")]
        [InlineData("av01", "av01")]                     // deliberately NOT the av1 family: unknown names stay non-compliant
        [InlineData("vp9", "vp9")]
        [InlineData("vp8", "vp8")]
        [InlineData("theora", "theora")]
        public void Software_Scan_Names_Map_As_Before(string sourceCodec, string family)
        {
            Assert.Equal(family, VideoCodecFamily.GetFamilyForSourceCodec(sourceCodec));
        }

        [Theory]
        [InlineData("h264_amf", "x264", true)]
        [InlineData("h264_amf", "x265", false)]
        [InlineData("hevc_amf", "x265", true)]
        [InlineData("hevc_amf", "x264", false)]
        [InlineData("h264_cuvid", "x264", true)]
        [InlineData("hevc_cuvid", "x265_10bit", true)]
        [InlineData("hevc_nvdec", "nvenc_h265", true)]
        [InlineData("h264_qsv", "qsv_h264", true)]
        [InlineData("hevc_qsv", "vce_h265", true)]
        public void Hardware_Decoder_Names_Are_Compliant_Only_With_The_Matching_Family(string sourceCodec, string encoder, bool compliant)
        {
            Assert.Equal(compliant, VideoCodecFamily.IsCompliant(sourceCodec, encoder));
        }

        /// <summary>
        /// Regression pins: the plain software names decide exactly as before (an unchanged h264/hevc decision for
        /// an unchanged software scan is the core constraint of the fix).
        /// </summary>
        [Theory]
        [InlineData("h264", "x264", true)]
        [InlineData("h264", "x265", false)]
        [InlineData("hevc", "x265", true)]
        [InlineData("hevc", "x264", false)]
        [InlineData("mpeg2", "mpeg2", true)]
        [InlineData("av1", "svt_av1", true)]
        [InlineData("vp9", "x264", false)]
        public void Software_Scan_Names_Are_Compliant_As_Before(string sourceCodec, string encoder, bool compliant)
        {
            Assert.Equal(compliant, VideoCodecFamily.IsCompliant(sourceCodec, encoder));
        }

        /// <summary>Only the decoder suffixes seen in the wild are stripped; an unknown name stays non-compliant.</summary>
        [Fact]
        public void Unknown_Names_Stay_Non_Compliant()
        {
            Assert.Equal("h264_futurehw", VideoCodecFamily.GetFamilyForSourceCodec("h264_futurehw"));
            Assert.False(VideoCodecFamily.IsCompliant("h264_futurehw", "x264"));
        }
    }
}
