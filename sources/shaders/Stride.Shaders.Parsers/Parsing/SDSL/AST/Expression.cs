using CommunityToolkit.HighPerformance;
using CommunityToolkit.HighPerformance.Buffers;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Parsing.SDSL.AST;



/// <summary>
/// Code expression, represents operations and literals
/// </summary>
public abstract class Expression(TextLocation info) : ValueNode(info)
{
    /// <summary>
    /// Compute <see cref="Type"/> and optionally emit diagnostics.
    /// </summary>
    /// <param name="table"></param>
    /// <param name="expectedType"></param>
    public virtual void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null) => throw new NotImplementedException($"Symbol table cannot process type : {GetType().Name}");

    public SpirvValue Compile(SymbolTable table, CompilerUnit compiler, SymbolType? expectedType = null)
    {
        if (Type == null)
            throw new InvalidOperationException($"{nameof(ProcessSymbol)} was not called on expression {this} or type resolution failed");

        var result = CompileImpl(table, compiler);

        // Check types are matching
        if (result.TypeId != 0 && Type != compiler.Context.ReverseTypes[result.TypeId])
            throw new InvalidOperationException($"{nameof(ProcessSymbol)} computed type {Type} but {nameof(Compile)} created a value of type {compiler.Context.ReverseTypes[result.TypeId]} on expression {this}");

        return result;
    }

    /// <summary>
    /// Assign to l-value. 
    /// </summary>
    public virtual void SetValue(SymbolTable table, CompilerUnit compiler, SpirvValue rvalue)
    {
        ThrowErrorOnLValue();
    }

    protected void ThrowErrorOnLValue()
    {
        throw new StatementCompileException(new(Info, string.Format(SDSLErrorMessages.SDSL0103, Info.Text.Span.Trim().ToString())));
    }

    public abstract SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler);

    public SymbolType? ValueType => Type?.GetValueType();

    /// <summary>
    /// Set by the expressions that take a composition itself (a member access, a foreach collection): anywhere else, a composition
    /// is used as a value (SDSL0165).
    /// </summary>
    internal bool AllowComposition { get; set; }

    /// <summary>
    /// Stops at a composition used as a value: the expression around it would fail later with an internal error.
    /// </summary>
    protected void CheckNotCompositionValue()
    {
        if (!AllowComposition && Type is PointerType { BaseType: ShaderSymbol or ArrayType { BaseType: ShaderSymbol } } compositionType)
        {
            var call = compositionType.BaseType is ArrayType ? $"{this}[0].Compute()" : $"{this}.Compute()";
            throw new StatementCompileException(new(Info, string.Format(SDSLErrorMessages.SDSL0165, this, call)));
        }
    }

    public virtual SpirvValue CompileAsValue(SymbolTable table, CompilerUnit compiler, SymbolType? expectedType = null)
    {
        var result = Compile(table, compiler, expectedType);
        result = compiler.Builder.AsValue(compiler.Context, result);
        return result;
    }
}

/// <summary>
/// Used only for <see cref="TypeName.ArraySize"/> when size is not explicitly defined.
/// </summary>
/// <param name="info"></param>
public partial class EmptyExpression(TextLocation info) : Expression(info)
{
    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null) => throw new NotImplementedException();
    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler) => throw new NotImplementedException();
    public override string ToString() => string.Empty;
}

public partial class AssignExpression(Expression target, AssignOperator op, Expression value, TextLocation info) : Expression(info)
{
    public Expression Target { get; set; } = target;
    public AssignOperator Operator { get; set; } = op;
    public Expression Value { get; set; } = value;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        Target.ProcessSymbol(table);
        Value.ProcessSymbol(table);
        Type = Target.Type;
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;
        var targetVal = Target.Compile(table, compiler);
        var source = Value.CompileAsValue(table, compiler);

        if (Operator != AssignOperator.Simple)
        {
            var binaryOperator = Operator switch
            {
                AssignOperator.Plus => Core.Operator.Plus,
                AssignOperator.Minus => Core.Operator.Minus,
                AssignOperator.Mul => Core.Operator.Mul,
                AssignOperator.Div => Core.Operator.Div,
                AssignOperator.Mod => Core.Operator.Mod,
                AssignOperator.RightShift => Core.Operator.RightShift,
                AssignOperator.LeftShift => Core.Operator.LeftShift,
                AssignOperator.AND => Core.Operator.AND,
                AssignOperator.OR => Core.Operator.OR,
                AssignOperator.XOR => Core.Operator.XOR,
                _ => throw new NotSupportedException($"Unsupported compound assignment operator {Operator}"),
            };

            var left = builder.AsValue(context, targetVal);
            source = builder.BinaryOperation(table, context, left, binaryOperator, source, Info);
        }

        var resultType = targetVal.GetValueType(context);
        source = builder.Convert(context, source, resultType);
        Target.SetValue(table, compiler, source);

        return targetVal;
    }

    public override string ToString() => $"{Target} {Operator.ToAssignSymbol()} {Value}";
}

public partial class ParenthesisExpression(Expression expression, TextLocation info) : Expression(info)
{
    public Expression Expression { get; set; } = expression;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        Expression.ProcessSymbol(table, expectedType);
        Type = Expression.Type;
    }
    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler) => Expression.Compile(table, compiler);

    public override void SetValue(SymbolTable table, CompilerUnit compiler, SpirvValue rvalue) => Expression.SetValue(table, compiler, rvalue);

    public override string ToString() => $"({Expression})";
}

/// <summary>
/// HLSL comma operator <c>(a, b, c)</c>: evaluates every value in order, the result is the last one.
/// Only parsed inside parentheses, since a comma also separates arguments and initializer values.
/// </summary>
public partial class CommaExpression(List<Expression> expressions, TextLocation info) : Expression(info)
{
    public List<Expression> Expressions { get; set; } = expressions;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        for (var i = 0; i < Expressions.Count - 1; i++)
            Expressions[i].ProcessSymbol(table);
        Expressions[^1].ProcessSymbol(table, expectedType);
        Type = Expressions[^1].Type;

        // As fxc's X3081: a dropped value without side effect usually means a vector constructor was intended
        if (Expressions.Take(Expressions.Count - 1).Any(x => !HasSideEffect(x)))
            table.AddWarning(new(Info, string.Format(SDSLErrorMessages.SDSL0219, Info.Text, Expressions[^1].Info.Text)));
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        for (var i = 0; i < Expressions.Count - 1; i++)
            Expressions[i].Compile(table, compiler);
        return Expressions[^1].Compile(table, compiler);
    }

    private static bool HasSideEffect(Expression expression) => expression switch
    {
        AssignExpression or MethodCall => true,
        PrefixExpression { Operator: Operator.Inc or Operator.Dec } => true,
        AccessorChainExpression chain => chain.Accessors.Any(x => x is PostfixIncrement or MethodCall),
        ParenthesisExpression parenthesis => HasSideEffect(parenthesis.Expression),
        CommaExpression comma => comma.Expressions.Any(HasSideEffect),
        _ => false,
    };

    public override string ToString() => string.Join(", ", Expressions);
}

public partial class MethodCall(Identifier name, ShaderExpressionList arguments, TextLocation info) : Expression(info)
{
    public Identifier Name = name;
    public ShaderExpressionList Arguments = arguments;

    public SymbolType? MemberCallBaseType { get; set; }
    public SpirvValue? MemberCall { get; set; }

    /// <summary>
    /// The call is written <c>base.Name(...)</c>.
    /// </summary>
    internal bool IsBaseCall { get; set; }

    public Symbol? ResolvedFunctionSymbol { get; set; }

    /// <summary>
    /// The call is to an intrinsic (a function of HLSL, or a method of a texture or buffer), not to a method of a shader.
    /// </summary>
    internal bool IsIntrinsic => resolvedIntrinsicOverload != null;

    private IIntrinsicCompiler? resolvedIntrinsicCompiler;
    private string? resolvedIntrinsicNamespace;
    private IntrinsicTemplateExpander.IntrinsicOverload? resolvedIntrinsicOverload;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        ProcessParameterSymbols(table);

        var argumentTypes = new SymbolType[Arguments.Values.Count];
        for (int i = 0; i < Arguments.Values.Count; ++i)
        {
            // A swizzle of a variable can take an out value: it is written back through the swizzle after the call
            var argument = Arguments.Values[i];
            argumentTypes[i] = IsWritableSwizzle(argument) ? new PointerType(argument.Type!, Specification.StorageClass.Function) : argument.Type!;
        }

        var errorCount = table.Errors.Count;
        if (TryResolveFunctionSymbol(table, argumentTypes, out var functionSymbol))
        {
            var functionType = (FunctionType)functionSymbol.Type;
            Type = functionType.ReturnType;
        }
        else
        {
            if (IntrinsicCallHelper.TryResolveIntrinsic(table, MemberCallBaseType, Name, argumentTypes, out var resolvedIntrinsic, out var intrinsicFailure))
            {
                var overload = resolvedIntrinsic.Overload;
                CheckAtomicCall(table, ref overload);
                if (MemberCallBaseType is StructuredBufferType counted && Name.Name is "IncrementCounter" or "DecrementCounter")
                    table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0180, $"{Name}() on a {counted}", counted.BaseType)));
                resolvedIntrinsicCompiler = resolvedIntrinsic.Compiler;
                resolvedIntrinsicNamespace = resolvedIntrinsic.Namespace;
                resolvedIntrinsicOverload = overload;
                Type = resolvedIntrinsicOverload.Value.Type.ReturnType;
            }
            // A method of that name was found, but the call doesn't fit it: that error says why
            else if (table.Errors.Count == errorCount)
            {
                table.AddError(new(Info, intrinsicFailure switch
                {
                    IntrinsicLookupFailure.NotImplemented => string.Format(SDSLErrorMessages.SDSL0111, $"{MemberCallBaseType}.{Name}"),
                    IntrinsicLookupFailure.UnknownName when MemberCallBaseType != null => string.Format(SDSLErrorMessages.SDSL0109, Name, MemberCallBaseType),
                    IntrinsicLookupFailure.UnknownName when functionSymbol == null => string.Format(SDSLErrorMessages.SDSL0110, Name),
                    IntrinsicLookupFailure.NoMatchingOverload => string.Format(SDSLErrorMessages.SDSL0162, FormatSignature(Name, argumentTypes), $" {Name} is an intrinsic: check the number and types of its arguments."),
                    _ => string.Format(SDSLErrorMessages.SDSL0162, FormatSignature(Name, argumentTypes), $" {Name} is not a method."),
                }));
            }
            // The call doesn't fit the only signature, but the result type is known: the code around it can still be checked
            else if (functionSymbol?.Type is FunctionType mismatchedFunctionType)
            {
                Type = mismatchedFunctionType.ReturnType;
            }
        }

        ResolvedFunctionSymbol = functionSymbol;
    }

    public void ProcessParameterSymbols(SymbolTable table, FunctionType? functionType = null)
    {
        for (var index = 0; index < Arguments.Values.Count; index++)
        {
            var parameter = Arguments.Values[index];
            var parameterExpectedType = functionType?.ParameterTypes[index].Type;
            parameter.ProcessSymbol(table, parameterExpectedType);
        }
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        var functionSymbol = resolvedIntrinsicOverload != null ? null : ShaderDefinition.ImportSymbol(table, context, ResolvedFunctionSymbol!);
        var functionType = resolvedIntrinsicOverload != null ? resolvedIntrinsicOverload.Value.Type : (FunctionType)functionSymbol!.Type;

        Span<int> compiledParams = stackalloc int[functionType.ParameterTypes.Count];

        ProcessInputArguments(table, compiler, functionType, compiledParams, functionSymbol?.MethodDefaultParameters);

        SpirvValue result;
        if (resolvedIntrinsicOverload != null)
        {
            // Storage buffers need the pointer for OpAccessChain / OpArrayLength, not the loaded struct value
            SpirvValue? @this = MemberCall != null
                ? (MemberCallBaseType is ByteAddressBufferType or StructuredBufferType ? MemberCall.Value : builder.AsValue(context, MemberCall.Value))
                : null;
            result = IntrinsicCallHelper.CompileIntrinsic(table, compiler, resolvedIntrinsicCompiler!, resolvedIntrinsicNamespace!, Name.Name, resolvedIntrinsicOverload.Value, @this, compiledParams, Info);
        }
        else
        {
            if (functionSymbol is null)
                throw new InvalidOperationException();

            int? instance = null;
            if (MemberCall != null)
            {
                instance = MemberCall.Value.Id;
            }
            else if (functionSymbol.MemberAccessWithImplicitThis is { } thisType)
            {
                instance = builder.Insert(new OpThisSDSL(context.Bound++)).ResultId;
            }

            if (instance is int instanceId)
                // Note: we make a copy to not mutate original
                functionSymbol = functionSymbol with { IdRef = builder.Insert(new OpMemberAccessSDSL(context.GetOrRegister(functionType), context.Bound++, instanceId, functionSymbol.IdRef)).ResultId };

            // Track when a stage method references non-stage members (without composition qualifier).
            // This forces the shader to be fully imported at root level instead of stage-only during mixin.
            if (builder.CurrentFunction is { IsStage: true } && !functionSymbol.Id.IsStage && MemberCall == null)
            {
                var calleeOwner = functionSymbol.OwnerType;
                if (calleeOwner != null && calleeOwner != table.CurrentShader)
                {
                    // Parent shader: mark its OpMixinInheritSDSL with NeedsFullImport
                    foreach (var inst in context)
                    {
                        if (inst.Op == Spirv.Specification.Op.OpMixinInheritSDSL && (OpMixinInheritSDSL)inst is { } inherit
                            && table.ResolveShader(inherit.Shader) is { } lss && lss.Name == calleeOwner.Name)
                        {
                            inherit.Flags |= Spirv.Specification.MixinInheritFlagsMask.NeedsFullImport;
                            break;
                        }
                    }
                }
                else
                {
                    // Self: mark current function
                    builder.CurrentFunction = builder.CurrentFunction.Value with { ReferencesNonStageMembers = true };
                }
                table.AddInfo(new(Info, $"Stage method '{table.CurrentShader?.Name}.{builder.CurrentFunction.Value.Name}' references non-stage method '{calleeOwner?.Name ?? "?"}.{Name}'. This will cause the shader to be fully imported at root level instead of stage-only when used in a composition."));
            }

            result = builder.CallFunction(table, context, functionSymbol, [.. compiledParams]);
        }

        ProcessOutputArguments(table, compiler, functionType, compiledParams);

        return result;
    }

    protected void ProcessInputArguments(SymbolTable table, CompilerUnit compiler, FunctionType functionType, Span<int> compiledParams, MethodSymbolDefaultParameters? methodDefaultParameters = null)
    {
        var (builder, context) = compiler;

        if (Arguments.Values.Count > functionType.ParameterTypes.Count)
            throw new InvalidOperationException($"Function {Name} was called with {Arguments.Values.Count} arguments but only {functionType.ParameterTypes.Count} expected");

        for (int i = 0; i < Arguments.Values.Count; i++)
        {
            // Wrap param in proper pointer type (function)
            var paramDefinition = functionType.ParameterTypes[i];

            // Note: "in" is implicit, so we match in all cases except if out
            var inOutFlags = paramDefinition.Modifiers & ParameterModifiers.InOut;

            if (paramDefinition.Type is PointerType pointerParamType)
            {
                if (IsPassedByPointer(paramDefinition))
                {
                    // `InterlockedMax(buffer[i], ...)`: indexing a typed buffer yields the texel's
                    // value, never a pointer to it, so the atomic has nothing to operate on. Ask
                    // for the texel pointer instead - the one instruction that produces one.
                    if (paramDefinition.Modifiers == ParameterModifiers.Ref
                        && Arguments.Values[i] is AccessorChainExpression accessorChain
                        && accessorChain.TryCompileAsTexelPointer(table, compiler, out var texelPointer))
                    {
                        compiledParams[i] = texelPointer.Id;
                        continue;
                    }

                    var paramPointer = Arguments.Values[i].Compile(table, compiler);
                    if (context.ReverseTypes[paramPointer.TypeId] is not PointerType)
                        table.AddError(new(Arguments.Values[i].Info,
                            $"'ref' parameter at index {i} requires an l-value (pointer), but got {context.ReverseTypes[paramPointer.TypeId]}"));
                    compiledParams[i] = paramPointer.Id;
                }
                else
                {
                    // Fallback for out/inout: copy-in/copy-out via function-local variable
                    var paramVariable = context.Bound++;
                    builder.AddFunctionVariable(context.GetOrRegister(paramDefinition.Type), paramVariable);

                    if (inOutFlags != ParameterModifiers.Out)
                    {
                        var paramSource = Arguments.Values[i].CompileAsValue(table, compiler, paramDefinition.Type.GetValueType());

                        // Convert type (if necessary)
                        var paramExpectedValueType = paramDefinition.Type;
                        if (paramExpectedValueType is PointerType pointerType)
                            paramExpectedValueType = pointerType.BaseType;
                        paramSource = builder.Convert(context, paramSource, paramExpectedValueType);

                        builder.Insert(new OpStore(paramVariable, paramSource.Id, null, []));
                    }

                    compiledParams[i] = paramVariable;
                }
            }
            else
            {
                if ((inOutFlags & ParameterModifiers.Out) != 0)
                    throw new InvalidOperationException($"Function {Name} has an out parameter at index {i} but it's not a pointer type");

                var paramSource = Arguments.Values[i].CompileAsValue(table, compiler, paramDefinition.Type.GetValueType());
                paramSource = builder.Convert(context, paramSource, paramDefinition.Type);
                compiledParams[i] = paramSource.Id;
            }
        }

        // Find default parameters decoration (if any)
        var missingParameters = functionType.ParameterTypes.Count - Arguments.Values.Count;
        var defaultParameters = 0;
        if (missingParameters > 0 && methodDefaultParameters is { } methodDefaultParametersValue)
        {
            // Is there enough parameters now?
            if (missingParameters <= methodDefaultParametersValue.DefaultValues.Length)
            {
                // Import missing parameters
                for (int i = 0; i < missingParameters; ++i)
                {
                    var paramDefinition = functionType.ParameterTypes[Arguments.Values.Count + i];

                    var expr = methodDefaultParametersValue.DefaultValues[^(missingParameters - i)];
                    var source = expr.Emit(context);

                    var paramVariable = context.Bound++;
                    builder.AddFunctionVariable(context.GetOrRegister(paramDefinition.Type), paramVariable);
                    builder.Insert(new OpStore(paramVariable, source, null, []));

                    compiledParams[Arguments.Values.Count + i] = paramVariable;
                }
                missingParameters = 0;
            }
        }

        if (missingParameters > 0)
            throw new InvalidOperationException($"Function {Name} was called with {Arguments.Values.Count} arguments but there was {(defaultParameters > 0 ? $"between {functionType.ParameterTypes.Count - defaultParameters} and {functionType.ParameterTypes.Count}" : functionType.ParameterTypes.Count)} expected (methodDefaultParameters={(methodDefaultParameters == null ? "null" : $"[{string.Join(",", methodDefaultParameters.Value.DefaultValues)}]({methodDefaultParameters.Value.DefaultValues.Length} values)")}, missing={missingParameters})");
    }

    /// <summary>
    /// Whether an argument is passed as the caller's pointer instead of being copied into a function-local temporary.
    /// </summary>
    /// <remarks>
    /// Applies to <c>ref</c> parameters (atomics need the actual memory pointer), opaque resources
    /// (SPIR-V forbids OpStore to them), structured and byte address buffers (a runtime array can't be copied; the mixer then
    /// gives each call a copy of the method that uses the buffer itself) and geometry streams (nothing to copy).
    /// Used for both input and output arguments.
    /// </remarks>
    /// <returns>True when the argument is passed as a pointer, false when it is copied.</returns>
    private static bool IsPassedByPointer(FunctionParameter parameter)
        => parameter.Type is PointerType pointerType
            && (parameter.Modifiers == ParameterModifiers.Ref
                || pointerType.BaseType.IsOpaqueResource()
                || pointerType.BaseType is StructuredBufferType or ByteAddressBufferType
                || pointerType.BaseType is GeometryStreamType);

    private static bool IsWritableSwizzle(Expression argument) => argument switch
    {
        AccessorChainExpression chain => chain.IsWritableSwizzle(),
        ParenthesisExpression parenthesis => IsWritableSwizzle(parenthesis.Expression),
        _ => false,
    };

    protected void ProcessOutputArguments(SymbolTable table, CompilerUnit compiler, FunctionType functionType, Span<int> compiledParams)
    {
        var (builder, context) = compiler;

        for (int i = 0; i < Arguments.Values.Count; i++)
        {
            var paramDefinition = functionType.ParameterTypes[i];
            if (paramDefinition.Modifiers.HasFlag(ParameterModifiers.Out) && !IsPassedByPointer(paramDefinition))
            {
                var paramDefinitionType = (PointerType)paramDefinition.Type;
                var paramVariable = compiledParams[i];
                var argument = Arguments.Values[i];
                if (argument.Type is not PointerType)
                {
                    // A swizzle (IsWritableSwizzle): the value is written through it, after conversion to its type
                    var loadedValue = builder.Insert(new OpLoad(context.GetOrRegister(paramDefinitionType.BaseType), context.Bound++, paramVariable, null, []));
                    argument.SetValue(table, compiler, builder.Convert(context, new(loadedValue.ResultId, loadedValue.ResultType), argument.Type!));
                    continue;
                }

                var paramTarget = argument.Compile(table, compiler, paramDefinitionType);
                var paramTargetType = (PointerType)context.ReverseTypes[paramTarget.TypeId];

                // As in HLSL, the value is converted to the argument's type (an int receiving an out uint)
                var loadedResult = builder.Insert(new OpLoad(context.GetOrRegister(paramDefinitionType.BaseType), context.Bound++, paramVariable, null, []));
                var convertedResult = builder.Convert(context, new(loadedResult.ResultId, loadedResult.ResultType), paramTargetType.BaseType);
                builder.Insert(new OpStore(paramTarget.Id, convertedResult.Id, null, []));
            }
        }
    }

    // Note: int.MaxValue means incompatible
    public static int OverloadScore(FunctionType functionType, int defaultParameters, SymbolType[] argumentTypes)
    {
        // Check argument count
        if (argumentTypes.Length > functionType.ParameterTypes.Count || argumentTypes.Length < functionType.ParameterTypes.Count - defaultParameters)
            return int.MaxValue;

        // Check if argument can be converted
        var score = 0;
        for (var index = 0; index < argumentTypes.Length; index++)
        {
            var argumentType = argumentTypes[index];
            var parameter = functionType.ParameterTypes[index];

            // out/inout parameters require a writable reference (PointerType)
            if ((parameter.Modifiers & ParameterModifiers.Out) != 0)
            {
                if (argumentType is not PointerType)
                    return int.MaxValue;
            }

            var argScore = SpirvBuilder.CanConvertScore(argumentType.GetValueType(), parameter.Type.GetValueType());
            if (argScore == int.MaxValue)
                return int.MaxValue;

            score += argScore;
        }

        // method with fewer optional parameters that need to be filled in by default values is generally preferred
        score += functionType.ParameterTypes.Count - argumentTypes.Length;

        return score;
    }

    private bool TryResolveFunctionSymbol(SymbolTable table, SymbolType[] argumentTypes, [MaybeNullWhen(false)] out Symbol functionSymbol)
    {
        // Note: for now, TypeId 0 is used for this/base; let's improve that later
        if (MemberCallBaseType is ShaderSymbol shaderSym && table.ResolveShader(shaderSym) is { } loadedShaderSymbol)
        {
            if (!loadedShaderSymbol.TryResolveSymbol(Name, out functionSymbol))
            {
                functionSymbol = default;
                table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0109, Name, loadedShaderSymbol.Name)));
                return false;
            }
        }
        else
        {
            if (!table.TryResolveSymbol(Name, out functionSymbol))
                return false;
        }

        // Choose appropriate method to call
        // We just care about overload (different signature), not override (base/this/most derived) as this will be resolved in ShaderMixer later
        if (functionSymbol.Type is FunctionGroupType)
        {
            var accessibleMethods = functionSymbol.GroupMembers
                // Rank overloads like DXC
                .Select(x => (Score: RankOverload((FunctionType)x.Type, x.MethodDefaultParameters?.DefaultValues.Length ?? 0, argumentTypes), Symbol: x))
                // Remove non-applicable methods
                .Where(x => x.Score != null)
                // Group by signature/score (we assume method with exact same signature means they are overriding each other, but we might need to do a better check using override info)
                .GroupBy(x => (x.Score, x.Symbol.Type))
                // Sort by best match (score)
                .OrderBy(x => x.Key.Score)
                .ToList();

            if (accessibleMethods.Count == 0)
            {
                table.AddError(new(Info, FormatNoOverloadError(functionSymbol.GroupMembers, argumentTypes)));
                return false;
            }

            // Check if there is an ambiguous call (multiple method groups with the lowest score)
            if (accessibleMethods.Count > 1 && accessibleMethods[0].Key.Score == accessibleMethods[1].Key.Score)
            {
                var ambiguous = accessibleMethods.Where(g => g.Key.Score == accessibleMethods[0].Key.Score).Select(g => g.First().Symbol);
                table.AddError(new(Info, FormatAmbiguousError(ambiguous, argumentTypes)));
                return false;
            }

            // Note: actual override (base/this) will be reevaluted during ShaderMixer, but overload (different signature) won't be changed
            // So we just pick the method with the lowest score
            var selected = accessibleMethods[0].Select(x => x.Symbol).ToList();
            functionSymbol = selected[0];

            // Unrelated shaders declare this signature: they are different methods, and the call has to name one
            var origins = selected.Select(x => x.Origin).Distinct().ToList();
            if (origins.Count > 1)
            {
                // base.Name() in an override of Name is the method it overrides
                if (IsBaseCall && table.CurrentMethod is { } caller && caller.Id.Name == Name.Name && caller.Type == functionSymbol.Type
                    && selected.Find(x => x.Origin == caller.Origin && x != caller) is { } overridden)
                {
                    functionSymbol = overridden;
                }
                else
                {
                    table.AddError(new(Info, FormatSeveralOriginsError(table, origins!, (FunctionType)functionSymbol.Type)));
                    return false;
                }
            }
        }
        // An argument without type already has its error
        else if (functionSymbol.Type is FunctionType singleFunctionType && !argumentTypes.Contains(null))
        {
            var defaultParameters = functionSymbol.MethodDefaultParameters?.DefaultValues.Length ?? 0;
            if (RankOverload(singleFunctionType, defaultParameters, argumentTypes) == null)
            {
                table.AddError(new(Info, FormatCallError(singleFunctionType, defaultParameters, argumentTypes)));
                return false;
            }
        }

        return functionSymbol.Type is FunctionType;
    }

    public override string ToString()
    {
        return $"{Name}({string.Join(", ", Arguments)})";
    }
}

public abstract class UnaryExpression(Expression expression, Operator op, TextLocation info) : Expression(info)
{
    public Expression Expression { get; set; } = expression;
    public Operator Operator { get; set; } = op;
}

public partial class PrefixExpression(Operator op, Expression expression, TextLocation info) : UnaryExpression(expression, op, info)
{
    private object? foldedValue;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        // -(1 / 2) is folded as a whole, like the operation it applies to
        if (LiteralFolding.TryFold(this, out var folded))
        {
            (var foldedType, foldedValue) = LiteralFolding.ToConstant(folded, expectedType);
            Type = foldedType;
            return;
        }
        foldedValue = null;

        switch (Operator)
        {
            case Operator.Inc:
            case Operator.Dec:
                Expression.ProcessSymbol(table, expectedType);
                Type = Expression.ValueType;
                break;
            case Operator.Not:
                // As in C++, !x is x == 0: a bool for each component
                Expression.ProcessSymbol(table);
                Type = Expression.ValueType!.WithElementType(ScalarType.Boolean);
                break;
            case Operator.BitwiseNot:
            case Operator.Plus:
            case Operator.Minus:
                Expression.ProcessSymbol(table, expectedType);
                Type = PromoteBoolean(Expression.ValueType!);
                break;
            default:
                table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0111, $"Prefix operator {Operator}")));
                break;
        }
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        if (foldedValue != null)
            return compiler.Context.CompileConstant(Type!, foldedValue);

        var (builder, context) = compiler;
        var expression = Expression.Compile(table, compiler);
        var type = Expression.Type;

        // Depending on the operator, we might need the pointer type
        var isPointer = Expression.Type is PointerType;

        var valueType = (Expression.Type is PointerType pointerType)
            ? pointerType.BaseType
            : type;

        var valueExpression = isPointer
            ? compiler.Builder.AsValue(compiler.Context, expression)
            : expression;

        // As in HLSL, +b, -b and ~b compute on int
        if (Operator is Operator.Plus or Operator.Minus or Operator.BitwiseNot && valueType.GetElementType() is ScalarType { Type: Scalar.Boolean })
        {
            valueType = PromoteBoolean(valueType);
            valueExpression = builder.Convert(context, valueExpression, valueType);
        }

        if (valueType is MatrixType matrixType && Operator is Operator.Plus or Operator.Minus)
        {
            if (Operator == Operator.Plus)
                return valueExpression;

            // OpFNegate / OpSNegate take a scalar or a vector: negate each column
            var columnType = new VectorType(matrixType.BaseType, matrixType.Rows);
            var columnTypeId = context.GetOrRegister(columnType);
            Span<int> columns = stackalloc int[matrixType.Columns];
            for (var i = 0; i < matrixType.Columns; i++)
            {
                var column = builder.Insert(new OpCompositeExtract(columnTypeId, context.Bound++, valueExpression.Id, [i])).ResultId;
                columns[i] = matrixType.BaseType.IsFloating()
                    ? builder.Insert(new OpFNegate(columnTypeId, context.Bound++, column)).ResultId
                    : builder.Insert(new OpSNegate(columnTypeId, context.Bound++, column)).ResultId;
            }
            return new(builder.InsertData(new OpCompositeConstruct(valueExpression.TypeId, context.Bound++, [.. columns])));
        }

        if (valueType is ScalarType or VectorType)
        {
            switch (Operator)
            {
                case Operator.Inc:
                case Operator.Dec:
                    {
                        // Not supported yet
                        if (!isPointer)
                            throw new InvalidOperationException($"Can't use increment/decrement expression on non-pointer expression {Expression}");

                        // Use integer so that it gets converted to proper type according to expression type
                        var constant1 = context.CompileConstant(1);
                        var result = builder.BinaryOperation(table, context, valueExpression, Operator switch
                        {
                            Operator.Inc => Operator.Plus,
                            Operator.Dec => Operator.Minus,
                            _ => throw new NotSupportedException($"Unsupported prefix operator {Operator}"),
                        }, constant1, Info);

                        // We store the modified value back in the variable
                        builder.Insert(new OpStore(expression.Id, result.Id, null, []));

                        Type = type;
                        return expression;
                    }
                case Operator.Not:
                    {
                        Type = valueType.WithElementType(ScalarType.Boolean);
                        if (valueType.GetElementType() is not ScalarType { Type: Scalar.Boolean })
                            return builder.BinaryOperation(table, context, valueExpression, Operator.Equals, context.CreateDefaultConstantComposite(valueType), Info);
                        var result = builder.Insert(new OpLogicalNot(valueExpression.TypeId, context.Bound++, valueExpression.Id));
                        return new(result.ResultId, result.ResultType);
                    }
                case Operator.Plus:
                    // The value, never the variable: +x can't be assigned to
                    Type = valueType;
                    return valueExpression;
                case Operator.Minus:
                    {
                        var result = valueType.GetElementType() switch
                        {
                            var elementType when elementType.IsFloating() => builder.InsertData(new OpFNegate(valueExpression.TypeId, context.Bound++, valueExpression.Id)),
                            var elementType when elementType.IsInteger() => builder.InsertData(new OpSNegate(valueExpression.TypeId, context.Bound++, valueExpression.Id)),
                            _ => throw new NotSupportedException($"Unsupported type {valueType} for unary minus operator"),
                        };
                        Type = valueType;
                        return new(result);
                    }
                case Operator.BitwiseNot:
                    {
                        if (!valueType.GetElementType().IsInteger())
                            throw new InvalidOperationException($"Bitwise not operator requires an integer type, got {valueType}");
                        var result = builder.InsertData(new OpNot(valueExpression.TypeId, context.Bound++, valueExpression.Id));
                        Type = valueType;
                        return new(result);
                    }
                default:
                    throw new NotImplementedException($"unary operator {Operator} is not implemented");
            }
        }
        else
        {
            throw new NotImplementedException();
        }
    }

    // bool, bool2... become int, int2...
    private static SymbolType PromoteBoolean(SymbolType type)
        => type.GetElementType() is ScalarType { Type: Scalar.Boolean } ? type.WithElementType(ScalarType.Int) : type;

    public override string ToString() => $"{Operator.ToSymbol()}{Expression}";
}

public partial class CastExpression(TypeName typeName, Operator op, Expression expression, TextLocation info) : PrefixExpression(op, expression, info)
{
    public TypeName TypeName { get; set; } = typeName;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        TypeName.ProcessSymbol(table);
        Expression.ProcessSymbol(table, expectedType);
        Type = TypeName.Type;
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;
        TypeName.ProcessSymbol(table);
        var castType = TypeName.Type!;
        var value = Expression.CompileAsValue(table, compiler);

        Type = castType;

        // HLSL zero-initialization idiom: (StructType)0
        if (castType is StructType)
        {
            if (Expression is IntegerLiteral { Value: 0 })
                return context.CreateDefaultConstantComposite(castType);
            throw new NotImplementedException($"Can't cast from {Expression.ValueType} to {castType} (only (StructType)0 zero-initialization is supported)");
        }

        return builder.Convert(context, value, castType);
    }

    public override string ToString() => $"({TypeName}){Expression}";
}


public partial class IndexerExpression(Expression index, TextLocation info) : Expression(info)
{
    public Expression Index { get; set; } = index;

    // Used only in AccessChainExpression
    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null) => throw new NotImplementedException();
    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler) => throw new NotImplementedException();
    public override string ToString()
    {
        return $"[{Index}]";
    }
}

public partial class PostfixIncrement(Operator op, TextLocation info) : Expression(info)
{
    public Operator Operator { get; set; } = op;

    // Used only in AccessChainExpression
    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null) => throw new NotImplementedException();
    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler) => throw new NotImplementedException();
    public override string ToString()
    {
        return $"{Operator.ToSymbol()}";
    }
}

public partial class AccessorChainExpression(Expression source, TextLocation info) : Expression(info)
{
    public Expression Source { get; set; } = source;
    public List<Expression> Accessors { get; set; } = [];

    private SpirvValue[]? intermediateValues;

    /// <summary>
    /// Compiles a trailing <c>buffer[i]</c> or <c>texture[uv]</c> into an <c>OpImageTexelPointer</c> for use by atomics.
    /// </summary>
    /// <remarks>
    /// A typed buffer or a read-write texture is a storage image, so normal indexing produces an image read/write; atomics
    /// need a pointer, and OpImageTexelPointer results may only be consumed by atomics, hence this
    /// is only used on the <c>ref</c> argument path. Returns false when the chain is not a buffer or texture index.
    /// </remarks>
    public bool TryCompileAsTexelPointer(SymbolTable table, CompilerUnit compiler, out SpirvValue texelPointer)
    {
        texelPointer = default;

        if (Accessors.Count == 0 || Accessors[^1] is not IndexerExpression indexer)
            return false;

        var lastIndex = Accessors.Count - 1;
        var baseType = lastIndex > 0 ? Accessors[lastIndex - 1].Type : Source.Type;
        var (texelType, coordinateType) = baseType switch
        {
            PointerType { BaseType: BufferType bufferType } => (bufferType.BaseType, (SymbolType)ScalarType.Int),
            PointerType { BaseType: TextureType { Sampled: 2 } texture } => (texture.ReturnType,
                texture.CoordinateDimension == 1 ? ScalarType.Int : new VectorType(ScalarType.Int, texture.CoordinateDimension)),
            _ => default,
        };

        // Image atomics are only defined on 32-bit integer texels, which is also the only case
        // where the image declares a format - see SpirvContext.GetStorageImageFormat.
        if (texelType is not ScalarType { Type: Scalar.UInt or Scalar.Int })
            return false;

        var (builder, context) = compiler;

        // Fills intermediateValues, and is cached, so this is the walk the caller would have done.
        CompileHelper(table, compiler);

        // The image operand stays a pointer to the image; it must not be loaded into a value.
        var image = intermediateValues![lastIndex];
        var coordinate = builder.Convert(context, indexer.Index.CompileAsValue(table, compiler), coordinateType);
        var pointerType = new PointerType(texelType, Specification.StorageClass.Image);

        var instruction = builder.Insert(new OpImageTexelPointer(
            context.GetOrRegister(pointerType), context.Bound++,
            image.Id, coordinate.Id, context.CompileConstant((int)0).Id));

        texelPointer = new SpirvValue(instruction.ResultId, instruction.ResultType);
        return true;
    }

    /// <summary>
    /// Whether this chain is a swizzle value that <see cref="SetValue"/> can write: swizzles of a variable, each element once.
    /// </summary>
    internal bool IsWritableSwizzle()
    {
        if (Type is null or PointerType)
            return false;

        for (var i = Accessors.Count - 1; i >= 0; --i)
        {
            var baseType = i > 0 ? Accessors[i - 1].Type : Source.Type;
            var isSwizzle = (baseType?.GetValueType(), Accessors[i]) switch
            {
                (MatrixType m, Identifier id) => id.IsMatrixSwizzle(m, out var swizzles) && swizzles.Distinct().Count() == swizzles.Count,
                (VectorType, Identifier id) => id.IsVectorSwizzle() && id.Name.Distinct().Count() == id.Name.Length,
                _ => false,
            };
            if (!isSwizzle)
                return false;
            if (baseType is PointerType)
                return true;
        }

        return false;
    }

    public override void SetValue(SymbolTable table, CompilerUnit compiler, SpirvValue rvalue)
    {
        var (builder, context) = compiler;

        // Compute the l-value (and all its intermediate values)
        CompileHelper(table, compiler);

        // Only things left should be:
        // - RWBuffer/Texture setters
        // - Swizzles

        // Process from end
        Span<int> shuffleBuffer = stackalloc int[4]; // max vector size
        for (var i = Accessors.Count - 1; i >= 0; --i)
        {
            var accessor = Accessors[i];
            var currentValueType = i > 0 ? Accessors[i - 1].Type : Source.Type;
            var resultValueType = Accessors[i].Type;
            var lvalueBase = intermediateValues![1 + i - 1];
            var lvalueResult = intermediateValues[1 + i];

            // if lvalue is a pointer, we can simply assign to it
            if (resultValueType is PointerType)
            {
                var expectedType = (PointerType)context.ReverseTypes[lvalueResult.TypeId];
                rvalue = builder.Convert(context, rvalue, expectedType.BaseType);
                builder.Insert(new OpStore(lvalueResult.Id, rvalue.Id, null, []));
                return;
            }

            switch (currentValueType, accessor)
            {
                case (PointerType { BaseType: BufferType bufferType }, IndexerExpression indexer):
                    {
                        var resultType = new VectorType(bufferType.BaseType.GetElementType(), 4);
                        var buffer = builder.AsValue(context, lvalueBase);

                        var location = indexer.Index.CompileAsValue(table, compiler);
                        location = builder.Convert(context, location, ScalarType.Int);
                        var bufferValue = builder.Convert(context, rvalue, resultType);
                        builder.Insert(new OpImageWrite(buffer.Id, location.Id, bufferValue.Id, null, []));
                        // We stop there
                        return;
                    }
                // ImageWrite
                case (PointerType { BaseType: TextureType textureType }, IndexerExpression indexer):
                    {
                        var resultType = textureType.ReturnType;
                        var image = builder.AsValue(context, lvalueBase);

                        var imageCoordValue = ConvertTexCoord(context, builder, textureType, indexer.Index.CompileAsValue(table, compiler), ScalarType.Int);
                        var texelValue = builder.Convert(context, rvalue, resultType);
                        builder.Insert(new OpImageWrite(image.Id, imageCoordValue.Id, texelValue.Id, null, []));
                        // We stop there
                        return;
                    }
                case (PointerType { BaseType: MatrixType } or MatrixType, Identifier { Name: var swizzle } id) when id.IsMatrixSwizzle((MatrixType)currentValueType.GetValueType(), out var swizzles):
                    {
                        if (swizzles.Distinct().Count() != swizzles.Count)
                        {
                            table.AddError(new(id.Info, string.Format(SDSLErrorMessages.SDSL0145, swizzle)));
                            return;
                        }

                        // Same shape as a vector swizzle: insert each written element into the matrix, which becomes the value to assign
                        var matrixType = (MatrixType)currentValueType.GetValueType();
                        var matrix = currentValueType is PointerType
                            ? new SpirvValue(builder.InsertData(new OpLoad(context.GetOrRegister(matrixType), context.Bound++, lvalueBase.Id, null, [])))
                            : lvalueBase;
                        // A scalar is copied to every written element
                        rvalue = builder.Convert(context, rvalue, matrixType.BaseType.GetVectorOrScalar(swizzles.Count));
                        for (var j = 0; j < swizzles.Count; j++)
                        {
                            var element = swizzles.Count == 1
                                ? rvalue.Id
                                : builder.Insert(new OpCompositeExtract(context.GetOrRegister(matrixType.BaseType), context.Bound++, rvalue.Id, [j])).ResultId;
                            // (Column, Row) as the read path extracts them: the HLSL row is the SPIR-V column
                            matrix = new(builder.InsertData(new OpCompositeInsert(context.GetOrRegister(matrixType), context.Bound++, element, matrix.Id, [swizzles[j].Column, swizzles[j].Row])));
                        }
                        rvalue = matrix;
                        break;
                    }
                case (PointerType { BaseType: VectorType or ScalarType } or VectorType or ScalarType, Identifier { Name: var swizzle } id) when id.IsVectorSwizzle():
                    // Swizzle: we transform the value to assign accordingly
                    if (swizzle.Distinct().Count() != swizzle.Length)
                    {
                        table.AddError(new(id.Info, string.Format(SDSLErrorMessages.SDSL0145, swizzle)));
                        return;
                    }

                    // We load the original value (if pointer)
                    var lvalueType = currentValueType;
                    if (lvalueType is PointerType p)
                    {
                        lvalueBase = new(builder.InsertData(new OpLoad(context.GetOrRegister(p.BaseType), context.Bound++, lvalueBase.Id, null, [])));
                        lvalueType = p.BaseType;
                    }

                    // Shuffle with new data
                    switch (lvalueType)
                    {
                        // One element of a vector value (`m._m01_m02.y = x`; on a pointer it is an access chain instead)
                        case VectorType v when swizzle.Length == 1:
                            rvalue = builder.Convert(context, rvalue, v.BaseType);
                            rvalue = new(builder.InsertData(new OpCompositeInsert(context.GetOrRegister(lvalueType), context.Bound++, rvalue.Id, lvalueBase.Id, [ConvertSwizzle(swizzle[0])])));
                            break;
                        case VectorType v:
                            var shuffleIndices = shuffleBuffer[..v.Size];
                            // Default: lvalue
                            for (int j = 0; j < v.Size; ++j)
                                shuffleIndices[j] = j;
                            // Update using swizzle target (from 2nd new value vector)
                            for (int j = 0; j < swizzle.Length; ++j)
                                shuffleIndices[ConvertSwizzle(swizzle[j])] = v.Size + j;
                            // Compute the rvalue at this step (by possibly combining with lvalue if not writing every component)
                            rvalue = new(builder.InsertData(new OpVectorShuffle(context.GetOrRegister(lvalueType), context.Bound++, lvalueBase.Id, rvalue.Id, new(shuffleIndices))));
                            break;
                        default:
                            throw new NotImplementedException();
                    }
                    break;
            }
        }

        // Need to assign to Source
        if (Source.Type is PointerType expectedType2)
        {
            rvalue = builder.Convert(context, rvalue, expectedType2.BaseType);
            builder.Insert(new OpStore(intermediateValues![0].Id, rvalue.Id, null, []));
            return;
        }

        // We should not reach this point (unless we can't write back to lvalue)
        ThrowErrorOnLValue();
    }

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        ResolveThisMember(table);
        CheckQualifierIsNotAMember(table);

        // A composition is used through its members: Color.Compute()
        Source.AllowComposition = true;
        Source.ProcessSymbol(table);
        var currentValueType = Source.Type;

        CompileHelper(table, null);
        CheckNotCompositionValue();
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        return CompileHelper(table, compiler);
    }

    /// <summary>
    /// <c>this.X</c> (X a variable or a composition) continues from the member X, resolved among the shader's members only.
    /// </summary>
    /// <remarks>
    /// A stage member is shared by every instance, and a variable is not overridden: <c>this.X</c> on the first and
    /// <c>base.X</c> on any variable are errors (SDSL0192). Method calls (<c>this.M()</c>, <c>base.M()</c>) are not changed.
    /// </remarks>
    private void ResolveThisMember(SymbolTable table)
    {
        if (Source is not Identifier { Name: "this" or "base" } qualifier || Accessors.Count == 0 || Accessors[0] is not Identifier member
            || table.CurrentShader is not { } shader)
            return;

        if (!shader.TryResolveSymbol(member.Name, out var symbol) || symbol.Id.Kind is not (SymbolKind.Variable or SymbolKind.Composition or SymbolKind.CBuffer or SymbolKind.TBuffer or SymbolKind.RGroup))
            throw new StatementCompileException(new(member.Info, string.Format(SDSLErrorMessages.SDSL0112, member.Name, qualifier.Name, shader.Name)));
        if (qualifier.Name == "base")
            throw new StatementCompileException(new(Info, string.Format(SDSLErrorMessages.SDSL0192, qualifier.Name, member.Name, "a variable, which is not overridden")));
        // A cbuffer member's symbol refers to its cbuffer, which has the flag
        if (symbol.Id.IsStage || (symbol.OwnerType ?? shader).Variables.Any(v => v.Symbol.IdRef == symbol.IdRef && (v.Flags & VariableFlagsMask.Stage) != 0))
            throw new StatementCompileException(new(Info, string.Format(SDSLErrorMessages.SDSL0192, qualifier.Name, member.Name, "a stage member, shared by every instance")));

        Source = new Identifier(member.Name, member.Info) { MemberOnly = true };
        Accessors.RemoveAt(0);
    }

    /// <summary>
    /// <c>X.Method()</c>, where X is a member and also an inherited shader that has the method, could be a call on the member or
    /// the method of that shader: it is an error (SDSL0198).
    /// </summary>
    private void CheckQualifierIsNotAMember(SymbolTable table)
    {
        if (Source is not Identifier { Name: not ("this" or "base" or "streams") } qualifier || Accessors.Count == 0 || Accessors[0] is not MethodCall call
            || table.CurrentShader is not { } shader)
            return;

        if (!shader.TryResolveSymbol(qualifier.Name, out var member) || member.Id.Kind is SymbolKind.Method or SymbolKind.MethodGroup)
            return;

        if (shader.InheritedShaders.Exists(x => x.Name == qualifier.Name && x.TryResolveSymbol(call.Name, out var method) && method.Id.Kind is SymbolKind.Method or SymbolKind.MethodGroup))
            throw new StatementCompileException(new(Info, string.Format(SDSLErrorMessages.SDSL0198, qualifier.Name, call.Name.Name, shader.Name)));
    }

    // Since there are many switch case, we do both ProcessSymbols and Compile in the same functions to make sure to not miss anything (depending on if compiler is set)
    // HLSL converts a floating-point index to an integer (towards zero); SPIR-V indexes with an integer only
    private static SpirvValue CompileIndex(IndexerExpression indexer, SymbolTable table, CompilerUnit compiler)
    {
        var value = indexer.Index.CompileAsValue(table, compiler);
        return compiler.Context.ReverseTypes[value.TypeId].IsFloating() ? compiler.Builder.Convert(compiler.Context, value, ScalarType.Int) : value;
    }

    public SpirvValue CompileHelper(SymbolTable table, CompilerUnit? compiler = null)
    {
        SpirvValue result = default;
        if (compiler != null)
        {
            if (intermediateValues != null)
                return intermediateValues[^1];
            intermediateValues = new SpirvValue[Accessors.Count + 1];

            result = Source.Compile(table, compiler);
            intermediateValues![0] = result;
        }
        else
        {
            Source.ProcessSymbol(table);
        }
        var currentValueType = Source.Type!;

        int accessChainIdCount = 0;
        void PushAccessChainId(Span<int> accessChainIds, int accessChainIndex)
        {
            if (compiler == null)
                throw new InvalidOperationException();
            accessChainIds[accessChainIdCount++] = accessChainIndex;
        }

        void EmitOpAccessChain(Span<int> accessChainIds, int? intermediateValueIndex)
        {
            if (compiler == null)
                throw new InvalidOperationException();
            // Do we need to issue an OpAccessChain?
            if (accessChainIdCount > 0)
            {
                var resultType = compiler.Context.GetOrRegister(currentValueType);
                var accessChain = compiler.Builder.Insert(new OpAccessChain(resultType, compiler.Context.Bound++, result.Id, [.. accessChainIds.Slice(0, accessChainIdCount)]));
                result = new SpirvValue(accessChain.ResultId, resultType);

                if (intermediateValueIndex != null)
                    intermediateValues![1 + intermediateValueIndex.Value] = result;
            }

            accessChainIdCount = 0;
        }

        // If current and next accessors are swizzle, combine them
        void CoalesceSwizzles(int i, SymbolType currentValueType, ref Expression accessor)
        {
            if (i + 1 < Accessors.Count
                && currentValueType is PointerType { BaseType: VectorType or ScalarType } or VectorType or ScalarType
                && Accessors[i] is Identifier { Name: var swizzle1 } id1 && id1.IsVectorSwizzle()
                && Accessors[i + 1] is Identifier { Name: var swizzle2 } id2 && id2.IsVectorSwizzle())
            {
                var vectorOrScalarType = currentValueType is PointerType p ? p.BaseType : currentValueType;

                (var size, ScalarType baseType) = vectorOrScalarType switch
                {
                    ScalarType s => (1, s),
                    VectorType v => (v.Size, v.BaseType),
                    _ => throw new NotSupportedException($"Unsupported type {vectorOrScalarType} for swizzle coalescing"),
                };

                var swizzleIndices = new int[swizzle1.Length];
                for (int j = 0; j < swizzle1.Length; ++j)
                {
                    swizzleIndices[j] = ConvertSwizzle(swizzle1[j]);
                    if (swizzleIndices[j] >= size)
                        throw new InvalidOperationException($"Swizzle {Accessors[i]} is out of bound for expression {ToString(i)} of type {vectorOrScalarType}");
                }

                // Combine swizzles with previous ones
                var newSwizzleIndices = new int[swizzle2.Length];
                for (int j = 0; j < swizzle2.Length; ++j)
                {
                    newSwizzleIndices[j] = swizzleIndices[ConvertSwizzle(swizzle2[j])];
                    if (newSwizzleIndices[j] >= size)
                        throw new InvalidOperationException($"Swizzle {Accessors[i + 1]} is out of bound for expression {ToString(i)} of type {currentValueType}");
                }

                Accessors.RemoveAt(i + 1);
                Span<char> vectorFields = ['x', 'y', 'z', 'w'];
                Span<char> newSwizzle = stackalloc char[swizzle2.Length];
                for (int j = 0; j < swizzle2.Length; ++j)
                {
                    newSwizzle[j] = vectorFields[newSwizzleIndices[j]];
                }

                Accessors[i] = accessor = new Identifier(new(newSwizzle), default);
            }
        }

        // Some accessors push up to 2 values on the stack
        Span<int> accessChainIds = stackalloc int[Accessors.Count * 2];
        Span<int> swizzleBuffer = stackalloc int[4]; // max swizzle length

        for (var i = 0; i < Accessors.Count; ++i)
        {
            var accessor = Accessors[i];

            if (compiler == null)
                CoalesceSwizzles(i, currentValueType, ref accessor);

            switch (currentValueType, accessor)
            {
                case (PointerType { BaseType: BufferType or TextureType } pointerType, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            if (pointerType.BaseType is TextureType indexedTexture)
                                CheckTextureIndex(indexedTexture, indexer, i);

                            // Note: Texture.Load expects one more coordinate
                            // i.e. tex[coord.xy] => tex.Load(int3(coord.xy, 0))
                            var indexerType = pointerType.BaseType is TextureType
                                ? indexer.Index.ValueType!.GetElementType().GetVectorOrScalar(indexer.Index.ValueType!.GetElementCount() + 1)
                                : indexer.Index.ValueType!;

                            if (!IntrinsicCallHelper.TryResolveIntrinsic(table, pointerType.BaseType, "Load", [indexerType], out var resolvedIntrinsic2))
                                throw new InvalidOperationException($"Unable to resolve intrinsic Load for type {pointerType.BaseType}");
                            accessor.Type = resolvedIntrinsic2.Overload.Type.ReturnType;
                            break;
                        }

                        var (builder, context) = compiler;

                        // Emit OpAccessChain with everything so far
                        EmitOpAccessChain(accessChainIds, i - 1);

                        // Note: Texture.Load expects one more coordinate
                        // i.e. tex[coord.xy] => tex.Load(int3(coord.xy, 0))
                        var indexerType2 = pointerType.BaseType is TextureType
                            ? indexer.Index.ValueType!.GetElementType().GetVectorOrScalar(indexer.Index.ValueType!.GetElementCount() + 1)
                            : indexer.Index.ValueType!;

                        if (!IntrinsicCallHelper.TryResolveIntrinsic(table, pointerType.BaseType, "Load", [indexerType2], out var resolvedIntrinsic))
                            throw new InvalidOperationException($"Unable to resolve intrinsic Load for type {pointerType.BaseType}");

                        // Generate Load parameter
                        var indexValue = indexer.Index.CompileAsValue(table, compiler);
                        var texcoordType = resolvedIntrinsic.Overload.Type.ParameterTypes[0].Type;
                        if (pointerType.BaseType is TextureType)
                        {
                            var texcoordSize = texcoordType.GetElementCount();
                            var inputSize = context.ReverseTypes[indexValue.TypeId].GetElementCount();

                            if (texcoordSize > inputSize)
                            {
                                // Intrinsic expects more components than input (e.g. Texture2D.Load takes int3 = coord + LOD)
                                // Decompose input coord, append LOD=0, recompose
                                Span<int> values = stackalloc int[texcoordSize];
                                var sourceElementType = context.ReverseTypes[indexValue.TypeId].GetElementType();
                                var targetElementType = texcoordType.GetElementType();
                                for (int j = 0; j < inputSize; ++j)
                                {
                                    var extractedValue = new SpirvValue(builder.InsertData(new OpCompositeExtract(context.GetOrRegister(sourceElementType), context.Bound++, indexValue.Id, [j])));
                                    values[j] = builder.Convert(context, extractedValue, targetElementType).Id;
                                }
                                for (int j = inputSize; j < texcoordSize; ++j)
                                    values[j] = context.CompileConstant((int)0).Id;
                                indexValue = new(builder.InsertData(new OpCompositeConstruct(context.GetOrRegister(texcoordType), context.Bound++, [.. values])));
                            }
                            else
                            {
                                // No extra components needed (e.g. RWTexture2D.Load takes int2 directly)
                                indexValue = builder.Convert(context, indexValue, texcoordType);
                            }
                        }
                        else
                        {
                            indexValue = builder.Convert(context, indexValue, texcoordType);
                        }

                        result = resolvedIntrinsic.Compiler.CompileIntrinsic(table, compiler, resolvedIntrinsic.Namespace, "Load", resolvedIntrinsic.Overload.Type, builder.AsValue(context, result), [indexValue.Id], Info);
                        accessor.Type = resolvedIntrinsic.Overload.Type.ReturnType;

                        break;
                    }
                case (PointerType { BaseType: StructuredBufferType bufferType }, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(bufferType.BaseType, Specification.StorageClass.StorageBuffer);
                            break;
                        }

                        // StructuredBuffer are declared as OpTypeStruct { OpTypeRuntimeArray }
                        // so first, we push a 0 to access the OpTypeRuntimeArray
                        PushAccessChainId(accessChainIds, compiler.Context.CompileConstant(0).Id);
                        // Then we push the index inside the array
                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                case (PointerType { BaseType: GeometryStreamType geometryStreamOutput },
                    MethodCall { Name.Name: "Append", Arguments.Values.Count: 1 } methodCall):
                    {
                        if (compiler == null)
                        {
                            ((MethodCall)accessor).ProcessParameterSymbols(table, null);
                            accessor.Type = ScalarType.Void;
                            break;
                        }

                        var (builder, context) = compiler;

                        // Emit OpAccessChain with everything so far
                        EmitOpAccessChain(accessChainIds, i - 1);

                        var output = methodCall.Arguments.Values[0].CompileAsValue(table, compiler);
                        var streamsType = (StreamsType)methodCall.Arguments.Values[0].ValueType!;
                        // Note: if it was a Streams, implicit cast it to Output
                        if (streamsType.Kind == StreamsKindSDSL.Streams)
                            output = new(builder.InsertData(new OpCopyLogical(context.GetOrRegister(new StreamsType(StreamsKindSDSL.Output)), context.Bound++, output.Id)));
                        else if (streamsType.Kind == StreamsKindSDSL.Input)
                            throw new InvalidOperationException("StreamOutput.Append() only accepts Streams or Output objects");
                        builder.Insert(new OpEmitVertexSDSL(output.Id));
                        result = default;
                        break;
                    }
                case (PointerType { BaseType: GeometryStreamType geometryStreamOutput },
                    MethodCall { Name.Name: "RestartStrip", Arguments.Values.Count: 0 }):
                    if (compiler == null)
                    {
                        ((MethodCall)accessor).ProcessParameterSymbols(table, null);
                        accessor.Type = ScalarType.Void;
                        break;
                    }

                    // Emit OpAccessChain with everything so far
                    EmitOpAccessChain(accessChainIds, i - 1);

                    compiler.Builder.Insert(new OpEndPrimitive());
                    result = default;
                    break;
                case (_, MethodCall methodCall):
                    if (compiler == null)
                    {
                        methodCall.MemberCallBaseType = ((PointerType)currentValueType).BaseType;
                        methodCall.IsBaseCall = i == 0 && Source is Identifier { Name: "base" };
                        methodCall.ProcessSymbol(table);
                        accessor.Type = methodCall.Type;
                        break;
                    }

                    // Emit OpAccessChain with everything so far
                    EmitOpAccessChain(accessChainIds, i - 1);
                    methodCall.MemberCall = result;
                    result = methodCall.Compile(table, compiler);
                    break;
                case (PointerType { BaseType: ShaderSymbol ss }, Identifier field) when table.ResolveShader(ss) is { } s:
                    {
                        if (compiler == null)
                        {
                            if (!s.TryResolveSymbol(field.Name, out var matchingComponent))
                            {
                                table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0112, field.Name, new AccessorChainExpression(Source, Info) { Accessors = Accessors[0..i] }, currentValueType)));
                                return default;
                            }

                            field.ResolvedSymbol = matchingComponent;
                            accessor.Type = matchingComponent.Type;
                            break;
                        }

                        var (builder, context) = compiler;
                        var importedVariable = ShaderDefinition.ImportSymbol(table, context, field.ResolvedSymbol!);

                        // Base.Value reads the member on this instance, unlike a composition qualifier
                        if (i == 0 && Source is Identifier { ResolvedSymbol.Id.Kind: SymbolKind.Shader })
                            IdentifierBase.TrackNonStageVariableAccess(table, builder, context, importedVariable, field.Info);

                        // Emit OpAccessChain with everything so far
                        EmitOpAccessChain(accessChainIds, i - 1);

                        // TODO: figure out instance (this vs composition)
                        result = IdentifierBase.EmitSymbol(builder, context, importedVariable, false, result.Id);
                        break;
                    }
                case (PointerType { BaseType: StreamsType s } p, Identifier streamVar):
                    if (compiler == null)
                    {
                        streamVar.AllowStreamVariables = true;
                        streamVar.ProcessSymbol(table);
                        if (streamVar.Type is not PointerType)
                            throw new InvalidOperationException($"Use of undeclared stream variable '{streamVar.Name}'");
                        accessor.Type = (PointerType)streamVar.Type with { StorageClass = p.StorageClass };
                        break;
                    }

                    // We emit chain access so far
                    // It's not necessary for SPIR-V, but StreamAccessPatcher.PatchStreamsAccesses() expect a simple format without
                    // multiple access chained (which make it harder to compute type)
                    EmitOpAccessChain(accessChainIds, i - 1);

                    // Since we cheated a bit by overwriting the accessor.Type, set it back during Compile()
                    accessor.Type = (PointerType)accessor.Type! with { StorageClass = Specification.StorageClass.Private };
                    // Since STREAMS struct is built later for each shader, we simply make a reference to variable for now
                    var streamVariableResult = streamVar.Compile(table, compiler);
                    accessor.Type = (PointerType)accessor.Type! with { StorageClass = p.StorageClass };
                    PushAccessChainId(accessChainIds, streamVariableResult.Id);

                    // For same reason as before (we want easy to detect pattern for StreamAccessPatcher), emit again
                    currentValueType = accessor.Type!;
                    EmitOpAccessChain(accessChainIds, i);
                    break;
                case (PointerType { BaseType: StructType s } p, Identifier field):
                    var index = s.TryGetFieldIndex(field);
                    if (compiler == null)
                    {
                        if (index == -1)
                        {
                            table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0113, field.Name, currentValueType)));
                            return default;
                        }

                        accessor.Type = new PointerType(s.Members[index].Type, p.StorageClass);
                        break;
                    }
                    //indexes[i] = builder.CreateConstant(context, shader, new IntegerLiteral(new(32, false, true), index, new())).Id;
                    PushAccessChainId(accessChainIds, compiler.Context.CompileConstant(index).Id);
                    break;
                // A member of a struct value (a method result: Make(3).Id, Values.Load(1).Id): extract it, as DXC does
                case (StructType s, Identifier field):
                    {
                        var fieldIndex = s.TryGetFieldIndex(field);
                        if (compiler == null)
                        {
                            if (fieldIndex == -1)
                            {
                                table.AddError(new(Info, string.Format(SDSLErrorMessages.SDSL0113, field.Name, currentValueType)));
                                return default;
                            }

                            accessor.Type = s.Members[fieldIndex].Type;
                            break;
                        }

                        var (builder, context) = compiler;
                        result = new(builder.InsertData(new OpCompositeExtract(context.GetOrRegister(s.Members[fieldIndex].Type), context.Bound++, result.Id, [fieldIndex])));
                        break;
                    }
                // Swizzles
                case (PointerType { BaseType: MatrixType m } p, Identifier id) when id.IsMatrixSwizzle(m, out var swizzles):
                    {
                        if (swizzles.Count > 1)
                        {
                            if (compiler == null)
                            {
                                if (swizzles.Count > 4)
                                {
                                    table.AddError(new(Info, $"more than four positions are referenced in matrix to vector swizzle"));
                                    return default;
                                }

                                accessor.Type = new VectorType(m.BaseType, swizzles.Count);
                                break;
                            }

                            var (builder, context) = compiler;
                            EmitOpAccessChain(accessChainIds, i - 1);
                            result = new(builder.InsertData(new OpLoad(context.GetOrRegister(m), context.Bound++, result.Id, null, [])));
                            (result, accessor.Type) = builder.ApplyMatrixSwizzles(context, result, m, swizzles.AsSpan());
                        }
                        else
                        {
                            // Keep as a pointer
                            if (compiler == null)
                            {
                                accessor.Type = new PointerType(m.BaseType, p.StorageClass);
                                break;
                            }

                            var (builder, context) = compiler;
                            PushAccessChainId(accessChainIds, context.CompileConstant(swizzles[0].Column).Id);
                            PushAccessChainId(accessChainIds, context.CompileConstant(swizzles[0].Row).Id);
                        }
                        break;
                    }
                case (MatrixType m, Identifier id) when id.IsMatrixSwizzle(m, out var swizzles):
                    {
                        if (compiler == null)
                        {
                            if (swizzles.Count > 4)
                            {
                                table.AddError(new(Info, $"more than four positions are referenced in matrix to vector swizzle"));
                                return default;
                            }

                            accessor.Type = m.BaseType.GetVectorOrScalar(swizzles.Count);
                            break;
                        }

                        var (builder, context) = compiler;
                        (result, accessor.Type) = builder.ApplyMatrixSwizzles(context, result, m, swizzles.AsSpan());
                        break;
                    }
                case (PointerType { BaseType: VectorType v } p, Identifier { Name: var swizzle } id) when id.IsVectorSwizzle():
                    if (swizzle.Length > 1)
                    {
                        if (compiler == null)
                        {
                            accessor.Type = new VectorType(v.BaseType, swizzle.Length);
                            break;
                        }

                        // Load value
                        var (builder, context) = compiler;
                        EmitOpAccessChain(accessChainIds, i - 1);
                        result = new(builder.InsertData(new OpLoad(context.GetOrRegister(v), context.Bound++, result.Id, null, [])));

                        var swizzleIndices = swizzleBuffer[..swizzle.Length];
                        for (int j = 0; j < swizzle.Length; ++j)
                        {
                            swizzleIndices[j] = ConvertSwizzle(swizzle[j]);
                            if (swizzleIndices[j] >= v.Size)
                                throw new InvalidOperationException($"Swizzle {accessor} is out of bound for expression {ToString(i)} of type {currentValueType}");
                        }

                        (result, _) = builder.ApplyVectorSwizzles(context, result, v, swizzleIndices);
                    }
                    else
                    {
                        // Keep as a pointer
                        if (compiler == null)
                        {
                            accessor.Type = new PointerType(v.BaseType, p.StorageClass);
                            break;
                        }

                        var (builder, context) = compiler;
                        PushAccessChainId(accessChainIds, context.CompileConstant(ConvertSwizzle(swizzle[0])).Id);
                    }
                    break;
                case (VectorType v, Identifier { Name: var swizzle } id) when id.IsVectorSwizzle():
                    {
                        if (compiler == null)
                        {
                            accessor.Type = v.BaseType.GetVectorOrScalar(swizzle.Length);
                            break;
                        }

                        var swizzleIndices = swizzleBuffer[..swizzle.Length];
                        for (int j = 0; j < swizzle.Length; ++j)
                        {
                            swizzleIndices[j] = ConvertSwizzle(swizzle[j]);
                            if (swizzleIndices[j] >= v.Size)
                                throw new InvalidOperationException($"Swizzle {accessor} is out of bound for expression {ToString(i)} of type {currentValueType}");
                        }

                        var (builder, context) = compiler;
                        (result, _) = builder.ApplyVectorSwizzles(context, result, v, swizzleIndices);

                        break;
                    }
                case (PointerType { BaseType: ScalarType s } p, Identifier { Name: var swizzle } id) when id.IsVectorSwizzle():
                    if (swizzle.Length > 1)
                    {
                        if (compiler == null)
                        {
                            accessor.Type = new VectorType(s, swizzle.Length);
                            break;
                        }

                        // Load value
                        var (builder, context) = compiler;
                        EmitOpAccessChain(accessChainIds, i - 1);
                        result = new(builder.InsertData(new OpLoad(context.GetOrRegister(s), context.Bound++, result.Id, null, [])));

                        var swizzleIndices = swizzleBuffer[..swizzle.Length];
                        for (int j = 0; j < swizzle.Length; ++j)
                        {
                            swizzleIndices[j] = ConvertSwizzle(swizzle[j]);
                            if (swizzleIndices[j] != 0)
                                throw new InvalidOperationException($"Swizzle {accessor} is out of bound for expression {ToString(i)} of type {currentValueType}");
                        }

                        (result, _) = builder.ApplyScalarSwizzles(context, result, s, swizzleIndices);
                    }
                    else
                    {
                        // Do nothing
                        if (compiler == null)
                        {
                            accessor.Type = currentValueType;
                            break;
                        }

                        if (ConvertSwizzle(swizzle[0]) != 0)
                            throw new InvalidOperationException($"Swizzle {accessor} is out of bound for expression {ToString(i)} of type {currentValueType}");
                    }
                    break;
                case (ScalarType s, Identifier { Name: var swizzle } id) when id.IsVectorSwizzle():
                    if (swizzle.Length > 1)
                    {
                        if (compiler == null)
                        {
                            accessor.Type = s.GetVectorOrScalar(swizzle.Length);
                            break;
                        }

                        var swizzleIndices = swizzleBuffer[..swizzle.Length];
                        for (int j = 0; j < swizzle.Length; ++j)
                        {
                            swizzleIndices[j] = ConvertSwizzle(swizzle[j]);
                            if (swizzleIndices[j] != 0)
                                throw new InvalidOperationException($"Swizzle {accessor} is out of bound for expression {ToString(i)} of type {currentValueType}");
                        }

                        var (builder, context) = compiler;
                        (result, _) = builder.ApplyScalarSwizzles(context, result, s, swizzleIndices);
                    }
                    else
                    {
                        // Do nothing
                        if (compiler == null)
                        {
                            accessor.Type = currentValueType;
                            break;
                        }
                    }
                    break;
                // Array indexer for shader compositions: emit an OpAccessChain with a constant index,
                // which ShaderMixer.ProcessMemberAccessAndForeach resolves to compositions[index] at
                // mix time. A dynamic index has no composition to resolve to, hence the IntegerLiteral guard.
                case (PointerType { BaseType: ArrayType { BaseType: ShaderSymbol compositionType } } p, IndexerExpression { Index: IntegerLiteral } indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(compositionType, p.StorageClass);
                            break;
                        }

                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                case (PointerType { BaseType: ArrayType { BaseType: ShaderSymbol } }, IndexerExpression indexer2):
                    throw new NotImplementedException(
                        $"Shader compositions can only be indexed with a constant: '{indexer2.Index}' is resolved at mix time, not at runtime.");
                // Array indexer for arrays
                case (PointerType { BaseType: ArrayType { BaseType: var t } } p, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(t, p.StorageClass);
                            break;
                        }
                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                // Array indexer for vector/matrix
                case (PointerType { BaseType: VectorType or MatrixType } p, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(p.BaseType switch
                            {
                                MatrixType m => new VectorType(m.BaseType, m.Rows),
                                VectorType v => v.BaseType,
                                _ => throw new NotSupportedException($"Unsupported base type {p.BaseType} for indexer"),
                            }, p.StorageClass);
                            break;
                        }

                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                // For indexer accessor into non pointer types, we can't use OpCompositeExtract (it expects a constant)
                // So we load the value into a variable and use normal path
                case (ArrayType or VectorType or MatrixType, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(currentValueType switch
                            {
                                MatrixType m => new VectorType(m.BaseType, m.Rows),
                                VectorType v => v.BaseType,
                                ArrayType a => a.BaseType,
                                _ => throw new NotSupportedException($"Unsupported type {currentValueType} for non-pointer indexer"),
                            }, Specification.StorageClass.Function);
                            break;
                        }

                        // We need to load as a variable to use OpAccessChain
                        var (builder, context) = compiler;
                        var ptrType = context.GetOrRegister(new PointerType(currentValueType, Specification.StorageClass.Function));
                        var functionVariable = builder.AddFunctionVariable(ptrType, context.Bound++);
                        builder.Insert(new OpStore(functionVariable, result.Id, null, []));
                        result = new SpirvValue(functionVariable, ptrType);
                        // Process again the same item with new type
                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                case (PointerType { BaseType: PatchType { BaseType: var t } } p, IndexerExpression indexer):
                    {
                        if (compiler == null)
                        {
                            indexer.Index.ProcessSymbol(table);
                            accessor.Type = new PointerType(t, p.StorageClass);
                            break;
                        }
                        var indexerValue = CompileIndex(indexer, table, compiler);
                        PushAccessChainId(accessChainIds, indexerValue.Id);
                        break;
                    }
                case (PointerType { BaseType: var type }, PostfixIncrement postfix):
                    {
                        if (compiler == null)
                        {
                            accessor.Type = type;
                            break;
                        }

                        var (builder, context) = compiler;

                        // Emit OpAccessChain with everything so far
                        EmitOpAccessChain(accessChainIds, i - 1);

                        var resultPointer = result;

                        // This is what this chain return (value before modification)
                        result = builder.AsValue(context, result);

                        // Use integer so that it gets converted to proper type according to expression type
                        var constant1 = context.CompileConstant(1);
                        var modifiedValue = builder.BinaryOperation(table, context, result, postfix.Operator switch
                        {
                            Operator.Inc => Operator.Plus,
                            Operator.Dec => Operator.Minus,
                            _ => throw new NotSupportedException($"Unsupported postfix operator {postfix.Operator}"),
                        }, constant1, Info);

                        // We store the modified value back in the variable
                        builder.Insert(new OpStore(resultPointer.Id, modifiedValue.Id, null, []));

                        break;
                    }
                // A buffer has methods but no members: `buffer.Length` is FXC-only, DXC rejects it too
                case (PointerType { BaseType: var bufferType and (StructuredBufferType or BufferType or ByteAddressBufferType) }, Identifier member):
                    {
                        // After the error, the member is a uint 0 so the rest of the method still analyzes (the class doesn't compile)
                        if (compiler != null)
                        {
                            result = compiler.Context.CompileConstant((uint)0);
                            break;
                        }

                        var getDimensionsParameters = bufferType is BufferType or ByteAddressBufferType ? "out uint width" : "out uint count, out uint stride";
                        var buffer = i == 0 ? Source : new AccessorChainExpression(Source, Info) { Accessors = Accessors[0..i] };
                        table.AddError(new(member.Info, string.Format(SDSLErrorMessages.SDSL0150, bufferType, member.Name, buffer, getDimensionsParameters)));
                        accessor.Type = ScalarType.UInt;
                        break;
                    }
                default:
                    throw new NotImplementedException($"unknown accessor {accessor} on type {currentValueType} in expression {this}");
            }

            currentValueType = accessor.Type!;
            // only if OpAccessChain is emitted (otherwise there is no value)
            if (compiler != null && accessChainIdCount == 0)
                intermediateValues![1 + i] = result;
        }

        if (compiler != null)
            EmitOpAccessChain(accessChainIds, Accessors.Count - 1);

        Type = currentValueType;

        return result;
    }

    private void TextureGenerateImageOperands(SpirvValue? lod, SpirvValue? offset, SpirvValue? sampleIndex, out ImageOperandsMask imask, out EnumerantParameters imParams)
    {
        imask = ImageOperandsMask.None;
        // Allocate for worst case (3 operands)
        Span<int> operands = stackalloc int[3];
        int operandCount = 0;
        if (lod != null)
        {
            imask |= ImageOperandsMask.Lod;
            operands[operandCount++] = lod.Value.Id;
        }
        if (offset != null)
        {
            imask |= ImageOperandsMask.ConstOffset;
            operands[operandCount++] = offset.Value.Id;
        }
        if (sampleIndex != null)
        {
            imask |= ImageOperandsMask.Sample;
            operands[operandCount++] = sampleIndex.Value.Id;
        }

        imParams = operandCount > 0 ? new EnumerantParameters(operands.Slice(0, operandCount)) : new EnumerantParameters();
    }

    SpirvValue ConvertTexCoord(SpirvContext context, SpirvBuilder builder, TextureType textureType, SpirvValue spirvValue, ScalarType baseType, bool hasLod = false)
    {
        var textureCoordSize = textureType.CoordinateDimension + (hasLod ? 1 : 0);
        spirvValue = builder.Convert(context, spirvValue, baseType.GetVectorOrScalar(textureCoordSize));
        return spirvValue;
    }

    SpirvValue ConvertOffset(SpirvContext context, SpirvBuilder builder, TextureType textureType, SpirvValue spirvValue)
    {
        spirvValue = builder.Convert(context, spirvValue, ScalarType.Int.GetVectorOrScalar(textureType.BaseDimension));
        return spirvValue;
    }

    private static int ConvertSwizzle(char c)
        => c switch
        {
            'x' or 'r' => 0,
            'y' or 'g' => 1,
            'z' or 'b' => 2,
            'w' or 'a' => 3,
            _ => throw new InvalidOperationException($"Invalid swizzle character '{c}'"),
        };

    public override string ToString() => ToString(Accessors.Count);

    /// <summary>
    /// Checks that the index of a texture has one value per coordinate: as in DXC, a texture has no conversion for its index.
    /// </summary>
    private void CheckTextureIndex(TextureType texture, IndexerExpression indexer, int accessorIndex)
    {
        var indexType = indexer.Index.ValueType!;
        var indexSize = indexType.GetElementCount();
        var coordinateCount = texture.CoordinateDimension;
        if (indexSize == coordinateCount)
            return;

        var coordinateType = ScalarType.UInt.GetVectorOrScalar(coordinateCount);
        var index = indexer.Index.ToString();
        var example = indexSize < coordinateCount
            ? $"{coordinateType}({index}{string.Concat(Enumerable.Repeat(", 0", coordinateCount - indexSize))})"
            : $"{index}.{"xyzw"[..coordinateCount]}";
        throw new StatementCompileException(new(indexer.Info, string.Format(SDSLErrorMessages.SDSL0151, ToString(accessorIndex), index, indexType, texture, coordinateType, example)));
    }

    public string ToString(int accessorCount)
    {
        var builder = new StringBuilder().Append(Source);
        for (int i = 0; i < accessorCount; i++)
        {
            Expression? a = Accessors[i];
            if (a is IndexerExpression)
                builder.Append(a);
            else if (a is PostfixIncrement)
                builder.Append(a);
            else
                builder.Append('.').Append(a);
        }

        return builder.ToString();
    }
}

public partial class BinaryExpression(Expression left, Operator op, Expression right, TextLocation info) : Expression(info)
{
    public Operator Op { get; set; } = op;
    public Expression Left { get; set; } = left;
    public Expression Right { get; set; } = right;

    private SymbolType? expectedOperandType;
    private object? foldedValue;
    private bool precedenceWarned;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        // Unsuffixed literals are folded as in HLSL, then take the context's type; otherwise the operands' own types decide
        if (LiteralFolding.TryFold(this, out var folded))
        {
            (var foldedType, foldedValue) = LiteralFolding.ToConstant(folded, expectedType);
            Type = foldedType;
            return;
        }
        foldedValue = null;

        Left.ProcessSymbol(table);
        Right.ProcessSymbol(table);

        WarnPrecedence(table);

        var analysisResult = SpirvBuilder.AnalyzeBinaryOperation(table, Left.ValueType!, Op, Right.ValueType!, Info);

        // If type is different than expected, try again with proper type
        // this will help in some cases (i.e. emit literal as float instead of integer, which is necessary for constants)
        this.expectedOperandType = analysisResult?.OperandType;
        if (Left.ValueType != this.expectedOperandType)
            Left.ProcessSymbol(table, this.expectedOperandType);
        if (Right.ValueType != this.expectedOperandType)
            Right.ProcessSymbol(table, this.expectedOperandType);

        Type = analysisResult?.ResultType;
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        if (foldedValue != null)
            return compiler.Context.CompileConstant(Type!, foldedValue);

        var left = Left.CompileAsValue(table, compiler, expectedOperandType);
        var right = Right.CompileAsValue(table, compiler, expectedOperandType);

        var (builder, context) = compiler;
        var result = builder.BinaryOperation(table, context, left, Op, right, Info);
        Type = context.ReverseTypes[result.TypeId];
        return result;
    }

    // As DXC's -Wparentheses: `a & b == c` computes b == c first, which usually isn't what was meant
    private void WarnPrecedence(SymbolTable table)
    {
        if (precedenceWarned)
            return;

        // An operand in parentheses is a ParenthesisExpression, so it doesn't match
        BinaryExpression? Operand(Func<Operator, bool> match)
            => Left is BinaryExpression left && match(left.Op) ? left : Right is BinaryExpression right && match(right.Op) ? right : null;

        string? warning = null;
        if (Op is Operator.AND or Operator.OR or Operator.XOR
            && Operand(op => op is Operator.Equals or Operator.NotEquals or Operator.Lower or Operator.LowerOrEqual or Operator.Greater or Operator.GreaterOrEqual) is { } comparison)
            warning = string.Format(SDSLErrorMessages.SDSL0232, Op.ToSymbol(), comparison.Op.ToSymbol(), Info.Text, comparison.Info.Text);
        else if (Op is Operator.OR && Operand(op => op is Operator.AND) is { } and)
            warning = string.Format(SDSLErrorMessages.SDSL0242, Info.Text, and.Info.Text);
        else if (Op is Operator.LogicalOR && Operand(op => op is Operator.LogicalAND) is { } logicalAnd)
            warning = string.Format(SDSLErrorMessages.SDSL0243, Info.Text, logicalAnd.Info.Text);
        else if (Op is Operator.LeftShift or Operator.RightShift && Operand(op => op is Operator.Plus or Operator.Minus) is { } additive)
            warning = string.Format(SDSLErrorMessages.SDSL0244, Op.ToSymbol(), additive.Op.ToSymbol(), Info.Text, additive.Info.Text);

        if (warning == null)
            return;

        precedenceWarned = true;
        table.AddWarning(new(Info, warning));
    }

    public override string ToString()
    {
        return $"( {Left} {Op.ToSymbol()} {Right} )";
    }
}

public partial class TernaryExpression(Expression cond, Expression left, Expression right, TextLocation info) : Expression(info)
{
    public Expression Condition { get; set; } = cond;
    public Expression Left { get; set; } = left;
    public Expression Right { get; set; } = right;

    public override void ProcessSymbol(SymbolTable table, SymbolType? expectedType = null)
    {
        Condition.ProcessSymbol(table);

        if (Condition.ValueType!.GetElementType() is not ScalarType)
            table.AddError(new(Condition.Info, SDSLErrorMessages.SDSL0106));

        Left.ProcessSymbol(table);
        Right.ProcessSymbol(table);

        var scalarType = SpirvBuilder.FindCommonBaseTypeForBinaryOperation(Left.ValueType!.GetElementType(), Right.ValueType!.GetElementType());
        Type = (Condition.ValueType, Left.ValueType, Right.ValueType) switch
        {
            // If condition is a vector, we need to use this vector size instead
            (VectorType c, _, _) => new VectorType(scalarType, c.Size),
            (ScalarType c, ScalarType, ScalarType) => scalarType,
            (ScalarType c, VectorType v1, ScalarType s2) => v1.WithElementType(scalarType),
            (ScalarType c, ScalarType s1, VectorType v2) => v2.WithElementType(scalarType),
            (ScalarType c, VectorType v1, VectorType v2) => new VectorType(scalarType, Math.Min(v1.Size, v2.Size)),
            _ => throw new NotSupportedException($"Unsupported ternary operand types: condition={Condition.ValueType}, left={Left.ValueType}, right={Right.ValueType}"),
        };
    }

    public override SpirvValue CompileImpl(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        var conditionValue = Condition.CompileAsValue(table, compiler);

        // Might need implicit conversion from float/int to bool, preserving vector shape
        if (Condition.ValueType is VectorType condVec)
            conditionValue = builder.Convert(context, conditionValue, new VectorType(ScalarType.Boolean, condVec.Size));
        else
            conditionValue = builder.Convert(context, conditionValue, ScalarType.Boolean);

        // TODO: Review choice between if/else like branch (OpBranchConditional) which evaluate only one side, or select (OpSelect) which evaluate both side but can work per component but is limited to specific types
        //       It seems HLSL 2021 changed the behavior to align it with C-style short-circuiting.
        // For now, we use OpSelect only with per-component, otherwise we use if/else branching
        bool isBranching = Condition.ValueType is ScalarType;

        if (isBranching)
        {
            var resultVariable = context.Bound++;
            builder.AddFunctionVariable(context.GetOrRegister(new PointerType(Type!, Specification.StorageClass.Function)), resultVariable);

            var blockMergeId = context.Bound++;
            var blockTrueId = context.Bound++;
            var blockFalseId = context.Bound++;

            // OpSelectionMerge and OpBranchConditional (will be filled later)
            builder.Insert(new OpSelectionMerge(blockMergeId, SelectionControlMask.None));
            builder.Insert(new OpBranchConditional(conditionValue.Id, blockTrueId, blockFalseId, []));

            // Block when choosing left value
            builder.CreateBlock(context, blockTrueId, $"ternary_true");
            var leftResult = Left.CompileAsValue(table, compiler);
            leftResult = builder.Convert(context, leftResult, Type!);
            builder.Insert(new OpStore(resultVariable, leftResult.Id, null, []));
            builder.Insert(new OpBranch(blockMergeId));

            // Block when choosing right value
            builder.CreateBlock(context, blockFalseId, $"ternary_false");
            var rightResult = Right.CompileAsValue(table, compiler);
            rightResult = builder.Convert(context, rightResult, Type!);
            builder.Insert(new OpStore(resultVariable, rightResult.Id, null, []));
            builder.Insert(new OpBranch(blockMergeId));

            builder.CreateBlock(context, blockMergeId, "ternary_merge");
            var result = builder.Insert(new OpLoad(context.GetOrRegister(Type), context.Bound++, resultVariable, null, []));
            return new(result.ResultId, result.ResultType);
        }
        else
        {
            if (Type is VectorType v && Condition.ValueType is ScalarType conditionScalar)
            {
                conditionValue = builder.Convert(context, conditionValue, new VectorType(conditionScalar, v.Size));
            }
            else if (Condition.ValueType is VectorType condVec2 && (Type is not VectorType resultVec || resultVec.Size != condVec2.Size))
            {
                table.AddError(new(Info, $"Ternary condition is {Condition.ValueType} but result type is {Type}; vector sizes must match"));
                return default;
            }

            var leftResult = Left.CompileAsValue(table, compiler);
            leftResult = builder.Convert(context, leftResult, Type!);
            var rightResult = Right.CompileAsValue(table, compiler);
            rightResult = builder.Convert(context, rightResult, Type!);

            var result = builder.Insert(new OpSelect(context.GetOrRegister(Type), context.Bound++, conditionValue.Id, leftResult.Id, rightResult.Id));
            return new(result.ResultId, result.ResultType);
        }
    }

    public override string ToString()
    {
        return $"({Condition} ? {Left} : {Right})";
    }
}
