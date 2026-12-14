// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Portable.cs" company="HandBrake Project (http://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Defines the Portable type.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrake.Worker
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    public class Portable
    {
        /// <summary>
        /// The directory portable.ini was found in: the working directory, or the executable's directory when the working
        /// directory has none (the GUI starts this worker without a working directory, e.g. from the Run-key autostart).
        /// Both processes must read the same portable.ini. Null when there is none: not portable.
        /// </summary>
        private static readonly string PortableFile = LocatePortableFile(Environment.CurrentDirectory, AppDomain.CurrentDomain.BaseDirectory);

        private static Dictionary<string, string> keyPairs = new Dictionary<string, string>();

        /// <summary>The path of portable.ini: in the working directory (HandBrake's usual behaviour) or next to the executable.</summary>
        private static string LocatePortableFile(string currentDirectory, string baseDirectory)
        {
            string workingDirectoryFile = Path.Combine(currentDirectory, "portable.ini");
            if (File.Exists(workingDirectoryFile))
            {
                return workingDirectoryFile;
            }

            if (!string.IsNullOrEmpty(baseDirectory))
            {
                string executableDirectoryFile = Path.Combine(baseDirectory, "portable.ini");
                if (File.Exists(executableDirectoryFile))
                {
                    return executableDirectoryFile;
                }
            }

            return null;
        }

        public static bool Initialise()
        {
            if (!IsPortable())
            {
                return true;
            }

            // Read the INI file
            if (File.Exists(PortableFile))
            {
                try
                {
                    using (StreamReader fileReader = new StreamReader(PortableFile))
                    {
                        string line;
                        while ((line = fileReader.ReadLine()) != null)
                        {
                            line = line.Trim();

                            if (line.StartsWith("#"))
                            {
                                continue; // Ignore Comments
                            }

                            string[] setting = line.Split('=');
                            if (setting.Length == 2)
                            {
                                keyPairs.Add(setting[0].Trim(), setting[1].Trim());
                            }
                        }
                    }
                }
                catch
                {
                    return false;
                }
            }

            return true;
        }

        public static bool IsPortable()
        {
            return !string.IsNullOrEmpty(PortableFile);
        }

        public static bool IsProcessIsolationEnabled()
        {
            if (keyPairs.ContainsKey("process.isolation.enabled"))
            {
                string enabled = keyPairs["process.isolation.enabled"];
                if (!string.IsNullOrEmpty(enabled) && enabled.Trim() == "true")
                {
                    return true;
                }

                return false;
            }

            return true; // Default to On.
        }
    }
}