namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;

    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Utilities;
    using HandBrake.Interop.Interop.Json.Presets;

    using HandBrakeWPF;
    using HandBrakeWPF.Model.Logging;
    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.EventArgs;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Library;
    using HandBrakeWPF.Services.Logging.EventArgs;
    using HandBrakeWPF.Services.Logging.Interfaces;
    using HandBrakeWPF.Services.Presets.Factories;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Services.Queue.Interfaces;
    using HandBrakeWPF.Services.Scan;
    using HandBrakeWPF.Services.Scan.Model;

    using Xunit;
    using Xunit.Abstractions;

    using MessageLoggedEventArgs = HandBrake.Interop.Interop.Interfaces.EventArgs.MessageLoggedEventArgs;

    /// <summary>
    /// A Fact that only runs with HB_E2E_ENCODE=1: it reads the user's real test media (read-only) and encodes for about half
    /// a minute. Skipped otherwise, so the normal gate stays fast and offline.
    /// </summary>
    public sealed class E2EFactAttribute : FactAttribute
    {
        public const string Switch = "HB_E2E_ENCODE";

        public E2EFactAttribute()
        {
            if (Environment.GetEnvironmentVariable(Switch) != "1")
            {
                this.Skip = "Set " + Switch + "=1 to run: scans ~30 s of F:\\App Ideas\\test media (read-only) through the real LibEncode.";
            }
        }
    }

    /// <summary>
    /// The Part E S14 blocker, reproduced on the real engine: the Library Monitor's encode task for a real episode must
    /// start in libhb and make progress. Before the fix the task had Width/Height/PAR unset, EncodeTaskFactory produced
    /// "width=:height=:", libhb logged "Invalid filter value () for key width" and the worker died with -12.
    /// The scan is the monitor's own (LibScan, background), the task is LibraryEncodeTaskBuilder's and the encode goes
    /// through the real LibEncode/EncodeTaskFactory (in-process libhb instance, the engine the worker process runs).
    /// The test host is portable (portable.ini next to the test assembly) so LibEncode keeps its encode log under the
    /// test output folder instead of the user's %APPDATA%\HandBrake.
    /// </summary>
    [CollectionDefinition("Monitor encode E2E", DisableParallelization = true)]
    public class MonitorEncodeE2eCollection
    {
    }

    [Collection("Monitor encode E2E")]
    public class MonitorEncodeE2ETests
    {
        private const string SourceFile = @"F:\App Ideas\test media\Subfolder1\Subfolder2\Subfolder3\Carrie (2026) - S01E04 - DRAMATIC ARTS.mkv";
        private const string PresetName = "Very Fast 480p30";

        private readonly ITestOutputHelper output;

        public MonitorEncodeE2ETests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [E2EFact]
        public void The_Monitor_Task_For_S01E04_Encodes_With_The_Real_Engine()
        {
            Assert.True(File.Exists(SourceFile), "The Part E test media is not at " + SourceFile);
            Assert.True(Portable.IsPortable(), "The test host must find portable.ini (current directory or the test assembly's folder) so no log is written to the user's %APPDATA%\\HandBrake.");
            Assert.Equal(0, Portable.Initialise());

            string workDirectory = Path.Combine(Portable.GetStorageDirectory(), "monitor-e2e", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(workDirectory);
            string destination = Path.Combine(workDirectory, "Carrie (2026) - S01E04 - e2e.mp4");

            FakeUserSettings settings = new FakeUserSettings();
            CapturingLog log = new CapturingLog();
            FakeLogManager logManager = new FakeLogManager(log);
            StringBuilder evidence = new StringBuilder();
            evidence.AppendLine("Library Monitor encode E2E - " + DateTime.Now.ToString("O", CultureInfo.InvariantCulture));
            evidence.AppendLine("Source: " + SourceFile);
            evidence.AppendLine("Preset: " + PresetName);
            evidence.AppendLine("libhb: " + HandBrake.Interop.Interop.HandBrakeVersionHelper.GetVersion() ?? string.Empty);
            evidence.AppendLine("Portable: " + Portable.IsPortable() + " (cwd " + Environment.CurrentDirectory + ", base " + AppDomain.CurrentDomain.BaseDirectory + ")");

            // 1. Scan exactly as the monitor probes a discovered file.
            LibScan scanner = new LibScan(log, settings, logManager);
            Source scanned = null;
            using (ManualResetEvent scanDone = new ManualResetEvent(false))
            {
                scanner.Scan(new List<string> { SourceFile }, 0, (ok, source) => { scanned = ok ? source : null; scanDone.Set(); }, isBackground: true);
                Assert.True(scanDone.WaitOne(TimeSpan.FromMinutes(10)), "The scan did not complete.");
            }

            Title title = scanned?.Titles.FirstOrDefault(t => t.MainTitle) ?? scanned?.Titles.FirstOrDefault();
            Assert.NotNull(title);
            Assert.True(title.Resolution.Width > 0 && title.Resolution.Height > 0);
            evidence.AppendLine(string.Format(CultureInfo.InvariantCulture, "Title: {0}x{1} PAR {2}:{3} autocrop {4}/{5}/{6}/{7} fps {8:0.###}", title.Resolution.Width, title.Resolution.Height, title.ParVal.Width, title.ParVal.Height, title.AutoCropDimensions.Top, title.AutoCropDimensions.Bottom, title.AutoCropDimensions.Left, title.AutoCropDimensions.Right, title.Fps));

            // 2. Build the monitor's encode task for the preset.
            Preset preset = BuiltInPreset(PresetName);
            BuiltEncodeTask built = new LibraryEncodeTaskBuilder(new TrackSelectionService()).Build(new LibraryDefinition { PresetName = PresetName }, preset, title, destination);
            EncodeTask task = built.Task;
            Assert.True(task.Width > 0 && task.Height > 0, "The task has no size: " + task.Width + "x" + task.Height);
            Assert.False(task.PixelAspectX == 0 && task.PixelAspectY == 0, "The task has a 0:0 PAR");
            evidence.AppendLine(string.Format(CultureInfo.InvariantCulture, "Task: {0}x{1} PAR {2}:{3} display {4} crop {5}/{6}/{7}/{8} max {9}x{10} optimal {11} upscale {12}", task.Width, task.Height, task.PixelAspectX, task.PixelAspectY, task.DisplayWidth, task.Cropping.Top, task.Cropping.Bottom, task.Cropping.Left, task.Cropping.Right, task.MaxWidth, task.MaxHeight, task.OptimalSize, task.AllowUpscaling));
            evidence.AppendLine("ExpectSameResolution: " + built.ExpectSameResolution + ", audio tracks " + built.ExpectedAudioTracks + ", subtitle tracks " + built.ExpectedSubtitleTracks);

            // 3. The real encode: LibEncode -> EncodeTaskFactory -> libhb (the same job JSON the worker process receives).
            LibEncode encode = new LibEncode(settings, logManager, 1, new UnusedPortService());
            List<string> progressLines = new List<string>();
            double maxProgress = 0;
            EncodeCompletedEventArgs completed = null;
            ManualResetEvent completedEvent = new ManualResetEvent(false);
            encode.EncodeStatusChanged += (sender, e) =>
            {
                lock (progressLines)
                {
                    maxProgress = Math.Max(maxProgress, e.PercentComplete);
                    progressLines.Add(string.Format(CultureInfo.InvariantCulture, "[{0:HH:mm:ss}] {1,6:0.00}%  {2,6:0.00} fps  pass {3}/{4}  eta {5}", DateTime.Now, e.PercentComplete, e.CurrentFrameRate, e.Task, e.TaskCount, e.EstimatedTimeLeft));
                }
            };
            encode.EncodeCompleted += (sender, e) =>
            {
                completed = e;
                completedEvent.Set();
            };

            DateTime started = DateTime.Now;
            EventHandler<MessageLoggedEventArgs> onMessage = (sender, e) => { if (!string.IsNullOrEmpty(e.Message)) log.LogMessage(e.Message); };
            HandBrake.Interop.Interop.HandBrakeUtils.MessageLogged += onMessage;   // the app's GlobalLoggingManager does this
            HandBrake.Interop.Interop.HandBrakeUtils.ErrorLogged += onMessage;
            try
            {
                encode.Start(task, PresetName);
                evidence.AppendLine("Encode started: " + encode.IsEncoding);

                // Let it run until it has really encoded something (progress > 0), then a little longer, then stop it.
                DateTime deadline = DateTime.Now.AddSeconds(120);
                while (maxProgress <= 0 && DateTime.Now < deadline && completed == null)
                {
                    Thread.Sleep(250);
                }

                Assert.True(completed == null, "The encode ended by itself with error code " + completed?.ErrorCode + " instead of running. Log:" + Environment.NewLine + log.GetText());   // it must still be running, not failed
                Assert.True(encode.IsEncoding, "The encode is not running. Log:" + Environment.NewLine + log.GetText());
                Thread.Sleep(TimeSpan.FromSeconds(10));
                encode.Stop();
                Assert.True(completedEvent.WaitOne(TimeSpan.FromSeconds(60)), "The encode did not stop.");
            }
            finally
            {
                HandBrake.Interop.Interop.HandBrakeUtils.MessageLogged -= onMessage;
                HandBrake.Interop.Interop.HandBrakeUtils.ErrorLogged -= onMessage;
            }

            TimeSpan ran = DateTime.Now - started;

            // 4. Verdict.
            string[] lines;
            lock (progressLines)
            {
                lines = progressLines.ToArray();
            }

            evidence.AppendLine("Progress samples (" + lines.Length + "):");
            foreach (string line in lines.Where((l, i) => i < 5 || i >= lines.Length - 5))
            {
                evidence.AppendLine("  " + line);
            }

            evidence.AppendLine(string.Format(CultureInfo.InvariantCulture, "Ran {0:0} s, max progress {1:0.00}%, completed with error code {2} ({3}), output {4} bytes.", ran.TotalSeconds, maxProgress, completed.ErrorCode, completed.Successful ? "success" : "stopped/failed", completed.FinalFilesizeInBytes));
            evidence.AppendLine("Encode log (libhb job dump, then the tail):");
            evidence.AppendLine(log.GetHead(16000));
            evidence.AppendLine("  ...");
            evidence.AppendLine(log.GetTail(3000));
            File.WriteAllText(Path.Combine(workDirectory, "evidence.log"), evidence.ToString());
            this.output.WriteLine(evidence.ToString());
            this.output.WriteLine("Evidence: " + Path.Combine(workDirectory, "evidence.log"));

            string engineLog = log.GetText();
            Assert.True(maxProgress > 0, "The encode never reported progress. Log:" + Environment.NewLine + engineLog);
            Assert.NotEqual(-12, completed.ErrorCode);   // the Part E failure: the worker died on the empty geometry
            Assert.Equal(1, completed.ErrorCode);   // stopped by the test: libhb reports the cancel as error 1
            Assert.True(new FileInfo(destination).Length > 0, "The stopped encode left no output file.");

            // What libhb saw: the job dump that read "storage dimensions: 1920 x 960 / pixel aspect ratio: 0 : 0" without any
            // Crop and Scale filter before the fix now carries the resolved geometry and the filter.
            Assert.Contains("+ Crop and Scale (width=720:height=480:", engineLog);
            Assert.Contains("+ storage dimensions: 720 x 480", engineLog);
            Assert.Contains("+ pixel aspect ratio: 4 : 3", engineLog);
            Assert.DoesNotContain("Invalid filter value", engineLog);
        }

        private static Preset BuiltInPreset(string name)
        {
            foreach (HBPresetCategory category in HandBrake.Interop.Interop.HandBrakePresetService.GetBuiltInPresets())
            {
                foreach (HBPreset candidate in category.ChildrenArray)
                {
                    if (candidate.PresetName == name)
                    {
                        Preset preset = JsonPresetFactory.ImportPreset(candidate);
                        preset.IsBuildIn = true;
                        preset.Category = category.PresetName;
                        return preset;
                    }
                }
            }

            throw new InvalidOperationException("There is no built-in preset named '" + name + "'.");
        }

        /* Minimal doubles for the services LibScan/LibEncode need. The encode runs in-process (ProcessIsolationEnabled=false):
           no worker process, no port, and the encode log is the capturing ILog below. */

        private sealed class FakeUserSettings : IUserSettingService
        {
            private readonly Dictionary<string, object> values = new Dictionary<string, object>
            {
                { UserSettingConstants.Verbosity, 1 },
                { UserSettingConstants.PreviewScanCount, 10 },
                { UserSettingConstants.MinScanDuration, 10 },
                { UserSettingConstants.MaxScanDuration, 0 },
                { UserSettingConstants.ProcessIsolationEnabled, false },
                { UserSettingConstants.ExcludedExtensions, new List<string>() },
            };

            public event SettingEventHandler SettingChanged;

            public void SetUserSetting(string name, object value)
            {
                this.values[name] = value;
            }

            public T GetUserSetting<T>(string name)
            {
                if (this.values.TryGetValue(name, out object value))
                {
                    return (T)value;
                }

                return default;
            }

            public void ResetSettingsToDefaults()
            {
            }
        }

        private sealed class FakeLogManager : ILogInstanceManager
        {
            public FakeLogManager(ILog applicationLog)
            {
                this.ApplicationLogInstance = applicationLog;
            }

            public event EventHandler<LogFileEventArgs> LogInstancesChanged;

            public ILog ApplicationLogInstance { get; }

            public void Register(string filename, ILog log, bool isMaster)
            {
            }

            public void Deregister(string filename)
            {
            }

            public void ResetApplicationLog()
            {
            }

            public List<string> GetLogFiles()
            {
                return new List<string>();
            }

            public ILog GetLogInstance(string filename)
            {
                return null;
            }

            public void SetQueue(IQueueService queueService)
            {
            }
        }

        private sealed class UnusedPortService : IPortService
        {
            public int GetOpenPort(int startPort)
            {
                throw new NotSupportedException("In-process encode: no worker port.");
            }

            public void FreePort(int port)
            {
            }
        }

        /// <summary>An ILog that keeps what libhb and the services log, for assertions and the evidence file.</summary>
        private sealed class CapturingLog : ILog
        {
            private readonly StringBuilder text = new StringBuilder();

            public event EventHandler<LogEventArgs> MessageLogged;

            public event EventHandler LogReset;

            public int LogId => 1;

            public string FileName => "monitor-e2e";

            public void ConfigureLogging(string filename, string fullLogPath, bool includeGpuInfo)
            {
            }

            public void LogMessage(string content, bool enableTimeCode = false)
            {
                lock (this.text)
                {
                    this.text.Append(content);
                    if (!content.EndsWith(Environment.NewLine, StringComparison.Ordinal))
                    {
                        this.text.AppendLine();   // libhb hands out one message per callback without a line break
                    }
                }
            }

            public string GetFullLog()
            {
                return this.GetText();
            }

            public List<LogMessage> GetLogMessages()
            {
                return new List<LogMessage>();
            }

            public void Reset()
            {
                lock (this.text)
                {
                    this.text.Clear();
                }

                this.LogReset?.Invoke(this, EventArgs.Empty);
            }

            public void SetId(int id)
            {
            }

            public string GetText()
            {
                lock (this.text)
                {
                    return this.text.ToString();
                }
            }

            public string GetTail(int characters)
            {
                lock (this.text)
                {
                    return this.text.Length <= characters ? this.text.ToString() : this.text.ToString(this.text.Length - characters, characters);
                }
            }

            public string GetHead(int characters)
            {
                lock (this.text)
                {
                    return this.text.Length <= characters ? this.text.ToString() : this.text.ToString(0, characters);
                }
            }

            public void Dispose()
            {
            }
        }
    }
}
