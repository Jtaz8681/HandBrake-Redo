namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.IO;

    using HandBrakeWPF.Services.Library;

    using Xunit;

    public class LibrarySettingsStoreTests
    {
        [Fact]
        public void Defaults_Are_Safe_Monitor_Off()
        {
            LibrarySettingsStore store = new LibrarySettingsStore(Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N")));
            MonitorSettings settings = store.Load();
            Assert.False(settings.Enabled);
            Assert.False(settings.DryRun);
            Assert.Empty(settings.Libraries);
        }

        [Fact]
        public void RoundTrips()
        {
            LibrarySettingsStore store = new LibrarySettingsStore(Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N")));
            MonitorSettings settings = store.Load();
            settings.Enabled = true;
            settings.Libraries.Add(new HandBrake.App.Core.Library.Model.LibraryDefinition { Name = "Movies", RootPath = @"Z:\Movies", BackupRootPath = @"Z:\Backups" });
            store.Save(settings);
            MonitorSettings back = store.Load();
            Assert.True(back.Enabled);
            Assert.Single(back.Libraries);
            Assert.Equal("Movies", back.Libraries[0].Name);
        }

        [Fact]
        public void Corrupt_File_Does_Not_Throw()
        {
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "libraries.json"), "garbage {");
            LibrarySettingsStore store = new LibrarySettingsStore(dir);
            Assert.False(store.Load().Enabled);
        }

        [Fact]
        public void Locked_Settings_File_Returns_Defaults_And_Keeps_The_File()
        {
            string dir = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "libraries.json");
            const string original = "{\"SchemaVersion\":1,\"Enabled\":true,\"DryRun\":false,\"StartWithWindows\":false,\"DefaultBackupRootPath\":\"\",\"BackupLimitGb\":0,\"Libraries\":[]}";
            File.WriteAllText(path, original);
            LibrarySettingsStore store = new LibrarySettingsStore(dir);

            using (FileStream held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                MonitorSettings locked = store.Load();               // sharing violation must not throw
                Assert.False(locked.Enabled);                       // monitor off
                Assert.False(locked.DryRun);
                Assert.Empty(locked.Libraries);
                Assert.Single(Directory.GetFiles(dir));             // not renamed away as ".corrupt-*"
            }

            Assert.Equal(original, File.ReadAllText(path));         // byte-for-byte untouched
            Assert.True(store.Load().Enabled);                      // readable again once the lock is released
        }
    }
}
