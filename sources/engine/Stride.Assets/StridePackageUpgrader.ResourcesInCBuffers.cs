// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Stride.Core.Assets;
using Stride.Core.IO;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Assets
{
    public partial class StridePackageUpgrader
    {
        private static readonly HashSet<string> ResourceTypeNames =
        [
            "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
            "RWTexture1D", "RWTexture1DArray", "RWTexture2D", "RWTexture2DArray", "RWTexture3D",
            "Buffer", "RWBuffer", "StructuredBuffer", "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
            "ByteAddressBuffer", "RWByteAddressBuffer", "SamplerState", "SamplerComparisonState",
        ];

        // 4.5.11: a resource declared in a cbuffer is an error (SDSL0316). Stride 4.3 gave it the resource group of the block,
        // which an rgroup of the same name keeps.
        internal static void UpgradeResourcesInCBuffers(ProjectUpgradeContext context)
        {
            var projectDir = context.ProjectFullPath.GetFullDirectory().ToOSPath();
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.sdsl", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                if (IsBuildOutputOrBackup(relative))
                    continue;

                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var hasBom = bytes is [0xEF, 0xBB, 0xBF, ..];
                    var encoding = new UTF8Encoding(hasBom);
                    var text = encoding.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
                    if (UpgradeResourcesInCBuffers(text, out var count) is not { } upgraded)
                        continue;

                    context.WriteFile(file, upgraded, encoding, $"[{relative}]: {count} resource(s) declared in a cbuffer are now declared in an rgroup of the same name.");
                }
                catch (Exception e)
                {
                    context.UnitFailed(file, e);
                }
            }
        }

        /// <summary>
        /// The text of an .sdsl file with the resources of each cbuffer block declared in an rgroup block of the same name, or
        /// <c>null</c> when it has none or doesn't parse (its build then reports the error).
        /// </summary>
        /// <remarks>
        /// A block that holds only resources becomes the rgroup; otherwise the rgroup follows the cbuffer, with the resources
        /// in their order. Resources are recognized by the name of their type, as the file is read without its base shaders.
        /// </remarks>
        internal static string UpgradeResourcesInCBuffers(string text, out int count)
        {
            count = 0;
            var parsed = SDSLParser.Parse(text);
            if (parsed.Errors.Count > 0 || parsed.AST is not ShaderFile file)
                return null;

            var cbuffers = file.RootDeclarations.Concat(file.Namespaces.SelectMany(x => x.Declarations))
                .OfType<ShaderClass>()
                .SelectMany(x => x.Elements.OfType<CBuffer>())
                .ToList();

            // Edits from the end of the text, so the offsets of the ones before stay valid
            var edits = new List<(int Offset, int Length, string Text)>();
            foreach (var cbuffer in cbuffers)
            {
                var resources = cbuffer.Members.Where(x => ResourceTypeNames.Contains(x.TypeName.Name)).ToList();
                if (resources.Count == 0)
                    continue;

                // The parser reads a copy of the text with its comments blanked, so its offsets are those of the text
                var (blockOffset, blockLength) = cbuffer.Info.Range.GetOffsetAndLength(text.Length);
                if (!text.AsSpan(blockOffset).StartsWith("cbuffer", StringComparison.Ordinal))
                    return null;
                count += resources.Count;

                if (resources.Count == cbuffer.Members.Count)
                {
                    edits.Add((blockOffset, "cbuffer".Length, "rgroup"));
                    continue;
                }

                var name = cbuffer.LogicalGroup != null ? $"{cbuffer.Name}.{cbuffer.LogicalGroup}" : cbuffer.Name;
                var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var blockIndent = IndentOf(text, blockOffset);
                var rgroup = new StringBuilder();
                rgroup.Append(newLine).Append(blockIndent).Append("rgroup ").Append(name).Append(newLine).Append(blockIndent).Append('{').Append(newLine);
                foreach (var member in resources)
                {
                    var (offset, length) = member.Info.Range.GetOffsetAndLength(text.Length);
                    rgroup.Append(IndentOf(text, offset)).Append(text, offset, length).Append(newLine);
                    edits.Add(RemovalOf(text, offset, length));
                }
                rgroup.Append(blockIndent).Append('}');

                // After the block, and after the ';' that may close it
                var end = blockOffset + blockLength;
                var afterSpaces = end;
                while (afterSpaces < text.Length && text[afterSpaces] is ' ' or '\t')
                    afterSpaces++;
                if (afterSpaces < text.Length && text[afterSpaces] == ';')
                    end = afterSpaces + 1;
                edits.Add((end, 0, rgroup.ToString()));
            }

            if (count == 0)
                return null;

            var upgraded = new StringBuilder(text);
            foreach (var (offset, length, replacement) in edits.OrderByDescending(x => x.Offset))
                upgraded.Remove(offset, length).Insert(offset, replacement);
            return upgraded.ToString();
        }

        private static string IndentOf(string text, int offset)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(offset - 1, 0)) + 1;
            var indentEnd = lineStart;
            while (indentEnd < offset && text[indentEnd] is ' ' or '\t')
                indentEnd++;
            return text[lineStart..indentEnd];
        }

        // The declaration with its line, when nothing else is on that line
        private static (int Offset, int Length, string Text) RemovalOf(string text, int offset, int length)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(offset - 1, 0)) + 1;
            var lineEnd = text.IndexOf('\n', offset + length);
            lineEnd = lineEnd < 0 ? text.Length : lineEnd + 1;
            var before = text.AsSpan(lineStart, offset - lineStart);
            var after = text.AsSpan(offset + length, lineEnd - offset - length);
            return before.IsWhiteSpace() && after.IsWhiteSpace()
                ? (lineStart, lineEnd - lineStart, "")
                : (offset, length, "");
        }
    }
}
