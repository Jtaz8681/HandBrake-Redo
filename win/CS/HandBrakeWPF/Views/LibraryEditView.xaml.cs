// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LibraryEditView.xaml.cs" company="HandBrake Project (https://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Interaction logic for LibraryEditView.xaml
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Views
{
    using System;
    using System.Windows;

    using HandBrakeWPF.Helpers;

    /// <summary>
    /// The add / edit library dialog.
    /// </summary>
    public partial class LibraryEditView : Window
    {
        public LibraryEditView()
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
