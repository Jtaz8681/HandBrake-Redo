// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ITrackSelectionService.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Headless audio/subtitle track selection.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Encode.Interfaces
{
    using System.Collections.Generic;

    using HandBrakeWPF.Model.Audio;
    using HandBrakeWPF.Model.Subtitles;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Encode.Model.Models;
    using HandBrakeWPF.Services.Scan.Model;

    /// <summary>
    /// Headless audio/subtitle track selection. Same rules the GUI applies when a preset is chosen;
    /// used by the ViewModels and by the Library Monitor.
    /// </summary>
    public interface ITrackSelectionService
    {
        /// <summary>
        /// Apply the audio behaviours to the task: clears the task's audio tracks and re-selects them from the
        /// source tracks (preset behaviour tracks, then the None / FirstMatch / AllMatching default selection).
        /// </summary>
        void SetupAudioTracks(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Apply the subtitle behaviours to the task: clears the task's subtitle tracks and re-selects them from the
        /// source tracks (foreign audio search, FirstMatch / AllMatching selection, burn-in behaviour, closed captions).
        /// </summary>
        void SetupSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add the specified source audio track, or the preferred (or first) source track when null, to the task.
        /// </summary>
        void AddAudioTrack(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Audio sourceTrack);

        /// <summary>
        /// Add all source audio tracks that are not already on the task.
        /// </summary>
        void AddAllRemainingAudioTracks(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add the source audio tracks for the selected languages that are not already on the task.
        /// </summary>
        void AddAllRemainingAudioTracksForSelectedLanguages(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add a subtitle track. The source track is the given subtitle, else the preferred-language track, else the
        /// first real source track, else the Foreign Audio Search track (only one of which may be added).
        /// </summary>
        void AddSubtitleTrack(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Subtitle subtitle);

        /// <summary>
        /// Add all the remaining (non Foreign Audio Search) source subtitle tracks.
        /// </summary>
        void AddAllRemainingSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add all closed caption (CC608 / CC708) source subtitle tracks that are not already on the task.
        /// </summary>
        void AddAllClosedCaptionSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add the remaining source subtitle tracks for the users preferred and selected languages.
        /// </summary>
        void AddAllRemainingSubtitleTracksForSelectedLanguages(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container);

        /// <summary>
        /// Add the first source subtitle track for each of the selected languages.
        /// </summary>
        void AddFirstSubtitleTrackForSelectedLanguages(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container);
    }
}
