namespace HandBrakeWPF.Services.Library
{
    using HandBrake.Interop.Interop.HbLib;

    /// <summary>Maps libhb audio codec bitmasks (Title.AudioTracks[].Codec) to the short names users configure.</summary>
    public static class AudioCodecNames
    {
        /// <summary>libhb reports linear PCM as FFPCM16 / FFPCM24 (and the passthru PCM bit); all are "lpcm".</summary>
        private const int LpcmMask = (int)(NativeConstants.HB_ACODEC_FFPCM16 | NativeConstants.HB_ACODEC_FFPCM24 | NativeConstants.HB_ACODEC_PCM);

        public static string FromHbCodec(int codec)
        {
            if ((codec & NativeConstants.HB_ACODEC_FFTRUEHD) != 0) return "truehd";
            if ((codec & NativeConstants.HB_ACODEC_DCA_HD) != 0) return "dtshd";
            if ((codec & NativeConstants.HB_ACODEC_DCA) != 0) return "dts";
            if ((codec & NativeConstants.HB_ACODEC_FFEAC3) != 0) return "eac3";
            if ((codec & NativeConstants.HB_ACODEC_AC3) != 0) return "ac3";
            if ((codec & NativeConstants.HB_ACODEC_FFAAC) != 0) return "aac";
            if ((codec & NativeConstants.HB_ACODEC_MP3) != 0) return "mp3";
            if ((codec & NativeConstants.HB_ACODEC_MP2) != 0) return "mp2";
            if ((codec & NativeConstants.HB_ACODEC_FFFLAC) != 0) return "flac";
            if ((codec & NativeConstants.HB_ACODEC_OPUS) != 0) return "opus";
            if ((codec & NativeConstants.HB_ACODEC_VORBIS) != 0) return "vorbis";
            if ((codec & LpcmMask) != 0) return "lpcm";
            return null;
        }
    }
}
