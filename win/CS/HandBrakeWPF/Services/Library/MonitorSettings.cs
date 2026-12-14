// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MonitorSettings.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The Library Monitor's persisted settings: the library definitions plus the master switches.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System.Collections.Generic;

    using HandBrake.App.Core.Library.Model;

    public sealed class MonitorSettings
    {
        public int SchemaVersion { get; set; } = 1;

        /// <summary>Master switch. Off until the user turns monitoring on.</summary>
        public bool Enabled { get; set; }

        /// <summary>Scan, probe and decide only; never queue an encode or touch a file.</summary>
        public bool DryRun { get; set; }

        public bool StartWithWindows { get; set; }

        /// <summary>Default backup folder offered when a library is added (each library may override it).</summary>
        public string DefaultBackupRootPath { get; set; } = string.Empty;

        /// <summary>Total size all backup folders may use. 0 = unlimited.</summary>
        public long BackupLimitGb { get; set; } = 0;

        public List<LibraryDefinition> Libraries { get; set; } = new List<LibraryDefinition>();
    }
}
