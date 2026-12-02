// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Sets the Version of the Stride.* PackageReferences of the samples to <see cref="TargetVersion"/>: those at exactly
/// <see cref="SourceVersion"/>, or at any label of <see cref="SourceNumber"/>.
/// </summary>
/// <remarks>
/// Only references at the expected version change, so $-placeholder versions (e.g. $EngineVersion$) and third-party
/// Stride.*-prefixed packages (which carry their own version) stay, with no list of names to skip. It says which other
/// versions it left.
/// </remarks>
public class SetStrideVersionInProjects : Task
{
    [Required]
    public ITaskItem[] Projects { get; set; }

    public string SourceVersion { get; set; }

    public string SourceNumber { get; set; }

    [Required]
    public string TargetVersion { get; set; }

    public override bool Execute()
    {
        var rewritten = 0;
        var left = new SortedSet<string>();
        foreach (var item in Projects)
        {
            var path = item.ItemSpec;
            if (!File.Exists(path)) continue;
            var text = File.ReadAllText(path);
            var hasBom = File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF });
            var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
            var changed = false;
            foreach (var reference in document.Descendants().Where(x => x.Name.LocalName == "PackageReference"))
            {
                var include = (string)reference.Attribute("Include");
                var version = reference.Attribute("Version");
                if (include == null || version == null || !include.StartsWith("Stride.") || version.Value.StartsWith("$") || version.Value == TargetVersion)
                    continue;
                if (version.Value == SourceVersion || version.Value.Split('-')[0] == SourceNumber)
                {
                    version.Value = TargetVersion;
                    changed = true;
                }
                else
                {
                    left.Add(version.Value);
                }
            }
            if (changed)
            {
                // ToString() drops the declaration, and can change line endings: keep the file as it was
                var newLine = text.Contains("\r\n") ? "\r\n" : "\n";
                var written = document.ToString(SaveOptions.DisableFormatting).Replace("\r\n", "\n").Replace("\n", newLine);
                File.WriteAllText(path, document.Declaration + written, new UTF8Encoding(hasBom));
                rewritten++;
            }
        }
        Log.LogMessage(MessageImportance.High, $"{rewritten} sample csproj(s) set to {TargetVersion}.");
        if (left.Count > 0)
            Log.LogMessage(MessageImportance.High, $"Left the references on {string.Join(", ", left)}: a sample below the engine's number needs UpgradeSamples, or it would skip the upgrader gates in between.");
        return !Log.HasLoggedErrors;
    }
}
