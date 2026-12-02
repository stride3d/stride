// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Writes the &lt;userdoc&gt; texts of the properties and fields of an XML documentation file into a .usrdoc file.
/// </summary>
public class StrideExtractUserDocumentation : Task
{
    [Required]
    public string XmlFile { get; set; }

    [Required]
    public string TargetFile { get; set; }

    public override bool Execute()
    {
        var result = new Dictionary<string, string>();

        var regex = new Regex("[ ]{2,}", RegexOptions.None);
        var document = XElement.Load(XmlFile);
        foreach (var member in document.Descendants("member"))
        {
            var nameAttribute = member.Attribute("name");
            if (nameAttribute == null)
                continue;

            foreach (var userdocElement in member.Descendants("userdoc"))
            {
                var key = nameAttribute.Value;
                if (!key.StartsWith("P:", StringComparison.Ordinal) && !key.StartsWith("F:", StringComparison.Ordinal))
                    continue;

                if (userdocElement.HasElements)
                {
                    Log.LogWarning("User documentation for {0} in {1} has child elements, which is not supported. Only text content is supported.", key, XmlFile);
                    continue;
                }

                var userdoc = userdocElement.Value;
                userdoc = userdoc.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
                userdoc = regex.Replace(userdoc, " ");// Removes double space.

                if (string.IsNullOrEmpty(userdoc))
                    continue;

                if (result.ContainsKey(key))
                {
                    Log.LogWarning("Duplicate user documentation for {0} in {1}", key, XmlFile);
                }
                else
                {
                    result[key] = userdoc;
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(TargetFile)));
        using (var writer = new StreamWriter(TargetFile))
        {
            foreach (var entry in result)
            {
                writer.WriteLine("{0}={1}", entry.Key, entry.Value);
            }
        }
        Log.LogMessage(MessageImportance.Low, "Wrote user documentation to " + TargetFile);
        return !Log.HasLoggedErrors;
    }
}
