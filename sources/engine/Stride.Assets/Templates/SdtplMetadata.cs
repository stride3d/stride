// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Stride.Core.Assets.Templates;
using Stride.Core.Yaml.Serialization;

namespace Stride.Assets.Templates;

/// <summary>
/// Subset of <c>!TemplateSample</c> / <c>!Template</c> / <c>!TemplateAssetPack</c> fields the
/// preprocessor cares about. Loaded from each sample's <c>.sdtpl</c> file; informs template.json
/// emission and (later) the aggregated <c>templates.sdtpls</c> shipped at the package root for
/// GameStudio.
/// </summary>
internal sealed class SdtplMetadata
{
    /// <summary>Type of template based on the starting tag (e.g. !Template).</summary>
    public TemplateType? Type { get; set; }

    public Guid? Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? FullDescription { get; set; }
    public string? Group { get; set; }
    /// <summary>The order of the template in the lists (lower first); 0 when omitted.</summary>
    public int Order { get; set; }
    public string? DefaultOutputName { get; set; }
    public string? Icon { get; set; }
    public List<string> Screenshots { get; } = new();
    /// <summary>Raw scope literal from the .sdtpl (e.g. "Session", "Package"); null = omitted.</summary>
    public string? Scope { get; set; }
    /// <summary>Optional parameter specifying where the template is offered (e.g. while creating a new solution or adding to an existing).</summary>
    public TemplateOffer? Offer { get; set; }

    /// <summary>
    /// Per-template opt-in to optional preprocessor-emitted parameters. Values are case-
    /// insensitive; currently recognized: <c>HDR</c>, <c>graphicsProfile</c>, <c>orientation</c>.
    /// <c>assetPacks</c> is editor-level only (offers the asset-pack checkboxes in GameStudio's
    /// parameter dialog; no template.json parameter is emitted for it). Unknown entries are kept
    /// (forward-compat for future parameter names) but ignored at emission time.
    /// </summary>
    public List<string> Parameters { get; } = new();

    /// <summary>
    /// The packages the assets of a pack need, each as <c>Name</c> or <c>Name/Version</c>. The template generator writes
    /// them, with their versions, in a tag of the pack's <c>template.json</c> (<see cref="AssetPackRequirements.Tag"/>).
    /// </summary>
    public List<string> Requires { get; } = new();

    public bool HasParameter(string name) =>
        Parameters.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Parses a single <c>.sdtpl</c> file via <see cref="YamlStream"/> (Stride.Core.Yaml's
    /// representation-model API — tree of mapping/scalar/sequence nodes, no typed
    /// deserialization machinery required).
    /// </summary>
    public static SdtplMetadata Parse(string path)
    {
        using var reader = new StreamReader(path);
        var stream = new YamlStream();
        stream.Load(reader);
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            return new SdtplMetadata();
        return FromMapping(root);
    }

    /// <summary>
    /// Parses a multi-document <c>templates.sdtpls</c> file (one YAML document per template,
    /// separated by <c>---</c>). Used by GameStudio to load the aggregated metadata shipped at
    /// the package root.
    /// </summary>
    public static IReadOnlyList<SdtplMetadata> ParseAll(string path)
    {
        using var reader = new StreamReader(path);
        var stream = new YamlStream();
        stream.Load(reader);
        var result = new List<SdtplMetadata>(stream.Documents.Count);
        foreach (var doc in stream.Documents)
        {
            if (doc.RootNode is YamlMappingNode root)
                result.Add(FromMapping(root));
        }
        return result;
    }

    private static SdtplMetadata FromMapping(YamlMappingNode root)
    {
        var meta = new SdtplMetadata
        {
            Type = root.Tag?.TrimStart('!') switch
            {
                "TemplateSample" => TemplateType.Sample,
                "TemplateAssetPack" => TemplateType.AssetPack,
                _ => TemplateType.Standard
            },
        };
        foreach (var entry in root.Children)
        {
            var key = (entry.Key as YamlScalarNode)?.Value;
            if (key == null)
                continue;
            switch (key)
            {
                case "Id":
                    if (entry.Value is YamlScalarNode idScalar && Guid.TryParse(idScalar.Value, out var g))
                        meta.Id = g;
                    break;
                case "Name":              meta.Name = ScalarOrNull(entry.Value); break;
                case "Description":       meta.Description = ScalarOrNull(entry.Value); break;
                case "FullDescription":   meta.FullDescription = ScalarOrNull(entry.Value); break;
                case "Group":             meta.Group = ScalarOrNull(entry.Value); break;
                case "Order":
                    if (int.TryParse(ScalarOrNull(entry.Value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var order))
                        meta.Order = order;
                    break;
                case "DefaultOutputName": meta.DefaultOutputName = ScalarOrNull(entry.Value); break;
                case "Icon":              meta.Icon = ScalarOrNull(entry.Value); break;
                case "Screenshots":       AppendScalars(entry.Value, meta.Screenshots); break;
                case "Parameters":        AppendScalars(entry.Value, meta.Parameters); break;
                case "Requires":          AppendScalars(entry.Value, meta.Requires); break;
                case "Scope":             meta.Scope = ScalarOrNull(entry.Value); break;
                case "Offer":
                    if (Enum.TryParse<TemplateOffer>(ScalarOrNull(entry.Value), out var offer))
                        meta.Offer = offer;
                    break;
            }
        }
        return meta;
    }

    private static string? ScalarOrNull(YamlNode node) =>
        node is YamlScalarNode s ? s.Value : null;

    private static void AppendScalars(YamlNode node, List<string> sink)
    {
        if (node is not YamlSequenceNode seq)
            return;
        foreach (var item in seq.Children)
        {
            if (item is YamlScalarNode s && s.Value is not null)
                sink.Add(s.Value);
        }
    }
}
