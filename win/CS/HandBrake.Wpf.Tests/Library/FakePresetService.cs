namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.ComponentModel;
    using System.Linq;

    using HandBrakeWPF.Services.Presets.Interfaces;
    using HandBrakeWPF.Services.Presets.Model;

    /// <summary>
    /// An <see cref="IPresetService"/> that stores presets the way the real PresetService does: categorised presets
    /// inside <see cref="PresetDisplayCategory"/> objects in <see cref="Presets"/>, a preset without a category at the
    /// top level. No files, no presets file, no UI. Every member the view models do not use throws.
    /// </summary>
    public sealed class FakePresetService : IPresetService
    {
        public FakePresetService()
        {
            this.Presets = new ObservableCollection<IPresetObject>();
        }

        public event EventHandler PresetCollectionChanged;

        public ObservableCollection<IPresetObject> Presets { get; }

        /// <summary>Adds a category holding one new Preset per name (the shape PresetService.Add gives every categorised preset).</summary>
        public void AddCategory(string category, bool builtIn, params string[] presetNames)
        {
            BindingList<Preset> presets = new BindingList<Preset>();
            foreach (string name in presetNames ?? new string[0])
            {
                presets.Add(new Preset { Name = name, Category = category, IsBuildIn = builtIn });
            }

            this.Presets.Add(new PresetDisplayCategory(category, builtIn, presets));
        }

        public IList<PresetDisplayCategory> GetPresetCategories(bool userCategoriesOnly)
        {
            return this.Presets.OfType<PresetDisplayCategory>().Where(c => !userCategoriesOnly || !c.IsBuiltIn).ToList();
        }

        public Preset GetPreset(string name)
        {
            return this.Presets.OfType<PresetDisplayCategory>().SelectMany(c => c.Presets).Concat(this.Presets.OfType<Preset>()).FirstOrDefault(p => p.Name == name);
        }

        public bool CheckIfPresetExists(string name) => this.GetPreset(name) != null;

        public void Load()
        {
        }

        public void Save()
        {
        }

        public void SaveCategoryStates()
        {
        }

        public void LoadCategoryStates()
        {
        }

        public Preset GetPresetByName(string presetName) => this.GetPreset(presetName);

        public Preset GetDefaultPreset() => null;

        public string GenerateUniqueName(string currentName) => throw new NotSupportedException();

        public bool Add(Preset preset) => throw new NotSupportedException();

        public void Import(string filename) => throw new NotSupportedException();

        public void Export(string filename, string presetName) => throw new NotSupportedException();

        public void ExportCategories(string filename, IList<PresetDisplayCategory> categories) => throw new NotSupportedException();

        public void Update(string presetName, Preset update) => throw new NotSupportedException();

        public bool Remove(string presetName) => throw new NotSupportedException();

        public void RemoveGroup(string category) => throw new NotSupportedException();

        public void ClearBuiltIn() => throw new NotSupportedException();

        public void ClearAll() => throw new NotSupportedException();

        public void SetDefault(string presetName) => throw new NotSupportedException();

        public bool CanUpdatePreset(string name) => throw new NotSupportedException();

        public void UpdateBuiltInPresets() => throw new NotSupportedException();

        public void DeleteBuiltInPresets() => throw new NotSupportedException();

        public void Replace(string presetName, Preset replacement) => throw new NotSupportedException();

        public void SetSelected(string presetName) => throw new NotSupportedException();

        public void ChangePresetCategory(string presetName, string categoryName) => throw new NotSupportedException();

        public void MoveToTopOfGroup(Preset preset) => throw new NotSupportedException();

        public void MoveToBottomOfGroup(Preset preset) => throw new NotSupportedException();

        public void MoveUp(Preset preset) => throw new NotSupportedException();

        public void MoveDown(Preset preset) => throw new NotSupportedException();
    }
}
