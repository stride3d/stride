// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Stride.Assets.Tests;

/// <summary>
/// The STRDIAG codes of the analyzers and generators link to their page of docs/diagnostics (DiagnosticCategory.LinkFormat).
/// </summary>
public class TestDiagnosticPages
{
    private static readonly Regex CodeLiteral = new("\"(STRDIAG\\d{3})\"");

    private static readonly string Toc = FindAbove(Path.Combine("docs", "diagnostics", "toc.yml"));

    private static readonly string Pages = Path.GetDirectoryName(Toc)!;

    [Fact]
    public void StrideDiagnosticsHaveTheirPage()
    {
        var toc = File.ReadAllText(Toc);
        var missing = new List<string>();
        foreach (var code in ReportedCodes())
        {
            if (!File.Exists(Path.Combine(Pages, $"{code}.md")))
                missing.Add($"{code} has no page");
            else if (!toc.Contains($"href: {code}.md", StringComparison.Ordinal))
                missing.Add($"{code} isn't in toc.yml");
        }

        Assert.True(missing.Count == 0,
            $"{string.Join(", ", missing)}. Add docs/diagnostics/<code>.md and its entry in docs/diagnostics/toc.yml, in the commit that adds the code.");
    }

    [Fact]
    public void StrideDiagnosticPagesHaveTheirCode()
    {
        var codes = ReportedCodes();
        var orphans = Directory.EnumerateFiles(Pages, "STRDIAG*.md").Select(Path.GetFileNameWithoutExtension).Where(code => !codes.Contains(code!)).Order().ToList();

        Assert.True(orphans.Count == 0,
            $"No analyzer or generator reports {string.Join(", ", orphans)}. Remove its page and its toc.yml entry (the docs of older versions keep theirs), or fix the code's name.");
    }

    // A code is the string literal of an analyzer or a generator: the sources outside the test projects and the build output
    private static SortedSet<string> ReportedCodes()
    {
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(Path.GetFullPath(Path.Combine(Pages, "..", "..", "sources"))))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("\"STRDIAG", StringComparison.Ordinal))
                continue;
            foreach (Match match in CodeLiteral.Matches(text))
                codes.Add(match.Groups[1].Value);
        }
        return codes;
    }

    // The test runs from its output directory inside the repository
    private static string FindAbove(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(path))
                return path;
        }
        throw new InvalidOperationException($"Could not find {relativePath} above {AppContext.BaseDirectory}.");
    }

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if (name is "bin" or "obj" || name.StartsWith('.') || name.EndsWith(".Tests", StringComparison.Ordinal))
                continue;
            foreach (var file in SourceFiles(child))
                yield return file;
        }
    }
}
