namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    using HandBrake.App.Core.Library.Safety;

    using Xunit;

    public class BackupSpaceBudgetTests
    {
        private static string Touch(string root, string rel, long bytes)
        {
            string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }

        [Fact]
        public void Measures_Every_File_Under_Each_Distinct_Root_Once()
        {
            using TempLibrary lib = new TempLibrary();
            Touch(lib.Root, "a/x.bin", 100);
            Touch(lib.Root, "a/sub/y.bin", 250);
            Touch(lib.Root, "b/z.bin", 40);
            long used = BackupSpaceMeter.MeasureUsedBytes(new List<string> { Path.Combine(lib.Root, "a"), Path.Combine(lib.Root, "a"), Path.Combine(lib.Root, "b") });
            Assert.Equal(390, used);
        }

        [Fact]
        public void Missing_Roots_Count_As_Zero()
        {
            Assert.Equal(0, BackupSpaceMeter.MeasureUsedBytes(new List<string> { Path.Combine(Path.GetTempPath(), "hb-tests", "nope-" + Guid.NewGuid().ToString("N")) }));
            Assert.Equal(0, BackupSpaceMeter.MeasureUsedBytes(null));
        }

        [Fact]
        public void Limit_Zero_Means_Unlimited()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 10_000_000_000, LimitBytes = 0, IncomingBytes = 9_000_000_000 };
            Assert.True(budget.IsUnlimited);
            Assert.True(budget.CanAccept);
        }

        [Fact]
        public void Incoming_Original_Must_Fit_Under_The_Limit()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 900, LimitBytes = 1000, IncomingBytes = 150 };
            Assert.False(budget.CanAccept);
            Assert.Equal(100, budget.FreeBytes);
            budget.IncomingBytes = 100;
            Assert.True(budget.CanAccept);
        }

        [Fact]
        public void HumanReadable_Reports_Gb()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 12L * 1024 * 1024 * 1024 + 500L * 1024 * 1024, LimitBytes = 50L * 1024 * 1024 * 1024, IncomingBytes = 0 };
            Assert.Equal("12.5 GB of 50 GB used", budget.DescribeUsed());
            Assert.Contains("limit reached", budget.DescribeBlocked());
        }
    }
}
