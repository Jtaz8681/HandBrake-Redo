namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Scanning;

    using Xunit;

    public class StabilityTrackerTests
    {
        private static ScannedFile File(string path, long size, DateTime mtime) => new ScannedFile(path, path, size, mtime);

        [Fact]
        public void New_File_Is_Deferred_Until_Seen_Twice()
        {
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime mtime = clock.UtcNow.AddHours(-1);
            List<ScannedFile> candidates = new List<ScannedFile> { File("a.mkv", 100, mtime) };

            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot>());
            StabilityResult first = tracker.Evaluate(candidates, 10, clock.UtcNow);
            Assert.Empty(first.Stable);
            Assert.Single(first.Deferred);

            StabilityResult second = tracker.Evaluate(candidates, 10, clock.UtcNow);
            Assert.Single(second.Stable);
            Assert.Empty(second.Deferred);
        }

        [Fact]
        public void Recently_Written_File_Is_Not_Stable_Even_If_Seen_Before()
        {
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime mtime = clock.UtcNow.AddMinutes(-3); // younger than the 10 minute window
            List<ScannedFile> candidates = new List<ScannedFile> { File("a.mkv", 100, mtime) };
            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot> { { "a.mkv", new FileSnapshot(100, mtime) } });

            StabilityResult result = tracker.Evaluate(candidates, 10, clock.UtcNow);
            Assert.Empty(result.Stable);
        }

        [Fact]
        public void Changed_Size_Or_Mtime_Restarts_The_Stability_Window()
        {
            FakeLibraryClock clock = new FakeLibraryClock();
            DateTime mtime = clock.UtcNow.AddHours(-2);
            StabilityTracker tracker = new StabilityTracker(new Dictionary<string, FileSnapshot> { { "a.mkv", new FileSnapshot(100, mtime) } });
            List<ScannedFile> grown = new List<ScannedFile> { File("a.mkv", 150, mtime) };

            Assert.Empty(tracker.Evaluate(grown, 10, clock.UtcNow).Stable);
            Assert.Single(tracker.Evaluate(grown, 10, clock.UtcNow).Stable);
        }

        [Fact]
        public void Snapshot_RoundTrips_Through_Disk()
        {
            string path = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"), "snap.json");
            // Sub-second value: a lossy round trip (e.g. via a local-time string) would show up here.
            DateTime written = new DateTime(2026, 5, 6, 7, 8, 9, 789, DateTimeKind.Utc);
            Dictionary<string, FileSnapshot> snapshot = new Dictionary<string, FileSnapshot> { { "x/y.mkv", new FileSnapshot(7, written) } };
            StabilityTracker.Save(path, snapshot);
            Dictionary<string, FileSnapshot> loaded = StabilityTracker.Load(path);
            Assert.Equal(7, loaded["x/y.mkv"].Size);
            Assert.Equal(written, loaded["x/y.mkv"].LastWriteUtc);
            Assert.Equal(DateTimeKind.Utc, loaded["x/y.mkv"].LastWriteUtc.Kind);
        }

        [Fact]
        public void Missing_Snapshot_File_Loads_Empty()
        {
            Assert.Empty(StabilityTracker.Load(Path.Combine(Path.GetTempPath(), "hb-tests", "does-not-exist.json")));
        }
    }
}
