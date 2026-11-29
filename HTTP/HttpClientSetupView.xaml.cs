#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using System.Windows.Controls;
using System.Windows;

namespace DaleGhent.NINA.GroundStation.HTTP {

    /// <summary>
    /// Interaction logic for HttpClientSetup.xaml
    /// </summary>
    public partial class HttpClientSetupView : UserControl {

        public HttpClientSetupView() {
            InitializeComponent();
        }

        private void PasswordLoaded(object sender, RoutedEventArgs e) {
            if (sender is PasswordBox box && box.DataContext is HttpClientSetup setup) {
                box.Password = setup.HttpAuthPassword ?? string.Empty;
            }
        }

        private void PasswordChanged(object sender, RoutedEventArgs e) {
            if (sender is PasswordBox box && box.DataContext is HttpClientSetup setup && box.Password != setup.HttpAuthPassword) {
                setup.HttpAuthPassword = box.Password;
                setup.PasswordEdited = true;
            }
        }
    }
}
