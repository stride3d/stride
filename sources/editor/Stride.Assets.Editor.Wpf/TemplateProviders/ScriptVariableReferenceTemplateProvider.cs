// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Assets.Presentation.NodePresenters.Keys;
using Stride.Assets.Scripts;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Presentation.Quantum.Presenters;
using Stride.Core.Presentation.Quantum.ViewModels;

namespace Stride.Assets.Presentation.TemplateProviders
{
    public class ScriptVariableReferenceTemplateProvider : NodeViewModelTemplateProvider
    {
        public override string Name => nameof(ScriptVariableReferenceTemplateProvider);

        public override bool MatchNode(NodeViewModel node)
        {
            return node.Type == typeof(string)
                && (node.Root?.AssociatedData.ContainsKey(VisualScriptData.OwnerBlock) ?? false)
                && node.NodePresenters.OfType<MemberNodePresenter>().Any(x => x.MemberAttributes.OfType<ScriptVariableReferenceAttribute>().Any());
        }
    }
}
