namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;
    using System.Windows;

    using HandBrakeWPF.Services.Interfaces;

    /// <summary>An IErrorService that records every message box instead of showing one; answers <see cref="Answer"/>.</summary>
    public sealed class FakeErrorService : IErrorService
    {
        public List<string> Messages { get; } = new List<string>();

        /// <summary>"header: message" of the last message box shown.</summary>
        public string LastMessage => this.Messages.Count == 0 ? null : this.Messages[this.Messages.Count - 1];

        public MessageBoxResult Answer { get; set; } = MessageBoxResult.Yes;

        public void ShowError(string message, string solution, string details)
        {
            this.Messages.Add("error: " + message);
        }

        public void ShowError(string message, string solution, Exception exception)
        {
            this.Messages.Add("error: " + message);
        }

        public MessageBoxResult ShowMessageBox(string message, string header, MessageBoxButton buttons, MessageBoxImage image)
        {
            this.Messages.Add(header + ": " + message);
            return this.Answer;
        }
    }
}
