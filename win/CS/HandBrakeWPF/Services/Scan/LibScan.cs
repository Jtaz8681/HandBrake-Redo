// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibScan.cs" company="HandBrake Project (http://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Scan a Source
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Scan
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Drawing;
    using System.Drawing.Imaging;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Windows.Media.Imaging;

    using HandBrake.Interop.Interop;
    using HandBrake.Interop.Interop.HbLib;
    using HandBrake.Interop.Interop.Interfaces;
    using HandBrake.Interop.Interop.Interfaces.Model.Preview;
    using HandBrake.Interop.Interop.Json.Encode;
    using HandBrake.Interop.Interop.Json.Scan;
    using HandBrake.Interop.Interop.Json.Shared;

    using HandBrakeWPF.Instance;
    using HandBrakeWPF.Services.Encode.Factories;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Interfaces;
    using HandBrakeWPF.Services.Logging.Interfaces;
    using HandBrakeWPF.Services.Scan.EventArgs;
    using HandBrakeWPF.Services.Scan.Factories;
    using HandBrakeWPF.Services.Scan.Interfaces;
    using HandBrakeWPF.Utilities;

    using ILog = Logging.Interfaces.ILog;
    using ScanProgressEventArgs = HandBrake.Interop.Interop.Interfaces.EventArgs.ScanProgressEventArgs;
    using Source = Model.Source;
    using Title = Model.Title;

    public class LibScan : IScan, IDisposable
    {
        private readonly ILog log = null;
        private readonly IUserSettingService userSettingService;
        private readonly ILogInstanceManager logInstanceManager;

        private TitleFactory titleFactory = new TitleFactory();
        private IScanInstance instance;
        private Action<bool, Source> postScanOperation;
        private bool isCancelled = false;

        /// <summary>
        /// Backs <see cref="IsScanning"/>. Volatile: MediaProber's gate polls the flag from pool threads while the scan
        /// poll timer writes it, so every reader sees the latest value without a lock.
        /// </summary>
        private volatile bool isScanning;

        /// <summary>
        /// Background scan state (a Library Monitor probe). While it runs, <see cref="instance"/> is the probe's own
        /// short-lived instance and <see cref="userInstance"/> parks the GUI's preview context (the open source), which is
        /// put back when the probe ends. Nothing a background scan does is visible to the GUI.
        /// </summary>
        private volatile bool isBackgroundScan;

        private IScanInstance backgroundInstance;

        private IScanInstance userInstance;

        public LibScan(ILog logService, IUserSettingService userSettingService, ILogInstanceManager logInstanceManager)
        {
            this.log = logService;
            this.userSettingService = userSettingService;
            this.logInstanceManager = logInstanceManager;
            this.IsScanning = false;
        }
        
        public event EventHandler ScanStarted;

        public event ScanCompletedStatus ScanCompleted;

        public event ScanProgressStatus ScanStatusChanged;

        public bool IsScanning
        {
            get => this.isScanning;
            private set => this.isScanning = value;
        }

        /// <summary>
        /// Scan a Source Path.
        /// Title 0: scan all
        /// </summary>
        /// <param name="sourcePaths">
        /// Paths to the file to scan
        /// </param>
        /// <param name="title">
        /// int title number. 0 for scan all
        /// </param>
        /// <param name="postAction">
        /// The post Action.
        /// </param>
        public void Scan(List<string> sourcePaths, int title, Action<bool, Source> postAction)
        {
            this.Scan(sourcePaths, title, postAction, false);
        }

        /// <summary>
        /// Scan a Source Path, optionally as a background scan (a Library Monitor probe).
        /// Title 0: scan all
        /// A background scan raises no ScanStarted/ScanStatusChanged/ScanCompleted, does not reset the application log and
        /// uses its own short-lived scan instance so the GUI's preview instance (the open source) is untouched. Its
        /// postAction is ALWAYS invoked exactly once: (false, null) on cancel/stop/failure.
        /// </summary>
        /// <param name="sourcePaths">
        /// Paths to the file to scan
        /// </param>
        /// <param name="title">
        /// int title number. 0 for scan all
        /// </param>
        /// <param name="postAction">
        /// The post Action.
        /// </param>
        /// <param name="isBackground">
        /// True for a background scan that must stay invisible to the GUI.
        /// </param>
        public void Scan(List<string> sourcePaths, int title, Action<bool, Source> postAction, bool isBackground)
        {
            if (this.IsScanning)
            {
                if (this.isBackgroundScan && !isBackground)
                {
                    // The user's own scan preempts a background probe: the probe's callback completes with (false, null)
                    // through Stop and the GUI's preview instance is put back, then the user's scan proceeds instead of
                    // being silently dropped.
                    this.Cancel();
                }
                else
                {
                    return;
                }
            }

            int verbosity = this.userSettingService.GetUserSetting<int>(UserSettingConstants.Verbosity);

            if (isBackground)
            {
                // Park the GUI's preview context instead of disposing it; the probe runs on its own instance.
                this.userInstance = this.instance;
                this.backgroundInstance = HandBrakeInstanceManager.GetScanInstance(verbosity, background: true);
                this.isBackgroundScan = true;
                this.instance = this.backgroundInstance;
            }
            else
            {
                // Try to cleanup any previous scan instances.
                if (this.instance != null)
                {
                    try
                    {
                        this.instance.Dispose();
                    }
                    catch (Exception)
                    {
                        // Do Nothing
                    }
                }

                this.instance = HandBrakeInstanceManager.GetScanInstance(verbosity);
            }

            this.isCancelled = false;

            // Reset the log (never for a background probe: the user's activity log must not be wiped by the monitor)
            if (!isBackground)
            {
                this.logInstanceManager.ResetApplicationLog();
            }

            // Handle the post scan operation.
            this.postScanOperation = postAction;

            this.instance.ScanProgress += this.InstanceScanProgress;
            this.instance.ScanCompleted += this.InstanceScanCompleted;

            // Start the scan on a back
            this.ScanSource(sourcePaths, title, this.userSettingService.GetUserSetting<int>(UserSettingConstants.PreviewScanCount));
        }


        /// <summary>
        /// Kill the scan
        /// </summary>
        public void Stop()
        {
            bool background = this.isBackgroundScan;
            try
            {
                this.ServiceLogMessage(background ? "Stopping Background Scan ..." : "Manually Stopping Scan ...");
                this.IsScanning = false;
              
                var handBrakeInstance = this.instance;
                if (handBrakeInstance != null)
                {
                    handBrakeInstance.StopScan();
                    handBrakeInstance.ScanProgress -= this.InstanceScanProgress;
                    handBrakeInstance.ScanCompleted -= this.InstanceScanCompleted;
                    handBrakeInstance.Dispose();
                    this.instance = null;
                }
            }
            catch (Exception exc)
            {
                this.ServiceLogMessage(exc.ToString());
            }
            finally
            {
                if (background)
                {
                    // A background probe is invisible to the GUI: no ScanCompleted, the GUI's preview instance comes back and
                    // the probe's callback completes exactly once, with (false, null).
                    Action<bool, Source> callback = Interlocked.Exchange(ref this.postScanOperation, null);
                    this.RetireBackgroundInstance();
                    try
                    {
                        callback?.Invoke(false, null);
                    }
                    catch (Exception exc)
                    {
                        this.ServiceLogMessage("Background scan callback failed: " + exc);
                    }

                    this.ServiceLogMessage("Background Scan Stopped ...");
                }
                else
                {
                    this.ScanCompleted?.Invoke(this, new ScanCompletedEventArgs(this.isCancelled, null, null, null));
                    this.instance = null;
                    this.ServiceLogMessage("Scan Stopped ...");
                }
            }
        }

        /// <summary>
        /// Ends a background scan: the probe's instance is disposed and the GUI's preview instance (parked in
        /// <see cref="userInstance"/>) is put back. No-op for a user scan.
        /// </summary>
        private void RetireBackgroundInstance()
        {
            if (!this.isBackgroundScan)
            {
                return;
            }

            // Atomic take: Stop()'s retire and the completion handler's retire can race on two threads; whichever
            // takes the instances restores the GUI's instance, the other finds null and must not touch this.instance.
            IScanInstance probe = Interlocked.Exchange(ref this.backgroundInstance, null);
            IScanInstance user = Interlocked.Exchange(ref this.userInstance, null);
            this.isBackgroundScan = false;

            if (user != null)
            {
                // Put the GUI's instance back FIRST so a preview requested at this moment never sees the probe's instance.
                this.instance = user;
            }

            if (probe != null)
            {
                try
                {
                    probe.Dispose();
                }
                catch (Exception exc)
                {
                    this.ServiceLogMessage("Unable to Dispose of the background scan instance: " + exc);
                }
            }
        }

        /// <summary>
        /// Cancel the current scan.
        /// </summary>
        public void Cancel()
        {
            this.isCancelled = true;
            this.Stop();
        }

        /// <summary>
        /// Get a Preview image for the current job and preview number.
        /// </summary>
        /// <param name="job">
        /// The job.
        /// </param>
        /// <param name="preview">
        /// The preview.
        /// </param>
        /// <param name="showCropBoundaries">Render crop boundary borders on the preview image.</param>
        /// <returns>
        /// The <see cref="BitmapImage"/>.
        /// </returns>
        public BitmapImage GetPreview(EncodeTask job, int preview, bool showCropBoundaries)
        {
            IScanInstance previewInstance = this.PreviewInstance;
            if (previewInstance == null)
            {
                return null;
            }

            BitmapImage bitmapImage = null;
            try
            {

                EncodeTaskFactory factory = new EncodeTaskFactory(this.userSettingService, false);
                JsonEncodeObject jobDict = factory.Create(job);

                if (showCropBoundaries)
                {
                    // We want uncropped image so we can render an overlay on top.
                    var cropFilter = jobDict.Filters.FilterList.FirstOrDefault(s => s.ID == (int)hb_filter_ids.HB_FILTER_CROP_SCALE);
                    if (cropFilter != null)
                    {
                        jobDict.Filters.FilterList.Remove(cropFilter);
                    }
                }


                RawPreviewData bitmapData = previewInstance.GetPreview(jobDict, preview);
                if (bitmapData != null)
                {
                    Bitmap image = BitmapUtilities.ConvertByteArrayToBitmap(bitmapData);
                    if (showCropBoundaries)
                    {
                        image = PreviewManager.RenderCropBorder(image, job.Cropping);
                    }

                    bitmapImage = BitmapUtilities.ConvertToBitmapImage(image);
                }
            }
            catch (AccessViolationException e)
            {
                Debug.WriteLine(e);
            }

            return bitmapImage;
        }

        /// <summary>
        /// The instance previews and cover art are rendered with: the open source's, never a background probe's.
        /// During a background scan the GUI's instance is parked in <see cref="userInstance"/>.
        /// </summary>
        private IScanInstance PreviewInstance => this.isBackgroundScan ? this.userInstance : this.instance;

        public BitmapImage GetCoverArt(CoverArt artwork, int title)
        {
            IScanInstance previewInstance = this.PreviewInstance;
            if (previewInstance == null)
            {
                return null;
            }

            RawCoverArtData rawImageData = previewInstance.GetCoverArt(title, artwork.ID);
            if (rawImageData != null)
            {
                try
                {
                    // File.WriteAllBytes("test.jpg", rawImageData.RawBitmapData); // Debug
                    using (MemoryStream ms = new MemoryStream(rawImageData.RawBitmapData))
                    {
                        return BitmapUtilities.ConvertToBitmapImage(ms);
                    }
                }
                catch (Exception exc)
                {
                    Debug.WriteLine(exc);
                }
            }

            return null;
        }

        /// <summary>
        /// The service log message.
        /// </summary>
        /// <param name="message">
        /// The message.
        /// </param>
        protected void ServiceLogMessage(string message)
        {
            this.log.LogMessage(string.Format("{1} # {0}{1}", message, Environment.NewLine));
        }

        /// <summary>
        /// Start a scan for a given source path and title
        /// </summary>
        /// <param name="sourcePaths">
        /// Path to the source file
        /// </param>
        /// <param name="title">
        /// the title number to look at
        /// </param>
        /// <param name="previewCount">
        /// The preview Count.
        /// </param>
        private void ScanSource(List<string> sourcePaths, int title, int previewCount)
        {
            try
            {
                this.IsScanning = true;

                TimeSpan minDuration = TimeSpan.FromSeconds(this.userSettingService.GetUserSetting<int>(UserSettingConstants.MinScanDuration));
                TimeSpan maxDuration = TimeSpan.FromSeconds(this.userSettingService.GetUserSetting<int>(UserSettingConstants.MaxScanDuration));

                HandBrakeUtils.SetDvdNav(!this.userSettingService.GetUserSetting<bool>(UserSettingConstants.DisableLibDvdNav));

                List<string> excludedExtensions = this.userSettingService.GetUserSetting<List<string>>(UserSettingConstants.ExcludedExtensions);

                bool nvdec = this.userSettingService.GetUserSetting<bool>(UserSettingConstants.EnableNvDecSupport);
                bool amfdec = this.userSettingService.GetUserSetting<bool>(UserSettingConstants.EnableAmfDecSupport);
                bool directx = this.userSettingService.GetUserSetting<bool>(UserSettingConstants.EnableDirectXDecoding);

                int hwDecode = 0;
                if (nvdec && HandBrakeHardwareEncoderHelper.IsNVDecAvailable)
                {
                    hwDecode = (int)NativeConstants.HB_DECODE_NVDEC;
                }
                if (amfdec && HandBrakeHardwareEncoderHelper.IsAMFDecAvailable)
                {
                    hwDecode = (int)NativeConstants.HB_DECODE_AMFDEC;
                }
                else if (directx && HandBrakeHardwareEncoderHelper.IsDirectXAvailable)
                {
                    hwDecode = (int)NativeConstants.HB_DECODE_MF;
                }

                bool keepDuplicateTitles = this.userSettingService.GetUserSetting<bool>(UserSettingConstants.KeepDuplicateTitles);

                // A background probe is invisible: no log line, no ScanStarted (which raises the GUI's full-window overlay).
                if (!this.isBackgroundScan)
                {
                    this.ServiceLogMessage("Starting Scan ...");
                }

                this.instance.StartScan(sourcePaths, previewCount, minDuration, maxDuration, title != 0 ? title : 0, excludedExtensions, hwDecode, keepDuplicateTitles);

                if (!this.isBackgroundScan)
                {
                    this.ScanStarted?.Invoke(this, System.EventArgs.Empty);
                }
            }
            catch (Exception exc)
            {
                this.ServiceLogMessage("Scan Failed ..." + Environment.NewLine + exc);
                this.Stop();
            }
        }
        
        /// <summary>
        /// Scan Completed Event Handler
        /// </summary>
        /// <param name="sender">
        /// The sender.
        /// </param>
        /// <param name="e">
        /// The EventArgs.
        /// </param>
        private void InstanceScanCompleted(object sender, System.EventArgs e)
        {
            bool background = this.isBackgroundScan;

            // Stale completion: the instance that raised the event must be the one this scan is running on. Stop() (cancel,
            // timeout, a preempting user scan) retires or replaces the instance and completes the scan itself; a completion
            // from the old instance arriving after that must do nothing. Read as a user scan once RetireBackgroundInstance
            // has run, it used to raise a spurious GUI 'scan finished' carrying the parked preview's titles. The check
            // precedes taking the callback, so the callback stays for the Stop() that made this completion stale.
            IScanInstance current = background ? this.backgroundInstance : this.instance;
            if (!ReferenceEquals(sender, current))
            {
                return;
            }

            // Take the callback atomically: Stop() (cancel, timeout, a preempting user scan) takes it the same way, so a
            // background probe's callback runs exactly once whichever side gets there first.
            Action<bool, Source> postAction = Interlocked.Exchange(ref this.postScanOperation, null);

            // The instance this scan reads: the one that raised the event, so the finally block unhooks from the same one.
            IScanInstance completed = current;
            try
            {
                bool cancelled = this.isCancelled;
                this.isCancelled = false;

                // Process into internal structures from the instance that raised the event (hoisted above: a concurrent
                // Stop may already have put the GUI's instance back into this.instance).
                Source sourceData = null;
                if (completed?.Titles != null)
                {
                    sourceData = new Source(this.ConvertTitles(completed.Titles));
                }

                this.IsScanning = false;

                if (postAction != null)
                {
                    try
                    {
                        if (background)
                        {
                            // The probe's caller relies on this contract: false (and no source) when the scan was cancelled.
                            postAction(!cancelled, cancelled ? null : sourceData);
                        }
                        else
                        {
                            postAction(true, sourceData);
                        }
                    }
                    catch (Exception exc)
                    {
                        Debug.WriteLine(exc);
                    }

                    if (!background)
                    {
                        this.ServiceLogMessage("Scan Finished for Queue Edit ...");
                    }
                }
                else if (!background)
                {
                    this.ScanCompleted?.Invoke(
                        this,
                        new ScanCompletedEventArgs(cancelled, null, string.Empty, sourceData));
                    this.ServiceLogMessage("Scan Finished ...");
                }
            }
            finally
            {
                this.IsScanning = false;

                // Unhook from the instance THIS scan used, the one that raised the event, in both branches. For a background
                // probe that is its own instance: a concurrent Stop() (cancel, timeout, a preempting user scan) may already
                // have put the GUI's preview instance back into this.instance, and unhooking from that one would leave the
                // probe's handlers attached to a disposed instance while silently detaching the GUI's own handlers. For a
                // user scan the same re-read of this.instance happened after IsScanning = false above, i.e. after the GUI
                // was free to start the next scan: a scan started in that window lost its handlers and never completed.
                IScanInstance handBrakeInstance = completed;
                if (handBrakeInstance != null)
                {
                    handBrakeInstance.ScanProgress -= this.InstanceScanProgress;
                    handBrakeInstance.ScanCompleted -= this.InstanceScanCompleted;
                }

                if (background)
                {
                    // The probe's instance is short-lived: dispose it and put the GUI's preview instance back.
                    this.RetireBackgroundInstance();
                }
            }
        }

        /// <summary>
        /// Scan Progress Event Handler
        /// </summary>
        /// <param name="sender">
        /// The sender.
        /// </param>
        /// <param name="e">
        /// The EventArgs.
        /// </param>
        private void InstanceScanProgress(object sender, ScanProgressEventArgs e)
        {
            // A background probe never touches the GUI's Source/Status labels or progress bar.
            if (this.isBackgroundScan)
            {
                return;
            }

            if (this.ScanStatusChanged != null)
            {
                EventArgs.ScanProgressEventArgs eventArgs =
                    new EventArgs.ScanProgressEventArgs
                        {
                            CurrentTitle = e.CurrentTitle,
                            Titles = e.Titles,
                            Percentage = Math.Round((decimal)e.Progress * 100, 0)
                        };

                this.ScanStatusChanged(this, eventArgs);
            }
        }

        /// <summary>
        /// Convert Interop Title objects to App Services Title object
        /// </summary>
        /// <param name="titles">
        /// The titles.
        /// </param>
        /// <returns>
        /// The convert titles.
        /// </returns>
        private List<Title> ConvertTitles(JsonScanObject titles)
        {
            List<Title> titleList = new List<Title>();
            foreach (SourceTitle title in titles.TitleList)
            {
                Title converted = this.titleFactory.CreateTitle(title, titles.MainFeature);
                titleList.Add(converted);
            }

            return titleList;
        }

        public void Dispose()
        {
            // A background probe still running at shutdown: stop it (its poll timer must not outlive hb_close), dispose its
            // instance and put the GUI's instance back so the regular cleanup below disposes that one as well.
            IScanInstance probe = this.backgroundInstance;
            this.backgroundInstance = null;
            if (probe != null)
            {
                try
                {
                    probe.StopScan();
                }
                catch (Exception)
                {
                    // Do Nothing
                }

                if (this.isBackgroundScan)
                {
                    this.instance = this.userInstance;
                    this.userInstance = null;
                    this.isBackgroundScan = false;
                }

                try
                {
                    probe.Dispose();
                }
                catch (Exception e)
                {
                    this.ServiceLogMessage("Unable to Dispose of the background scan instance: " + e);
                }
            }

            // The application is shutting down: no scan is in progress any more, whatever the poll timer does next.
            this.IsScanning = false;

            if (probe != null)
            {
                // A probe still running at shutdown: its caller (MediaProber) waits on the callback. Complete it exactly
                // once with (false, null), the contract Stop() honours, so a shutdown during a probe never leaves a probe
                // waiting on a TaskCompletionSource whose scan instance no longer exists. The callback is taken atomically
                // for the same reason as in Stop(): whichever side gets there first, it runs once.
                Action<bool, Source> callback = Interlocked.Exchange(ref this.postScanOperation, null);
                try
                {
                    callback?.Invoke(false, null);
                }
                catch (Exception exc)
                {
                    this.ServiceLogMessage("Background scan callback failed: " + exc);
                }
            }

            if (this.instance != null)
            {
                try
                {
                    this.instance.Dispose();
                    this.instance = null;
                }
                catch (Exception e)
                {
                    this.ServiceLogMessage("Unable to Dispose of LibScan: " + e);
                }            
            }
        }
    }
}