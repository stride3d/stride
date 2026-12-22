// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Templates;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// One asset pack (an item template of the AssetPacks package) offered by the parameters dialog of a game template and the
/// <em>Add asset pack</em> window. None is
/// checked by default.
/// </summary>
public sealed class AssetPackViewModel : ViewModelBase
{
    private bool isChecked;

    /// <param name="template">The item template of the pack.</param>
    /// <param name="packageId">The id of the third-party package the pack comes from, null for Stride's.</param>
    public AssetPackViewModel(ITemplateInfo template, string? packageId = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        Template = template;
        Identity = template.Identity;
        PackageId = packageId;
        Name = template.Name;
        Description = template.Description;
        Requirements = AssetPackRequirements.Of(template.TagsCollection);
        RequirementsNote = AssetPackRequirements.Describe(Requirements);
        Label = string.IsNullOrEmpty(template.Description) ? template.Name : $"{template.Name} — {template.Description}";
    }

    /// <summary>
    /// The item template of the pack.
    /// </summary>
    public ITemplateInfo Template { get; }

    /// <summary>
    /// The identity of the pack's template, passed to the generator when the pack is checked.
    /// </summary>
    public string Identity { get; }

    /// <summary>
    /// The id of the third-party package the pack comes from, null for Stride's.
    /// </summary>
    public string? PackageId { get; }

    public string Name { get; }

    public string? Description { get; }

    public string Label { get; }

    /// <summary>
    /// The packages the pack requires: they are added to the project with the pack.
    /// </summary>
    public IReadOnlyList<AssetPackRequirement> Requirements { get; }

    /// <summary>
    /// The line that says what adding the pack adds to the project ("adds Acme.Plugin 0.1.0"), null for nothing.
    /// </summary>
    public string? RequirementsNote { get; }

    public bool IsChecked
    {
        get => isChecked;
        set => SetValue(ref isChecked, value);
    }
}

/// <summary>
/// The asset packs of one package, in the parameters dialog of a game template or the <em>Add asset pack</em> window.
/// </summary>
/// <param name="Header">The package id (or the plugin that names the package), empty for Stride's packs (shown without a header).</param>
/// <param name="Packs">The packs, by name.</param>
public sealed record AssetPackGroupViewModel(string Header, IReadOnlyList<AssetPackViewModel> Packs)
{
    /// <summary>Whether the header is shown: for the packs of a third-party package.</summary>
    public bool HasHeader => Header.Length > 0;
}
