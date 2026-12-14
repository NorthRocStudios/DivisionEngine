//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Text.Json;
using System.Text.Json.Serialization;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Serialization
{
    /// <summary>
    /// Stores a <see cref="Curve"/> in JSON as the compact text format it already uses inside
    /// serialized component dictionaries (<c>(Curve:pre:post:keys)</c>).
    /// </summary>
    /// <remarks>
    /// Curve's key list is private and its public surface is read-only, so default
    /// System.Text.Json serialization would write a shape it cannot read back. One shared text
    /// form keeps animation channels in the project file compact and round-trippable.
    /// </remarks>
    public sealed class CurveJsonConverter : JsonConverter<Curve>
    {
        /// <inheritdoc />
        public override Curve? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.String) return new Curve();
            return Curve.TryParse(reader.GetString(), out Curve? curve) ? curve : new Curve();
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, Curve value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.ToString());
        }
    }
}
