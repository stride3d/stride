// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// Plain text as the Markdown that the message boxes show.
/// </summary>
internal static class MessageMarkdown
{
    /// <summary>
    /// The characters of Markdown's markup escaped (an id or a path may hold them), and each line kept with a hard line break.
    /// </summary>
    public static string Escape(string text)
    {
        var escaped = Regex.Replace(text.ReplaceLineEndings("\n"), @"[\\`*_\[\]<>]", @"\$0");
        return Regex.Replace(escaped, @"(?<!\n)\n(?!\n)", "  \n");
    }
}
