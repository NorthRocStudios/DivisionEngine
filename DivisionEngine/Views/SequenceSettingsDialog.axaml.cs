//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Avalonia.Interactivity;
using DivisionEngine.Animations;
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Edits a sequence's name, frame rate, length, playback range mode and output size.
    /// </summary>
    /// <remarks>
    /// The dialog edits a clone and returns it, so cancelling cannot half-apply changes. The
    /// animation window applies the returned values through its undo session and then
    /// normalizes the sequence (which clamps the playhead and in/out range to the new length).
    /// </remarks>
    public partial class SequenceSettingsDialog : Window
    {
        private sealed record TimeModeChoice(SequenceTimeDisplay Mode, string Name);

        private readonly AnimationSequence edited;

        /// <summary>Creates an empty dialog for the XAML previewer.</summary>
        public SequenceSettingsDialog() : this(new AnimationSequence())
        {
        }

        /// <summary>Creates the dialog showing a clone of a sequence's settings.</summary>
        /// <param name="sequence">Sequence to edit.</param>
        public SequenceSettingsDialog(AnimationSequence sequence)
        {
            InitializeComponent();
            edited = sequence.Clone();

            List<TimeModeChoice> modes =
            [
                new(SequenceTimeDisplay.Timecode, "Timecode (HH:MM:SS:FF)"),
                new(SequenceTimeDisplay.Frames, "Frames"),
                new(SequenceTimeDisplay.Seconds, "Seconds"),
            ];
            TimeDisplayBox.ItemsSource = modes;
            TimeDisplayBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<TimeModeChoice>(
                (choice, _) => new TextBlock { Text = choice?.Name ?? string.Empty, FontSize = 11 });
            TimeDisplayBox.SelectedItem = modes.Find(choice => choice.Mode == edited.TimeDisplay) ?? modes[0];

            NameBox.Text = edited.Name;
            FpsBox.Value = (decimal)edited.FramesPerSecond;
            DurationBox.Value = (decimal)edited.Duration;
            WidthBox.Value = edited.OutputWidth;
            HeightBox.Value = edited.OutputHeight;
            LoopBox.IsChecked = edited.Loop;

            Opened += (_, _) =>
            {
                NameBox.Focus();
                NameBox.SelectAll();
            };

            FpsBox.ValueChanged += (_, _) => Validate();
            DurationBox.ValueChanged += (_, _) => Validate();
            NameBox.TextChanged += (_, _) => Validate();
            Validate();
        }

        private void Validate()
        {
            string? error = null;
            if (string.IsNullOrWhiteSpace(NameBox.Text)) error = "The sequence needs a name.";
            else if (FpsBox.Value is not { } fps || fps < 1 || fps > 240)
                error = "Frame rate must be between 1 and 240.";
            else if (DurationBox.Value is not { } duration || duration < 1m / (decimal)fps)
                error = "The duration must be at least one frame.";

            ErrorText.Text = error ?? string.Empty;
            ErrorText.IsVisible = error != null;
            ApplyButton.IsEnabled = error == null;
        }

        private void Ok_Click(object? sender, RoutedEventArgs e)
        {
            if (ApplyButton.IsEnabled == false) return;
            edited.Name = NameBox.Text?.Trim() ?? edited.Name;
            edited.FramesPerSecond = (float)(FpsBox.Value ?? 30m);
            edited.Duration = (float)(DurationBox.Value ?? 10m);
            edited.Loop = LoopBox.IsChecked == true;
            edited.OutputWidth = (int)(WidthBox.Value ?? 1920m);
            edited.OutputHeight = (int)(HeightBox.Value ?? 1080m);
            if (TimeDisplayBox.SelectedItem is TimeModeChoice choice) edited.TimeDisplay = choice.Mode;
            edited.OutPoint = Math.Min(edited.OutPoint, edited.Duration);
            Close(edited);
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
    }
}
