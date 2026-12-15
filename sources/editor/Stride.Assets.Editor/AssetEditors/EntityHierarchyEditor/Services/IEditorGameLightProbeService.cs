// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Stride.Editor.EditorGame.ViewModels;

namespace Stride.Assets.Editor.AssetEditors.EntityHierarchyEditor.Services;

/// <summary>
/// The light probes of a scene or prefab editor: the volumes between the light probes (a wireframe), and the computation
/// of their coefficients (the lighting toolbar of the WPF scene editor).
/// </summary>
public interface IEditorGameLightProbeService : IEditorGameViewModelService
{
    /// <summary>
    /// Gets or sets whether the volumes between the light probes show.
    /// </summary>
    bool IsLightProbeVolumesVisible { get; set; }

    /// <summary>
    /// Computes the coefficients of the light probes of the scene (game thread), from black, with the given number of bounces of light.
    /// </summary>
    /// <remarks>
    /// The light probes of the game take the coefficients; the asset keeps its own until the editor copies the result to it.
    /// </remarks>
    /// <returns>The coefficients of each light probe, by the id of its entity; empty when the scene has no light probe or no bounce is asked.</returns>
    Task<Dictionary<Guid, List<Color3>>> ComputeLightProbeCoefficients(int bounces);
}
