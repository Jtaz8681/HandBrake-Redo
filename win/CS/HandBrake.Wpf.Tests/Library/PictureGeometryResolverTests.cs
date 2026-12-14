namespace HandBrake.Wpf.Tests.Library
{
    using System;

    using HandBrake.Interop.Interop.Interfaces.Model.Picture;

    using HandBrakeWPF.Model.Filters;
    using HandBrakeWPF.Model.Picture;
    using HandBrakeWPF.Services.Encode;
    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Scan.Model;

    using Xunit;

    /// <summary>
    /// The output geometry the Picture tab computes for a preset and a scanned title (<see cref="PictureGeometryResolver.ResolveForTitle"/>),
    /// which is what the Library Monitor now hands to the encoder. The expected numbers are libhb's hb_set_anamorphic_size2
    /// arithmetic (libhb/hb.c): with "optimal size" the storage size fills the preset's limit in both dimensions and, in the
    /// automatic anamorphic mode, the PAR is adjusted so the display aspect of the source is kept.
    /// </summary>
    public class PictureGeometryResolverTests
    {
        /// <summary>A preset shaped like the built-in resolution presets: optimal size within the limit, automatic crop and PAR, keep display aspect, no upscaling.</summary>
        private static EncodeTask LimitPreset(int maxWidth, int maxHeight, bool allowUpscaling = false, CropMode cropMode = CropMode.Automatic, Anamorphic anamorphic = Anamorphic.Automatic)
        {
            return new EncodeTask
            {
                MaxWidth = maxWidth,
                MaxHeight = maxHeight,
                OptimalSize = true,
                AllowUpscaling = allowUpscaling,
                KeepDisplayAspect = true,
                Anamorphic = anamorphic,
                Cropping = new Cropping { CropMode = (int)cropMode },
            };
        }

        private static Title Title(int width, int height, int parWidth = 1, int parHeight = 1, Cropping autoCrop = null, Cropping looseCrop = null)
        {
            return new Title
            {
                SourcePath = @"Z:\L\M.mkv",
                TitleNumber = 1,
                Resolution = new Size(width, height),
                ParVal = new Size(parWidth, parHeight),
                AutoCropDimensions = autoCrop ?? new Cropping(),
                LooseCropDimensions = looseCrop ?? new Cropping(),
            };
        }

        private static double DisplayAspect(EncodeTask task)
        {
            return (double)task.Width * task.PixelAspectX / task.PixelAspectY / (double)task.Height;
        }

        [Fact]
        public void A_480p_Preset_On_A_1920x960_Title_Fills_720x480_And_Keeps_The_2_1_Display_Aspect_With_A_4_3_PAR()
        {
            EncodeTask task = LimitPreset(720, 480);

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960));

            Assert.Equal(720, task.Width);
            Assert.Equal(480, task.Height);
            Assert.Equal(4, task.PixelAspectX);
            Assert.Equal(3, task.PixelAspectY);
            Assert.Equal(960, task.DisplayWidth);   // 720 * 4/3: a 2:1 picture, the source's display aspect
            Assert.Equal(2.0, DisplayAspect(task), 6);
            Assert.Equal(0, task.Cropping.Top);
            Assert.Equal(0, task.Cropping.Bottom);
            Assert.Equal(0, task.Cropping.Left);
            Assert.Equal(0, task.Cropping.Right);
        }

        [Fact]
        public void The_Resolved_Size_Is_Mod_2_And_Never_Exceeds_The_Limit()
        {
            foreach (int maxWidth in new[] { 720, 721, 854, 1280, 1921 })
            {
                foreach (int maxHeight in new[] { 480, 481, 480 + 1, 720, 1079 })
                {
                    EncodeTask task = LimitPreset(maxWidth, maxHeight);
                    PictureGeometryResolver.ResolveForTitle(task, Title(1919, 959, 4, 3, new Cropping { Top = 3, Bottom = 5, Left = 7, Right = 1 }));
                    Assert.True(task.Width > 0 && task.Height > 0, $"{maxWidth}x{maxHeight}: {task.Width}x{task.Height}");
                    Assert.Equal(0, task.Width.Value % 2);
                    Assert.Equal(0, task.Height.Value % 2);
                    Assert.True(task.Width <= maxWidth, $"{maxWidth}x{maxHeight}: width {task.Width}");
                    Assert.True(task.Height <= maxHeight, $"{maxWidth}x{maxHeight}: height {task.Height}");
                    Assert.False(task.PixelAspectX == 0 && task.PixelAspectY == 0);
                    Assert.True(task.DisplayWidth > 0);
                }
            }
        }

        [Fact]
        public void A_1080p_Preset_On_A_1920x960_Title_Does_Not_Upscale_Beyond_The_Source()
        {
            EncodeTask task = LimitPreset(1920, 1080);

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960));

            Assert.Equal(1920, task.Width);
            Assert.Equal(960, task.Height);
            Assert.Equal(1, task.PixelAspectX);
            Assert.Equal(1, task.PixelAspectY);
            Assert.Equal(1920, task.DisplayWidth);
        }

        [Fact]
        public void AllowUpscaling_Lets_The_Same_Preset_Grow_A_Smaller_Title_To_The_Limit()
        {
            EncodeTask kept = LimitPreset(1920, 1080, allowUpscaling: false);
            PictureGeometryResolver.ResolveForTitle(kept, Title(1280, 640));
            Assert.Equal(1280, kept.Width);
            Assert.Equal(640, kept.Height);

            EncodeTask upscaled = LimitPreset(1920, 1080, allowUpscaling: true);
            PictureGeometryResolver.ResolveForTitle(upscaled, Title(1280, 640));
            Assert.Equal(1920, upscaled.Width);
            Assert.Equal(1080, upscaled.Height);
            Assert.Equal(2.0, DisplayAspect(upscaled), 6);   // still the source's 2:1 display aspect
        }

        [Fact]
        public void Automatic_Crop_Uses_The_Title_Detected_Crop()
        {
            EncodeTask task = LimitPreset(1920, 1080, cropMode: CropMode.Automatic);

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960, autoCrop: new Cropping { Top = 20, Bottom = 20, Left = 0, Right = 0 }));

            Assert.Equal(20, task.Cropping.Top);
            Assert.Equal(20, task.Cropping.Bottom);
            Assert.Equal(0, task.Cropping.Left);
            Assert.Equal(0, task.Cropping.Right);
            Assert.Equal((int)CropMode.Automatic, task.Cropping.CropMode);
            Assert.Equal(1920, task.Width);
            Assert.Equal(920, task.Height);   // the cropped height, kept: the limit does not reach it
            Assert.Equal(1, task.PixelAspectX);
            Assert.Equal(1, task.PixelAspectY);
        }

        [Fact]
        public void Loose_Crop_Uses_The_Title_Loose_Crop()
        {
            EncodeTask task = LimitPreset(1920, 1080, cropMode: CropMode.Loose);
            task.Cropping = new Cropping { Top = 99, Bottom = 99, Left = 99, Right = 99, CropMode = (int)CropMode.Loose };

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960, autoCrop: new Cropping { Top = 20 }, looseCrop: new Cropping { Top = 2, Bottom = 2, Left = 2, Right = 2 }));

            Assert.Equal(2, task.Cropping.Top);
            Assert.Equal(2, task.Cropping.Bottom);
            Assert.Equal(2, task.Cropping.Left);
            Assert.Equal(2, task.Cropping.Right);
            Assert.Equal(1916, task.Width);
            Assert.Equal(956, task.Height);
        }

        [Fact]
        public void Custom_Crop_Keeps_The_Preset_Crop_And_Ignores_The_Title_Detected_Crop()
        {
            EncodeTask task = LimitPreset(1920, 1080, cropMode: CropMode.Custom);
            task.Cropping = new Cropping { Top = 0, Bottom = 0, Left = 10, Right = 10, CropMode = (int)CropMode.Custom };

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960, autoCrop: new Cropping { Top = 20, Bottom = 20, Left = 0, Right = 0 }));

            Assert.Equal(0, task.Cropping.Top);
            Assert.Equal(0, task.Cropping.Bottom);
            Assert.Equal(10, task.Cropping.Left);
            Assert.Equal(10, task.Cropping.Right);
            Assert.Equal(1900, task.Width);
            Assert.Equal(960, task.Height);
        }

        [Fact]
        public void No_Crop_Ignores_The_Title_Detected_Crop()
        {
            EncodeTask task = LimitPreset(1920, 1080, cropMode: CropMode.None);

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960, autoCrop: new Cropping { Top = 20, Bottom = 20 }));

            Assert.Equal(0, task.Cropping.Top);
            Assert.Equal(0, task.Cropping.Bottom);
            Assert.Equal(1920, task.Width);
            Assert.Equal(960, task.Height);
        }

        [Fact]
        public void An_Anamorphic_Source_Keeps_Its_PAR_And_Display_Size_Within_The_Limit()
        {
            EncodeTask task = LimitPreset(1920, 1080);

            PictureGeometryResolver.ResolveForTitle(task, Title(1440, 1080, parWidth: 4, parHeight: 3));   // 4:3 storage, 16:9 display

            Assert.Equal(1440, task.Width);    // the storage size is not stretched to the limit's width...
            Assert.Equal(1080, task.Height);
            Assert.Equal(4, task.PixelAspectX);    // ...the source PAR survives...
            Assert.Equal(3, task.PixelAspectY);
            Assert.Equal(1920, task.DisplayWidth);    // ...and so does the 1920x1080 display picture
        }

        [Fact]
        public void Custom_Anamorphic_Keeps_The_Preset_PAR_And_Resizes_To_Hold_The_Display_Aspect()
        {
            EncodeTask task = LimitPreset(1920, 1080, anamorphic: Anamorphic.Custom);
            task.PixelAspectX = 1;
            task.PixelAspectY = 1;

            PictureGeometryResolver.ResolveForTitle(task, Title(1440, 1080, parWidth: 4, parHeight: 3));

            Assert.Equal(1, task.PixelAspectX);
            Assert.Equal(1, task.PixelAspectY);
            Assert.Equal(1440, task.Width);
            Assert.Equal(810, task.Height);   // 1440x810 at 1:1 is the source's 16:9 display picture
            Assert.Equal(16.0 / 9.0, DisplayAspect(task), 6);
        }

        [Fact]
        public void Rotation_And_Custom_Padding_Travel_Into_The_Libhb_Job()
        {
            EncodeTask task = LimitPreset(1920, 1080);
            task.Rotation = 90;
            task.Padding.Set(10, 10, 0, 0, "black", PaddingMode.Custom);   // top 10, bottom 10

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960));
            PictureSettingsJob job = PictureGeometryResolver.CreateJob(task, HandBrakeWPF.Model.Picture.ChangedPictureField.Width, 0);

            Assert.Equal(90, job.RotateAngle);
            Assert.Equal(10, job.Pad.Top);
            Assert.Equal(10, job.Pad.Bottom);
            Assert.Equal(0, job.Pad.Left);
            Assert.Equal(0, job.Pad.Right);

            // A 90° turn makes the title 960x1920 for libhb: the 1080p limit caps the stored height at 1080 and the PAR follows,
            // so the display picture (540x1080) keeps the rotated source's 1:2 display aspect.
            Assert.Equal(960, task.Width);
            Assert.Equal(1080, task.Height);
            Assert.Equal(9, task.PixelAspectX);
            Assert.Equal(16, task.PixelAspectY);
            Assert.Equal(540, task.DisplayWidth);
            Assert.Equal(0.5, DisplayAspect(task), 6);
        }

        [Fact]
        public void A_Title_Without_Picture_Geometry_Is_Refused_Instead_Of_Producing_An_Unencodable_Task()
        {
            EncodeTask noResolution = LimitPreset(720, 480);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PictureGeometryResolver.ResolveForTitle(noResolution, new Title { SourcePath = @"Z:\L\audio.mkv" }));
            Assert.Contains("no picture geometry", error.Message);

            EncodeTask emptyResolution = LimitPreset(720, 480);
            Assert.Throws<InvalidOperationException>(() => PictureGeometryResolver.ResolveForTitle(emptyResolution, Title(0, 0)));

            EncodeTask noPar = LimitPreset(720, 480);
            Title title = Title(1920, 960);
            title.ParVal = null;
            Assert.Throws<InvalidOperationException>(() => PictureGeometryResolver.ResolveForTitle(noPar, title));
        }

        [Fact]
        public void ResolveForTitle_Leaves_The_Limits_And_Flags_On_The_Task_Alone()
        {
            EncodeTask task = LimitPreset(720, 480);

            PictureGeometryResolver.ResolveForTitle(task, Title(1920, 960));

            Assert.Equal(720, task.MaxWidth);
            Assert.Equal(480, task.MaxHeight);
            Assert.True(task.OptimalSize);
            Assert.False(task.AllowUpscaling);
            Assert.True(task.KeepDisplayAspect);
            Assert.Equal(Anamorphic.Automatic, task.Anamorphic);
        }
    }
}
