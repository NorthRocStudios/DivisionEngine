//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Systems
{
    /// <summary>
    /// Immutable snapshot of one texture reload. The editor task list polls
    /// <see cref="TextureSystem.ActiveLoad"/> instead of relying on transient events,
    /// so the task survives world reloads and always reports the newest state.
    /// </summary>
    /// <param name="Id">Identifies the reload session. A new session gets a new id.</param>
    /// <param name="Stage">Human-readable description of the current phase.</param>
    /// <param name="Loaded">Textures processed or prepared so far.</param>
    /// <param name="Total">Textures expected in this reload, or 0 while unknown.</param>
    /// <param name="Fraction">Completion from 0 to 1.</param>
    /// <param name="IsComplete">True for the snapshot published when the session ends.</param>
    /// <param name="Succeeded">Whether the finished session produced usable texture data.</param>
    /// <param name="Error">Failure detail when <paramref name="Succeeded"/> is false.</param>
    public sealed record TextureLoadStatus(
        long Id,
        string Stage,
        int Loaded,
        int Total,
        float Fraction,
        bool IsComplete,
        bool Succeeded,
        string? Error = null)
    {
        /// <summary>Completion clamped to the 0..1 range.</summary>
        public float ClampedFraction => float.IsNaN(Fraction) ? 0f : Math.Clamp(Fraction, 0f, 1f);

        /// <inheritdoc/>
        public override string ToString() => $"{ClampedFraction:P0} - {Stage}";
    }
}
