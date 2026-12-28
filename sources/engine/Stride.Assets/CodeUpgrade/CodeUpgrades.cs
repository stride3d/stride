// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

namespace Stride.Assets;

/// <summary>
/// A symbol-driven rewrite: resolves the OLD symbol(s) by their literal type+member name (never
/// <c>nameof</c> — the name is frozen at upgrade-authoring time), then rewrites every reference the
/// semantic model points at <see cref="RewriteReference"/>. Resolving against the old-version
/// compilation and using <c>FindReferences</c> catches every reference form (qualified, instance
/// sugar, generics, base lists, attributes, cref) and never fires on an unrelated same-named member.
/// </summary>
/// <param name="ResolveSymbols">Resolves the matched symbol(s) from the old-version compilation.</param>
/// <param name="RewriteReference">
/// Applies the edit at one reference. Receives the editor, the syntax node at the reference location
/// (typically the member-name identifier), and the matched symbol. A reference in a documentation comment
/// is the name inside its cref: leave it alone unless a new name fits there.
/// </param>
public sealed record SymbolRewrite(
    Func<Compilation, IEnumerable<ISymbol>> ResolveSymbols,
    Action<DocumentEditor, SyntaxNode, ISymbol> RewriteReference)
{
    /// <summary>What the rewrite changes, in one line of Markdown: the title of a step made of this rewrite alone.</summary>
    public string Description { get; init; }

    /// <summary>
    /// The identifiers one of which every reference the rewrite changes has, or <c>null</c> when it can't name them (see
    /// <see cref="CodeStep.Names"/>).
    /// </summary>
    public IReadOnlyList<string> Names { get; init; }
}

/// <summary>
/// Factory helpers for declaring code migrations. Import with
/// <c>using static Stride.Assets.CodeUpgrades;</c> so registrations read as intent.
/// </summary>
public static partial class CodeUpgrades
{
    /// <summary>
    /// Batches symbol rewrites into one step: all symbols are resolved and their references found against
    /// the ORIGINAL solution, edits collected, then applied once per document. Matchers in one batch are
    /// order-independent (each matches the original symbols) and must not depend on each other's edits,
    /// nor on those of other steps (see <see cref="CodeUpgrade"/>). The step's title joins the descriptions
    /// of the rewrites: give a batch of several rewrites a title of its own with
    /// <see cref="Rewrite(string, SymbolRewrite[])"/>.
    /// </summary>
    public static CodeStep Rewrite(params SymbolRewrite[] rewrites)
    {
        ArgumentNullException.ThrowIfNull(rewrites);
        if (rewrites.Any(x => string.IsNullOrWhiteSpace(x.Description)))
            throw new ArgumentException("A rewrite has no description: give the step a title with Rewrite(title, ...).", nameof(rewrites));
        return Rewrite(string.Join("; ", rewrites.Select(x => x.Description)), rewrites);
    }

    /// <summary>
    /// Batches symbol rewrites into one step titled <paramref name="title"/>, as <see cref="Rewrite(SymbolRewrite[])"/> does.
    /// </summary>
    public static CodeStep Rewrite(string title, params SymbolRewrite[] rewrites)
    {
        ArgumentNullException.ThrowIfNull(rewrites);
        return new CodeStep(title, (solution, targets, cancellationToken) => SymbolRewriteEngine.ApplyAsync(solution, targets, rewrites, cancellationToken))
        {
            Names = NamesOfAll(rewrites.Select(x => x.Names)),
        };
    }

    /// <summary>
    /// Raw escape hatch: wrap an arbitrary <see cref="CodeUpgrade"/> (full Roslyn) for cases the member
    /// helpers don't cover — structural multi-node patterns, conditional/cross-cutting rewrites, etc.
    /// </summary>
    /// <param name="title">What the step changes, in one line of Markdown.</param>
    /// <param name="upgrade">The migration.</param>
    public static CodeStep Custom(string title, CodeUpgrade upgrade) => new(title, upgrade);

    /// <summary>
    /// Runs the migrations of <paramref name="steps"/> one after the other as one step titled <paramref name="title"/>, for
    /// changes that a user makes as one, such as the same rename of several members.
    /// </summary>
    public static CodeStep Combine(string title, params CodeStep[] steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return new CodeStep(title, async (solution, targets, cancellationToken) =>
        {
            foreach (var step in steps)
                solution = await step.Upgrade(solution, targets, cancellationToken);
            return solution;
        })
        { MayChangeBehaviour = steps.Any(x => x.MayChangeBehaviour), Names = NamesOfAll(steps.Select(x => x.Names)) };
    }

    // The names of a step made of parts: those of every part, or null when a part can't name its own
    private static IReadOnlyList<string> NamesOfAll(IEnumerable<IReadOnlyList<string>> names)
    {
        var all = names.ToList();
        return all.Any(x => x is null) ? null : all.SelectMany(x => x).Distinct(StringComparer.Ordinal).ToArray();
    }

    // The name every reference to a member has, or null for a member whose references don't name it: a constructor, an
    // operator, a conversion or an indexer
    private static IReadOnlyList<string> MemberNames(string memberName)
        => SyntaxFacts.IsValidIdentifier(memberName) && !memberName.StartsWith("op_", StringComparison.Ordinal) ? [memberName] : null;

    // The names a reference to a type has: its simple name, and that name without its suffix for an attribute ([Foo] for
    // FooAttribute)
    private static IReadOnlyList<string> TypeNames(string metadataName)
    {
        var name = metadataName[(metadataName.LastIndexOfAny(['.', '+']) + 1)..];
        if (name.IndexOf('`') is var arity and >= 0)
            name = name[..arity];
        const string Suffix = "Attribute";
        return name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.Ordinal) ? [name, name[..^Suffix.Length]] : [name];
    }

    /// <summary>
    /// A step that was removed: it keeps the place of that step in its gate, so the IDs of the next steps stay, and does
    /// nothing. A step is never deleted from a gate; only a whole gate may go.
    /// </summary>
    /// <param name="title">The title of the removed step.</param>
    public static CodeStep Retired(string title) => new(title, static (solution, _, _) => Task.FromResult(solution)) { IsRetired = true, Names = [] };

    /// <summary>
    /// Migrates a property that became a (parameterless) method: <c>x.Foo</c> → <c>x.Foo()</c>.
    /// Matches the property <paramref name="propertyName"/> on <paramref name="declaringType"/> (its
    /// full metadata name, e.g. <c>"Stride.Graphics.PixelFormatExtensions"</c>) and wraps each access in
    /// an invocation, preserving the receiver and trivia. Also handles extension members and conditional
    /// access (<c>x?.Foo</c> → <c>x?.Foo()</c>). A cref stays: it names the method as it named the property.
    /// </summary>
    public static SymbolRewrite PropertyToMethod(string declaringType, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(propertyName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, propertyName),
            static (editor, referenceNode, symbol) =>
            {
                if (referenceNode.Parent is NameMemberCrefSyntax)
                    return;

                // The reference location points at the member-name identifier; promote it to the whole
                // member access/binding so the receiver is carried into the invocation.
                var target = referenceNode;
                if (referenceNode.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == referenceNode)
                    target = memberAccess;
                else if (referenceNode.Parent is MemberBindingExpressionSyntax memberBinding && memberBinding.Name == referenceNode)
                    target = memberBinding;

                if (target is not ExpressionSyntax expression)
                    return;

                // Defensive: never re-wrap an already-invoked node (idempotent re-runs / overlapping rules).
                if (target.Parent is InvocationExpressionSyntax invocation && invocation.Expression == target)
                    return;

                var rewritten = SyntaxFactory.InvocationExpression(expression.WithoutTrivia())
                    .WithLeadingTrivia(expression.GetLeadingTrivia())
                    .WithTrailingTrivia(expression.GetTrailingTrivia());
                editor.ReplaceNode(target, rewritten);
            }) { Description = $"Call `{TypeName(declaringType)}.{propertyName}` as a method", Names = MemberNames(propertyName) };
    }

    /// <summary>
    /// Migrates a (parameterless) method that became a property: <c>x.Foo()</c> → <c>x.Foo</c>.
    /// Matches the method <paramref name="methodName"/> on <paramref name="declaringType"/> (its full
    /// metadata name, e.g. <c>"Stride.Graphics.PixelFormatExtensions"</c>) and unwraps each no-argument
    /// invocation to a plain member access, preserving the receiver and trivia. Also handles extension
    /// members and conditional access (<c>x?.Foo()</c> → <c>x?.Foo</c>). Calls passing arguments are left
    /// untouched (they can't become a property access). A cref loses its empty parameter list:
    /// <c>&lt;see cref="X.Foo()"/&gt;</c> → <c>&lt;see cref="X.Foo"/&gt;</c>.
    /// </summary>
    public static SymbolRewrite MethodToProperty(string declaringType, string methodName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(methodName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, methodName),
            static (editor, referenceNode, symbol) =>
            {
                if (referenceNode.Parent is NameMemberCrefSyntax cref)
                {
                    if (cref.Parameters is { Parameters.Count: 0 })
                        editor.ReplaceNode(cref, cref.WithParameters(null));
                    return;
                }

                // The reference location points at the member-name identifier; promote it to the whole
                // member access/binding — the invocation's Expression.
                var target = referenceNode;
                if (referenceNode.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == referenceNode)
                    target = memberAccess;
                else if (referenceNode.Parent is MemberBindingExpressionSyntax memberBinding && memberBinding.Name == referenceNode)
                    target = memberBinding;

                // Only a no-argument invocation of this member becomes a property. Anything else — already
                // a property access on an idempotent re-run, or a call with arguments — is left as-is.
                if (target.Parent is not InvocationExpressionSyntax invocation
                    || invocation.Expression != target
                    || invocation.ArgumentList.Arguments.Count != 0)
                    return;

                var rewritten = target.WithoutTrivia()
                    .WithLeadingTrivia(invocation.GetLeadingTrivia())
                    .WithTrailingTrivia(invocation.GetTrailingTrivia());
                editor.ReplaceNode(invocation, rewritten);
            }) { Description = $"Read `{TypeName(declaringType)}.{methodName}` as a property", Names = MemberNames(methodName) };
    }

    /// <summary>
    /// Migrates a renamed parameter at call sites: <c>x.Foo(count: 1)</c> → <c>x.Foo(indexCount: 1)</c>.
    /// Matches the method(s) named <paramref name="methodName"/> on <paramref name="declaringType"/> (its
    /// full metadata name) that have a parameter named <paramref name="oldParameterName"/>, and renames
    /// the matching named argument at every call site — invocations, object creations (including
    /// <c>new(...)</c>), <c>this</c>/<c>base</c> initializers and attributes. Positional arguments need no
    /// migration and are left untouched. Use <c>".ctor"</c> as <paramref name="methodName"/> for
    /// constructors.
    /// </summary>
    public static SymbolRewrite ParameterRename(string declaringType, string methodName, string oldParameterName, string newParameterName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(oldParameterName);
        ArgumentNullException.ThrowIfNull(newParameterName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, methodName)
                .Where(member => member is IMethodSymbol method && method.Parameters.Any(p => p.Name == oldParameterName)),
            (editor, referenceNode, symbol) =>
            {
                foreach (var nameColon in GetArgumentNameColons(referenceNode))
                {
                    if (nameColon.Name.Identifier.ValueText != oldParameterName)
                        continue;
                    editor.ReplaceNode(nameColon.Name, SyntaxFactory.IdentifierName(newParameterName).WithTriviaFrom(nameColon.Name));
                }
            })
            {
                Description = methodName == ".ctor" ? $"Rename the parameter `{oldParameterName}` of the `{TypeName(declaringType)}` constructor to `{newParameterName}`" : $"Rename the parameter `{oldParameterName}` of `{TypeName(declaringType)}.{methodName}` to `{newParameterName}`",
                // The named argument the rewrite renames
                Names = [oldParameterName],
            };
    }

    /// <summary>
    /// Migrates a removed parameter at call sites: <c>BufferPool.New(allocator, device, size)</c> → <c>BufferPool.New(device, size)</c>.
    /// Matches the method(s) named <paramref name="methodName"/> on <paramref name="declaringType"/> (its full metadata
    /// name) that have a parameter named <paramref name="parameterName"/>, and removes the argument passed to it, named or
    /// positional, at every invocation, object creation (including <c>new(...)</c>) and <c>this</c>/<c>base</c>
    /// initializer. The argument expression goes with its side effects: use it only for a parameter the method ignored.
    /// Use <c>".ctor"</c> as <paramref name="methodName"/> for constructors.
    /// </summary>
    public static SymbolRewrite ArgumentRemove(string declaringType, string methodName, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(parameterName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, methodName)
                .Where(member => member is IMethodSymbol method && method.Parameters.Any(p => p.Name == parameterName)),
            (editor, referenceNode, symbol) =>
            {
                if (GetArgumentList(referenceNode) is not { } argumentList || symbol is not IMethodSymbol method)
                    return;

                var index = method.Parameters.IndexOf(method.Parameters.First(p => p.Name == parameterName));
                var arguments = argumentList.Arguments;
                var argument = arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameterName);
                if (argument is null && index < arguments.Count && arguments.Take(index + 1).All(a => a.NameColon is null))
                    argument = arguments[index];
                if (argument is not null)
                    editor.RemoveNode(argument, SyntaxRemoveOptions.KeepNoTrivia);
            }) { Description = methodName == ".ctor" ? $"Remove the argument `{parameterName}` of the `{TypeName(declaringType)}` constructor" : $"Remove the argument `{parameterName}` of `{TypeName(declaringType)}.{methodName}`" };
    }

    /// <summary>
    /// Migrates a static member that moved to another (non-nested) type, optionally renamed:
    /// <c>Utilities.FreeMemory(p)</c> → <c>MemoryUtilities.Free(p)</c>. Alias and <c>using static</c>
    /// references become fully qualified, since the new type can't be assumed in scope. So do crefs:
    /// <c>&lt;see cref="Utilities.FreeMemory"/&gt;</c> → <c>&lt;see cref="MemoryUtilities.Free"/&gt;</c>.
    /// </summary>
    public static SymbolRewrite StaticMemberMove(string declaringType, string memberName, string newDeclaringType, string newMemberName = null)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(newDeclaringType);
        newMemberName ??= memberName;

        var oldTypeName = declaringType[(declaringType.LastIndexOf('.') + 1)..];
        var newTypeName = newDeclaringType[(newDeclaringType.LastIndexOf('.') + 1)..];
        var sameNamespace = declaringType[..^oldTypeName.Length] == newDeclaringType[..^newTypeName.Length];

        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, memberName),
            (editor, referenceNode, symbol) =>
            {
                // Anything that isn't the member-name identifier is left alone.
                if (referenceNode is not SimpleNameSyntax name || name.Identifier.ValueText != memberName)
                    return;

                // WithIdentifier keeps the type argument list of a generic name (Swap<T>).
                var newName = name.WithIdentifier(SyntaxFactory.Identifier(name.Identifier.LeadingTrivia, newMemberName, name.Identifier.TrailingTrivia));

                if (name.Parent is NameMemberCrefSyntax cref)
                {
                    // The parameter list of the cref stays
                    var newCref = cref.WithName(newName);
                    if (cref.Parent is QualifiedCrefSyntax qualifiedCref && qualifiedCref.Member == cref)
                        editor.ReplaceNode(qualifiedCref, qualifiedCref.WithContainer(NewType(qualifiedCref.Container, SyntaxFactory.ParseTypeName(newDeclaringType))).WithMember(newCref));
                    else
                        editor.ReplaceNode(cref, SyntaxFactory.QualifiedCref(SyntaxFactory.ParseTypeName(newDeclaringType), newCref.WithoutTrivia()).WithTriviaFrom(cref));
                }
                else if (name.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == name)
                {
                    var receiver = memberAccess.Expression;
                    var newReceiver = editor.SemanticModel.GetSymbolInfo(receiver).Symbol is ITypeSymbol
                        ? NewType(receiver, SyntaxFactory.ParseExpression(newDeclaringType))
                        : receiver;
                    editor.ReplaceNode(memberAccess, memberAccess.WithExpression(newReceiver).WithName(newName));
                }
                else if (name.Parent is not MemberBindingExpressionSyntax)
                {
                    // Bare reference through `using static OldType;`, which doesn't bring the new type
                    // (or even its namespace) in scope.
                    var qualified = SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        SyntaxFactory.ParseExpression(newDeclaringType),
                        newName.WithoutTrivia());
                    editor.ReplaceNode(name, qualified.WithTriviaFrom(name));
                }
                else
                {
                    editor.ReplaceNode(name, newName);
                }
            }) { Description = $"Move `{oldTypeName}.{memberName}` to `{newTypeName}.{newMemberName}`", Names = MemberNames(memberName) };

        // The new type in place of the old one: written the same way in the same namespace (Utilities → MemoryUtilities,
        // TestNs.Utilities → TestNs.MemoryUtilities), else as its full name
        TNode NewType<TNode>(TNode oldType, TNode fullName) where TNode : SyntaxNode
        {
            var typeName = oldType switch
            {
                MemberAccessExpressionSyntax qualified => qualified.Name,
                QualifiedNameSyntax qualified => qualified.Right,
                AliasQualifiedNameSyntax aliasQualified => aliasQualified.Name,
                _ => oldType as SimpleNameSyntax,
            };
            return sameNamespace && typeName is not null && typeName.Identifier.ValueText == oldTypeName
                ? oldType.ReplaceNode(typeName, SyntaxFactory.IdentifierName(newTypeName).WithTriviaFrom(typeName))
                : fullName.WithTriviaFrom(oldType);
        }
    }

    /// <summary>
    /// Migrates an instance member renamed on its type: <c>x.Foo(a)</c> → <c>x.Bar(a)</c>. Matches the member
    /// <paramref name="memberName"/> on <paramref name="declaringType"/> (its full metadata name) and renames each
    /// reference, keeping its receiver, arguments and trivia; conditional access and method groups too.
    /// </summary>
    /// <param name="leaveNumericUses">
    /// Whether a use of the member as a number (cast to a number or to another enum, or an operand of an arithmetic or ordering
    /// operator) is left as it is, for a member whose enum type changed its values: the compile error shows it.
    /// </param>
    public static SymbolRewrite MemberRename(string declaringType, string memberName, string newMemberName, bool leaveNumericUses = false)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(newMemberName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, memberName),
            (editor, referenceNode, symbol) =>
            {
                if (referenceNode is not SimpleNameSyntax name || name.Identifier.ValueText != memberName)
                    return;
                if (leaveNumericUses && IsUsedAsNumber(editor.SemanticModel, ReferenceExpression(name)))
                    return;

                editor.ReplaceNode(name, Renamed(name, newMemberName));
            }) { Description = $"Rename `{TypeName(declaringType)}.{memberName}` to `{newMemberName}`", Names = MemberNames(memberName) };
    }

    /// <summary>
    /// Migrates a type renamed or moved to another namespace: <c>OldNs.Foo</c> → <c>NewNs.Bar</c>, or
    /// <c>GraphicsResourceUsage</c> → <c>CpuAccess</c> in its namespace. Each reference is renamed, keeping its type arguments:
    /// declarations, casts, <c>typeof</c>, <c>nameof</c>, the receiver of a static member, crefs, and the <c>using</c>
    /// directives that name it. When the namespace changes, a qualified reference (in code, a <c>using</c> alias or a cref) gets
    /// the new full name, and the file of a simple one gets the <c>using</c> of the new namespace. A name of an alias stays. An
    /// attribute written without its suffix stays without it. A number cast to a renamed enum is left as it is, as the values of
    /// the new enum may differ: the compile error shows it.
    /// </summary>
    /// <param name="typeName">The full metadata name of the type, e.g. <c>"Stride.Rendering.Compositing.VRRendererSettings"</c>.</param>
    /// <param name="newTypeName">The new full name of the type, or its new name alone when it stays in its namespace.</param>
    public static SymbolRewrite TypeRename(string typeName, string newTypeName)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(newTypeName);
        var oldName = TypeName(typeName);
        oldName = oldName[(oldName.LastIndexOf('.') + 1)..];
        var oldNamespace = typeName[..^(oldName.Length + 1)];
        if (!newTypeName.Contains('.'))
            newTypeName = oldNamespace + "." + newTypeName;
        var newName = newTypeName[(newTypeName.LastIndexOf('.') + 1)..];
        var newNamespace = newTypeName[..^(newName.Length + 1)];
        var sameNamespace = oldNamespace == newNamespace;

        return new SymbolRewrite(
            compilation => compilation.GetTypeByMetadataName(typeName) is { } type ? [type] : [],
            (editor, referenceNode, symbol) =>
            {
                if (referenceNode is not SimpleNameSyntax name)
                    return;
                string identifier;
                if (name.Identifier.ValueText == oldName)
                    identifier = newName;
                // An attribute may be written without its suffix
                else if (name.Identifier.ValueText + "Attribute" == oldName && newName.EndsWith("Attribute", StringComparison.Ordinal))
                    identifier = newName[..^"Attribute".Length];
                else
                    return;

                if (symbol is ITypeSymbol { TypeKind: TypeKind.Enum } && IsCastOfAnotherType(editor.SemanticModel, name))
                    return;

                var renamed = Renamed(name, identifier);
                switch (name.Parent)
                {
                    case QualifiedNameSyntax qualified when qualified.Right == name:
                        editor.ReplaceNode(qualified, sameNamespace ? qualified.WithRight(renamed) : SyntaxFactory.ParseTypeName(FullName(qualified)).WithTriviaFrom(qualified));
                        return;
                    case MemberAccessExpressionSyntax access when access.Name == name:
                        editor.ReplaceNode(access, sameNamespace ? access.WithName(renamed) : SyntaxFactory.ParseExpression(FullName(access)).WithTriviaFrom(access));
                        return;
                    case NameMemberCrefSyntax cref when cref.Parent is QualifiedCrefSyntax qualifiedCref && qualifiedCref.Member == cref:
                        editor.ReplaceNode(qualifiedCref, sameNamespace
                            ? qualifiedCref.WithMember(cref.WithName(renamed))
                            : SyntaxFactory.QualifiedCref(SyntaxFactory.ParseTypeName(newNamespace), cref.WithName(renamed.WithoutTrivia())).WithTriviaFrom(qualifiedCref));
                        return;
                }

                editor.ReplaceNode(name, renamed);
                // Import the namespace once per file (the callback sees the root as edited so far)
                if (!sameNamespace)
                    editor.ReplaceNode(editor.OriginalRoot, (root, _) => root is CompilationUnitSyntax unit ? AddUsing(unit, newNamespace) : root);
            }) { Description = sameNamespace ? $"Rename `{oldName}` to `{newName}`" : $"Rename `{oldName}` to `{newTypeName}`", Names = TypeNames(typeName) };

        // A reference through global:: keeps it
        string FullName(SyntaxNode qualified) => qualified.ToString().StartsWith("global::", StringComparison.Ordinal) ? "global::" + newTypeName : newTypeName;

        // The type of a cast whose operand is not of that type: (OldEnum)2. The type is compared as this document binds it, as the
        // symbol of the reference may come from another project that sees the type through its source rather than its assembly.
        static bool IsCastOfAnotherType(SemanticModel semanticModel, SimpleNameSyntax name)
        {
            SyntaxNode typeSyntax = name;
            while (typeSyntax.Parent is QualifiedNameSyntax qualified && qualified.Right == typeSyntax
                || typeSyntax.Parent is AliasQualifiedNameSyntax aliasQualified && aliasQualified.Name == typeSyntax)
                typeSyntax = typeSyntax.Parent;
            return typeSyntax.Parent is CastExpressionSyntax cast && cast.Type == typeSyntax
                && !SymbolEqualityComparer.Default.Equals(semanticModel.GetTypeInfo(cast.Expression).Type, semanticModel.GetTypeInfo(cast.Type).Type);
        }
    }

    /// <summary>
    /// Migrates a parameter or a member that types lost, where its value said what they now always do:
    /// <c>Texture.New2D(device, 64, 64, format, flags, GraphicsResourceUsage.Default)</c> → <c>Texture.New2D(device, 64, 64, format, flags)</c>.
    /// Removes the argument, the object initializer assignment or the assignment statement that gives one of the members of an enum,
    /// as written, to a method, constructor, property or field of one of the types. A value through a conditional or a variable stays,
    /// for the compile error. Put this rewrite after the other rewrites of its batch, as the nodes it removes may hold their edits.
    /// </summary>
    /// <param name="enumType">The full metadata name of the enum.</param>
    /// <param name="memberNames">The members whose value goes.</param>
    /// <param name="forTypes">The full names of the types whose parameter or member went.</param>
    public static SymbolRewrite EnumValueRemove(string enumType, string[] memberNames, string[] forTypes)
    {
        ArgumentNullException.ThrowIfNull(enumType);
        ArgumentNullException.ThrowIfNull(memberNames);
        ArgumentNullException.ThrowIfNull(forTypes);
        return new SymbolRewrite(
            compilation => memberNames.SelectMany(m => ResolveMembers(compilation, enumType, m)).Where(x => x is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum }),
            (editor, referenceNode, symbol) =>
            {
                if (referenceNode is not SimpleNameSyntax name || name.Parent is NameMemberCrefSyntax)
                    return;

                var expression = SkipParentheses(ReferenceExpression(name));
                if (!GoesTo(editor.SemanticModel, expression, forTypes))
                    return;
                switch (expression.Parent)
                {
                    case ArgumentSyntax argument:
                        editor.RemoveNode(argument, SyntaxRemoveOptions.KeepNoTrivia);
                        break;
                    case AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment:
                        editor.RemoveNode(assignment, SyntaxRemoveOptions.KeepNoTrivia);
                        break;
                    case AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement }:
                        editor.RemoveNode(statement, SyntaxRemoveOptions.KeepNoTrivia);
                        break;
                }
            }) { Description = $"Remove the arguments and assignments that give {string.Join(", ", memberNames.Select(m => $"`{TypeName(enumType)}.{m}`"))} to {string.Join(" or ", forTypes.Select(t => $"`{TypeName(t)}`"))}",
                 Names = memberNames };
    }

    /// <summary>
    /// Migrates a member of an enum renamed: <c>GraphicsResourceUsage.Dynamic</c> → <c>GraphicsResourceUsage.Write</c>. Only
    /// the name of the member changes, so that it composes with a <see cref="TypeRename"/> of the enum in the same batch
    /// (<c>CpuAccess.Write</c>), through <c>using static</c> too. A use of the member as a number (cast to a number or to
    /// another enum, or an operand of an arithmetic or ordering operator) is left as it is, as its value may have changed: the
    /// compile error shows it.
    /// </summary>
    /// <param name="enumType">The full metadata name of the enum.</param>
    /// <param name="memberName">The member.</param>
    /// <param name="newMemberName">Its new name.</param>
    /// <param name="mergedWith">
    /// The member of the enum that also becomes <paramref name="newMemberName"/>, when two members merge into one. A test of
    /// <paramref name="memberName"/> would then also match that member, so the member is renamed only where it is a value: assigned,
    /// returned, passed for a parameter of the enum type, or a default value. A test of it (<c>==</c>, <c>!=</c>, a pattern, a case
    /// label) is left as it is, except where the test of <paramref name="mergedWith"/> does the same: in an <c>or</c> pattern with it,
    /// and in a <c>switch</c> where its case label or arm has the same body as the one of <paramref name="mergedWith"/>, its label or
    /// arm goes. A cref of it stays too, as it says something of that member alone. Put this rewrite after the other rewrites of its
    /// batch, as the labels and arms it removes may hold their edits.
    /// </param>
    public static SymbolRewrite EnumMemberRename(string enumType, string memberName, string newMemberName, string mergedWith = null)
    {
        ArgumentNullException.ThrowIfNull(enumType);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(newMemberName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, enumType, memberName).Where(x => x is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum }),
            (editor, referenceNode, symbol) =>
            {
                if (referenceNode is not SimpleNameSyntax name || name.Identifier.ValueText != memberName)
                    return;

                // A cref of a merged member says something of that member alone: it stays. A cref has no value that goes anywhere.
                if (name.Parent is NameMemberCrefSyntax)
                {
                    if (mergedWith is null)
                        editor.ReplaceNode(name, Renamed(name, newMemberName));
                    return;
                }

                var expression = SkipParentheses(ReferenceExpression(name));
                if (IsUsedAsNumber(editor.SemanticModel, expression))
                    return;
                if (mergedWith is null)
                {
                    editor.ReplaceNode(name, Renamed(name, newMemberName));
                    return;
                }

                // The enum as this document binds it: the symbol of the reference may come from another project, which sees the
                // enum through its source rather than its assembly
                if (editor.SemanticModel.GetTypeInfo(expression).Type is not INamedTypeSymbol type)
                    return;
                if (IsValue(editor.SemanticModel, expression, type))
                    editor.ReplaceNode(name, Renamed(name, newMemberName));
                else
                    MergeTest(editor, expression, type);
            }) { Description = mergedWith is null ? $"Rename `{TypeName(enumType)}.{memberName}` to `{newMemberName}`" : $"Rename `{TypeName(enumType)}.{memberName}` to `{newMemberName}`, as `{mergedWith}` is",
                 Names = MemberNames(memberName) };

        // Where the member is a value the code gives on: a variable, field or parameter default value, the right of an assignment, a
        // returned value, or an argument for a parameter of the enum type; through a conditional or a switch expression
        static bool IsValue(SemanticModel semanticModel, ExpressionSyntax expression, INamedTypeSymbol type)
        {
            var node = OutermostValue(expression);
            return node.Parent switch
            {
                EqualsValueClauseSyntax => true,
                AssignmentExpressionSyntax assignment => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Right == node,
                ReturnStatementSyntax or ArrowExpressionClauseSyntax or LambdaExpressionSyntax => true,
                ArgumentSyntax argument => semanticModel.GetOperation(argument) is IArgumentOperation { Parameter: { } parameter }
                    && SymbolEqualityComparer.Default.Equals(parameter.OriginalDefinition.Type, type),
                _ => false,
            };
        }

        // A test of the member that a test of mergedWith next to it already does: the label, arm or alternative goes
        void MergeTest(DocumentEditor editor, ExpressionSyntax expression, INamedTypeSymbol type)
        {
            var semanticModel = editor.SemanticModel;
            switch (expression.Parent)
            {
                case CaseSwitchLabelSyntax label:
                    MergeLabel(label);
                    break;

                case ConstantPatternSyntax { Parent: CasePatternSwitchLabelSyntax { WhenClause: null } label }:
                    MergeLabel(label);
                    break;

                case ConstantPatternSyntax { Parent: BinaryPatternSyntax binary } pattern when binary.IsKind(SyntaxKind.OrPattern):
                {
                    // Default or Immutable: the alternative goes, when mergedWith is one of the or-pattern
                    SyntaxNode top = binary;
                    while (top.Parent is BinaryPatternSyntax parent && parent.IsKind(SyntaxKind.OrPattern))
                        top = parent;
                    var alternatives = top.DescendantNodesAndSelf(x => x is BinaryPatternSyntax b && b.IsKind(SyntaxKind.OrPattern)).OfType<ConstantPatternSyntax>();
                    if (!alternatives.Any(x => IsMergedWith(x.Expression)))
                        break;
                    var keepLeft = binary.Right == pattern;
                    editor.ReplaceNode(binary, (current, _) =>
                    {
                        var currentBinary = (BinaryPatternSyntax)current;
                        return (keepLeft ? currentBinary.Left : currentBinary.Right).WithTriviaFrom(currentBinary);
                    });
                    break;
                }

                case ConstantPatternSyntax { Parent: SwitchExpressionArmSyntax { WhenClause: null } arm }:
                {
                    var switchExpression = (SwitchExpressionSyntax)arm.Parent;
                    if (switchExpression.Arms.Any(x => x != arm && x.WhenClause is null && x.Pattern is ConstantPatternSyntax constant && IsMergedWith(constant.Expression)
                        && SyntaxFactory.AreEquivalent(x.Expression, arm.Expression, topLevel: false)))
                        editor.RemoveNode(arm, SyntaxRemoveOptions.KeepNoTrivia);
                    break;
                }
            }

            void MergeLabel(SwitchLabelSyntax label)
            {
                var section = (SwitchSectionSyntax)label.Parent;
                var switchStatement = (SwitchStatementSyntax)section.Parent;
                var mergedSection = switchStatement.Sections.FirstOrDefault(x => x.Labels.Any(IsMergedWithLabel));
                if (mergedSection is null)
                    return;
                if (mergedSection != section && !SyntaxFactory.AreEquivalent(mergedSection.Statements, section.Statements, topLevel: false))
                    return;

                // The whole section when the label was its only one
                if (mergedSection != section && section.Labels.Count == 1)
                    editor.RemoveNode(section, SyntaxRemoveOptions.KeepNoTrivia);
                else
                    editor.RemoveNode(label, SyntaxRemoveOptions.KeepNoTrivia);
            }

            bool IsMergedWithLabel(SwitchLabelSyntax label) => label switch
            {
                CaseSwitchLabelSyntax caseLabel => IsMergedWith(caseLabel.Value),
                CasePatternSwitchLabelSyntax { WhenClause: null, Pattern: ConstantPatternSyntax constant } => IsMergedWith(constant.Expression),
                _ => false,
            };

            bool IsMergedWith(ExpressionSyntax value)
                => semanticModel.GetSymbolInfo(value).Symbol is IFieldSymbol field && field.Name == mergedWith
                    && SymbolEqualityComparer.Default.Equals(field.ContainingType, type);
        }
    }

    // Where the value goes to one of the types: an argument for a method or constructor of it, or the right of an assignment to a
    // property or field of it
    private static bool GoesTo(SemanticModel semanticModel, ExpressionSyntax expression, string[] typeNames)
    {
        var node = OutermostValue(expression);
        var target = node.Parent switch
        {
            ArgumentSyntax argument => (semanticModel.GetOperation(argument) as IArgumentOperation)?.Parameter?.ContainingSymbol,
            AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Right == node
                => semanticModel.GetSymbolInfo(assignment.Left).Symbol,
            _ => null,
        };
        return target?.ContainingType is { } type && typeNames.Contains(type.ToDisplayString());
    }

    // The expression a conditional or a switch expression gives the value through
    private static SyntaxNode OutermostValue(ExpressionSyntax expression)
    {
        SyntaxNode node = expression;
        while (true)
        {
            if (node.Parent is ConditionalExpressionSyntax conditional && conditional.Condition != node)
                node = SkipParentheses(conditional);
            else if (node.Parent is SwitchExpressionArmSyntax arm && arm.Expression == node)
                node = SkipParentheses((SwitchExpressionSyntax)arm.Parent);
            else
                return node;
        }
    }

    // A simple name with another identifier; WithIdentifier keeps the type argument list of a generic name
    private static SimpleNameSyntax Renamed(SimpleNameSyntax name, string newName)
        => name.WithIdentifier(SyntaxFactory.Identifier(name.Identifier.LeadingTrivia, newName, name.Identifier.TrailingTrivia));

    // The expression a member reference is: x.Member, x?.Member (the whole conditional access), or the name alone
    private static ExpressionSyntax ReferenceExpression(SimpleNameSyntax name)
    {
        ExpressionSyntax expression = name;
        if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
            expression = access;
        else if (name.Parent is MemberBindingExpressionSyntax binding && binding.Name == name)
            expression = binding;
        while (expression.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == expression)
            expression = conditional;
        return expression;
    }

    private static ExpressionSyntax SkipParentheses(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized;
        return expression;
    }

    // A value used as a number: cast to another type, or an operand of an arithmetic, bitwise or ordering operator or pattern
    private static bool IsUsedAsNumber(SemanticModel semanticModel, ExpressionSyntax expression)
    {
        expression = SkipParentheses(expression);
        return expression.Parent switch
        {
            CastExpressionSyntax cast => !SymbolEqualityComparer.Default.Equals(semanticModel.GetTypeInfo(cast.Type).Type, semanticModel.GetTypeInfo(expression).Type),
            BinaryExpressionSyntax binary => binary.Kind() is not (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.CoalesceExpression
                or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or SyntaxKind.AsExpression or SyntaxKind.IsExpression),
            AssignmentExpressionSyntax assignment => assignment.Kind() is not (SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression),
            PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or RelationalPatternSyntax => true,
            _ => false,
        };
    }

    /// <summary>
    /// Migrates a removed method that returned its receiver, so that the call can simply go:
    /// <c>Buffer.New(...).RecreateWith(data)</c> → <c>Buffer.New(...)</c>. Matches the method
    /// <paramref name="methodName"/> on <paramref name="declaringType"/> (its full metadata name) and
    /// replaces each invocation by its receiver, preserving trivia. Also handles conditional access
    /// (<c>x?.Foo(a)</c> → <c>x</c>). Other reference forms (method groups, cref) are left untouched.
    /// A removed method that returned nothing fits too: its calls are statements, which go.
    /// </summary>
    public static SymbolRewrite FluentCallRemove(string declaringType, string methodName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(methodName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, methodName),
            static (editor, referenceNode, symbol) =>
            {
                if (referenceNode.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == referenceNode
                    && memberAccess.Parent is InvocationExpressionSyntax invocation && invocation.Expression == memberAccess)
                {
                    ReplaceByReceiver(editor, invocation, memberAccess.Expression);
                }
                else if (referenceNode.Parent is MemberBindingExpressionSyntax memberBinding && memberBinding.Name == referenceNode
                    && memberBinding.Parent is InvocationExpressionSyntax conditionalInvocation
                    && conditionalInvocation.Parent is ConditionalAccessExpressionSyntax conditionalAccess && conditionalAccess.WhenNotNull == conditionalInvocation)
                {
                    ReplaceByReceiver(editor, conditionalAccess, conditionalAccess.Expression);
                }
            }) { Description = $"Remove the calls of `{TypeName(declaringType)}.{methodName}`", Names = MemberNames(methodName) };

        // Where the value of the call is discarded, the receiver stays only if it is a statement itself (x.Foo(a); goes,
        // New().Foo(a); becomes New();)
        static void ReplaceByReceiver(DocumentEditor editor, ExpressionSyntax call, ExpressionSyntax receiver)
        {
            if (!IsValueDiscarded(editor.SemanticModel, call)
                || receiver is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or AwaitExpressionSyntax)
            {
                editor.ReplaceNode(call, receiver.WithTriviaFrom(call));
                return;
            }

            switch (call.Parent)
            {
                case ExpressionStatementSyntax statement:
                    RemoveStatement(editor, statement);
                    break;
                case ForStatementSyntax:
                    editor.RemoveNode(call);
                    break;
                case AnonymousFunctionExpressionSyntax function:
                    editor.ReplaceNode(function, function.WithExpressionBody(null).WithBlock(SyntaxFactory.Block()));
                    break;
                case ArrowExpressionClauseSyntax { Parent: BaseMethodDeclarationSyntax member }:
                    editor.ReplaceNode(member, member.WithExpressionBody(null).WithSemicolonToken(default).WithBody(SyntaxFactory.Block()));
                    break;
                case ArrowExpressionClauseSyntax { Parent: LocalFunctionStatementSyntax member }:
                    editor.ReplaceNode(member, member.WithExpressionBody(null).WithSemicolonToken(default).WithBody(SyntaxFactory.Block()));
                    break;
                case ArrowExpressionClauseSyntax { Parent: AccessorDeclarationSyntax member }:
                    editor.ReplaceNode(member, member.WithExpressionBody(null).WithSemicolonToken(default).WithBody(SyntaxFactory.Block()));
                    break;
            }
        }
    }

    // A statement, a for-loop initializer or increment, and the expression body of a member or lambda returning nothing
    private static bool IsValueDiscarded(SemanticModel semanticModel, ExpressionSyntax call)
    {
        return call.Parent switch
        {
            ExpressionStatementSyntax => true,
            ForStatementSyntax forStatement => forStatement.Initializers.Contains(call) || forStatement.Incrementors.Contains(call),
            ArrowExpressionClauseSyntax arrow => semanticModel.GetDeclaredSymbol(arrow.Parent) is IMethodSymbol method && ReturnsNothing(method),
            AnonymousFunctionExpressionSyntax function => semanticModel.GetSymbolInfo(function).Symbol is IMethodSymbol method && ReturnsNothing(method),
            _ => false,
        };

        // An async method returning a plain Task or ValueTask discards its expression body too
        static bool ReturnsNothing(IMethodSymbol method)
            => method.ReturnsVoid || method.IsAsync && method.ReturnType is INamedTypeSymbol { IsGenericType: false };
    }

    /// <summary>
    /// Migrates the blocking <c>GetData</c> of a resource to <c>ReadBack</c> and <c>Wait</c>: <c>t.GetData&lt;T&gt;(cl, 1)</c> →
    /// <c>t.ReadBack&lt;T&gt;(cl, 1).Wait()</c>, and <c>t.GetData(cl, data, 1)</c> → <c>t.ReadBack&lt;T&gt;(cl, 1).Wait(data)</c>. The type
    /// argument is written, also where the call inferred it. The other arguments stay as written, named ones too, and a
    /// <c>doNotWait: false</c> goes. A call that reads into a destination stays, for the compile error, when its result is used
    /// or its <c>doNotWait</c> is another value. So do the overloads that take a staging resource, and method groups.
    /// </summary>
    /// <param name="declaringType">The full metadata name of the resource type, e.g. <c>"Stride.Graphics.Texture"</c>.</param>
    /// <param name="withRange">
    /// Whether <c>ReadBack</c> takes the offset and the count of the elements it reads, as the one of a Buffer, whose <c>GetData</c>
    /// read as many elements as the destination holds: the destination gives the count,
    /// <c>b.ReadBack&lt;T&gt;(cl, 0, data.Length).Wait(data)</c>, and a <c>ref</c> one in a statement is one element,
    /// <c>x = b.ReadBack&lt;T&gt;(cl, 0, 1).Wait()[0];</c>. A destination that is not a name or a member access stays, for the
    /// compile error, as the count would evaluate it a second time.
    /// </param>
    public static SymbolRewrite GetDataToReadBack(string declaringType, bool withRange = false)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, "GetData").Where(IsBlockingRead),
            (editor, referenceNode, symbol) =>
            {
                var semanticModel = editor.SemanticModel;
                if (CallOf(semanticModel, referenceNode) is not { } operation)
                    return;

                var method = operation.TargetMethod;
                var elementType = method.IsGenericMethod ? method.TypeArguments[0] : method.ContainingType.TypeArguments.FirstOrDefault();
                if (elementType is null)
                    return;
                var invocation = (InvocationExpressionSyntax)operation.Syntax;
                var arguments = invocation.ArgumentList.Arguments;
                var destination = ArgumentIndex(operation, "toData");
                var doNotWait = ArgumentIndex(operation, "doNotWait");
                if (doNotWait >= 0 && !arguments[doNotWait].Expression.IsKind(SyntaxKind.FalseLiteralExpression))
                    return;

                var readBack = SyntaxFactory.GenericName(SyntaxFactory.Identifier("ReadBack"), SyntaxFactory.TypeArgumentList(
                    SyntaxFactory.SingletonSeparatedList(SyntaxFactory.ParseTypeName(elementType.ToMinimalDisplayString(semanticModel, invocation.SpanStart)))));
                if (destination < 0)
                {
                    editor.ReplaceNode(invocation, (current, _) =>
                    {
                        var call = (InvocationExpressionSyntax)current;
                        return Wait(CallWithName(call, readBack, call.ArgumentList));
                    });
                    return;
                }

                // Texture.GetData returned whether it read the data
                if (!IsValueDiscarded(semanticModel, OutermostAccess(invocation)))
                    return;
                int[] removed = doNotWait < 0 ? [destination] : [destination, doNotWait];
                if (arguments[destination].RefKindKeyword.IsKind(SyntaxKind.RefKeyword))
                {
                    // x = b?.ReadBack... would not compile
                    if (!withRange || invocation.Parent is not ExpressionStatementSyntax || invocation.Expression is MemberBindingExpressionSyntax)
                        return;
                    editor.ReplaceNode(invocation, (current, _) =>
                    {
                        var call = (InvocationExpressionSyntax)current;
                        var target = call.ArgumentList.Arguments[destination].Expression;
                        var read = Wait(CallWithName(call, readBack, AddArguments(RemoveArguments(call.ArgumentList, removed), NumberLiteral(0), NumberLiteral(1))));
                        var element = SyntaxFactory.ElementAccessExpression(read.WithoutTrivia(),
                            SyntaxFactory.BracketedArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(NumberLiteral(0)))));
                        return SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, target.WithoutTrivia(),
                                SyntaxFactory.Token(SyntaxKind.EqualsToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space), element)
                            .WithTriviaFrom(call);
                    });
                    return;
                }

                // The count names the destination a second time
                if (withRange && !IsNameOrMemberAccess(arguments[destination].Expression))
                    return;
                editor.ReplaceNode(invocation, (current, _) =>
                {
                    var call = (InvocationExpressionSyntax)current;
                    var data = call.ArgumentList.Arguments[destination].Expression.WithoutTrivia();
                    var readBackArguments = RemoveArguments(call.ArgumentList, removed);
                    if (withRange)
                        readBackArguments = AddArguments(readBackArguments, NumberLiteral(0), Access(data, SyntaxFactory.IdentifierName("Length")));
                    return Wait(CallWithName(call, readBack, readBackArguments), data);
                });
            }) { Description = $"Read back with `ReadBack` and `Wait` instead of `{TypeName(declaringType)}.GetData`" };

        static bool IsNameOrMemberAccess(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax => true,
            MemberAccessExpressionSyntax access when access.IsKind(SyntaxKind.SimpleMemberAccessExpression)
                => access.Expression is ThisExpressionSyntax or BaseExpressionSyntax || IsNameOrMemberAccess(access.Expression),
            _ => false,
        };
    }

    /// <summary>
    /// Migrates the blocking image reads of a texture to <c>ReadBackImage</c> and <c>Wait</c>: <c>t.GetDataAsImage(cl)</c> →
    /// <c>t.ReadBackImage(cl).Wait()</c>, and the statement <c>t.Save(cl, stream, fileType);</c> →
    /// <c>using (var image = t.ReadBackImage(cl).Wait()) image.Save(stream, fileType);</c>, which disposes the image as
    /// <c>Save</c> did. A <c>Save</c> that is not a statement stays, for the compile error. So do the overloads that take a
    /// staging texture, and method groups.
    /// </summary>
    /// <param name="declaringType">The full metadata name of the texture type, e.g. <c>"Stride.Graphics.Texture"</c>.</param>
    public static SymbolRewrite ImageReadsToReadBackImage(string declaringType)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, "GetDataAsImage").Concat(ResolveMembers(compilation, declaringType, "Save")).Where(IsBlockingRead),
            (editor, referenceNode, symbol) =>
            {
                var semanticModel = editor.SemanticModel;
                if (CallOf(semanticModel, referenceNode) is not { } operation)
                    return;
                var invocation = (InvocationExpressionSyntax)operation.Syntax;
                var commandList = ArgumentIndex(operation, "commandList");
                if (commandList < 0)
                    return;

                var readBackImage = SyntaxFactory.IdentifierName("ReadBackImage");
                if (operation.TargetMethod.Name == "GetDataAsImage")
                {
                    editor.ReplaceNode(invocation, (current, _) =>
                    {
                        var call = (InvocationExpressionSyntax)current;
                        return Wait(CallWithName(call, readBackImage, call.ArgumentList));
                    });
                    return;
                }

                // The arguments of Image.Save, in its order: their names differ
                if (invocation.Parent is not ExpressionStatementSyntax statement || invocation.Expression is MemberBindingExpressionSyntax)
                    return;
                var saveArguments = operation.Arguments
                    .Where(x => x.ArgumentKind == ArgumentKind.Explicit && x.Parameter?.Name != "commandList")
                    .OrderBy(x => x.Parameter?.Ordinal)
                    .Select(x => invocation.ArgumentList.Arguments.IndexOf((ArgumentSyntax)x.Syntax))
                    .ToList();
                var name = UniqueName(semanticModel, statement.SpanStart, "image");
                editor.ReplaceNode(statement, (current, _) =>
                {
                    var currentStatement = (ExpressionStatementSyntax)current;
                    var call = (InvocationExpressionSyntax)currentStatement.Expression;
                    var image = Wait(CallWithName(call, readBackImage, SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(call.ArgumentList.Arguments[commandList].WithoutTrivia()))));
                    var save = SyntaxFactory.InvocationExpression(
                        Access(SyntaxFactory.IdentifierName(name), SyntaxFactory.IdentifierName("Save")),
                        AddArguments(SyntaxFactory.ArgumentList(), saveArguments.Select(i => call.ArgumentList.Arguments[i].Expression.WithoutTrivia()).ToArray()));
                    var declaration = SyntaxFactory.VariableDeclaration(
                        SyntaxFactory.IdentifierName("var").WithTrailingTrivia(SyntaxFactory.Space),
                        SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(SyntaxFactory.Identifier(name).WithTrailingTrivia(SyntaxFactory.Space))
                            .WithInitializer(SyntaxFactory.EqualsValueClause(SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTrailingTrivia(SyntaxFactory.Space), image.WithoutTrivia()))));
                    return SyntaxFactory.UsingStatement(declaration, null, SyntaxFactory.ExpressionStatement(save, currentStatement.SemicolonToken))
                        .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                        .WithCloseParenToken(SyntaxFactory.Token(SyntaxKind.CloseParenToken).WithTrailingTrivia(SyntaxFactory.Space))
                        .WithLeadingTrivia(currentStatement.GetLeadingTrivia());
                });
            }) { Description = $"Read back with `ReadBackImage` and `Wait` instead of `{TypeName(declaringType)}.GetDataAsImage` and `{TypeName(declaringType)}.Save`" };

        // A name no symbol has where the statement is
        static string UniqueName(SemanticModel semanticModel, int position, string name)
        {
            var candidate = name;
            for (var i = 1; !semanticModel.LookupSymbols(position, name: candidate).IsEmpty; i++)
                candidate = name + i;
            return candidate;
        }
    }

    // A blocking read: not one of the overloads that read through a staging resource of the caller
    private static bool IsBlockingRead(ISymbol member)
        => member is IMethodSymbol method && !method.Parameters.Any(x => x.Name.StartsWith("staging", StringComparison.Ordinal));

    // The call of the referenced method through its name: x.M(...), x?.M(...) or M(...)
    private static IInvocationOperation CallOf(SemanticModel semanticModel, SyntaxNode referenceNode)
    {
        if (referenceNode is not SimpleNameSyntax name)
            return null;
        ExpressionSyntax callee = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access,
            MemberBindingExpressionSyntax binding when binding.Name == name => binding,
            _ => name,
        };
        return callee.Parent is InvocationExpressionSyntax invocation && invocation.Expression == callee
            ? semanticModel.GetOperation(invocation) as IInvocationOperation
            : null;
    }

    // The index of the argument written for a parameter, or -1
    private static int ArgumentIndex(IInvocationOperation operation, string parameterName)
    {
        var argument = operation.Arguments.FirstOrDefault(x => x.ArgumentKind == ArgumentKind.Explicit && x.Parameter?.Name == parameterName);
        return argument?.Syntax is ArgumentSyntax syntax ? ((InvocationExpressionSyntax)operation.Syntax).ArgumentList.Arguments.IndexOf(syntax) : -1;
    }

    // The call of another method on the same receiver: x.M(a) → x.N(b), x?.M(a) → x?.N(b), M(a) → N(b)
    private static InvocationExpressionSyntax CallWithName(InvocationExpressionSyntax call, SimpleNameSyntax name, ArgumentListSyntax arguments)
    {
        ExpressionSyntax callee = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.WithName(name.WithTriviaFrom(access.Name)),
            MemberBindingExpressionSyntax binding => binding.WithName(name.WithTriviaFrom(binding.Name)),
            _ => name.WithTriviaFrom(call.Expression),
        };
        return call.WithExpression(callee).WithArgumentList(arguments);
    }

    // pending.Wait() or pending.Wait(destination), with the trailing trivia of the pending call
    private static InvocationExpressionSyntax Wait(InvocationExpressionSyntax pending, ExpressionSyntax destination = null)
    {
        var arguments = destination is null ? SyntaxFactory.ArgumentList() : SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(destination)));
        return SyntaxFactory.InvocationExpression(Access(pending.WithoutTrailingTrivia(), SyntaxFactory.IdentifierName("Wait")), arguments)
            .WithTrailingTrivia(pending.GetTrailingTrivia());
    }

    private static ArgumentListSyntax RemoveArguments(ArgumentListSyntax list, int[] indices)
    {
        var arguments = list.Arguments;
        foreach (var index in indices.OrderDescending())
            arguments = arguments.RemoveAt(index);
        return list.WithArguments(arguments);
    }

    private static ArgumentListSyntax AddArguments(ArgumentListSyntax list, params ExpressionSyntax[] expressions)
    {
        var items = list.Arguments.GetWithSeparators();
        foreach (var expression in expressions)
        {
            if (items.Count > 0)
                items = items.Add(SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space));
            items = items.Add(SyntaxFactory.Argument(expression));
        }
        return list.WithArguments(SyntaxFactory.SeparatedList<ArgumentSyntax>(items));
    }

    private static LiteralExpressionSyntax NumberLiteral(int value)
        => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(value));

    // The call itself, or the conditional access it ends (x?.M(a))
    private static ExpressionSyntax OutermostAccess(ExpressionSyntax call)
    {
        while (call.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == call)
            call = conditional;
        return call;
    }

    /// <summary>
    /// Migrates a removed member that user code only assigned or subscribed to: the statements
    /// <c>x.Reload = ...;</c>, <c>x.DeviceReset += ...;</c> and <c>x.DeviceReset -= ...;</c> are removed,
    /// and so is the entry <c>Reload = ...</c> of an object initializer or a <c>with</c> expression.
    /// Matches the member <paramref name="memberName"/> on <paramref name="declaringType"/> (its full
    /// metadata name). A read of the member is left untouched: the code around it needs manual porting,
    /// and the compile error shows where.
    /// </summary>
    public static SymbolRewrite AssignmentRemove(string declaringType, string memberName)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(memberName);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, memberName),
            static (editor, referenceNode, symbol) =>
            {
                var target = referenceNode;
                if (referenceNode.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == referenceNode)
                    target = memberAccess;

                if (target.Parent is not AssignmentExpressionSyntax assignment || assignment.Left != target)
                    return;

                if (assignment.Parent is ExpressionStatementSyntax statement)
                {
                    RemoveStatement(editor, statement);
                }
                else if (assignment.Parent is InitializerExpressionSyntax initializer
                    && initializer.Kind() is SyntaxKind.ObjectInitializerExpression or SyntaxKind.WithInitializerExpression)
                {
                    // An entry of an object initializer or a with expression: the entry goes, the rest stays.
                    editor.RemoveNode(assignment, SyntaxRemoveOptions.KeepNoTrivia);
                }
            }) { Description = $"Remove the assignments and subscriptions of `{TypeName(declaringType)}.{memberName}`", Names = MemberNames(memberName) };
    }

    /// <summary>
    /// Removes a statement. One that is not in a list of statements (the body of an <c>if</c>, <c>else</c>, loop or
    /// <c>using</c> without braces, or a labeled statement) cannot go, so it becomes an empty block.
    /// </summary>
    private static void RemoveStatement(SyntaxEditor editor, StatementSyntax statement)
    {
        switch (statement.Parent)
        {
            case BlockSyntax or SwitchSectionSyntax:
                editor.RemoveNode(statement, SyntaxRemoveOptions.KeepNoTrivia);
                break;
            case GlobalStatementSyntax globalStatement:
                editor.RemoveNode(globalStatement, SyntaxRemoveOptions.KeepNoTrivia);
                break;
            default:
                editor.ReplaceNode(statement, SyntaxFactory.Block().WithTriviaFrom(statement));
                break;
        }
    }

    /// <summary>
    /// Finds the argument list the referenced member is called with, and yields the
    /// <see cref="NameColonSyntax"/> of each named argument in it. Reference forms without an argument
    /// list (method groups, <c>nameof</c>, cref) yield nothing.
    /// </summary>
    private static IEnumerable<NameColonSyntax> GetArgumentNameColons(SyntaxNode referenceNode)
    {
        if (GetArgumentList(referenceNode) is { } argumentList)
        {
            foreach (var argument in argumentList.Arguments)
            {
                if (argument.NameColon is not null)
                    yield return argument.NameColon;
            }
        }
        else if (ClimbNameWrappers(referenceNode) is var target && target.Parent is AttributeSyntax attribute && attribute.Name == target && attribute.ArgumentList is not null)
        {
            foreach (var argument in attribute.ArgumentList.Arguments)
            {
                if (argument.NameColon is not null)
                    yield return argument.NameColon;
            }
        }
    }

    /// <summary>
    /// Finds the argument list the referenced member is called or constructed with: an invocation, an object creation, a
    /// <c>this</c>/<c>base</c> initializer or a primary constructor base. Other reference forms (attributes, method groups,
    /// <c>nameof</c>, cref) give <see langword="null"/>.
    /// </summary>
    private static ArgumentListSyntax GetArgumentList(SyntaxNode referenceNode)
    {
        var target = ClimbNameWrappers(referenceNode);
        return target switch
        {
            // Implicit object creation (`new(...)`) and this(...)/base(...) initializers: the reference
            // location is the construct itself.
            BaseObjectCreationExpressionSyntax creation => creation.ArgumentList,
            ConstructorInitializerSyntax initializer => initializer.ArgumentList,
            _ when target.Parent is InvocationExpressionSyntax invocation && invocation.Expression == target => invocation.ArgumentList,
            _ when target.Parent is ObjectCreationExpressionSyntax objectCreation && objectCreation.Type == target => objectCreation.ArgumentList,
            _ when target.Parent is PrimaryConstructorBaseTypeSyntax primaryBase && primaryBase.Type == target => primaryBase.ArgumentList,
            _ => null,
        };
    }

    // Climbs the name wrappers (qualification, member access), so that the result is the direct child of the
    // argument-bearing construct
    private static SyntaxNode ClimbNameWrappers(SyntaxNode referenceNode)
    {
        var target = referenceNode;
        while (true)
        {
            if (target.Parent is QualifiedNameSyntax qualifiedName && qualifiedName.Right == target)
                target = qualifiedName;
            else if (target.Parent is AliasQualifiedNameSyntax aliasQualifiedName && aliasQualifiedName.Name == target)
                target = aliasQualifiedName;
            else if (target.Parent is MemberAccessExpressionSyntax memberAccess && memberAccess.Name == target)
                target = memberAccess;
            else if (target.Parent is MemberBindingExpressionSyntax memberBinding && memberBinding.Name == target)
                target = memberBinding;
            else
                break;
        }
        return target;
    }

    /// <summary>
    /// Migrates an instance member that became an extension member in <paramref name="extensionNamespace"/>: bare uses get
    /// <c>this.</c> and the file gets the <c>using</c>. With <paramref name="throughMember"/>, uses go through that member (<c>x.Game.Audio</c>).
    /// </summary>
    public static SymbolRewrite MemberToExtension(string declaringType, string memberName, string extensionNamespace, string throughMember = null)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(extensionNamespace);
        return new SymbolRewrite(
            compilation => ResolveMembers(compilation, declaringType, memberName),
            (editor, referenceNode, symbol) =>
            {
                // The member's own name only (not an alias or another node the reference search returns)
                if (referenceNode is not SimpleNameSyntax name || name.Identifier.ValueText != memberName)
                    return;

                var member = name.WithoutTrivia();
                switch (name.Parent)
                {
                    // x.Audio, this.Audio, base.Audio: base. becomes this. (base can't reach an extension member)
                    case MemberAccessExpressionSyntax access when access.Name == name:
                        if (throughMember is not null)
                            editor.ReplaceNode(access, Access(Access(access.Expression, SyntaxFactory.IdentifierName(throughMember)), member).WithTriviaFrom(access));
                        else if (access.Expression is BaseExpressionSyntax)
                            editor.ReplaceNode(access, Access(SyntaxFactory.ThisExpression(), member).WithTriviaFrom(access));
                        break;

                    // x?.Audio
                    case MemberBindingExpressionSyntax binding:
                        if (throughMember is not null)
                            editor.ReplaceNode(binding, Access(SyntaxFactory.MemberBindingExpression(SyntaxFactory.IdentifierName(throughMember)), member).WithTriviaFrom(binding));
                        break;

                    // A name in a type context: left alone
                    case QualifiedNameSyntax qualified when qualified.Right == name:
                        break;

                    // A cref names the member through its type, where the using of the extension member does not help
                    case NameMemberCrefSyntax:
                        return;

                    // Not an expression: a property pattern's name ({ Audio: ... }), a named argument or initializer
                    case NameColonSyntax:
                    case NameEqualsSyntax:
                        break;

                    // A bare use in a derived type needs an explicit receiver
                    default:
                        ExpressionSyntax receiver = throughMember is null ? SyntaxFactory.ThisExpression() : SyntaxFactory.IdentifierName(throughMember);
                        editor.ReplaceNode(name, Access(receiver, member).WithTriviaFrom(name));
                        break;
                }

                // Import the namespace once per file (the callback sees the root as edited so far)
                editor.ReplaceNode(editor.OriginalRoot, (root, _) => root is CompilationUnitSyntax unit ? AddUsing(unit, extensionNamespace) : root);
            })
            {
                Description = throughMember is null ? $"Use `{TypeName(declaringType)}.{memberName}` as an extension member of `{extensionNamespace}`" : $"Use `{TypeName(declaringType)}.{memberName}` through `{throughMember}`, as an extension member of `{extensionNamespace}`",
                Names = MemberNames(memberName),
            };
    }

    private static MemberAccessExpressionSyntax Access(ExpressionSyntax receiver, SimpleNameSyntax member)
        => SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver, member);

    /// <summary>
    /// Adds <c>using namespace;</c> where every configuration of the file gets it: after the last using that is in no
    /// <c>#if</c> block, else after the block of the usings, or in it when it also holds the code; in a file without usings,
    /// between its header and its code.
    /// </summary>
    private static CompilationUnitSyntax AddUsing(CompilationUnitSyntax unit, string @namespace)
    {
        if (unit.Usings.Any(x => x.Alias is null && x.StaticKeyword.IsKind(SyntaxKind.None) && x.Name?.ToString() == @namespace))
            return unit;
        var endOfLine = EndOfLineOf(unit);
        var directive = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(@namespace)).NormalizeWhitespace().WithTrailingTrivia(endOfLine);

        // The last using outside any #if block
        var last = -1;
        var depth = 0;
        for (int i = 0; i < unit.Usings.Count; i++)
        {
            foreach (var trivia in unit.Usings[i].GetLeadingTrivia())
                depth += trivia.IsKind(SyntaxKind.IfDirectiveTrivia) ? 1 : trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia) ? -1 : 0;
            if (depth == 0)
                last = i;
        }
        if (last >= 0)
            return unit.WithUsings(unit.Usings.Insert(last + 1, directive));
        if (unit.Externs.Count > 0)
            return unit.AddUsings(directive);

        // What comes before the code belongs to the token that follows: the #endif of the usings, or the header of the file
        var next = unit.Usings.Count > 0 ? unit.Usings[^1].GetLastToken().GetNextToken(includeZeroWidth: true) : unit.GetFirstToken(includeZeroWidth: true);
        var leading = next.LeadingTrivia;
        var split = 0;
        if (unit.Usings.Count > 0)
        {
            // Up to the #endif that closes the block
            for (int i = 0; i < leading.Count && depth > 0; i++)
            {
                depth += leading[i].IsKind(SyntaxKind.IfDirectiveTrivia) ? 1 : leading[i].IsKind(SyntaxKind.EndIfDirectiveTrivia) ? -1 : 0;
                split = i + 1;
            }
            // The block closes after the code: the using goes in it, after the others
            if (depth > 0)
                split = 0;
        }
        else
        {
            // The header: the comments that are not the documentation of the first declaration
            while (split < leading.Count && !leading[split].IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) && !leading[split].IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                split++;
        }
        directive = directive.WithLeadingTrivia(leading.Take(split));
        var rest = leading.Skip(split);
        unit = unit.ReplaceToken(next, next.WithLeadingTrivia(unit.Usings.Count > 0 ? rest : rest.Prepend(endOfLine)));
        return unit.AddUsings(directive);
    }

    /// <summary>
    /// The line ending of the lines a step adds to a file: the first one of the file, so that a file made on Linux or macOS keeps
    /// its own on Windows, and the other way; the one of the machine for a file of one line.
    /// </summary>
    private static SyntaxTrivia EndOfLineOf(SyntaxNode root)
    {
        var endOfLine = root.DescendantTrivia().FirstOrDefault(x => x.IsKind(SyntaxKind.EndOfLineTrivia));
        return endOfLine.IsKind(SyntaxKind.EndOfLineTrivia) ? endOfLine : SyntaxFactory.EndOfLine(Environment.NewLine);
    }

    /// <summary>
    /// Migrates an interface that gained a required member: each class that implements <paramref name="interfaceType"/> itself,
    /// rather than through a base class that already does, gets <paramref name="memberDeclaration"/> after its last property,
    /// and the file gets the <c>using</c> for <paramref name="memberNamespace"/>. A class that already has a member with that name is left alone.
    /// </summary>
    /// <param name="interfaceType">The full metadata name of the interface, e.g. <c>"Stride.Input.IInputDevice"</c>.</param>
    /// <param name="memberDeclaration">The property or event to add, as C# source.</param>
    /// <param name="memberNamespace">The namespace the member's types live in.</param>
    public static CodeStep InterfaceMemberAdd(string interfaceType, string memberDeclaration, string memberNamespace)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        ArgumentNullException.ThrowIfNull(memberDeclaration);
        ArgumentNullException.ThrowIfNull(memberNamespace);
        var (member, memberName) = SyntaxFactory.ParseMemberDeclaration(memberDeclaration) switch
        {
            PropertyDeclarationSyntax property => ((MemberDeclarationSyntax)property, property.Identifier.ValueText),
            EventDeclarationSyntax @event => (@event, @event.Identifier.ValueText),
            _ => throw new ArgumentException("The member must be a property or an event with accessors.", nameof(memberDeclaration)),
        };

        return new CodeStep($"Add `{memberName}` to the classes that implement `{TypeName(interfaceType)}`", async (solution, targets, cancellationToken) =>
        {
            foreach (var projectId in targets)
            {
                var project = solution.GetProject(projectId);
                if (project is null)
                    continue;

                foreach (var documentId in project.DocumentIds)
                {
                    // Read from the solution as edited so far: a partial class completed in one file is complete in the next
                    var document = solution.GetDocument(documentId);
                    if (document is null || !SymbolRewriteEngine.IsUpgradableSource(document))
                        continue;

                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    var @interface = semanticModel?.Compilation.GetTypeByMetadataName(interfaceType);
                    if (root is not CompilationUnitSyntax unit || @interface is null)
                        continue;

                    var classes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                    var declarations = new List<TypeDeclarationSyntax>();
                    var needsUsing = false;
                    foreach (var declaration in unit.DescendantNodes().OfType<TypeDeclarationSyntax>())
                    {
                        if (semanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not { TypeKind: TypeKind.Class } type
                            || !type.AllInterfaces.Contains(@interface, SymbolEqualityComparer.Default)
                            || (type.BaseType?.AllInterfaces.Contains(@interface, SymbolEqualityComparer.Default) ?? false)
                            || !type.GetMembers(memberName).IsEmpty
                            || !classes.Add(type))
                            continue;

                        declarations.Add(declaration);
                        var containingNamespace = type.ContainingNamespace.ToDisplayString();
                        needsUsing |= containingNamespace != memberNamespace && !containingNamespace.StartsWith(memberNamespace + ".", StringComparison.Ordinal);
                    }
                    if (declarations.Count == 0)
                        continue;

                    var newRoot = unit.ReplaceNodes(declarations, (_, declaration) => InsertMember(declaration, member));
                    if (needsUsing)
                        newRoot = AddUsing(newRoot, memberNamespace);

                    // The formatter breaks the lines of a member it places with the line ending of the file, not its default, the machine's
                    var options = solution.Options.WithChangedOption(FormattingOptions.NewLine, LanguageNames.CSharp, EndOfLineOf(unit).ToFullString());
                    var formatted = await Formatter.FormatAsync(document.WithSyntaxRoot(newRoot), Formatter.Annotation, options, cancellationToken);
                    solution = formatted.Project.Solution;
                }
            }
            return solution;
        });
    }

    /// <summary>
    /// Inserts a member after the last property, or else before the first member, with that member's indentation and line ending.
    /// A member added to a class without members, or written on one line, is left to the formatter.
    /// </summary>
    private static TypeDeclarationSyntax InsertMember(TypeDeclarationSyntax declaration, MemberDeclarationSyntax member)
    {
        var members = declaration.Members;
        var lastProperty = members.LastOrDefault(x => x is BasePropertyDeclarationSyntax);
        var anchor = lastProperty ?? members.FirstOrDefault();
        var endOfLine = anchor?.GetTrailingTrivia().Where(x => x.IsKind(SyntaxKind.EndOfLineTrivia)).TakeLast(1).ToList();
        if (endOfLine is not [_])
            return declaration.AddMembers(member.WithAdditionalAnnotations(Formatter.Annotation));

        var indentation = anchor.GetLeadingTrivia().Where(x => x.IsKind(SyntaxKind.WhitespaceTrivia)).TakeLast(1);
        member = member.WithLeadingTrivia(indentation).WithTrailingTrivia(endOfLine);
        return declaration.WithMembers(members.Insert(lastProperty is null ? 0 : members.IndexOf(lastProperty) + 1, member));
    }

    /// <summary>
    /// Migrates overrides of a property whose overridable part moved to another property:
    /// <c>public override GamePadState State => state;</c> → <c>protected override GamePadState RawState => state;</c>.
    /// Each override of <paramref name="propertyName"/> on <paramref name="declaringType"/> (its full metadata name) is renamed
    /// <paramref name="newPropertyName"/> with the accessibility <paramref name="newAccessibility"/>, and <c>base.</c> uses of the
    /// property inside it go to the new property too, since the old one now calls the new one. Assignments to the override,
    /// such as a get-only auto-property set in the constructor, go to the new property as well, since the old one has no setter.
    /// </summary>
    public static CodeStep PropertyOverrideRename(string declaringType, string propertyName, string newPropertyName, SyntaxKind newAccessibility)
        => OverrideRename<PropertyDeclarationSyntax>(declaringType, propertyName, newPropertyName, newAccessibility,
            symbol => (symbol as IPropertySymbol)?.OverriddenProperty,
            (declaration, name) => declaration.WithIdentifier(SyntaxFactory.Identifier(name).WithTriviaFrom(declaration.Identifier)));

    /// <summary>
    /// Migrates overrides of a method whose overridable part moved to another method:
    /// <c>public override bool IsPressed(Button b) => …;</c> → <c>protected override bool IsRawPressed(Button b) => …;</c>.
    /// Each override of <paramref name="methodName"/> on <paramref name="declaringType"/> (its full metadata name) is renamed
    /// <paramref name="newMethodName"/> with the accessibility <paramref name="newAccessibility"/>, and <c>base.</c> calls of the
    /// method inside it go to the new method too, since the old one now calls the new one.
    /// </summary>
    public static CodeStep MethodOverrideRename(string declaringType, string methodName, string newMethodName, SyntaxKind newAccessibility)
        => OverrideRename<MethodDeclarationSyntax>(declaringType, methodName, newMethodName, newAccessibility,
            symbol => (symbol as IMethodSymbol)?.OverriddenMethod,
            (declaration, name) => declaration.WithIdentifier(SyntaxFactory.Identifier(name).WithTriviaFrom(declaration.Identifier)));

    private static CodeStep OverrideRename<TDeclaration>(string declaringType, string memberName, string newMemberName, SyntaxKind newAccessibility,
        Func<ISymbol, ISymbol> overriddenMember, Func<TDeclaration, string, TDeclaration> rename)
        where TDeclaration : MemberDeclarationSyntax
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(newMemberName);
        if (!SyntaxFacts.IsAccessibilityModifier(newAccessibility))
            throw new ArgumentException("The accessibility must be an accessibility keyword.", nameof(newAccessibility));

        return new CodeStep($"Move the overrides of `{TypeName(declaringType)}.{memberName}` to `{SyntaxFacts.GetText(newAccessibility)} {newMemberName}`", async (solution, targets, cancellationToken) =>
        {
            foreach (var projectId in targets)
            {
                var project = solution.GetProject(projectId);
                if (project is null)
                    continue;

                foreach (var documentId in project.DocumentIds)
                {
                    var document = solution.GetDocument(documentId);
                    if (document is null || !SymbolRewriteEngine.IsUpgradableSource(document))
                        continue;

                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    var overridden = semanticModel?.Compilation.GetTypeByMetadataName(declaringType)?.GetMembers(memberName) ?? ImmutableArray<ISymbol>.Empty;
                    if (root is null || overridden.IsEmpty)
                        continue;

                    var overrides = root.DescendantNodes().OfType<TDeclaration>()
                        .Where(declaration => Overrides(semanticModel.GetDeclaredSymbol(declaration, cancellationToken), overridden))
                        .ToList<SyntaxNode>();
                    var assignedNames = root.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                        .Select(assignment => assignment.Left switch
                        {
                            IdentifierNameSyntax name => name,
                            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access.Name,
                            _ => null,
                        })
                        .Where(name => name is not null && Overrides(semanticModel.GetSymbolInfo(name, cancellationToken).Symbol, overridden))
                        .ToList<SyntaxNode>();
                    if (overrides.Count == 0 && assignedNames.Count == 0)
                        continue;

                    var newRoot = root.ReplaceNodes(overrides.Concat(assignedNames), (_, node) =>
                    {
                        if (node is SimpleNameSyntax assignedName)
                            return assignedName.WithIdentifier(SyntaxFactory.Identifier(newMemberName).WithTriviaFrom(assignedName.Identifier));

                        var declaration = (TDeclaration)node;
                        var baseUses = declaration.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                            .Where(x => x.Expression is BaseExpressionSyntax && x.Name.Identifier.ValueText == memberName);
                        declaration = declaration.ReplaceNodes(baseUses, (_, access) => access.WithName(SyntaxFactory.IdentifierName(newMemberName).WithTriviaFrom(access.Name)));

                        // The first accessibility keyword becomes the new one and the others go (public → protected, protected internal → protected)
                        var modifiers = new SyntaxTokenList();
                        var replaced = false;
                        foreach (var modifier in declaration.Modifiers)
                        {
                            if (!SyntaxFacts.IsAccessibilityModifier(modifier.Kind()))
                                modifiers = modifiers.Add(modifier);
                            else if (!replaced)
                            {
                                modifiers = modifiers.Add(SyntaxFactory.Token(newAccessibility).WithTriviaFrom(modifier));
                                replaced = true;
                            }
                        }

                        return rename((TDeclaration)declaration.WithModifiers(modifiers), newMemberName);
                    });
                    solution = solution.WithDocumentSyntaxRoot(documentId, newRoot);
                }
            }
            return solution;
        })
        { Names = [memberName] };

        bool Overrides(ISymbol member, ImmutableArray<ISymbol> overridden)
        {
            for (var current = overriddenMember(member); current is not null; current = overriddenMember(current))
            {
                foreach (var candidate in overridden)
                {
                    if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, candidate))
                        return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Removes <c>using</c> directives for namespaces that left the Stride dependency closure
    /// (each entry matches itself and its sub-namespaces). Only directives the compiler reports as
    /// unnecessary (CS8019, checked against the old-version closure) are removed: an unused directive is
    /// dead weight that turns into a compile error once the namespace is gone, while a used one means the
    /// code needs manual porting anyway and is left for the user to see.
    /// </summary>
    public static CodeStep RemoveUnusedUsings(params string[] namespaces)
    {
        ArgumentNullException.ThrowIfNull(namespaces);
        return new CodeStep($"Remove the unused `using` directives of {string.Join(", ", namespaces.Select(x => $"`{x}`"))}", async (solution, targets, cancellationToken) =>
        {
            foreach (var projectId in targets)
            {
                var project = solution.GetProject(projectId);
                if (project is null)
                    continue;

                foreach (var documentId in project.DocumentIds)
                {
                    var document = solution.GetDocument(documentId);
                    if (document is null || !SymbolRewriteEngine.IsUpgradableSource(document))
                        continue;

                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    if (root is null || semanticModel is null)
                        continue;

                    // CS8019 (unnecessary using directive) is only reported through the semantic model.
                    var removable = new List<UsingDirectiveSyntax>();
                    foreach (var diagnostic in semanticModel.GetDiagnostics(cancellationToken: cancellationToken))
                    {
                        if (diagnostic.Id != "CS8019")
                            continue;
                        if (root.FindNode(diagnostic.Location.SourceSpan) is not UsingDirectiveSyntax usingDirective)
                            continue;
                        var name = usingDirective.Name?.ToString();
                        if (name is not null && namespaces.Any(ns => name == ns || name.StartsWith(ns + ".", StringComparison.Ordinal)))
                            removable.Add(usingDirective);
                    }
                    if (removable.Count == 0)
                        continue;

                    var newRoot = root.RemoveNodes(removable, SyntaxRemoveOptions.KeepNoTrivia);
                    solution = solution.WithDocumentSyntaxRoot(documentId, newRoot);
                }
            }
            return solution;
        })
        {
            // The last part of the namespace, which a directive of it or of one inside it has
            Names = namespaces.Select(x => x[(x.LastIndexOf('.') + 1)..]).Distinct(StringComparer.Ordinal).ToArray(),
        };
    }

    /// <summary>
    /// True when <paramref name="type"/> is <paramref name="baseType"/> or derives from it (generic instances included).
    /// </summary>
    internal static bool DerivesFrom(ITypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when a part of <paramref name="type"/> has an attribute written <paramref name="name"/> or
    /// <c>{name}Attribute</c>, qualified or not. Matched on the syntax, so it works for an attribute that doesn't
    /// exist in the old-version closure.
    /// </summary>
    internal static bool HasAttributeNamed(INamedTypeSymbol type, string name, CancellationToken cancellationToken)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
                continue;
            foreach (var attribute in declaration.AttributeLists.SelectMany(x => x.Attributes))
            {
                var written = attribute.Name switch
                {
                    QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax aliasQualified => aliasQualified.Name.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => null,
                };
                if (written == name || written == name + "Attribute")
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when names of namespace <paramref name="ns"/> resolve unqualified at <paramref name="node"/>: it is the
    /// namespace of <paramref name="type"/> or one around it, or a <c>using</c> (also global) visible there.
    /// </summary>
    internal static bool IsNamespaceInScope(SemanticModel semanticModel, SyntaxNode node, INamedTypeSymbol type, string ns, CancellationToken cancellationToken)
    {
        if (ns is null)
            return true;
        for (var current = type.ContainingNamespace; current is { IsGlobalNamespace: false }; current = current.ContainingNamespace)
        {
            if (current.ToDisplayString() == ns)
                return true;
        }
        return semanticModel.GetImportScopes(node.SpanStart, cancellationToken)
            .Any(scope => scope.Imports.Any(x => x.NamespaceOrType is INamespaceSymbol imported && imported.ToDisplayString() == ns));
    }

    /// <summary>
    /// Adds <c>[name]</c> as the first attribute list of <paramref name="declaration"/>, on its own line: the list takes
    /// the declaration's leading trivia (comments, indentation) and the declaration keeps the indentation.
    /// </summary>
    internal static TypeDeclarationSyntax AddAttributeList(TypeDeclarationSyntax declaration, string name, SyntaxTrivia endOfLine)
    {
        var leading = declaration.GetLeadingTrivia();
        var indentation = leading.Reverse().TakeWhile(x => x.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();
        var attributeList = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName(name))))
            .WithLeadingTrivia(leading)
            .WithTrailingTrivia(endOfLine);
        declaration = declaration.WithLeadingTrivia(SyntaxFactory.TriviaList(indentation));
        return declaration.WithAttributeLists(declaration.AttributeLists.Insert(0, attributeList));
    }

    /// <summary>
    /// Resolves members named <paramref name="memberName"/> on the type with metadata name
    /// <paramref name="declaringType"/>, including C# extension members (which live in nested extension
    /// grouping types on the static class). Returns nothing if the type isn't in the compilation — a
    /// missing reference yields no match (a safe false-negative), never a false positive.
    /// </summary>
    internal static IEnumerable<ISymbol> ResolveMembers(Compilation compilation, string declaringType, string memberName)
    {
        var type = compilation.GetTypeByMetadataName(declaringType);
        if (type is null)
            yield break;

        foreach (var member in type.GetMembers(memberName))
            yield return member;

        // C# 14 extension members are surfaced inside nested extension grouping types on the static
        // class; walk them too. (Iterating all nested types keeps this buildable on older Roslyn that
        // lacks the extension-member symbol API; non-extension nested types simply won't have a match.)
        foreach (var nested in type.GetTypeMembers())
        {
            foreach (var member in nested.GetMembers(memberName))
                yield return member;
        }
    }

    // The name of a type in a step's title: Stride.Graphics.CommandList -> CommandList, Stride.Graphics.Buffer+Vertex -> Buffer.Vertex,
    // Stride.Graphics.Buffer`1 -> Buffer
    private static string TypeName(string metadataName)
        => string.Join(".", metadataName[(metadataName.LastIndexOf('.') + 1)..].Split('+').Select(x => x.IndexOf('`') is var arity and >= 0 ? x[..arity] : x));
}
