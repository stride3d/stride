// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride;

/// <summary>
/// The pages of the diagnostic codes (STRDIAGnnn, SDSLnnnn and the asset codes of docs/diagnostics) in the docs of this Stride version.
/// </summary>
internal static class DiagnosticLinks
{
    /// <summary>The address of the page of a diagnostic code, with the code as <c>{0}</c>.</summary>
    public const string Format = "https://doc.stride3d.net/" + StrideVersion.MajorMinor + "/en/diagnostics/{0}.html";
}
