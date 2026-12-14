namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.Interop.Interop.HbLib;
    using HandBrakeWPF.Services.Library;
    using HandBrakeWPF.Services.Scan.Interfaces;
    using HandBrakeWPF.Services.Scan.Model;

    using Xunit;

    public class MediaProberTests
    {
        private sealed class FakeScan : IScan
        {
            public Action<bool, Source> ReplyWith { get; set; }

            public bool Cancelled { get; private set; }

            /// <summary>The isBackground flag of the last Scan call (null when Scan was never called).</summary>
            public bool? LastIsBackground { get; private set; }

            /// <summary>False to answer like a cancelled/stopped LibScan background scan: (false, null).</summary>
            public bool ReplyOk { get; set; } = true;

            public event EventHandler ScanStarted;
            public event ScanCompletedStatus ScanCompleted;
            public event ScanProgressStatus ScanStatusChanged;
            public bool IsScanning => false;

            public void Scan(List<string> sourcePath, int title, Action<bool, Source> postAction)
            {
                this.Scan(sourcePath, title, postAction, false);
            }

            public void Scan(List<string> sourcePath, int title, Action<bool, Source> postAction, bool isBackground)
            {
                this.LastIsBackground = isBackground;
                if (this.ReplyWith == null)
                {
                    return; // never answers: used for the timeout test
                }

                Source source = new Source();
                this.ReplyWith(true, source);
                postAction(this.ReplyOk, this.ReplyOk ? source : null);
            }

            public void Cancel() => this.Cancelled = true;
            public void Stop() { }
            public System.Windows.Media.Imaging.BitmapImage GetPreview(HandBrakeWPF.Services.Encode.Model.EncodeTask task, int preview, bool showCropBoundaries) => null;
            public System.Windows.Media.Imaging.BitmapImage GetCoverArt(HandBrake.Interop.Interop.Json.Shared.CoverArt artwork, int title) => null;
            public void Dispose() { }
        }

        private static Title Title(string codec, double seconds, params int[] audioCodecs)
        {
            Title t = new Title { SourcePath = @"Z:\L\M.mkv", TitleNumber = 1, VideoCodec = codec, Duration = TimeSpan.FromSeconds(seconds), MainTitle = true };
            t.Resolution = new HandBrakeWPF.Model.Picture.Size(1920, 1080);
            foreach (int codecId in audioCodecs)
            {
                t.AudioTracks.Add(new Audio { TrackNumber = t.AudioTracks.Count + 1, Codec = codecId, LanguageCode = "eng", ChannelLayout = "5.1" });
            }

            return t;
        }

        [Fact]
        public void Maps_Main_Title_To_ProbedMedia()
        {
            FakeScan scan = new FakeScan();
            scan.ReplyWith = (ok, source) => { source.Titles.Add(Title("hevc", 5400, (int)NativeConstants.HB_ACODEC_FFAAC, (int)NativeConstants.HB_ACODEC_AC3)); };
            MediaProber prober = new MediaProber(scan, new NullLog());

            ProbedMedia media = prober.Probe(@"Z:\L\M.mkv", TimeSpan.FromSeconds(10));

            Assert.NotNull(media);
            Assert.Equal("hevc", media.VideoCodec);
            Assert.Equal(5400, media.DurationSeconds);
            Assert.Equal(2, media.Audio.Count);
            Assert.Equal("aac", media.Audio[0].Codec);
            Assert.Equal("ac3", media.Audio[1].Codec);
            Assert.Equal(1, media.TitleCount);
        }

        [Fact]
        public void Failed_Scan_Returns_Null()
        {
            FakeScan scan = new FakeScan();
            scan.ReplyWith = (ok, source) => { };
            MediaProber prober = new MediaProber(scan, new NullLog());
            // FakeScan invokes postAction(true, empty) for a "failed" scan in real LibScan (ok=false); emulate directly:
            ProbedMedia media = null;
            scan.Scan(new List<string> { @"Z:\L\M.mkv" }, 0, (ok, source) => media = prober.Map(ok, source));
            Assert.Null(media);
            Assert.False(scan.LastIsBackground); // the 3-argument overload stays a user (GUI) scan
        }

        /// <summary>
        /// Round 2 blocker: with hardware decoding on (the default) libhb's scan names the DECODER (hevc_amf, h264_qsv),
        /// not the stream. The probe stores the stream name so the journal and the decision text read "hevc".
        /// </summary>
        [Theory]
        [InlineData("hevc_amf", "hevc")]
        [InlineData("h264_qsv", "h264")]
        [InlineData("hevc", "hevc")]
        [InlineData("H.265", "h265")]
        public void Map_Stores_The_Stream_Codec_Not_The_Hardware_Decoder_Name(string scannedAs, string expected)
        {
            FakeScan scan = new FakeScan();
            scan.ReplyWith = (ok, source) => { source.Titles.Add(Title(scannedAs, 5400)); };
            MediaProber prober = new MediaProber(scan, new NullLog());

            ProbedMedia media = prober.Probe(@"Z:\L\M.mkv", TimeSpan.FromSeconds(10));

            Assert.NotNull(media);
            Assert.Equal(expected, media.VideoCodec);
            Assert.True(media.HasVideo);
        }

        [Fact]
        public void Timeout_Returns_Null_And_Cancels_Scan()
        {
            FakeScan scan = new FakeScan(); // never answers
            MediaProber prober = new MediaProber(scan, new NullLog());
            ProbedMedia media = prober.Probe(@"Z:\L\M.mkv", TimeSpan.FromSeconds(1));
            Assert.Null(media);
            Assert.True(scan.Cancelled);
        }

        /// <summary>
        /// A probe must never be visible in the GUI: it runs as a background scan (no overlay, no status labels, no
        /// activity-log reset, the open source's preview instance untouched).
        /// </summary>
        [Fact]
        public void Probes_Run_As_Background_Scans()
        {
            FakeScan scan = new FakeScan();
            scan.ReplyWith = (ok, source) => { source.Titles.Add(Title("hevc", 5400)); };
            MediaProber prober = new MediaProber(scan, new NullLog());

            prober.Probe(@"Z:\L\M.mkv", TimeSpan.FromSeconds(10));
            Assert.True(scan.LastIsBackground);

            prober.ProbeTitle(@"Z:\L\M.mkv", TimeSpan.FromSeconds(10));
            Assert.True(scan.LastIsBackground);
        }

        /// <summary>LibScan completes a cancelled/stopped background scan with (false, null): the probe answers "unknown".</summary>
        [Fact]
        public void Cancelled_Background_Scan_Is_Unknown()
        {
            FakeScan scan = new FakeScan { ReplyOk = false };
            scan.ReplyWith = (ok, source) => { source.Titles.Add(Title("hevc", 5400)); };
            MediaProber prober = new MediaProber(scan, new NullLog());

            Assert.Null(prober.Probe(@"Z:\L\M.mkv", TimeSpan.FromSeconds(10)));
            Assert.True(scan.LastIsBackground);
        }
    }
}
