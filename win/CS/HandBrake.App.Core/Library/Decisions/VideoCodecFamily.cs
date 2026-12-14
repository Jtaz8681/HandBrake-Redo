namespace HandBrake.App.Core.Library.Decisions
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Maps HandBrake video encoder short names and libhb source codec names onto one family name
    /// (h264, hevc, av1, ...) so "is this file already in the target format?" can be answered.
    /// Anything unknown maps to null and is therefore never treated as compliant (it gets converted).
    /// A source name may carry a hardware decoder suffix (hevc_amf, h264_qsv: see <see cref="NormalizeSourceCodec"/>);
    /// it is the same codec family as the stream it decodes.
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

        /// <summary>
        /// Suffixes libhb's scan puts on <c>title->video_codec_name</c> when the GUI decodes the previews with a hardware
        /// decoder: libhb stores the DECODER's FFmpeg name (<c>libhb/scan.c</c>: <c>title->video_codec_name = vid_info.name</c>,
        /// <c>libhb/decavcodec.c</c>: <c>info->name = pv->context->codec->name</c>), not the stream's codec. HandBrake's
        /// own decoders are the AMF one (<c>libhb/vce_common.c</c> vce_decode_get_codec_name: h264_amf, hevc_amf, av1_amf,
        /// vp9_amf) and the QSV one (<c>libhb/qsv_common.c</c> hb_qsv_decode_get_codec_name: h264_qsv, hevc_qsv, mpeg2_qsv,
        /// av1_qsv, vvc_qsv); NVDEC, VideoToolbox and the D3D11 (MF) paths use the plain software decoder name with an
        /// hwaccel (the MF codecs are named h264_mf / hevc_mf / av1_mf on the encoder side, so the suffix is listed too).
        /// The remaining entries are FFmpeg hardware decoder names a libhb build may resolve to, so the
        /// normaliser does not depend on which decoders this particular build ships.
        /// </summary>
        private static readonly string[] DecoderSuffixes =
        {
            "_amf", "_qsv", "_mf",
            "_nvdec", "_cuvid", "_d3d11va", "_d3d11va2", "_dxva2", "_vaapi", "_videotoolbox", "_vt", "_vdpau",
            "_mmal", "_rkmpp", "_mediacodec", "_v4l2m2m", "_crystalhd",
        };

        /// <summary>
        /// The source codec name as libhb's scan reports it for a software decode: trimmed, lower case, without a
        /// hardware decoder suffix (<c>hevc_amf</c> -> <c>hevc</c>) and without punctuation (<c>H.265</c> -> <c>h265</c>;
        /// underscores stay, they are part of FFmpeg's names). An unknown suffix is kept (<c>h264_futurehw</c> stays
        /// <c>h264_futurehw</c>), so an unknown name is never mistaken for a known codec. Null for null, empty or
        /// whitespace input.
        /// </summary>
        public static string NormalizeSourceCodec(string sourceCodecName)
        {
            if (string.IsNullOrWhiteSpace(sourceCodecName))
            {
                return null;
            }

            string name = sourceCodecName.Trim().ToLowerInvariant();
            foreach (string suffix in DecoderSuffixes)
            {
                if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    name = name.Substring(0, name.Length - suffix.Length);
                    break;
                }
            }

            return StripPunctuation(name);
        }

        public static string GetFamilyForSourceCodec(string sourceCodecName)
        {
            string normalized = NormalizeSourceCodec(sourceCodecName);
            if (normalized == null)
            {
                return null;
            }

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

        /// <summary>Letters, digits and underscores; a family name never contains anything else.</summary>
        private static string StripPunctuation(string value)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (char c in value)
            {
                if (char.IsLetterOrDigit(c) || c == '_')
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }
    }
}
