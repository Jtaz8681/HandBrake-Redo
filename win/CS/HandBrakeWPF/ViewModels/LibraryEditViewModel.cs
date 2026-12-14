// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryEditViewModel.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The add / edit library dialog's View Model. Edits a copy; the monitor saves it only when the dialog closes with true.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.ViewModels
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Model;

    using HandBrakeWPF.Services.Library.Interfaces;
    using HandBrakeWPF.Services.Presets.Interfaces;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Utilities.FileDialogs;
    using HandBrakeWPF.ViewModels.Interfaces;

    /// <summary>
    /// The Library Edit View Model
    /// </summary>
    public sealed class LibraryEditViewModel : ViewModelBase, ILibraryEditViewModel
    {
        /// <summary>
        /// Extension and exclude-pattern lists: list separators and line breaks. Not spaces: a glob pattern may contain
        /// them ("*/Season 01/Extras/*", see LibraryDefinition.ExcludePatterns).
        /// </summary>
        private static readonly char[] ListSeparators = { ';', ',', '\n', '\r' };

        /// <summary>
        /// Codec short names never contain whitespace, so "aac eac3 dts" is three codecs, not one that never matches.
        /// </summary>
        private static readonly char[] CodecListSeparators = { ';', ',', ' ', '\t', '\n', '\r' };

        private string validationText = string.Empty;
        private bool unlimitedDepth;

        /// <summary>The last non-negative depth the user set: what *Unlimited* gives back when it is unticked.</summary>
        private int lastDepth;

        public LibraryEditViewModel(IPresetService presets, ILibraryMonitorService monitor, LibraryDefinition existing = null)
        {
            this.Definition = existing != null ? CopyOf(existing) : new LibraryDefinition();
            if (existing == null && !string.IsNullOrWhiteSpace(monitor?.DefaultBackupRootPath))
            {
                // The user's default backup location: a new library starts there (still editable per library).
                this.Definition.BackupRootPath = monitor.DefaultBackupRootPath;
            }

            this.unlimitedDepth = this.Definition.MaxDepth < 0;
            this.lastDepth = this.unlimitedDepth ? 0 : this.Definition.MaxDepth;
            this.PresetNames = PresetNamesOf(presets);
            this.Title = existing == null ? "Add library" : "Edit library '" + this.Definition.Name + "'";
        }

        /// <summary>The definition being edited: a copy, so Cancel leaves the live library untouched.</summary>
        public LibraryDefinition Definition { get; }

        public List<string> PresetNames { get; }

        /// <summary>The validation errors of the last Save attempt; empty (and hidden) while the definition is valid.</summary>
        public string ValidationText
        {
            get => this.validationText;
            set
            {
                this.validationText = value;
                this.NotifyOfPropertyChange(() => this.ValidationText);
                this.NotifyOfPropertyChange(() => this.HasValidationText);
            }
        }

        public bool HasValidationText => !string.IsNullOrEmpty(this.validationText);

        // ---------------------------------------------------------------- list settings as editable text

        public string VideoExtensionsText
        {
            get => string.Join("; ", this.Definition.VideoExtensions);
            set => this.Definition.VideoExtensions = SplitList(value, ListSeparators);
        }

        public string ExcludePatternsText
        {
            get => string.Join("; ", this.Definition.ExcludePatterns);
            set => this.Definition.ExcludePatterns = SplitList(value, ListSeparators);
        }

        public string CompliantAudioText
        {
            get => string.Join(", ", this.Definition.CompliantAudioCodecs);
            set => this.Definition.CompliantAudioCodecs = SplitList(value, CodecListSeparators);
        }

        private static List<string> SplitList(string text, char[] separators)
        {
            return (text ?? string.Empty).Split(separators).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }

        // ---------------------------------------------------------------- folder depth

        public bool UnlimitedDepth
        {
            get => this.unlimitedDepth;
            set
            {
                this.unlimitedDepth = value;
                if (value)
                {
                    this.Definition.MaxDepth = -1;
                }
                else if (this.Definition.MaxDepth < 0)
                {
                    this.Definition.MaxDepth = this.lastDepth;
                }

                // Depth changes with the switch (0 while unlimited, the last number otherwise): re-announce it, or the
                // bound text box keeps showing the previously typed value (e.g. 3) while Save stores 0.
                this.NotifyOfPropertyChange(() => this.UnlimitedDepth);
                this.NotifyOfPropertyChange(() => this.CanSetDepth);
                this.NotifyOfPropertyChange(() => this.Depth);
            }
        }

        public bool CanSetDepth => !this.unlimitedDepth;

        public int Depth
        {
            get => this.Definition.MaxDepth < 0 ? 0 : this.Definition.MaxDepth;
            set
            {
                if (!this.unlimitedDepth)
                {
                    this.Definition.MaxDepth = value;
                    if (value >= 0)
                    {
                        this.lastDepth = value;
                    }
                }
            }
        }

        // ---------------------------------------------------------------- folder pickers

        public void BrowseRoot() => this.PickFolder(p => this.Definition.RootPath = p, () => this.Definition.RootPath);

        public void BrowseBackup() => this.PickFolder(p => this.Definition.BackupRootPath = p, () => this.Definition.BackupRootPath);

        private void PickFolder(Action<string> set, Func<string> get)
        {
            string current = get();
            FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Select a folder" };
            if (!string.IsNullOrEmpty(current))
            {
                dialog.SelectedPath = current;
            }

            bool? result = dialog.ShowDialog();
            if (result == true && !string.IsNullOrEmpty(dialog.SelectedPath))
            {
                set(dialog.SelectedPath);

                // The bound TextBoxes show Definition.* directly; Definition does not notify, so re-announce it.
                this.NotifyOfPropertyChange(() => this.Definition);
            }
        }

        // ---------------------------------------------------------------- dialog buttons (RelayCommand targets)

        public void Save()
        {
            IReadOnlyList<string> errors = LibraryDefinitionValidator.Validate(this.Definition);
            if (errors.Count > 0)
            {
                this.ValidationText = string.Join(Environment.NewLine, errors);
                return;
            }

            this.TryClose(true);
        }

        public void Cancel() => this.TryClose(false);

        /// <summary>Every preset the preset service lists (built-in and user), by name, alphabetical.</summary>
        public static List<string> PresetNamesOf(IPresetService presets)
        {
            // IPresetService.Presets is a tree, not a list: its top level holds PresetDisplayCategory objects and the presets
            // live inside them (PresetService.Add nests every preset that has a category, which is all of them). Reading
            // Presets.OfType<Preset>() alone listed nothing, which left the preset box empty and made every library
            // unsaveable ('A preset must be selected.'). Flatten the categories; a top-level Preset (no category) is the fallback.
            IEnumerable<string> categorised = (presets?.GetPresetCategories(false) ?? new List<PresetDisplayCategory>())
                .SelectMany(c => c.Presets ?? Enumerable.Empty<Preset>())
                .Select(p => p?.Name);
            IEnumerable<string> topLevel = presets?.Presets?.OfType<Preset>().Select(p => p?.Name) ?? Enumerable.Empty<string>();

            return categorised.Concat(topLevel)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCulture)
                .ToList();
        }

        private static LibraryDefinition CopyOf(LibraryDefinition existing)
        {
            return new LibraryDefinition
            {
                Id = existing.Id,
                SchemaVersion = existing.SchemaVersion,
                Name = existing.Name,
                RootPath = existing.RootPath,
                MaxDepth = existing.MaxDepth,
                Enabled = existing.Enabled,
                PresetName = existing.PresetName,
                VideoExtensions = existing.VideoExtensions.ToList(),
                ExcludePatterns = existing.ExcludePatterns.ToList(),
                MinimumFileSizeMb = existing.MinimumFileSizeMb,
                StabilityMinutes = existing.StabilityMinutes,
                SkipIfAlreadyCompliant = existing.SkipIfAlreadyCompliant,
                CompliantAudioCodecs = existing.CompliantAudioCodecs.ToList(),
                DurationTolerancePercent = existing.DurationTolerancePercent,
                DurationToleranceSeconds = existing.DurationToleranceSeconds,
                BackupRootPath = existing.BackupRootPath,
                BackupRetentionDays = existing.BackupRetentionDays,
                AutoDeleteBackups = existing.AutoDeleteBackups,
                ScanIntervalMinutes = existing.ScanIntervalMinutes,
                ScanOnStartup = existing.ScanOnStartup,
                MaxQueuedJobs = existing.MaxQueuedJobs,
                MinimumFreeSpaceGb = existing.MinimumFreeSpaceGb,
                CreatedUtc = existing.CreatedUtc,
            };
        }
    }
}
