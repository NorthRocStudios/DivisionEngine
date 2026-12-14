//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DivisionEngine.Dsdf
{
    /// <summary>Wire form a DSDF document was read from.</summary>
    public enum DsdfPayloadForm
    {
        /// <summary>UTF-8 JSON text, the normative v0.1 form.</summary>
        Json,
        /// <summary>The prototype <c>DSDF</c>+CBOR container (<c>dsdfb</c>).</summary>
        Binary,
    }

    /// <summary>Result of reading a DSDF document.</summary>
    public sealed class DsdfReadResult
    {
        internal DsdfReadResult(DsdfDocument document, DsdfPayloadForm form, List<string> warnings)
        {
            Document = document;
            Form = form;
            Warnings = warnings;
        }

        /// <summary>The parsed and validated document.</summary>
        public DsdfDocument Document { get; }

        /// <summary>Wire form the document was read from.</summary>
        public DsdfPayloadForm Form { get; }

        /// <summary>Non-fatal notes such as degraded unknown opcodes.</summary>
        public IReadOnlyList<string> Warnings { get; }
    }

    /// <summary>
    /// Reads DSDF documents from either the normative UTF-8 JSON form or the prototype
    /// 24-byte-header + CBOR container used by the reference implementation's samples.
    /// </summary>
    /// <remarks>
    /// The prototype container numbers itself 1.0 while the published JSON format is
    /// 0.1. Both describe the same document model, so the binary form is normalised to
    /// the current 0.1 model on read; that keeps the file format implementable from the
    /// published specification while still opening the scoping workspace's sample assets.
    /// </remarks>
    public static class DsdfReader
    {
        private const int HeaderSize = 24;
        private const ushort KnownHeaderFlags = 0x0001;
        private const uint Magic = 0x46445344; // "DSDF" little endian

        private static readonly JsonDocumentOptions JsonOptions = new()
        {
            MaxDepth = DsdfLimits.MaxNestingDepth,
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
        };

        private static readonly JsonSerializerOptions BridgeOptions = new()
        {
            IncludeFields = true,
            MaxDepth = DsdfLimits.MaxNestingDepth * 2,
        };

        /// <summary>Reads a DSDF file from disk.</summary>
        /// <param name="path">Path to a <c>.dsdf</c> file.</param>
        /// <exception cref="DsdfFormatException">The file is too large, malformed or invalid.</exception>
        public static DsdfReadResult ReadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new DsdfFormatException("A file path is required.");
            FileInfo info = new(path);
            if (!info.Exists) throw new DsdfFormatException($"The DSDF file '{path}' does not exist.");
            if (info.Length > DsdfLimits.MaxFileBytes)
                throw new DsdfFormatException($"The DSDF file is {info.Length} bytes, above the " +
                                              $"{DsdfLimits.MaxFileBytes} byte limit.");
            return Read(File.ReadAllBytes(path));
        }

        /// <summary>
        /// Reads a DSDF document from bytes, auto-detecting the JSON and binary forms.
        /// </summary>
        /// <param name="data">Raw file bytes.</param>
        /// <exception cref="DsdfFormatException">The payload is malformed or invalid.</exception>
        public static DsdfReadResult Read(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) throw new DsdfFormatException("The DSDF payload is empty.");
            if (data.Length > DsdfLimits.MaxFileBytes)
                throw new DsdfFormatException($"The DSDF payload is {data.Length} bytes, above the " +
                                              $"{DsdfLimits.MaxFileBytes} byte limit.");

            if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic)
                return ReadBinary(data);

            ReadOnlySpan<byte> trimmed = TrimStart(data);
            if (trimmed.Length == 0 || trimmed[0] != (byte)'{')
                throw new DsdfFormatException("The payload is neither a DSDF binary container nor a JSON document.");
            return ReadJson(Encoding.UTF8.GetString(trimmed));
        }

        /// <summary>Reads a DSDF document from UTF-8 JSON text.</summary>
        /// <param name="json">JSON document text.</param>
        /// <exception cref="DsdfFormatException">The JSON is malformed or invalid.</exception>
        public static DsdfReadResult ReadJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new DsdfFormatException("The DSDF JSON payload is empty.");
            if (Encoding.UTF8.GetByteCount(json) > DsdfLimits.MaxFileBytes)
                throw new DsdfFormatException("The DSDF JSON payload exceeds the file size limit.");

            List<string> warnings = [];
            DsdfDocument document;
            try
            {
                using JsonDocument parsed = JsonDocument.Parse(json, JsonOptions);
                document = ParseJsonRoot(parsed.RootElement, warnings);
            }
            catch (JsonException ex)
            {
                throw new DsdfFormatException($"The DSDF JSON is not valid JSON: {ex.Message}", ex);
            }

            DsdfValidationResult validation = DsdfValidator.Check(document);
            if (!validation.IsValid)
                throw new DsdfFormatException("Invalid DSDF document: " + string.Join(" ", validation.Errors));
            warnings.AddRange(validation.Warnings);
            return new DsdfReadResult(document, DsdfPayloadForm.Json, warnings);
        }

        private static DsdfDocument ParseJsonRoot(JsonElement root, List<string> warnings)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new DsdfFormatException("The document root must be a JSON object.");

            if (!root.TryGetProperty("format", out JsonElement formatElement) ||
                formatElement.ValueKind != JsonValueKind.String ||
                !string.Equals(formatElement.GetString(), DsdfDocument.Format, StringComparison.Ordinal))
                throw new DsdfFormatException("The document does not declare \"format\": \"dsdf\".");

            DsdfDocument document = new();
            if (root.TryGetProperty("version", out JsonElement versionElement))
            {
                (document.VersionMajor, document.VersionMinor) = ParseVersion(versionElement, warnings);
            }
            else
            {
                throw new DsdfFormatException("The document is missing its required \"version\" member.");
            }

            document.Units = RequiredString(root, "units", "m");
            document.Up = RequiredString(root, "up", "+Y");

            if (root.TryGetProperty("meta", out JsonElement meta))
            {
                if (meta.ValueKind == JsonValueKind.Object)
                {
                    document.Metadata.Name = OptionalString(meta, "name", "Untitled");
                    document.Metadata.Author = OptionalString(meta, "author", string.Empty);
                    document.Metadata.License = OptionalString(meta, "license", string.Empty);
                    document.Metadata.Description = OptionalString(meta, "description", string.Empty);
                    document.Metadata.Source = OptionalString(meta, "source", string.Empty);
                    document.Metadata.Generator = OptionalString(meta, "generator", string.Empty);
                    document.Metadata.Created = OptionalString(meta, "created", string.Empty);
                    if (meta.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement tag in tags.EnumerateArray())
                            if (tag.ValueKind == JsonValueKind.String)
                                document.Metadata.Tags.Add(tag.GetString() ?? string.Empty);
                    }
                }
            }

            if (root.TryGetProperty("bounds", out JsonElement bounds))
            {
                if (bounds.ValueKind == JsonValueKind.Array && bounds.GetArrayLength() == 2)
                {
                    document.Bounds = new DsdfBounds(
                        ReadVector3(bounds[0], "bounds[0]"),
                        ReadVector3(bounds[1], "bounds[1]"));
                }
                else
                {
                    throw new DsdfFormatException("The \"bounds\" member must be an array of two 3-component arrays.");
                }
            }

            if (root.TryGetProperty("materials", out JsonElement materials))
            {
                if (materials.ValueKind != JsonValueKind.Array)
                    throw new DsdfFormatException("The \"materials\" member must be an array.");
                if (materials.GetArrayLength() > DsdfLimits.MaxMaterials)
                    throw new DsdfFormatException($"The material count exceeds {DsdfLimits.MaxMaterials}.");
                foreach (JsonElement materialElement in materials.EnumerateArray())
                    document.Materials.Add(ParseMaterial(materialElement));
            }

            if (root.TryGetProperty("controls", out JsonElement controls))
            {
                if (controls.ValueKind != JsonValueKind.Array)
                    throw new DsdfFormatException("The \"controls\" member must be an array.");
                if (controls.GetArrayLength() > DsdfLimits.MaxControls)
                    throw new DsdfFormatException($"The control count exceeds {DsdfLimits.MaxControls}.");
                foreach (JsonElement controlElement in controls.EnumerateArray())
                    document.Controls.Add(ParseControl(controlElement));
            }

            if (!root.TryGetProperty("graph", out JsonElement graph) || graph.ValueKind != JsonValueKind.Object)
                throw new DsdfFormatException("The document is missing its required \"graph\" object.");
            ParseGraph(graph, document);
            return document;
        }

        private static void ParseGraph(JsonElement graph, DsdfDocument document)
        {
            if (graph.TryGetProperty("root", out JsonElement rootElement) &&
                rootElement.ValueKind == JsonValueKind.Number &&
                rootElement.TryGetInt32(out int root))
                document.Root = root;

            if (!graph.TryGetProperty("nodes", out JsonElement nodes) || nodes.ValueKind != JsonValueKind.Array)
                throw new DsdfFormatException("The graph is missing its \"nodes\" array.");
            if (nodes.GetArrayLength() > DsdfLimits.MaxNodes)
                throw new DsdfFormatException($"The node count exceeds {DsdfLimits.MaxNodes}.");

            int index = 0;
            foreach (JsonElement nodeElement in nodes.EnumerateArray())
            {
                if (nodeElement.ValueKind != JsonValueKind.Array || nodeElement.GetArrayLength() != 3)
                    throw new DsdfFormatException($"Node {index} is not a [op, params, inputs] array.");
                if (!nodeElement[0].TryGetUInt32(out uint opcode))
                    throw new DsdfFormatException($"Node {index} has a non-integer opcode.");

                JsonElement parameterArray = nodeElement[1];
                if (parameterArray.ValueKind != JsonValueKind.Array)
                    throw new DsdfFormatException($"Node {index} parameters are not an array.");
                int parameterCount = parameterArray.GetArrayLength();
                if (parameterCount > DsdfLimits.MaxParamsPerNode)
                    throw new DsdfFormatException($"Node {index} has too many parameters.");
                float[] parameters = new float[parameterCount];
                int parameterIndex = 0;
                foreach (JsonElement parameter in parameterArray.EnumerateArray())
                {
                    if (parameter.ValueKind != JsonValueKind.Number)
                        throw new DsdfFormatException($"Node {index} parameter {parameterIndex} is not a number.");
                    parameters[parameterIndex++] = parameter.GetSingle();
                }

                JsonElement inputArray = nodeElement[2];
                if (inputArray.ValueKind != JsonValueKind.Array)
                    throw new DsdfFormatException($"Node {index} inputs are not an array.");
                int inputCount = inputArray.GetArrayLength();
                if (inputCount > DsdfLimits.MaxInputsPerNode)
                    throw new DsdfFormatException($"Node {index} has too many inputs.");
                int[] inputs = new int[inputCount];
                int inputIndex = 0;
                foreach (JsonElement input in inputArray.EnumerateArray())
                {
                    if (!input.TryGetInt32(out int inputValue))
                        throw new DsdfFormatException($"Node {index} input {inputIndex} is not an integer.");
                    inputs[inputIndex++] = inputValue;
                }

                document.Nodes.Add(new DsdfNode(opcode, parameters, inputs));
                index++;
            }
        }

        private static DsdfMaterial ParseMaterial(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new DsdfFormatException("A material entry is not an object.");
            DsdfMaterial material = new()
            {
                Name = OptionalString(element, "name", "Material"),
                Metallic = OptionalNumber(element, "metallic", 0f),
                Roughness = OptionalNumber(element, "roughness", 1f),
                Specular = OptionalNumber(element, "specular", 1f),
                Ior = OptionalNumber(element, "ior", 1.5f),
                Transmission = OptionalNumber(element, "transmission", 0f),
                AbsorptionDistance = OptionalNumber(element, "absorption_distance", 1f),
                EmissionStrength = OptionalNumber(element, "emission_strength", 1f),
                NormalStrength = OptionalNumber(element, "normal_strength", 1f),
                Occlusion = OptionalNumber(element, "occlusion", 1f),
            };
            if (element.TryGetProperty("base_color", out JsonElement baseColor))
                material.BaseColor = ReadColor(baseColor, "base_color");
            if (element.TryGetProperty("absorption_color", out JsonElement absorption))
                material.AbsorptionColor = ReadColor(absorption, "absorption_color");
            if (element.TryGetProperty("emission", out JsonElement emission))
                material.Emission = ReadColor(emission, "emission", allowRgb: true);
            return material;
        }

        private static DsdfControl ParseControl(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new DsdfFormatException("A control entry is not an object.");
            string name = OptionalString(element, "name", "Control");
            DsdfControl control = new(name,
                OptionalNumber(element, "default", 0f),
                OptionalNumber(element, "min", 0f),
                OptionalNumber(element, "max", 1f));
            if (element.TryGetProperty("targets", out JsonElement targets) && targets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement target in targets.EnumerateArray())
                {
                    if (target.ValueKind != JsonValueKind.Array || target.GetArrayLength() != 2 ||
                        !target[0].TryGetInt32(out int nodeIndex) ||
                        !target[1].TryGetInt32(out int parameterIndex))
                        throw new DsdfFormatException($"Control '{name}' has a malformed target.");
                    control.Targets.Add(new DsdfControlTarget(nodeIndex, parameterIndex));
                }
            }
            return control;
        }

        private static float4 ReadColor(JsonElement element, string name, bool allowRgb = false)
        {
            int count = element.ValueKind == JsonValueKind.Array ? element.GetArrayLength() : 0;
            bool valid = count == 4 || (allowRgb && count == 3);
            if (!valid)
                throw new DsdfFormatException(allowRgb
                    ? $"\"{name}\" must be an array of three numbers (RGB)."
                    : $"\"{name}\" must be an array of four numbers (RGBA).");
            float alpha = count == 4 ? ReadFloat(element[3], name + "[3]") : 1f;
            return new float4(
                ReadFloat(element[0], name + "[0]"), ReadFloat(element[1], name + "[1]"),
                ReadFloat(element[2], name + "[2]"), alpha);
        }

        private static float3 ReadVector3(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 3)
                throw new DsdfFormatException($"\"{name}\" must be an array of three numbers.");
            return new float3(
                ReadFloat(element[0], name + "[0]"), ReadFloat(element[1], name + "[1]"),
                ReadFloat(element[2], name + "[2]"));
        }

        private static float ReadFloat(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Number)
                throw new DsdfFormatException($"\"{name}\" is not a number.");
            return element.GetSingle();
        }

        private static (int Major, int Minor) ParseVersion(JsonElement version, List<string> warnings)
        {
            if (version.ValueKind == JsonValueKind.String &&
                Version.TryParse(version.GetString(), out Version? parsed))
            {
                return (parsed.Major, parsed.Minor);
            }
            if (version.ValueKind == JsonValueKind.Array && version.GetArrayLength() == 2 &&
                version[0].TryGetInt32(out int major) && version[1].TryGetInt32(out int minor))
            {
                warnings.Add("The version was encoded as [major, minor]; v0.1 specifies a \"MAJOR.MINOR\" string.");
                return (major, minor);
            }
            throw new DsdfFormatException("The \"version\" member must be a \"MAJOR.MINOR\" string.");
        }

        private static string RequiredString(JsonElement element, string name, string fallback)
        {
            if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
                throw new DsdfFormatException($"The document is missing its required \"{name}\" string.");
            return value.GetString() ?? fallback;
        }

        private static string OptionalString(JsonElement element, string name, string fallback)
        {
            if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String) return fallback;
            return value.GetString() ?? fallback;
        }

        private static float OptionalNumber(JsonElement element, string name, float fallback)
        {
            if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number) return fallback;
            return value.GetSingle();
        }

        private static ReadOnlySpan<byte> TrimStart(ReadOnlySpan<byte> data)
        {
            int start = 0;
            // Tolerate a UTF-8 byte order mark; the writer never emits one, but editors
            // and hand-authored files sometimes add it.
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) start = 3;
            while (start < data.Length && data[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
            return data[start..];
        }

        // ------------------------------------------------------------------
        // Prototype DSDF + CBOR container
        // ------------------------------------------------------------------

        private static DsdfReadResult ReadBinary(ReadOnlySpan<byte> data)
        {
            if (data.Length < HeaderSize) throw new DsdfFormatException("The DSDF container is shorter than its header.");

            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
            ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
            uint rawLength = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
            uint declaredCrc = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
            uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);

            if ((flags & ~KnownHeaderFlags) != 0)
                throw new DsdfFormatException($"Unknown DSDF container flags 0x{flags:X8}.");
            if (reserved != 0)
                throw new DsdfFormatException("The DSDF container reserved header field must be zero.");
            if (rawLength > DsdfLimits.MaxFileBytes)
                throw new DsdfFormatException("The declared DSDF payload length exceeds the file size limit.");

            byte[] payload = data[HeaderSize..].ToArray();
            if ((flags & 1) != 0)
            {
                payload = InflateBounded(payload, (int)rawLength);
            }
            else if (payload.Length != rawLength)
            {
                throw new DsdfFormatException("The DSDF payload length does not match the declared length.");
            }

            if (Crc32(payload) != declaredCrc)
                throw new DsdfFormatException("The DSDF payload checksum does not match.");

            object? tree;
            try
            {
                tree = CborReader.Decode(payload);
            }
            catch (DsdfFormatException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new DsdfFormatException($"The DSDF CBOR payload is malformed: {ex.Message}", ex);
            }

            // The prototype container numbers itself 1.0 while the published text format
            // is 0.1. Both describe the same model, so normalise the version before the
            // shared JSON parser validates it.
            if (tree is Dictionary<string, object?> map)
                map["version"] = $"{DsdfDocument.CurrentMajor}.{DsdfDocument.CurrentMinor}";
            string json = JsonSerializer.Serialize(tree, BridgeOptions);
            DsdfReadResult result = ReadJson(json);
            List<string> warnings = [.. result.Warnings];
            result.Document.VersionMajor = DsdfDocument.CurrentMajor;
            result.Document.VersionMinor = DsdfDocument.CurrentMinor;
            if (major != 1 || minor != 0)
                warnings.Add($"The binary container declares version {major}.{minor}; " +
                             "the prototype's container numbering is normalised to DSDF 0.1.");
            warnings.Add("Read the prototype binary DSDF container; JSON is the normative v0.1 form.");
            return new DsdfReadResult(result.Document, DsdfPayloadForm.Binary, warnings);
        }

        private static byte[] InflateBounded(byte[] compressed, int expectedLength)
        {
            // zlib-wrapped deflate, matching the reference prototype. The output is read
            // with an explicit cap and the stream must end exactly at the declared length;
            // that is the decompression-bomb guard.
            using MemoryStream input = new(compressed);
            using ZLibStream inflater = new(input, CompressionMode.Decompress);
            byte[] output = new byte[expectedLength];
            int total = 0;
            while (total < expectedLength)
            {
                int read = inflater.Read(output, total, expectedLength - total);
                if (read <= 0) break;
                total += read;
            }
            if (total != expectedLength)
                throw new DsdfFormatException("The compressed DSDF payload is shorter than its declared length.");
            if (inflater.ReadByte() != -1)
                throw new DsdfFormatException("The compressed DSDF payload expands past its declared length.");
            return output;
        }

        private static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            foreach (byte value in data)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
            }
            return ~crc;
        }

        /// <summary>
        /// Minimal CBOR decoder for the DSDF container payload. Supports definite-length
        /// integers, floats, strings, arrays and string-keyed maps; indefinite lengths and
        /// unknown simple values are rejected.
        /// </summary>
        private static class CborReader
        {
            private static readonly UTF8Encoding Utf8 = new(false, true);

            public static object? Decode(byte[] payload)
            {
                int position = 0;
                object? value = Read(payload, ref position, depth: 0);
                if (position != payload.Length)
                    throw new DsdfFormatException("Trailing bytes after the CBOR payload.");
                return value;
            }

            private static object? Read(byte[] buffer, ref int position, int depth)
            {
                if (depth > DsdfLimits.MaxNestingDepth)
                    throw new DsdfFormatException("CBOR nesting is too deep.");

                byte initial = Take(buffer, ref position, 1)[0];
                int major = initial >> 5;
                int additional = initial & 0x1F;

                switch (major)
                {
                    case 0:
                        return (long)ReadLength(buffer, ref position, additional);
                    case 1:
                        return -1L - (long)ReadLength(buffer, ref position, additional);
                    case 2:
                        throw new DsdfFormatException("CBOR byte strings are not part of the DSDF document model.");
                    case 3:
                    {
                        ulong length = ReadLength(buffer, ref position, additional);
                        if (length > DsdfLimits.MaxStringBytes)
                            throw new DsdfFormatException("CBOR text string is too large.");
                        return Utf8.GetString(Take(buffer, ref position, (int)length));
                    }
                    case 4:
                    {
                        ulong length = ReadLength(buffer, ref position, additional);
                        if (length > 1_000_000) throw new DsdfFormatException("CBOR array is too large.");
                        List<object?> items = new((int)length);
                        for (ulong i = 0; i < length; i++) items.Add(Read(buffer, ref position, depth + 1));
                        return items;
                    }
                    case 5:
                    {
                        ulong length = ReadLength(buffer, ref position, additional);
                        if (length > 100_000) throw new DsdfFormatException("CBOR map is too large.");
                        Dictionary<string, object?> map = new((int)length, StringComparer.Ordinal);
                        for (ulong i = 0; i < length; i++)
                        {
                            object? key = Read(buffer, ref position, depth + 1);
                            if (key is not string name)
                                throw new DsdfFormatException("CBOR maps in a DSDF payload must use string keys.");
                            map[name] = Read(buffer, ref position, depth + 1);
                        }
                        return map;
                    }
                    case 6:
                    {
                        // Tags are not used by the DSDF payload; decode and ignore the tag.
                        ReadLength(buffer, ref position, additional);
                        return Read(buffer, ref position, depth + 1);
                    }
                    default:
                        return ReadSimple(buffer, ref position, additional);
                }
            }

            private static object? ReadSimple(byte[] buffer, ref int position, int additional)
            {
                switch (additional)
                {
                    case 20: return false;
                    case 21: return true;
                    case 22: return null;
                    case 25:
                    {
                        ReadOnlySpan<byte> bytes = Take(buffer, ref position, 2);
                        return (float)BinaryPrimitives.ReadHalfBigEndian(bytes);
                    }
                    case 26:
                    {
                        ReadOnlySpan<byte> bytes = Take(buffer, ref position, 4);
                        return BinaryPrimitives.ReadSingleBigEndian(bytes);
                    }
                    case 27:
                    {
                        ReadOnlySpan<byte> bytes = Take(buffer, ref position, 8);
                        return BinaryPrimitives.ReadDoubleBigEndian(bytes);
                    }
                    default:
                        throw new DsdfFormatException($"Unsupported CBOR simple value {additional}.");
                }
            }

            private static ulong ReadLength(byte[] buffer, ref int position, int additional)
            {
                return additional switch
                {
                    < 24 => (ulong)additional,
                    24 => Take(buffer, ref position, 1)[0],
                    25 => BinaryPrimitives.ReadUInt16BigEndian(Take(buffer, ref position, 2)),
                    26 => BinaryPrimitives.ReadUInt32BigEndian(Take(buffer, ref position, 4)),
                    27 => BinaryPrimitives.ReadUInt64BigEndian(Take(buffer, ref position, 8)),
                    31 => throw new DsdfFormatException("Indefinite-length CBOR is not allowed."),
                    _ => throw new DsdfFormatException("Malformed CBOR head."),
                };
            }

            private static ReadOnlySpan<byte> Take(byte[] buffer, ref int position, int count)
            {
                if (count < 0 || position + count > buffer.Length)
                    throw new DsdfFormatException("Truncated CBOR payload.");
                ReadOnlySpan<byte> slice = buffer.AsSpan(position, count);
                position += count;
                return slice;
            }
        }
    }
}
