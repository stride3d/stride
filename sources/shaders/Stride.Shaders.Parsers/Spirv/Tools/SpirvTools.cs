using System.Runtime.InteropServices;
using System.Text;
using Stride.Core;

namespace Stride.Shaders.Spirv.Tools;

/// <summary>
/// Hand-rolled P/Invoke surface for the SPIRV-Tools validator and optimizer,
/// backed by the Stride.Dependencies.SPIRVTools native payload.
/// <para>
/// The bindings are the stable C API from <c>spirv-tools/libspirv.h</c>, in the
/// <c>stride_spirv_tools</c> library; see <c>build/deps/spirv-tools/</c>.
/// </para>
/// </summary>
public static unsafe class SpirvTools
{
    const string Lib = "stride_spirv_tools";

    /// <summary>
    /// The text of the <c>OpSourceExtension</c> that marks a module whose buffers need scalar block layout (followed by their names):
    /// structured buffers in Direct3D's tight layout, and cbuffers packed as HLSL packs them where the standard layout can't
    /// (<see cref="Building.SpirvBuilder.CBufferNeedsScalarLayout"/>). Validators then allow scalar block layout, and Vulkan needs the
    /// <c>scalarBlockLayout</c> feature to run it. The Vulkan backend has the same text (<c>GraphicsDevice.ScalarLayoutMarker</c>).
    /// </summary>
    public const string ScalarLayoutMarker = "Stride.ScalarLayoutBuffers:";

    /// <summary>
    /// The buffers of a module that need scalar block layout (<see cref="ScalarLayoutMarker"/>), or null.
    /// </summary>
    public static string? ScalarLayoutBuffers(ReadOnlySpan<uint> words)
    {
        const int opSourceExtension = 4, opFunction = 54;
        for (var i = 5; i < words.Length;)
        {
            var op = words[i] & 0xFFFF;
            var wordCount = (int)(words[i] >> 16);
            if (wordCount == 0 || op == opFunction)
                break;
            if (op == opSourceExtension)
            {
                var text = MemoryMarshal.AsBytes(words.Slice(i + 1, wordCount - 1));
                var length = text.IndexOf((byte)0);
                var extension = Encoding.UTF8.GetString(length >= 0 ? text[..length] : text);
                if (extension.StartsWith(ScalarLayoutMarker, StringComparison.Ordinal))
                    return extension[ScalarLayoutMarker.Length..].Trim();
            }
            i += wordCount;
        }
        return null;
    }

    static SpirvTools()
    {
        NativeLibraryHelper.PreloadLibrary(Lib, typeof(SpirvTools));
    }

    public enum TargetEnv
    {
        Universal_1_0 = 0,
        Vulkan_1_0 = 1,
        Universal_1_1 = 2,
        Universal_1_2 = 10,
        Universal_1_3 = 17,
        Vulkan_1_1 = 18,
        Universal_1_4 = 20,
        Vulkan_1_1_SpirV_1_4 = 21,
        Universal_1_5 = 22,
        Vulkan_1_2 = 23,
        Universal_1_6 = 24,
        Vulkan_1_3 = 25,
        Vulkan_1_4 = 26,
    }

    public enum Result
    {
        Success = 0,
        Unsupported = 1,
        EndOfStream = 2,
        Warning = 3,
        FailedMatch = 4,
        RequestedTermination = 5,
        InternalError = -1,
        OutOfMemory = -2,
        InvalidPointer = -3,
        InvalidBinary = -4,
        InvalidText = -5,
        InvalidTable = -6,
        InvalidValue = -7,
        InvalidDiagnostic = -8,
        InvalidLookup = -9,
        InvalidId = -10,
        InvalidCfg = -11,
        InvalidLayout = -12,
        InvalidCapability = -13,
        InvalidData = -14,
        MissingExtension = -15,
        WrongVersion = -16,
    }

    [Flags]
    public enum ValidatorOptions
    {
        None = 0,
        /// <summary>Relax block-layout rules (Vulkan VK_KHR_relaxed_block_layout equivalent).</summary>
        RelaxBlockLayout = 1 << 0,
        /// <summary>Allow UBO standard layout (Vulkan VK_KHR_uniform_buffer_standard_layout equivalent).</summary>
        UniformBufferStandardLayout = 1 << 1,
        /// <summary>Allow scalar block layout (Vulkan VK_EXT_scalar_block_layout equivalent).</summary>
        ScalarBlockLayout = 1 << 2,
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Position { public nuint Line; public nuint Column; public nuint Index; }

    [StructLayout(LayoutKind.Sequential)]
    struct Diagnostic { public Position Position; public byte* Error; public byte IsTextSource; }

    // ---- Core / validator (spirv-tools/libspirv.h) -------------------------
    [DllImport(Lib, EntryPoint = "spvContextCreate")]
    static extern IntPtr ContextCreate(TargetEnv env);

    [DllImport(Lib, EntryPoint = "spvContextDestroy")]
    static extern void ContextDestroy(IntPtr context);

    [DllImport(Lib, EntryPoint = "spvValidateBinary")]
    static extern Result ValidateBinary(IntPtr context, uint* code, nuint wordCount, Diagnostic** diagnostic);

    [DllImport(Lib, EntryPoint = "spvValidateWithOptions")]
    static extern Result ValidateWithOptions(IntPtr context, IntPtr options, Binary* binary, Diagnostic** diagnostic);

    [DllImport(Lib, EntryPoint = "spvDiagnosticDestroy")]
    static extern void DiagnosticDestroy(Diagnostic* diagnostic);

    [DllImport(Lib, EntryPoint = "spvValidatorOptionsCreate")]
    static extern IntPtr ValidatorOptionsCreate();

    [DllImport(Lib, EntryPoint = "spvValidatorOptionsDestroy")]
    static extern void ValidatorOptionsDestroy(IntPtr options);

    [DllImport(Lib, EntryPoint = "spvValidatorOptionsSetRelaxBlockLayout")]
    static extern void ValidatorOptionsSetRelaxBlockLayout(IntPtr options, byte val);

    [DllImport(Lib, EntryPoint = "spvValidatorOptionsSetUniformBufferStandardLayout")]
    static extern void ValidatorOptionsSetUniformBufferStandardLayout(IntPtr options, byte val);

    [DllImport(Lib, EntryPoint = "spvValidatorOptionsSetScalarBlockLayout")]
    static extern void ValidatorOptionsSetScalarBlockLayout(IntPtr options, byte val);

    // spv_binary and spv_const_binary
    [StructLayout(LayoutKind.Sequential)]
    struct Binary { public uint* Code; public nuint WordCount; }

    /// <summary>
    /// Validates a SPIR-V binary. Returns null on success; otherwise a diagnostic message.
    /// </summary>
    public static string? Validate(ReadOnlySpan<uint> words, TargetEnv env = TargetEnv.Vulkan_1_3, ValidatorOptions options = ValidatorOptions.None)
    {
        var ctx = ContextCreate(env);
        if (ctx == IntPtr.Zero)
            throw new InvalidOperationException("spvContextCreate failed");
        try
        {
            IntPtr opts = options != ValidatorOptions.None ? CreateValidatorOptions(options) : IntPtr.Zero;
            try
            {
                Diagnostic* diag = null;
                fixed (uint* code = words)
                {
                    Result r;
                    if (opts == IntPtr.Zero)
                    {
                        r = ValidateBinary(ctx, code, (nuint)words.Length, &diag);
                    }
                    else
                    {
                        var bin = new Binary { Code = code, WordCount = (nuint)words.Length };
                        r = ValidateWithOptions(ctx, opts, &bin, &diag);
                    }
                    if (r == Result.Success)
                        return null;
                    try
                    {
                        var msg = diag != null && diag->Error != null
                            ? Marshal.PtrToStringAnsi((IntPtr)diag->Error)
                            : null;
                        msg ??= $"SPIR-V validation failed: {r}";
                        if (diag != null)
                        {
                            var location = ResolveSourceLocation(words, diag->Position.Index);
                            if (location != null) msg = $"{location}: {msg}";
                        }
                        return msg;
                    }
                    finally
                    {
                        if (diag != null) DiagnosticDestroy(diag);
                    }
                }
            }
            finally
            {
                if (opts != IntPtr.Zero) ValidatorOptionsDestroy(opts);
            }
        }
        finally
        {
            ContextDestroy(ctx);
        }
    }

    static IntPtr CreateValidatorOptions(ValidatorOptions options)
    {
        var opts = ValidatorOptionsCreate();
        if ((options & ValidatorOptions.RelaxBlockLayout) != 0)
            ValidatorOptionsSetRelaxBlockLayout(opts, 1);
        if ((options & ValidatorOptions.UniformBufferStandardLayout) != 0)
            ValidatorOptionsSetUniformBufferStandardLayout(opts, 1);
        if ((options & ValidatorOptions.ScalarBlockLayout) != 0)
            ValidatorOptionsSetScalarBlockLayout(opts, 1);
        return opts;
    }

    /// <summary>
    /// The layout rules of the buffers of a module from the shader mixer, as the Vulkan backend enables them: relaxed block layout,
    /// the standard layout for uniform buffers, and scalar block layout for the buffers marked so (<see cref="ScalarLayoutMarker"/>).
    /// </summary>
    public static ValidatorOptions BufferLayoutOptions(ReadOnlySpan<uint> words)
        => ValidatorOptions.RelaxBlockLayout | ValidatorOptions.UniformBufferStandardLayout
            | (ScalarLayoutBuffers(words) != null ? ValidatorOptions.ScalarBlockLayout : ValidatorOptions.None);

    /// <inheritdoc cref="Validate(ReadOnlySpan{uint}, TargetEnv, ValidatorOptions)"/>
    public static string? Validate(ReadOnlySpan<byte> bytes, TargetEnv env = TargetEnv.Vulkan_1_3, ValidatorOptions options = ValidatorOptions.None)
        => Validate(MemoryMarshal.Cast<byte, uint>(bytes), env, options);

    /// <summary>
    /// Walks a SPIR-V binary up to <paramref name="errorInstructionIndex"/> (zero-based
    /// instruction ordinal of the failing instruction, as reported by
    /// <c>spvValidateBinary</c> in <c>spv_diagnostic.position.index</c>) and resolves
    /// the most recent <c>OpLine</c> + <c>OpString</c> into a <c>file:line:col</c>
    /// prefix. Returns <c>null</c> if no debug info is available before the error.
    /// </summary>
    static string? ResolveSourceLocation(ReadOnlySpan<uint> words, nuint errorInstructionIndex)
    {
        const uint OpString = 7;
        const uint OpLine = 8;
        const uint OpNoLine = 317;
        const int HeaderSize = 5;

        if (words.Length < HeaderSize) return null;

        Dictionary<uint, string>? strings = null;
        uint lastFileId = 0, lastLine = 0, lastColumn = 0;
        bool lineActive = false;

        int i = HeaderSize;
        nuint instIndex = 0;
        while (i < words.Length && instIndex < errorInstructionIndex)
        {
            uint firstWord = words[i];
            int wordCount = (int)(firstWord >> 16);
            uint opcode = firstWord & 0xFFFF;
            if (wordCount == 0 || i + wordCount > words.Length) break;

            if (opcode == OpString && wordCount >= 3)
            {
                uint resultId = words[i + 1];
                var bytes = MemoryMarshal.AsBytes(words.Slice(i + 2, wordCount - 2));
                int nullIdx = bytes.IndexOf((byte)0);
                var s = nullIdx >= 0 ? Encoding.UTF8.GetString(bytes[..nullIdx]) : Encoding.UTF8.GetString(bytes);
                (strings ??= new()).Add(resultId, s);
            }
            else if (opcode == OpLine && wordCount == 4)
            {
                lastFileId = words[i + 1];
                lastLine = words[i + 2];
                lastColumn = words[i + 3];
                lineActive = true;
            }
            else if (opcode == OpNoLine)
            {
                lineActive = false;
            }

            i += wordCount;
            instIndex++;
        }

        if (!lineActive || strings is null || !strings.TryGetValue(lastFileId, out var file))
            return null;
        return $"{file}:{lastLine}:{lastColumn}";
    }

    // ---- Optimizer (spirv-tools/libspirv.h) -------------------------------
    [DllImport(Lib, EntryPoint = "spvOptimizerCreate")]
    static extern IntPtr OptimizerCreate(TargetEnv env);

    [DllImport(Lib, EntryPoint = "spvOptimizerDestroy")]
    static extern void OptimizerDestroy(IntPtr optimizer);

    [DllImport(Lib, EntryPoint = "spvOptimizerRegisterPerformancePasses")]
    static extern void OptimizerRegisterPerformancePasses(IntPtr optimizer);

    [DllImport(Lib, EntryPoint = "spvOptimizerRegisterPassesFromFlags")]
    static extern byte OptimizerRegisterPassesFromFlags(IntPtr optimizer, byte** flags, nuint flagCount);

    [DllImport(Lib, EntryPoint = "spvOptimizerRegisterPassesFromFlagsWhilePreservingTheInterface")]
    static extern byte OptimizerRegisterPassesFromFlagsWhilePreservingTheInterface(IntPtr optimizer, byte** flags, nuint flagCount);

    [DllImport(Lib, EntryPoint = "spvOptimizerRun")]
    static extern Result OptimizerRun(IntPtr optimizer, uint* binary, nuint wordCount, Binary** optimizedBinary, IntPtr options);

    [DllImport(Lib, EntryPoint = "spvOptimizerOptionsCreate")]
    static extern IntPtr OptimizerOptionsCreate();

    [DllImport(Lib, EntryPoint = "spvOptimizerOptionsDestroy")]
    static extern void OptimizerOptionsDestroy(IntPtr options);

    [DllImport(Lib, EntryPoint = "spvOptimizerOptionsSetValidatorOptions")]
    static extern void OptimizerOptionsSetValidatorOptions(IntPtr options, IntPtr validatorOptions);

    [DllImport(Lib, EntryPoint = "spvBinaryDestroy")]
    static extern void BinaryDestroy(Binary* binary);

    // Mirrors upstream Optimizer::RegisterLegalizationPasses(preserve_interface=true)
    // with three differences:
    //   - `--remove-unused-interface-variables` is omitted: it isn't controlled by
    //     the preserve_interface flag and would strip stage I/O variables anyway,
    //     re-introducing the cross-stage signature mismatch we're trying to avoid.
    //   - `CreateInvocationInterlockPlacementPass` is dropped because
    //     spirv-opt's RegisterPassFromFlag has no flag mapping for it (only
    //     relevant to SPV_KHR_fragment_shader_interlock, which Stride doesn't use).
    //   - `--if-conversion` is added, as in DXC's -O passes: SPIRV-Cross writes an
    //     OpPhi after an if as a variable set in both branches, and FXC can't unroll
    //     an [unroll] loop that carries such a value when its bound is not a constant.
    // Keep this list synced with upstream source/opt/optimizer.cpp when updating
    // the SPIRV-Tools package.
    static readonly string[] LegalizeForHlslKeepInterface =
    {
        "--wrap-opkill",
        "--eliminate-dead-branches",
        "--merge-return",
        "--inline-entry-points-exhaustive",
        "--eliminate-dead-functions",
        "--private-to-local",
        "--fix-storage-class",
        "--eliminate-local-single-block",
        "--eliminate-local-single-store",
        "--eliminate-dead-code-aggressive",
        "--scalar-replacement=0",
        "--eliminate-local-single-block",
        "--eliminate-local-single-store",
        "--eliminate-dead-code-aggressive",
        "--eliminate-local-multi-store",
        "--combine-access-chains",
        "--eliminate-dead-code-aggressive",
        "--legalize-multidim-array",
        "--ccp",
        "--loop-unroll",
        "--eliminate-dead-branches",
        "--simplify-instructions",
        "--if-conversion",
        "--eliminate-dead-code-aggressive",
        "--copy-propagate-arrays",
        "--vector-dce",
        "--eliminate-dead-inserts",
        "--reduce-load-size",
        "--eliminate-dead-code-aggressive",
        "--interpolate-fixup",
        "--fix-opextinst-opcodes",
    };

    /// <summary>
    /// Runs a legalization pass list tuned for SPIRV-Cross HLSL emission —
    /// constant folding, DCE, CCP, structured-CFG cleanup, SSA promotion and
    /// inlining — while keeping every stage's <c>Input</c>/<c>Output</c>
    /// variables alive. Equivalent to <c>spirv-opt --legalize-hlsl</c>.
    /// <para>
    /// Without the inlining + SSA passes here FXC can hit
    /// 'internal error: argument pulled into unrelated predicate' on shaders
    /// that call Prepare/Compute helpers through a static stream struct.
    /// </para>
    /// <para>
    /// Interface preservation is a stopgap. Stride feeds a single merged module
    /// containing every stage to the optimizer, and spirv-opt has no cross-stage
    /// awareness. Letting interface pruning run independently per stage leaves
    /// downstream stages holding inputs whose producers vanished, which FXC then
    /// maps to mismatched hardware registers (D3D11 rejects with "Semantic X
    /// defined for mismatched hardware registers", or "Signatures between stages
    /// are different lengths" for HS/DS). The proper long-term fix is cross-stage
    /// DCE driven back-to-front (PS → DS/GS → VS) so each predecessor's outputs
    /// match its successor's surviving inputs exactly.
    /// </para>
    /// </summary>
    public static uint[] LegalizeForHlsl(ReadOnlySpan<uint> words, TargetEnv env = TargetEnv.Vulkan_1_3)
        => Optimize(words, LegalizeForHlslKeepInterface, preserveInterface: true, env);

    /// <summary>
    /// Runs the performance pass list (equivalent to <c>spirv-opt -O</c>). Produces
    /// smaller, faster SPIR-V with no semantic change. Don't use before SPIRV-Cross
    /// — the aggressive inlining and reordering hurts HLSL output quality.
    /// </summary>
    public static uint[] OptimizeForPerformance(ReadOnlySpan<uint> words, TargetEnv env = TargetEnv.Vulkan_1_3)
    {
        var opt = OptimizerCreate(env);
        if (opt == IntPtr.Zero)
            throw new InvalidOperationException("spvOptimizerCreate failed");
        try
        {
            OptimizerRegisterPerformancePasses(opt);
            return RunAndCopy(opt, words, env);
        }
        finally
        {
            OptimizerDestroy(opt);
        }
    }

    /// <summary>
    /// Runs a caller-supplied pass pipeline, specified as <c>spirv-opt</c> CLI flags
    /// (e.g. <c>"--eliminate-dead-code-aggressive"</c>, <c>"--scalar-replacement=0"</c>).
    /// <paramref name="preserveInterface"/> maps to the <c>preserve_interface</c> flag
    /// threaded into passes that can strip unused <c>Input</c>/<c>Output</c> variables.
    /// </summary>
    public static uint[] Optimize(ReadOnlySpan<uint> words, IEnumerable<string> flags, bool preserveInterface = false, TargetEnv env = TargetEnv.Vulkan_1_3)
    {
        var opt = OptimizerCreate(env);
        if (opt == IntPtr.Zero)
            throw new InvalidOperationException("spvOptimizerCreate failed");
        try
        {
            foreach (var flag in flags)
                RegisterFlag(opt, flag, preserveInterface);
            return RunAndCopy(opt, words, env);
        }
        finally
        {
            OptimizerDestroy(opt);
        }
    }

    static uint[] RunAndCopy(IntPtr opt, ReadOnlySpan<uint> words, TargetEnv env)
    {
        // spirv-opt validates the module first: with the layout rules of its buffers, not the default ones of the target
        // environment (the extended layout of uniform buffers), so that a cbuffer packed as in HLSL loads
        var layoutOptions = BufferLayoutOptions(words);
        var validatorOptions = CreateValidatorOptions(layoutOptions);
        var optimizerOptions = OptimizerOptionsCreate();
        try
        {
            OptimizerOptionsSetValidatorOptions(optimizerOptions, validatorOptions);
            Binary* binary = null;
            fixed (uint* inPtr = words)
            {
                var r = OptimizerRun(opt, inPtr, (nuint)words.Length, &binary, optimizerOptions);
                if (r != Result.Success)
                {
                    // spirv-opt refuses to load a module that does not validate, and says only
                    // "InternalError" about it. The validator knows exactly what is wrong and where,
                    // so ask it rather than leaving the caller with a bare error code.
                    var validation = Validate(words, env, layoutOptions);
                    throw new InvalidOperationException(validation is null
                        ? $"spvOptimizerRun failed: {r} (the module validates, so this is an optimizer failure)"
                        : $"spvOptimizerRun failed: {r}, because the module does not validate:{Environment.NewLine}{validation}");
                }
            }
            try
            {
                return new ReadOnlySpan<uint>(binary->Code, (int)binary->WordCount).ToArray();
            }
            finally
            {
                BinaryDestroy(binary);
            }
        }
        finally
        {
            OptimizerOptionsDestroy(optimizerOptions);
            ValidatorOptionsDestroy(validatorOptions);
        }
    }

    static void RegisterFlag(IntPtr opt, string flag, bool preserveInterface)
    {
        var buf = stackalloc byte[Encoding.ASCII.GetMaxByteCount(flag.Length) + 1];
        int n = Encoding.ASCII.GetBytes(flag, new Span<byte>(buf, flag.Length * 2));
        buf[n] = 0;
        var flags = &buf;
        var registered = preserveInterface
            ? OptimizerRegisterPassesFromFlagsWhilePreservingTheInterface(opt, flags, 1)
            : OptimizerRegisterPassesFromFlags(opt, flags, 1);
        if (registered == 0)
            throw new InvalidOperationException($"spvOptimizerRegisterPassesFromFlags rejected '{flag}'");
    }
}
