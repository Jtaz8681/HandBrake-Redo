// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibrarySettingsStore.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Persists the Library Monitor's libraries.json.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Model;

    public sealed class LibrarySettingsStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        private readonly object gate = new object();

        public LibrarySettingsStore(string directory)
        {
            this.Directory = directory;
        }

        public string Directory { get; }

        public string SettingsPath => Path.Combine(this.Directory, "libraries.json");

        public MonitorSettings Load()
        {
            lock (this.gate)
            {
                if (!File.Exists(this.SettingsPath))
                {
                    return new MonitorSettings();
                }

                try
                {
                    MonitorSettings settings = JsonSerializer.Deserialize<MonitorSettings>(File.ReadAllText(this.SettingsPath), JsonOptions);
                    if (settings == null)
                    {
                        return new MonitorSettings();
                    }

                    settings.Libraries = settings.Libraries ?? new List<LibraryDefinition>();
                    return settings;
                }
                catch (JsonException)
                {
                    File.Move(this.SettingsPath, this.SettingsPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
                    return new MonitorSettings();
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Locked (sharing violation) or access denied: the file is merely unreadable right now, so never move or
                    // replace it. The monitor stays off (defaults) until the file can be read again.
                    return new MonitorSettings();
                }
            }
        }

        public void Save(MonitorSettings settings)
        {
            lock (this.gate)
            {
                AtomicFile.WriteAllText(this.SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
            }
        }
    }
}
