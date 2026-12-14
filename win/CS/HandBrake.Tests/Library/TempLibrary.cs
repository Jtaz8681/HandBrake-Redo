namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    public sealed class TempLibrary : IDisposable
    {
        public TempLibrary()
        {
            this.Root = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.Root);
        }

        public string Root { get; }

        public string Touch(string relativePath, long sizeMb = 100, DateTime? lastWriteUtc = null)
        {
            string full = Path.Combine(this.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, new byte[sizeMb * 1024 * 1024]);
            File.SetLastWriteTimeUtc(full, lastWriteUtc ?? DateTime.UtcNow);
            return full;
        }

        public void Dispose()
        {
            try { Directory.Delete(this.Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
