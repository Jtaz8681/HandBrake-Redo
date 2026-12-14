namespace HandBrakeWPF.Services.Library.Interfaces
{
    using System;

    using HandBrake.App.Core.Library.Decisions;

    public interface IMediaProber
    {
        /// <summary>Returns null when the file cannot be probed within the timeout.</summary>
        ProbedMedia Probe(string path, TimeSpan timeout);
    }
}
