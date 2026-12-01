// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.IO;

namespace Stride.Assets
{
    public partial class StridePackageUpgrader
    {
        // 4.5.8: an executable whose framework, StridePlatform and RuntimeIdentifier name no platform is portable: it runs on
        // every desktop OS, and its build fails unless it sets StrideGraphicsApi to Vulkan. Before, it built for the machine
        // that built it, as a code-only game on net10.0 did. It gets the platform of the machine that upgrades it, so it keeps
        // its graphics API.
        internal static void UpgradePortableExecutable(ProjectUpgradeContext context) => UpgradePortableExecutable(context, Platform.Type);

        internal static void UpgradePortableExecutable(ProjectUpgradeContext context, PlatformType hostPlatform)
        {
            var project = context.Project;
            var outputType = project.GetPropertyValue("OutputType");
            if (!outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) && !outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase))
                return;
            if (GetTargetFramework(project) is not { } tfm)
                return;

            var entries = tfm.EvaluatedValue.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var portableEntries = entries.Where(x => !x.Contains('-') && !x.StartsWith("uap", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (portableEntries.Length == 0
                || project.GetPropertyValue("RuntimeIdentifier").Length > 0
                || IsSetOutsidePackages(project, "StridePlatform"))
                return;
            if (IsSetOutsidePackages(project, "StrideGraphicsApi") && project.GetPropertyValue("StrideGraphicsApi") == "Vulkan")
                return;

            if (hostPlatform != PlatformType.Windows && hostPlatform != PlatformType.Linux && hostPlatform != PlatformType.macOS)
                return;
            if (hostPlatform == PlatformType.Windows && tfm.IsImported)
            {
                context.UnitFailed(context.ProjectFullPath.ToOSPath(), $"the executable gets its framework {tfm.EvaluatedValue} from an imported file, and it names no platform: an executable must name its platform now (net10.0-windows), or set StrideGraphicsApi to Vulkan to run on every desktop OS. Change it there.");
                return;
            }

            string change;
            if (hostPlatform == PlatformType.Windows)
            {
                // As Game Studio makes Windows executables
                tfm.UnevaluatedValue = string.Join(';', entries.Select(x => portableEntries.Contains(x) ? x + "-windows" : x));
                change = $"its framework to {tfm.UnevaluatedValue}";
            }
            else
            {
                // .NET has no framework for Linux, and Stride's macOS executables use net10.0 too
                var platform = hostPlatform.ToString();
                if (entries.Length == 1)
                {
                    var propertyGroup = project.Xml.PropertyGroups.FirstOrDefault(x => string.IsNullOrEmpty(x.Condition)) ?? project.Xml.AddPropertyGroup();
                    propertyGroup.AddProperty("StridePlatform", platform);
                }
                else
                {
                    // In a project of several frameworks, the others name their own platform
                    foreach (var entry in portableEntries)
                        project.Xml.AddPropertyGroup().AddProperty("StridePlatform", platform).Condition = $"'$(TargetFramework)' == '{entry}'";
                }
                change = $"StridePlatform to {platform}";
            }

            context.IsDirty = true;
            project.ReevaluateIfNecessary();
            context.Log.Info($"[{context.ProjectFullPath.GetFileName()}] Set {change}, the platform of this machine: an executable that names no platform now runs on every desktop OS, with Vulkan only.");
        }

        // A value that the project or its own imports set, not one that the targets of the Stride packages it restored before
        // the upgrade set by default
        private static bool IsSetOutsidePackages(Project project, string name)
        {
            var property = project.GetProperty(name);
            if (property is null || property.EvaluatedValue.Length == 0)
                return false;
            if (property.Xml is null)
                return property.IsGlobalProperty || property.IsEnvironmentProperty;

            var packageRoot = project.GetPropertyValue("NuGetPackageRoot");
            return packageRoot.Length == 0
                || !property.Xml.ContainingProject.FullPath.StartsWith(Path.GetFullPath(packageRoot), StringComparison.OrdinalIgnoreCase);
        }
    }
}
