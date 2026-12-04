// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;

namespace Stride.Assets
{
    public partial class StridePackageUpgrader
    {
        // 4.5.9: the asset compiler and Game Studio load a library by default only when it has a plain netX.0 build. Before,
        // they loaded every library, so one that targets Windows only gets StrideContainsAssetTypes and keeps its scripts
        // and asset types.
        internal static void UpgradeWindowsOnlyLibrary(ProjectUpgradeContext context)
        {
            var project = context.Project;
            if (VSProjectHelper.GetProjectTypeFromProject(project) != ProjectType.Library)
                return;
            if (GetTargetFramework(project) is not { } tfm)
                return;

            var entries = tfm.EvaluatedValue.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (entries.Length == 0 || !entries.All(x => x.Contains("-windows", StringComparison.OrdinalIgnoreCase)))
                return;
            // Set by the project, false included, or a companion project, which a host loads anyway
            if (IsSetOutsidePackages(project, SolutionProject.ContainsAssetTypesProperty) || IsSetOutsidePackages(project, "StridePackageKind"))
                return;

            var propertyGroup = project.Xml.PropertyGroups.FirstOrDefault(x => string.IsNullOrEmpty(x.Condition)) ?? project.Xml.AddPropertyGroup();
            propertyGroup.AddProperty(SolutionProject.ContainsAssetTypesProperty, "true");
            context.IsDirty = true;
            project.ReevaluateIfNecessary();
            context.Log.Info($"[{context.ProjectFullPath.GetFileName()}] Set StrideContainsAssetTypes to true: the asset compiler and Game Studio now load a library that targets Windows only when it asks for it. Set it to false if the library has no scripts or asset types.");
        }
    }
}
