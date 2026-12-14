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
    using System.Windows.Controls;
    using System.Windows.Data;
    using System.Windows.Input;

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
        /// <summary>The box lost focus: commit what was typed (the Text binding is display-only).</summary>
        private void BackupLimitBox_LostFocus(object sender, RoutedEventArgs e)
        {
            this.CommitBackupLimitBox(sender as TextBox);
        }

        /// <summary>Enter commits the limit like a focus change would.</summary>
        private void BackupLimitBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                this.CommitBackupLimitBox(sender as TextBox);
            }
        }

        /// <summary>
        /// Commits the box text through the view model. A committed value is echoed in canonical form ("007" -> "7"); a
        /// rejected one stays in the box (red border + tooltip) so the user can correct it — the OneWay binding never
        /// re-transfers the source over the typed text.
        /// </summary>
        private void CommitBackupLimitBox(TextBox box)
        {
            if (box == null)
            {
                return;
            }

            LibraryMonitorViewModel viewModel = this.DataContext as LibraryMonitorViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (viewModel.TryCommitBackupLimitText(box.Text, out _))
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            }
        }
    }
}
