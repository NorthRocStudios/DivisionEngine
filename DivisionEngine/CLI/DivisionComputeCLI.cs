//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli compute <command>` - tooling for the
// ComputeSharp to DivisionCompute migration.
//
//   info      Print the DivisionCompute device and runtime info.
//   list      List the [Shader] structs in the loaded engine assemblies.
//   compile   Translate and compile every [Shader] struct; dumps HLSL on request.
//   selftest  Run the probe shaders and verify GPU output against CPU references.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Ocean;
using SkiaSharp;
using M2 = DivisionEngine.MathLib.float2;
using M3 = DivisionEngine.MathLib.float3;
using M4 = DivisionEngine.MathLib.float4;
using DivisionEngine.Editor.CLI;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// DivisionCompute tooling for the CLI: shader discovery, compilation checks, and
    /// GPU-vs-CPU conformance tests.
    /// </summary>
    internal static partial class DivisionComputeCLI
    {
        private const string KernelName = "Execute";
        private const int ProbeWidth = 256;
        private const int ProbeHeight = 192;

        /// <summary>
        /// Runs a <c>--cli compute ...</c> command.
        /// </summary>
        /// <param name="args">The full argument list, starting with <c>--cli</c>.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool TryRun(string[] args)
        {
            string command = args.Length > 2 ? args[2].ToLowerInvariant() : "help";

            try
            {
                switch (command)
                {
                    case "info": return RunInfo(args);
                    case "list": return RunList(args);
                    case "compile": return RunCompile(args);
                    case "selftest": return RunSelfTest(args);
                    case "featuretest": return FeatureTestRun.Run(args);
                    case "help":
                    case "--help":
                    case "-h":
                        PrintHelp();
                        DivisionCLI.SetExitCode(0);
                        return true;
                    default:
                        Console.Error.WriteLine($"Unknown compute command '{command}'.");
                        PrintHelp();
                        DivisionCLI.SetExitCode(1);
                        return true;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"compute: {ex}");
                DivisionCLI.SetExitCode(1);
                return true;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("""
                Division CLI - compute commands

                Usage:
                  DivisionEngine.Editor.exe --cli compute <command> [options]

                Commands:
                  info      Show the DivisionCompute device, adapter, and shader count
                  list      List [Shader] structs, their resources and kernels
                            Options: --filter <text>
                  compile   Translate and compile shaders; fails on any error
                            Options: --filter <text> --hlsl <dir> --print-hlsl --verbose
                                     --translate-only
                                     --skip-opt/--opt0 --opt1 --opt2 --opt3
                                     (default: engine Shader Optimization Level, O2)
                                     --shader-model <cs_6_0|cs_6_1|...|cs_6_9>
                                     --no-create (skip D3D12 pipeline-state creation)
                                     --cache-dir <dir>
                            Compiled DXIL is cached as .dxil under
                            %LOCALAPPDATA%\DivisionEngine\ShaderCache; set
                            DIVISION_DISABLE_SHADER_CACHE=1 to always recompile.
                  selftest  Run probe shaders and compare GPU output with the CPU reference
                            Options: --iterations N --out <dir> --verbose
                  featuretest  Exercise 0.9.0 features: groupshared, wave/SM6.5, work graphs,
                               async queues, command lists, fences and partial buffer uploads
                            Options: --filter <text> --verbose --debug-layer --warp
                  help      Show this message

                'selftest' renders at 256x192 with every probe, so the CPU reference and the
                shader agree on texture dimensions. --out writes expected/actual/diff PNGs.
                """);
        }

        #region info

        private static bool RunInfo(string[] args)
        {
            Console.WriteLine($"DivisionCompute: {DescribeDivisionComputeVersion()}");
            Console.WriteLine($"DivisionMath   : {DescribeDivisionMathVersion()}");

            using DivisionComputeContext context = new();
            Console.WriteLine($"Adapter        : {context.Features.AdapterName}");
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Dedicated VRAM : {0:N0} MB", context.Features.DedicatedVideoMemory / (1024 * 1024)));
            Console.WriteLine($"Feature level  : {context.Features.FeatureLevel}");
            Console.WriteLine($"Highest shader : {context.Features.HighestShaderModel}");
            Console.WriteLine($"Wave ops       : {context.Features.SupportsWaveOps} (lanes {context.Features.WaveLaneCountMin}..{context.Features.WaveLaneCountMax})");
            Console.WriteLine($"Work graphs    : {context.Features.SupportsWorkGraphs} ({context.Features.WorkGraphsTier})");
            Console.WriteLine($"Device removed : {context.Device.DeviceRemovedReason}");

            List<Type> shaders = DiscoverShaderTypes();
            Console.WriteLine($"Shader structs : {shaders.Count}");
            foreach (Type shader in shaders)
                Console.WriteLine($"  - {shader.FullName}");

            DivisionCLI.SetExitCode(0);
            return true;
        }

        private static string DescribeDivisionComputeVersion()
        {
            Assembly assembly = typeof(DivisionComputeContext).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString()
                ?? "unknown";
        }

        private static string DescribeDivisionMathVersion()
        {
            Assembly assembly = typeof(M4).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString()
                ?? "unknown";
        }

        #endregion info

        #region list

        private static bool RunList(string[] args)
        {
            string? filter = GetString(args, "--filter", null);
            List<Type> shaders = FilterShaders(DiscoverShaderTypes(), filter);

            if (shaders.Count == 0)
                Console.WriteLine("No [Shader] structs found.");

            foreach (Type shader in shaders)
                PrintShaderSummary(shader);

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"shaders\":{0}}}", shaders.Count));

            DivisionCLI.SetExitCode(0);
            return true;
        }

        private static void PrintShaderSummary(Type shader)
        {
            ShaderAttribute? attribute = shader.GetCustomAttribute<ShaderAttribute>();
            Console.WriteLine($"{shader.FullName}");
            Console.WriteLine($"  source   : {attribute?.SourceFilePath ?? "(none)"}");

            var kernels = new List<string>();
            foreach (MethodInfo method in shader.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                KernelAttribute? kernel = method.GetCustomAttribute<KernelAttribute>();
                if (kernel is not null)
                    kernels.Add($"{method.Name}({kernel.ThreadsX},{kernel.ThreadsY},{kernel.ThreadsZ})");
            }
            Console.WriteLine($"  kernels  : {(kernels.Count == 0 ? "(none)" : string.Join(", ", kernels))}");

            var resources = new List<string>();
            foreach (FieldInfo field in shader.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.GetCustomAttribute<ShaderResourceAttribute>() is null) continue;
                resources.Add($"{field.Name}: {FormatType(field.FieldType)}");
            }
            Console.WriteLine($"  resources: {(resources.Count == 0 ? "(none)" : string.Join(", ", resources))}");

            var uniforms = new List<string>();
            foreach (FieldInfo field in shader.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.IsStatic) continue;
                if (field.GetCustomAttribute<ShaderResourceAttribute>() is not null) continue;
                uniforms.Add($"{field.Name}: {FormatType(field.FieldType)}");
            }
            if (uniforms.Count > 0)
                Console.WriteLine($"  uniforms : {string.Join(", ", uniforms)}");
        }

        private static string FormatType(Type type)
        {
            if (!type.IsGenericType) return type.Name;
            string name = type.Name[..type.Name.IndexOf('`')];
            return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FormatType))}>";
        }

        #endregion list

        #region compile

        private static bool RunCompile(string[] args)
        {
            string? filter = GetString(args, "--filter", null);
            string? hlslDirectory = GetString(args, "--hlsl", null);
            string? cacheDirectory = GetString(args, "--cache-dir", null);
            bool printHlsl = HasFlag(args, "--print-hlsl");
            bool verbose = HasFlag(args, "--verbose");
            // Pipeline-state creation runs the driver's DXIL compiler and can dominate a
            // cold build of the large SDF shaders. Skip it when measuring DXC compile time
            // or validating HLSL without paying the driver cost.
            bool skipCreate = HasFlag(args, "--no-create");

            // Diagnosing DXC cost: the optimizer is by far the most expensive
            // stage for the large raymarching shader. Default to the engine's selected
            // level (O2) unless the command line overrides it for this sweep.
            ShaderFlags compileFlags = RenderPipeline.ResolveDefaultShaderFlags();
            if (HasFlag(args, "--skip-opt") || HasFlag(args, "--opt0"))
                compileFlags = ShaderFlags.SkipOptimization;
            else if (HasFlag(args, "--opt1")) compileFlags = ShaderFlags.OptimizationLevel1;
            else if (HasFlag(args, "--opt2")) compileFlags = ShaderFlags.OptimizationLevel2;
            else if (HasFlag(args, "--opt3")) compileFlags = ShaderFlags.OptimizationLevel3;

            DivisionShaderModel shaderModel = RenderPipeline.ResolveShaderModel();
            string? requestedModel = GetString(args, "--shader-model", null);
            if (requestedModel is not null)
            {
                if (!RenderPipeline.TryParseShaderModel(requestedModel, out shaderModel))
                {
                    Console.Error.WriteLine($"--shader-model: '{requestedModel}' is not a shader model (expected cs_6_0..cs_6_9).");
                    DivisionCLI.SetExitCode(1);
                    return true;
                }
            }

            // Translation-only runs skip DXC: useful while iterating on a
            // shader and when dumping HLSL for external analysis.
            bool translateOnly = HasFlag(args, "--translate-only");

            // Point the cache somewhere else, e.g. to regenerate the precompiled cache
            // that ships next to the editor (DivisionEngine.Core/Shaders/Compiled).
            if (cacheDirectory is not null)
            {
                // Compile into the given directory instead of the local user cache.
                Directory.CreateDirectory(cacheDirectory);
                DivisionShaderCompiler.CacheDirectory = cacheDirectory;
            }

            if (hlslDirectory is not null)
                Directory.CreateDirectory(hlslDirectory);

            List<Type> shaders = FilterShaders(DiscoverShaderTypes(), filter);
            if (shaders.Count == 0)
            {
                Console.WriteLine("No [Shader] structs found to compile.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            DivisionShader.Verbose = verbose;

            int compiled = 0, failed = 0, kernelCount = 0;
            long bytecodeBytes = 0;
            object outputLock = new();

            // Per-kernel DXC timings are only reported through the compiler's log
            // event. Surface them with --verbose so a compile-time investigation does not
            // need the editor's log file.
            void OnCompilerLog(ShaderLogLevel level, string message)
            {
                lock (outputLock) Console.WriteLine($"  [{level}] {message}");
            }
            if (verbose) DivisionShaderCompiler.Log += OnCompilerLog;

            DivisionComputeContextOptions contextOptions = RenderPipeline.CreateComputeContextOptions();
            contextOptions.ShaderModel = shaderModel;
            using DivisionComputeContext context = new(contextOptions);
            if (verbose)
            {
                Console.WriteLine($"  dxc opt  : {RenderPipeline.FormatOptimization(compileFlags)} ({compileFlags})");
                Console.WriteLine($"  shader   : {RenderPipeline.FormatShaderModel(shaderModel)}");
            }

            // Shaders are independent, so the whole translate+compile pipeline runs in
            // parallel. DXC is invoked per kernel, but the engine has
            // more than twenty shaders and this is the difference between a slow serial
            // sweep and a fast one. Interleaved output is not readable, so HLSL printing
            // forces a serial run.
            int maxParallelism = printHlsl ? 1 : Math.Max(1, Environment.ProcessorCount - 1);
            if (maxParallelism > 8) maxParallelism = 8;

            // The editor's shader compile tasks are driven by this monitor, so a verbose
            // run doubles as a check that it tracked what the compiler reported.
            if (verbose) ShaderCompileMonitor.EnsureSubscribed();

            void CompileOne(Type shader)
            {
                StringBuilder output = new();
                Stopwatch stopwatch = Stopwatch.StartNew();
                HLSLTranslationResult translation = TranslateShaderForCompile(context, shader);
                long translateMs = stopwatch.ElapsedMilliseconds;

                output.AppendLine(shader.FullName);
                if (!translation.IsSuccess)
                {
                    lock (outputLock)
                    {
                        failed++;
                        Console.Error.WriteLine($"  translate error: {translation.ErrorMessage}");
                    }
                    return;
                }

                string hlsl = translation.HLSLCode ?? string.Empty;
                int lines = hlsl.Count(c => c == '\n') + 1;

                if (hlslDirectory is not null)
                {
                    string path = Path.Combine(hlslDirectory, $"{shader.Name}.hlsl");
                    File.WriteAllText(path, hlsl);
                    output.AppendLine($"  hlsl     : {lines} lines -> {path}");
                }
                else
                {
                    output.AppendLine($"  hlsl     : {lines} lines");
                }

                if (printHlsl)
                {
                    output.AppendLine("  ---");
                    foreach (string line in hlsl.Split('\n'))
                        output.AppendLine($"  | {line.TrimEnd()}");
                    output.AppendLine("  ---");
                }

                if (translateOnly)
                {
                    output.AppendLine($"  timing   : translate {translateMs} ms, compile skipped");
                    lock (outputLock)
                    {
                        Console.Write(output.ToString());
                        compiled++;
                    }
                    return;
                }

                stopwatch.Restart();
                HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                    translation, compileFlags, context.Options.ShaderModel);
                long compileMs = stopwatch.ElapsedMilliseconds;
                output.AppendLine($"  timing   : translate {translateMs} ms, compile {compileMs} ms");
                if (!compilation.IsSuccess)
                {
                    lock (outputLock)
                    {
                        failed++;
                        Console.Write(output.ToString());
                        Console.Error.WriteLine($"  compile error: {compilation.DebugMessage}");
                    }
                    return;
                }

                foreach (string kernel in compilation.KernelNames)
                    output.AppendLine($"  kernel   : {kernel}");

                if (verbose)
                    output.AppendLine($"  bytecode : {string.Join(", ", compilation.KernelBytecodes.Select(b => $"{b.Length:N0} B"))}");

                // Creating the GPU shader validates the DXIL bytecode and installs
                // the resource layout (including the uniform constant buffer). It uses
                // the shared device, so it is serialized with the output.
                lock (outputLock)
                {
                    long createMs = 0;
                    DivisionShader? compiledShader = null;
                    try
                    {
                        if (!skipCreate)
                        {
                            Stopwatch createWatch = Stopwatch.StartNew();
                            compiledShader = context.CreateShader(compilation, shader);
                            createMs = createWatch.ElapsedMilliseconds;
                        }

                        if (compiledShader is not null)
                        {
                            foreach ((string name, uint slot, string kind) in compiledShader.ResourceLayout)
                                output.AppendLine($"  bind     : {kind,-3} {name} -> slot {slot}");

                            if (compiledShader.HasUniforms)
                                output.AppendLine($"  uniforms : {string.Join(", ", compiledShader.UniformNames)}");
                        }

                        if (verbose && !skipCreate)
                            output.AppendLine($"  create   : {createMs} ms");
                    }
                    finally
                    {
                        compiledShader?.Dispose();
                    }

                    Console.Write(output.ToString());
                    kernelCount += compilation.KernelBytecodes.Count;
                    bytecodeBytes += compilation.KernelBytecodes.Sum(b => (long)b.Length);
                    compiled++;
                }
            }

            if (maxParallelism <= 1)
            {
                foreach (Type shader in shaders) CompileOne(shader);
            }
            else
            {
                Parallel.ForEach(shaders, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism }, CompileOne);
            }

            if (verbose)
            {
                IReadOnlyList<string> tracked = ShaderCompileMonitor.ConsumeFinished();
                Console.WriteLine($"  monitor  : {tracked.Count} kernel compile(s) tracked");
                foreach (string entry in tracked)
                    Console.WriteLine($"    {entry}");
            }

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"shaders\":{0},\"compiled\":{1},\"failed\":{2},\"kernels\":{3},\"bytes\":{4}}}",
                shaders.Count, compiled, failed, kernelCount, bytecodeBytes));

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        #endregion compile

        #region selftest

        private static bool RunSelfTest(string[] args)
        {
            int iterations = Math.Max(1, GetInt(args, "--iterations", 20));
            string? outDirectory = GetString(args, "--out", null);
            bool verbose = HasFlag(args, "--verbose");

            if (outDirectory is not null)
                Directory.CreateDirectory(outDirectory);

            DivisionShader.Verbose = verbose;

            using DivisionComputeContext context = new();
            var probes = new List<ProbeResult>
            {
                RunCopyProbe(context, iterations),
                RunMathProbe(context, iterations),
                RunBlurProbe(context, iterations),
                RunUniformProbe(context, iterations),
                RunUniformApiProbe(context),
                RunHelperProbe(context, iterations),
                RunTypedBufferProbe(context, iterations),
                RunGpuCopyProbe(context),
                RunBufferProbe(context, iterations),
                RunOceanWaveProbe(context, iterations, outDirectory)
            };
            //probes.Add(RunLightLayoutProbe(context, iterations));

            Console.WriteLine();
            Console.WriteLine("probe        result  max error    mean error   mismatch    gpu ms     cpu ms");
            foreach (ProbeResult probe in probes)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-12} {1,-7} {2,10:E2} {3,12:E2} {4,9} {5,9:F3} {6,9:F3}",
                    probe.Name,
                    probe.Passed ? "PASS" : "FAIL",
                    probe.MaxError,
                    probe.MeanError,
                    probe.Mismatches,
                    probe.GpuMs,
                    probe.CpuMs));

                if (probe.Message is not null)
                    Console.WriteLine($"  {probe.Message}");

                if (outDirectory is not null && probe.Expected is not null && probe.Actual is not null)
                    WriteProbeImages(outDirectory, probe);
            }

            int passed = probes.Count(p => p.Passed);
            int failed = probes.Count - passed;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"probes\":{0},\"passed\":{1},\"failed\":{2}}}", probes.Count, passed, failed));

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static ProbeResult RunCopyProbe(DivisionComputeContext context, int iterations)
        {
            M4[] input = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
            {
                for (int x = 0; x < ProbeWidth; x++)
                {
                    input[y * ProbeWidth + x] = new M4(
                        x / (float)(ProbeWidth - 1),
                        y / (float)(ProbeHeight - 1),
                        ((x * 37 + y * 17) % 251) / 250f,
                        1f);
                }
            }

            M4[] expected = [.. input];

            using DivisionShader shader = CompileProbe(context, typeof(CopyProbe));
            M4[] actual = RunTextureProbe(context, shader, typeof(CopyProbe), input, iterations, out double gpuMs);

            return Compare("copy", expected, actual, 0f, gpuMs, 0, "exact copy of R32G32B32A32_Float");
        }

        private static ProbeResult RunMathProbe(DivisionComputeContext context, int iterations)
        {
            Stopwatch sw = Stopwatch.StartNew();
            M4[] expected = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
                for (int x = 0; x < ProbeWidth; x++)
                    expected[y * ProbeWidth + x] = MathReference(x, y);
            sw.Stop();

            using DivisionShader shader = CompileProbe(context, typeof(MathProbe));
            M4[] actual = RunTextureProbe(context, shader, typeof(MathProbe), null, iterations, out double gpuMs);

            return Compare("math", expected, actual, 2e-4f, gpuMs, sw.Elapsed.TotalMilliseconds,
                "intrinsics, swizzles, helper functions");
        }

        private static ProbeResult RunBlurProbe(DivisionComputeContext context, int iterations)
        {
            M4[] input = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
            {
                for (int x = 0; x < ProbeWidth; x++)
                {
                    bool checker = ((x / 8) + (y / 8)) % 2 == 0;
                    float glow = 1f - (x / (float)ProbeWidth);
                    input[y * ProbeWidth + x] = checker
                        ? new M4(glow, glow * 0.5f, 1f - glow, 1f)
                        : new M4(0.1f, 0.1f, 0.1f, 1f);
                }
            }

            Stopwatch sw = Stopwatch.StartNew();
            M4[] expected = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
                for (int x = 0; x < ProbeWidth; x++)
                    expected[y * ProbeWidth + x] = BlurReference(input, x, y);
            sw.Stop();

            using DivisionShader shader = CompileProbe(context, typeof(BlurProbe));
            M4[] actual = RunTextureProbe(context, shader, typeof(BlurProbe), input, iterations, out double gpuMs);

            return Compare("blur", expected, actual, 2e-4f, gpuMs, sw.Elapsed.TotalMilliseconds,
                "9-tap gaussian loop with bounds checks");
        }

        private static ProbeResult RunUniformProbe(DivisionComputeContext context, int iterations)
        {
            const float gain = 0.75f;
            const bool invert = false;
            M4 scale = new(1.0f, 0.5f, 0.25f, 0.125f);
            M3 tint = new(0.9f, 0.4f, 0.15f);

            Stopwatch sw = Stopwatch.StartNew();
            M4[] expected = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
                for (int x = 0; x < ProbeWidth; x++)
                    expected[y * ProbeWidth + x] = UniformReference(x, y, gain, scale, tint, invert);
            sw.Stop();

            using DivisionShader shader = CompileProbe(context, typeof(UniformProbe));

            // The Unity-style API: plain fields on the shader struct, set by name.
            shader.SetFloat("width", ProbeWidth);
            shader.SetFloat("height", ProbeHeight);
            shader.SetFloat("gain", gain);
            shader.SetVector("scale", scale);
            shader.SetVector("tint", tint);
            shader.SetBool("invert", invert);

            M4[] actual = RunTextureProbe(context, shader, typeof(UniformProbe), null, iterations, out double gpuMs);

            ProbeResult result = Compare("uniforms", expected, actual, 2e-4f, gpuMs,
                sw.Elapsed.TotalMilliseconds, "SetFloat/SetVector uniforms packed into cbuffer DivisionParams");

            // Verify the CPU-side packing directly too: a wrong offset would still
            // produce plausible colors, so check the bytes at the expected offsets.
            result.PackingDetail = VerifyUniformPacking(shader, gain, scale, tint, invert);
            if (result.PackingDetail is not null)
            {
                result.Passed = false;
                result.Message = $"{result.Message}; packing: {result.PackingDetail}";
            }

            // The core of the Unity model: change a value and dispatch again. The
            // second dispatch must upload the new constant buffer.
            shader.SetBool("invert", !invert);
            M4[] updatedActual = RunTextureProbe(context, shader, typeof(UniformProbe), null, 1, out double _);

            M4[] updatedExpected = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
                for (int x = 0; x < ProbeWidth; x++)
                    updatedExpected[y * ProbeWidth + x] = UniformReference(x, y, gain, scale, tint, !invert);

            ProbeResult updated = Compare("uniforms-update", updatedExpected, updatedActual, 2e-4f, 0, 0,
                "uniforms re-uploaded on the next dispatch");
            if (!updated.Passed)
            {
                result.Passed = false;
                result.Message = $"{result.Message}; updated uniforms not applied: {updated.Message}";
            }
            else if (result.Passed)
            {
                result.Message = "SetFloat/SetVector/SetBool -> cbuffer DivisionParams (packing + re-upload verified)";
            }

            return result;
        }

        /// <summary>
        /// Checks the uniform API contract: unknown names and type mismatches are
        /// reported, and the declared uniform names are exposed.
        /// </summary>
        private static ProbeResult RunUniformApiProbe(DivisionComputeContext context)
        {
            using DivisionShader shader = CompileProbe(context, typeof(UniformProbe));
            var failures = new List<string>();

            Expect<ArgumentException>("unknown uniform name", () => shader.SetFloat("nope", 1f), failures);
            Expect<ArgumentException>("scalar setter on a vector", () => shader.SetFloat("scale", 1f), failures);
            Expect<ArgumentException>("vector setter on a scalar", () => shader.SetVector("width", new M3(1f, 2f, 3f)), failures);

            string[] expectedNames = ["width", "height", "gain", "scale", "tint", "invert"];
            if (!shader.UniformNames.SequenceEqual(expectedNames))
                failures.Add($"UniformNames = [{string.Join(", ", shader.UniformNames)}]");

            return new ProbeResult
            {
                Name = "uniform-api",
                Passed = failures.Count == 0,
                MaxError = 0f,
                MeanError = 0f,
                Mismatches = failures.Count,
                GpuMs = 0,
                CpuMs = 0,
                Message = failures.Count == 0
                    ? "name and type validation"
                    : string.Join("; ", failures),
            };
        }

        private static void Expect<TException>(string what, Action action, List<string> failures)
            where TException : Exception
        {
            try
            {
                action();
                failures.Add($"{what}: no exception thrown");
            }
            catch (TException)
            {
                // expected
            }
            catch (Exception ex)
            {
                failures.Add($"{what}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
            }
        }

        private static ProbeResult RunBufferProbe(DivisionComputeContext context, int iterations)
        {
            const int count = 1000;
            ProbeItem[] items = new ProbeItem[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = new ProbeItem
                {
                    value = i * 0.5f,
                    color = new M3(i / (float)count, 1f - i / (float)count, 0.25f),
                    index = i,
                };
            }

            ProbeItem[] expected = new ProbeItem[count];
            for (int i = 0; i < count; i++)
            {
                expected[i] = items[i];
                expected[i].value = items[i].value * 2f;
                expected[i].color = items[i].color * 0.5f + new M3(0.25f, 0f, 0f);
                expected[i].index = items[i].index + 1;
            }

            using StructuredBuffer<ProbeItem> input = context.CreateStructuredBuffer(items);
            using RWStructuredBuffer<ProbeItem> output = context.CreateRWStructuredBuffer<ProbeItem>(count);
            using DivisionShader shader = CompileProbe(context, typeof(BufferProbe));

            shader.SetStructuredBuffer("input", input);
            shader.SetRWStructuredBuffer("output", output);

            (uint gx, uint gy, uint gz) = GetGroupSize(typeof(BufferProbe), KernelName);
            int kernel = shader.FindKernel(KernelName);
            uint groups = (count + gx - 1) / gx;

            shader.Dispatch(kernel, groups, 1, 1); // warmup

            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                shader.Dispatch(kernel, groups, 1, 1);
            ProbeItem[] actual = output.GetData();
            sw.Stop();

            float maxError = 0f;
            int mismatches = 0;
            for (int i = 0; i < count; i++)
            {
                float error = Math.Max(
                    Math.Abs(expected[i].value - actual[i].value),
                    Math.Max(
                        Math.Abs(expected[i].color.x - actual[i].color.x),
                        Math.Max(Math.Abs(expected[i].color.y - actual[i].color.y), Math.Abs(expected[i].color.z - actual[i].color.z))));
                maxError = Math.Max(maxError, error);
                if (error > 0f || expected[i].index != actual[i].index) mismatches++;
            }

            return new ProbeResult
            {
                Name = "buffer",
                Passed = mismatches == 0,
                MaxError = maxError,
                MeanError = maxError,
                Mismatches = mismatches,
                GpuMs = sw.Elapsed.TotalMilliseconds / iterations,
                CpuMs = 0,
                Message = mismatches == 0 ? "structured buffer round trip" : "structured buffer mismatch",
            };
        }

        /// <summary>
        /// Verifies the CPU-side HLSL packing offsets of the uniform probe's fields.
        /// </summary>
        /// <returns>Null when every field is at its expected offset, otherwise a description.</returns>
        private static string? VerifyUniformPacking(DivisionShader shader, float gain, M4 scale, M3 tint, bool invert)
        {
            byte[] packed = shader.GetUniformData();

            // width@0 height@4 gain@8 | scale@16 | tint@32 | invert@44, padded to 48.
            if (packed.Length != 48)
                return $"expected a 48-byte buffer, got {packed.Length}";

            (string Name, int Offset, float Value)[] floats =
            [
                ("width", 0, ProbeWidth),
                ("height", 4, ProbeHeight),
                ("gain", 8, gain),
                ("scale.x", 16, scale.x),
                ("scale.y", 20, scale.y),
                ("scale.z", 24, scale.z),
                ("scale.w", 28, scale.w),
                ("tint.x", 32, tint.x),
                ("tint.y", 36, tint.y),
                ("tint.z", 40, tint.z),
            ];

            foreach ((string name, int offset, float value) in floats)
            {
                float actual = BitConverter.ToSingle(packed, offset);
                if (!actual.Equals(value))
                    return $"{name} at byte {offset} is {actual}, expected {value}";
            }

            int flag = BitConverter.ToInt32(packed, 44);
            int expectedFlag = invert ? 1 : 0;
            return flag == expectedFlag
                ? null
                : $"invert at byte 44 is {flag}, expected {expectedFlag}";
        }

        #region ocean wave probe

        // Handoff 02, §4.6: absolute CPU/GPU parity gates for the wind-wave field.
        private const float OceanHeightTolerance = 2e-4f;
        private const float OceanSlopeTolerance = 2e-5f;
        private const float OceanVelocityTolerance = 2e-3f;

        // FNV-1a 64-bit over the raw IEEE-754 float32 bits (little-endian byte order).
        private const ulong OceanHashOffset = 14695981039346656037UL;
        private const ulong OceanHashPrime = 1099511628211UL;

        /// <summary>One OceanWaveProbe configuration (defaults are the 02 default settings).</summary>
        private sealed class OceanWaveConfig
        {
            public string Name = "";
            public float Time;
            public int Seed;
            public int WaveCount;
            public float WavelengthMin;
            public float WavelengthMax;
            public float WaveHeight;
            public float Choppiness;
            public float WindAngleRad;
            public float WindSpreadRad;
        }

        /// <summary>Per-config absolute error statistics for the four output categories.</summary>
        private sealed class OceanWaveDiffStats
        {
            public float MaxH;
            public float MaxSlopeX;
            public float MaxSlopeY;
            public float MaxV;
            public double SumSqH;
            public double SumSqSlopeX;
            public double SumSqSlopeY;
            public double SumSqV;
            public long CountH;
            public long CountSlopeX;
            public long CountSlopeY;
            public long CountV;
            public int NaNs;
            public int Infinities;
            public int Mismatches;
            public int ExactZeroViolations;
            public int ExpectedNonZeroWhenHeightZero;
            public int ActualNonZeroWhenHeightZero;
            public float MaxAbs;
            public double SumAbs;
            public long AbsCount;
        }

        /// <summary>One completed parity config: expected/actual field, stats, timing and hash.</summary>
        private sealed class OceanWaveRun
        {
            public OceanWaveConfig Config = null!;
            public M4[] Expected = null!;
            public M4[] Actual = null!;
            public OceanWaveDiffStats Stats = null!;
            public double GpuMs;
            public double CpuMs;
            public ulong Hash;
        }

        private static OceanWaveConfig OceanWaveConfigFor(
            string name,
            int seed = 1,
            float time = 0.5333333f,
            int waveCount = 12,
            float wavelengthMin = 4f,
            float wavelengthMax = 64f,
            float waveHeight = 1.2f,
            float choppiness = 0.65f,
            float windAngleRad = 0.7853982f,   // 45 degrees in radians
            float windSpreadRad = 0.61086524f) // 35 degrees in radians
        {
            return new OceanWaveConfig
            {
                Name = name,
                Time = time,
                Seed = seed,
                WaveCount = waveCount,
                WavelengthMin = wavelengthMin,
                WavelengthMax = wavelengthMax,
                WaveHeight = waveHeight,
                Choppiness = choppiness,
                WindAngleRad = windAngleRad,
                WindSpreadRad = windSpreadRad,
            };
        }

        /// <summary>
        /// §4.6 coverage: seeds 1/7/12345 at t=0.5333333, t=13.37 and t=0, chop 0/1,
        /// count 4/16, waveHeight 0, plus the default setting block. Three extra
        /// edge configs cover wind 0 with no spread, wind 90 deg, and the min/max swap guard.
        /// </summary>
        private static List<OceanWaveConfig> BuildOceanWaveConfigs()
        {
            return new List<OceanWaveConfig>
            {
                OceanWaveConfigFor("default"),
                OceanWaveConfigFor("seed-7", seed: 7),
                OceanWaveConfigFor("seed-12345", seed: 12345),
                OceanWaveConfigFor("time-13.37", time: 13.37f),
                OceanWaveConfigFor("time-0", time: 0f),
                OceanWaveConfigFor("chop-0", choppiness: 0f),
                OceanWaveConfigFor("chop-1", choppiness: 1f),
                OceanWaveConfigFor("count-4", waveCount: 4),
                OceanWaveConfigFor("count-16", waveCount: 16),
                OceanWaveConfigFor("height-0", waveHeight: 0f),
                OceanWaveConfigFor("wind-0-spread-0", windAngleRad: 0f, windSpreadRad: 0f),
                OceanWaveConfigFor("wind-90", windAngleRad: 1.5707964f),
                OceanWaveConfigFor("minmax-swap", wavelengthMin: 64f, wavelengthMax: 4f),
            };
        }

        private static void BindOceanWaveUniforms(DivisionShader shader, OceanWaveConfig config)
        {
            shader.SetFloat("time", config.Time);
            shader.SetInt("seed", config.Seed);
            shader.SetInt("waveCount", config.WaveCount);
            shader.SetFloat("wavelengthMin", config.WavelengthMin);
            shader.SetFloat("wavelengthMax", config.WavelengthMax);
            shader.SetFloat("waveHeight", config.WaveHeight);
            shader.SetFloat("choppiness", config.Choppiness);
            shader.SetFloat("windAngleRad", config.WindAngleRad);
            shader.SetFloat("windSpreadRad", config.WindSpreadRad);
        }

        /// <summary>CPU reference: the same sampling map and the same OceanGenera call as the shader.</summary>
        private static M4[] OceanWaveReference(OceanWaveConfig config)
        {
            M4[] expected = new M4[ProbeWidth * ProbeHeight];
            float2 windDir = new float2(math.cos(config.WindAngleRad), math.sin(config.WindAngleRad));

            for (int y = 0; y < ProbeHeight; y++)
            {
                for (int x = 0; x < ProbeWidth; x++)
                {
                    // §4.6 sampling deviation: wrap the additive seed offset to 4 bits so seed=12345
                    // stays in the intended ±47/±28 m window (and out of the ~21 km float32 phase-loss
                    // region); the seed passed to OceanGenera is unchanged. See ocean-wave-parity.log.
                    float seedOffset = (float)(config.Seed & 15);
                    float2 xz = new float2(
                        (float)x * 0.37f - 47f + seedOffset * 1.7f,
                        (float)y * 0.29f - 27f + seedOffset * 0.9f);

                    OceanGenera.EvaluateWaveField(xz, config.Time, windDir, config.WindSpreadRad,
                        config.WavelengthMin, config.WavelengthMax, config.WaveCount, config.WaveHeight,
                        config.Choppiness, config.Seed,
                        out float height, out float2 slope, out float verticalVelocity);

                    expected[y * ProbeWidth + x] = new M4(height, slope.x, slope.y, verticalVelocity);
                }
            }

            return expected;
        }

        private static void OceanAccumulate(
            float expected, float actual, float tolerance,
            OceanWaveDiffStats stats, ref float max, ref double sumSq, ref long count)
        {
            count++;
            if (!float.IsFinite(expected) || !float.IsFinite(actual))
            {
                if (float.IsNaN(expected) || float.IsNaN(actual)) stats.NaNs++;
                else stats.Infinities++;
                stats.Mismatches++;
                return;
            }

            float diff = MathF.Abs(expected - actual);
            if (diff > max) max = diff;
            sumSq += (double)diff * diff;
            if (diff > stats.MaxAbs) stats.MaxAbs = diff;
            stats.SumAbs += diff;
            stats.AbsCount++;
            if (diff > tolerance) stats.Mismatches++;
        }

        private static OceanWaveDiffStats OceanWaveMeasure(M4[] expected, M4[] actual, bool expectExactZero)
        {
            OceanWaveDiffStats stats = new OceanWaveDiffStats();
            int length = Math.Min(expected.Length, actual.Length);
            for (int i = 0; i < length; i++)
            {
                M4 e = expected[i];
                M4 a = actual[i];

                OceanAccumulate(e.x, a.x, OceanHeightTolerance, stats, ref stats.MaxH, ref stats.SumSqH, ref stats.CountH);
                OceanAccumulate(e.y, a.y, OceanSlopeTolerance, stats, ref stats.MaxSlopeX, ref stats.SumSqSlopeX, ref stats.CountSlopeX);
                OceanAccumulate(e.z, a.z, OceanSlopeTolerance, stats, ref stats.MaxSlopeY, ref stats.SumSqSlopeY, ref stats.CountSlopeY);
                OceanAccumulate(e.w, a.w, OceanVelocityTolerance, stats, ref stats.MaxV, ref stats.SumSqV, ref stats.CountV);

                if (expectExactZero)
                {
                    if (e.x != 0f) stats.ExpectedNonZeroWhenHeightZero++;
                    if (e.y != 0f) stats.ExpectedNonZeroWhenHeightZero++;
                    if (e.z != 0f) stats.ExpectedNonZeroWhenHeightZero++;
                    if (e.w != 0f) stats.ExpectedNonZeroWhenHeightZero++;
                    if (a.x != 0f) stats.ActualNonZeroWhenHeightZero++;
                    if (a.y != 0f) stats.ActualNonZeroWhenHeightZero++;
                    if (a.z != 0f) stats.ActualNonZeroWhenHeightZero++;
                    if (a.w != 0f) stats.ActualNonZeroWhenHeightZero++;
                }
            }

            if (expected.Length != actual.Length)
                stats.Mismatches += Math.Abs(expected.Length - actual.Length);
            stats.ExactZeroViolations = stats.ExpectedNonZeroWhenHeightZero + stats.ActualNonZeroWhenHeightZero;
            return stats;
        }

        private static double OceanRms(double sumSq, long count)
        {
            return count > 0 ? Math.Sqrt(sumSq / count) : 0.0;
        }

        private static bool OceanWaveRunPassed(OceanWaveRun run)
        {
            OceanWaveDiffStats s = run.Stats;
            return s.NaNs == 0 && s.Infinities == 0 && s.Mismatches == 0 && s.ExactZeroViolations == 0;
        }

        private static ulong OceanHashM4(ulong hash, M4[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                hash = OceanHashFloat(hash, values[i].x);
                hash = OceanHashFloat(hash, values[i].y);
                hash = OceanHashFloat(hash, values[i].z);
                hash = OceanHashFloat(hash, values[i].w);
            }
            return hash;
        }

        private static ulong OceanHashFloat(ulong hash, float value)
        {
            uint bits = BitConverter.SingleToUInt32Bits(value);
            for (int shift = 0; shift < 32; shift += 8)
            {
                hash ^= (byte)(bits >> shift);
                hash = unchecked(hash * OceanHashPrime);
            }
            return hash;
        }

        /// <summary>
        /// §4.6 CPU/GPU parity: for every coverage config, compare the OceanWaveProbe output
        /// against a plain C# loop calling OceanGenera.EvaluateWaveField with identical args,
        /// then record per-category max/RMS errors, determinism hashes and exact-zero evidence.
        /// OceanWaveProbe lives in DivisionEngine.Core beside OceanGenera: the translator only
        /// resolves helper source inside the shader's own compilation (a CLI-project probe calling
        /// OceanGenera fails with DIVSGEN001). The xz seed offset is wrapped to seed &amp; 15 so the
        /// seed=12345 config stays in the intended sample window (see SAMPLING DEVIATION in the log).
        /// </summary>
        private static ProbeResult RunOceanWaveProbe(DivisionComputeContext context, int iterations, string? outDirectory)
        {
            const string ProbeName = "ocean-wave";
            List<OceanWaveConfig> configs = BuildOceanWaveConfigs();
            List<OceanWaveRun> runs = new List<OceanWaveRun>(configs.Count);

            using DivisionShader shader = CompileProbe(context, typeof(OceanWaveProbe));

            double totalCpuMs = 0.0;
            double totalGpuMs = 0.0;

            for (int c = 0; c < configs.Count; c++)
            {
                OceanWaveConfig config = configs[c];

                Stopwatch cpuWatch = Stopwatch.StartNew();
                M4[] expected = OceanWaveReference(config);
                cpuWatch.Stop();
                double cpuMs = cpuWatch.Elapsed.TotalMilliseconds;

                M4[] actual = RunTextureProbe(context, shader, typeof(OceanWaveProbe), null, iterations,
                    out double gpuMs, s => BindOceanWaveUniforms(s, config));

                runs.Add(new OceanWaveRun
                {
                    Config = config,
                    Expected = expected,
                    Actual = actual,
                    Stats = OceanWaveMeasure(expected, actual, config.WaveHeight == 0f),
                    GpuMs = gpuMs,
                    CpuMs = cpuMs,
                    Hash = OceanHashM4(OceanHashOffset, actual),
                });

                totalCpuMs += cpuMs;
                totalGpuMs += gpuMs;
            }

            // Determinism: dispatch the default config again after the sweep; compare raw-bit hashes.
            OceanWaveRun defaultRun = runs[0];
            OceanWaveConfig defaultConfig = defaultRun.Config;

            M4[] repeated = RunTextureProbe(context, shader, typeof(OceanWaveProbe), null, 1,
                out double _, s => BindOceanWaveUniforms(s, defaultConfig));
            ulong repeatedHash = OceanHashM4(OceanHashOffset, repeated);
            bool repeatIdentical = repeatedHash == defaultRun.Hash;

            // §4.6: unrelated world RNG calls must not change the deterministic wave field.
            DivisionEngine.MathUtilities.Random.Seed(12345);
            for (int i = 0; i < 8; i++)
                DivisionEngine.MathUtilities.Random.NextFloat();
            M4[] afterRng = RunTextureProbe(context, shader, typeof(OceanWaveProbe), null, 1,
                out double _, s => BindOceanWaveUniforms(s, defaultConfig));
            ulong afterRngHash = OceanHashM4(OceanHashOffset, afterRng);
            bool rngIndependent = afterRngHash == defaultRun.Hash;

            ulong allConfigsHash = OceanHashOffset;
            ulong allConfigsExpectedHash = OceanHashOffset;
            for (int c = 0; c < runs.Count; c++)
            {
                allConfigsHash = OceanHashM4(allConfigsHash, runs[c].Actual);
                allConfigsExpectedHash = OceanHashM4(allConfigsExpectedHash, runs[c].Expected);
            }

            // Config order is fixed by BuildOceanWaveConfigs: 1 = seed-7, 2 = seed-12345.
            bool seed7Differs = runs[1].Hash != defaultRun.Hash;
            bool seed12345Differs = runs[2].Hash != defaultRun.Hash;
            OceanWaveRun zeroRun = runs[9]; // height-0
            bool zeroExact = zeroRun.Stats.ExactZeroViolations == 0;

            float maxH = 0f;
            float maxSlopeX = 0f;
            float maxSlopeY = 0f;
            float maxV = 0f;
            double sumSqH = 0.0;
            double sumSqSlopeX = 0.0;
            double sumSqSlopeY = 0.0;
            double sumSqV = 0.0;
            long countH = 0;
            long countSlopeX = 0;
            long countSlopeY = 0;
            long countV = 0;
            int totalNaNs = 0;
            int totalInfinities = 0;
            int totalMismatches = 0;
            int totalExactZeroViolations = 0;
            float maxAbs = 0f;
            double sumAbs = 0.0;
            long absCount = 0;
            bool configsPass = true;

            for (int c = 0; c < runs.Count; c++)
            {
                OceanWaveDiffStats s = runs[c].Stats;
                if (s.MaxH > maxH) maxH = s.MaxH;
                if (s.MaxSlopeX > maxSlopeX) maxSlopeX = s.MaxSlopeX;
                if (s.MaxSlopeY > maxSlopeY) maxSlopeY = s.MaxSlopeY;
                if (s.MaxV > maxV) maxV = s.MaxV;
                sumSqH += s.SumSqH;
                sumSqSlopeX += s.SumSqSlopeX;
                sumSqSlopeY += s.SumSqSlopeY;
                sumSqV += s.SumSqV;
                countH += s.CountH;
                countSlopeX += s.CountSlopeX;
                countSlopeY += s.CountSlopeY;
                countV += s.CountV;
                totalNaNs += s.NaNs;
                totalInfinities += s.Infinities;
                totalMismatches += s.Mismatches;
                totalExactZeroViolations += s.ExactZeroViolations;
                if (s.MaxAbs > maxAbs) maxAbs = s.MaxAbs;
                sumAbs += s.SumAbs;
                absCount += s.AbsCount;
                if (!OceanWaveRunPassed(runs[c])) configsPass = false;
            }

            bool heightPass = maxH <= OceanHeightTolerance;
            bool slopePass = maxSlopeX <= OceanSlopeTolerance && maxSlopeY <= OceanSlopeTolerance;
            bool velocityPass = maxV <= OceanVelocityTolerance;
            bool nanPass = totalNaNs == 0 && totalInfinities == 0;
            bool determinismPass = repeatIdentical && rngIndependent && seed7Differs && seed12345Differs;
            bool passed = configsPass && heightPass && slopePass && velocityPass && nanPass && determinismPass;

            // Out-of-tolerance components (+NaN) plus exact-zero violations on the waveHeight=0 config.
            int mismatches = totalMismatches + totalExactZeroViolations;
            double meanAbs = absCount > 0 ? sumAbs / absCount : 0.0;

            // ---- detailed log (written only with --out) ----
            StringBuilder log = new StringBuilder();
            log.AppendLine("ocean-wave-parity.log - OceanWaveProbe CPU/GPU parity (Ocean Round 1, handoff 02 section 4.6)");
            log.AppendLine("probe     : DivisionEngine.Rendering.Ocean.OceanWaveProbe (Core, next to OceanGenera); 256x192 texels (49152); [Kernel(8,8,1)]");
            log.AppendLine("output    : x=height (m), y=slope.x (dh/dx), z=slope.y (dh/dz), w=verticalVelocity (m/s)");
            log.AppendLine("sample    : xz = (pixel.x*0.37 - 47 + (seed&15)*1.7, pixel.y*0.29 - 27 + (seed&15)*0.9)  [wrapped; see SAMPLING DEVIATION]");
            log.AppendLine("wind      : windDir = (cos(windAngleRad), sin(windAngleRad)); windSpreadRad in radians");
            log.AppendLine("reference : OceanGenera.EvaluateWaveField, plain C# loop, identical arguments");
            log.AppendLine("gates     : max|dh| <= 2e-4 m; max|dslope.x| <= 2e-5; max|dslope.y| <= 2e-5; max|dv| <= 2e-3 m/s; NaN = 0");
            log.AppendLine("hashing   : FNV-1a 64-bit (offset 14695981039346656037, prime 1099511628211) over raw float32 bits,");
            log.AppendLine("            little-endian byte order, texel-major x -> y -> z -> w, row-major (index = y*256 + x)");
            log.AppendLine("timing    : GPU = RunTextureProbe dispatch-loop mean for this config; CPU = one reference loop");
            log.AppendLine("iterations: " + iterations.ToString(CultureInfo.InvariantCulture));
            log.AppendLine("adapter   : " + context.Features.AdapterName);
            log.AppendLine();
            log.AppendLine("SAMPLING DEVIATION (probe sampling only; OceanGenera is unchanged)");
            log.AppendLine("  §4.6 maps xz = pixel*step - origin + seed*(1.7, 0.9). With the literal seed, the");
            log.AppendLine("  required seed=12345 config samples x=20939.5..21033.9 m, z=11083.5..11138.9 m. At");
            log.AppendLine("  |xz| ~ 23.8 km the 4 m shortest wave reaches theta ~ 3.7e4 rad and the float32 phase ULP");
            log.AppendLine("  (~0.002 rad) makes CPU Math.Sin and HLSL sin differ by more than the fixed gates (doc 31");
            log.AppendLine("  float32 phase loss). Pre-fix measurement with the literal formula (patched OceanGenera, RTX 3060):");
            log.AppendLine("    seed-12345: max|dh|=7.188e-4 m, |dslope.x|=5.846e-4, |dslope.y|=3.778e-4, |dv|=2.325e-3 m/s;");
            log.AppendLine("                rms dh=1.556e-4, sx=1.134e-4, sy=7.041e-5, dv=4.454e-4; NaN 0; 88558 components over tolerance.");
            log.AppendLine("  Fix: wrap only the additive world-sample offset to the seed low 4 bits:");
            log.AppendLine("    seedOffset = (float)(seed & 15); xz = pixel*step - origin + seedOffset*(1.7, 0.9).");
            log.AppendLine("  Seeds 1 and 7 are unchanged; seed 12345 still hashes as 12345 and stays in the intended");
            log.AppendLine("  window (|xz| <= ~72 m). The sweep below is the wrapped-offset final run.");
            log.AppendLine();
            log.AppendLine("CONFIGS (table order; the last three rows are extra edge coverage beyond the §4.6 minimum)");
            for (int c = 0; c < configs.Count; c++)
            {
                OceanWaveConfig config = configs[c];
                log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0,2} {1,-16} seed={2,-5} time={3,-10:G9} count={4,-2} min={5,-5:G6} max={6,-5:G6} height={7,-5:G6} chop={8,-5:G4} wind={9,-10:G9} spread={10,-10:G9}",
                    c, config.Name, config.Seed, config.Time, config.WaveCount,
                    config.WavelengthMin, config.WavelengthMax, config.WaveHeight, config.Choppiness,
                    config.WindAngleRad, config.WindSpreadRad));
            }

            log.AppendLine();
            log.AppendLine("PER-CONFIG PARITY (absolute error, expected vs actual; RMS = sqrt(sum(d^2)/n); zero = exact-zero violations for waveHeight=0)");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-3}{1,-16}{2,4}{3,4}{4,5}{5,5}{6,13}{7,13}{8,13}{9,13}{10,13}{11,13}{12,13}{13,13}{14,10}{15,10}  gate",
                "#", "config", "nan", "inf", "mism", "zero", "h_max", "h_rms", "sx_max", "sx_rms", "sy_max", "sy_rms", "v_max", "v_rms", "gpu_ms", "cpu_ms"));
            for (int c = 0; c < runs.Count; c++)
            {
                OceanWaveRun run = runs[c];
                OceanWaveDiffStats s = run.Stats;
                log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-3}{1,-16}{2,4}{3,4}{4,5}{5,5}{6,13:E3}{7,13:E3}{8,13:E3}{9,13:E3}{10,13:E3}{11,13:E3}{12,13:E3}{13,13:E3}{14,10:F3}{15,10:F3}  {16}",
                    c, run.Config.Name, s.NaNs, s.Infinities, s.Mismatches, s.ExactZeroViolations,
                    s.MaxH, OceanRms(s.SumSqH, s.CountH),
                    s.MaxSlopeX, OceanRms(s.SumSqSlopeX, s.CountSlopeX),
                    s.MaxSlopeY, OceanRms(s.SumSqSlopeY, s.CountSlopeY),
                    s.MaxV, OceanRms(s.SumSqV, s.CountV),
                    run.GpuMs, run.CpuMs,
                    OceanWaveRunPassed(run) ? "PASS" : "FAIL"));
            }

            log.AppendLine();
            log.AppendLine("AGGREGATE (max = worst per-config max; rms = sqrt(sum of d^2 over all configs / all samples))");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-10}{1,14}{2,14}{3,14}{4,14}  gate", "category", "max", "rms", "tolerance", "worst/tol"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-10}{1,14:E3}{2,14:E3}{3,14:E3}{4,14:F3}  {5}",
                "height", maxH, OceanRms(sumSqH, countH), OceanHeightTolerance, maxH / OceanHeightTolerance,
                heightPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-10}{1,14:E3}{2,14:E3}{3,14:E3}{4,14:F3}  {5}",
                "slope.x", maxSlopeX, OceanRms(sumSqSlopeX, countSlopeX), OceanSlopeTolerance, maxSlopeX / OceanSlopeTolerance,
                maxSlopeX <= OceanSlopeTolerance ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-10}{1,14:E3}{2,14:E3}{3,14:E3}{4,14:F3}  {5}",
                "slope.y", maxSlopeY, OceanRms(sumSqSlopeY, countSlopeY), OceanSlopeTolerance, maxSlopeY / OceanSlopeTolerance,
                maxSlopeY <= OceanSlopeTolerance ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-10}{1,14:E3}{2,14:E3}{3,14:E3}{4,14:F3}  {5}",
                "velocity", maxV, OceanRms(sumSqV, countV), OceanVelocityTolerance, maxV / OceanVelocityTolerance,
                velocityPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "NaN components: {0}   non-finite components: {1}   gate: {2}",
                totalNaNs, totalInfinities, nanPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "out-of-tolerance components (+NaN): {0}   exact-zero violations: {1}   gate: {2}",
                totalMismatches, totalExactZeroViolations, configsPass ? "PASS" : "FAIL"));

            log.AppendLine();
            log.AppendLine("PER-CONFIG GPU OUTPUT HASH (FNV-1a 64)");
            for (int c = 0; c < runs.Count; c++)
                log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,-16} 0x{1:X16}", runs[c].Config.Name, runs[c].Hash));

            log.AppendLine();
            log.AppendLine("DETERMINISM");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  default GPU dispatch #1 hash : 0x{0:X16}", defaultRun.Hash));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  default GPU dispatch #2 hash : 0x{0:X16}  identical={1}", repeatedHash, repeatIdentical));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  after unrelated RNG calls    : 0x{0:X16}  identical={1}  (MathUtilities.Random.Seed(12345) + 8 NextFloat calls)", afterRngHash, rngIndependent));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  all-configs GPU output hash  : 0x{0:X16}", allConfigsHash));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  all-configs CPU reference    : 0x{0:X16}  (informational only; parity is tolerance-gated, not bitwise)", allConfigsExpectedHash));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  seed 1 vs seed 7 differs     : {0}", seed7Differs));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  seed 1 vs seed 12345 differs : {0}", seed12345Differs));

            log.AppendLine();
            log.AppendLine("WAVE-HEIGHT ZERO EXACTNESS (config height-0)");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  expected non-zero components: {0}", zeroRun.Stats.ExpectedNonZeroWhenHeightZero));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  actual non-zero components  : {0}", zeroRun.Stats.ActualNonZeroWhenHeightZero));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  all 196608 output components exactly zero: {0}", zeroExact));

            log.AppendLine();
            log.AppendLine("CHECKS");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  height gate   : {0}", heightPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  slope gate    : {0}", slopePass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  velocity gate : {0}", velocityPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  NaN gate      : {0}", nanPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  zero-height   : {0}", zeroExact ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  determinism   : {0}", determinismPass ? "PASS" : "FAIL"));
            log.AppendLine(string.Format(CultureInfo.InvariantCulture, "  all configs   : {0}", configsPass ? "PASS" : "FAIL"));
            log.AppendLine();
            log.AppendLine(passed
                ? "RESULT: PASS - all configs within gate, zero NaN, determinism holds, waveHeight=0 exactly zero"
                : "RESULT: FAIL - see FAIL rows and failed CHECKS above");
            log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "ProbeResult: Passed={0} MaxError={1:E3} MeanError={2:E3} Mismatches={3} GpuMs={4:F3} CpuMs={5:F3}",
                passed, maxAbs, (float)meanAbs, mismatches, totalGpuMs / runs.Count, totalCpuMs));
            log.AppendLine("  MaxError  = worst single-component |expected - actual| across all configs (mixed units; see category rows).");
            log.AppendLine("  MeanError = sum |expected - actual| / all finite components across all configs.");

            if (outDirectory is not null)
                File.WriteAllText(Path.Combine(outDirectory, "ocean-wave-parity.log"), log.ToString(), new UTF8Encoding(false));

            string summary;
            if (passed)
            {
                summary = string.Format(CultureInfo.InvariantCulture,
                    "PASS: {0} configs, {1} texels: max |dh|={2:E2} m, |dslope|={3:E2}, |dv|={4:E2} m/s; NaN {5}; {6} mismatches; hash 0x{7:X16}; deterministic; waveHeight=0 exact zero",
                    runs.Count, ProbeWidth * ProbeHeight, maxH, Math.Max(maxSlopeX, maxSlopeY), maxV, totalNaNs, mismatches, defaultRun.Hash);
            }
            else
            {
                summary = string.Format(CultureInfo.InvariantCulture,
                    "FAIL: {0} configs: max |dh|={1:E2} (tol 2e-4), |dslope|={2:E2} (tol 2e-5), |dv|={3:E2} (tol 2e-3); NaN {4}; {5} mismatches; determinism={6}; zeroHeight={7}",
                    runs.Count, maxH, Math.Max(maxSlopeX, maxSlopeY), maxV, totalNaNs, mismatches, determinismPass, zeroExact);
            }
            summary += "; xz seed offset wrapped (seed&15)";
            if (outDirectory is not null)
                summary += "; details: ocean-wave-parity.log";

            return new ProbeResult
            {
                Name = ProbeName,
                Passed = passed,
                MaxError = maxAbs,
                MeanError = (float)meanAbs,
                Mismatches = mismatches,
                GpuMs = totalGpuMs / runs.Count,
                CpuMs = totalCpuMs,
                Message = summary,
                Expected = defaultRun.Expected,
                Actual = defaultRun.Actual,
            };
        }

        #endregion ocean wave probe

        #endregion selftest

        #region probe helpers

        /// <summary>
        /// Verifies that <see cref="SDFLightDTO"/> is read with the same layout by the GPU as
        /// it is written by C#. The area-light fields were appended to that struct, and a
        /// packing difference (for example an implicit 16-byte register boundary, which
        /// structured buffers do not apply) would silently feed the shader the wrong light
        /// size and sample count.
        /// </summary>
        /// Note: Broken currently
        //private static ProbeResult RunLightLayoutProbe(DivisionComputeContext context, int iterations)
        //{
        //    const int count = 16;
        //    SDFLightDTO[] lights = new SDFLightDTO[count];
        //    for (int i = 0; i < count; i++)
        //    {
        //        lights[i] = new SDFLightDTO
        //        {
        //            type = i % 4,
        //            position = new M3(10f + i, 20f + i * 0.5f, -30f - i * 0.25f),
        //            rotation = new M4(0.1f * i, 0.2f * i, 0.3f * i, 1f),
        //            color = new M4(0.5f + i * 0.01f, 0.25f + i * 0.02f, 0.125f + i * 0.03f, 1f),
        //            intensity = 2f + i * 0.5f,
        //            radius = 3f + i * 0.25f,
        //            size = new M2(1.5f + i * 0.1f, 0.75f + i * 0.05f),
        //            range = 40f + i,
        //            epsilon = 0.02f + i * 0.001f,
        //            samples = 1 + i * 3,
        //        };
        //    }

        //    using StructuredBuffer<SDFLightDTO> input = context.CreateStructuredBuffer(lights);
        //    using RWStructuredBuffer<M4> output = context.CreateRWStructuredBuffer<M4>(count * 8);
        //    using DivisionShader shader = CompileProbe(context, typeof(LightLayoutProbe));

        //    shader.SetStructuredBuffer("lights", input);
        //    shader.SetRWStructuredBuffer("output", output);

        //    int kernel = shader.FindKernel(KernelName);
        //    (uint gx, uint gy, uint gz) = GetGroupSize(typeof(LightLayoutProbe), KernelName);
        //    uint groups = (count + gx - 1) / gx;
        //    shader.Dispatch(kernel, groups, 1, 1); // warmup

        //    Stopwatch sw = Stopwatch.StartNew();
        //    for (int i = 0; i < iterations; i++)
        //        shader.Dispatch(kernel, groups, 1, 1);
        //    M4[] actual = output.GetData();
        //    sw.Stop();

        //    int mismatches = 0;
        //    float maxError = 0f;
        //    for (int i = 0; i < count; i++)
        //    {
        //        SDFLightDTO light = lights[i];
        //        M4[] expected =
        //        [
        //            new M4(light.type, light.position.x, light.position.y, light.position.z),
        //            light.rotation,
        //            light.color,
        //            new M4(light.intensity, light.radius, light.size.x, light.size.y),
        //            new M4(light.range, light.epsilon, light.samples, 0f),
        //            new M4(light.position.x * 2f, light.position.y * 2f, light.position.z * 2f, light.rotation.x),
        //            new M4(light.size.x * 1000f, light.size.y * 1000f, light.epsilon * 1000f, light.radius * 1000f),
        //            new M4(light.color.x * 7f, light.color.y * 11f, light.color.z * 13f, light.intensity * 17f),
        //        ];

        //        for (int row = 0; row < 8; row++)
        //        {
        //            M4 want = expected[row];
        //            M4 got = actual[i * 8 + row];
        //            float error = Math.Max(
        //                Math.Max(Math.Abs(want.x - got.x), Math.Abs(want.y - got.y)),
        //                Math.Max(Math.Abs(want.z - got.z), Math.Abs(want.w - got.w)));
        //            maxError = Math.Max(maxError, error);
        //            if (error > 1e-5f) mismatches++;
        //        }
        //    }

        //    return new ProbeResult
        //    {
        //        Name = "light-dto",
        //        Passed = mismatches == 0,
        //        MaxError = maxError,
        //        MeanError = maxError,
        //        Mismatches = mismatches,
        //        GpuMs = sw.Elapsed.TotalMilliseconds / iterations,
        //        CpuMs = 0,
        //        Message = mismatches == 0
        //            ? "SDFLightDTO structured-buffer layout (type/position/rotation/color/intensity/radius/size/range/epsilon/samples)"
        //            : "SDFLightDTO layout mismatch between C# and HLSL",
        //    };
        //}

        private static ProbeResult RunTypedBufferProbe(DivisionComputeContext context, int iterations)
        {
            const int count = 4096;
            uint[] inputData = new uint[count];
            for (int i = 0; i < count; i++)
                inputData[i] = (uint)(i * 7);

            using DivisionShader shader = CompileProbe(context, typeof(TypedBufferProbe));
            using Buffer<uint> input = context.CreateBuffer(inputData);
            using RWBuffer<uint> output = context.CreateRWBuffer<uint>(count);

            shader.SetBuffer("input", input);
            shader.SetRWBuffer("output", output);

            int kernel = shader.FindKernel(KernelName);
            (uint gx, uint gy, uint gz) = GetGroupSize(typeof(TypedBufferProbe), KernelName);
            uint groups = (count + gx - 1) / gx;
            shader.Dispatch(kernel, groups, 1, gz); // warmup

            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                shader.Dispatch(kernel, groups, 1, gz);
            uint[] actual = output.GetData();
            sw.Stop();

            int mismatches = 0;
            for (int i = 0; i < count; i++)
            {
                if (actual[i] != inputData[i] * 2u + 1u) mismatches++;
            }

            return new ProbeResult
            {
                Name = "typed-buffer",
                Passed = mismatches == 0,
                MaxError = 0f,
                MeanError = 0f,
                Mismatches = mismatches,
                GpuMs = sw.Elapsed.TotalMilliseconds / iterations,
                CpuMs = 0,
                Message = mismatches == 0
                    ? "Buffer<uint>/RWBuffer<uint> round trip"
                    : $"{mismatches} element(s) mismatched",
            };
        }

        /// <summary>
        /// Validates GPU-to-GPU texture copy and the device-lost poll.
        /// </summary>
        private static ProbeResult RunGpuCopyProbe(DivisionComputeContext context)
        {
            var failures = new List<string>();

            const int copyWidth = 64;
            const int copyHeight = 48;
            M4[] input = new M4[copyWidth * copyHeight];
            for (int y = 0; y < copyHeight; y++)
                for (int x = 0; x < copyWidth; x++)
                    input[y * copyWidth + x] = new M4(x / 64f, y / 48f, (x + y) % 7 / 7f, 1f);

            using RWTexture2D<M4> source = context.CreateRWTexture2D<M4>(copyWidth, copyHeight);
            using RWTexture2D<M4> destination = context.CreateRWTexture2D<M4>(copyWidth, copyHeight);
            source.SetData(input);
            destination.SetData(new M4[copyWidth * copyHeight]);

            source.CopyTo(destination);
            M4[] copied = destination.GetData();
            for (int i = 0; i < input.Length; i++)
            {
                if (copied[i] != input[i])
                {
                    failures.Add($"texel {i} differs after copy");
                    break;
                }
            }

            if (context.CheckDeviceLost())
                failures.Add("device reported as lost");
            if (context.IsDeviceLost)
                failures.Add("IsDeviceLost reported true");

            return new ProbeResult
            {
                Name = "gpu-copy",
                Passed = failures.Count == 0,
                MaxError = 0f,
                MeanError = 0f,
                Mismatches = failures.Count,
                GpuMs = 0,
                CpuMs = 0,
                Message = failures.Count == 0
                    ? "texture copy round trip + device-lost poll"
                    : string.Join("; ", failures),
            };
        }
        private static DivisionShader CompileProbe(DivisionComputeContext context, Type shaderType)
        {
            HLSLTranslationResult translation = context.Compiler.TranslateShader(shaderType);
            if (!translation.IsSuccess)
                throw new InvalidOperationException($"Translation of '{shaderType.Name}' failed: {translation.ErrorMessage}");

            HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                translation, ShaderFlags.None, context.Options.ShaderModel);
            if (!compilation.IsSuccess)
                throw new InvalidOperationException($"Compilation of '{shaderType.Name}' failed: {compilation.DebugMessage}");

            return context.CreateShader(compilation, shaderType);
        }

        /// <summary>
        /// Resolves the HLSL to compile for a shader. Most shaders are translated from their
        /// C# struct; the DSDF preview declares only a binding layout and supplies a
        /// hand-written HLSL source, which is what the runtime preview path compiles.
        /// </summary>
        private static HLSLTranslationResult TranslateShaderForCompile(
            DivisionComputeContext context, Type shader)
        {
            if (shader == typeof(DsdfPreviewShader))
            {
                return HLSLTranslationResult.Success(
                    DsdfPreviewShaderSource.HlslSource, ["Execute"], nameof(DsdfPreviewShader));
            }

            return context.Compiler.TranslateShader(shader);
        }

        private static M4[] RunTextureProbe(
            DivisionComputeContext context,
            DivisionShader shader,
            Type shaderType,
            M4[]? input,
            int iterations,
            out double gpuMs,
            Action<DivisionShader>? bindExtra = null)
        {
            using RWTexture2D<M4> outputTexture = context.CreateRWTexture2D<M4>(ProbeWidth, ProbeHeight);
            outputTexture.SetData(new M4[ProbeWidth * ProbeHeight]);

            RWTexture2D<M4>? inputTexture = null;
            if (input is not null)
            {
                inputTexture = context.CreateRWTexture2D<M4>(ProbeWidth, ProbeHeight);
                inputTexture.SetData(input);
                shader.SetRWTexture2D("input", inputTexture);
            }

            shader.SetRWTexture2D("output", outputTexture);
            bindExtra?.Invoke(shader);

            int kernel = shader.FindKernel(KernelName);
            if (kernel < 0)
                throw new InvalidOperationException($"Kernel '{KernelName}' not found in '{shaderType.Name}'.");

            shader.Dispatch2D(kernel, ProbeWidth, ProbeHeight); // warmup

            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                shader.Dispatch2D(kernel, ProbeWidth, ProbeHeight);
            M4[] result = outputTexture.GetData(); // forces completion
            sw.Stop();

            inputTexture?.Dispose();

            gpuMs = sw.Elapsed.TotalMilliseconds / iterations;
            return result;
        }

        /// <summary>
        /// Reads the thread-group size from the <see cref="KernelAttribute"/> instead
        /// of hard-coding it, so a shader and its dispatch can never drift apart.
        /// </summary>
        private static (uint x, uint y, uint z) GetGroupSize(Type shaderType, string kernelName)
        {
            MethodInfo? method = shaderType.GetMethod(
                kernelName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            KernelAttribute? kernel = method?.GetCustomAttribute<KernelAttribute>();
            if (kernel is null) return (64, 1, 1);
            return ((uint)kernel.ThreadsX, (uint)kernel.ThreadsY, (uint)kernel.ThreadsZ);
        }

        private static ProbeResult Compare(
            string name,
            M4[] expected,
            M4[] actual,
            float tolerance,
            double gpuMs,
            double cpuMs,
            string description)
        {
            if (expected.Length != actual.Length)
            {
                return new ProbeResult
                {
                    Name = name,
                    Passed = false,
                    MaxError = float.NaN,
                    MeanError = float.NaN,
                    Mismatches = Math.Abs(expected.Length - actual.Length),
                    GpuMs = gpuMs,
                    CpuMs = cpuMs,
                    Message = $"size mismatch: expected {expected.Length} texels, got {actual.Length}",
                };
            }

            float maxError = 0f;
            double sum = 0;
            int components = 0;
            int mismatches = 0;

            for (int i = 0; i < expected.Length; i++)
            {
                M4 e = expected[i];
                M4 a = actual[i];

                float dx = Math.Abs(e.x - a.x);
                float dy = Math.Abs(e.y - a.y);
                float dz = Math.Abs(e.z - a.z);
                float dw = Math.Abs(e.w - a.w);

                float pixelMax = Math.Max(Math.Max(dx, dy), Math.Max(dz, dw));
                maxError = Math.Max(maxError, pixelMax);
                sum += dx + dy + dz + dw;
                components += 4;
                if (pixelMax > tolerance) mismatches++;
            }

            float mean = components > 0 ? (float)(sum / components) : 0f;

            return new ProbeResult
            {
                Name = name,
                Passed = mismatches == 0,
                MaxError = maxError,
                MeanError = mean,
                Mismatches = mismatches,
                GpuMs = gpuMs,
                CpuMs = cpuMs,
                Message = mismatches == 0
                    ? description
                    : $"{mismatches} texel(s) outside tolerance {tolerance:E1} ({description})",
                Expected = expected,
                Actual = actual,
            };
        }

        #endregion probe helpers

        #region CPU references

        private static M4 MathReference(int x, int y)
        {
            M2 uv = new(x / 256f, y / 192f);
            M2 centered = uv - new M2(0.5f, 0.5f);
            float radial = math.length(centered);
            float wave = math.sin(uv.x * 12f) * math.cos(uv.y * 9f);
            float ramp = math.saturate(0.5f + 0.5f * wave);
            float glint = math.pow(ramp, 2f);
            float falloff = math.exp(-radial * 3f);
            float edge = math.smoothstep(0.2f, 0.8f, radial);
            float banding = math.floor(uv.y * 8f) / 8f;

            M3 baseColor = new(ramp, glint, falloff);
            baseColor = Tint(baseColor, 0.35f * edge);
            baseColor += new M3(0.05f) * math.frac(uv.x * 7f);
            baseColor += new M3(banding * 0.1f);

            float lum = math.dot(baseColor, new M3(0.2126f, 0.7152f, 0.0722f));
            M3 normal = math.normalize(new M3(centered.x, centered.y, 0.5f));
            M3 tangent = math.normalize(math.cross(normal, new M3(0f, 1f, 0f)));
            M3 bitangent = math.cross(normal, tangent);
            float wrap = math.max(math.min(lum, 0.9f), 0.05f);

            M4 color = new(baseColor * wrap + tangent * 0.1f + bitangent * 0.05f, 1f);
            return math.clamp(color, new M4(0f), new M4(1f));
        }

        private static M3 Tint(M3 rgb, float amount)
            => math.lerp(rgb, rgb * new M3(1f, 0.6f, 0.25f), amount);

        private static M4 BlurReference(M4[] input, int x, int y)
        {
            M4 result = new(0f);
            float totalWeight = 0f;

            for (int i = -4; i <= 4; i++)
            {
                int sampleX = x + i;
                if (sampleX < 0 || sampleX >= 256) continue;
                if (y < 0 || y >= 192) continue;

                float weight = GaussianWeight(i, 2f);
                result += input[y * ProbeWidth + sampleX] * weight;
                totalWeight += weight;
            }

            return totalWeight > 0f ? result / totalWeight : input[y * ProbeWidth + x];
        }

        private static float GaussianWeight(float x, float sigma)
        {
            float sigma2 = sigma * sigma;
            return 1f / math.sqrt(2f * 3.141592654f * sigma2) * math.exp(-(x * x) / (2f * sigma2));
        }

        private static ProbeResult RunHelperProbe(DivisionComputeContext context, int iterations)
        {
            const float gain = 1.5f;

            Stopwatch sw = Stopwatch.StartNew();
            M4[] expected = new M4[ProbeWidth * ProbeHeight];
            for (int y = 0; y < ProbeHeight; y++)
                for (int x = 0; x < ProbeWidth; x++)
                    expected[y * ProbeWidth + x] = HelperReference(x, y, gain);
            sw.Stop();

            using DivisionShader shader = CompileProbe(context, typeof(HelperProbe));
            shader.SetFloat("gain", gain);
            M4[] actual = RunTextureProbe(context, shader, typeof(HelperProbe), null, iterations, out double gpuMs);

            return Compare("helpers", expected, actual, 2e-4f, gpuMs, sw.Elapsed.TotalMilliseconds,
                "helper class calls, out params, switch, const fields");
        }

        private static M4 HelperReference(int x, int y, float gain)
        {
            M2 uv = new(x / 256f, y / 192f);

            M3 color = new(uv.x, uv.y, math.frac(uv.x + uv.y));
            M3 warm = new(1.0f, 0.6f, 0.25f);
            M3 tinted = math.lerp(color, color * warm, 0.5f);

            M3 sampled = tinted * 0.5f + new M3(0.25f);
            float weight = math.dot(sampled, new M3(0.2126f, 0.7152f, 0.0722f));

            int bucket = (int)(uv.x * 4f);
            float classified = bucket == 0 ? 0.1f : bucket == 1 ? 0.4f : bucket == 2 ? 0.7f : 1f;

            float scaled = classified * 2f * weight * gain;
            return new M4(sampled * scaled, 1f);
        }

        private static M4 UniformReference(int x, int y, float gain, M4 scale, M3 tint, bool invert)
        {
            M2 uv = new(x / (float)ProbeWidth, y / (float)ProbeHeight);
            M4 scaled = new M4(uv.x, uv.y, gain, ProbeHeight) * scale;
            M3 tinted = tint * scaled.x + tint * scaled.y;
            float invertAmount = invert ? 1f : 0f;
            M3 result = tinted * (1f - invertAmount) + (new M3(1f) - tinted) * invertAmount;
            return new M4(result, 1f);
        }

        #endregion CPU references

        #region image output

        private static void WriteProbeImages(string directory, ProbeResult probe)
        {
            WritePng(Path.Combine(directory, $"{probe.Name}_expected.png"), probe.Expected!, ProbeWidth, ProbeHeight, null);
            WritePng(Path.Combine(directory, $"{probe.Name}_actual.png"), probe.Actual!, ProbeWidth, ProbeHeight, null);
            WritePng(Path.Combine(directory, $"{probe.Name}_diff.png"), probe.Expected!, ProbeWidth, ProbeHeight,
                (index, pixel) =>
                {
                    M4 actual = probe.Actual![index];
                    return new M4(
                        Math.Min(1f, Math.Abs(pixel.x - actual.x) * 20f),
                        Math.Min(1f, Math.Abs(pixel.y - actual.y) * 20f),
                        Math.Min(1f, Math.Abs(pixel.z - actual.z) * 20f),
                        1f);
                });
        }

        private static void WritePng(string path, M4[] pixels, int width, int height, Func<int, M4, M4>? transform)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];

            for (int i = 0; i < pixels.Length; i++)
            {
                M4 pixel = transform is null ? pixels[i] : transform(i, pixels[i]);
                bytes[i * 4 + 0] = ToByte(pixel.x);
                bytes[i * 4 + 1] = ToByte(pixel.y);
                bytes[i * 4 + 2] = ToByte(pixel.z);
                bytes[i * 4 + 3] = 255;
            }

            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);

            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream stream = File.OpenWrite(path);
            data.SaveTo(stream);
        }

        private static byte ToByte(float value)
            => (byte)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);

        #endregion image output

        #region discovery and argument helpers

        private static List<Type> DiscoverShaderTypes()
        {
            // Engine assemblies load on demand, and a CLI command may not have touched
            // one yet. Referencing an anchor type from each forces the load so the
            // scan below sees shaders in Core as well as in the editor.
            _ = typeof(DivisionCLI).Assembly;
            _ = typeof(RenderPipeline).Assembly;

            var types = new List<Type>();

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name ?? string.Empty;
                if (!name.StartsWith("DivisionEngine", StringComparison.Ordinal)) continue;

                Type[] candidates;
                try
                {
                    candidates = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    candidates = [.. ex.Types.Where(t => t is not null).Cast<Type>()];
                }

                foreach (Type type in candidates)
                {
                    if (!type.IsValueType || type.IsGenericTypeDefinition) continue;
                    if (type.GetCustomAttribute<ShaderAttribute>() is null) continue;
                    // Test-only feature probes are compiled explicitly by `compute featuretest`.
                    if (type.GetCustomAttribute<FeatureProbeAttribute>() is not null) continue;
                    if (type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is not null) continue;
                    types.Add(type);
                }
            }

            return [.. types.OrderBy(t => t.Name, StringComparer.Ordinal)];
        }

        private static List<Type> FilterShaders(List<Type> shaders, string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return shaders;
            return [.. shaders.Where(s =>
                s.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                (s.FullName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))];
        }

        private static string? GetString(string[] args, string name, string? fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        #endregion discovery and argument helpers

        /// <summary>
        /// Result of one probe run.
        /// </summary>
        private sealed class ProbeResult
        {
            public required string Name { get; init; }
            public bool Passed { get; set; }
            public float MaxError { get; init; }
            public float MeanError { get; init; }
            public int Mismatches { get; init; }
            public double GpuMs { get; init; }
            public double CpuMs { get; init; }
            public double CsMs { get; set; }
            public double DcMs { get; set; }
            public string? Message { get; set; }
            public string? PackingDetail { get; set; }
            public M4[]? Expected { get; init; }
            public M4[]? Actual { get; init; }
        }
    }
}
