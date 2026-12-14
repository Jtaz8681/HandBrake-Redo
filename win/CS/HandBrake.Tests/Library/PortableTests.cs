namespace HandBrake.Tests.Library
{
    using System;
    using System.IO;

    using HandBrake.App.Core.Utilities;

    using Xunit;

    /// <summary>
    /// portable.ini is looked up in the working directory first (HandBrake's behaviour so far) and then next to the
    /// executable, so the Run-key autostart ("EthosMediaManager.exe --start-minimized", no working directory) and any launch from
    /// another folder keep a portable install portable instead of switching to the %APPDATA% profile.
    /// </summary>
    public class PortableTests
    {
        private static string NewDirectory(bool withPortableIni)
        {
            string directory = Path.Combine(Path.GetTempPath(), "hb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            if (withPortableIni)
            {
                File.WriteAllText(Path.Combine(directory, "portable.ini"), "storage.dir=cwd" + Environment.NewLine);
            }

            return directory;
        }

        [Fact]
        public void A_Portable_Ini_In_The_Working_Directory_Wins()
        {
            string workingDirectory = NewDirectory(true);
            string executableDirectory = NewDirectory(true);

            Assert.Equal(workingDirectory, Portable.ResolvePortableDirectory(workingDirectory, executableDirectory));
        }

        [Fact]
        public void Without_One_In_The_Working_Directory_The_Executable_Directory_Is_Used()
        {
            string workingDirectory = NewDirectory(false);   // e.g. C:\Windows\System32 for a Run-key start
            string executableDirectory = NewDirectory(true);

            Assert.Equal(executableDirectory, Portable.ResolvePortableDirectory(workingDirectory, executableDirectory));
        }

        [Fact]
        public void The_Same_Directory_For_Both_Still_Resolves()
        {
            string directory = NewDirectory(true);

            Assert.Equal(directory, Portable.ResolvePortableDirectory(directory, directory));
        }

        [Fact]
        public void No_Portable_Ini_Anywhere_Means_Not_Portable()
        {
            Assert.Null(Portable.ResolvePortableDirectory(NewDirectory(false), NewDirectory(false)));
            Assert.Null(Portable.ResolvePortableDirectory(NewDirectory(false), null));
            Assert.Null(Portable.ResolvePortableDirectory(NewDirectory(false), string.Empty));
        }
    }
}
