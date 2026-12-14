// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryPaths.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Path derivation for the Library Monitor: temp output beside the source, final output, and the mirrored backup path.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System;
    using System.IO;

    public static class LibraryPaths
    {
        public static string RelativePath(string root, string fullPath) =>
            Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        /// <summary>"Movie.mkv" -> "Movie.mkv.hbpart" (not a media extension: Plex/Sonarr ignore it). Unique on collision.</summary>
        public static string TempOutputPath(string sourcePath, string containerExtension, Func<string, bool> exists)
        {
            string candidate = sourcePath + ".hbpart";
            if (!exists(candidate))
            {
                return candidate;
            }

            return Path.Combine(Path.GetDirectoryName(sourcePath), Path.GetFileName(sourcePath) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".hbpart");
        }

        public static string FinalOutputPath(string sourcePath, string containerExtension) =>
            Path.Combine(Path.GetDirectoryName(sourcePath), Path.GetFileNameWithoutExtension(sourcePath) + "." + containerExtension);

        public static string BackupPath(string backupRoot, string libraryRoot, string sourcePath) =>
            Path.Combine(backupRoot, RelativePath(libraryRoot, sourcePath).Replace('/', Path.DirectorySeparatorChar));

        /// <summary>Never overwrite an existing backup: append a timestamp when the mirrored path is taken.</summary>
        public static string UniqueBackupPath(string backupRoot, string libraryRoot, string sourcePath, Func<string, bool> exists, DateTime now)
        {
            string candidate = BackupPath(backupRoot, libraryRoot, sourcePath);
            if (!exists(candidate))
            {
                return candidate;
            }

            string dir = Path.GetDirectoryName(candidate);
            string name = Path.GetFileNameWithoutExtension(candidate) + "." + now.ToString("yyyyMMddHHmmss") + Path.GetExtension(candidate);
            return Path.Combine(dir, name);
        }
    }
}
