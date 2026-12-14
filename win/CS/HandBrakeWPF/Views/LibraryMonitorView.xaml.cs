// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryMonitorView.xaml.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Interaction logic for LibraryMonitorView.xaml
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Views
{
    using System;
    using System.Windows;

    using HandBrakeWPF.Helpers;
    using HandBrakeWPF.ViewModels;

    /// <summary>
    /// The Library Monitor window.
    /// </summary>
    public partial class LibraryMonitorView : Window
    {
        public LibraryMonitorView()
        {
            this.InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowHelper.SetDarkMode(this);
        }

        /// <summary>
        /// The Limit box commits on every change; when it loses focus it also shows the committed value again ("007" -> "7",
        /// a rejected text -> the limit in force). Nothing to do without a view model (the designer).
        /// </summary>
        private void BackupLimitBox_LostFocus(object sender, RoutedEventArgs e)
        {
            (this.DataContext as LibraryMonitorViewModel)?.RefreshBackupLimitText();
        }
    }
}
