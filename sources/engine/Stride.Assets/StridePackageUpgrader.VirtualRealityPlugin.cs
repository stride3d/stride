// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;

namespace Stride.Assets
{
    public partial class StridePackageUpgrader
    {
        // 4.5.10: Stride.Engine no longer depends on Stride.VirtualReality (an optional package now): a project that uses VR keeps
        // it with a reference of its own, shaped like its Stride.Engine one. Unlike audio, a project that doesn't use VR gets
        // nothing, as the package brings the native VR libraries into the game.
        internal static void UpgradeVirtualRealityPackage(ProjectUpgradeContext context)
        {
            var project = context.Project;
            var packageReferences = project.Xml.ItemGroups.SelectMany(g => g.Items).Where(x => x.ItemType == "PackageReference").ToArray();
            if (packageReferences.Any(x => string.Equals(x.Include, "Stride.VirtualReality", StringComparison.OrdinalIgnoreCase))
                || project.GetItems("PackageReference").Any(x => string.Equals(x.EvaluatedInclude, "Stride.VirtualReality", StringComparison.OrdinalIgnoreCase)))
                return;

            var projectFolder = context.ProjectFullPath.GetFullDirectory().ToOSPath();
            // The assets are in the asset folders of the project's .sdpkg (../Assets/Shared in the template layout)
            var assetFolders = context.SolutionProject is { IsImplicitProject: false } solutionProject
                ? solutionProject.Package.GetDistinctAssetFolderPaths().Select(x => x.ToOSPath()).ToList()
                : [projectFolder];
            var codeFiles = project.GetItems("Compile").Select(x => Path.GetFullPath(Path.Combine(projectFolder, x.EvaluatedInclude)));
            if (!UsesVirtualReality(assetFolders, codeFiles))
                return;

            WarnIfBelowCSharp14(context, "Game.VRDeviceSystem and ForwardRenderer.VRSettings are now extension properties", "Services.GetService<VRDeviceSystem>() and ForwardRenderer.VirtualReality");

            var engineReference = packageReferences.FirstOrDefault(x => string.Equals(x.Include, "Stride.Engine", StringComparison.OrdinalIgnoreCase));
            if (engineReference != null)
                AddPackageReference(context, engineReference, "Stride.VirtualReality", "VR is no longer part of Stride.Engine, and this project uses it");
            else if (project.GetItems("PackageReference").Any(x => string.Equals(x.EvaluatedInclude, "Stride.Engine", StringComparison.OrdinalIgnoreCase)))
                context.UnitFailed(context.ProjectFullPath.ToOSPath(), "VR is no longer part of Stride.Engine, which this project gets from an imported file: add a Stride.VirtualReality reference where it gets Stride.Engine.");
            else
                context.Log.Warning("The project uses VR, which is no longer part of Stride.Engine, but has no Stride.Engine reference in its project file to add Stride.VirtualReality next to: add it where the project gets Stride.Engine.");
        }

        /// <summary>
        /// Whether a compositor under <paramref name="assetFolders"/> has VR on or configured (it keeps a VR provider once
        /// upgraded, or already has one), or a file of <paramref name="codeFiles"/> names VR types.
        /// </summary>
        internal static bool UsesVirtualReality(IEnumerable<string> assetFolders, IEnumerable<string> codeFiles)
            => assetFolders
                .Where(Directory.Exists)
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*" + Rendering.GraphicsCompositorAsset.FileExtension, SearchOption.AllDirectories)
                    .Where(file => !IsBuildOutputOrBackup(Path.GetRelativePath(folder, file).Replace('\\', '/'))))
                .Any(CompositorUsesVirtualReality)
            || codeFiles.Where(File.Exists).Any(CodeUsesVirtualReality);

        private static bool CompositorUsesVirtualReality(string path)
        {
            var stream = new YamlStream();
            try
            {
                using var reader = File.OpenText(path);
                stream.Load(reader);
            }
            catch (YamlException)
            {
                return false;
            }

            return stream.Documents
                .SelectMany(document => document.RootNode.AllNodes.OfType<YamlMappingNode>())
                .SelectMany(mapping => mapping.Children)
                .Any(member => Rendering.GraphicsCompositorAsset.VirtualRealityProviderUpgrader.IsVRSettings(member.Key)
                    ? member.Value is YamlMappingNode settings && Rendering.GraphicsCompositorAsset.VirtualRealityProviderUpgrader.KeepsProvider(settings)
                    : member.Key is YamlScalarNode { Value: { } key } && key.TrimEnd('*', '!') == "VirtualReality" && member.Value is YamlMappingNode);
        }

        // The names of the VR types and members that a project's code reaches without the Stride.VirtualReality namespace
        private static readonly HashSet<string> VirtualRealityNames = ["VRDeviceSystem", "VRSettings", "VRRendererSettings", "VRDeviceDescription", "VROverlayRenderer", "VRHeadsetProvider"];

        private static bool CodeUsesVirtualReality(string path)
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
            return root.DescendantTokens().Any(token => token.RawKind == (int)SyntaxKind.IdentifierToken && VirtualRealityNames.Contains(token.ValueText))
                || root.DescendantNodes().Any(node => node is QualifiedNameSyntax or MemberAccessExpressionSyntax
                    && node.ToString().Replace("global::", "") is var name && (name == "Stride.VirtualReality" || name.StartsWith("Stride.VirtualReality.", StringComparison.Ordinal)));
        }
    }
}
