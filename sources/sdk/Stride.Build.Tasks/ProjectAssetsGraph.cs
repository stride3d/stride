// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Reads the restore graph of one build from a <c>project.assets.json</c>.
/// </summary>
/// <remarks>
/// JsonReaderWriterFactory, not System.Text.Json: netstandard2.0 has no System.Text.Json, and a reference to the package
/// would load in Visual Studio's MSBuild only through the binding redirect of the version that Visual Studio ships.
/// </remarks>
internal static class ProjectAssetsGraph
{
    /// <summary>
    /// Returns the graph of a target framework (as the project writes it) and runtime identifier, or <c>null</c> when the
    /// file has none: one element per library, named <c>&lt;id&gt;/&lt;version&gt;</c>.
    /// </summary>
    public static XElement Load(string assetsFile, string targetFramework, string runtimeIdentifier, TaskLoggingHelper log)
    {
        XElement assets;
        using (var stream = File.OpenRead(assetsFile))
        using (var reader = JsonReaderWriterFactory.CreateJsonReader(stream, XmlDictionaryReaderQuotas.Max))
            assets = XElement.Load(reader);

        // The graph is under targets/<framework>[/<rid>], where <framework> is the key of project/frameworks whose
        // targetAlias is the TargetFramework.
        var framework = Child(Child(assets, "project"), "frameworks")?.Elements().FirstOrDefault(f => (string)Child(f, "targetAlias") == targetFramework);
        var frameworkKey = framework != null ? Name(framework) : targetFramework;
        var targets = Child(assets, "targets");
        var graph = (string.IsNullOrEmpty(runtimeIdentifier) ? null : Child(targets, frameworkKey + "/" + runtimeIdentifier)) ?? Child(targets, frameworkKey);
        if (graph == null)
            log.LogMessage(MessageImportance.Low, $"No target {frameworkKey} in {assetsFile}.");
        return graph;
    }

    // The reader turns each JSON property into an element; a name that is not a valid XML name goes in its "item" attribute.
    public static string Name(XElement element) => (string)element.Attribute("item") ?? element.Name.LocalName;

    public static XElement Child(XElement element, string name) => element?.Elements().FirstOrDefault(c => Name(c) == name);
}
