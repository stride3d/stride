// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Returns the graphics-API packages that the user's code asks for, which the output must keep whatever its graphics API.
/// </summary>
/// <remarks>
/// <para>
/// The output of a Stride game drops the graphics-API packages that only Stride itself asks for, such as Vortice.Vulkan in
/// a Direct3D11 build, DXC, or the Direct3D12 interop: Stride loads them per API, so their flat copy is dead weight
/// (<see cref="StrideSelectGraphicsApiFiles"/>).
/// </para>
/// <para>
/// A package that the user's code asks for must stay, or that code fails at run time with a missing assembly: a game
/// library, or any project the executable references, with <c>&lt;PackageReference Include="Vortice.Vulkan" /&gt;</c>; a
/// third-party package that depends on one, such as Vortice.VulkanMemoryAllocator; or a local package of the user.
/// </para>
/// <para>
/// The restore graph of <c>project.assets.json</c> is the only place that says who asks for a package: the SDK makes its
/// <c>PackageDependencies</c> items only with <c>EmitLegacyAssetsFileItems</c>, and even then they carry no parent, so a
/// request that comes through a project reference can't be told from Stride's. A parent counts as Stride
/// when it is in <see cref="Contributors"/> (the <c>StrideGraphicsApiFilterContributor</c> items, which a third-party
/// plugin can append to). A candidate that a parent asks for is followed in turn: it is kept, so the packages it depends
/// on are needed too.
/// </para>
/// <para>
/// JsonReaderWriterFactory, not System.Text.Json: netstandard2.0 has no System.Text.Json, and a reference to the package
/// would load in Visual Studio's MSBuild only through the binding redirect of the version that Visual Studio ships.
/// </para>
/// </remarks>
public class StrideGetRequestedGraphicsApiPackages : Task
{
    /// <summary>
    /// The project's <c>project.assets.json</c>.
    /// </summary>
    [Required]
    public string AssetsFile { get; set; }

    /// <summary>
    /// The target framework of the build, as the project writes it (the <c>targetAlias</c> of the assets file).
    /// </summary>
    [Required]
    public string TargetFramework { get; set; }

    /// <summary>
    /// The runtime identifier of the build, when it has one: its graph is used instead of the framework's.
    /// </summary>
    public string RuntimeIdentifier { get; set; }

    /// <summary>
    /// The ids of the packages the output drops unless something asks for them.
    /// </summary>
    [Required]
    public ITaskItem[] Candidates { get; set; }

    /// <summary>
    /// The ids of the Stride libraries whose requests don't count.
    /// </summary>
    public ITaskItem[] Contributors { get; set; }

    /// <summary>
    /// The ids already requested, such as the project's own package references; on output, the requested candidates.
    /// </summary>
    [Output]
    public ITaskItem[] Requested { get; set; }

    public override bool Execute()
    {
        XElement assets;
        using (var stream = File.OpenRead(AssetsFile))
        using (var reader = JsonReaderWriterFactory.CreateJsonReader(stream, XmlDictionaryReaderQuotas.Max))
            assets = XElement.Load(reader);

        // The graph is under targets/<framework>[/<rid>], where <framework> is the key of project/frameworks whose
        // targetAlias is the TargetFramework.
        var framework = Child(Child(assets, "project"), "frameworks")?.Elements().FirstOrDefault(f => (string)Child(f, "targetAlias") == TargetFramework);
        var frameworkKey = framework != null ? Name(framework) : TargetFramework;
        var targets = Child(assets, "targets");
        var graph = (string.IsNullOrEmpty(RuntimeIdentifier) ? null : Child(targets, frameworkKey + "/" + RuntimeIdentifier)) ?? Child(targets, frameworkKey);
        if (graph == null)
        {
            Log.LogMessage(MessageImportance.Low, $"No target {frameworkKey} in {AssetsFile}.");
            return true;
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        var candidates = new HashSet<string>(Candidates.Select(c => c.ItemSpec), comparer);
        var contributors = new HashSet<string>((Contributors ?? Array.Empty<ITaskItem>()).Select(c => c.ItemSpec), comparer);
        var requested = new HashSet<string>((Requested ?? Array.Empty<ITaskItem>()).Select(r => r.ItemSpec), comparer);
        var parents = graph.Elements()
            .Select(e => new { Id = Name(e).Split('/')[0], Dependencies = Child(e, "dependencies")?.Elements().Select(Name).Where(candidates.Contains).ToList() })
            .Where(p => p.Dependencies != null && p.Dependencies.Count > 0 && !contributors.Contains(p.Id))
            .ToList();

        // A candidate asks for its dependencies only once something keeps it, so repeat until nothing changes.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var parent in parents)
            {
                if (candidates.Contains(parent.Id) && !requested.Contains(parent.Id))
                    continue;
                foreach (var dependency in parent.Dependencies)
                    changed |= requested.Add(dependency);
            }
        }
        Requested = requested.Where(candidates.Contains).Select(id => (ITaskItem)new TaskItem(id)).ToArray();
        return !Log.HasLoggedErrors;
    }

    // The reader turns each JSON property into an element; a name that is not a valid XML name goes in its "item" attribute.
    private static string Name(XElement element) => (string)element.Attribute("item") ?? element.Name.LocalName;

    private static XElement Child(XElement element, string name) => element?.Elements().FirstOrDefault(c => Name(c) == name);
}
