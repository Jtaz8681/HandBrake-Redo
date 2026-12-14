namespace HandBrake.App.Core.Library
{
    using System;
    using System.IO;

    /// <summary>
    /// Writes a file so readers never see a partial write: write to a sibling temp file, then atomically
    /// replace the destination (same directory = same volume).
    /// </summary>
    public static class AtomicFile
    {
        public static void WriteAllText(string path, string contents)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string temp = path + ".tmp";
            File.WriteAllText(temp, contents);
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
    }
}
