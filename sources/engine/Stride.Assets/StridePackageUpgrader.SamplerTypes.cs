// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Assets
{
    public partial class StridePackageUpgrader
    {
        // 4.5.12: sampler and Sampler are not types (SDSL0319). Stride 4.3 read both as SamplerState, as its type lookup ignored case.
        internal static void UpgradeSamplerTypes(ProjectUpgradeContext context)
            => UpgradeTextFiles(context, "*.sdsl", text => UpgradeSamplerTypes(text, out var count) is { } upgraded
                ? (upgraded, $"{count} declaration(s) of type sampler or Sampler are now of type SamplerState.")
                : null);

        /// <summary>
        /// The text of an .sdsl file with <c>SamplerState</c> in place of each type <c>sampler</c> or <c>Sampler</c>, or <c>null</c>
        /// when it has none or doesn't parse (its build then reports the error).
        /// </summary>
        /// <remarks>
        /// The type of members, struct fields, parameters, locals and return values changes; a name such as <c>Sampler</c> in
        /// <c>SamplerState Sampler;</c> doesn't. A struct of the file named <c>sampler</c> or <c>Sampler</c> keeps its name.
        /// </remarks>
        internal static string UpgradeSamplerTypes(string text, out int count)
        {
            count = 0;
            var parsed = SDSLParser.Parse(text);
            if (parsed.Errors.Count > 0 || parsed.AST is not ShaderFile file)
                return null;

            var finder = new SamplerTypeFinder();
            finder.VisitNode(file);

            // The parser reads a copy of the text with its comments blanked, so its offsets are those of the text
            var offsets = new SortedSet<int>();
            foreach (var typeName in finder.TypeNames.Where(x => !finder.StructNames.Contains(x.Name)))
            {
                var (offset, _) = typeName.Info.Range.GetOffsetAndLength(text.Length);
                if (!text.AsSpan(offset).StartsWith(typeName.Name, StringComparison.Ordinal))
                    return null;
                offsets.Add(offset);
            }

            if (offsets.Count == 0)
                return null;

            // From the end of the text, so the offsets before stay valid (sampler and Sampler have the same length)
            var upgraded = new StringBuilder(text);
            foreach (var offset in offsets.Reverse())
                upgraded.Remove(offset, "sampler".Length).Insert(offset, "SamplerState");
            count = offsets.Count;
            return upgraded.ToString();
        }

        private sealed class SamplerTypeFinder : NodeWalker
        {
            public List<TypeName> TypeNames { get; } = [];

            public HashSet<string> StructNames { get; } = [];

            public override void VisitTypeName(TypeName typeName)
            {
                if (typeName.Name is "sampler" or "Sampler")
                    TypeNames.Add(typeName);
                base.VisitTypeName(typeName);
            }

            public override void VisitShaderStruct(ShaderStruct shaderStruct)
            {
                StructNames.Add(shaderStruct.TypeName.Name);
                base.VisitShaderStruct(shaderStruct);
            }
        }
    }
}
