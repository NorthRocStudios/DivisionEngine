//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Permanent DSDF operator opcodes. A number is never reused, even after an
    /// operator is withdrawn, so files remain unambiguous forever.
    /// </summary>
    public static class DsdfOpcode
    {
        /// <summary>Sphere primitive: <c>r</c>.</summary>
        public const uint Sphere = 0x0001;
        /// <summary>Box primitive: half extents.</summary>
        public const uint Box = 0x0002;
        /// <summary>Rounded box primitive: half extents and rounding.</summary>
        public const uint RoundedBox = 0x0003;
        /// <summary>Torus primitive: major and minor radius.</summary>
        public const uint Torus = 0x0004;
        /// <summary>Y-aligned cylinder primitive: radius and half height.</summary>
        public const uint Cylinder = 0x0005;
        /// <summary>Y-aligned capsule primitive: radius and half height.</summary>
        public const uint Capsule = 0x0006;
        /// <summary>Y-aligned cone primitive with apex at +h: radius and half height.</summary>
        public const uint Cone = 0x0007;
        /// <summary>Plane primitive: normal and offset.</summary>
        public const uint Plane = 0x0008;
        /// <summary>Ellipsoid primitive: radii.</summary>
        public const uint Ellipsoid = 0x0009;
        /// <summary>Pyramid primitive: height.</summary>
        public const uint Pyramid = 0x000A;
        /// <summary>Hexagonal prism: radius and half height.</summary>
        public const uint HexPrism = 0x000B;
        /// <summary>Chain-link primitive: length and two radii.</summary>
        public const uint Link = 0x000C;
        /// <summary>Translate wrapper: offset.</summary>
        public const uint Translate = 0x0101;
        /// <summary>Rotate wrapper: quaternion <c>(x,y,z,w)</c>.</summary>
        public const uint Rotate = 0x0102;
        /// <summary>Scale wrapper: per-axis scale.</summary>
        public const uint Scale = 0x0103;
        /// <summary>Reserved matrix transform opcode (not implemented in v0.1).</summary>
        public const uint MatrixTransform = 0x0104;
        /// <summary>Mirror wrapper: axis bitmask.</summary>
        public const uint Mirror = 0x0105;
        /// <summary>Hard union of two fields.</summary>
        public const uint Union = 0x0201;
        /// <summary>Smooth union of two fields.</summary>
        public const uint SmoothUnion = 0x0202;
        /// <summary>Subtraction: <c>max(a, -b)</c>.</summary>
        public const uint Subtract = 0x0203;
        /// <summary>Smooth subtraction.</summary>
        public const uint SmoothSubtract = 0x0204;
        /// <summary>Intersection: <c>max(a, b)</c>.</summary>
        public const uint Intersect = 0x0205;
        /// <summary>Smooth intersection.</summary>
        public const uint SmoothIntersect = 0x0206;
        /// <summary>Hard union of a variable number of inputs.</summary>
        public const uint UnionList = 0x0207;
        /// <summary>Smooth union of a variable number of inputs.</summary>
        public const uint SmoothUnionList = 0x0208;
        /// <summary>Offset modifier: <c>child - r</c>.</summary>
        public const uint Round = 0x0301;
        /// <summary>Shell modifier: <c>abs(child) - t</c>.</summary>
        public const uint Shell = 0x0302;
        /// <summary>Value-noise displacement modifier.</summary>
        public const uint DisplaceNoise = 0x0303;
        /// <summary>Twist about the Y axis.</summary>
        public const uint Twist = 0x0304;
        /// <summary>Elongate by clamping the evaluation point.</summary>
        public const uint Elongate = 0x0305;
        /// <summary>Onion modifier: repeats the child's shell inward and outward.</summary>
        public const uint Onion = 0x0306;
        /// <summary>Slice modifier: keeps the half-space opposite a plane normal.</summary>
        public const uint Slice = 0x0307;
        /// <summary>Cartesian domain repetition.</summary>
        public const uint RepeatCartesian = 0x0401;
        /// <summary>Radial domain repetition.</summary>
        public const uint RepeatRadial = 0x0402;
        /// <summary>Mandelbulb fractal primitive.</summary>
        public const uint Mandelbulb = 0x0501;
        /// <summary>Menger sponge fractal primitive.</summary>
        public const uint MengerSponge = 0x0502;
        /// <summary>Mandelbox fractal primitive.</summary>
        public const uint Mandelbox = 0x0503;
        /// <summary>Material binding passthrough.</summary>
        public const uint SetMaterial = 0x0601;
    }

    /// <summary>Kinds of parameter port a DSDF operator exposes to an editor.</summary>
    public enum DsdfParamKind
    {
        /// <summary>One scalar float.</summary>
        Float,
        /// <summary>Three consecutive floats exposed as a vector3.</summary>
        Vector3,
        /// <summary>Four consecutive floats exposed as a vector4 / quaternion.</summary>
        Vector4,
    }

    /// <summary>
    /// One group of one or more positional parameters, exposed to editors as a single
    /// port. A vector3 group owns three consecutive parameter slots.
    /// </summary>
    public sealed class DsdfParamGroupInfo
    {
        /// <summary>Creates a parameter group.</summary>
        /// <param name="name">Port name.</param>
        /// <param name="kind">Value kind of the port.</param>
        /// <param name="parameterIndices">Parameter slots written by this group, in order.</param>
        /// <param name="defaults">Default values, one per slot.</param>
        /// <param name="minimum">Editor lower bound.</param>
        /// <param name="maximum">Editor upper bound.</param>
        /// <param name="step">Editor increment.</param>
        /// <param name="tooltip">Optional editor tooltip.</param>
        public DsdfParamGroupInfo(string name, DsdfParamKind kind, int[] parameterIndices, double[] defaults,
            double minimum, double maximum, double step, string? tooltip = null)
        {
            Name = name;
            Kind = kind;
            ParameterIndices = parameterIndices;
            Defaults = defaults;
            Minimum = minimum;
            Maximum = maximum;
            Step = step;
            Tooltip = tooltip;
        }

        /// <summary>Port name.</summary>
        public string Name { get; }
        /// <summary>Value kind of the port.</summary>
        public DsdfParamKind Kind { get; }
        /// <summary>Parameter slots written by this group.</summary>
        public int[] ParameterIndices { get; }
        /// <summary>Default values, one per slot.</summary>
        public double[] Defaults { get; }
        /// <summary>Editor lower bound.</summary>
        public double Minimum { get; }
        /// <summary>Editor upper bound.</summary>
        public double Maximum { get; }
        /// <summary>Editor increment.</summary>
        public double Step { get; }
        /// <summary>Optional editor tooltip.</summary>
        public string? Tooltip { get; }
    }

    /// <summary>
    /// Everything a reader, evaluator or editor needs to know about one DSDF operator:
    /// its permanent opcode, its exact parameter layout and how many shape inputs it
    /// consumes.
    /// </summary>
    public sealed class DsdfOperatorInfo
    {
        /// <summary>Creates operator metadata.</summary>
        /// <param name="opcode">Permanent opcode.</param>
        /// <param name="name">Snake-case format name.</param>
        /// <param name="title">Human-readable name.</param>
        /// <param name="category">Node-menu category.</param>
        /// <param name="icon">Editor icon name.</param>
        /// <param name="description">Short description.</param>
        /// <param name="parameterGroups">Parameter groups in declaration order.</param>
        /// <param name="inputNames">Shape input port names.</param>
        /// <param name="minInputs">Minimum number of shape inputs.</param>
        /// <param name="maxInputs">Maximum number of shape inputs.</param>
        public DsdfOperatorInfo(uint opcode, string name, string title, string category, string icon,
            string description, DsdfParamGroupInfo[] parameterGroups, string[] inputNames,
            int minInputs, int maxInputs)
        {
            Opcode = opcode;
            Name = name;
            Title = title;
            Category = category;
            MenuPath = category == "Material" ? "Geometry/Material/" + title
                : category == "Output" ? "Output/" + title
                : "Geometry/" + category + "/" + title;
            Icon = icon;
            Description = description;
            ParameterGroups = parameterGroups;
            InputNames = inputNames;
            MinInputs = minInputs;
            MaxInputs = maxInputs;

            int count = 0;
            foreach (DsdfParamGroupInfo group in parameterGroups)
                foreach (int index in group.ParameterIndices)
                    count = Math.Max(count, index + 1);
            ParameterCount = count;
        }

        /// <summary>Permanent unsigned opcode.</summary>
        public uint Opcode { get; }
        /// <summary>Snake-case name used by the published operator table.</summary>
        public string Name { get; }
        /// <summary>Human-readable name used by editors.</summary>
        public string Title { get; }
        /// <summary>Node-menu category, for example <c>Primitives</c>.</summary>
        public string Category { get; }
        /// <summary>Full slash-separated node menu path.</summary>
        public string MenuPath { get; }
        /// <summary>Material icon name used by the node editor.</summary>
        public string Icon { get; }
        /// <summary>Short description shown by the node editor.</summary>
        public string Description { get; }
        /// <summary>Parameter groups in declaration order.</summary>
        public DsdfParamGroupInfo[] ParameterGroups { get; }
        /// <summary>Exact number of positional parameter slots.</summary>
        public int ParameterCount { get; }
        /// <summary>Names of shape input ports. Empty for leaf operators.</summary>
        public string[] InputNames { get; }
        /// <summary>Minimum number of shape inputs.</summary>
        public int MinInputs { get; }
        /// <summary>Maximum number of shape inputs.</summary>
        public int MaxInputs { get; }
        /// <summary>True when the operator accepts a variable number of shape inputs.</summary>
        public bool IsVariableInput => MaxInputs > MinInputs;
    }

    /// <summary>
    /// The published DSDF v0.1 operator table plus the Geometry Editor's onion and slice
    /// modifiers. Opcoded numbers are permanent; operators that are added later get new
    /// numbers and older readers degrade them to a union of their inputs.
    /// </summary>
    public static class DsdfOperators
    {
        private static readonly Dictionary<uint, DsdfOperatorInfo> ByOpcode;
        private static readonly DsdfOperatorInfo[] AllOperators;

        static DsdfOperators()
        {
            AllOperators =
            [
                Leaf(DsdfOpcode.Sphere, "sphere", "Sphere", "Primitives", "Circle",
                    "A sphere signed distance field.", Float("Radius", 0, 1, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.Box, "box", "Box", "Primitives", "CubeOutline",
                    "A box described by half extents.", Vector3("Half Extents", 0, 0.5, 0.5, 0.5, 0.001, 10000)),
                Leaf(DsdfOpcode.RoundedBox, "rounded_box", "Rounded Box", "Primitives", "CubeOutline",
                    "A box with rounded edges.",
                    Vector3("Half Extents", 0, 0.5, 0.5, 0.5, 0.001, 10000),
                    Float("Rounding", 3, 0.05, 0, 1000, 0.005)),
                Leaf(DsdfOpcode.Torus, "torus", "Torus", "Primitives", "Circle",
                    "A torus lying in the XZ plane.",
                    Float("Major Radius", 0, 0.6, 0.001, 10000, 0.01),
                    Float("Minor Radius", 1, 0.2, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.Cylinder, "cylinder", "Cylinder", "Primitives", "Shape",
                    "A Y-aligned cylinder.",
                    Float("Radius", 0, 0.4, 0.001, 10000, 0.01),
                    Float("Half Height", 1, 0.5, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.Capsule, "capsule", "Capsule", "Primitives", "Shape",
                    "A Y-aligned capsule.",
                    Float("Radius", 0, 0.25, 0.001, 10000, 0.01),
                    Float("Half Height", 1, 0.5, 0, 10000, 0.01)),
                Leaf(DsdfOpcode.Cone, "cone", "Cone", "Primitives", "Shape",
                    "A Y-aligned cone with its apex at +height.",
                    Float("Radius", 0, 0.5, 0.001, 10000, 0.01),
                    Float("Half Height", 1, 0.5, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.Plane, "plane", "Plane", "Primitives", "Shape",
                    "An infinite plane.",
                    Vector3("Normal", 0, 0, 1, 0, -1, 1),
                    Float("Offset", 3, 0, -10000, 10000, 0.01)),
                Leaf(DsdfOpcode.Ellipsoid, "ellipsoid", "Ellipsoid", "Primitives", "Circle",
                    "An axis-aligned ellipsoid.",
                    Vector3("Radii", 0, 0.5, 0.5, 0.5, 0.001, 10000)),
                Leaf(DsdfOpcode.Pyramid, "pyramid", "Pyramid", "Primitives", "Shape",
                    "A square-base pyramid.",
                    Float("Height", 0, 0.6, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.HexPrism, "hex_prism", "Hex Prism", "Primitives", "Shape",
                    "A hexagonal prism.",
                    Float("Radius", 0, 0.5, 0.001, 10000, 0.01),
                    Float("Half Height", 1, 0.5, 0.001, 10000, 0.01)),
                Leaf(DsdfOpcode.Link, "link", "Link", "Primitives", "Shape",
                    "A chain link lying in the XY plane: a tube swept around a rounded slot.",
                    Float("Length", 0, 0.6, 0.001, 10000, 0.01,
                        "Half-length of the straight part of the slot."),
                    Float("Radius 1", 1, 0.3, 0.001, 10000, 0.01,
                        "Distance from the slot centreline to the centre of the tube."),
                    Float("Radius 2", 2, 0.1, 0.001, 10000, 0.01,
                        "Tube radius. Keep it below Radius 1 so the link has a hole.")),

                Unary(DsdfOpcode.Translate, "translate", "Translate", "Transforms", "Move",
                    "Moves the child by an offset.", Vector3("Offset", 0, 0, 0, 0, -10000, 10000)),
                Unary(DsdfOpcode.Rotate, "rotate", "Rotate", "Transforms", "RotateRight",
                    "Rotates the child by a unit quaternion (x,y,z,w).",
                    Vector4("Rotation", 0, 0, 0, 0, 1, -1, 1, 0.01)),
                Unary(DsdfOpcode.Scale, "scale", "Scale", "Transforms", "Resize",
                    "Scales the child. The field is divided by the largest axis.",
                    Vector3("Scale", 0, 1, 1, 1, 0.001, 10000)),
                Unary(DsdfOpcode.Mirror, "mirror", "Mirror", "Transforms", "FlipHorizontal",
                    "Mirrors the child across the selected axes (1=X, 2=Y, 4=Z).",
                    Float("Axes", 0, 0, 0, 7, 1)),

                Binary(DsdfOpcode.Union, "union", "Union", "Combine", "Merge",
                    "Hard union of two shapes.", []),
                Binary(DsdfOpcode.SmoothUnion, "smooth_union", "Smooth Union", "Combine", "Merge",
                    "Smooth union of two shapes.",
                    Float("Smoothing", 0, 0.1, 0, 10000, 0.005)),
                Binary(DsdfOpcode.Subtract, "subtract", "Subtract", "Combine", "Minus",
                    "Subtracts B from A.", []),
                Binary(DsdfOpcode.SmoothSubtract, "smooth_subtract", "Smooth Subtract", "Combine", "Minus",
                    "Smoothly subtracts B from A.",
                    Float("Smoothing", 0, 0.1, 0, 10000, 0.005)),
                Binary(DsdfOpcode.Intersect, "intersect", "Intersect", "Combine", "SetCenter",
                    "Intersection of two shapes.", []),
                Binary(DsdfOpcode.SmoothIntersect, "smooth_intersect", "Smooth Intersect", "Combine", "SetCenter",
                    "Smooth intersection of two shapes.",
                    Float("Smoothing", 0, 0.1, 0, 10000, 0.005)),
                Variadic(DsdfOpcode.UnionList, "union_list", "Union List", "Combine", "Merge",
                    "Hard union of any number of shapes.", []),
                Variadic(DsdfOpcode.SmoothUnionList, "smooth_union_list", "Smooth Union List", "Combine", "Merge",
                    "Smooth union of any number of shapes.",
                    Float("Smoothing", 0, 0.1, 0, 10000, 0.005)),

                Unary(DsdfOpcode.Round, "round", "Round", "Modifiers", "Tune",
                    "Offsets the surface by a radius (may be negative).",
                    Float("Radius", 0, 0.05, -10000, 10000, 0.005)),
                Unary(DsdfOpcode.Shell, "shell", "Shell", "Modifiers", "Tune",
                    "Turns the child into a shell of the given thickness.",
                    Float("Thickness", 0, 0.05, 0, 10000, 0.005)),
                Unary(DsdfOpcode.Onion, "onion", "Onion", "Modifiers", "Layers",
                    "Repeats the child's shell inward and outward, like the layers of an onion.",
                    Float("Thickness", 0, 0.05, 0, 10000, 0.005,
                        "Total wall thickness of each shell."),
                    Float("Spacing", 1, 0.2, 0.001, 10000, 0.005,
                        "Distance between the centres of neighbouring shells."),
                    Float("Count", 2, 0, 0, 1024, 1,
                        "Shells on each side of the surface. 0 repeats the pattern without limit.")),
                Unary(DsdfOpcode.Slice, "slice", "Slice", "Modifiers", "ContentCut",
                    "Cuts the child with a plane, keeping the side the normal points away from.",
                    Vector3("Plane Normal", 0, 0, 1, 0, -1, 1,
                        "Direction of the plane normal. The half-space it points into is removed."),
                    Float("Offset", 3, 0, -10000, 10000, 0.01,
                        "Signed distance from the origin to the cutting plane.")),
                Unary(DsdfOpcode.DisplaceNoise, "displace_noise", "Displace Noise", "Modifiers", "Tune",
                    "Displaces the child with value noise.",
                    Float("Amplitude", 0, 0.05, -10000, 10000, 0.005),
                    Float("Frequency", 1, 4, 0, 10000, 0.1),
                    Float("Octaves", 2, 3, 1, 32, 1),
                    Float("Seed", 3, 0, 0, 100000, 1)),
                Unary(DsdfOpcode.Twist, "twist", "Twist", "Modifiers", "Tune",
                    "Twists the child around the Y axis.",
                    Float("Rate", 0, 0.5, -10000, 10000, 0.01)),
                Unary(DsdfOpcode.Elongate, "elongate", "Elongate", "Modifiers", "Tune",
                    "Elongates the child along each axis.",
                    Vector3("Amount", 0, 0, 0, 0, 0, 10000)),

                Unary(DsdfOpcode.RepeatCartesian, "repeat_cartesian", "Repeat Cartesian", "Repetition", "Repeat",
                    "Repeats the child on a cartesian grid. A period of 0 disables that axis.",
                    Vector3("Period", 0, 1, 1, 1, 0, 10000)),
                Unary(DsdfOpcode.RepeatRadial, "repeat_radial", "Repeat Radial", "Repetition", "Repeat",
                    "Repeats the child radially around an axis.",
                    Float("Count", 0, 6, 1, 65536, 1),
                    Float("Radius", 1, 0.8, -10000, 10000, 0.01),
                    Float("Axis", 2, 1, 0, 2, 1)),

                Leaf(DsdfOpcode.Mandelbulb, "mandelbulb", "Mandelbulb", "Fractals", "AllInclusive",
                    "The classic triplex Mandelbulb distance estimator.",
                    Float("Power", 0, 8, 1, 64, 0.1),
                    Float("Iterations", 1, 12, 1, 4096, 1),
                    Float("Bailout", 2, 2, 1.1, 100, 0.1)),
                Leaf(DsdfOpcode.MengerSponge, "menger_sponge", "Menger Sponge", "Fractals", "AllInclusive",
                    "An iterative Menger sponge.",
                    Float("Size", 0, 1, 0.05, 10000, 0.05),
                    Float("Hole Scale", 1, 3, 2, 10, 0.1),
                    Float("Iterations", 2, 6, 1, 4096, 1)),
                Leaf(DsdfOpcode.Mandelbox, "mandelbox", "Mandelbox", "Fractals", "AllInclusive",
                    "An iterative Mandelbox distance estimator.",
                    Float("Scale", 0, 2, -10000, 10000, 0.05),
                    Float("Min Radius", 1, 0.5, 0, 10000, 0.01),
                    Float("Fold Limit", 2, 1, 0, 10000, 0.01),
                    Float("Iterations", 3, 10, 1, 4096, 1)),
            ];

            ByOpcode = new Dictionary<uint, DsdfOperatorInfo>(AllOperators.Length);
            foreach (DsdfOperatorInfo info in AllOperators)
                ByOpcode.Add(info.Opcode, info);

            // set_material is a parameter table entry but its editor node owns extra
            // material properties, so it is described separately here.
            DsdfOperatorInfo setMaterial = Unary(DsdfOpcode.SetMaterial, "set_material", "Set Material",
                "Material", "Palette", "Binds a material to the child shape.",
                Float("Material Index", 0, 0, 0, 1024, 1));
            AllOperators = [.. AllOperators, setMaterial];
            ByOpcode.Add(setMaterial.Opcode, setMaterial);
        }

        /// <summary>Every known v0.1 operator, in table order.</summary>
        public static IReadOnlyList<DsdfOperatorInfo> All => AllOperators;

        /// <summary>Looks up operator metadata by opcode.</summary>
        /// <param name="opcode">Opcode to look for.</param>
        /// <param name="info">Operator metadata when known.</param>
        /// <returns>True when the opcode is a known v0.1 operator.</returns>
        public static bool TryGet(uint opcode, out DsdfOperatorInfo? info) => ByOpcode.TryGetValue(opcode, out info);

        /// <summary>Formats an opcode for diagnostics, for example <c>0x0001 sphere</c>.</summary>
        /// <param name="opcode">Opcode to format.</param>
        public static string Describe(uint opcode) =>
            ByOpcode.TryGetValue(opcode, out DsdfOperatorInfo? info)
                ? $"0x{opcode:X4} {info.Name}"
                : $"0x{opcode:X4} (unknown)";

        private static DsdfOperatorInfo Leaf(uint opcode, string name, string title, string category,
            string icon, string description, params DsdfParamGroupInfo[] parameters) =>
            new(opcode, name, title, category, icon, description, parameters, [], 0, 0);

        private static DsdfOperatorInfo Unary(uint opcode, string name, string title, string category,
            string icon, string description, params DsdfParamGroupInfo[] parameters) =>
            new(opcode, name, title, category, icon, description, parameters, ["Child"], 1, 1);

        private static DsdfOperatorInfo Binary(uint opcode, string name, string title, string category,
            string icon, string description, params DsdfParamGroupInfo[] parameters) =>
            new(opcode, name, title, category, icon, description, parameters, ["A", "B"], 2, 2);

        private static DsdfOperatorInfo Variadic(uint opcode, string name, string title, string category,
            string icon, string description, params DsdfParamGroupInfo[] parameters) =>
            new(opcode, name, title, category, icon, description, parameters, ["Shapes"], 1, DsdfLimits.MaxInputsPerNode);

        private static DsdfParamGroupInfo Float(string name, int index, double defaultValue,
            double min, double max, double step, string? tooltip = null) =>
            new(name, DsdfParamKind.Float, [index], [defaultValue], min, max, step, tooltip);

        private static DsdfParamGroupInfo Vector3(string name, int start,
            double x, double y, double z, double min, double max, string? tooltip = null) =>
            new(name, DsdfParamKind.Vector3, [start, start + 1, start + 2], [x, y, z], min, max, 0.01, tooltip);

        private static DsdfParamGroupInfo Vector4(string name, int start,
            double x, double y, double z, double w, double min, double max, double step, string? tooltip = null) =>
            new(name, DsdfParamKind.Vector4, [start, start + 1, start + 2, start + 3], [x, y, z, w], min, max, step, tooltip);
    }
}
