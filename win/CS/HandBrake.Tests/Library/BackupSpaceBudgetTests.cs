namespace HandBrake.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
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
            Assert.Equal("12.5 GB of 50.0 GB used", budget.DescribeUsed());
            Assert.Contains("limit reached", budget.DescribeBlocked());
        }

        // ---------------------------------------------------------------- fail-closed budget (Wave 2 review)

        [Fact]
        public void Negative_Incoming_Bytes_Never_Unblock_An_Over_Limit_Budget()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 100, LimitBytes = 50, IncomingBytes = -200 };
            Assert.False(budget.CanAccept);
            Assert.Equal(0L, budget.FreeBytes);
        }

        [Theory]
        [InlineData(long.MaxValue, 50L, long.MaxValue)]        // used + incoming wraps around
        [InlineData(long.MaxValue - 1, long.MaxValue, long.MaxValue)]
        [InlineData(1L, long.MaxValue, long.MaxValue)]          // used + incoming overflows past long.MaxValue
        public void Overflowing_Used_Or_Incoming_Bytes_Never_Unblock_The_Budget(long used, long limit, long incoming)
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = used, LimitBytes = limit, IncomingBytes = incoming };
            Assert.False(budget.CanAccept);
            Assert.False(budget.IsUnlimited);
        }

        [Fact]
        public void Negative_Limit_Blocks_Instead_Of_Meaning_Unlimited()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 500, LimitBytes = -1, IncomingBytes = 1000 };
            Assert.False(budget.IsUnlimited);                                  // only exactly 0 means "no limit"
            Assert.False(budget.CanAccept);                                    // a corrupt negative limit pauses conversions (fail-closed)
            Assert.Equal(0L, budget.FreeBytes);
            Assert.DoesNotContain("no limit", budget.DescribeUsed());
            Assert.Contains("limit reached", budget.DescribeBlocked());
        }

        [Fact]
        public void Sub_Gigabyte_Limit_Is_Not_Rounded_Down_To_Zero_Gb()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 100L * 1024 * 1024, LimitBytes = 500L * 1024 * 1024, IncomingBytes = 0 };
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, "{0:F1} GB of {1:F1} GB used", (100L * 1024 * 1024) / 1073741824.0, (500L * 1024 * 1024) / 1073741824.0), budget.DescribeUsed());
            Assert.Equal("0.1 GB of 0.5 GB used", budget.DescribeUsed());       // was "0.1 GB of 0 GB used" with F0
        }

        [Fact]
        public void DescribeUsed_Is_Independent_Of_The_Current_Culture()
        {
            BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = 12L * 1024 * 1024 * 1024 + 500L * 1024 * 1024, LimitBytes = 0, IncomingBytes = 0 };
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");        // decimal comma would render "12,5 GB"
                Assert.Equal("12.5 GB used (no limit)", budget.DescribeUsed());
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        // ---------------------------------------------------------------- root normalisation (Wave 2 review)

        [Fact]
        public void Root_With_A_Trailing_Separator_Is_Counted_Once()
        {
            using TempLibrary lib = new TempLibrary();
            string root = Path.Combine(lib.Root, "a");
            Touch(lib.Root, "a/x.bin", 100);
            Assert.Equal(100, BackupSpaceMeter.MeasureUsedBytes(new List<string> { root, root }));
            Assert.Equal(100, BackupSpaceMeter.MeasureUsedBytes(new List<string> { root, root + Path.DirectorySeparatorChar }));
        }

        [Fact]
        public void Malformed_Root_Is_Skipped_Without_Aborting_The_Other_Roots()
        {
            using TempLibrary lib = new TempLibrary();
            Touch(lib.Root, "a/x.bin", 100);
            Touch(lib.Root, "b/y.bin", 250);
            string a = Path.Combine(lib.Root, "a");
            string b = Path.Combine(lib.Root, "b");

            Assert.Equal(350, BackupSpaceMeter.MeasureUsedBytes(new List<string> { a, "bad\0path", b }));   // the roots after the malformed one are still measured
            Assert.Equal(350, BackupSpaceMeter.MeasureUsedBytes(new List<string> { "bad\0path", b, a }));
            Assert.Equal(0, BackupSpaceMeter.MeasureUsedBytes(new List<string> { "bad\0path" }));
        }
    }
}
