namespace HandBrake.App.Core.Library.Decisions
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Maps HandBrake video encoder short names and libhb source codec names onto one family name
    /// (h264, hevc, av1, ...) so "is this file already in the target format?" can be answered.
    /// Anything unknown maps to null and is therefore never treated as compliant (it gets converted).
    /// </summary>
    public static class VideoCodecFamily
    {
        private static readonly Dictionary<string, string> EncoderFamilies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "x264", "h264" }, { "x264_10bit", "h264" }, { "qsv_h264", "h264" }, { "vce_h264", "h264" }, { "nvenc_h264", "h264" }, { "mf_h264", "h264" }, { "h264_vt", "h264" },
            { "x265", "hevc" }, { "x265_10bit", "hevc" }, { "qsv_h265", "hevc" }, { "qsv_h265_10bit", "hevc" }, { "vce_h265", "hevc" }, { "vce_h265_10bit", "hevc" },
            { "nvenc_h265", "hevc" }, { "nvenc_h265_10bit", "hevc" }, { "mf_h265", "hevc" }, { "h265_vt", "hevc" },
            { "svt_av1", "av1" }, { "svt_av1_10bit", "av1" }, { "qsv_av1", "av1" }, { "qsv_av1_10bit", "av1" }, { "vce_av1", "av1" }, { "vce_av1_10bit", "av1" },
            { "nvenc_av1", "av1" }, { "nvenc_av1_10bit", "av1" }, { "mf_av1", "av1" },
            { "prores", "prores" }, { "ffv1", "ffv1" }, { "mpeg4", "mpeg4" }, { "ffmpeg4", "mpeg4" }, { "mpeg2", "mpeg2" }, { "ffmpeg2", "mpeg2" },
            { "theora", "theora" }, { "vp8", "vp8" }, { "vp9", "vp9" },
        };

        public static string GetFamilyForEncoder(string encoderShortName)
        {
            if (string.IsNullOrWhiteSpace(encoderShortName))
            {
                return null;
            }

            return EncoderFamilies.TryGetValue(encoderShortName.Trim(), out string family) ? family : null;
        }

        public static string GetFamilyForSourceCodec(string sourceCodecName)
        {
            if (string.IsNullOrWhiteSpace(sourceCodecName))
            {
                return null;
            }

            string normalized = Normalize(sourceCodecName);
            switch (normalized)
            {
                case "h265":
                    return "hevc";
                case "mpeg2video":
                    return "mpeg2";
                case "avc":
                case "avc1":
                    return "h264";
                default:
                    return normalized;
            }
        }

        public static bool IsCompliant(string sourceCodecName, string encoderShortName)
        {
            string source = GetFamilyForSourceCodec(sourceCodecName);
            string target = GetFamilyForEncoder(encoderShortName);
            return source != null && target != null && string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string value)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (char c in value.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }
    }
}
