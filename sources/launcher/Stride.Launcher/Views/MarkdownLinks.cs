// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.VisualTree;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;
using MarkView.Avalonia.Rendering.Inlines;

namespace Stride.Launcher.Views;

/// <summary>Finds and opens the links of a <see cref="MarkdownViewer"/>.</summary>
internal static class MarkdownLinks
{
    /// <summary>Returns the address a link opens: the web page of a link to a Markdown page of the docs.</summary>
    public static string Target(string url)
    {
        return url.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? url[..^3] + ".html" : url;
    }

    /// <summary>Opens a link in the web browser.</summary>
    public static void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Target(url)) { UseShellExecute = true });
        }
        catch
        {
            // Ignore failures to open browser
        }
    }

    /// <summary>Returns the URL of the link at a point of a viewer, or <c>null</c> when there is no link there.</summary>
    public static string? FindAt(MarkdownViewer viewer, Point point)
    {
        // The same hit test as MarkView's own for clicks, which isn't public
        foreach (var textBlock in viewer.GetVisualsAt(point).OfType<MarkdownSelectableTextBlock>())
        {
            if (textBlock.Inlines is null || viewer.TranslatePoint(point, textBlock) is not { } inBlock)
                continue;
            var hit = textBlock.TextLayout.HitTestPoint(new Point(inBlock.X - textBlock.Padding.Left, inBlock.Y - textBlock.Padding.Top));
            if (hit.IsInside)
                return FindLink(textBlock.Inlines, hit.TextPosition)?.NavigateUri?.ToString();
        }
        return null;
    }

    private static MarkdownHyperlink? FindLink(IEnumerable<Inline> inlines, int index)
    {
        foreach (var inline in inlines)
        {
            var length = Length(inline);
            if (index < length)
                return inline as MarkdownHyperlink ?? (inline is Span span ? FindLink(span.Inlines, index) : null);
            index -= length;
        }
        return null;
    }

    // The length of an inline in the text of its block, as MarkView builds it
    private static int Length(Inline inline) => inline switch
    {
        Run run => run.Text?.Length ?? 0,
        LineBreak => Environment.NewLine.Length,
        Span span => span.Inlines.Sum(Length),
        _ => 1,
    };
}
