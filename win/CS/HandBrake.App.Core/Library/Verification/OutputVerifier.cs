namespace HandBrake.App.Core.Library.Verification
{
    using System;
    using System.Collections.Generic;

    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.App.Core.Library.Journal;

    public sealed class VerificationExpectation
    {
        public string TargetEncoderShortName { get; set; }

        public int ExpectedAudioTracks { get; set; }

        public int ExpectedSubtitleTracks { get; set; }

        /// <summary>True when the preset neither crops/rescales nor rotates, so the output resolution must equal the source.</summary>
        public bool ExpectSameResolution { get; set; }

        public int SourceWidth { get; set; }

        public int SourceHeight { get; set; }

        public double SourceDurationSeconds { get; set; }

        public double DurationToleranceSeconds { get; set; } = 2;

        public double DurationTolerancePercent { get; set; } = 1;
    }

    public static class OutputVerifier
    {
        public static VerificationResult Compare(ProbedMedia source, ProbedMedia output, VerificationExpectation expected, DateTime nowUtc)
        {
            VerificationResult result = new VerificationResult { VerifiedUtc = nowUtc, SourceDurationSeconds = expected.SourceDurationSeconds };
            if (output == null || !output.HasVideo)
            {
                result.Issues.Add(new VerificationIssue { Message = "The encoded output could not be read back (no video stream)." });
                result.Passed = false;
                return result;
            }

            result.OutputDurationSeconds = output.DurationSeconds;

            if (!VideoCodecFamily.IsCompliant(output.VideoCodec, expected.TargetEncoderShortName))
            {
                result.Issues.Add(new VerificationIssue
                {
                    Message = string.Format("Video codec is '{0}' but the preset targets '{1}'.", output.VideoCodec, expected.TargetEncoderShortName),
                });
            }

            double tolerance = Math.Max(expected.DurationToleranceSeconds, expected.SourceDurationSeconds * expected.DurationTolerancePercent / 100.0);
            double delta = Math.Abs(output.DurationSeconds - expected.SourceDurationSeconds);
            if (delta > tolerance)
            {
                result.Issues.Add(new VerificationIssue
                {
                    Message = string.Format("Duration differs by {0:F1}s (source {1:F1}s, output {2:F1}s; allowed {3:F1}s). The output may be truncated.",
                        delta, expected.SourceDurationSeconds, output.DurationSeconds, tolerance),
                });
            }

            if (output.Audio.Count < expected.ExpectedAudioTracks)
            {
                result.Issues.Add(new VerificationIssue { Message = string.Format("Audio tracks: expected {0}, output has {1}.", expected.ExpectedAudioTracks, output.Audio.Count) });
            }
            else if (output.Audio.Count > expected.ExpectedAudioTracks)
            {
                result.Issues.Add(new VerificationIssue { IsWarning = true, Message = string.Format("Audio tracks: expected {0}, output has {1} (extra).", expected.ExpectedAudioTracks, output.Audio.Count) });
            }

            if (output.Subtitles.Count < expected.ExpectedSubtitleTracks)
            {
                result.Issues.Add(new VerificationIssue { Message = string.Format("Subtitle tracks: expected {0}, output has {1}.", expected.ExpectedSubtitleTracks, output.Subtitles.Count) });
            }
            else if (output.Subtitles.Count > expected.ExpectedSubtitleTracks)
            {
                result.Issues.Add(new VerificationIssue { IsWarning = true, Message = string.Format("Subtitle tracks: expected {0}, output has {1} (extra).", expected.ExpectedSubtitleTracks, output.Subtitles.Count) });
            }

            if (expected.ExpectSameResolution && (output.Width != expected.SourceWidth || output.Height != expected.SourceHeight))
            {
                result.Issues.Add(new VerificationIssue
                {
                    Message = string.Format("Resolution changed from {0}x{1} to {2}x{3} although the preset does not resize.", expected.SourceWidth, expected.SourceHeight, output.Width, output.Height),
                });
            }

            result.Passed = !result.Issues.Exists(i => !i.IsWarning);
            return result;
        }
    }
}
