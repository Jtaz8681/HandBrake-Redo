// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MediaProber.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Probes a media file through the shared scan service for the Library Monitor.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    using HandBrake.App.Core.Library.Decisions;

    using HandBrakeWPF.Services.Library.Interfaces;
    using HandBrakeWPF.Services.Logging.Interfaces;
    using HandBrakeWPF.Services.Scan.Interfaces;
    using HandBrakeWPF.Services.Scan.Model;

    public sealed class MediaProber : IMediaProber
    {
        /// <summary>IScan is a process-wide singleton: one probe at a time, and never on top of the user's own scan.</summary>
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        private readonly IScan scan;

        private readonly ILog log;

        public MediaProber(IScan scan, ILog log)
        {
            this.scan = scan;
            this.log = log;
        }

        public ProbedMedia Probe(string path, TimeSpan timeout)
        {
            Source source = this.ScanSource(path, timeout);

            // A mapping failure must become "unknown", never an exception out of a scan cycle.
            try
            {
                return this.Map(source != null, source);
            }
            catch (Exception e)
            {
                this.log.LogMessage("Probe map failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// The main title of a file (same title rule as <see cref="Map"/>), or null when it cannot be scanned within
        /// the timeout. Used right before an encode so the job is built from the title the encoder will really use.
        /// </summary>
        public Title ProbeTitle(string path, TimeSpan timeout)
        {
            return MainTitleOf(this.ScanSource(path, timeout));
        }

        /// <summary>Scans one path through the shared <see cref="IScan"/> behind the process-wide gate. Never throws.</summary>
        private Source ScanSource(string path, TimeSpan timeout)
        {
            CancellationTokenSource cts = new CancellationTokenSource();
            Task<Source> work = Task.Run(
                async () =>
                {
                    await Gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        // Yield to a user-initiated scan instead of queueing behind it silently.
                        DateTime giveUp = DateTime.UtcNow + timeout;
                        while (this.scan.IsScanning && DateTime.UtcNow < giveUp)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
                        }

                        if (this.scan.IsScanning)
                        {
                            return null;
                        }

                        TaskCompletionSource<Source> tcs = new TaskCompletionSource<Source>(TaskCreationOptions.RunContinuationsAsynchronously);
                        // The callback runs on the scan thread: a mapping failure must become "unknown", never an unhandled
                        // exception that would take the whole GUI down.
                        // A background scan: no ScanStarted/StatusChanged/Completed (no overlay, no label changes), no
                        // application-log reset, and the GUI's preview instance (the open source) stays untouched. The
                        // callback is always invoked exactly once: (false, null) on cancel, stop or failure.
                        this.scan.Scan(
                            new List<string> { path },
                            0,
                            (ok, source) =>
                            {
                                try
                                {
                                    tcs.TrySetResult(ok ? source : null);
                                }
                                catch (Exception e)
                                {
                                    this.log.LogMessage("Probe callback failed: " + e.Message);
                                    tcs.TrySetResult(null);
                                }
                            },
                            isBackground: true);

                        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, cts.Token)).ConfigureAwait(false);
                        if (completed != tcs.Task)
                        {
                            try { this.scan.Cancel(); } catch (Exception e) { this.log.LogMessage("Probe cancel failed: " + e.Message); }
                            return null;
                        }

                        return await tcs.Task.ConfigureAwait(false);
                    }
                    finally
                    {
                        Gate.Release();
                    }
                },
                cts.Token);

            try
            {
                return work.WaitAsync(timeout.Add(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is AggregateException || e is OperationCanceledException || e is TimeoutException)
            {
                // A probe that could not complete within its budget is simply "unknown".
                return null;
            }
            finally
            {
                cts.Cancel();
                cts.Dispose();
            }
        }

        /// <summary>Public so the mapping can be unit tested without a scan.</summary>
        public ProbedMedia Map(bool ok, Source source)
        {
            Title main = ok ? MainTitleOf(source) : null;
            if (main == null)
            {
                return null;
            }

            ProbedMedia media = new ProbedMedia
            {
                // libhb reports the DECODER's name, not the stream's: with hardware decoding on (the default) the GUI scan
                // yields "hevc_amf" / "h264_qsv" (libhb/scan.c: title->video_codec_name = vid_info.name). The journal and
                // the decision text read "hevc" / "h264", as EthosMediaManagerCLI --scan reports them.
                VideoCodec = VideoCodecFamily.NormalizeSourceCodec(main.VideoCodec),
                DurationSeconds = main.Duration.TotalSeconds,
                Width = main.Resolution?.Width ?? 0,
                Height = main.Resolution?.Height ?? 0,
                TitleCount = source.Titles.Count,
            };

            foreach (Audio audio in main.AudioTracks ?? new List<Audio>())
            {
                media.Audio.Add(new ProbedTrack { Codec = AudioCodecNames.FromHbCodec(audio.Codec), LanguageCode = audio.LanguageCode, ChannelLayout = audio.ChannelLayout });
            }

            foreach (Subtitle subtitle in main.Subtitles ?? new List<Subtitle>())
            {
                media.Subtitles.Add(new ProbedTrack { LanguageCode = subtitle.LanguageCode });
            }

            return media;
        }

        /// <summary>The main title: the one flagged MainTitle, else the longest. Null when the source has no titles.</summary>
        public static Title MainTitleOf(Source source)
        {
            if (source == null || source.Titles == null || source.Titles.Count == 0)
            {
                return null;
            }

            return source.Titles.FirstOrDefault(t => t.MainTitle) ?? source.Titles.OrderByDescending(t => t.Duration).First();
        }
    }
}
