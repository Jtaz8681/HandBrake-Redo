namespace HandBrake.App.Core.Library.Decisions
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    public enum DecisionKind
    {
        Convert,
        Skip,
        Review,
    }

    public sealed class Decision
    {
        public DecisionKind Kind { get; private set; }

        public string Reason { get; private set; }

        public static Decision Convert(string reason) => new Decision { Kind = DecisionKind.Convert, Reason = reason };

        public static Decision Skip(string reason) => new Decision { Kind = DecisionKind.Skip, Reason = reason };

        public static Decision Review(string reason) => new Decision { Kind = DecisionKind.Review, Reason = reason };
    }

    public static class DecisionEngine
    {
        /// <param name="targetEncoderShortName">Video encoder short name from the preset (e.g. "x265").</param>
        /// <param name="targetContainerExtension">Output container extension from the preset (mkv / mp4 / webm).</param>
        public static Decision Evaluate(LibraryDefinition definition, ScannedFile file, ProbedMedia probe, string targetEncoderShortName, string targetContainerExtension)
        {
            if (probe == null || !probe.HasVideo)
            {
                return Decision.Review("No video stream could be read; the file may be corrupt, still being written, or unsupported.");
            }

            if (probe.TitleCount > 1)
            {
                return Decision.Review(string.Format("Source contains {0} titles; automatic title selection is not safe.", probe.TitleCount));
            }

            string targetFamily = VideoCodecFamily.GetFamilyForEncoder(targetEncoderShortName) ?? targetEncoderShortName;
            string sourceExtension = (Path.GetExtension(file.Path) ?? string.Empty).TrimStart('.');
            bool containerOk = string.Equals(sourceExtension, targetContainerExtension, StringComparison.OrdinalIgnoreCase);
            bool videoOk = VideoCodecFamily.IsCompliant(probe.VideoCodec, targetEncoderShortName);

            // FIX(wave-2 review): a probe deserialised from JSON ("Audio": null) yields null; no list means no tracks.
            List<ProbedTrack> audio = probe.Audio ?? new List<ProbedTrack>();
            bool audioOk = AudioIsCompliant(definition, audio);

            if (definition.SkipIfAlreadyCompliant && containerOk && videoOk && audioOk)
            {
                return Decision.Skip(string.Format("Already {0}/{1}", targetContainerExtension, targetFamily));
            }

            List<string> why = new List<string>();
            if (!videoOk)
            {
                why.Add(string.Format("video {0} -> {1}", VideoCodecFamily.NormalizeSourceCodec(probe.VideoCodec) ?? "unknown", targetFamily));
            }

            if (!containerOk)
            {
                why.Add(string.Format("container {0} -> {1}", sourceExtension, targetContainerExtension));
            }

            if (!audioOk)
            {
                why.Add(string.Format("audio {0} -> allowed: {1}", string.Join(",", audio.Select(a => a.Codec)), string.Join(",", definition.CompliantAudioCodecs)));
            }

            if (why.Count == 0)
            {
                // Only reachable with "Skip already compliant files" off and nothing to change: the re-encode is the
                // user's explicit request. Never a bare "Will convert: " with an empty reason (round 2, anomaly 6).
                why.Add("re-encode requested (skip-compliant is off)");
            }

            return Decision.Convert(string.Join("; ", why));
        }

        private static bool AudioIsCompliant(LibraryDefinition definition, List<ProbedTrack> audio)
        {
            if (definition.CompliantAudioCodecs == null || definition.CompliantAudioCodecs.Count == 0)
            {
                return true;
            }

            HashSet<string> allowed = new HashSet<string>(definition.CompliantAudioCodecs.Select(c => (c ?? string.Empty).Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
            return audio.All(a => !string.IsNullOrEmpty(a.Codec) && allowed.Contains(a.Codec.ToLowerInvariant()));
        }
    }
}
