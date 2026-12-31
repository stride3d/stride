// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Stride.Core.Assets;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Collections;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Core.Reflection;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using System.Numerics;

namespace Stride.Assets.Rendering
{
    // TODO: this list is here just to easily identify object references. It can be removed once we have access to the path from IsObjectReference
    [DataContract]
    public class RenderStageCollection : List<RenderStage>
    {
    }

    // TODO: this list is here just to easily identify object references. It can be removed once we have access to the path from IsObjectReference
    [DataContract]
    public class SharedRendererCollection : TrackingCollection<ISharedRenderer>
    {
    }

    [DataContract("GraphicsCompositorAsset")]
    [AssetContentType(typeof(GraphicsCompositor))]
    [AssetDescription(FileExtension)]
    [AssetFormatVersion(StrideConfig.LogicalPackageName, CurrentVersion, "2.1.0.2")]
    [AssetUpgrader(StrideConfig.LogicalPackageName, "2.1.0.2", "3.1.0.1", typeof(RenderingSplitUpgrader))]
    [AssetUpgrader(StrideConfig.LogicalPackageName, "3.1.0.1", "3.1.0.2", typeof(ParticleFeatureOwnershipUpgrader))]
    [AssetUpgrader(StrideConfig.LogicalPackageName, "3.1.0.2", "3.1.0.3", typeof(UIFeatureOwnershipUpgrader))]
    [AssetUpgrader(StrideConfig.LogicalPackageName, "3.1.0.3", "3.1.0.4", typeof(VirtualRealityProviderUpgrader))]
    public partial class GraphicsCompositorAsset : Asset
    {
        private const string CurrentVersion = "3.1.0.4";

        /// <summary>
        /// The default file extension used by the <see cref="GraphicsCompositorAsset"/>.
        /// </summary>
        public const string FileExtension = ".sdgfxcomp";

        /// <summary>
        /// Gets the cameras used by this composition.
        /// </summary>
        /// <value>The cameras.</value>
        /// <userdoc>The list of cameras used in the graphic pipeline</userdoc>
        [Category("Camera Slots")]
        [MemberCollection(CanReorderItems = true, NotNullItems = true)]
        public SceneCameraSlotCollection Cameras { get; } = new SceneCameraSlotCollection();

        /// <summary>
        /// The list of render stages.
        /// </summary>
        [Category]
        [MemberCollection(CanReorderItems = true, NotNullItems = true)]
        public RenderStageCollection RenderStages { get; } = new RenderStageCollection();

        /// <summary>
        /// The list of render features.
        /// </summary>
        [Category]
        [MemberCollection(CanReorderItems = true, NotNullItems = true)]
        public List<RootRenderFeature> RenderFeatures { get; } = new List<RootRenderFeature>();

        /// <summary>
        /// The list of graphics compositors.
        /// </summary>
        [Category]
        [MemberCollection(CanReorderItems = true, NotNullItems = true)]
        public SharedRendererCollection SharedRenderers { get; } = new SharedRendererCollection();

        /// <summary>
        /// The entry point for the game compositor.
        /// </summary>
        /// <userdoc>
        /// The renderer used by the game at runtime. It requires a properly set camera from the scene, found in the Cameras list.
        /// </userdoc>
        [Display("Game renderer", Expand = ExpandRule.Always)]
        public ISceneRenderer Game { get; set; }

        /// <summary>
        /// The entry point for a compositor that can render a single view.
        /// </summary>
        /// <userdoc>
        /// The utility renderer is used for rendering cubemaps, light maps, render-to-texture, etc. It should be a single-only view renderer with no post-processing. It doesn't require camera or render target, because they are supplied by the caller.
        /// </userdoc>
        [Display("Utility renderer")]
        public ISceneRenderer SingleView { get; set; }

        /// <summary>
        /// The entry point for a compositor used by the scene editor.
        /// </summary>
        /// <userdoc>
        /// The renderer used by the game studio while editing the scene. It can share the forward renderer with the game entry or not. It doesn't require a camera and uses the camera in the game studio instead.
        /// </userdoc>
        [Display("Editor renderer")]
        public ISceneRenderer Editor { get; set; }

        /// <summary>
        /// The positions of the blocks of the compositor in the editor canvas.
        /// </summary>
        [Display(Browsable = false)]
        public Dictionary<Guid, Vector2> BlockPositions { get; } = new Dictionary<Guid, Vector2>();

        public GraphicsCompositor Compile(bool copyRenderers)
        {
            var graphicsCompositor = new GraphicsCompositor();

            foreach (var cameraSlot in Cameras)
                graphicsCompositor.Cameras.Add(cameraSlot);
            foreach (var renderStage in RenderStages)
                graphicsCompositor.RenderStages.Add(renderStage);
            foreach (var renderFeature in RenderFeatures)
                graphicsCompositor.RenderFeatures.Add(renderFeature);

            if (copyRenderers)
            {
                graphicsCompositor.Game = Game;
                graphicsCompositor.SingleView = SingleView;
            }

            return graphicsCompositor;
        }

        // In 3.1, Stride.Engine was splitted into a sub-assembly Stride.Rendering
        private class RenderingSplitUpgrader : AssetUpgraderBase
        {
            protected override void UpgradeAsset(AssetMigrationContext context, PackageVersion currentVersion, PackageVersion targetVersion, dynamic asset, PackageLoadingAssetFile assetFile, OverrideUpgraderHint overrideHint)
            {
                YamlNode assetNode = asset.Node;
                foreach (var node in assetNode.AllNodes)
                {
                    if (node.Tag != null && node.Tag.EndsWith(",Stride.Engine", StringComparison.Ordinal)
                        // Several types are still in Stride.Engine
                        && node.Tag != "!Stride.Rendering.Compositing.ForwardRenderer,Stride.Engine"
                        && node.Tag != "!Stride.Rendering.Compositing.SceneCameraRenderer,Stride.Engine")
                    {
                        node.Tag = node.Tag.Replace(",Stride.Engine", ",Stride.Rendering");
                    }
                }
            }
        }

        private sealed class ParticleFeatureOwnershipUpgrader : PluginFeatureOwnershipUpgrader
        {
            protected override string PluginPackage => "Stride.Particles";

            protected override string FeatureTag => "!Stride.Particles.Rendering.ParticleEmitterRenderFeature,Stride.Particles";
        }

        private sealed class UIFeatureOwnershipUpgrader : PluginFeatureOwnershipUpgrader
        {
            protected override string PluginPackage => "Stride.UI";

            protected override string FeatureTag => "!Stride.Rendering.UI.UIRenderFeature,Stride.UI";
        }

        // In a compositor derived from an engine compositor, the plugin's render feature becomes an owned item, so reconciling
        // with the base keeps it; in a project without the plugin, the item is removed.
        private abstract class PluginFeatureOwnershipUpgrader : AssetUpgraderBase
        {
            protected abstract string PluginPackage { get; }

            protected abstract string FeatureTag { get; }

            // DefaultGraphicsCompositorLevel10 and DefaultGraphicsCompositorLevel9 of Stride.Engine,
            // DefaultGraphicsCompositorVoxels of Stride.Voxels
            private static readonly string[] EngineCompositorIds =
            [
                "823a81bf-bac0-4552-9267-aeed499c40df",
                "9af53371-51ba-49fc-b420-ee7874892e75",
                "472e6944-3ddc-47db-8d6f-2e0a987475ec",
            ];

            private static bool DependsOn(PackageContainer container, string packageName)
                => container.FlattenedDependencies.Any(x => string.Equals(x.Name, packageName, StringComparison.OrdinalIgnoreCase));

            protected override void UpgradeAsset(AssetMigrationContext context, PackageVersion currentVersion, PackageVersion targetVersion, dynamic asset, PackageLoadingAssetFile assetFile, OverrideUpgraderHint overrideHint)
            {
                if (asset.Archetype == null)
                    return;
                var archetype = (string)asset.Archetype;
                if (!EngineCompositorIds.Any(id => archetype.StartsWith(id, StringComparison.OrdinalIgnoreCase)))
                    return;
                var renderFeatures = asset.RenderFeatures as DynamicYamlMapping;
                if (renderFeatures == null)
                    return;
                // A project whose dependencies are resolved (they hold Stride.Engine) without the plugin may lack it. It
                // surely does when its restore had no errors and it does not declare the plugin either: only then is
                // the item removed; otherwise it is kept, with a warning
                var container = context.Package?.Container;
                var withoutPlugin = container is not null and not StandalonePackage { IsDependencyPackage: true }
                    && DependsOn(container, "Stride.Engine")
                    && !string.Equals(container.Package.Meta.Name, PluginPackage, StringComparison.OrdinalIgnoreCase)
                    && !DependsOn(container, PluginPackage);
                var surelyWithoutPlugin = withoutPlugin
                    && container is not SolutionProject { HasRestoreErrors: true }
                    && !container!.DirectDependencies.Any(x => string.Equals(x.Name, PluginPackage, StringComparison.OrdinalIgnoreCase));

                var items = renderFeatures.Node.Children;
                foreach (var item in items.ToList())
                {
                    if (item.Value.Tag != FeatureTag || item.Key is not YamlScalarNode { Value: { } key })
                        continue;
                    // Already owned
                    if (key.EndsWith(OverrideType.New.ToText(), StringComparison.Ordinal) || key.EndsWith((OverrideType.New | OverrideType.Sealed).ToText(), StringComparison.Ordinal))
                        continue;

                    if (surelyWithoutPlugin)
                    {
                        items.RemoveAt(items.IndexOf(item.Key));
                        context.Log.Warning($"The render feature of {PluginPackage} is removed from this compositor: the project does not reference {PluginPackage}.");
                        continue;
                    }
                    if (withoutPlugin)
                        context.Log.Warning($"The render feature of {PluginPackage} is kept in this compositor, though {PluginPackage} is not among the project's resolved dependencies (its restore had errors, or it declares the package): restore the project, or remove the feature if the project does not use {PluginPackage}.");

                    // A sealed item is owned and stays sealed
                    var sealedText = OverrideType.Sealed.ToText();
                    var newKey = key.EndsWith(sealedText, StringComparison.Ordinal)
                        ? key[..^sealedText.Length] + (OverrideType.New | OverrideType.Sealed).ToText()
                        : key + OverrideType.New.ToText();
                    var index = items.IndexOf(item.Key);
                    items.RemoveAt(index);
                    items.Insert(index, new YamlScalarNode(newKey), item.Value);
                }
            }
        }

        // In 4.5, the VRSettings of a forward renderer became its VirtualReality provider, a VRHeadsetProvider. Settings that
        // don't turn VR on and list no API or overlay go (the renderer has no provider); the others are tagged, owned by a
        // derived compositor, and lose the APIs that are gone: Oculus becomes OpenXR, Windows Mixed Reality is dropped.
        internal sealed class VirtualRealityProviderUpgrader : AssetUpgraderBase
        {
            internal const string HeadsetProviderTag = "!Stride.VirtualReality.VRHeadsetProvider,Stride.VirtualReality";

            protected override void UpgradeAsset(AssetMigrationContext context, PackageVersion currentVersion, PackageVersion targetVersion, dynamic asset, PackageLoadingAssetFile assetFile, OverrideUpgraderHint overrideHint)
            {
                YamlNode assetNode = asset.Node;
                var isDerived = asset.Archetype != null;
                foreach (var renderer in assetNode.AllNodes.OfType<YamlMappingNode>().ToList())
                {
                    var members = renderer.Children;
                    var index = members.ToList().FindIndex(x => IsVRSettings(x.Key));
                    if (index < 0)
                        continue;

                    var settings = members[index].Value as YamlMappingNode;
                    members.RemoveAt(index);
                    if (settings == null)
                        continue;

                    if (!KeepsProvider(settings))
                        continue;

                    StripOverrides(settings);
                    UpgradeApis(context, settings);
                    settings.Tag = HeadsetProviderTag;
                    members.Insert(index, new YamlScalarNode("VirtualReality" + (isDerived ? OverrideType.New.ToText() : "")), settings);
                }
            }

            /// <summary>
            /// Whether the <c>VRSettings</c> of a forward renderer become a provider: they turn VR on, or list an API that is still
            /// supported or an overlay. The project upgrade adds the <c>Stride.VirtualReality</c> package for the same compositors.
            /// </summary>
            internal static bool KeepsProvider(YamlMappingNode settings)
                => IsTrue(settings, "Enabled")
                    || !IsEmpty(settings, "Overlays")
                    || Member(settings, "RequiredApis") is YamlMappingNode apis && apis.Children.Any(x => Api(x.Value) != "WindowsMixedReality");

            /// <summary>
            /// Whether a member key is the <c>VRSettings</c> of a forward renderer.
            /// </summary>
            internal static bool IsVRSettings(YamlNode key) => key is YamlScalarNode { Value: { } name } && WithoutOverride(name) == "VRSettings";

            // Drops the Windows Mixed Reality APIs and makes the Oculus ones OpenXR
            private static void UpgradeApis(AssetMigrationContext context, YamlMappingNode settings)
            {
                if (Member(settings, "RequiredApis") is not YamlMappingNode apis)
                    return;

                var hasOpenXR = apis.Children.Any(x => Api(x.Value) == "OpenXR");
                foreach (var item in apis.Children.ToList())
                {
                    switch (Api(item.Value))
                    {
                        case "WindowsMixedReality":
                            apis.Children.Remove(item.Key);
                            context.Log.Warning("Windows Mixed Reality is no longer supported: it is removed from the VR APIs of this compositor.");
                            break;
                        case "Oculus" when hasOpenXR:
                            apis.Children.Remove(item.Key);
                            context.Log.Warning("The Oculus API is no longer supported: it is removed from the VR APIs of this compositor, which already lists OpenXR, the API of Meta's runtime.");
                            break;
                        case "Oculus":
                            ((YamlMappingNode)item.Value).Children[new YamlScalarNode("Api")] = new YamlScalarNode("OpenXR");
                            hasOpenXR = true;
                            context.Log.Warning("The Oculus API is no longer supported: this compositor uses OpenXR, the API of Meta's runtime, in its place.");
                            break;
                    }
                }
            }

            private static string Api(YamlNode item)
                => item is YamlMappingNode mapping && Member(mapping, "Api") is YamlScalarNode { Value: { } api } ? api : null;

            private static YamlNode Member(YamlMappingNode mapping, string name)
                => mapping.Children.FirstOrDefault(x => x.Key is YamlScalarNode { Value: { } key } && WithoutOverride(key) == name).Value;

            private static bool IsTrue(YamlMappingNode mapping, string name)
                => Member(mapping, name) is YamlScalarNode { Value: "true" };

            private static bool IsEmpty(YamlMappingNode mapping, string name)
                => Member(mapping, name) is not YamlMappingNode { Children.Count: > 0 };

            // The provider is new in a derived compositor, as the base has none: nothing inside it overrides the base
            private static void StripOverrides(YamlMappingNode settings)
            {
                foreach (var mapping in settings.AllNodes.OfType<YamlMappingNode>().ToList())
                {
                    var items = mapping.Children;
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i].Key is YamlScalarNode { Value: { } key } && WithoutOverride(key) != key)
                        {
                            var value = items[i].Value;
                            items.RemoveAt(i);
                            items.Insert(i, new YamlScalarNode(WithoutOverride(key)), value);
                        }
                    }
                }
            }

            private static string WithoutOverride(string key) => key.TrimEnd('*', '!');
        }
    }
}
