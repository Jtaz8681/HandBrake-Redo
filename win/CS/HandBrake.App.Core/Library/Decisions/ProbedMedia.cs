namespace HandBrake.App.Core.Library.Decisions
{
    using System.Collections.Generic;

    public sealed class ProbedTrack
    {
        public string Codec { get; set; }

        public string LanguageCode { get; set; }

        public string ChannelLayout { get; set; }
    }

    /// <summary>Facts about a media file as reported by libhb's scan (hb_get_title_set_json).</summary>
    public sealed class ProbedMedia
    {
        public string VideoCodec { get; set; }

        public double DurationSeconds { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public int TitleCount { get; set; }

        public List<ProbedTrack> Audio { get; set; } = new List<ProbedTrack>();

        public List<ProbedTrack> Subtitles { get; set; } = new List<ProbedTrack>();

        public bool HasVideo => !string.IsNullOrEmpty(this.VideoCodec);
    }
}
