// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Stride.Assets;

/// <summary>
/// Finds where source files have the identifiers that code steps look for (see <see cref="CodeStep.Names"/>), from the files
/// alone: it needs no restore and no compilation.
/// </summary>
internal static class CodeNameScan
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.Parse);

    /// <summary>
    /// The places where the files have each of <paramref name="names"/> as an identifier: in code, in a documentation comment,
    /// or in code that a <c>#if</c> leaves out, whose symbols the build may define. A name in another comment or in a string
    /// doesn't count. A file that can't be read is skipped.
    /// </summary>
    public static Dictionary<string, List<CodePlace>> Find(IEnumerable<string> files, IReadOnlySet<string> names)
    {
        var places = new Dictionary<string, List<CodePlace>>(StringComparer.Ordinal);
        if (names.Count == 0)
            return places;

        foreach (var file in files)
        {
            SourceText text;
            try
            {
                using var stream = File.OpenRead(file);
                text = SourceText.From(stream);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var root = CSharpSyntaxTree.ParseText(text, ParseOptions, file).GetRoot();
            foreach (var token in root.DescendantTokens(descendIntoTrivia: true))
                Add(token);
            foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    continue;
                foreach (var token in SyntaxFactory.ParseTokens(trivia.ToString(), initialTokenPosition: trivia.SpanStart))
                    Add(token);
            }

            void Add(SyntaxToken token)
            {
                if (!token.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(token.ValueText))
                    return;
                if (!places.TryGetValue(token.ValueText, out var list))
                    places[token.ValueText] = list = [];
                var position = text.Lines.GetLinePosition(token.SpanStart);
                list.Add(new CodePlace(file, position.Line + 1, position.Character + 1));
            }
        }
        return places;
    }
}

/// <summary>
/// A place of a source file.
/// </summary>
/// <param name="Path">The full path of the file.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Column">The column, from 1.</param>
internal readonly record struct CodePlace(string Path, int Line, int Column);
