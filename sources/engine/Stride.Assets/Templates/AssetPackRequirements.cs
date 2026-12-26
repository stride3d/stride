// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Stride.Core;

#nullable enable

namespace Stride.Assets.Templates;

/// <summary>
/// A package that the assets of an asset pack need, at the version the pack was made with.
/// </summary>
public sealed record AssetPackRequirement(string PackageId, string Version);

/// <summary>
/// What <see cref="AssetPackRequirements.AddMissingReferences"/> did with the requirements that the project did not reference.
/// </summary>
/// <param name="Added">The references written to the project file.</param>
/// <param name="NotWritten">The references left to the user: the project's versions are managed centrally.</param>
public sealed record RequirementsEdit(IReadOnlyList<AssetPackRequirement> Added, IReadOnlyList<AssetPackRequirement> NotWritten);

/// <summary>
/// The packages that an asset pack requires: the tag of its <c>template.json</c> that names them, and the references that
/// the host adds to the project receiving the pack. Shared by source between Game Studio, the stride CLI and the template
/// generator.
/// </summary>
public static class AssetPackRequirements
{
    /// <summary>The tag of a pack's <c>template.json</c>: <c>Id/Version;Id2/Version2</c>.</summary>
    public const string Tag = "stride-requires";

    /// <summary>
    /// Reads the text of the <see cref="Tag"/>. An entry without an id or a version is left out, and an id is kept once.
    /// </summary>
    public static IReadOnlyList<AssetPackRequirement> Parse(string? tag)
        => (tag ?? string.Empty).Split(';')
            .Select(entry => entry.Split('/', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
            .Select(parts => new AssetPackRequirement(parts[0], parts[1]))
            .DistinctBy(requirement => requirement.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Writes the text of the <see cref="Tag"/>.</summary>
    public static string Format(IEnumerable<AssetPackRequirement> requirements)
        => string.Join(';', requirements.Select(requirement => $"{requirement.PackageId}/{requirement.Version}"));

    /// <summary>The requirements that the tags of a template name.</summary>
    public static IReadOnlyList<AssetPackRequirement> Of(IReadOnlyDictionary<string, string> tags)
        => Parse(tags.TryGetValue(Tag, out var tag) ? tag : null);

    /// <summary>
    /// The first requirement whose <see cref="AssetPackRequirement.Version"/> is not a version (a word, a floating version, a
    /// range), or null. A pack with one is not added to a project.
    /// </summary>
    public static AssetPackRequirement? FindOddVersion(IReadOnlyList<AssetPackRequirement> requirements)
        => requirements.FirstOrDefault(requirement => !PackageVersion.TryParse(requirement.Version, out _));

    /// <summary>What adding the pack adds to the project, as the user reads it; null for nothing.</summary>
    public static string? Describe(IReadOnlyList<AssetPackRequirement> requirements)
        => requirements.Count == 0 ? null : $"adds {string.Join(", ", requirements.Select(requirement => $"{requirement.PackageId} {requirement.Version}"))}";

    /// <summary>
    /// Adds a package reference to a project file for each requirement it does not reference yet, at any version.
    /// </summary>
    /// <exception cref="InvalidOperationException">The project file is no valid XML, or a reference is missing and the file is not in Unicode; the message is for the user.</exception>
    public static RequirementsEdit AddMissingReferences(string projectPath, IReadOnlyList<AssetPackRequirement> requirements)
    {
        if (requirements.Count == 0)
            return new RequirementsEdit([], []);

        string text;
        Encoding encoding;
        using (var reader = new StreamReader(projectPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true))
        {
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        // In another encoding, some characters have no code in the text above
        var isUnicode = !text.Contains('\uFFFD');

        XDocument document;
        try
        {
            document = XDocument.Parse(text, LoadOptions.SetLineInfo);
        }
        catch (XmlException e)
        {
            throw new InvalidOperationException($"Could not read '{projectPath}': {e.Message}", e);
        }

        var root = document.Root!;
        var references = root.Descendants()
            .Where(element => element.Name.LocalName == "PackageReference" && element.Attribute("Include") is not null)
            .ToList();
        var referenced = references
            .SelectMany(reference => reference.Attribute("Include")!.Value.Split(';', StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = requirements.Where(requirement => referenced.Add(requirement.PackageId)).ToList();
        if (missing.Count == 0)
            return new RequirementsEdit([], []);

        // With central package management, a version in the project is an error
        if (references.Count > 0 && !references.Any(HasVersion))
            return new RequirementsEdit([], missing);

        if (!isUnicode)
            throw new InvalidOperationException($"'{projectPath}' is not in UTF-8, so it is not edited. Add {string.Join(", ", missing.Select(requirement => $"{requirement.PackageId} {requirement.Version}"))} to its package references.");

        // The document says where to insert; the text is edited, so that the rest of the file stays as the user wrote it
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        // A group or a reference under a condition does not count: the pack needs the package in every build
        var last = references.LastOrDefault(reference => reference.Attribute("Condition") is null
            && reference.Parent is { Name.LocalName: "ItemGroup" } group && group.Parent == root && group.Attribute("Condition") is null);
        if (last is not null)
        {
            var start = StartOf(text, last);
            var indent = text[(text.LastIndexOf('\n', start) + 1)..start];
            var lines = string.Concat(missing.Select(requirement => newLine + (string.IsNullOrWhiteSpace(indent) ? indent : "    ") + Reference(requirement)));
            text = text.Insert(EndOf(text, last), lines);
        }
        else
        {
            var group = $"  <ItemGroup>{newLine}{string.Concat(missing.Select(requirement => $"    {Reference(requirement)}{newLine}"))}  </ItemGroup>{newLine}";
            var end = EndOfStartTag(text, StartOf(text, root));
            if (text[end - 2] == '/')
            {
                // <Project ... /> gets a content
                text = text[..(end - 2)].TrimEnd() + ">" + newLine + group + "</Project>" + text[end..];
            }
            else
            {
                var closing = StartOfEndTag(text, root);
                text = text.Insert(closing, (text[closing - 1] == '\n' ? "" : newLine) + group);
            }
        }

        File.WriteAllText(projectPath, text, encoding);
        return new RequirementsEdit(missing, []);
    }

    private static string Reference(AssetPackRequirement requirement)
        => $"<PackageReference Include=\"{SecurityElement.Escape(requirement.PackageId)}\" Version=\"{SecurityElement.Escape(requirement.Version)}\" />";

    // The index of the < of an element
    private static int StartOf(string text, IXmlLineInfo element) => IndexOf(text, element) - 1;

    // The index after the > that ends an element
    private static int EndOf(string text, IXmlLineInfo element)
    {
        var end = EndOfStartTag(text, StartOf(text, element));
        return text[end - 2] == '/' ? end : text.IndexOf('>', StartOfEndTag(text, element)) + 1;
    }

    // The index after the > of the tag that starts at the given index
    private static int EndOfStartTag(string text, int start)
    {
        // A > in an attribute's value ends nothing
        char? quote = null;
        var end = start;
        for (; quote is not null || text[end] != '>'; end++)
        {
            if (quote is null ? text[end] is '"' or '\'' : text[end] == quote)
                quote = quote is null ? text[end] : null;
        }
        return end + 1;
    }

    // The index of the </ that ends an element with a content. The parser finds it: comments and other elements can hold the same text
    private static int StartOfEndTag(string text, IXmlLineInfo element)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var position = (IXmlLineInfo)reader;
        var depth = -1;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && position.LineNumber == element.LineNumber && position.LinePosition == element.LinePosition)
                depth = reader.Depth;
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth)
                return IndexOf(text, position) - 2;
        }
        throw new InvalidOperationException($"The element at line {element.LineNumber} has no end tag.");
    }

    // The index of a position of the parser: the first letter of the name, for a tag
    private static int IndexOf(string text, IXmlLineInfo position)
    {
        var lineStart = 0;
        for (var line = 1; line < position.LineNumber; line++)
        {
            // A line ends with \n, \r\n or \r
            lineStart = text.IndexOfAny(['\r', '\n'], lineStart) + 1;
            if (text[lineStart - 1] == '\r' && text[lineStart] == '\n')
                lineStart++;
        }
        return lineStart + position.LinePosition - 1;
    }

    private static bool HasVersion(XElement reference)
        => reference.Attribute("Version") is not null || reference.Elements().Any(element => element.Name.LocalName == "Version");
}
