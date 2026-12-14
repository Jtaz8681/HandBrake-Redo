namespace HandBrakeWPF.Services.Library.Interfaces
{
    using System;

    using HandBrake.App.Core.Library.Decisions;

    using HandBrakeWPF.Services.Scan.Model;

    public interface IMediaProber
    {
        /// <summary>Returns null when the file cannot be probed within the timeout.</summary>
        ProbedMedia Probe(string path, TimeSpan timeout);

        /// <summary>Returns the main <see cref="Title"/> for an encode, or null when the file cannot be scanned within the timeout.</summary>
        Title ProbeTitle(string path, TimeSpan timeout);
    }
}
