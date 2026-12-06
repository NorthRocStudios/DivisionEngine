//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Avalonia.Interactivity;
using DivisionEngine.Editor.Windowing;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Asks for the name of a custom editor layout. Names are validated as the user types;
    /// an existing name offers to replace that layout rather than failing after the click.
    /// </summary>
    public partial class LayoutNameDialog : Window
    {
        private readonly List<string> existingNames;
        private bool interacted;

        /// <summary>Creates the dialog with no known existing names.</summary>
        public LayoutNameDialog() : this([])
        {
        }

        /// <summary>Creates the dialog aware of the layouts that can be replaced.</summary>
        public LayoutNameDialog(IEnumerable<string> existingNames)
        {
            InitializeComponent();
            this.existingNames = [.. existingNames];

            NameBox.TextChanged += (_, _) =>
            {
                interacted = true;
                ValidateName();
            };
            Opened += (_, _) =>
            {
                NameBox.Focus();
                NameBox.SelectAll();
            };
            ValidateName();
        }

        private void ValidateName()
        {
            string? error = CustomLayoutStore.ValidateName(NameBox.Text);
            string normalized = CustomLayoutStore.NormalizeName(NameBox.Text);
            bool replaces = error == null && existingNames.Contains(normalized, StringComparer.OrdinalIgnoreCase);

            // Do not greet the user with an error before they have typed anything; the
            // disabled Save button already says the field is required.
            bool showError = interacted && error != null;
            ErrorText.Text = showError ? error! : string.Empty;
            ErrorText.IsVisible = showError;

            HintText.Text = replaces
                ? $"A layout named \"{normalized}\" already exists and will be replaced."
                : string.Empty;
            HintText.IsVisible = replaces;

            SaveButton.Content = replaces ? "Replace" : "Save";
            SaveButton.IsEnabled = error == null;
        }

        private void Ok_Click(object? sender, RoutedEventArgs e)
        {
            if (CustomLayoutStore.ValidateName(NameBox.Text) != null) return;
            Close(CustomLayoutStore.NormalizeName(NameBox.Text));
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
    }
}
