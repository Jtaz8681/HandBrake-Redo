// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrackSelectionService.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Headless audio/subtitle track selection, shared by the GUI ViewModels and the Library Monitor.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Encode
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.Interop.Interop;
    using HandBrake.Interop.Interop.Interfaces.Model;
    using HandBrake.Interop.Interop.Interfaces.Model.Encoders;

    using HandBrakeWPF.Model.Audio;
    using HandBrakeWPF.Model.Subtitles;
    using HandBrakeWPF.Properties;
    using HandBrakeWPF.Services.Encode.Interfaces;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Encode.Model.Models;
    using HandBrakeWPF.Services.Scan.Model;

    /// <summary>
    /// Headless audio/subtitle track selection. The rules were moved here verbatim from
    /// <see cref="ViewModels.AudioViewModel"/> and <see cref="ViewModels.SubtitlesViewModel"/>, which now delegate
    /// to this service; the Library Monitor calls it to reproduce the GUI's "open file, apply preset" selection.
    /// </summary>
    /// <remarks>
    /// Track naming is decided through the optional <c>passthruCheck</c> / <c>namingCheck</c> / <c>trackNamePassthru</c>
    /// delegates the ViewModels pass (they read the ViewModel's live behaviours); the Library Monitor passes none, in which
    /// case the delegates read the <c>behaviours</c> argument.
    /// </remarks>
    public class TrackSelectionService : ITrackSelectionService
    {
        /// <summary>
        /// Attempt to automatically select the correct audio tracks based on the users settings.
        /// </summary>
        public void SetupAudioTracks(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Func<bool> passthruCheck = null, Func<AudioTrackNamingBehaviour> namingCheck = null)
        {
            Func<bool> passthru = passthruCheck ?? PassthruTrackCheck(behaviours);
            Func<AudioTrackNamingBehaviour> naming = namingCheck ?? NamingBehaviourCheck(behaviours);

            // Step 1, Cleanup Previous Tracks
            task.AudioTracks.Clear();

            // Step 2, Sanity Check
            if (sourceTracks == null || !sourceTracks.Any())
            {
                return;
            }

            // Step 3, Setup the tracks from the preset
            foreach (AudioBehaviourTrack track in behaviours.BehaviourTracks)
            {
                Audio sourceTrack = GetPreferredAudioTrack(sourceTracks, behaviours);
                if (CanAddTrack(track, sourceTrack, behaviours.AudioFallbackEncoder))
                {
                    task.AudioTracks.Add(new AudioTrack(track, sourceTrack, behaviours.AllowedPassthruOptions, behaviours.AudioFallbackEncoder, container, passthru, naming));
                }
            }

            // Step 4, Handle the default selection behaviour.
            switch (behaviours.SelectedBehaviour)
            {
                case AudioBehaviourModes.None:
                    task.AudioTracks.Clear();
                    break;
                case AudioBehaviourModes.FirstMatch: // Adding all remaining audio tracks
                    AddFirstForSelectedLanguages(task, sourceTracks, behaviours, container, passthru, naming);
                    break;
                case AudioBehaviourModes.AllMatching: // Add Languages tracks for the additional languages selected, in-order.
                    this.AddAllRemainingAudioTracksForSelectedLanguages(task, sourceTracks, behaviours, container, passthru, naming);
                    break;
            }

            foreach (AudioTrack track in task.AudioTracks)
            {
                track.PassthruTrackName();
                track.AutoNameTrack();
            }
        }

        /// <summary>
        /// Automatic Subtitle Selection based on user preferences.
        /// </summary>
        public void SetupSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Func<bool> trackNamePassthru = null)
        {
            task.SubtitleTracks.Clear();

            // Add Foreign Audio Scan
            if (behaviours.AddForeignAudioScanTrack)
            {
                this.AddSubtitleTrack(task, sourceTracks, behaviours, container, ForeignAudioSearchTrack(sourceTracks), trackNamePassthru);
            }

            // Add Track Behaviours
            switch (behaviours.SelectedBehaviour)
            {
                case SubtitleBehaviourModes.FirstMatch: // Adding all remaining tracks
                    this.AddFirstSubtitleTrackForSelectedLanguages(task, sourceTracks, behaviours, container, trackNamePassthru);
                    break;
                case SubtitleBehaviourModes.AllMatching: // Add Languages tracks for the additional languages selected, in-order.
                    this.AddAllRemainingSubtitleTracksForSelectedLanguages(task, sourceTracks, behaviours, container, trackNamePassthru);
                    break;
            }

            // Burn In Behaviour
            if (task.SubtitleTracks.Count >= 1)
            {
                bool burnInSet = false;
                switch (behaviours.SelectedBurnInBehaviour)
                {
                    case SubtitleBurnInBehaviourModes.None:
                        foreach (SubtitleTrack track in task.SubtitleTracks)
                        {
                            if (IsForeignAudioSearch(track))
                            {
                                track.Forced = true;
                                break;
                            }
                        }

                        break;
                    case SubtitleBurnInBehaviourModes.ForeignAudio:
                        foreach (SubtitleTrack track in task.SubtitleTracks)
                        {
                            // Set the Foreign Audio Track to burned-in
                            if (IsForeignAudioSearch(track))
                            {
                                track.Burned = true;
                                track.Forced = true;
                                SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                                break;
                            }
                        }

                        break;
                    case SubtitleBurnInBehaviourModes.FirstTrack:
                        foreach (SubtitleTrack track in task.SubtitleTracks)
                        {
                            // Foreign Audio Search is always first in the list.
                            if (IsForeignAudioSearch(track))
                            {
                                track.Forced = true;
                                continue;
                            }

                            if (!burnInSet)
                            {
                                burnInSet = true;
                                track.Burned = true;
                                SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                            }
                        }

                        break;
                    case SubtitleBurnInBehaviourModes.ForeignAudioPreferred:
                        foreach (SubtitleTrack track in task.SubtitleTracks)
                        {
                            // Set the first track.
                            if (!burnInSet)
                            {
                                burnInSet = true;
                                track.Burned = true;
                                SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                            }

                            // But if there is a foreign audio track, prefer this to the first.
                            if (IsForeignAudioSearch(track))
                            {
                                track.Burned = true;
                                track.Forced = true;
                                SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                                break;
                            }
                        }

                        break;
                }
            }

            // Add all closed captions if enabled.
            if (behaviours.AddClosedCaptions)
            {
                this.AddAllClosedCaptionSubtitleTracks(task, sourceTracks, behaviours, container, trackNamePassthru);
            }
        }

        /// <summary>
        /// Add the specified source track, or the first track in the SourceTracks collection if available.
        /// </summary>
        public void AddAudioTrack(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Audio sourceTrack, Func<bool> passthruCheck = null, Func<AudioTrackNamingBehaviour> namingCheck = null)
        {
            Add(task, sourceTracks, behaviours, container, sourceTrack, false, passthruCheck ?? PassthruTrackCheck(behaviours), namingCheck ?? NamingBehaviourCheck(behaviours));
        }

        /// <summary>
        /// Add all source tracks that don't currently exist on the list.
        /// </summary>
        public void AddAllRemainingAudioTracks(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Func<bool> passthruCheck = null, Func<AudioTrackNamingBehaviour> namingCheck = null)
        {
            Func<bool> passthru = passthruCheck ?? PassthruTrackCheck(behaviours);
            Func<AudioTrackNamingBehaviour> naming = namingCheck ?? NamingBehaviourCheck(behaviours);

            // For all the source audio tracks
            foreach (Audio sourceTrack in sourceTracks ?? new List<Audio>())
            {
                // Step 2: Check if the track list already contains this track
                bool found = task.AudioTracks.Any(audioTrack => Equals(audioTrack.ScannedTrack, sourceTrack));
                if (!found)
                {
                    // If it doesn't, add it.
                    Add(task, sourceTracks, behaviours, container, sourceTrack, true, passthru, naming);
                }
            }
        }

        /// <summary>
        /// Add all remaining for selected languages.
        /// </summary>
        public void AddAllRemainingAudioTracksForSelectedLanguages(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Func<bool> passthruCheck = null, Func<AudioTrackNamingBehaviour> namingCheck = null)
        {
            Func<bool> passthru = passthruCheck ?? PassthruTrackCheck(behaviours);
            Func<AudioTrackNamingBehaviour> naming = namingCheck ?? NamingBehaviourCheck(behaviours);

            // Add them if they are not already added.
            foreach (Audio sourceTrack in GetSelectedLanguagesTracks(sourceTracks, behaviours))
            {
                // Step 2: Check if the track list already contains this track
                bool found = task.AudioTracks.Any(audioTrack => Equals(audioTrack.ScannedTrack, sourceTrack));
                if (!found)
                {
                    // If it doesn't, add it.
                    Add(task, sourceTracks, behaviours, container, sourceTrack, true, passthru, naming);
                }
            }
        }

        /// <summary>
        /// Add a subtitle track.
        /// The Source track is set based on the following order. If null, it will skip to the next option.
        ///   1. Passed in Subtitle param
        ///   2. First preferred Subtitle from source
        ///   3. First subtitle from source.
        /// Will not add a subtitle if the source has none.
        /// </summary>
        /// <param name="subtitle">
        /// The subtitle. Use null to add preferred, or first from source (based on user preference)
        /// </param>
        public void AddSubtitleTrack(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Subtitle subtitle, Func<bool> trackNamePassthru = null)
        {
            Func<bool> namePassthru = trackNamePassthru ?? TrackNamePassthruCheck(behaviours);
            Subtitle source = subtitle
                              ?? ((sourceTracks != null)
                                      ? (sourceTracks.FirstOrDefault(l => l.Language == GetPreferredSubtitleTrackLanguage(behaviours))
                                         ?? sourceTracks.FirstOrDefault(
                                             s => !s.IsFakeForeignAudioScanTrack))
                                      : null);

            if (source == null)
            {
                source = ForeignAudioSearchTrack(sourceTracks);

                if (task.SubtitleTracks.Any(s => s.SourceTrack != null && s.SourceTrack.IsFakeForeignAudioScanTrack))
                {
                    return; // Don't add more than one Foreign Audio Scan
                }
            }

            SubtitleTrack track = new SubtitleTrack
            {
                TrackNamingCallback = namePassthru,
                SubtitleType = source.SubtitleType,
                SourceTrack = source,
            };

            // Burn-in Behaviours
            if (behaviours.SelectedBurnInBehaviour == SubtitleBurnInBehaviourModes.ForeignAudio
                  || behaviours.SelectedBurnInBehaviour == SubtitleBurnInBehaviourModes.ForeignAudioPreferred)
            {
                if (subtitle != null && subtitle.IsFakeForeignAudioScanTrack)
                {
                    // Only set burned if it's an available option.
                    if (container == OutputFormat.Mp4 && task.SubtitleTracks.Any(s => s.Burned))
                    {
                        track.Burned = false;
                    }
                    else
                    {
                        track.Burned = true;
                        SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                    }
                }
            }

            // For MP4, PGS Subtitles must be burned in.
            if (!track.Burned && (source.SubtitleType == SubtitleType.PGS) && container == OutputFormat.Mp4)
            {
                if (task.SubtitleTracks.Any(a => a.Burned))
                {
                    return; // We can't add any more burned in tracks.
                }

                if (track.CanBeBurned)
                {
                    track.Burned = true;
                    SetBurnedToFalseForAllExcept(task.SubtitleTracks, track);
                }
            }

            // Default the track name to the source track name, if it exists.
            if (namePassthru())
            {
                track.SetTrackNamePassthru();
            }

            task.SubtitleTracks.Add(track);
        }

        /// <summary>
        /// Add all the remaining subtitle tracks.
        /// </summary>
        public void AddAllRemainingSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Func<bool> trackNamePassthru = null)
        {
            foreach (Subtitle subtitle in SourceTitlesSubset(task, sourceTracks, null))
            {
                if (subtitle.IsFakeForeignAudioScanTrack)
                {
                    continue;
                }

                this.AddSubtitleTrack(task, sourceTracks, behaviours, container, subtitle, trackNamePassthru);
            }
        }

        /// <summary>
        /// Add all closed captions not already on the list.
        /// </summary>
        public void AddAllClosedCaptionSubtitleTracks(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Func<bool> trackNamePassthru = null)
        {
            foreach (Subtitle subtitle in SourceTitlesSubset(task, sourceTracks, null).Where(s => s.SubtitleType == SubtitleType.CC608 || s.SubtitleType == SubtitleType.CC708))
            {
                this.AddSubtitleTrack(task, sourceTracks, behaviours, container, subtitle, trackNamePassthru);
            }
        }

        /// <summary>
        /// Add all remaining tracks for the users preferred and selected languages
        /// </summary>
        public void AddAllRemainingSubtitleTracksForSelectedLanguages(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Func<bool> trackNamePassthru = null)
        {
            List<Subtitle> availableTracks = GetSelectedLanguagesTracks(sourceTracks, behaviours);

            foreach (Subtitle subtitle in SourceTitlesSubset(task, sourceTracks, availableTracks))
            {
                this.AddSubtitleTrack(task, sourceTracks, behaviours, container, subtitle, trackNamePassthru);
            }
        }

        /// <summary>
        /// The add first for selected languages.
        /// </summary>
        public void AddFirstSubtitleTrackForSelectedLanguages(EncodeTask task, IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours, OutputFormat container, Func<bool> trackNamePassthru = null)
        {
            bool anyLanguageSelected = behaviours.SelectedLanguages.Any(s => s.EnglishName == Constants.Any);
            foreach (Subtitle sourceTrack in GetSelectedLanguagesTracks(sourceTracks, behaviours))
            {
                // Step 2: Check if the track list already contains this track
                bool found = task.SubtitleTracks.Any(track => Equals(track.SourceTrack, sourceTrack));
                if (!found)
                {
                    // Check if we are already using this language
                    bool foundLanguage = false;
                    Subtitle track = sourceTrack;

                    foreach (SubtitleTrack item in task.SubtitleTracks)
                    {
                        if (item.SourceTrack != null && item.SourceTrack.LanguageCode != null && track.LanguageCode != null && track.LanguageCode.Contains(item.SourceTrack.LanguageCode))
                        {
                            foundLanguage = true;
                        }
                    }

                    if (foundLanguage)
                    {
                        continue;
                    }

                    // If it doesn't, add it.
                    this.AddSubtitleTrack(task, sourceTracks, behaviours, container, sourceTrack, trackNamePassthru);

                    // If we are using "(Any)" then break here. We only add the first track in this instance.
                    if (anyLanguageSelected)
                    {
                        break;
                    }
                }
            }
        }

        #region Audio helpers (moved from AudioViewModel)

        /// <summary>
        /// Add the specified source track, or the first track in the SourceTracks collection if available.
        /// </summary>
        /// <param name="sourceTrack">
        /// The source track.
        /// </param>
        /// <param name="useBehaviourTemplateMode">
        /// The use Behaviour Template Mode.
        /// </param>
        /// <param name="passthruCheck">
        /// Decides whether a track name is passed through from the source (see <see cref="PassthruTrackCheck"/>).
        /// </param>
        /// <param name="namingCheck">
        /// The automatic track naming behaviour (see <see cref="NamingBehaviourCheck"/>).
        /// </param>
        private static void Add(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Audio sourceTrack, bool useBehaviourTemplateMode, Func<bool> passthruCheck, Func<AudioTrackNamingBehaviour> namingCheck)
        {
            if (sourceTracks != null)
            {
                Audio track = sourceTrack ?? GetPreferredAudioTrack(sourceTracks, behaviours);
                if (track != null)
                {
                    if (!useBehaviourTemplateMode)
                    {
                        task.AudioTracks.Add(new AudioTrack
                        {
                            PassthruTracks = passthruCheck,
                            TrackNamingBehaviour = namingCheck,
                            ScannedTrack = track
                        });
                        return;
                    }

                    switch (behaviours.SelectedTrackDefaultBehaviour)
                    {
                        case AudioTrackDefaultsMode.FirstTrack:
                            AudioBehaviourTrack template = behaviours.BehaviourTracks.FirstOrDefault();
                            if (CanAddTrack(template, track, behaviours.AudioFallbackEncoder))
                            {
                                task.AudioTracks.Add(template != null ? new AudioTrack(template, track, behaviours.AllowedPassthruOptions, behaviours.AudioFallbackEncoder, container, passthruCheck, namingCheck) : new AudioTrack
                                {
                                    PassthruTracks = passthruCheck,
                                    TrackNamingBehaviour = namingCheck,
                                    ScannedTrack = track
                                });
                            }

                            break;
                        case AudioTrackDefaultsMode.AllTracks:
                            foreach (AudioBehaviourTrack tmpl in behaviours.BehaviourTracks)
                            {
                                if (CanAddTrack(tmpl, track, behaviours.AudioFallbackEncoder))
                                {
                                    task.AudioTracks.Add(tmpl != null ? new AudioTrack(tmpl, track, behaviours.AllowedPassthruOptions, behaviours.AudioFallbackEncoder, container, passthruCheck, namingCheck) : new AudioTrack
                                    {
                                        PassthruTracks = passthruCheck,
                                        TrackNamingBehaviour = namingCheck,
                                        ScannedTrack = track
                                    });
                                }
                            }

                            break;
                    }
                }
            }
        }

        private static bool CanAddTrack(AudioBehaviourTrack track, Audio sourceTrack, HBAudioEncoder fallback)
        {
            if (HBAudioEncoder.None.Equals(fallback) && track != null)
            {
                if (track.IsPassthru && (sourceTrack.Codec & track.Encoder.Id) == 0)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// The add first for selected languages.
        /// </summary>
        private static void AddFirstForSelectedLanguages(EncodeTask task, IList<Audio> sourceTracks, AudioBehaviours behaviours, OutputFormat container, Func<bool> passthruCheck, Func<AudioTrackNamingBehaviour> namingCheck)
        {
            bool anyLanguageSelected = behaviours.SelectedLanguages.Any(s => s == HandBrakeLanguagesHelper.AnyLanguage);

            if (anyLanguageSelected && task.AudioTracks.Count >= 1)
            {
                return;
            }

            foreach (Audio sourceTrack in GetSelectedLanguagesTracks(sourceTracks, behaviours))
            {
                // Step 2: Check if the track list already contains this track
                bool found = task.AudioTracks.Any(audioTrack => Equals(audioTrack.ScannedTrack, sourceTrack));
                if (!found)
                {
                    // Check if we are already using this language
                    bool foundLanguage = false;
                    foreach (var item in task.AudioTracks.Where(item => item.ScannedTrack != null && sourceTrack.LanguageCode.Contains(item.ScannedTrack.LanguageCode)))
                    {
                        foundLanguage = true;
                    }

                    if (foundLanguage)
                    {
                        continue;
                    }

                    // If it doesn't, add it.
                    Add(task, sourceTracks, behaviours, container, sourceTrack, true, passthruCheck, namingCheck);

                    // If we are using "(Any)" then break here. We only add the first track in this instance.
                    if (anyLanguageSelected)
                    {
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// The get preferred audio track, or the first if none available.
        /// </summary>
        /// <returns>
        /// The users preferred language, or the first if none available.
        /// </returns>
        private static Audio GetPreferredAudioTrack(IList<Audio> sourceTracks, AudioBehaviours behaviours)
        {
            // The first track in the selected languages list is considered the preferred language.
            // So, try match tracks on this.
            IEnumerable<Audio> preferredAudioTracks = new List<Audio>();
            if (behaviours.SelectedLanguages.Count > 0)
            {
                Language language = behaviours.SelectedLanguages.FirstOrDefault(w => w != HandBrakeLanguagesHelper.AnyLanguage);
                if (language != null)
                {
                    preferredAudioTracks = sourceTracks.Where(item => item.LanguageCode.Contains(language.Code));
                }
            }

            return preferredAudioTracks.FirstOrDefault() ?? sourceTracks.FirstOrDefault();
        }

        /// <summary>
        /// Gets a list of source tracks for the users selected languages.
        /// </summary>
        /// <returns>
        /// A list of source audio tracks.
        /// </returns>
        private static IEnumerable<Audio> GetSelectedLanguagesTracks(IList<Audio> sourceTracks, AudioBehaviours behaviours)
        {
            // Translate to Iso Codes
            List<string> iso6392Codes = new List<string>();
            if (behaviours.SelectedLanguages.Any(s => s == HandBrakeLanguagesHelper.AnyLanguage))
            {
                iso6392Codes = HandBrakeLanguagesHelper.GetIsoCodes();
                iso6392Codes = HandBrakeLanguagesHelper.OrderIsoCodes(iso6392Codes, behaviours.SelectedLanguages);
            }
            else
            {
                iso6392Codes = HandBrakeLanguagesHelper.GetLanguageCodes(behaviours.SelectedLanguages);
            }

            List<Audio> orderedTracks = new List<Audio>();
            foreach (string code in iso6392Codes)
            {
                orderedTracks.AddRange(sourceTracks.Where(audio => audio.LanguageCode == code));
            }

            return orderedTracks;
        }

        /// <summary>
        /// The default delegate used when a caller passes no <c>passthruCheck</c>: reads
        /// <see cref="AudioBehaviours.AudioTrackNamePassthru"/> off the given behaviours.
        /// </summary>
        private static Func<bool> PassthruTrackCheck(AudioBehaviours behaviours)
        {
            return () => behaviours != null && behaviours.AudioTrackNamePassthru;
        }

        /// <summary>
        /// The default delegate used when a caller passes no <c>namingCheck</c>: reads
        /// <see cref="AudioBehaviours.AudioAutomaticNamingBehavior"/> off the given behaviours.
        /// </summary>
        private static Func<AudioTrackNamingBehaviour> NamingBehaviourCheck(AudioBehaviours behaviours)
        {
            return () => behaviours != null ? behaviours.AudioAutomaticNamingBehavior : AudioTrackNamingBehaviour.None;
        }

        #endregion

        #region Subtitle helpers (moved from SubtitlesViewModel)

        /// <summary>
        /// Gets a list of source tracks for the users selected languages.
        /// </summary>
        /// <returns>
        /// A list of source subtitle tracks.
        /// </returns>
        private static List<Subtitle> GetSelectedLanguagesTracks(IList<Subtitle> sourceTracks, SubtitleBehaviours behaviours)
        {
            // Translate to Iso Codes
            List<string> iso6392Codes = new List<string>();
            if (behaviours.SelectedLanguages.Any(s => s.EnglishName == Constants.Any))
            {
                iso6392Codes = HandBrakeLanguagesHelper.GetIsoCodes();
                iso6392Codes = HandBrakeLanguagesHelper.OrderIsoCodes(iso6392Codes, behaviours.SelectedLanguages);
            }
            else
            {
                iso6392Codes = HandBrakeLanguagesHelper.GetLanguageCodes(behaviours.SelectedLanguages);
            }

            List<Subtitle> orderedSubtitles = new List<Subtitle>();
            foreach (string code in iso6392Codes)
            {
                orderedSubtitles.AddRange(sourceTracks.Where(subtitle => subtitle.LanguageCodeClean == code));
            }

            return orderedSubtitles;
        }

        /// <summary>
        /// The get preferred subtitle track, or the first if none available.
        /// </summary>
        /// <returns>
        /// The users preferred language, or the first if none available.
        /// </returns>
        private static string GetPreferredSubtitleTrackLanguage(SubtitleBehaviours behaviours)
        {
            Language language = behaviours.SelectedLanguages.FirstOrDefault(w => w.EnglishName != Constants.Any);
            return language?.Code;
        }

        /// <summary>
        /// Gets a list of Source subtitle tracks that are not currently used.
        /// </summary>
        /// <param name="subtitles">
        /// The subtitles. (Optional).  If null, works on the full source subtitle collection
        /// </param>
        /// <returns>
        /// An IEnumerable collection of subtitles
        /// </returns>
        private static IEnumerable<Subtitle> SourceTitlesSubset(EncodeTask task, IList<Subtitle> sourceTracks, IEnumerable<Subtitle> subtitles)
        {
            return subtitles != null
                       ? subtitles.Where(subtitle => !task.SubtitleTracks.Any(track => Equals(track.SourceTrack, subtitle))).ToList()
                       : sourceTracks.Where(subtitle => !task.SubtitleTracks.Any(track => Equals(track.SourceTrack, subtitle))).ToList();
        }

        /// <summary>
        /// The "Foreign Audio Scan" pseudo-track. The ViewModels keep one instance at the head of their source list;
        /// reuse it when present so the task's tracks compare equal to the GUI's, otherwise create one.
        /// </summary>
        private static Subtitle ForeignAudioSearchTrack(IList<Subtitle> sourceTracks)
        {
            Subtitle existing = sourceTracks?.FirstOrDefault(s => s.IsFakeForeignAudioScanTrack);
            if (existing != null)
            {
                return existing;
            }

            return new Subtitle { IsFakeForeignAudioScanTrack = true, Language = Resources.SubtitleViewModel_ForeignAudioSearch };
        }

        private static bool IsForeignAudioSearch(SubtitleTrack track)
        {
            return track.SourceTrack != null && track.SourceTrack.IsFakeForeignAudioScanTrack;
        }

        /// <summary>
        /// Select the burned in track: every other track is set to not burned.
        /// </summary>
        private static void SetBurnedToFalseForAllExcept(IEnumerable<SubtitleTrack> tracks, SubtitleTrack except)
        {
            foreach (SubtitleTrack track in tracks)
            {
                if (track == except)
                {
                    continue; // Skip the track the user selected.
                }

                track.Burned = false;
            }
        }

        /// <summary>
        /// The default delegate used when a caller passes no <c>trackNamePassthru</c>: reads
        /// <see cref="SubtitleBehaviours.SubtitleTrackNamePassthru"/> off the given behaviours.
        /// </summary>
        private static Func<bool> TrackNamePassthruCheck(SubtitleBehaviours behaviours)
        {
            return () => behaviours != null && behaviours.SubtitleTrackNamePassthru;
        }

        #endregion
    }
}
