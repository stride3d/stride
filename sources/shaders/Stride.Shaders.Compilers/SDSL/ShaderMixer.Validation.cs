using Stride.Core.Diagnostics;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Compilers.SDSL;

public partial class ShaderMixer
{
    /// <summary>
    /// Reports operations that need screen-space derivatives from a stage that cannot compute them:
    /// texture sampling at an implicit level of detail, the derivative instructions behind
    /// <c>ddx</c>/<c>ddy</c>/<c>fwidth</c>, and <c>CalculateLevelOfDetail</c>. SPIR-V restricts all of
    /// them to Fragment/GLCompute/Mesh/Task, and fxc (error X4532) and dxc reject the equivalent HLSL, so
    /// this is diagnosed here instead of failing later as an opaque optimizer error while legalizing for
    /// HLSL.
    /// </summary>
    private static bool ValidateDerivativeUsage(SpirvContext context, SpirvBuffer buffer, List<InterfaceProcessor.EntryPointInfo> entryPoints, ILogger log)
    {
        var sourceFiles = CollectSourceFiles(context);

        var callees = new Dictionary<int, List<int>>();
        // The OpLine of each site, formatted only for an error
        var derivativeSites = new Dictionary<int, List<((int File, int Line, int Column)? Location, Op Op)>>();
        var currentFunction = 0;
        (int File, int Line, int Column)? currentLocation = null;

        foreach (var i in buffer)
        {
            switch (i.Op)
            {
                case Op.OpFunction:
                    currentFunction = ((OpFunction)i).ResultId;
                    currentLocation = null;
                    break;

                case Op.OpLine:
                    OpLine line = i;
                    currentLocation = (line.File, line.Line, line.Column);
                    break;

                case Op.OpFunctionCall:
                    if (!callees.TryGetValue(currentFunction, out var calls))
                        callees.Add(currentFunction, calls = []);
                    calls.Add(((OpFunctionCall)i).Function);
                    break;

                case var op when NeedsDerivatives(op):
                    if (!derivativeSites.TryGetValue(currentFunction, out var sites))
                        derivativeSites.Add(currentFunction, sites = []);
                    sites.Add((currentLocation, i.Op));
                    break;
            }
        }

        if (derivativeSites.Count == 0)
            return true;

        var reported = new HashSet<string>();
        foreach (var entryPoint in entryPoints)
        {
            if (entryPoint.Stage is not (ShaderStage.Vertex or ShaderStage.Hull or ShaderStage.Domain or ShaderStage.Geometry))
                continue;

            var visited = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(entryPoint.Id);

            while (pending.TryPop(out var functionId))
            {
                if (!visited.Add(functionId))
                    continue;

                if (derivativeSites.TryGetValue(functionId, out var sites))
                {
                    foreach (var (site, op) in sites)
                    {
                        reported.Add($"{FormatLocation(sourceFiles, site)}{DescribeDerivativeUse(op)} A {entryPoint.Stage} shader reaches this code.");
                    }
                }

                if (callees.TryGetValue(functionId, out var calls))
                {
                    foreach (var callee in calls)
                        pending.Push(callee);
                }
            }
        }

        foreach (var message in reported)
            log.Error(message);

        return reported.Count == 0;
    }

    private static string DescribeDerivativeUse(Op op) => op switch
    {
        Op.OpImageQueryLod => "CalculateLevelOfDetail needs a pixel or compute shader, because it derives the level of detail from screen-space derivatives.",
        Op.OpDPdx or Op.OpDPdy or Op.OpFwidth
            or Op.OpDPdxFine or Op.OpDPdyFine or Op.OpFwidthFine
            or Op.OpDPdxCoarse or Op.OpDPdyCoarse or Op.OpFwidthCoarse
            => "A screen-space derivative (ddx, ddy or fwidth) needs a pixel or compute shader.",
        _ => "A texture sample with an implicit level of detail needs a pixel or compute shader. Use SampleLevel, SampleGrad or SampleCmpLevelZero to give an explicit level of detail.",
    };

    // The instructions that compute screen-space derivatives, or need them
    private static bool NeedsDerivatives(Op op) => op is Op.OpImageSampleImplicitLod or Op.OpImageSampleDrefImplicitLod
        or Op.OpImageSampleProjImplicitLod or Op.OpImageSampleProjDrefImplicitLod or Op.OpImageQueryLod
        or Op.OpDPdx or Op.OpDPdy or Op.OpFwidth or Op.OpDPdxFine or Op.OpDPdyFine or Op.OpFwidthFine
        or Op.OpDPdxCoarse or Op.OpDPdyCoarse or Op.OpFwidthCoarse;

    /// <summary>
    /// Reports the initial values of statics that write a member, a static or a buffer, read streams, or do what only a pixel shader
    /// does (SDSL0322), or read a static before it is set (SDSL0321), themselves or in a method they call, as the effect overrides it.
    /// Every stage that uses a static computes its initial value.
    /// </summary>
    private static bool ValidateStaticInitializers(SpirvContext context, SpirvBuffer buffer, ILogger log)
    {
        // In the order the entry points compute them (EntryPointWrapperGenerator)
        var initializers = new OrderedDictionary<int, int>();
        foreach (var i in buffer)
        {
            // A uniform's initializer is a constant, its default value
            if (i.Op == Op.OpVariableSDSL && (OpVariableSDSL)i is { StorageClass: not StorageClass.Uniform, MethodOrConstantInitializer: int initializer } variable)
                initializers.Add(variable.ResultId, initializer);
        }

        if (initializers.Count == 0)
            return true;

        // The type of each result, and the pointer each access chain or load starts from, to find the variable a read or write reaches
        var resultTypes = new Dictionary<int, int>();
        var pointerBases = new Dictionary<int, int>();
        var callees = new Dictionary<int, List<int>>();
        var sites = new Dictionary<int, List<((int File, int Line, int Column)? Location, string Reason)>>();
        // The reads of statics that have an initial value
        var staticReads = new Dictionary<int, List<((int File, int Line, int Column)? Location, int Variable)>>();
        var currentFunction = 0;
        (int File, int Line, int Column)? currentLocation = null;
        foreach (var i in buffer)
        {
            if (i.Data.IdResult is int resultId && i.Data.IdResultType is int resultType)
                resultTypes[resultId] = resultType;

            string? reason = null;
            switch (i.Op)
            {
                case Op.OpFunction:
                    currentFunction = ((OpFunction)i).ResultId;
                    break;
                // Not at OpFunction: the OpLine before it is also the line of a body on the line of the declaration
                case Op.OpFunctionEnd:
                    currentLocation = null;
                    break;
                case Op.OpLine:
                    OpLine line = i;
                    currentLocation = (line.File, line.Line, line.Column);
                    break;
                case Op.OpFunctionCall:
                    if (!callees.TryGetValue(currentFunction, out var calls))
                        callees.Add(currentFunction, calls = []);
                    calls.Add(((OpFunctionCall)i).Function);
                    break;
                // The base of an access chain, the pointer of a load
                case Op.OpAccessChain or Op.OpInBoundsAccessChain or Op.OpPtrAccessChain or Op.OpLoad:
                    pointerBases[i.Words[2]] = i.Words[3];
                    if (i.Op == Op.OpLoad && FindVariable(i.Words[3]) is var loaded && initializers.ContainsKey(loaded))
                    {
                        if (!staticReads.TryGetValue(currentFunction, out var functionReads))
                            staticReads.Add(currentFunction, functionReads = []);
                        functionReads.Add((currentLocation, loaded));
                    }
                    break;
                case Op.OpStore:
                    reason = DescribeWrite(((OpStore)i).Pointer);
                    break;
                case Op.OpAtomicStore:
                    reason = DescribeWrite(i.Words[1]);
                    break;
                case Op.OpAtomicExchange or Op.OpAtomicCompareExchange or Op.OpAtomicIIncrement or Op.OpAtomicIDecrement
                    or Op.OpAtomicIAdd or Op.OpAtomicISub or Op.OpAtomicSMin or Op.OpAtomicUMin or Op.OpAtomicSMax or Op.OpAtomicUMax
                    or Op.OpAtomicAnd or Op.OpAtomicOr or Op.OpAtomicXor or Op.OpAtomicFAddEXT or Op.OpAtomicFMinEXT or Op.OpAtomicFMaxEXT:
                    reason = DescribeWrite(i.Words[3]);
                    break;
                case Op.OpImageWrite:
                    reason = $"writes {VariableName(i.Words[1])}";
                    break;
                case Op.OpStreamsSDSL:
                    reason = "reads streams";
                    break;
                case Op.OpKill or Op.OpTerminateInvocation or Op.OpDemoteToHelperInvocation:
                    reason = "discards the pixel";
                    break;
                case var op when NeedsDerivatives(op):
                    reason = op switch
                    {
                        Op.OpImageQueryLod => "calls CalculateLevelOfDetail",
                        Op.OpImageSampleImplicitLod or Op.OpImageSampleDrefImplicitLod or Op.OpImageSampleProjImplicitLod or Op.OpImageSampleProjDrefImplicitLod
                            => "samples a texture at an implicit level of detail (use SampleLevel)",
                        _ => "computes a screen-space derivative (ddx, ddy or fwidth)",
                    };
                    break;
            }

            if (reason != null)
            {
                if (!sites.TryGetValue(currentFunction, out var functionSites))
                    sites.Add(currentFunction, functionSites = []);
                functionSites.Add((currentLocation, reason));
            }
        }

        var sourceFiles = CollectSourceFiles(context);
        var messages = new List<string>();
        var reported = new HashSet<string>();
        for (var order = 0; order < initializers.Count; order++)
        {
            var (variable, initializer) = initializers.GetAt(order);
            var variableName = VariableName(variable);

            // Each method the initializer reaches, with the method it calls to reach it (none for the initializer itself)
            var visited = new HashSet<int>();
            var pending = new Stack<(int Function, int? Callee)>();
            pending.Push((initializer, null));
            while (pending.TryPop(out var item))
            {
                if (!visited.Add(item.Function))
                    continue;

                foreach (var (location, reason) in sites.GetValueOrDefault(item.Function) ?? [])
                    Report(SDSLErrorMessages.SDSL0322, location, variableName, item.Callee, reason);

                foreach (var (location, read) in staticReads.GetValueOrDefault(item.Function) ?? [])
                {
                    if (initializers.IndexOf(read) >= order)
                        Report(SDSLErrorMessages.SDSL0321Mixed, location, variableName, item.Callee, $"reads static {VariableName(read)} before it is set");
                }

                foreach (var callee in callees.GetValueOrDefault(item.Function) ?? [])
                    pending.Push((callee, item.Callee ?? callee));
            }
        }

        foreach (var message in messages)
            log.Error(message);

        return messages.Count == 0;

        void Report(string format, (int File, int Line, int Column)? location, string variableName, int? callee, string reason)
        {
            var what = callee is int method ? $"calls {context.Names.GetValueOrDefault(method, $"_{method}")}, which {reason}" : reason;
            var message = FormatLocation(sourceFiles, location) + string.Format(format, variableName, what);
            if (reported.Add(message))
                messages.Add(message);
        }

        // A write to a local variable or a parameter changes nothing outside the method
        string? DescribeWrite(int pointer)
            => resultTypes.TryGetValue(pointer, out var type) && context.ReverseTypes[type] is PointerType { StorageClass: StorageClass.Function }
                ? null
                : $"writes {VariableName(pointer)}";

        string VariableName(int pointer)
        {
            var id = FindVariable(pointer);
            return context.Names.GetValueOrDefault(id, $"_{id}");
        }

        int FindVariable(int pointer)
        {
            while (pointerBases.TryGetValue(pointer, out var pointerBase))
                pointer = pointerBase;
            return pointer;
        }
    }

    private static Dictionary<int, string> CollectSourceFiles(SpirvContext context)
    {
        var sourceFiles = new Dictionary<int, string>();
        foreach (var i in context)
        {
            if (i.Op == Op.OpString)
            {
                OpString sourceFile = i;
                sourceFiles[sourceFile.ResultId] = sourceFile.Value;
            }
        }
        return sourceFiles;
    }

    // "file(line,column): ", or nothing when the instruction has no source location
    private static string FormatLocation(Dictionary<int, string> sourceFiles, (int File, int Line, int Column)? location)
        => location is { } l && sourceFiles.TryGetValue(l.File, out var fileName) ? $"{MessageFileName.Of(fileName)}({l.Line},{l.Column}): " : string.Empty;
}
