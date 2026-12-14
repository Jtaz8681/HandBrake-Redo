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
    }
}
