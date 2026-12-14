// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AutostartHelper.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The per-user Windows "Run" entry that starts Ethos Media Manager with Windows for the Library Monitor.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Helpers
{
    using System;
    using System.IO;

    using Microsoft.Win32;

    public static class AutostartHelper
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private const string ValueName = "EthosMediaManager";

        public static bool IsEnabled()
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, false);
                return key?.GetValue(ValueName) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Sets the per-user Run entry to "EthosMediaManager.exe --start-minimized".</summary>
        public static void Set(bool enabled, string executablePath)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enabled)
            {
                key.SetValue(ValueName, "\"" + executablePath + "\" --start-minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }
        }
    }
}
