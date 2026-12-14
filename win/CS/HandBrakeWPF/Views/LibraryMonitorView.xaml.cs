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
        /// <summary>
        /// The box lost focus: the binding has just committed the text. A valid value is echoed back in its canonical
        /// form ("007" -> "7"); an invalid one is kept as typed (red border + tooltip) so the user can correct it.
        /// </summary>
        private void BackupLimitBox_LostFocus(object sender, RoutedEventArgs e)
        {
            LibraryMonitorViewModel viewModel = this.DataContext as LibraryMonitorViewModel;
            if (viewModel != null && !viewModel.BackupLimitInvalid)
            {
                viewModel.RefreshBackupLimitText();
            }
        }

        /// <summary>Enter commits the limit like a focus change would (the binding updates on LostFocus).</summary>
        private void BackupLimitBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is TextBox box)
            {
                e.Handled = true;
                BindingExpression binding = box.GetBindingExpression(TextBox.TextProperty);
                if (binding != null)
                {
                    binding.UpdateSource();
                }

                LibraryMonitorViewModel viewModel = this.DataContext as LibraryMonitorViewModel;
                if (viewModel != null && !viewModel.BackupLimitInvalid)
                {
                    viewModel.RefreshBackupLimitText();
                }
            }
        }
    }
}
