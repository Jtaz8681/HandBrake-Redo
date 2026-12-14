// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryEncodeTaskBuilder.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Builds the EncodeTask the Library Monitor queues for a file, plus the verification expectations derived from it.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System;
    using System.Collections.ObjectModel;
    using System.Linq;

    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Model.Filters;
    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.Interfaces;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Encode.Model.Models;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Services.Scan.Model;

    public sealed class BuiltEncodeTask
    {
        public EncodeTask Task { get; set; }

        public string ContainerExtension { get; set; }

        public string VideoEncoderShortName { get; set; }

        public int ExpectedAudioTracks { get; set; }

        public int ExpectedSubtitleTracks { get; set; }

        public bool ExpectSameResolution { get; set; }
    }

    public sealed class LibraryEncodeTaskBuilder
    {
        private readonly ITrackSelectionService trackSelection;

        public LibraryEncodeTaskBuilder(ITrackSelectionService trackSelection)
        {
            this.trackSelection = trackSelection;
        }

        public BuiltEncodeTask Build(LibraryDefinition definition, Preset preset, Title title, string tempOutputPath)
        {
            EncodeTask task = new EncodeTask(preset.Task);
            task.Source = title.SourcePath;
            task.Title = title.TitleNumber;
            task.Destination = tempOutputPath;
            task.PointToPointMode = PointToPointMode.Chapters;
            task.StartPoint = 1;
            task.EndPoint = Math.Max(1, title.Chapters?.Count ?? 0);
            task.KeepDuplicateTitles = title.KeepDuplicateTitles;

            // The preset template only carries the limits (MaxWidth/MaxHeight, crop mode, anamorphic mode). Width, Height, PAR and
            // the crop values are per-title values the GUI's Picture tab resolves when a source is set; do the same here, through
            // the shared resolver. Without it the job goes out as width=:height=: PAR 0:0, libhb drops the Crop-and-Scale filter
            // and the worker dies with -12 (Part E, S14).
            PictureGeometryResolver.ResolveForTitle(task, title);

            // Fresh collections: never share track lists with the preset template.
            task.AudioTracks = new ObservableCollection<AudioTrack>(task.AudioTracks ?? new ObservableCollection<AudioTrack>());
            task.SubtitleTracks = new ObservableCollection<SubtitleTrack>(task.SubtitleTracks ?? new ObservableCollection<SubtitleTrack>());

            this.trackSelection.SetupAudioTracks(task, title.AudioTracks, preset.AudioTrackBehaviours, task.OutputFormat);
            this.trackSelection.SetupSubtitleTracks(task, title.Subtitles, preset.SubtitleTrackBehaviours, task.OutputFormat);

            BuiltEncodeTask built = new BuiltEncodeTask
            {
                Task = task,
                // Same rule the GUI uses for the browse-file extension (SummaryViewModel.SetExtension).
                ContainerExtension = task.OutputFormat.ToString().ToLowerInvariant(),
                VideoEncoderShortName = task.VideoEncoder?.ShortName,
                ExpectedAudioTracks = task.AudioTracks.Count(t => t.ScannedTrack != null),
                // libhb only materialises the Foreign Audio Search pseudo-track when it finds forced subtitles, so it is never an
                // expectation. Under-counting is safe: the OutputVerifier treats extra output tracks as a warning, not a failure.
                ExpectedSubtitleTracks = task.SubtitleTracks.Count(t => !t.Burned && !(t.SourceTrack?.IsFakeForeignAudioScanTrack ?? false)),
                ExpectSameResolution = KeepsSourceResolution(task, title),
            };

            return built;
        }

        /// <summary>
        /// True when the resolved job keeps the source's storage resolution, so the verifier must find the source's width and
        /// height in the output: the resolved size equals the title's, nothing is padded and the picture is not turned 90°/270°.
        /// A preset whose template merely lacks Width/Height is not "same resolution": its limits may still resize the title
        /// (every built-in preset), and the template's MaxWidth/MaxHeight say nothing about the output until the title is known.
        /// </summary>
        private static bool KeepsSourceResolution(EncodeTask task, Title title)
        {
            bool sameSize = task.Width == title.Resolution.Width && task.Height == title.Resolution.Height;
            bool noPad = task.Padding == null || task.Padding.Mode == PaddingMode.None || (task.Padding.W == 0 && task.Padding.H == 0);
            bool noTurn = task.Rotation == 0 || task.Rotation == 180;
            return sameSize && noPad && noTurn;
        }
    }
}
