// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryMonitorService.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The Library Monitor orchestration loop: scan -> stability -> probe -> decision -> queue -> verify -> replace -> retention,
//   with the backup space budget enforced before queueing and again before replace.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Library
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    using HandBrake.App.Core.Utilities;
    using HandBrake.App.Core.Library;
    using HandBrake.App.Core.Library.Decisions;
    using HandBrake.App.Core.Library.Journal;
    using HandBrake.App.Core.Library.Model;
    using HandBrake.App.Core.Library.Safety;
    using HandBrake.App.Core.Library.Scanning;
    using HandBrake.App.Core.Library.Verification;

    using HandBrake.Interop.Interop;

    using HandBrakeWPF.Services.Encode.EventArgs;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Library.Interfaces;
    using HandBrakeWPF.Services.Logging.Interfaces;
    using HandBrakeWPF.Services.Presets.Interfaces;
    using HandBrakeWPF.Services.Presets.Model;
    using HandBrakeWPF.Services.Queue.Interfaces;
    using HandBrakeWPF.Services.Queue.Model;
    using HandBrakeWPF.Services.Scan.Model;
    using HandBrakeWPF.Helpers;

    public sealed class LibraryMonitorService : ILibraryMonitorService
    {
        private const int ProbeBudgetPerCycle = 200;

        private readonly IQueueService queue;

        private readonly IPresetService presets;

        private readonly IMediaProber prober;

        private readonly LibraryEncodeTaskBuilder taskBuilder;

        private readonly ILibraryClock clock;

        private readonly ILog log;

        private readonly INotificationService notifications;

        private readonly LibrarySettingsStore settingsStore;

        private readonly LibraryJournalStore journalStore;

        private readonly object stateLock = new object();

        private readonly SemaphoreSlim cycleGate = new SemaphoreSlim(1, 1);

        // Written by Start/SaveLibrary/RemoveLibrary/ScanNow (UI thread) and read by the timer callback and the scan
        // cycles (pool threads): concurrent collections, never an unsynchronized Dictionary enumeration race.
        private readonly ConcurrentDictionary<Guid, LibraryJournal> journals = new ConcurrentDictionary<Guid, LibraryJournal>();

        private readonly ConcurrentDictionary<Guid, DateTime> nextScanUtc = new ConcurrentDictionary<Guid, DateTime>();

        private readonly ConcurrentDictionary<Guid, DateTime> lastRetentionUtc = new ConcurrentDictionary<Guid, DateTime>();

        private Timer timer;

        private bool started;

        /// <summary>True while Start()'s background journal recovery runs: scan cycles wait for it (and retry in 30 s).</summary>
        private volatile bool recovering;

        private bool backupSpaceBlocked;

        /// <summary>True from the toast of a pause until the budget accepts again (SetBackupSpaceBlocked(false)): one toast per pause episode.</summary>
        private bool backupLimitToastSent;

        private long cachedBackupUsedBytes;

        private DateTime backupMeasuredUtc = DateTime.MinValue;

        public LibraryMonitorService(IQueueService queue, IPresetService presets, IMediaProber prober, LibraryEncodeTaskBuilder taskBuilder, ILibraryClock clock, ILog log, INotificationService notifications)
        {
            this.queue = queue;
            this.presets = presets;
            this.prober = prober;
            this.taskBuilder = taskBuilder;
            this.clock = clock;
            this.log = log;
            this.notifications = notifications;
            string monitorDirectory = Path.Combine(DirectoryUtilities.GetUserStoragePath(HandBrakeVersionHelper.IsNightly()), "library-monitor");
            this.settingsStore = new LibrarySettingsStore(monitorDirectory);
            this.journalStore = new LibraryJournalStore(monitorDirectory);
            MonitorSettings settings = this.settingsStore.Load();
            this.settingsEnabled = settings.Enabled;
            this.settingsDryRun = settings.DryRun;
            this.startWithWindows = settings.StartWithWindows;
            this.backupLimitGb = settings.BackupLimitGb;
            this.defaultBackupRootPath = settings.DefaultBackupRootPath ?? string.Empty;
            this.Libraries = settings.Libraries;
        }

        private long backupLimitGb;

        private string defaultBackupRootPath;

        public bool BackupSpaceBlocked => this.backupSpaceBlocked;

        public long BackupLimitGb
        {
            get => this.backupLimitGb;
            set
            {
                this.backupLimitGb = Math.Max(0, value);
                this.backupMeasuredUtc = DateTime.MinValue;
                this.PersistSettings();
                this.NotifyOfBackupState();
                this.RefreshBackupBudgetCache();   // the usage under the new limit is measured off the UI thread and announced when ready
            }
        }

        public string DefaultBackupRootPath
        {
            get => this.defaultBackupRootPath;
            set { this.defaultBackupRootPath = value ?? string.Empty; this.PersistSettings(); this.NotifyOfBackupState(); }
        }

        /// <summary>
        /// The backup usage as text. Never measures: walking the backup folders can take seconds on a large or NAS tree, and
        /// the monitor window reads this on the UI thread on every refresh. The cache is kept fresh by the timer
        /// (<see cref="RefreshBackupBudgetCache"/>) and by the decisions that enforce the limit (<see cref="CurrentBudget"/>).
        /// </summary>
        public string BackupUsageText
        {
            get
            {
                BackupSpaceBudget budget = new BackupSpaceBudget { UsedBytes = this.cachedBackupUsedBytes, LimitBytes = this.backupLimitGb * 1024L * 1024L * 1024L, IncomingBytes = 0 };
                return this.backupSpaceBlocked ? budget.DescribeBlocked() : budget.DescribeUsed();
            }
        }

        // ---------------------------------------------------------------- backup space budget (invariant 12)

        /// <summary>
        /// The budget a decision (queue, replace) is made against. Pool threads only: a stale cache (older than 2 minutes)
        /// is re-measured here, which can take seconds on a slow backup tree.
        /// </summary>
        private BackupSpaceBudget CurrentBudget(long incomingBytes)
        {
            if (this.backupLimitGb > 0 && (this.backupMeasuredUtc == DateTime.MinValue || this.clock.UtcNow - this.backupMeasuredUtc > TimeSpan.FromMinutes(2)))
            {
                this.MeasureBackupUsage();
            }

            return new BackupSpaceBudget { UsedBytes = this.cachedBackupUsedBytes, LimitBytes = this.backupLimitGb * 1024L * 1024L * 1024L, IncomingBytes = incomingBytes };
        }

        private void MeasureBackupUsage()
        {
            this.cachedBackupUsedBytes = BackupSpaceMeter.MeasureUsedBytes(this.Libraries.Select(l => l.BackupRootPath));
            this.backupMeasuredUtc = this.clock.UtcNow;
        }

        /// <summary>
        /// Keeps the budget cache fresh from the timer (a pool thread) whenever a limit is set, so the monitor window's
        /// <see cref="BackupUsageText"/> is current without the UI thread ever walking the backup folders. The window
        /// re-reads it on every Changed event, and with a 15-minute scan interval and nothing to queue the UI thread was
        /// the only measurer. Refreshes at one minute, half the staleness the decisions accept, so they hit the cache too.
        /// A changed figure is announced. <paramref name="force"/> re-measures now whatever the cache's age or the limit
        /// (a replace, a retention pass, a delete-all or a library added/removed changed what the folders hold); the
        /// timer-driven refresh keeps its limit so a user without a limit never pays for the walk.
        /// </summary>
        private void RefreshBackupBudgetCache(bool force = false)
        {
            if (!this.started || (this.backupLimitGb <= 0 && !force))
            {
                return;
            }

            if (!force && this.backupMeasuredUtc != DateTime.MinValue && this.clock.UtcNow - this.backupMeasuredUtc <= TimeSpan.FromSeconds(60))
            {
                return;   // still fresh
            }

            long before = Interlocked.Read(ref this.cachedBackupUsedBytes);
            _ = Task.Run(() =>
            {
                try
                {
                    this.MeasureBackupUsage();
                    if (Interlocked.Read(ref this.cachedBackupUsedBytes) != before)
                    {
                        this.NotifyOfBackupState();
                    }
                }
                catch (Exception e)
                {
                    this.log.LogMessage("Library Monitor: backup usage refresh failed: " + e.Message);
                }
            });
        }

        /// <summary>
        /// Applies a known change to the cached usage at once (the original just moved into the backup folder, a backup
        /// was just deleted) and announces it, so "x GB of y GB used" is right when the user looks, not a minute later.
        /// <see cref="RefreshBackupBudgetCache(bool)"/> then re-measures to stay exact.
        /// </summary>
        private void AdjustCachedBackupUsage(long deltaBytes)
        {
            if (deltaBytes != 0)
            {
                Interlocked.Add(ref this.cachedBackupUsedBytes, deltaBytes);
            }

            this.NotifyOfBackupState();
            this.RefreshBackupBudgetCache(force: true);
        }

        /// <summary>
        /// Raises or clears the paused state. The banner and the log line follow every change; the toast is sent once per
        /// pause episode: it is re-armed only when the budget accepted again and a job was actually placed (<see cref="SetBackupSpaceBlocked(bool, BackupSpaceBudget)"/>
        /// with false), so a delete-all that frees nothing (the backups belong to a removed library) does not toast again.
        /// </summary>
        private void SetBackupSpaceBlocked(bool blocked, BackupSpaceBudget budget)
        {
            if (blocked == this.backupSpaceBlocked)
            {
                return;
            }

            this.backupSpaceBlocked = blocked;
            if (blocked)
            {
                string message = budget.DescribeBlocked();
                this.log.LogMessage("Library Monitor: " + message);
                if (!this.backupLimitToastSent)
                {
                    this.backupLimitToastSent = true;
                    try { this.notifications.SendNotification("Ethos Media Manager Library Monitor", message); } catch (Exception e) { this.log.LogMessage("Library Monitor: notification failed: " + e.Message); }
                }
            }
            else
            {
                this.backupLimitToastSent = false;
            }

            this.NotifyOfBackupState();
        }

        private void NotifyOfBackupState() => this.Changed?.Invoke(this, new LibraryChangedEventArgs { Message = "Backup: " + this.BackupUsageText });

        /// <summary>A symbolic link is never our verified output: File.Exists is true for a dangling link on .NET 10 Linux, LinkTarget is the reliable test.</summary>
        private bool IsSymbolicLink(string path)
        {
            try
            {
                return new FileInfo(path).LinkTarget != null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                this.log.LogMessage("Library Monitor: could not inspect " + path + " for a symbolic link; treating it as a regular file: " + e.Message);
                return false;
            }
        }

        /// <summary>Re-attempts the replace for jobs held back by the backup limit once space is available.</summary>
        private void RetryAwaitingBackupSpace(LibraryDefinition library)
        {
            if (this.IsDryRun)
            {
                return; // a replace writes to the library: dry run keeps waiting, the verified temp stays parked
            }

            LibraryJournal journal = this.journals[library.Id];
            foreach (LibraryJob job in journal.Jobs.Where(j => j.State == JobState.AwaitingBackupSpace).ToList())
            {
                if (!File.Exists(job.TempOutputPath) || IsSymbolicLink(job.TempOutputPath))   // a dangling symlink passes File.Exists on .NET 10 Linux
                {
                    job.Transition(JobState.Review, "The verified output disappeared while waiting for backup space.", this.clock.UtcNow);
                    continue;
                }

                BackupSpaceBudget budget = this.CurrentBudget(job.SourceSize);
                if (!budget.CanAccept)
                {
                    this.SetBackupSpaceBlocked(true, budget);
                    job.StatusMessage = "Waiting for backup space: " + budget.DescribeUsed();
                    continue;
                }

                this.SetBackupSpaceBlocked(false, budget);
                this.Replace(library, journal, job);
            }

            this.journalStore.Save(journal);
        }

        private bool settingsEnabled;

        private bool settingsDryRun;

        public bool IsEnabled
        {
            get => this.settingsEnabled;
            set { this.settingsEnabled = value; this.PersistSettings(); this.Changed?.Invoke(this, new LibraryChangedEventArgs { Message = value ? "Monitoring enabled" : "Monitoring disabled" }); }
        }

        public bool IsDryRun
        {
            get => this.settingsDryRun;
            set { this.settingsDryRun = value; this.PersistSettings(); this.Changed?.Invoke(this, new LibraryChangedEventArgs { Message = value ? "Dry run on" : "Dry run off" }); }
        }

        public bool IsRunning => this.started;

        private bool startWithWindows;

        public bool StartWithWindows
        {
            get => this.startWithWindows;
            set
            {
                this.startWithWindows = value;
                this.PersistSettings();

                // Only this switch touches the registry: the Run entry is not rewritten on every unrelated setting change.
                this.ApplyAutostart();
                this.Changed?.Invoke(this, new LibraryChangedEventArgs { Message = value ? "Start with Windows on" : "Start with Windows off" });
            }
        }

        public string StatusText => !this.started ? "Stopped" : !this.IsEnabled ? "Monitoring is off" : this.backupSpaceBlocked ? "PAUSED — " + this.BackupUsageText : this.IsDryRun ? "Dry run (no files are changed)" : "Monitoring";

        public IReadOnlyList<LibraryDefinition> Libraries { get; private set; }

        public event EventHandler<LibraryChangedEventArgs> Changed;

        public DateTime? NextScanUtc(Guid libraryId) => this.nextScanUtc.TryGetValue(libraryId, out DateTime t) ? t : null;

        // ---------------------------------------------------------------- lifecycle

        public void Start()
        {
            lock (this.stateLock)
            {
                if (this.started)
                {
                    return;
                }

                this.started = true;
            }

            this.log.LogMessage("Library Monitor: starting (monitoring " + (this.IsEnabled ? "ON" : "off") + ", dry run " + (this.IsDryRun ? "ON" : "off") + ")");

            // Follow the queue and start the timer at once. The journals are loaded and recovered off the UI thread
            // (RecoverReplacing may move a multi-GB original across volumes); scan cycles wait for that to finish.
            this.queue.EncodeCompleted += this.OnEncodeCompleted;
            this.timer = new Timer(_ => this.OnTimer(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));

            if (this.recovering)
            {
                return; // a recovery started by an earlier Start() is still running and covers every library
            }

            this.recovering = true;
            LibraryDefinition[] libraries = this.Libraries.ToArray();
            _ = Task.Run(() =>
            {
                try
                {
                    foreach (LibraryDefinition library in libraries)
                    {
                        this.RecoverLibrary(library);
                    }
                }
                catch (Exception e)
                {
                    this.log.LogMessage("Library Monitor: startup recovery failed: " + e);
                }
                finally
                {
                    this.recovering = false;
                }
            });
        }

        /// <summary>Loads and recovers one library's journal; schedules its first scan. Runs on a pool thread.</summary>
        private void RecoverLibrary(LibraryDefinition library)
        {
            // A journal that cannot be read is fail-stop by design (LibraryJournalStore.Load): that library is not run
            // this session, instead of crashing the application or re-processing every file from an empty journal.
            try
            {
                LibraryJournal journal = this.journalStore.Load(library.Id);

                // HandBrake restores the tasks that were in its queue when the application closed (an interrupted one
                // as an Error entry). Recovery below requeues those jobs WITHOUT their task, so the restored entries are
                // stale: left alone they sit in the Queue window beside the monitor's new task, and retried by hand they
                // produce an output no journal job matches (an orphan .hbpart). Collected before recovery, removed after.
                HashSet<string> staleTaskIds = StaleQueueTaskIds(journal);
                this.journals[library.Id] = journal;
                RecoveryReport report = RecoveryService.Recover(journal, this.clock.UtcNow, m => this.log.LogMessage("Library Monitor: " + m));
                if (report.Resolved + report.Requeued > 0)
                {
                    this.journalStore.Save(journal);
                    this.log.LogMessage(string.Format("Library Monitor: {0} - recovered {1}, restored {2}, requeued {3}", library.Name, report.Resolved, report.OriginalsRestored, report.Requeued));
                }

                this.RemoveStaleQueueTasks(staleTaskIds);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException || e is ArgumentException)
            {
                this.journals.TryRemove(library.Id, out LibraryJournal _);
                this.log.LogMessage("Library Monitor: library '" + library.Name + "' is skipped this session; its journal could not be loaded or recovered: " + e.Message);
                return;
            }

            // ScanOnStartup is honoured: a library that does not want a start-up scan is first scanned after its interval.
            this.nextScanUtc[library.Id] = library.ScanOnStartup ? this.clock.UtcNow : this.clock.UtcNow.AddMinutes(library.ScanIntervalMinutes);
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = library.Id, Message = "recovered" });
        }

        /// <summary>
        /// The queue task ids of the journal's jobs that recovery is about to resolve or requeue (and therefore orphan in
        /// HandBrake's queue). Terminal jobs keep their id as provenance and their tasks are never restored.
        /// </summary>
        private static HashSet<string> StaleQueueTaskIds(LibraryJournal journal)
        {
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LibraryJob job in journal.Jobs)
            {
                if (!string.IsNullOrEmpty(job.QueueTaskId)
                    && (job.State == JobState.Queued || job.State == JobState.Verifying || job.State == JobState.Replacing || job.State == JobState.AwaitingBackupSpace))
                {
                    ids.Add(job.QueueTaskId);
                }
            }

            return ids;
        }

        /// <summary>Removes the queue tasks recovery has orphaned. The queue collection is only mutated on the UI thread.</summary>
        private void RemoveStaleQueueTasks(HashSet<string> staleTaskIds)
        {
            if (staleTaskIds.Count == 0)
            {
                return;
            }

            try
            {
                ThreadHelper.OnUIThread(() =>
                {
                    int removed = 0;
                    foreach (QueueTask task in this.queue.Queue.Where(t => !string.IsNullOrEmpty(t.TaskId) && staleTaskIds.Contains(t.TaskId)).ToList())
                    {
                        this.queue.Remove(task);
                        removed++;
                    }

                    if (removed > 0)
                    {
                        this.log.LogMessage("Library Monitor: removed " + removed + " restored queue task(s) of jobs that were interrupted; they are requeued by the monitor.");
                    }
                });
            }
            catch (Exception e)
            {
                this.log.LogMessage("Library Monitor: could not remove an interrupted job's restored queue task: " + e.Message);
            }
        }

        public void Stop()
        {
            lock (this.stateLock)
            {
                if (!this.started)
                {
                    return;
                }

                this.started = false;
            }

            this.queue.EncodeCompleted -= this.OnEncodeCompleted;
            this.timer?.Dispose();
            this.timer = null;

            // Never make the UI thread wait on a scan cycle: the cycle may itself be blocked in a Dispatcher.Invoke for the
            // queue, which would be a guaranteed hang at exit. A cycle that is still running finishes on its own: it
            // re-checks `started` before every side effect (and inside the UI-dispatched queue Add), and every journal was
            // saved before every side effect, so nothing is lost by not waiting.
            if (this.cycleGate.CurrentCount == 0)
            {
                this.log.LogMessage("Library Monitor: a scan cycle is still running; it finishes on its own (journals are saved before every side effect).");
            }

            this.MarkEncodesStoppedByClosing();
            this.FlushAll();
            this.log.LogMessage("Library Monitor: stopped");
        }

        /// <summary>
        /// Runs while the queue is still encoding (the queue is stopped after the monitor): a job whose task is encoding
        /// now is interrupted by closing the application, which is not a failed attempt. The next start's recovery
        /// requeues it without spending one (three ordinary closes would otherwise send the job to Review).
        /// </summary>
        private void MarkEncodesStoppedByClosing()
        {
            DateTime now = this.clock.UtcNow;
            foreach (LibraryJournal journal in this.journals.Values.ToList())
            {
                // Under the journal's lock: a scan cycle that outlives Stop() adds to journal.Jobs under the same lock, and
                // an enumeration racing that add throws.
                lock (journal)
                {
                    foreach (LibraryJob job in journal.Jobs.Where(j => j.State == JobState.Queued && !string.IsNullOrEmpty(j.QueueTaskId)).ToList())
                    {
                        string taskId = job.QueueTaskId;
                        bool running = this.QueueHas(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase)
                                                          && (t.Status == QueueItemStatus.InProgress || t.Status == QueueItemStatus.Paused));

                        // A task that was still Waiting never encoded a frame: the close removed it from the queue before
                        // it started, which must not cost an attempt either (three ordinary closes with a paused queue
                        // would otherwise send the job to Review).
                        bool waiting = !running && this.QueueHas(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase)
                                                                      && t.Status == QueueItemStatus.Waiting);
                        if (!running && !waiting)
                        {
                            continue;
                        }

                        job.StoppedAtShutdown = true;
                        job.History.Add(new JobEvent
                        {
                            TimestampUtc = now,
                            State = job.State,
                            Message = running
                                ? "Encode stopped by the application closing; resumed after restart."
                                : "Queued by the monitor and removed by the application closing before it started; resumed after restart.",
                        });
                    }
                }
            }
        }

        public void Dispose() => this.Stop();

        // ---------------------------------------------------------------- scan cycle

        private void OnTimer()
        {
            // A System.Threading.Timer callback must never let an exception out: it is unhandled on a pool thread and
            // terminates the process.
            try
            {
                this.RunDueScans();
                this.RefreshBackupBudgetCache();
            }
            catch (Exception e)
            {
                this.log.LogMessage("Library Monitor: timer tick failed: " + e);
            }
        }

        private void RunDueScans()
        {
            if (!this.started || !this.IsEnabled)
            {
                return;
            }

            DateTime now = this.clock.UtcNow;
            LibraryDefinition[] due = this.Libraries.Where(l => l.Enabled && (!this.nextScanUtc.TryGetValue(l.Id, out DateTime t) || t <= now)).ToArray();
            foreach (LibraryDefinition library in due)
            {
                this.nextScanUtc[library.Id] = now.AddMinutes(library.ScanIntervalMinutes);
                Guid id = library.Id;
                _ = Task.Run(() => this.RunCycleSafe(id));
            }
        }

        private void RunCycleSafe(Guid libraryId)
        {
            if (this.recovering)
            {
                // The journals are still being recovered at startup: come back at the next tick.
                this.nextScanUtc[libraryId] = this.clock.UtcNow.AddSeconds(30);
                return;
            }

            if (!this.cycleGate.Wait(0))
            {
                // Another library's cycle is running. The tick already advanced this library's next scan by a full
                // interval: pull it back so it is served at the next tick instead of starving behind N - 1 other libraries.
                this.nextScanUtc[libraryId] = this.clock.UtcNow.AddSeconds(30);
                return;
            }

            try
            {
                if (!this.journals.TryGetValue(libraryId, out LibraryJournal _))
                {
                    return; // the library was removed, or its journal could not be loaded at Start()
                }

                LibraryDefinition library = this.Libraries.FirstOrDefault(l => l.Id == libraryId);
                if (library == null || !library.Enabled || !this.started || !this.IsEnabled)
                {
                    return;
                }

                this.RunCycle(library);
                this.ReconcileQueue(library);
                this.RetryAwaitingBackupSpace(library);
                this.TryQueueNext(library);
                this.RunRetentionIfNeeded(library);
            }
            catch (Exception e)
            {
                this.log.LogMessage("Library Monitor: cycle failed for " + libraryId + ": " + e);
            }
            finally
            {
                this.cycleGate.Release();
                this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = libraryId, Message = "scan complete" });
            }
        }

        private void RunCycle(LibraryDefinition library)
        {
            LibraryJournal journal = this.journals[library.Id];
            List<string> accessErrors = new List<string>();
            IReadOnlyList<ScannedFile> candidates = LibraryScanner.Enumerate(library, d => accessErrors.Add(d));
            foreach (string dir in accessErrors.Take(5))
            {
                this.log.LogMessage("Library Monitor: could not read folder " + dir);
            }

            // Stability: a file must look identical to the previous scan and be old enough.
            // An unreadable snapshot only makes this cycle stricter (every file is deferred once): never a stall.
            Dictionary<string, FileSnapshot> previous = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
            try
            {
                previous = StabilityTracker.Load(this.journalStore.GetSnapshotPath(library.Id));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is JsonException)
            {
                this.log.LogMessage("Library Monitor: ignoring the previous scan snapshot of '" + library.Name + "': " + e.Message);
            }

            StabilityResult stability = new StabilityTracker(previous).Evaluate(candidates, library.StabilityMinutes, this.clock.UtcNow);
            StabilityTracker.Save(this.journalStore.GetSnapshotPath(library.Id), stability.NextSnapshot);

            int probed = 0;
            foreach (ScannedFile file in stability.Stable)
            {
                if (probed >= ProbeBudgetPerCycle || !this.started || !this.IsEnabled || this.queue.IsProcessing)
                {
                    break; // probes share the singleton scanner: never on top of an encode, and only a bounded number per cycle
                }

                if (JournalIndex.IsProcessed(journal, file, library.PresetName))
                {
                    continue;
                }

                // Skip files inside any library's backup folder (misconfiguration guard; the validator forbids overlap too).
                if (this.Libraries.Any(l => !string.IsNullOrEmpty(l.BackupRootPath) && LibraryDefinitionValidator.IsInside(file.Path, l.BackupRootPath)))
                {
                    continue;
                }

                // Don't touch a file the user is already encoding by hand (a completed/failed task for it does not count:
                // those stay in the Queue window and would otherwise hide the file from the monitor forever).
                if (this.QueueHas(t => IsLiveTask(t) && string.Equals(t.ScannedSourcePath, file.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                // One dry-run entry per file identity: later dry-run cycles reuse it instead of appending (no probe needed).
                if (this.IsDryRun && journal.FindDryRunSkip(file) != null)
                {
                    continue;
                }

                ProbedMedia probe = this.prober.Probe(file.Path, TimeSpan.FromMinutes(10));
                probed++;

                // Content identity, re-checked before replace. A file that cannot be read right now (copy in progress, locked)
                // is left for the next scan instead of aborting the whole cycle.
                string fingerprint;
                try
                {
                    fingerprint = ReplaceRequest.DefaultSourceFingerprint(file.Path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    this.log.LogMessage("Library Monitor: could not read " + file.Path + " for its identity check; trying again next scan: " + e.Message);
                    continue;
                }

                LibraryJob job;
                lock (journal)
                {
                    // The UI thread snapshots the job list (GetJobs) while this cycle adds to it.
                    job = journal.Add(file, library.PresetName, this.clock.UtcNow);
                }

                job.RelativePath = file.RelativePath;
                job.SourceProbe = probe;
                job.SourceFingerprint = fingerprint;

                Preset preset = this.presets.GetPreset(library.PresetName);
                if (preset?.Task?.VideoEncoder == null)
                {
                    job.Transition(JobState.Review, "Preset '" + library.PresetName + "' is missing or has no video encoder.", this.clock.UtcNow);
                    continue;
                }

                string extension = ContainerExtension(preset.Task);
                Decision decision = DecisionEngine.Evaluate(library, file, probe, preset.Task.VideoEncoder.ShortName, extension);
                if (decision.Kind == DecisionKind.Skip)
                {
                    job.Transition(JobState.Skipped, decision.Reason, this.clock.UtcNow);
                    job.CompletedUtc = this.clock.UtcNow;
                }
                else if (decision.Kind == DecisionKind.Review)
                {
                    job.Transition(JobState.Review, decision.Reason, this.clock.UtcNow);
                }
                else if (this.IsDryRun)
                {
                    job.DryRun = true;
                    job.Transition(JobState.Skipped, "Dry run: would convert (" + decision.Reason + ")", this.clock.UtcNow);
                    job.CompletedUtc = this.clock.UtcNow;
                }
                else
                {
                    job.Transition(JobState.Discovered, "Will convert: " + decision.Reason, this.clock.UtcNow);
                }
            }

            lock (journal)
            {
                journal.Prune(this.clock.UtcNow, TimeSpan.FromDays(30));
            }

            this.journalStore.Save(journal);
        }

        /// <summary>
        /// The file extension of the preset's container. Same rule as the GUI's browse-file extension
        /// (SummaryViewModel.SetExtension) and <see cref="LibraryEncodeTaskBuilder"/>: the enum name in lower case.
        /// (EnumHelper.GetShortName returns libhb's muxer name "av_mkv", which is not a file extension.)
        /// </summary>
        private static string ContainerExtension(EncodeTask task) => task.OutputFormat.ToString().ToLowerInvariant();

        // ---------------------------------------------------------------- queue handoff

        /// <summary>
        /// Whether the encode queue holds a task matching <paramref name="match"/>. The queue is an ObservableCollection the
        /// UI thread mutates; a collection changed mid-enumeration answers "yes", the conservative answer for every caller
        /// (leave the file alone / treat the journal's task as still present, never re-queue a job that is in the queue).
        /// </summary>
        private bool QueueHas(Func<QueueTask, bool> match)
        {
            try
            {
                return this.queue.Queue.Any(match);
            }
            catch (Exception e) when (e is InvalidOperationException || e is ArgumentException)
            {
                this.log.LogMessage("Library Monitor: could not read the encode queue; assuming it holds a matching task: " + e.Message);
                return true;
            }
        }

        /// <summary>
        /// A task that still encodes, or will: waiting, in progress or paused. Completed, failed and cancelled entries stay
        /// in the Queue window (ClearCompletedFromQueue is off by default) and must never block a file.
        /// </summary>
        private static bool IsLiveTask(QueueTask task) =>
            task.TaskType == QueueTaskType.EncodeTask
            && (task.Status == QueueItemStatus.Waiting || task.Status == QueueItemStatus.InProgress || task.Status == QueueItemStatus.Paused);

        private void ReconcileQueue(LibraryDefinition library)
        {
            // A Queued job whose QueueTask vanished (user cleared the queue, crash) goes back to the pool.
            LibraryJournal journal = this.journals[library.Id];
            foreach (LibraryJob job in journal.Jobs.Where(j => j.State == JobState.Queued && !string.IsNullOrEmpty(j.QueueTaskId)).ToList())
            {
                bool present = this.QueueHas(t => string.Equals(t.TaskId, job.QueueTaskId, StringComparison.OrdinalIgnoreCase));
                if (!present && job.QueuedUtc.HasValue && this.clock.UtcNow - job.QueuedUtc.Value > TimeSpan.FromMinutes(1))
                {
                    this.DeleteOurTemp(job);
                    job.QueueTaskId = null;
                    job.TempOutputPath = null;
                    job.Attempt++;
                    job.Transition(job.Attempt >= RecoveryService.MaxAttempts ? JobState.Review : JobState.Queued,
                        job.Attempt >= RecoveryService.MaxAttempts ? "Removed from the queue repeatedly; manual attention needed." : "Re-queued (attempt " + job.Attempt + ").", this.clock.UtcNow);
                }
            }

            this.journalStore.Save(journal);
        }

        private void TryQueueNext(LibraryDefinition library)
        {
            if (this.IsDryRun || !this.IsEnabled || !library.Enabled)
            {
                return;
            }

            LibraryJournal journal = this.journals[library.Id];

            // Only jobs that hold an encode-queue task (or are being verified/replaced) count against MaxQueuedJobs: a Queued
            // job without a QueueTaskId is in the pool waiting for this very handover and must not block it.
            int inFlight = QueueHandoffRules.CountInFlight(journal);
            if (inFlight >= library.MaxQueuedJobs)
            {
                return;
            }

            LibraryJob next = journal.Jobs.Where(j => j.State == JobState.Discovered || (j.State == JobState.Queued && string.IsNullOrEmpty(j.QueueTaskId)))
                                         .OrderBy(j => j.CreatedUtc).FirstOrDefault();
            if (next == null)
            {
                return;
            }

            // One source is never encoded twice at once. The queue is only checked at discovery: the user may have queued
            // this file by hand since, or another library with an overlapping root may hold it. Only live tasks count: a
            // completed/failed task for the same source (its job was retried) must not park the job forever.
            if (this.QueueHas(t => IsLiveTask(t) && string.Equals(t.ScannedSourcePath, next.SourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                this.log.LogMessage("Library Monitor: " + next.SourcePath + " is already in the encode queue; leaving it to that job.");
                return;
            }

            if (QueueHandoffRules.IsSourceActiveElsewhere(this.journals.Values, journal, next.SourcePath))
            {
                // Not this file's verdict: another library (an overlapping root the validator refuses, but a journal may
                // still hold one) is encoding it right now. The job stays Discovered and is re-evaluated once that job
                // ends: the next cycle then sees a changed file (re-decided by the scan) or a free source (handed over).
                next.StatusMessage = "Handled by another library for now; re-evaluated once that job ends.";
                this.log.LogMessage("Library Monitor: " + next.SourcePath + " is handled by another library; waiting.");
                return;
            }

            // The file may have changed since it was discovered (hours ago): encoding it would waste hours before SafeReplacer
            // aborts on the fingerprint. A changed file is a new identity: this job is closed and the next scan re-decides it.
            string currentFingerprint = this.TrySourceFingerprint(next.SourcePath, "before queueing");
            if (currentFingerprint == null)
            {
                return; // unreadable right now (copy in progress, locked): nothing is queued, the next cycle tries again
            }

            if (!string.IsNullOrEmpty(next.SourceFingerprint) && !string.Equals(currentFingerprint, next.SourceFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                next.Transition(JobState.Skipped, "The file changed since it was discovered; it is re-evaluated as a new file on the next scan.", this.clock.UtcNow);
                next.CompletedUtc = this.clock.UtcNow;
                this.journalStore.Save(journal);
                this.log.LogMessage("Library Monitor: " + next.SourcePath + " changed since it was discovered; re-evaluating it on the next scan.");
                return;
            }

            next.SourceFingerprint = currentFingerprint;   // the identity the replace protocol will re-check

            // Invariant 12: never start an encode whose original will not fit in the backup budget (no wasted encodes).
            BackupSpaceBudget queueBudget = this.CurrentBudget(next.SourceSize);
            if (!queueBudget.CanAccept)
            {
                this.SetBackupSpaceBlocked(true, queueBudget);
                next.StatusMessage = "Waiting for backup space: " + queueBudget.DescribeUsed();
                return;
            }

            this.SetBackupSpaceBlocked(false, queueBudget);

            Preset preset = this.presets.GetPreset(library.PresetName);
            if (preset?.Task?.VideoEncoder == null)
            {
                next.Transition(JobState.Review, "Preset '" + library.PresetName + "' is missing or has no video encoder.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            if (!this.HasFreeSpace(next.SourcePath, next.SourceSize, library.MinimumFreeSpaceGb))
            {
                this.log.LogMessage("Library Monitor: not enough free space to encode " + next.SourcePath + "; waiting.");
                return;
            }

            // Re-scan the single file so the title (and its tracks) are what the encode really uses.
            Title title = this.ScanSingleTitle(next.SourcePath);
            if (!this.HandOffAllowed)
            {
                return; // the scan may have taken minutes: Stop() or a switch flipped meanwhile, nothing is queued
            }

            if (title == null)
            {
                // Not a verdict on the file: the shared scanner was busy, the probe was preempted by the user's own scan
                // or it timed out. The job stays Discovered and the next cycle tries again. Capped, because the handover
                // serves the oldest waiting job first and one unscannable file would otherwise block the whole library.
                next.ProbeFailures++;
                if (QueueHandoffRules.ProbeFailuresExhausted(next))
                {
                    next.Transition(JobState.Review, "Could not scan the file for encoding " + next.ProbeFailures + " times in a row (the scanner was busy, preempted or timed out); manual attention needed.", this.clock.UtcNow);
                    this.log.LogMessage("Library Monitor: " + next.SourcePath + " could not be scanned for encoding " + next.ProbeFailures + " times; Review.");
                }
                else
                {
                    next.StatusMessage = "Could not scan the file for encoding right now (probe busy, preempted or timed out); re-evaluated next scan.";
                    this.log.LogMessage("Library Monitor: " + next.SourcePath + ": " + next.StatusMessage);
                }

                this.journalStore.Save(journal);
                return;
            }

            // The decision step's probe is what the verification compares against; only re-probe when it is missing.
            if (next.SourceProbe == null)
            {
                next.SourceProbe = this.prober.Probe(next.SourcePath, TimeSpan.FromMinutes(10));
                if (!this.HandOffAllowed)
                {
                    return;
                }
            }

            string temp = LibraryPaths.TempOutputPath(next.SourcePath, ContainerExtension(preset.Task), File.Exists);
            BuiltEncodeTask built;
            try
            {
                built = this.taskBuilder.Build(library, preset, title, temp);
            }
            catch (Exception e)
            {
                next.Transition(JobState.Review, "Could not build the encode job: " + e.Message, this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            // Last check before the journal says Queued: a cycle that outlives Stop() must not hand anything over.
            if (!this.HandOffAllowed)
            {
                return;
            }

            QueueTask task = new QueueTask(new EncodeTask(built.Task), next.SourcePath, preset, false, title);

            // Journal the intent BEFORE the side effect: everything the next start needs to reconcile this job (temp, final
            // and backup paths, the queue task id) is on disk before the task exists. A crash between the two leaves a
            // Queued job whose task is either present (continued) or absent (back to the pool), never a Discovered job
            // that is handed over again next to a live task.
            DateTime queuedUtc = this.clock.UtcNow;
            next.TempOutputPath = temp;
            next.FinalOutputPath = LibraryPaths.FinalOutputPath(next.SourcePath, built.ContainerExtension);
            next.BackupPath = LibraryPaths.UniqueBackupPath(library.BackupRootPath, library.RootPath, next.SourcePath, File.Exists, queuedUtc);
            next.QueueTaskId = task.TaskId;
            next.QueuedUtc = queuedUtc;
            next.PresetTaskJson = Snapshot(built.Task);   // provenance only
            next.ExpectedAudioTracks = built.ExpectedAudioTracks;
            next.ExpectedSubtitleTracks = built.ExpectedSubtitleTracks;
            next.ExpectSameResolution = built.ExpectSameResolution;
            next.StoppedAtShutdown = false;   // a fresh handover: the flag only describes the previous encode
            next.ProbeFailures = 0;           // scanned and handed over: the next wait starts counting again
            next.Transition(JobState.Queued, "Added to the encode queue.", queuedUtc);
            this.journalStore.Save(journal);

            // The queue is an ObservableCollection the Queue window binds: it may only be mutated on the UI thread (a
            // CollectionView rejects a cross-thread Add). The started/enabled/dry-run check lives INSIDE the callback so
            // the Add is serialized with Stop() on the UI thread: nothing is queued after Stop() returned (shutdown).
            bool added = false;
            string addError = null;
            bool queueWasEmptyAndIdle = false;
            try
            {
                ThreadHelper.OnUIThread(() =>
                {
                    if (!this.HandOffAllowed)
                    {
                        addError = "the monitor was stopped";
                        return;
                    }

                    queueWasEmptyAndIdle = this.QueueIsEmpty() && !this.queue.IsProcessing && !this.queue.IsPaused;
                    try
                    {
                        this.queue.Add(task);
                        added = true;
                    }
                    catch (Exception e)
                    {
                        addError = e.Message;
                    }
                });
            }
            catch (Exception e)
            {
                // The dispatcher is gone (application shutting down): the task was not added.
                addError = "the UI thread was unavailable: " + e.Message;
            }

            if (!added)
            {
                // Roll the journal back so a later cycle hands the job over again (or it stays put while stopped).
                next.QueueTaskId = null;
                next.QueuedUtc = null;
                next.TempOutputPath = null;
                next.FinalOutputPath = null;
                next.BackupPath = null;
                next.Transition(JobState.Discovered, "Could not add to the encode queue: " + (addError ?? "unknown error") + ". Trying again later.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                this.log.LogMessage("Library Monitor: could not add " + next.SourcePath + " to the encode queue: " + addError);
                return;
            }

            this.log.LogMessage("Library Monitor: queued " + next.SourcePath);

            // Only start the queue when it was idle and empty: never override a user's pause or run ahead of their jobs.
            // Started on the UI thread too (ClearCancelledAndErrorJobs removes from the collection), and never after Stop().
            if (queueWasEmptyAndIdle)
            {
                try
                {
                    ThreadHelper.OnUIThread(() =>
                    {
                        if (!this.HandOffAllowed)
                        {
                            return;
                        }

                        this.queue.Start();
                    });
                }
                catch (Exception e)
                {
                    // The dispatcher is gone: the task is in the queue file and the user starts the queue, nothing is lost.
                    this.log.LogMessage("Library Monitor: could not start the encode queue: " + e.Message);
                }
            }
        }

        /// <summary>
        /// Re-checked after every blocking step of the handover (title scan, probe, build, UI dispatch): a cycle that
        /// outlives Stop(), or a master switch / dry run flipped mid-cycle, must not queue or start anything.
        /// </summary>
        private bool HandOffAllowed => this.started && this.IsEnabled && !this.IsDryRun;

        /// <summary>
        /// Guarded form of <see cref="IQueueService.Count"/> == 0: the Count enumerates the queue collection the UI
        /// thread mutates, and an enumeration race answers "not empty" (the queue is never started on a guess).
        /// </summary>
        private bool QueueIsEmpty()
        {
            try
            {
                return this.queue.Count == 0;
            }
            catch (Exception e) when (e is InvalidOperationException || e is ArgumentException)
            {
                this.log.LogMessage("Library Monitor: could not read the encode queue; assuming it is not empty: " + e.Message);
                return false;
            }
        }

        /// <summary>Provenance snapshot of the preset task; an unserialisable task must never stop the queue handoff.</summary>
        private string Snapshot(EncodeTask task)
        {
            try
            {
                return JsonSerializer.Serialize(task);
            }
            catch (Exception e) when (e is JsonException || e is InvalidOperationException || e is NotSupportedException || e is IOException)
            {
                this.log.LogMessage("Library Monitor: could not snapshot the preset task: " + e.Message);
                return null;
            }
        }

        private bool HasFreeSpace(string sourcePath, long sourceSize, long minimumFreeGb)
        {
            try
            {
                DriveInfo drive = new DriveInfo(Path.GetPathRoot(sourcePath));
                long required = Math.Max(minimumFreeGb * 1024L * 1024L * 1024L, (long)(sourceSize * 1.2));
                return drive.AvailableFreeSpace > required;
            }
            catch (Exception e)
            {
                this.log.LogMessage("Library Monitor: could not read the free space of " + sourcePath + "; not blocking on an unknown: " + e.Message);
                return true; // UNC roots etc. where DriveInfo is unavailable: do not block on an unknown
            }
        }

        /// <summary>The source's content identity right now, or null (logged) when it cannot be read at the moment.</summary>
        private string TrySourceFingerprint(string path, string when)
        {
            try
            {
                return ReplaceRequest.DefaultSourceFingerprint(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                this.log.LogMessage("Library Monitor: could not read " + path + " for its identity check (" + when + "); trying again next scan: " + e.Message);
                return null;
            }
        }

        private Title ScanSingleTitle(string path)
        {
            return this.prober.ProbeTitle(path, TimeSpan.FromMinutes(10));
        }

        // ---------------------------------------------------------------- encode completion -> verify -> replace

        private void OnEncodeCompleted(object sender, EncodeCompletedEventArgs e)
        {
            try
            {
                foreach (KeyValuePair<Guid, LibraryJournal> pair in this.journals.ToArray())
                {
                    LibraryJob job = pair.Value.FindByTempOutputPath(e.FileName);
                    if (job == null)
                    {
                        continue;
                    }

                    // The temp path is the primary key. The reported source is a second, log-only key: libhb may report the
                    // source path in another form than the scanner recorded it, so a legitimate completion is never rejected.
                    if (!string.IsNullOrEmpty(e.SourceFileName) && !string.Equals(e.SourceFileName, job.SourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        this.log.LogMessage("Library Monitor: encode completion for " + e.FileName + " reports source '" + e.SourceFileName + "'; the job's source is '" + job.SourcePath + "'.");
                    }

                    if (job.State != JobState.Queued)
                    {
                        // A completion for a job that already moved on (duplicate event, completed, reviewed, retried): never
                        // process it again, that would re-verify a reviewed output or turn a Completed job into a Failed one.
                        this.log.LogMessage("Library Monitor: ignoring a stale encode completion for " + job.SourcePath + " (job is " + job.State + ").");
                        return;
                    }

                    this.HandleEncodeCompleted(pair.Key, pair.Value, job, e);

                    // The next job of this library is handed over right away instead of at the next scan: the in-flight
                    // slot this completion freed is available now.
                    Guid libraryId = pair.Key;
                    _ = Task.Run(() => this.RunCycleSafe(libraryId));
                    return;
                }
            }
            catch (Exception ex)
            {
                this.log.LogMessage("Library Monitor: handling encode completion failed: " + ex);
            }
        }

        private void HandleEncodeCompleted(Guid libraryId, LibraryJournal journal, LibraryJob job, EncodeCompletedEventArgs e)
        {
            LibraryDefinition library = this.Libraries.FirstOrDefault(l => l.Id == libraryId);
            if (library == null)
            {
                return;
            }

            if (!e.Successful || e.FinalFilesizeInBytes <= 0)
            {
                this.DeleteOurTemp(job);
                job.QueueTaskId = null;
                job.TempOutputPath = null;
                job.Transition(JobState.Failed, "Encode failed: " + (e.ErrorInformation ?? "unknown error"), this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            if (!File.Exists(job.TempOutputPath) || new FileInfo(job.TempOutputPath).Length != e.FinalFilesizeInBytes)
            {
                this.DeleteOurTemp(job);
                job.QueueTaskId = null;
                job.TempOutputPath = null;
                job.Transition(JobState.Failed, "Encoded output is missing or its size does not match the encoder's report.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            job.OutputSize = e.FinalFilesizeInBytes;
            job.OutputLastWriteUtc = File.GetLastWriteTimeUtc(job.TempOutputPath);   // identity of the verified temp: SafeReplacer re-checks it
            try
            {
                job.OutputFingerprint = ReplaceRequest.DefaultSourceFingerprint(job.TempOutputPath);   // content identity (closes the coarse-mtime gap)
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Without a fingerprint the replace protocol loses its content check: keep the output for inspection instead.
                job.QueueTaskId = null;
                job.Transition(JobState.Review, "The encoded output could not be read back for its identity check (" + ex.Message + "). The original is untouched; inspect the output before retrying.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            // The master switch or dry run may have been changed while the encode ran: the library is not touched any more
            // (invariant 6). The finished output is kept for inspection; the user can still replace or discard it.
            if (!this.IsEnabled || this.IsDryRun)
            {
                job.QueueTaskId = null;
                job.Transition(JobState.Review, (this.IsDryRun ? "Dry run was switched on" : "Monitoring was switched off") + " while this file was encoding; the finished output was kept as the temporary file and the original is untouched.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                this.log.LogMessage("Library Monitor: " + job.StatusMessage + " (" + job.SourcePath + ")");
                return;
            }

            job.Transition(JobState.Verifying, "Verifying output.", this.clock.UtcNow);
            this.journalStore.Save(journal);

            ProbedMedia output = this.prober.Probe(job.TempOutputPath, TimeSpan.FromMinutes(10));
            ProbedMedia source = job.SourceProbe ?? this.prober.Probe(job.SourcePath, TimeSpan.FromMinutes(10));
            VerificationExpectation expectation = new VerificationExpectation
            {
                TargetEncoderShortName = this.presets.GetPreset(job.PresetName)?.Task?.VideoEncoder?.ShortName,
                ExpectedAudioTracks = job.ExpectedAudioTracks,
                ExpectedSubtitleTracks = job.ExpectedSubtitleTracks,
                ExpectSameResolution = job.ExpectSameResolution,
                SourceWidth = source?.Width ?? 0,
                SourceHeight = source?.Height ?? 0,
                SourceDurationSeconds = source?.DurationSeconds ?? 0,
                DurationToleranceSeconds = library.DurationToleranceSeconds,
                DurationTolerancePercent = library.DurationTolerancePercent,
            };

            job.Verification = OutputVerifier.Compare(source, output, expectation, this.clock.UtcNow);
            if (!job.Verification.Passed)
            {
                job.Transition(JobState.Review, "Verification failed: " + string.Join(" | ", job.Verification.Issues.Select(i => i.Message)), this.clock.UtcNow);
                this.journalStore.Save(journal);
                this.log.LogMessage("Library Monitor: verification failed for " + job.SourcePath);
                return;
            }

            // Invariant 12: the replace moves the original into the backup folder; hold it if that would exceed the limit.
            BackupSpaceBudget replaceBudget = this.CurrentBudget(job.SourceSize);
            if (!replaceBudget.CanAccept)
            {
                this.SetBackupSpaceBlocked(true, replaceBudget);
                job.Transition(JobState.AwaitingBackupSpace, "Verified. " + replaceBudget.DescribeBlocked(), this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            this.Replace(library, journal, job);
        }

        private void Replace(LibraryDefinition library, LibraryJournal journal, LibraryJob job)
        {
            job.BackupPath = LibraryPaths.UniqueBackupPath(library.BackupRootPath, library.RootPath, job.SourcePath, File.Exists, this.clock.UtcNow);
            // Journal the intent BEFORE anything moves so a crash here is recoverable.
            job.Transition(JobState.Replacing, "Moving the original to backup and putting the new file in place.", this.clock.UtcNow);
            this.journalStore.Save(journal);

            ReplaceRequest request = new ReplaceRequest
            {
                SourcePath = job.SourcePath,
                SourceSize = job.SourceSize,
                SourceLastWriteUtc = job.SourceLastWriteUtc,
                TempOutputPath = job.TempOutputPath,
                ExpectedOutputSize = job.OutputSize,
                ExpectedOutputLastWriteUtc = job.OutputLastWriteUtc,
                ExpectedOutputFingerprint = job.OutputFingerprint,
                FinalOutputPath = job.FinalOutputPath,
                BackupPath = job.BackupPath,
                ExpectedSourceFingerprint = job.SourceFingerprint,
                SourceFingerprint = ReplaceRequest.DefaultSourceFingerprint,
                Log = m => this.log.LogMessage("Library Monitor: " + m),
            };

            ReplaceResult result;
            try
            {
                result = SafeReplacer.Replace(request);
            }
            catch (Exception e) when (e is InvalidOperationException || e is IOException || e is UnauthorizedAccessException)
            {
                // The replace escaped its protocol and the original could not be restored: the exception names where the
                // original is. Nothing is deleted; a human must look. The journal already says Replacing with every path.
                job.QueueTaskId = null;
                job.Transition(JobState.Review, "Replace failed: " + e.Message, this.clock.UtcNow);
                this.journalStore.Save(journal);
                this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = library.Id, Message = job.SourcePath + ": " + job.StatusMessage });
                return;
            }

            switch (result.Outcome)
            {
                case ReplaceOutcome.Replaced:
                    job.OutputLastWriteUtc = File.GetLastWriteTimeUtc(job.FinalOutputPath);
                    job.Transition(JobState.Completed, "Replaced. Original kept in backup until " + this.clock.UtcNow.AddDays(library.BackupRetentionDays).ToShortDateString() + ".", this.clock.UtcNow);
                    job.CompletedUtc = this.clock.UtcNow;
                    this.AdjustCachedBackupUsage(job.SourceSize);   // the original is in the backup folder now: show it at once, re-measure off the UI thread
                    break;
                case ReplaceOutcome.Aborted:
                    job.QueueTaskId = null;
                    job.Transition(JobState.Failed, result.Message + " The output was kept as the temporary file for inspection.", this.clock.UtcNow);
                    break;
                case ReplaceOutcome.RolledBack:
                    job.BackupPath = null;
                    job.QueueTaskId = null;
                    job.Transition(JobState.Failed, result.Message, this.clock.UtcNow);
                    break;
                default:
                    job.Transition(JobState.Review, result.Message, this.clock.UtcNow);
                    break;
            }

            this.journalStore.Save(journal);
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = library.Id, Message = job.SourcePath + ": " + job.StatusMessage });
        }

        // ---------------------------------------------------------------- user actions

        public void ScanNow(Guid libraryId)
        {
            this.nextScanUtc[libraryId] = this.clock.UtcNow;
            _ = Task.Run(() => this.RunCycleSafe(libraryId));
        }

        public IReadOnlyList<string> SaveLibrary(LibraryDefinition definition)
        {
            IReadOnlyList<string> errors = LibraryDefinitionValidator.Validate(definition);
            if (errors.Count > 0)
            {
                return errors;
            }

            // Cross-library guard: overlapping watched folders would convert the same file twice (the second library even
            // encodes the first one's output, each journal only knows its own jobs).
            IReadOnlyList<string> overlapErrors = LibraryDefinitionValidator.ValidateAgainstOthers(definition, this.Libraries);
            if (overlapErrors.Count > 0)
            {
                return overlapErrors;
            }

            MonitorSettings settings = this.settingsStore.Load();
            int index = settings.Libraries.FindIndex(l => l.Id == definition.Id);
            if (index >= 0)
            {
                settings.Libraries[index] = definition;
            }
            else
            {
                settings.Libraries.Add(definition);
            }

            settings.Enabled = this.IsEnabled;
            settings.DryRun = this.IsDryRun;
            settings.StartWithWindows = this.StartWithWindows;
            settings.BackupLimitGb = this.backupLimitGb;
            settings.DefaultBackupRootPath = this.defaultBackupRootPath;
            this.settingsStore.Save(settings);
            this.Libraries = settings.Libraries;
            if (!this.journals.ContainsKey(definition.Id))
            {
                this.journals[definition.Id] = this.journalStore.Load(definition.Id);
                this.nextScanUtc[definition.Id] = this.clock.UtcNow;
            }

            this.RefreshBackupBudgetCache(force: true);   // a new backup folder is measured now, not a minute after the user looks at the usage
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = definition.Id, Message = "Saved " + definition.Name });
            return null;
        }

        public bool RemoveLibrary(Guid libraryId)
        {
            MonitorSettings settings = this.settingsStore.Load();
            bool removed = settings.Libraries.RemoveAll(l => l.Id == libraryId) > 0;
            if (removed)
            {
                settings.Enabled = this.IsEnabled;
                settings.DryRun = this.IsDryRun;
                settings.StartWithWindows = this.StartWithWindows;
                settings.BackupLimitGb = this.backupLimitGb;
                settings.DefaultBackupRootPath = this.defaultBackupRootPath;
                this.settingsStore.Save(settings);
                this.Libraries = settings.Libraries;
                this.journals.TryRemove(libraryId, out LibraryJournal _);
                this.nextScanUtc.TryRemove(libraryId, out DateTime _);
                // Journal files are kept on disk: backups created by this library are NOT deleted; the user can still find them.
                this.RefreshBackupBudgetCache(force: true);   // its folder may no longer be measured
            }

            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = libraryId, Message = removed ? "Removed library" : "Library not found" });
            return removed;
        }

        /// <summary>
        /// A snapshot of the library's jobs, newest first. Taken under the journal's lock: a scan cycle adds and prunes
        /// entries on a pool thread, and the caller (the UI) enumerates the result at its leisure.
        /// </summary>
        public IReadOnlyList<LibraryJob> GetJobs(Guid libraryId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal))
            {
                return new List<LibraryJob>();
            }

            lock (journal)
            {
                return journal.Jobs.OrderByDescending(j => j.CreatedUtc).ToList();
            }
        }

        public int CountByState(Guid libraryId, JobState state)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal))
            {
                return 0;
            }

            lock (journal)
            {
                return journal.Jobs.Count(j => j.State == state);
            }
        }

        public void RetryJob(Guid libraryId, string jobId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal))
            {
                return;
            }

            LibraryJob job = journal.FindById(jobId);
            if (job == null || JournalIndex.IsActive(job.State))
            {
                return;
            }

            this.DeleteOurTemp(job);
            job.QueueTaskId = null;
            job.TempOutputPath = null;
            job.Verification = new VerificationResult();
            job.ProbeFailures = 0;   // a user retry starts with a fresh scan budget
            if (!File.Exists(job.SourcePath) || !JournalIndex.IsProcessed(journal, new ScannedFile(job.SourcePath, job.RelativePath, job.SourceSize, job.SourceLastWriteUtc)))
            {
                job.Transition(JobState.Discovered, "Retry requested; waiting for the next scan.", this.clock.UtcNow);
            }
            else
            {
                job.Transition(JobState.Discovered, "Retry requested.", this.clock.UtcNow);
            }

            this.journalStore.Save(journal);
            this.ScanNow(libraryId);
        }

        public void ReplaceAnyway(Guid libraryId, string jobId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal) || !this.Libraries.Any(l => l.Id == libraryId))
            {
                return;
            }

            LibraryJob job = journal.FindById(jobId);
            if (job == null || job.State != JobState.Review || job.OutputSize <= 0 || !File.Exists(job.TempOutputPath))
            {
                return;
            }

            // A replace moves the original into the backup folder and renames the output into the library: dry run never
            // changes files, so the approval waits (same as the automatic path and RetryAwaitingBackupSpace).
            if (this.IsDryRun)
            {
                job.Transition(JobState.Review, "Dry run is on: turn it off to replace. " + job.StatusMessage, this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            LibraryDefinition library = this.Libraries.First(l => l.Id == libraryId);
            if (new FileInfo(job.TempOutputPath).Length != job.OutputSize)
            {
                job.Transition(JobState.Review, "Output size changed since verification; refusing to replace.", this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            // Invariant 12 applies to the user-approved path too: at the limit nothing is replaced; the approval is kept and
            // the job waits with its output for space, exactly like an automatically verified job.
            BackupSpaceBudget budget = this.CurrentBudget(job.SourceSize);
            if (!budget.CanAccept)
            {
                this.SetBackupSpaceBlocked(true, budget);
                job.UserApprovedReplace = true;
                job.History.Add(new JobEvent { TimestampUtc = this.clock.UtcNow, State = job.State, Message = "User approved replacing despite: " + job.StatusMessage });
                job.Transition(JobState.AwaitingBackupSpace, "Approved by the user, but " + budget.DescribeBlocked(), this.clock.UtcNow);
                this.journalStore.Save(journal);
                return;
            }

            job.UserApprovedReplace = true;
            job.History.Add(new JobEvent { TimestampUtc = this.clock.UtcNow, State = job.State, Message = "User approved replacing despite: " + job.StatusMessage });
            this.Replace(library, journal, job);
        }

        /// <summary>
        /// User action: delete the output and close the job. Only for a job that holds a discarable output (Needs review,
        /// Failed with the output kept, or parked in AwaitingBackupSpace): QueueHandoffRules.CanDiscardOutput is the one
        /// precondition and the jobs window's button uses the same rule. A Completed or Skipped job is a no-op even when
        /// its journal still records a temp path: a Completed job's output was renamed into place from that path.
        /// </summary>
        public void DiscardOutput(Guid libraryId, string jobId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal))
            {
                return;
            }

            LibraryJob job = journal.FindById(jobId);
            if (job == null || !QueueHandoffRules.CanDiscardOutput(job))
            {
                return;
            }

            this.DeleteOurTemp(job);
            job.QueueTaskId = null;
            job.TempOutputPath = null;
            job.UserApprovedReplace = false;
            job.Transition(JobState.Skipped, "Output discarded by user; original untouched.", this.clock.UtcNow);
            job.CompletedUtc = this.clock.UtcNow;
            this.journalStore.Save(journal);
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = libraryId, Message = job.SourcePath + ": output discarded" });
        }

        public void CleanBackupsNow(Guid libraryId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal) || !this.Libraries.Any(l => l.Id == libraryId))
            {
                return;
            }

            RetentionReport report = BackupRetention.Clean(journal, this.Libraries.First(l => l.Id == libraryId), this.clock.UtcNow, this.IsDryRun, m => this.log.LogMessage("Library Monitor: " + m));
            this.journalStore.Save(journal);
            this.lastRetentionUtc[libraryId] = this.clock.UtcNow;
            this.AdjustCachedBackupUsage(-report.DeletedBytes);   // freed space shows at once; re-measured off this thread
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = libraryId, Message = string.Format("Backups: deleted {0}, would delete {1} (dry run), suspicious {2}", report.Deleted, report.WouldDelete, report.Suspicious) });
        }

        /// <summary>
        /// User action: delete every backup of verified, completed jobs now (last-copy guards still apply). Returns what
        /// happened for the window to show: how many backups went and how much that freed, what stayed and why, and how
        /// much of the backup folder is not recorded in this library's journal (backups of a library that was since
        /// removed, files the user put there). Those count toward the limit but are never deleted here: the message says
        /// so instead of leaving the user with a paused monitor and no explanation (round 2, anomaly 3).
        /// </summary>
        public string DeleteAllBackups(Guid libraryId)
        {
            if (!this.journals.TryGetValue(libraryId, out LibraryJournal journal) || !this.Libraries.Any(l => l.Id == libraryId))
            {
                return null;
            }

            RetentionReport report = BackupRetention.DeleteAll(journal, this.clock.UtcNow, this.IsDryRun, m => this.log.LogMessage("Library Monitor: " + m));
            this.journalStore.Save(journal);
            (int untrackedCount, long untrackedBytes) = BackupRetention.DescribeUntrackedFiles(this.Libraries.First(l => l.Id == libraryId).BackupRootPath, journal);
            string outcome = BackupRetention.DescribeDeleteAllOutcome(report, untrackedCount, untrackedBytes, this.IsDryRun);
            this.log.LogMessage("Library Monitor: " + outcome);

            // The banner clears at once when the deletion freed enough; the cycle below re-raises it if it did not (the
            // toast is not repeated within the same pause episode).
            this.backupSpaceBlocked = false;
            this.AdjustCachedBackupUsage(-report.DeletedBytes);
            this.Changed?.Invoke(this, new LibraryChangedEventArgs { LibraryId = libraryId, Message = outcome });
            this.ScanNow(libraryId);
            return outcome;
        }

        private void RunRetentionIfNeeded(LibraryDefinition library)
        {
            if (this.lastRetentionUtc.TryGetValue(library.Id, out DateTime last) && this.clock.UtcNow - last < TimeSpan.FromHours(24))
            {
                return;
            }

            this.CleanBackupsNow(library.Id);
        }

        private void DeleteOurTemp(LibraryJob job)
        {
            // Invariant: we only ever delete files we created, identified by our suffix and recorded in the journal.
            if (!string.IsNullOrEmpty(job.TempOutputPath) && job.TempOutputPath.EndsWith(".hbpart", StringComparison.OrdinalIgnoreCase) && File.Exists(job.TempOutputPath))
            {
                try
                {
                    File.Delete(job.TempOutputPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    this.log.LogMessage("Library Monitor: could not remove temporary output " + job.TempOutputPath + ": " + e.Message);
                }
            }
        }

        private void PersistSettings()
        {
            MonitorSettings settings = this.settingsStore.Load();
            settings.Enabled = this.IsEnabled;
            settings.DryRun = this.IsDryRun;
            settings.StartWithWindows = this.StartWithWindows;
            settings.BackupLimitGb = this.backupLimitGb;
            settings.DefaultBackupRootPath = this.defaultBackupRootPath;
            this.settingsStore.Save(settings);
        }

        /// <summary>Keeps the per-user Windows Run entry in step with the "Start with Windows" switch. A failure is logged, never fatal.</summary>
        private void ApplyAutostart()
        {
            try
            {
                AutostartHelper.Set(this.StartWithWindows, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "EthosMediaManager.exe"));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException || e is ArgumentException)
            {
                this.log.LogMessage("Library Monitor: could not update the Windows autostart entry: " + e.Message);
            }
        }

        private void FlushAll()
        {
            foreach (LibraryJournal journal in this.journals.Values.ToList())
            {
                try
                {
                    this.journalStore.Save(journal);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException || e is ArgumentException)
                {
                    // The last journal on disk (saved before every side effect) stays authoritative; shutdown must not fail.
                    this.log.LogMessage("Library Monitor: could not flush the journal of library " + journal.LibraryId + ": " + e.Message);
                }
            }
        }
    }
}
