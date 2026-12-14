namespace HandBrake.Wpf.Tests
{
    using System;
    using System.Runtime.CompilerServices;

    using HandBrake.Interop.Interop;

    /// <summary>
    /// Initialises libhb once per test process exactly as the application does at startup
    /// (<c>App.xaml.cs</c> → <c>HandBrakeInstanceManager.Init</c>: <see cref="HandBrakeUtils.RegisterLogger"/>
    /// then <see cref="HandBrakeUtils.EnsureGlobalInit"/>), and closes it on exit the way <c>App.CurrentDomain_ProcessExit</c>
    /// does (<see cref="HandBrakeUtils.DisposeGlobal"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="HandBrakeEncoderHelpers"/> and <see cref="HandBrakeUnitConversionHelpers"/> refuse to run their static
    /// constructors before the global init, and every type the view-model tests construct goes through them
    /// (<c>AudioBehaviours</c> asks for the AAC encoder, <c>Preset</c> owns an <c>AudioBehaviours</c>,
    /// <see cref="HandBrakeLanguagesHelper"/> iterates <c>hb_language_get_next</c>). The application performs the init
    /// before any window exists, so this is a fixture concern, not a product one.
    /// </remarks>
    internal static class LibHbInitialisation
    {
        /// <summary>
        /// The tests use audio encoders, mixdowns, sample rates, framerates and languages only. Probing the GPU drivers
        /// buys nothing here, and <c>hb_global_init_no_hardware</c> is the path the application itself falls back to when
        /// the probe fails (see <see cref="HandBrakeUtils.EnsureGlobalInit"/>).
        /// </summary>
        private const bool InitNoHardware = true;

        [ModuleInitializer]
        internal static void Initialise()
        {
            try
            {
                HandBrakeUtils.RegisterLogger();
                HandBrakeUtils.EnsureGlobalInit(InitNoHardware);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(
                    "HandBrake.Wpf.Tests could not initialise libhb. The test host P/Invokes hb.dll from its own output " +
                    "folder (HandBrake.Wpf.Tests/bin/Release/net10.0-windows10.0.17763.0/win-x64/); stage the native build " +
                    "output there first: cp \"F:/App Ideas/hb-build/out/hb.dll\" <that folder>. " + e.Message,
                    e);
            }

            AppDomain.CurrentDomain.ProcessExit += (sender, args) => HandBrakeUtils.DisposeGlobal();
        }
    }
}
