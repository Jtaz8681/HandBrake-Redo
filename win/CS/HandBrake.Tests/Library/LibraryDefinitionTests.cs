namespace HandBrake.Tests.Library
{
    using System.Text.Json;

    using HandBrake.App.Core.Library.Model;

    using Xunit;

    public class LibraryDefinitionTests
    {
        [Fact]
        public void Defaults_AreSafe()
        {
            LibraryDefinition def = new LibraryDefinition();
            Assert.Equal(-1, def.MaxDepth);
            Assert.Equal(30, def.BackupRetentionDays);
            Assert.Equal(10, def.StabilityMinutes);
            Assert.True(def.SkipIfAlreadyCompliant);
            Assert.Contains("mkv", def.VideoExtensions);
        }

        [Fact]
        public void Json_RoundTrips()
        {
            LibraryDefinition def = new LibraryDefinition { Name = "Movies", RootPath = @"\\nas\media\Movies", MaxDepth = 2 };
            string json = JsonSerializer.Serialize(def);
            LibraryDefinition back = JsonSerializer.Deserialize<LibraryDefinition>(json);
            Assert.Equal("Movies", back.Name);
            Assert.Equal(2, back.MaxDepth);
            Assert.NotEqual(System.Guid.Empty, back.Id);
        }
    }
}
