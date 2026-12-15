namespace HandBrake.Tests.Library
{
    using HandBrake.App.Core.Library.Decisions;

    using Xunit;

    /// <summary>
    /// <see cref="VideoCodecFamily.NormalizeSourceCodec"/>: the one normaliser behind GetFamilyForSourceCodec,
    /// IsCompliant, MediaProber.Map (the journal's VideoCodec) and the verifier's message. A hardware-decoded scan
    /// (the app default) reports the DECODER's FFmpeg name (hevc_amf, h264_qsv: libhb/scan.c title->video_codec_name =
    /// vid_info.name); the stream name EthosMediaManagerCLI --scan reports must come out.
    /// </summary>
    public class VideoCodecFamilyNormalizationTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Missing_Source_Codec_Is_Unknown(string source)
        {
            Assert.Null(VideoCodecFamily.NormalizeSourceCodec(source));
            Assert.Null(VideoCodecFamily.GetFamilyForSourceCodec(source));
            Assert.False(VideoCodecFamily.IsCompliant(source, "x264"));
        }

        [Theory]
        [InlineData("hevc_amf", "hevc")]
        [InlineData("h264_amf", "h264")]
        [InlineData("av1_amf", "av1")]
        [InlineData("hevc_qsv", "hevc")]
        [InlineData("h264_qsv", "h264")]
        [InlineData("mpeg2_qsv", "mpeg2")]
        [InlineData("h264_mf", "h264")]
        [InlineData("hevc_nvdec", "hevc")]
        [InlineData("h264_cuvid", "h264")]
        [InlineData("hevc_d3d11va", "hevc")]
        [InlineData("h264_dxva2", "h264")]
        [InlineData("hevc_vaapi", "hevc")]
        [InlineData("hevc_vt", "hevc")]
        [InlineData("h264_videotoolbox", "h264")]
        [InlineData("HEVC_AMF", "hevc")]        // case and surrounding whitespace never matter
        [InlineData(" h264_qsv ", "h264")]
        [InlineData("hevc", "hevc")]             // the software names come out unchanged
        [InlineData("h264", "h264")]
        [InlineData("H.265", "h265")]            // the stream name as libhb reports it, not the family alias
        [InlineData("AVC", "avc")]
        [InlineData("h264_amf2", "h264_amf2")]   // not a known suffix: unchanged, so never mistaken for a known codec
        [InlineData("h264_futurehw", "h264_futurehw")]
        public void NormalizeSourceCodec_Returns_The_Stream_Codec_Name(string source, string expected)
        {
            Assert.Equal(expected, VideoCodecFamily.NormalizeSourceCodec(source));
        }

        [Theory]
        [InlineData("h264_amf2")]
        [InlineData("h264_futurehw")]
        [InlineData("hevc_xyz")]
        public void Unknown_Names_Stay_Non_Compliant(string source)
        {
            Assert.Null(VideoCodecFamily.GetFamilyForEncoder(source));
            Assert.False(VideoCodecFamily.IsCompliant(source, "x264"));
            Assert.NotEqual("h264", VideoCodecFamily.GetFamilyForSourceCodec(source));
        }

        [Theory]
        [InlineData("hevc_amf", "x265", true)]
        [InlineData("h264_amf", "x264", true)]
        [InlineData("h264_amf", "x265", false)]
        [InlineData("hevc_qsv", "qsv_h265", true)]
        [InlineData("h264_qsv", "nvenc_h264", true)]
        [InlineData("av1_amf", "svt_av1", true)]
        [InlineData("hevc_nvdec", "nvenc_h265", true)]
        [InlineData("h264_amf", "x265_12bit", false)]   // unknown encoder stays never-compliant
        [InlineData("hevc_amf", "some_future_encoder", false)]
        public void IsCompliant_Treats_A_Hardware_Decoded_Source_As_Its_Stream_Codec(string source, string encoder, bool compliant)
        {
            Assert.Equal(compliant, VideoCodecFamily.IsCompliant(source, encoder));
        }

        /// <summary>A known suffix is stripped once: the result must itself be a stream name, never an empty string.</summary>
        [Theory]
        [InlineData("_amf")]
        [InlineData("_qsv")]
        [InlineData("amf")]
        public void A_Bare_Suffix_Is_Not_A_Codec_Name(string source)
        {
            string normalised = VideoCodecFamily.NormalizeSourceCodec(source);
            Assert.NotEqual(string.Empty, normalised);
            Assert.False(VideoCodecFamily.IsCompliant(source, "x264"));
        }
    }
}
