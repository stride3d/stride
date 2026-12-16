// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Editor.ViewModels;

/// <summary>
/// The diagnostic code of a log message, with the page of the docs about it (the Code column of the asset errors).
/// </summary>
/// <param name="Code">The code, such as <c>SDSL0166</c>.</param>
/// <param name="Link">The page of the code in the docs of this Stride version.</param>
public sealed partial record DiagnosticCodeLink(string Code, Uri Link)
{
    // The asset message codes that have a page in docs/diagnostics
    private static readonly HashSet<string> AssetCodesWithPage = [nameof(AssetMessageCode.BaseNotFound)];

    /// <summary>
    /// Finds the code of a message that has a page in the docs: the code of an asset message, else an SDSL or STRDIAG code in its text.
    /// </summary>
    public static DiagnosticCodeLink? Find(ILogMessage? message)
    {
        var code = message switch
        {
            AssetLogMessage assetMessage when AssetCodesWithPage.Contains(assetMessage.Code) => assetMessage.Code,
            { Text: { } text } when CodeInText().Match(text) is { Success: true } match => match.Value,
            _ => null,
        };
        return code is null ? null : new DiagnosticCodeLink(code, new Uri(string.Format(DiagnosticLinks.Format, code)));
    }

    [GeneratedRegex(@"\b(?:SDSL\d{4}|STRDIAG\d{3})\b")]
    private static partial Regex CodeInText();
}
