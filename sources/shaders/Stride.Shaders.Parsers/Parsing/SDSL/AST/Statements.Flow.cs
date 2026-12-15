using Stride.Shaders.Core;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;

namespace Stride.Shaders.Parsing.SDSL.AST;

public abstract class Flow(TextLocation info) : Statement(info);

public abstract class Loop(TextLocation info) : Flow(info)
{
    /// <summary>
    /// Inserts the <c>OpLoopMerge</c> of a loop, with the loop control of its <c>[unroll]</c> / <c>[loop]</c> attribute so that the generated HLSL keeps it.
    /// </summary>
    /// <remarks>The count of <c>[unroll(n)]</c> is the most iterations of the loop, as in FXC and DXC: <c>MaxIterations</c>.</remarks>
    protected static void InsertLoopMerge(SymbolTable table, CompilerUnit compiler, SpirvBuilder.EscapeBlocks blocks, ShaderAttribute? attribute)
    {
        var (builder, context) = compiler;
        var control = Specification.LoopControlMask.None;
        int? maxIterations = null;
        if (attribute is AnyShaderAttribute any)
        {
            switch (any.Name.Name.ToLowerInvariant())
            {
                case "unroll":
                    control = Specification.LoopControlMask.Unroll;
                    if (any.Parameters.Count == 0)
                        break;
                    if (any.Parameters is not [var parameter] || !parameter.TryCompileConstantInteger(table, context, out _, out var count) || count <= 0)
                        table.AddError(new(any.Info, string.Format(SDSLErrorMessages.SDSL0318, any)));
                    else
                        // Null when the count depends on a generic of the shader, which is not known yet: the loop is unrolled without it
                        maxIterations = count;
                    break;
                case "loop":
                    control = Specification.LoopControlMask.DontUnroll;
                    break;
            }
        }

        if (maxIterations is int n)
            builder.Insert(new OpLoopMerge(blocks.MergeBlock, blocks.ContinueBlock, control | Specification.LoopControlMask.MaxIterations, new LoopControlParams.MaxIterations(n)));
        else
            builder.Insert(new OpLoopMerge(blocks.MergeBlock, blocks.ContinueBlock, control, []));
    }
}

public partial class Break(TextLocation info) : Statement(info)
{
    public override void ProcessSymbol(SymbolTable table)
    {
    }
    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        if (builder.CurrentEscapeBlocks is not { } escapeBlocks)
            throw new InvalidOperationException("Can't process break statement (no context)");

        builder.Insert(new OpBranch(escapeBlocks.MergeBlock));
    }
}
public partial class Discard(TextLocation info) : Statement(info)
{
    public override void ProcessSymbol(SymbolTable table)
    {
    }
    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;
        builder.Insert(new OpKill());
    }
}
public partial class Continue(TextLocation info) : Statement(info)
{
    public override void ProcessSymbol(SymbolTable table)
    {
    }
    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        if (builder.CurrentEscapeBlocks is not { ContinueBlock: not SpirvBuilder.EscapeBlocks.NoLoop } escapeBlocks)
            throw new InvalidOperationException("continue is only valid in a loop");

        builder.Continue(context, escapeBlocks);
    }
}


public partial class ForEach(TypeName typename, Identifier variable, Expression collection, Statement body, TextLocation info) : Loop(info)
{
    public TypeName TypeName { get; set; } = typename;
    public Identifier Variable { get; set; } = variable;
    public Expression Collection { get; set; } = collection;
    public Statement Body { get; set; } = body;

    public SymbolFrame? SymbolFrame { get; set; }

    public override void ProcessSymbol(SymbolTable table)
    {
        // foreach (var c in Compositions)
        Collection.AllowComposition = true;
        Collection.ProcessSymbol(table);
        if (!(Collection.Type is PointerType p && p.BaseType is ArrayType arrayType))
            throw new InvalidOperationException("foreach: Array type is expected");


        var variableType = new PointerType(arrayType.BaseType, Specification.StorageClass.Function);
        Variable.Type = variableType;

        if (TypeName.Name != "var")
            TypeName.ProcessSymbol(table, variableType);
        else
            TypeName.Type = arrayType.BaseType;

        // TODO: check conversions
        if (variableType.BaseType != TypeName.Type)
            throw new InvalidOperationException("foreach: collection and variable type not matching");

        table.Push();
        var variableSymbol = new Symbol(new(Variable.Name, SymbolKind.Variable), Variable.Type, 0, OwnerType: table.CurrentShader);
        table.CurrentFrame.Add(Variable.Name, variableSymbol);
        Body.ProcessSymbol(table);
        SymbolFrame = table.Pop();
    }
    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        var collection = Collection.Compile(table, compiler);
        if (!(Collection.Type is PointerType p && p.BaseType is ArrayType arrayType))
            throw new InvalidOperationException("foreach: Array type is expected");

        var variableType = new PointerType(arrayType.BaseType, Specification.StorageClass.Function);

        // Since foreach need to be processed and expanded later, we use custom opcode
        // (we could emit a "For" loop statement, but it would be too complex to write a general decompiler for a "for" loop when processing it later)
        var variableId = builder.Insert(new OpForeachSDSL(context.GetOrRegister(variableType), context.Bound++, collection.Id));
        table.Push(SymbolFrame!);
        SymbolFrame!.UpdateId(Variable.Name, variableId);
        Body.Compile(table, compiler);
        table.Pop();
        builder.Insert(new OpForeachEndSDSL());
    }

    public override string ToString()
    {
        return $"foreach({TypeName} {Variable} in {Collection})\n{Body}";
    }
}


public partial class While(Expression condition, Statement body, TextLocation info, ShaderAttribute? attribute = null) : Loop(info)
{
    public Expression Condition { get; set; } = condition;
    public Statement Body { get; set; } = body;
    public ShaderAttribute? Attribute { get; internal set; } = attribute;

    public override void ProcessSymbol(SymbolTable table)
    {
        Condition.ProcessSymbol(table);
        Body.ProcessSymbol(table);
    }

    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        // Prepare blocks ids
        var whileCheckBlock = context.Bound++;
        var whileBodyBlock = context.Bound++;
        var previousEscapeBlocks = builder.CurrentEscapeBlocks;
        var currentEscapeBlocks = new SpirvBuilder.EscapeBlocks(context.Bound++, context.Bound++);
        builder.CurrentEscapeBlocks = currentEscapeBlocks;

        builder.Insert(new OpBranch(whileCheckBlock));

        // Check block
        builder.CreateBlock(context, whileCheckBlock, $"while_check_{builder.WhileBlockCount}");

        var conditionValue = Condition.CompileAsValue(table, compiler);
        if (Condition.ValueType is not ScalarType)
            table.AddError(new(Condition.Info, "while statement condition expression must evaluate to a scalar"));

        // Might need implicit conversion from float/int to bool
        conditionValue = builder.Convert(context, conditionValue, ScalarType.Boolean);

        InsertLoopMerge(table, compiler, currentEscapeBlocks, Attribute);
        builder.Insert(new OpBranchConditional(conditionValue.Id, whileBodyBlock, currentEscapeBlocks.MergeBlock, []));

        // Body block
        builder.CreateBlock(context, whileBodyBlock, $"while_body_{builder.WhileBlockCount}");
        Body.Compile(table, compiler);
        if (!SpirvBuilder.IsBlockTermination(builder.GetLastInstructionType()))
            builder.Insert(new OpBranch(currentEscapeBlocks.ContinueBlock));

        // Continue block
        builder.CreateBlock(context, currentEscapeBlocks.ContinueBlock, $"while_continue_{builder.WhileBlockCount}");
        if (!SpirvBuilder.IsBlockTermination(builder.GetLastInstructionType()))
            builder.Insert(new OpBranch(whileCheckBlock));

        // Merge block
        builder.CreateBlock(context, currentEscapeBlocks.MergeBlock, $"while_merge_{builder.WhileBlockCount}");

        builder.WhileBlockCount++;
        builder.CurrentEscapeBlocks = previousEscapeBlocks;
    }

    public override string ToString()
    {
        return $"while({Condition})\n{Body}";
    }
}

public partial class DoWhile(Statement body, Expression condition, TextLocation info, ShaderAttribute? attribute = null) : Loop(info)
{
    public Statement Body { get; set; } = body;
    public Expression Condition { get; set; } = condition;
    public ShaderAttribute? Attribute { get; internal set; } = attribute;

    public override void ProcessSymbol(SymbolTable table)
    {
        Body.ProcessSymbol(table);
        Condition.ProcessSymbol(table);
    }

    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        // Prepare blocks ids
        var headerBlock = context.Bound++;
        var bodyBlock = context.Bound++;
        var previousEscapeBlocks = builder.CurrentEscapeBlocks;
        var currentEscapeBlocks = new SpirvBuilder.EscapeBlocks(context.Bound++, context.Bound++);
        builder.CurrentEscapeBlocks = currentEscapeBlocks;

        builder.Insert(new OpBranch(headerBlock));

        // Header block: the body always runs once
        builder.CreateBlock(context, headerBlock, $"do_header_{builder.WhileBlockCount}");
        InsertLoopMerge(table, compiler, currentEscapeBlocks, Attribute);
        builder.Insert(new OpBranch(bodyBlock));

        // Body block
        builder.CreateBlock(context, bodyBlock, $"do_body_{builder.WhileBlockCount}");
        Body.Compile(table, compiler);
        if (!SpirvBuilder.IsBlockTermination(builder.GetLastInstructionType()))
            builder.Insert(new OpBranch(currentEscapeBlocks.ContinueBlock));

        // Continue block: checks the condition, then goes back to the header or leaves
        builder.CreateBlock(context, currentEscapeBlocks.ContinueBlock, $"do_continue_{builder.WhileBlockCount}");
        var conditionValue = Condition.CompileAsValue(table, compiler);
        if (Condition.ValueType is not ScalarType)
            table.AddError(new(Condition.Info, "do-while statement condition expression must evaluate to a scalar"));

        // Might need implicit conversion from float/int to bool
        conditionValue = builder.Convert(context, conditionValue, ScalarType.Boolean);
        builder.Insert(new OpBranchConditional(conditionValue.Id, headerBlock, currentEscapeBlocks.MergeBlock, []));

        // Merge block
        builder.CreateBlock(context, currentEscapeBlocks.MergeBlock, $"do_merge_{builder.WhileBlockCount}");

        builder.WhileBlockCount++;
        builder.CurrentEscapeBlocks = previousEscapeBlocks;
    }

    public override string ToString()
    {
        return $"do\n{Body}\nwhile({Condition});";
    }
}

public enum ForAnnotationKind
{
    Unroll,
    Loop,
    Fastopt,
    AllowUAVCondition
}
public record struct ForAnnotation(ForAnnotationKind Kind, int? Count = null);

public partial class For(Statement initializer, Expression? cond, List<Statement> update, Statement body, TextLocation info, ShaderAttribute? attribute = null) : Loop(info)
{
    public Statement Initializer { get; set; } = initializer;
    /// <summary>
    /// The condition checked before each iteration, or <c>null</c> when the loop has none and only leaves through <c>break</c> or <c>return</c>.
    /// </summary>
    public Expression? Condition { get; set; } = cond;
    public List<Statement> Update { get; set; } = update;
    public Statement Body { get; set; } = body;
    public ShaderAttribute? Attribute = attribute;
    public List<ForAnnotation> Annotations { get; set; } = [];
    public SymbolFrame? SymbolFrame { get; set; }

    public override void ProcessSymbol(SymbolTable table)
    {
        table.Push();
        Initializer.ProcessSymbol(table);
        Condition?.ProcessSymbol(table);
        Body.ProcessSymbol(table);
        foreach (var update in Update)
            update.ProcessSymbol(table);
        SymbolFrame = table.Pop();
    }

    public override void Compile(SymbolTable table, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        table.Push(SymbolFrame!);
        Initializer.Compile(table, compiler);

        // Prepare blocks ids
        var forCheckBlock = context.Bound++;
        var forBodyBlock = context.Bound++;
        var previousEscapeBlocks = builder.CurrentEscapeBlocks;
        var currentEscapeBlocks = new SpirvBuilder.EscapeBlocks(context.Bound++, context.Bound++);
        builder.CurrentEscapeBlocks = currentEscapeBlocks;

        builder.Insert(new OpBranch(forCheckBlock));

        // Check block
        builder.CreateBlock(context, forCheckBlock, $"for_check_{builder.ForBlockCount}");

        SpirvValue? conditionValue = null;
        if (Condition != null)
        {
            conditionValue = Condition.CompileAsValue(table, compiler);
            if (Condition.ValueType is not ScalarType)
                table.AddError(new(Condition.Info, "for statement condition expression must evaluate to a scalar"));

            // Might need implicit conversion from float/int to bool
            conditionValue = builder.Convert(context, conditionValue.Value, ScalarType.Boolean);
        }

        InsertLoopMerge(table, compiler, currentEscapeBlocks, Attribute);
        if (conditionValue is { } condition)
            builder.Insert(new OpBranchConditional(condition.Id, forBodyBlock, currentEscapeBlocks.MergeBlock, []));
        else
            builder.Insert(new OpBranch(forBodyBlock));

        // Body block
        builder.CreateBlock(context, forBodyBlock, $"for_body_{builder.ForBlockCount}");
        Body.Compile(table, compiler);
        if (!SpirvBuilder.IsBlockTermination(builder.GetLastInstructionType()))
            builder.Insert(new OpBranch(currentEscapeBlocks.ContinueBlock));

        // Continue block
        builder.CreateBlock(context, currentEscapeBlocks.ContinueBlock, $"for_continue_{builder.ForBlockCount}");
        foreach (var update in Update)
            update.Compile(table, compiler);
        if (!SpirvBuilder.IsBlockTermination(builder.GetLastInstructionType()))
            builder.Insert(new OpBranch(forCheckBlock));

        // Merge block
        builder.CreateBlock(context, currentEscapeBlocks.MergeBlock, $"for_merge_{builder.ForBlockCount}");

        builder.ForBlockCount++;
        builder.CurrentEscapeBlocks = previousEscapeBlocks;
        table.Pop();
    }

    public override string ToString()
    {
        return $"for({Initializer} {Condition} {Update})\n{Body}";
    }
}

