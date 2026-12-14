namespace HandBrake.Wpf.Tests.Library
{
    using HandBrake.Interop.Interop.HbLib;
    using HandBrakeWPF.Services.Library;

    using Xunit;

    public class AudioCodecNamesTests
    {
        [Theory]
        [InlineData(NativeConstants.HB_ACODEC_FFALAC, "alac")]
        [InlineData(NativeConstants.HB_ACODEC_FFALAC24, "alac")]
        [InlineData(NativeConstants.HB_ACODEC_ALAC_PASS, "alac")]
        [InlineData(NativeConstants.HB_ACODEC_FFTRUEHD, "truehd")]
        [InlineData(NativeConstants.HB_ACODEC_TRUEHD_PASS, "truehd")]
        [InlineData(NativeConstants.HB_ACODEC_DCA_HD, "dtshd")]
        [InlineData(NativeConstants.HB_ACODEC_DCA, "dts")]
        [InlineData(NativeConstants.HB_ACODEC_FFEAC3, "eac3")]
        [InlineData(NativeConstants.HB_ACODEC_AC3, "ac3")]
        [InlineData(NativeConstants.HB_ACODEC_FFAAC, "aac")]
        [InlineData(NativeConstants.HB_ACODEC_AAC_PASS, "aac")]
        [InlineData(NativeConstants.HB_ACODEC_MP3, "mp3")]
        [InlineData(NativeConstants.HB_ACODEC_MP2, "mp2")]
        [InlineData(NativeConstants.HB_ACODEC_FFFLAC, "flac")]
        [InlineData(NativeConstants.HB_ACODEC_FLAC_PASS, "flac")]
        [InlineData(NativeConstants.HB_ACODEC_OPUS, "opus")]
        [InlineData(NativeConstants.HB_ACODEC_VORBIS, "vorbis")]
        [InlineData(NativeConstants.HB_ACODEC_FFPCM16, "lpcm")]
        [InlineData(NativeConstants.HB_ACODEC_FFPCM24, "lpcm")]
        [InlineData(NativeConstants.HB_ACODEC_PCM, "lpcm")]
        public void Maps_Libhb_Codec_Bits_To_Config_Names(uint codec, string expected)
        {
            Assert.Equal(expected, AudioCodecNames.FromHbCodec((int)codec));
        }

        [Fact]
        public void Unknown_Codec_Is_Null()
        {
            Assert.Null(AudioCodecNames.FromHbCodec(0));
        }
    }
}
