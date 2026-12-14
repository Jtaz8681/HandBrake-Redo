namespace HandBrake.App.Core.Library
{
    using System;

    using HandBrake.App.Core.Library.Model;

    /// <summary>
    /// Clock access used by the engine. File system access is real (tests use temp directories) —
    /// only time is faked, so stability and retention logic can be tested deterministically.
    /// </summary>
    public interface ILibraryClock
    {
        DateTime UtcNow { get; }
    }

    public sealed class SystemLibraryClock : ILibraryClock
    {
        public DateTime UtcNow => DateTime.UtcNow;
    }

    public sealed class FakeLibraryClock : ILibraryClock
    {
        public DateTime UtcNow { get; set; } = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    }

    public sealed record ScannedFile(string Path, string RelativePath, long Size, DateTime LastWriteUtc);
}
