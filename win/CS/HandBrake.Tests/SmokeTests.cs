namespace HandBrake.Tests
{
    using HandBrake.App.Core.Utilities;

    using Xunit;

    public class SmokeTests
    {
        [Fact]
        public void AppCoreIsReferenced()
        {
            Assert.NotNull(DirectoryUtilities.GetUserStoragePath(false));
        }
    }
}
