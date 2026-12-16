// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Storage;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Shaders.Compiler.Direct3D;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.Direct3D;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces;
using Stride.Shaders.Spirv.Tools;
using Encoding = System.Text.Encoding;
using LoggerResult = Stride.Core.Diagnostics.LoggerResult;

namespace Stride.Shaders.Compiler
{
    /// <summary>
    /// An <see cref="IEffectCompiler"/> which will compile effect into multiple shader code, and compile them with a <see cref="IShaderCompiler"/>.
    /// </summary>
    public partial class EffectCompiler : EffectCompilerBase
    {
        private bool d3dCompilerLoaded = false;
        private static readonly Object WriterLock = new Object();
#if STRIDE_PLATFORM_DESKTOP
        private static readonly Logger Log = GlobalLogger.GetLogger(EffectCompileLog.EffectCompilerModule);
        private static bool debugFileWriteFailed;
#endif

        private FileShaderLoader? shaderLoader;

        private readonly object shaderMixinParserLock = new object();

        private readonly HlslBackendCache hlslBackendCache = new();

        public List<string> SourceDirectories { get; private set; }

        public Dictionary<string, string> UrlToFilePath { get; private set; }

        public override IVirtualFileProvider FileProvider { get; set; }
        public bool UseFileSystem { get; set; }

        /// <summary>
        /// When true, runs spirv-val on the SPIR-V bytecode after MergeSDSL.
        /// Validation errors block the compile via <c>log.Error</c>.
        /// Default: on in Debug builds, off in Release.
        /// </summary>
        public bool ValidateSpirv { get; set; }
#if DEBUG
            = true;
#endif

        /// <summary>
        /// Whether a successful compile writes its debug files (SPIR-V, the HLSL of each stage, _meta.txt) to the application cache.
        /// </summary>
        /// <remarks>
        /// A compile with errors always writes its files. Default: true when the STRIDE_SHADER_DEBUG_FILES environment variable is
        /// 1 or true, else the "Stride.Shaders.WriteDebugFiles" feature switch, or true when it is not set.
        /// </remarks>
        public bool WriteDebugFiles { get; set; } = DefaultWriteDebugFiles();

        // The variable is the user's choice at run time, so it wins over a switch set to false at build time.
        private static bool DefaultWriteDebugFiles()
        {
            var variable = Environment.GetEnvironmentVariable("STRIDE_SHADER_DEBUG_FILES");
            if (variable == "1" || string.Equals(variable, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            return !AppContext.TryGetSwitch("Stride.Shaders.WriteDebugFiles", out var enabled) || enabled;
        }

        public EffectCompiler(IVirtualFileProvider fileProvider)
        {
            FileProvider = fileProvider;
            if (Platform.IsWindowsDesktop && !d3dCompilerLoaded)
            {
                NativeLibraryHelper.PreloadLibrary("d3dcompiler_47", typeof(EffectCompiler));
                d3dCompilerLoaded = true;
            }
            SourceDirectories = new List<string>();
            UrlToFilePath = new Dictionary<string, string>();
        }

        public override ObjectId GetShaderSourceHash(string type)
        {
            return GetFileShaderLoader().SourceManager.GetShaderSourceHash(type);
        }

        /// <summary>
        /// Remove cached files for modified shaders
        /// </summary>
        /// <param name="modifiedShaders"></param>
        public override void ResetCache(HashSet<string> modifiedShaders)
        {
            GetFileShaderLoader().SourceManager.DeleteObsoleteCache(modifiedShaders);
            // The back-end cache is never out of date, but what the old shaders gave is not used again
            hlslBackendCache.Clear();
        }

        protected override string? GetInMemoryShaderSource(string className)
            => GetFileShaderLoader().SourceManager.TryGetAddedShaderSource(className, out var sourceCode) ? sourceCode : null;

        public FileShaderLoader GetFileShaderLoader()
        {
            lock (shaderMixinParserLock)
            {
                if (shaderLoader == null)
                {
                    shaderLoader = new FileShaderLoader(FileProvider);
                    shaderLoader.SourceManager.LookupDirectoryList.AddRange(SourceDirectories); // TODO: temp
                    shaderLoader.SourceManager.UseFileSystem = UseFileSystem;
                    shaderLoader.SourceManager.UrlToFilePath = UrlToFilePath; // TODO: temp
                }

                return shaderLoader;
            }
        }

        /// <summary>
        /// Checks whether this machine can compile effects for <paramref name="platform"/>.
        /// </summary>
        /// <param name="platform">The graphics platform to compile for.</param>
        /// <param name="reason">Why it can't, or <c>null</c> when it can.</param>
        /// <returns><c>true</c> when effects can be compiled for <paramref name="platform"/> here.</returns>
        public static bool CanCompile(GraphicsPlatform platform, [NotNullWhen(false)] out string? reason)
        {
            reason = platform switch
            {
                GraphicsPlatform.Vulkan => null,
#if STRIDE_PLATFORM_DESKTOP
                GraphicsPlatform.Direct3D11 or GraphicsPlatform.Direct3D12 when OperatingSystem.IsWindows() => null,
#endif
                GraphicsPlatform.Direct3D11 => "Direct3D11 effects are compiled with FXC (d3dcompiler_47), which runs on Windows only.",
                GraphicsPlatform.Direct3D12 => "Direct3D12 effects are compiled with spirv_to_dxil, which ships for Windows only.",
                GraphicsPlatform.Null => "The Null graphics API runs no shaders, so it has no effects to compile.",
                _ => $"The effect compiler has no back end for {platform}.",
            };
            return reason is null;
        }

        /// <summary>
        /// Adds the graphics API and profile macros that every effect is compiled with.
        /// </summary>
        public static void AddPlatformMacros(ShaderMixinSource shaderMixinSource, EffectCompilerParameters effectParameters)
        {
            // Generate platform-specific macros
            switch (effectParameters.Platform)
            {
                case GraphicsPlatform.Direct3D11:
                    shaderMixinSource.AddMacro("STRIDE_GRAPHICS_API_DIRECT3D", 1);
                    shaderMixinSource.AddMacro("STRIDE_GRAPHICS_API_DIRECT3D11", 1);
                    break;
                case GraphicsPlatform.Direct3D12:
                    shaderMixinSource.AddMacro("STRIDE_GRAPHICS_API_DIRECT3D", 1);
                    shaderMixinSource.AddMacro("STRIDE_GRAPHICS_API_DIRECT3D12", 1);
                    break;
                case GraphicsPlatform.Vulkan:
                    shaderMixinSource.AddMacro("STRIDE_GRAPHICS_API_VULKAN", 1);
                    break;
                default:
                    throw new NotSupportedException();
            }

            // Generate profile-specific macros
            shaderMixinSource.AddMacro("STRIDE_GRAPHICS_PROFILE", (int)effectParameters.Profile);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_9_1", (int)GraphicsProfile.Level_9_1);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_9_2", (int)GraphicsProfile.Level_9_2);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_9_3", (int)GraphicsProfile.Level_9_3);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_10_0", (int)GraphicsProfile.Level_10_0);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_10_1", (int)GraphicsProfile.Level_10_1);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_11_0", (int)GraphicsProfile.Level_11_0);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_11_1", (int)GraphicsProfile.Level_11_1);
            shaderMixinSource.AddMacro("GRAPHICS_PROFILE_LEVEL_11_2", (int)GraphicsProfile.Level_11_2);

            // In .sdsl, class has been renamed to shader to avoid ambiguities with HLSL
            shaderMixinSource.AddMacro("class", "shader");
        }

        /// <summary>
        /// The <see cref="ShaderMixer.Options"/> effects are compiled with for <paramref name="platform"/>.
        /// </summary>
        /// <param name="platform">The graphics platform the SPIR-V is compiled for.</param>
        /// <returns>The register scheme and buffer layout that platform's backend needs.</returns>
        public static ShaderMixer.Options GetMixerOptions(GraphicsPlatform platform) => new(
            // D3D12 also goes through SPIR-V (then DXIL via mesa), so it needs the unified
            // binding scheme — only D3D11/FXC consumes the per-class b#/t#/u#/s# bank style.
            ResourcesRegisterSeparate: platform is GraphicsPlatform.Direct3D11,
            StripGoogleUserType: platform is GraphicsPlatform.Vulkan,
            // Vulkan and D3D12 (spirv_to_dxil) read the SPIR-V layout; D3D11 packs the HLSL like Direct3D already
            Direct3DStructuredBufferLayout: platform is GraphicsPlatform.Vulkan or GraphicsPlatform.Direct3D12,
            // The other APIs read the offsets of the SPIR-V
            CBufferStructPadding: platform is GraphicsPlatform.Direct3D11);

        public override TaskOrResult<EffectBytecodeCompilerResult> Compile(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters, CompilerParameters compilerParameters, ObjectId mixinObjectId)
        {
            var log = new EffectCompileLog(EffectCompileLog.EffectCompilerModule);
            if (!CanCompile(effectParameters.Platform, out var unsupportedReason))
            {
                log.Error(unsupportedReason);
                return new EffectBytecodeCompilerResult(null, log);
            }

            // Load D3D compiler dll
            // Note: No lock, it's probably fine if it gets called from multiple threads at the same time.
            if (Platform.IsWindowsDesktop && !d3dCompilerLoaded)
            {
                NativeLibraryHelper.PreloadLibrary("d3dcompiler_47", typeof(EffectCompiler));
                d3dCompilerLoaded = true;
            }

            var shaderMixinSource = mixinTree;
            var fullEffectName = mixinTree.Name;

            // Make a copy of shaderMixinSource. Use deep clone since shaderMixinSource can be altered during compilation (e.g. macros)
            var shaderMixinSourceCopy = new ShaderMixinSource();
            shaderMixinSourceCopy.DeepCloneFrom(shaderMixinSource);
            shaderMixinSource = shaderMixinSourceCopy;

            AddPlatformMacros(shaderMixinSource, effectParameters);

            var shaderMixer = new ShaderMixer(GetFileShaderLoader());
            if (!shaderMixer.MergeSDSL(shaderMixinSource, GetMixerOptions(effectParameters.Platform), log, out var spirvBytecode, out var effectReflection, out var usedHashSources, out var entryPoints))
                return new EffectBytecodeCompilerResult(null, log);

            // Optional SPIR-V validation (requires spirv-val from Vulkan SDK)
            if (ValidateSpirv && spirvBytecode is { Length: > 0 })
            {
                var validationResult = Spirv.Tools.Spv.ValidateBinary(spirvBytecode, targetVulkan: effectParameters.Platform is GraphicsPlatform.Vulkan);
                if (!validationResult.IsValid)
                    log.Error($"SPIR-V validation failed for effect {fullEffectName} (id: {mixinObjectId}): {validationResult.Output}");
            }

#if STRIDE_PLATFORM_DESKTOP
            var effectUrl = EffectCompilerCache.GetEffectCacheDirectory(fullEffectName);
#endif

            if (log.HasErrors)
            {
#if STRIDE_PLATFORM_DESKTOP
                if (spirvBytecode is { Length: > 0 })
                    lock (WriterLock)
                        WriteSpvDebugFiles(effectUrl, mixinObjectId.ToString(), spirvBytecode.ToArray(), disassemble: true);
#endif
                return new EffectBytecodeCompilerResult(null, log);
            }

            // Select the correct backend compiler. D3D11 is the only platform that needs
            // SPIRV→HLSL via SPIRV-Cross today; Vulkan/D3D12 consume SPIR-V directly.
            IShaderCompiler? compiler;
            bool useSpirvCrossToHlsl = false;
            switch (effectParameters.Platform)
            {
#if STRIDE_PLATFORM_DESKTOP
                case GraphicsPlatform.Direct3D11:
                    compiler = new Direct3D.ShaderCompiler(hlslBackendCache);
                    useSpirvCrossToHlsl = true;
                    break;
#endif
                case GraphicsPlatform.Vulkan:
                case GraphicsPlatform.Direct3D12:
                    compiler = null;
                    break;
                default:
                    throw new NotSupportedException();
            }

            var shaderStageBytecodes = new List<ShaderBytecode>();

#if STRIDE_PLATFORM_DESKTOP
            var stageStringBuilder = new StringBuilder();
            var stageHlslSources = new List<(string Suffix, string Code)>();
#endif

            var bytecode = new EffectBytecode { Reflection = effectReflection, HashSources = usedHashSources };
#if STRIDE_PLATFORM_DESKTOP
            var spirvBytecodeForDebug = spirvBytecode.ToArray();
#endif

            // A backend that can't compile the module has logged why: keep the module for whoever reads it
            EffectBytecodeCompilerResult BackendFailed()
            {
#if STRIDE_PLATFORM_DESKTOP
                lock (WriterLock)
                    WriteSpvDebugFiles(effectUrl, mixinObjectId.ToString(), spirvBytecodeForDebug, disassemble: true);
#endif
                return new EffectBytecodeCompilerResult(null, log);
            }

            try
            {
                if (useSpirvCrossToHlsl)
                {
                    // Effects with other parameters often give the same SPIR-V
                    var spirvId = ObjectId.FromBytes(spirvBytecode);
                    if (!hlslBackendCache.HlslStages.TryGetValue(spirvId, out var hlslStages))
                    {
                        // Legalize for SPIRV-Cross HLSL emission: const folding, DCE,
                        // SSA promotion, inlining. Avoids SPIRV-Cross emitting
                        // `if (true)` dead code from generic-template constants and
                        // FXC's 'argument pulled into unrelated predicate' on
                        // Prepare/Compute helpers over a static stream struct.
                        uint[] legalizedSpirv;
                        try
                        {
                            legalizedSpirv = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(spirvBytecode));
                        }
                        catch (InvalidOperationException legalizeException)
                        {
                            // The message has what the validator found, under the rules the legalization uses
                            log.Error($"SPIR-V for effect {fullEffectName} (id: {mixinObjectId}) cannot be legalized for HLSL: {legalizeException.Message}", legalizeException);
                            return BackendFailed();
                        }
                        hlslStages = TranslateToHlsl(legalizedSpirv);
                        hlslBackendCache.HlslStages.TryAdd(spirvId, hlslStages);
                    }

                    // TODO: We could compile stages in different threads to improve compiler throughput?
                    foreach (var (shaderStage, entryPointName, code) in hlslStages)
                    {
#if STRIDE_PLATFORM_DESKTOP
                        var stageSuffix = shaderStage switch
                        {
                            ShaderStage.Vertex => "vs",
                            ShaderStage.Hull => "hs",
                            ShaderStage.Domain => "ds",
                            ShaderStage.Geometry => "gs",
                            ShaderStage.Pixel => "ps",
                            ShaderStage.Compute => "cs",
                            _ => throw new NotSupportedException($"Unsupported shader stage: {shaderStage}"),
                        };
                        stageHlslSources.Add((stageSuffix, code));
                        // The name FXC gives the HLSL in its messages: the effect and the stage, and that SPIRV-Cross wrote it
                        string? stageFilename = $"{fullEffectName}_{stageSuffix}.spirv-cross.hlsl";
#else
                        string? stageFilename = null;
#endif
                        var result = compiler!.Compile(code, entryPointName, shaderStage, effectParameters, bytecode.Reflection, stageFilename);
                        result.CopyTo(log);

                        if (result.HasErrors)
                        {
                            continue;
                        }

                        // Guard against a silent null bytecode (actionable message instead of NRE below).
                        if (result.Bytecode is null)
                        {
                            log.Error($"Shader compilation for stage {shaderStage} (entry '{entryPointName}') produced no bytecode and no error.");
                            continue;
                        }

                        // -------------------------------------------------------
                        // Append bytecode id to shader log
#if STRIDE_PLATFORM_DESKTOP
                        stageStringBuilder.AppendLine($"@G    {shaderStage} => {result.Bytecode!.Id}");
                        if (result.DisassembleText != null)
                        {
                            stageStringBuilder.Append(result.DisassembleText);
                        }
#endif
                        // -------------------------------------------------------

                        shaderStageBytecodes.Add(result.Bytecode);
                    }
                }
                // TODO: Move that code inside ShaderCompiler (need a new interface for processing SPIR-V)
                else if (effectParameters.Platform == GraphicsPlatform.Direct3D12)
                {
#if STRIDE_PLATFORM_DESKTOP
                    if (OperatingSystem.IsWindows())
                    {
                        // Check API
                        Spv2DXIL.spirv_to_dxil_get_version();
                        if (CompileDxilPipeline(spirvBytecode, entryPoints, shaderStageBytecodes) is { } dxilError)
                        {
                            log.Error($"spirv_to_dxil can't compile effect {fullEffectName} (id: {mixinObjectId}) for Direct3D 12: {dxilError}");
                            return BackendFailed();
                        }
                    }
                    else
#endif
                    {
                        throw new NotImplementedException("D3D12 shader compilation is not supported on this platform");
                    }
                }
                else
                {
                    // Without debug info, no source path or source text: the same sources give the same bytes on every machine
                    var spirvBytecodeArray = effectParameters.Debug ? spirvBytecode.ToArray() : StripDebugInstructions(spirvBytecode);
                    var spirvBytecodeId = ObjectId.FromBytes(spirvBytecodeArray);
                    foreach (var entryPoint in entryPoints)
                    {
                        var entryPointName = new byte[Encoding.UTF8.GetByteCount(entryPoint.Name) + 1];
                        entryPointName[^1] = 0;
                        Encoding.UTF8.GetBytes(entryPoint.Name.AsSpan(), entryPointName);

                        shaderStageBytecodes.Add(new ShaderBytecode
                        {
                            Stage = entryPoint.Stage,
                            Data = spirvBytecodeArray,
                            Id = spirvBytecodeId,
                            EntryPoint = entryPointName,
                        });
                    }
                }
            }
            catch (Exception)
            {
#if STRIDE_PLATFORM_DESKTOP
                lock (WriterLock)
                    WriteSpvDebugFiles(effectUrl, mixinObjectId.ToString(), spirvBytecodeForDebug, disassemble: true);
#endif
                throw;
            }

            bytecode.Stages = shaderStageBytecodes.ToArray();

            // -------------------------------------------------------
            // Write debug files using output hash (content-addressed, shared across inputs with same output)
#if STRIDE_PLATFORM_DESKTOP
            if (WriteDebugFiles || log.HasErrors)
            {
                var outputHash = bytecode.ComputeId();
                var shaderBaseUrl = $"{effectUrl}/{outputHash}";
                lock (WriterLock) // protect write in case the same shader is created twice
                {
                    // Note: we used input hash in previous case because bytecode was not valid, but when available we prefer bytecode hash
                    WriteSpvDebugFiles(effectUrl, outputHash.ToString(), spirvBytecodeForDebug, disassemble: false);

                    // Write per-stage HLSL
                    foreach (var (suffix, hlslCode) in stageHlslSources)
                    {
                        var stageUrl = $"{shaderBaseUrl}_{suffix}.hlsl";
                        if (!VirtualFileSystem.ApplicationCache.FileExists(stageUrl))
                            WriteText(stageUrl, hlslCode);
                    }

                    if (!VirtualFileSystem.ApplicationCache.FileExists(shaderBaseUrl + "_meta.txt"))
                    {
                        var builder = new StringBuilder();
                        builder.AppendLine("/**************************");
                        builder.AppendLine("***** Compiler Parameters *****");
                        builder.AppendLine("***************************");
                        builder.AppendLine($"@P EffectName: {fullEffectName ?? "(none)"}");
                        builder.Append(compilerParameters?.ToStringPermutationsDetailed());
                        builder.AppendLine("***************************");
                        builder.AppendLine("****   Shader Source   ****");
                        builder.AppendLine("***************************");
                        builder.AppendLine("// ShaderSource in C# that generated this EffectBytecode. You can copy-psate it to reproduce it easily in a unit test.");
                        builder.AppendLine("// Note: Other slightly different ShaderSource inputs might produce the same EffectBytecode, only first one is saved here.");
                        builder.Append("var shaderSource = ");
                        builder.AppendLine(mixinTree.ToCode());
                        builder.AppendLine("***************************");


                        if (bytecode.Reflection.ConstantBuffers.Any())
                        {
                            builder.AppendLine("****  ConstantBuffers  ****");
                            builder.AppendLine("***************************");
                            foreach (var cBuffer in bytecode.Reflection.ConstantBuffers)
                            {
                                builder.AppendLine($"cbuffer {cBuffer.Name} [Size: {cBuffer.Size}]");
                                foreach (var parameter in cBuffer.Members)
                                {
                                    builder.AppendLine($"@C    {parameter.RawName} => {parameter.KeyInfo.KeyName} [LogicalGroup: {parameter.LogicalGroup ?? "(none)"}]");
                                }
                            }
                            builder.AppendLine("***************************");
                        }

                        if (bytecode.Reflection.ResourceBindings.Count > 0)
                        {
                            builder.AppendLine("******** Resources ********");
                            builder.AppendLine("***************************");

                            // Build sampler state lookup from ResourceGroups entries
                            var samplerStateByRawName = new Dictionary<string, Graphics.SamplerStateDescription>();
                            foreach (var group in bytecode.Reflection.ResourceGroups)
                                foreach (var entry in group.Entries)
                                    if (entry.SamplerStateDescription.HasValue)
                                        samplerStateByRawName[entry.RawName] = entry.SamplerStateDescription.Value;

                            // Aggregate stages per resource (keyed by RawName) so we can show a bitfield instead of duplicates
                            var stagesByRawName = new Dictionary<string, (EffectResourceBindingDescription Binding, List<ShaderStage> Stages)>();
                            foreach (var resource in bytecode.Reflection.ResourceBindings)
                            {
                                if (resource.Stage == ShaderStage.None)
                                    continue; // metadata-only entry, will be merged via KeyName
                                if (!stagesByRawName.TryGetValue(resource.RawName, out var entry))
                                    stagesByRawName[resource.RawName] = (resource, new List<ShaderStage> { resource.Stage });
                                else
                                    entry.Stages.Add(resource.Stage);
                            }
                            // For resources that only have Stage:None (no per-stage entry), include them too
                            foreach (var resource in bytecode.Reflection.ResourceBindings)
                            {
                                if (resource.Stage == ShaderStage.None && !stagesByRawName.ContainsKey(resource.RawName))
                                    stagesByRawName[resource.RawName] = (resource, new List<ShaderStage>());
                            }

                            // Build cbuffer lookup by name
                            var cbuffersByName = new Dictionary<string, EffectConstantBufferDescription>();
                            foreach (var cb in bytecode.Reflection.ConstantBuffers)
                                cbuffersByName[cb.Name] = cb;

                            // Group by ResourceGroup, then LogicalGroup
                            var byResourceGroup = new Dictionary<string, List<(EffectResourceBindingDescription Binding, string StageStr)>>();
                            foreach (var (rawName, (binding, stages)) in stagesByRawName)
                            {
                                var rgKey = binding.ResourceGroup ?? "";
                                if (!byResourceGroup.TryGetValue(rgKey, out var list))
                                    byResourceGroup[rgKey] = list = new();
                                var stageStr = stages.Count > 0 ? string.Join("|", stages.Select(s => s switch { ShaderStage.Vertex => "VS", ShaderStage.Hull => "HS", ShaderStage.Domain => "DS", ShaderStage.Geometry => "GS", ShaderStage.Pixel => "PS", ShaderStage.Compute => "CS", _ => s.ToString() })) : "None";
                                list.Add((binding, stageStr));
                            }

                            foreach (var (resourceGroup, resources) in byResourceGroup)
                            {
                                builder.AppendLine($"ResourceGroup: {(string.IsNullOrEmpty(resourceGroup) ? "(Default)" : resourceGroup)}");

                                // Group by LogicalGroup
                                var byLogicalGroup = new Dictionary<string, List<(EffectResourceBindingDescription Binding, string StageStr)>>();
                                foreach (var r in resources)
                                {
                                    var lgKey = r.Binding.LogicalGroup ?? "";
                                    if (!byLogicalGroup.TryGetValue(lgKey, out var list))
                                        byLogicalGroup[lgKey] = list = new();
                                    list.Add(r);
                                }

                                foreach (var (logicalGroup, lgResources) in byLogicalGroup)
                                {
                                    builder.AppendLine($"  LogicalGroup: {(string.IsNullOrEmpty(logicalGroup) ? "(Default)" : logicalGroup)}");

                                    foreach (var (binding, stageStr) in lgResources)
                                    {
                                        if (binding.Class == EffectParameterClass.ConstantBuffer && cbuffersByName.TryGetValue(binding.RawName, out var cb))
                                        {
                                            // Find members belonging to this logical group and compute offset/size range
                                            var lgMembers = new List<EffectValueDescription>();
                                            foreach (var m in cb.Members)
                                            {
                                                var memberLg = m.LogicalGroup ?? "";
                                                if (memberLg == logicalGroup)
                                                    lgMembers.Add(m);
                                            }
                                            if (lgMembers.Count > 0)
                                            {
                                                var minOffset = lgMembers.Min(m => m.Offset);
                                                var maxEnd = lgMembers.Max(m => m.Offset + m.Size);
                                                builder.AppendLine($"    cbuffer {cb.Name} [slot: {binding.SlotStart}-{binding.SlotStart + binding.SlotCount - 1}, offset: {minOffset}, size: {maxEnd - minOffset}, stage: {stageStr}]");
                                                foreach (var m in lgMembers)
                                                    builder.AppendLine($"      {m.RawName} => {m.KeyInfo.KeyName} (offset: {m.Offset}, size: {m.Size})");
                                            }
                                            else
                                            {
                                                builder.AppendLine($"    cbuffer {cb.Name} [slot: {binding.SlotStart}-{binding.SlotStart + binding.SlotCount - 1}, stage: {stageStr}]");
                                            }
                                        }
                                        else
                                        {
                                            // Texture, sampler, buffer, etc.
                                            var slotPrefix = binding.Class switch
                                            {
                                                EffectParameterClass.ShaderResourceView => "t",
                                                EffectParameterClass.UnorderedAccessView => "u",
                                                EffectParameterClass.Sampler => "s",
                                                _ => $"slot {binding.SlotStart}"
                                            };
                                            var slotStr = slotPrefix is "t" or "u" or "s" ? $"{slotPrefix}{binding.SlotStart}" : slotPrefix;
                                            var samplerInfo = binding.Class == EffectParameterClass.Sampler && samplerStateByRawName.TryGetValue(binding.RawName, out var sd)
                                                ? $" {{Filter={sd.Filter}, Compare={sd.CompareFunction}}}"
                                                : binding.Class == EffectParameterClass.Sampler ? " {NO SAMPLER STATE}" : "";
                                            builder.AppendLine($"    {binding.RawName} => {binding.KeyInfo.KeyName} [{slotStr}, stage: {stageStr}]{samplerInfo}");
                                        }
                                    }
                                }
                            }
                            builder.AppendLine("****************************");
                        }

                        if (bytecode.HashSources.Count > 0)
                        {
                            builder.AppendLine("*****     Sources     *****");
                            builder.AppendLine("***************************");
                            foreach (var hashSource in bytecode.HashSources)
                            {
                                builder.AppendLine($"@S    {hashSource.Key} => {hashSource.Value}");
                            }
                            builder.AppendLine("***************************");
                        }

                        if (bytecode.Stages.Length > 0)
                        {
                            builder.AppendLine("*****     Stages      *****");
                            builder.AppendLine("***************************");
                            builder.Append(stageStringBuilder);
                            builder.AppendLine("***************************");
                        }
                        builder.AppendLine("*************************/");

                        WriteText(shaderBaseUrl + "_meta.txt", builder.ToString());
                    }
                }
            }
#endif

            return new EffectBytecodeCompilerResult(bytecode, log);
        }

        private static HlslStage[] TranslateToHlsl(uint[] legalizedSpirv)
        {
            var translator = new SpirvTranslator(legalizedSpirv.AsMemory());
            var stages = new List<HlslStage>();
            foreach (var entryPoint in translator.GetEntryPoints())
            {
                var code = translator.Translate(Backend.Hlsl, entryPoint);
                var shaderStage = entryPoint.ExecutionModel switch
                {
                    ExecutionModel.Vertex => ShaderStage.Vertex,
                    ExecutionModel.TessellationControl => ShaderStage.Hull,
                    ExecutionModel.TessellationEvaluation => ShaderStage.Domain,
                    ExecutionModel.Geometry => ShaderStage.Geometry,
                    ExecutionModel.Fragment => ShaderStage.Pixel,
                    ExecutionModel.GLCompute => ShaderStage.Compute,
                    _ => throw new NotSupportedException($"Unsupported execution model: {entryPoint.ExecutionModel}"),
                };
                stages.Add(new HlslStage(shaderStage, entryPoint.TranslatedName, code));

                // When this is a compute shader, there is no need to scan other stages
                if (shaderStage == ShaderStage.Compute)
                    break;
            }
            return stages.ToArray();
        }

#if STRIDE_PLATFORM_DESKTOP
        /// <summary>
        /// Compile SPIR-V to DXIL for all stages in a single linked call. Needed so spirv_to_dxil
        /// can match PS inputs to VS outputs correctly when some varyings are unused.
        /// </summary>
        /// <returns>Null on success, otherwise what spirv_to_dxil logged about the failure.</returns>
        private static unsafe string? CompileDxilPipeline(ReadOnlySpan<byte> spirvBytecode, List<InterfaceProcessor.EntryPointInfo> entryPoints, List<ShaderBytecode> shaderStageBytecodes)
        {
            var runtimeConf = new RuntimeConf
            {
                // Mesa-injected CBVs for sysvals/push-constants. Both go in a high register space
                // so they can't collide with Stride's resources (which all live in space 0).
                runtime_data_cbv = { base_shader_register = 0, register_space = 31 },
                push_constant_cbv = { base_shader_register = 1, register_space = 31 },
                yzflip_mode = FlipMode.YZFlipNone,
                // SM 6.2 minimum so mesa can lower native 16-bit types (Float16/Int16) when a
                // shader uses `half`. Mesa only ramps individual shaders up to 6.2 on demand.
                shader_model_max = dxil_shader_model.SHADER_MODEL_6_2,
            };
            _spvLogSink?.Clear();
            var logger = new DXILSpirvLogger { log = &SpvLogCallback };

            // Allocate native buffers for entry point names (UTF-8 null-terminated)
            var entryPointNameBuffers = new byte[entryPoints.Count][];
            for (int i = 0; i < entryPoints.Count; i++)
            {
                var name = entryPoints[i].Name;
                var bytes = new byte[Encoding.UTF8.GetByteCount(name) + 1];
                Encoding.UTF8.GetBytes(name, bytes);
                entryPointNameBuffers[i] = bytes;
            }

            var stages = stackalloc SpirvStageInput[entryPoints.Count];
            var outputs = stackalloc DXILSpirvObject[entryPoints.Count];

            fixed (byte* shaderData = spirvBytecode)
            {
                // Pin entry point name buffers
                var nameHandles = new System.Runtime.InteropServices.GCHandle[entryPoints.Count];
                try
                {
                    for (int i = 0; i < entryPoints.Count; i++)
                    {
                        nameHandles[i] = System.Runtime.InteropServices.GCHandle.Alloc(entryPointNameBuffers[i], System.Runtime.InteropServices.GCHandleType.Pinned);
                        stages[i] = new SpirvStageInput
                        {
                            words = (uint*)shaderData,
                            word_count = spirvBytecode.Length / 4,
                            stage = entryPoints[i].Stage switch
                            {
                                ShaderStage.Vertex => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_VERTEX,
                                ShaderStage.Hull => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_TESS_CTRL,
                                ShaderStage.Domain => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_TESS_EVAL,
                                ShaderStage.Geometry => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_GEOMETRY,
                                ShaderStage.Pixel => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_FRAGMENT,
                                ShaderStage.Compute => Compilers.Direct3D.ShaderStage.DXIL_SPIRV_SHADER_COMPUTE,
                                _ => throw new NotSupportedException($"Unsupported shader stage: {entryPoints[i].Stage}"),
                            },
                            entry_point_name = (byte*)nameHandles[i].AddrOfPinnedObject(),
                        };
                    }

                    if (!Spv2DXIL.spirv_to_dxil_pipeline(stages, entryPoints.Count, ValidatorVersion.DXIL_VALIDATOR_1_4, ref runtimeConf, ref logger, outputs))
                        return _spvLogSink is { Length: > 0 } sb ? sb.ToString().TrimEnd() : "(no diagnostics from spirv_to_dxil)";

                    for (int i = 0; i < entryPoints.Count; i++)
                    {
                        var dxil = outputs[i];
                        Span<byte> dxilSpan = new(dxil.buffer, (int)dxil.size);
                        fixed (byte* dxilSpanPtr = dxilSpan)
                            DxilHash.ComputeHashRetail(&dxilSpanPtr[20], (uint)(dxilSpan.Length - 20), &dxilSpanPtr[4]);
                        shaderStageBytecodes.Add(new ShaderBytecode(entryPoints[i].Stage, ObjectId.FromBytes(dxilSpan), dxilSpan.ToArray()));
                    }
                }
                finally
                {
                    for (int i = 0; i < entryPoints.Count; i++)
                    {
                        if (nameHandles[i].IsAllocated) nameHandles[i].Free();
                        // Allocated by mesa (also for the stages done before a failure): copied above, freed here
                        if (outputs[i].buffer != null) Spv2DXIL.spirv_to_dxil_free(ref outputs[i]);
                    }
                }
            }
            return null;
        }

        // Thread-local sink for messages mesa logs through DXILSpirvLogger.log during a single
        // CompileDxilPipeline call. Returned as the error on failure.
        [ThreadStatic] private static StringBuilder _spvLogSink;

        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static unsafe void SpvLogCallback(void* priv, byte* message)
        {
            if (message is null)
                return;
            var sink = _spvLogSink ??= new StringBuilder();
            int len = 0;
            while (message[len] != 0) len++;
            sink.AppendLine(Encoding.UTF8.GetString(message, len));
        }

        /// <summary>
        /// Writes the .spv file, and its disassembly (.spvdis) when <paramref name="disassemble"/> is set. Caller must hold WriterLock.
        /// </summary>
        private static void WriteSpvDebugFiles(string effectUrl, string hashName, byte[] spirvBytecode, bool disassemble)
        {
            var baseUrl = $"{effectUrl}/{hashName}";
            if (!VirtualFileSystem.ApplicationCache.FileExists(baseUrl + ".spv"))
                WriteBytes(baseUrl + ".spv", spirvBytecode);
            // The disassembly costs more than the compile steps around it: only for a failed compile, where someone reads it.
            // spirv-dis gives it from the .spv otherwise.
            if (disassemble && !VirtualFileSystem.ApplicationCache.FileExists(baseUrl + ".spvdis"))
                WriteText(baseUrl + ".spvdis", Spirv.Tools.Spv.Dis(SpirvBytecode.CreateFromSpan(spirvBytecode), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex));
        }

        private static void WriteText(string url, string text) => WriteBytes(url, Encoding.UTF8.GetBytes(text));

        /// <summary>
        /// Writes a debug file to the application cache. A failed write is logged once and does not fail the compile. Caller must hold WriterLock.
        /// </summary>
        private static void WriteBytes(string url, byte[] bytes)
        {
            try
            {
                var folderUrl = url[..url.LastIndexOf('/')];
                if (!VirtualFileSystem.ApplicationCache.DirectoryExists(folderUrl))
                    VirtualFileSystem.ApplicationCache.CreateDirectory(folderUrl);
                using var stream = VirtualFileSystem.ApplicationCache.OpenStream(url, VirtualFileMode.Create, VirtualFileAccess.Write);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception ex)
            {
                if (!debugFileWriteFailed)
                {
                    debugFileWriteFailed = true;
                    Log.Warning($"Can't write a shader debug file to the application cache, and later failures are not logged: {ex.Message}");
                }
            }
        }
#endif

        /// <summary>
        /// The SPIR-V without its debug instructions: OpString (source paths), OpSource (the text of each source file), OpLine.
        /// </summary>
        private static byte[] StripDebugInstructions(ReadOnlySpan<byte> spirvBytecode)
        {
            var words = MemoryMarshal.Cast<byte, uint>(spirvBytecode);
            const int HeaderWordCount = 5;
            var result = new List<uint>(words.Length);
            result.AddRange(words[..HeaderWordCount]);
            for (var index = HeaderWordCount; index < words.Length;)
            {
                var wordCount = (int)(words[index] >> 16);
                if (wordCount == 0)
                    throw new InvalidOperationException($"Invalid SPIR-V instruction at word {index}");
                var op = (Spirv.Specification.Op)(words[index] & 0xFFFF);
                if (op is not (Spirv.Specification.Op.OpString or Spirv.Specification.Op.OpSource or Spirv.Specification.Op.OpSourceContinued
                    or Spirv.Specification.Op.OpLine or Spirv.Specification.Op.OpNoLine or Spirv.Specification.Op.OpModuleProcessed))
                    result.AddRange(words.Slice(index, wordCount));
                index += wordCount;
            }
            return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(result)).ToArray();
        }
    }
}
