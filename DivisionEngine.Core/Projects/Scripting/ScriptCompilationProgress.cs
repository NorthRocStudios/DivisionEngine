//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Projects.Scripting
{
    /// <summary>
    /// Progress reported by one script compilation pass.
    /// </summary>
    /// <param name="Fraction">Completion from 0 to 1.</param>
    /// <param name="Stage">Human-readable description of the current phase.</param>
    /// <param name="PassId">
    /// Identifies the compile pass that produced this value. Progress from a previous
    /// pass can arrive after the next pass has started on another thread; consumers use
    /// this to discard it instead of moving the progress bar backwards.
    /// </param>
    public readonly record struct ScriptCompilationProgress(
        float Fraction, string Stage, long PassId = 0)
    {
        /// <summary>Completion clamped to the 0..1 range.</summary>
        public float ClampedFraction => float.IsNaN(Fraction) ? 0f : Math.Clamp(Fraction, 0f, 1f);

        /// <inheritdoc/>
        public override string ToString() => $"{ClampedFraction:P0} - {Stage}";
    }
}
