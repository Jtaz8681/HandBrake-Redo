namespace HandBrake.Tests.Library.Attack
{
    using System;
    using System.Diagnostics;
    using System.IO;

    /// <summary>Thin wrapper over cmd.exe builtins for creating reparse points / hardlinks (no P/Invoke).</summary>
    internal static class AttackFs
    {
        public static string Cmd(string arguments)
        {
            if (!System.OperatingSystem.IsWindows()) { return "exit=1 non-windows"; }
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (Process p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return "exit=" + p.ExitCode + " " + output.Trim();
            }
        }

        public static bool TryCreateJunction(string link, string target)
        {
            if (!System.OperatingSystem.IsWindows()) { return false; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            Cmd("mklink /J \"" + link + "\" \"" + target + "\"");
            return Directory.Exists(link);
        }

        public static bool TryCreateSymlink(string link, string target)
        {
            if (!System.OperatingSystem.IsWindows()) { return false; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            Cmd("mklink \"" + link + "\" \"" + target + "\"");
            return File.Exists(link);
        }

        public static bool TryCreateHardlink(string link, string target)
        {
            if (!System.OperatingSystem.IsWindows()) { return false; }   // Windows-only semantics (file locking / mklink / drive roots): self-skips on the Linux Docker runner
            Cmd("mklink /H \"" + link + "\" \"" + target + "\"");
            return File.Exists(link);
        }

        /// <summary>
        /// Wave 3 re-review: a FILE symlink through the managed API, which needs no elevation on Linux (Windows needs elevation
        /// or Developer Mode, so the callers keep their Windows early return). False when this host cannot create one.
        /// </summary>
        public static bool TryCreateFileSymlink(string link, string target)
        {
            try
            {
                File.CreateSymbolicLink(link, target);
                return new FileInfo(link).LinkTarget != null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
            {
                return false;
            }
        }

        /// <summary>Removes a link without touching its target (rmdir on a junction, del on a file link; File.Delete elsewhere, which unlinks the link and never follows it).</summary>
        public static void RemoveLink(string path)
        {
            if (!System.OperatingSystem.IsWindows())
            {
                if (!Directory.Exists(path) && File.Exists(path))
                {
                    File.Delete(path);            // a managed file link; a directory link is left to the TempLibrary disposal, which removes it without descending into it
                }

                return;
            }

            if (Directory.Exists(path))
            {
                Cmd("rmdir \"" + path + "\"");
            }
            else if (File.Exists(path))
            {
                Cmd("del \"" + path + "\"");
            }
        }
    }
}
