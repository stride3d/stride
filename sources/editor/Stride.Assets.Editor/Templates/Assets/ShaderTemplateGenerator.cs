// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Stride.Assets.Effect;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;
using Stride.Core.IO;
using Stride.Core.Reflection;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// Creates a shader source file from the <c>.sdsl</c> next to the template, after asking its name and namespace (see
/// <see cref="IScriptNamePrompt"/>). The shader is named after its file, which is how the effect system finds it.
/// </summary>
public sealed class ShaderTemplateGenerator : AssetTemplateGenerator
{
    private static readonly PropertyKey<string?> ShaderNameKey = new(nameof(ShaderNameKey), typeof(ShaderTemplateGenerator));

    private readonly IScriptNamePrompt prompt;

    /// <param name="prompt">The dialog asking the names of the shader.</param>
    public ShaderTemplateGenerator(IScriptNamePrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        this.prompt = prompt;
    }

    /// <inheritdoc/>
    public override bool IsSupportingTemplate(TemplateDescription templateDescription)
    {
        ArgumentNullException.ThrowIfNull(templateDescription);
        return templateDescription is TemplateAssetDescription assetTemplate && assetTemplate.FindAssetType() == typeof(EffectShaderAsset);
    }

    /// <inheritdoc/>
    protected override async Task<bool> PrepareAssetCreation(AssetTemplateGeneratorParameters parameters)
    {
        if (parameters.Unattended)
            return true;

        // Shader names are global to the effect system: propose a name that no shader of the session has
        var packages = parameters.Package.Session?.Packages.ToList() ?? [parameters.Package];
        var shaders = packages.SelectMany(x => x.Assets).Where(x => x.Asset is EffectShaderAsset);
        var defaultName = NamingHelper.ComputeNewName(parameters.Description.DefaultOutputName ?? parameters.Name, shaders, x => x.Location.GetFileNameWithoutExtension()!, "{0}{1}");

        var viewModel = new ScriptNameViewModel(defaultName, parameters.Namespace, (TemplateAssetDescription)parameters.Description);
        if (!await prompt.PromptAsync(viewModel))
            return false;

        parameters.Namespace = viewModel.Namespace;
        parameters.Tags.Set(ShaderNameKey, viewModel.ClassName);
        return true;
    }

    /// <inheritdoc/>
    protected override IEnumerable<AssetItem> CreateAssets(AssetTemplateGeneratorParameters parameters)
    {
        var shaderFile = Path.ChangeExtension(parameters.Description.FullPath, EffectShaderAsset.FileExtension);
        var shaderContent = File.ReadAllText(shaderFile);
        parameters.Name = parameters.Tags.Get(ShaderNameKey) ?? parameters.Name;
        var location = GenerateLocation(parameters);
        shaderContent = shaderContent.Replace("##Namespace##", parameters.Namespace);
        shaderContent = shaderContent.Replace("##Shadername##", location.GetFileNameWithoutExtension());

        var asset = ObjectFactoryRegistry.NewInstance<EffectShaderAsset>();
        asset.Id = SourceCodeAsset.GenerateIdFromLocation(parameters.Package.Meta.Name!, location);
        asset.Text = shaderContent;
        yield return new AssetItem(location, asset);
    }
}
