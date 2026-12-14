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
                ExpectSameResolution = PresetKeepsResolution(preset.Task),
            };

            return built;
        }

        /// <summary>True when the preset does not crop, scale, pad or rotate, so the output must have the source resolution.</summary>
        private static bool PresetKeepsResolution(EncodeTask task)
        {
            bool noResize = (task.Width == 0 || task.Width == null) && (task.Height == 0 || task.Height == null);
            bool noCrop = task.Cropping == null || (task.Cropping.Top == 0 && task.Cropping.Bottom == 0 && task.Cropping.Left == 0 && task.Cropping.Right == 0);
            bool noPad = task.Padding == null || task.Padding.Mode == PaddingMode.None;
            bool noRotate = task.Rotation == 0 && !task.FlipVideo;
            return noResize && noCrop && noPad && noRotate;
        }
    }
}
