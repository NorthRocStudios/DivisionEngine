//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Text;
using System.Text.Json;

namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Writes <see cref="DsdfDocument"/> values as the normative v0.1 UTF-8 JSON form.
    /// </summary>
    /// <remarks>
    /// The writer validates before writing and emits only the members the specification
    /// defines, in a stable order, so assets diff cleanly in version control. There is no
    /// binary writer: the reserved <c>dsdfb</c> container is a prototype input form and a
    /// future home for baked payloads, not a v0.1 conformance requirement.
    /// </remarks>
    public static class DsdfWriter
    {
        /// <summary>Serialises a document to JSON.</summary>
        /// <param name="document">Document to write.</param>
        /// <param name="indented">Whether to pretty-print the JSON.</param>
        /// <exception cref="DsdfFormatException">The document is invalid.</exception>
        public static string WriteJson(DsdfDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            DsdfValidator.Validate(document);

            using MemoryStream stream = new();
            JsonWriterOptions options = new() { Indented = indented };
            using (Utf8JsonWriter writer = new(stream, options))
            {
                writer.WriteStartObject();
                writer.WriteString("format", DsdfDocument.Format);
                writer.WriteString("version", $"{document.VersionMajor}.{document.VersionMinor}");
                writer.WriteString("units", document.Units);
                writer.WriteString("up", document.Up);

                writer.WritePropertyName("meta");
                writer.WriteStartObject();
                writer.WriteString("name", document.Metadata.Name);
                WriteOptionalString(writer, "author", document.Metadata.Author);
                WriteOptionalString(writer, "license", document.Metadata.License);
                WriteOptionalString(writer, "description", document.Metadata.Description);
                WriteOptionalString(writer, "source", document.Metadata.Source);
                WriteOptionalString(writer, "generator", document.Metadata.Generator);
                WriteOptionalString(writer, "created", document.Metadata.Created);
                if (document.Metadata.Tags.Count > 0)
                {
                    writer.WritePropertyName("tags");
                    writer.WriteStartArray();
                    foreach (string tag in document.Metadata.Tags) writer.WriteStringValue(tag);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();

                if (document.Bounds is { } bounds)
                {
                    writer.WritePropertyName("bounds");
                    writer.WriteStartArray();
                    WriteVector3(writer, bounds.Min);
                    WriteVector3(writer, bounds.Max);
                    writer.WriteEndArray();
                }

                if (document.Materials.Count > 0)
                {
                    writer.WritePropertyName("materials");
                    writer.WriteStartArray();
                    foreach (DsdfMaterial material in document.Materials)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", material.Name);
                        writer.WritePropertyName("base_color");
                        WriteColor(writer, material.BaseColor);
                        WriteOptionalNumber(writer, "metallic", material.Metallic, 0f);
                        WriteOptionalNumber(writer, "roughness", material.Roughness, 1f);
                        WriteOptionalNumber(writer, "specular", material.Specular, 1f);
                        WriteOptionalNumber(writer, "ior", material.Ior, 1.5f);
                        WriteOptionalNumber(writer, "transmission", material.Transmission, 0f);
                        if (material.AbsorptionColor.x != 1f || material.AbsorptionColor.y != 1f ||
                            material.AbsorptionColor.z != 1f || material.AbsorptionColor.w != 1f)
                        {
                            writer.WritePropertyName("absorption_color");
                            WriteColor(writer, material.AbsorptionColor);
                        }
                        WriteOptionalNumber(writer, "absorption_distance", material.AbsorptionDistance, 1f);
                        if (material.Emission.x != 0f || material.Emission.y != 0f || material.Emission.z != 0f)
                        {
                            writer.WritePropertyName("emission");
                            writer.WriteStartArray();
                            writer.WriteNumberValue(material.Emission.x);
                            writer.WriteNumberValue(material.Emission.y);
                            writer.WriteNumberValue(material.Emission.z);
                            writer.WriteEndArray();
                        }
                        WriteOptionalNumber(writer, "emission_strength", material.EmissionStrength, 1f);
                        WriteOptionalNumber(writer, "normal_strength", material.NormalStrength, 1f);
                        WriteOptionalNumber(writer, "occlusion", material.Occlusion, 1f);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                if (document.Controls.Count > 0)
                {
                    writer.WritePropertyName("controls");
                    writer.WriteStartArray();
                    foreach (DsdfControl control in document.Controls)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", control.Name);
                        writer.WriteNumber("default", control.DefaultValue);
                        writer.WriteNumber("min", control.Minimum);
                        writer.WriteNumber("max", control.Maximum);
                        writer.WritePropertyName("targets");
                        writer.WriteStartArray();
                        foreach (DsdfControlTarget target in control.Targets)
                        {
                            writer.WriteStartArray();
                            writer.WriteNumberValue(target.NodeIndex);
                            writer.WriteNumberValue(target.ParamIndex);
                            writer.WriteEndArray();
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                writer.WritePropertyName("graph");
                writer.WriteStartObject();
                writer.WriteNumber("root", document.Root);
                writer.WritePropertyName("nodes");
                writer.WriteStartArray();
                foreach (DsdfNode node in document.Nodes)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(node.Opcode);

                    writer.WriteStartArray();
                    foreach (float parameter in node.Parameters) writer.WriteNumberValue(parameter);
                    writer.WriteEndArray();

                    writer.WriteStartArray();
                    foreach (int input in node.Inputs) writer.WriteNumberValue(input);
                    writer.WriteEndArray();
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        /// <summary>Serialises a document and writes it to a file.</summary>
        /// <param name="document">Document to write.</param>
        /// <param name="path">Destination path, normally ending in <c>.dsdf</c>.</param>
        public static void WriteFile(DsdfDocument document, string path)
        {
            ArgumentNullException.ThrowIfNull(document);
            string content = WriteJson(document);
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        private static void WriteOptionalString(Utf8JsonWriter writer, string name, string value)
        {
            if (!string.IsNullOrEmpty(value)) writer.WriteString(name, value);
        }

        private static void WriteVector3(Utf8JsonWriter writer, float3 value)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.x);
            writer.WriteNumberValue(value.y);
            writer.WriteNumberValue(value.z);
            writer.WriteEndArray();
        }

        private static void WriteColor(Utf8JsonWriter writer, float4 value)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.x);
            writer.WriteNumberValue(value.y);
            writer.WriteNumberValue(value.z);
            writer.WriteNumberValue(value.w);
            writer.WriteEndArray();
        }

        private static void WriteOptionalNumber(Utf8JsonWriter writer, string name, float value,
            float defaultValue)
        {
            if (value == defaultValue) return;
            writer.WriteNumber(name, value);
        }
    }
}
