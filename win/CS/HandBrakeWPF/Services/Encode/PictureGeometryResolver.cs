// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PictureGeometryResolver.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   The picture-geometry arithmetic of the Picture tab, shared by the GUI and the Library Monitor.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Encode
{
    using System;
    using System.Globalization;

    using HandBrake.Interop.Interop;
    using HandBrake.Interop.Interop.Interfaces.Model.Picture;

    using HandBrakeWPF.Model.Filters;
    using HandBrakeWPF.Model.Picture;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Scan.Model;

    /// <summary>
    /// Resolves the output picture geometry of an <see cref="EncodeTask"/> (width, height, PAR, display width) the way the
    /// Picture tab does: build the libhb job from the task's picture settings, ask <c>hb_set_anamorphic_size2</c> and write
    /// the answer back. <see cref="ViewModels.PictureSettingsViewModel"/> delegates its recalculation to this class and the
    /// Library Monitor's <c>LibraryEncodeTaskBuilder</c> runs the same steps for a scanned title, so both encode what the
    /// Picture tab shows for the same preset and title. A preset template only carries the limits (MaxWidth/MaxHeight, crop
    /// mode, anamorphic mode): Width/Height/PAR are always per-title values.
    /// </summary>
    public static class PictureGeometryResolver
    {
        /* The Picture tab's building blocks. PictureSettingsViewModel calls these; nothing here touches UI state. */

        /// <summary>
        /// Builds the libhb job from the task's current picture settings (crop, padding, rotation, anamorphic mode, PAR, limits).
        /// </summary>
        /// <param name="task">The task whose picture settings describe the job.</param>
        /// <param name="changedField">The field changed last: it decides whether the PAR is reduced and how a custom display width maps onto the PAR.</param>
        /// <param name="displayHeight">The display height the Picture tab last showed (0 when there is none).</param>
        /// <returns>The <see cref="PictureSettingsJob"/> for <see cref="Resolve"/>.</returns>
        public static PictureSettingsJob CreateJob(EncodeTask task, ChangedPictureField changedField, int displayHeight)
        {
            Cropping crop = task.Cropping ?? new Cropping();
            PaddingFilter pad = task.Padding ?? new PaddingFilter();
            int displayWidth = RoundDisplayWidth(task.DisplayWidth);

            PictureSettingsJob job = new PictureSettingsJob
            {
                Width = task.Width ?? 0,
                Height = task.Height ?? 0,
                ItuPar = false,
                ParW = task.Anamorphic == Anamorphic.None ? 1 : task.PixelAspectX,
                ParH = task.Anamorphic == Anamorphic.None ? 1 : task.PixelAspectY,
                MaxWidth = task.MaxWidth ?? 0,
                MaxHeight = task.MaxHeight ?? 0,
                KeepDisplayAspect = task.KeepDisplayAspect,
                AnamorphicMode = task.Anamorphic,
                Crop = new Cropping(crop.Top, crop.Bottom, crop.Left, crop.Right, (int)CropMode.Custom),
                Pad = new Padding(pad.Y, pad.Bottom, pad.X, pad.Right),
                RotateAngle = task.Rotation,
                Hflip = task.FlipVideo ? 1 : 0,
                DarWidth = displayWidth,
                DarHeight = displayHeight,
            };

            if (task.Anamorphic == Anamorphic.Custom && changedField == ChangedPictureField.DisplayWidth)
            {
                job.ParW = displayWidth; // num
                job.ParH = job.Width; // den
            }

            // Reduce the Par W/H if we can. Don't do it while the user is altering the PAR controls through as it will mess with the result.
            if (changedField != ChangedPictureField.ParH && changedField != ChangedPictureField.ParW)
            {
                HandBrakeUtils.Reduce(job.ParW, job.ParH, out long x, out long y);
                job.ParW = (int)y;
                job.ParH = (int)x;
            }

            return job;
        }

        /// <summary>
        /// Builds the libhb description of the source title (its storage size and PAR; the job's crop is applied by libhb itself).
        /// </summary>
        public static PictureSettingsTitle CreateTitle(int width, int height, int parWidth, int parHeight)
        {
            return new PictureSettingsTitle
            {
                Width = width,
                Height = height,
                ParW = parWidth,
                ParH = parHeight,
            };
        }

        /// <summary>The keep-setting for the field changed last (<see cref="Recalculate"/> step 2 of the Picture tab).</summary>
        public static HandBrakePictureHelpers.KeepSetting GetKeepSetting(ChangedPictureField changedField, bool keepDisplayAspect)
        {
            HandBrakePictureHelpers.KeepSetting setting = 0;
            switch (changedField)
            {
                case ChangedPictureField.Width:
                    setting = HandBrakePictureHelpers.KeepSetting.HB_KEEP_WIDTH;
                    break;
                case ChangedPictureField.Height:
                    setting = HandBrakePictureHelpers.KeepSetting.HB_KEEP_HEIGHT;
                    break;
                case ChangedPictureField.DisplayWidth:
                    setting = HandBrakePictureHelpers.KeepSetting.HB_KEEP_DISPLAY_WIDTH;
                    break;
                case ChangedPictureField.ParW:
                case ChangedPictureField.ParH:
                    setting = HandBrakePictureHelpers.KeepSetting.HB_KEEP_HEIGHT;
                    break;
                case ChangedPictureField.Padding:
                    setting = HandBrakePictureHelpers.KeepSetting.HB_KEEP_PAD;
                    break;
            }

            if (keepDisplayAspect)
            {
                setting |= HandBrakePictureHelpers.KeepSetting.HB_KEEP_DISPLAY_ASPECT;
            }

            return setting;
        }

        /// <summary>The libhb flags: upscaling allowed, and "optimal size" (fill the limit).</summary>
        public static HandBrakePictureHelpers.FlagsSetting GetFlags(bool allowUpscaling, bool optimalSize)
        {
            HandBrakePictureHelpers.FlagsSetting flag = 0;
            if (allowUpscaling)
            {
                flag = HandBrakePictureHelpers.FlagsSetting.HB_GEO_SCALE_UP;
            }

            if (optimalSize)
            {
                flag |= HandBrakePictureHelpers.FlagsSetting.HB_GEO_SCALE_BEST;
            }

            return flag;
        }

        /// <summary>Asks libhb for the output width/height/PAR of <paramref name="job"/> for the source <paramref name="title"/>.</summary>
        public static AnamorphicResult Resolve(PictureSettingsJob job, PictureSettingsTitle title, ChangedPictureField changedField, bool keepDisplayAspect, bool allowUpscaling, bool optimalSize)
        {
            return HandBrakePictureHelpers.GetAnamorphicSize(job, title, GetKeepSetting(changedField, keepDisplayAspect), GetFlags(allowUpscaling, optimalSize));
        }

        /// <summary>
        /// Writes a resolved geometry onto the task: Width, Height, PAR (a zero component becomes 1, as the Picture tab does)
        /// and the display width. Custom padding is not part of libhb's answer, so it is added for display purposes only.
        /// </summary>
        public static void ApplyResult(EncodeTask task, AnamorphicResult result)
        {
            task.Width = result.OutputWidth;
            task.Height = result.OutputHeight;
            task.PixelAspectX = result.OutputParWidth;
            task.PixelAspectY = result.OutputParHeight;

            if (task.PixelAspectX == 0)
            {
                task.PixelAspectX = 1;
            }

            if (task.PixelAspectY == 0)
            {
                task.PixelAspectY = 1;
            }

            if (task.Padding != null && task.Padding.Mode == PaddingMode.Custom)
            {
                result.OutputWidth = result.OutputWidth + task.Padding.X + task.Padding.Right;
                result.OutputHeight = result.OutputHeight + task.Padding.Y + task.Padding.Bottom;
            }

            task.DisplayWidth = Math.Round((double)result.OutputWidth * result.OutputParWidth / result.OutputParHeight, 0);
        }

        /// <summary>Rounds a value to the nearest even (mod-2) storage size, as the Picture tab's width/height boxes do.</summary>
        public static int GetModulusValue(double value)
        {
            double remainder = value % 2;

            if (remainder.Equals(0.0d))
            {
                return (int)Math.Abs(value);
            }

            double result = remainder >= 1
                       ? value + (2 - remainder)
                       : value - remainder;

            return (int)Math.Abs(result);
        }

        /// <summary>The value, limited to <paramref name="max"/> when the task has one.</summary>
        public static int GetRes(int value, int? max)
        {
            return max.HasValue ? (value > max.Value ? max.Value : value) : value;
        }

        /// <summary>
        /// Sets the task's crop values for a title under a crop mode, the way the Picture tab does when a source is set:
        /// Custom keeps the values already on the task (the preset's own numbers), Automatic and Loose take the title's detected
        /// crop, None crops nothing.
        /// </summary>
        public static void ApplyCropping(EncodeTask task, Title title, CropMode cropMode)
        {
            if (cropMode == CropMode.Custom)
            {
                return;
            }

            Cropping detected = cropMode == CropMode.Automatic ? title.AutoCropDimensions : cropMode == CropMode.Loose ? title.LooseCropDimensions : null;
            task.Cropping.Top = detected?.Top ?? 0;
            task.Cropping.Bottom = detected?.Bottom ?? 0;
            task.Cropping.Left = detected?.Left ?? 0;
            task.Cropping.Right = detected?.Right ?? 0;
            task.Cropping.CropMode = (int)cropMode;
        }

        /* Recalculation */

        /// <summary>
        /// One recalculation of the task against a source for the field changed last: the core of the Picture tab's
        /// RecalculatePictureSettingsProperties (hb_set_anamorphic_size2 plus the write-back). Returns the libhb answer, which
        /// <see cref="ApplyResult"/> has already copied onto the task (custom padding added to the result's width/height for display).
        /// </summary>
        public static AnamorphicResult Recalculate(EncodeTask task, PictureSettingsTitle source, ChangedPictureField changedField, int displayHeight)
        {
            AnamorphicResult result = Resolve(CreateJob(task, changedField, displayHeight), source, changedField, task.KeepDisplayAspect, task.AllowUpscaling, task.OptimalSize);
            ApplyResult(task, result);
            return result;
        }

        /// <summary>
        /// Resolves the complete output geometry of a task for a scanned title without the Picture tab: the steps
        /// PictureSettingsViewModel.SetSource performs once a source is set. The task carries the preset's picture settings
        /// (limits, crop mode, anamorphic mode, rotation, padding); afterwards Width, Height, PAR, DisplayWidth and the
        /// crop values are the ones the GUI encodes with for this title.
        /// </summary>
        /// <exception cref="InvalidOperationException">The title has no picture geometry (no resolution or PAR), so no output size exists.</exception>
        public static AnamorphicResult ResolveForTitle(EncodeTask task, Title title)
        {
            if (title == null)
            {
                throw new ArgumentNullException(nameof(title));
            }

            Size resolution = title.Resolution;
            Size par = title.ParVal;
            if (resolution == null || resolution.IsEmpty || par == null)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The scanned title has no picture geometry (resolution {0}, PAR {1}), so the output size cannot be resolved.",
                        resolution == null ? "none" : resolution.Width + "x" + resolution.Height,
                        par == null ? "none" : par.Width + ":" + par.Height));
            }

            ApplyCropping(task, title, (CropMode)task.Cropping.CropMode);
            PictureSettingsTitle source = CreateTitle(resolution.Width, resolution.Height, par.Width, par.Height);

            // The Picture tab reacts to the crop mode first, then sizes the output for the title from a modulus-clean estimate
            // bounded by the limits, and takes libhb's answer (which handles the MaxWidth/MaxHeight and aspect corrections).
            AnamorphicResult cropped = Recalculate(task, source, ChangedPictureField.Crop, 0);
            task.Width = GetModulusValue(GetRes(resolution.Width - task.Cropping.Left - task.Cropping.Right, task.MaxWidth));
            task.Height = GetModulusValue(GetRes(resolution.Height - task.Cropping.Top - task.Cropping.Bottom, task.MaxHeight));
            return Recalculate(task, source, ChangedPictureField.Width, cropped.OutputHeight);
        }

        /// <summary>The task's display width as an int, the way the Picture tab's display-width box shows it (0 when unset).</summary>
        private static int RoundDisplayWidth(double? displayWidth)
        {
            if (displayWidth.HasValue && !double.IsInfinity(displayWidth.Value))
            {
                if (int.TryParse(Math.Round(displayWidth.Value, 0).ToString(CultureInfo.InvariantCulture), out int value))
                {
                    return value;
                }
            }

            return 0;
        }
    }
}
