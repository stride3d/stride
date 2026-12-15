// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Quantum.Internal;
using Stride.Core.Reflection;
using Stride.Core.Quantum;
using Stride.Core.Quantum.References;

namespace Stride.Core.Assets.Quantum;

/// <summary>
/// A <see cref="GraphNodeLinker"/> that can link nodes of an asset to the corresponding nodes in their base.
/// </summary>
/// <remarks>This method will invoke <see cref="AssetPropertyGraph.FindTarget(IGraphNode, IGraphNode)"/> when linking, to allow custom links for cases such as <see cref="AssetComposite"/>.</remarks>
public class AssetToBaseNodeLinker : AssetGraphNodeLinker
{
    private readonly AssetPropertyGraph propertyGraph;
    // The nodes of the current link whose base is missing
    private readonly HashSet<IGraphNode> nodesWithMissingBase = [];
    // The nodes of the current link that sit where a base is missing: the root, when asked, and the targets of the nodes whose base is missing
    private readonly HashSet<IGraphNode> nodesUnderMissingBase = [];
    private bool isTrackingMissingBase;

    public AssetToBaseNodeLinker(AssetPropertyGraph propertyGraph)
        : base(propertyGraph.Definition)
    {
        this.propertyGraph = propertyGraph;
    }

    /// <summary>
    /// Visits and links the nodes of the source graph to their base, and finds the nodes whose base is missing.
    /// </summary>
    /// <param name="sourceNode">The root node of the source graph.</param>
    /// <param name="targetNode">The base of the root node.</param>
    /// <param name="isBaseMissing">Whether the root node is where a base is missing, such as in an asset whose archetype is not in the session.</param>
    /// <remarks><see cref="IsBaseMissing(IGraphNode)"/> tells, while a node is linked, whether its base is missing.</remarks>
    internal void LinkGraph(IGraphNode sourceNode, IGraphNode? targetNode, bool isBaseMissing)
    {
        if (isBaseMissing)
            nodesUnderMissingBase.Add(sourceNode);
        isTrackingMissingBase = true;
        try
        {
            LinkGraph(sourceNode, targetNode);
        }
        finally
        {
            isTrackingMissingBase = false;
            nodesWithMissingBase.Clear();
            nodesUnderMissingBase.Clear();
        }
    }

    /// <summary>
    /// Indicates whether the base of the given node, being linked, is missing.
    /// </summary>
    internal bool IsBaseMissing(IGraphNode node) => nodesWithMissingBase.Contains(node);

    protected override IGraphNode? FindTarget(IGraphNode sourceNode)
    {
        var defaultTarget = base.FindTarget(sourceNode);
        var target = propertyGraph.FindTarget(sourceNode, defaultTarget);
        if (isTrackingMissingBase && target is null && HasMissingBase(sourceNode))
            nodesWithMissingBase.Add(sourceNode);
        return target;
    }

    protected override bool ShouldVisitMemberTarget(IMemberNode member)
    {
        if (!base.ShouldVisitMemberTarget(member))
            return false;

        if (nodesWithMissingBase.Contains(member) && member.Target is { } target)
            nodesUnderMissingBase.Add(target);
        return true;
    }

    protected override bool ShouldVisitTargetItem(IObjectNode collectionNode, NodeIndex index)
    {
        if (!base.ShouldVisitTargetItem(collectionNode, index))
            return false;

        if (nodesWithMissingBase.Contains(collectionNode) && collectionNode.IndexedTarget(index) is { } target)
            nodesUnderMissingBase.Add(target);
        return true;
    }

    private bool HasMissingBase(IGraphNode sourceNode)
    {
        if (propertyGraph.IsOwnBaseMissing(sourceNode))
            return true;

        var isUnderMissingBase = nodesUnderMissingBase.Contains(sourceNode) || sourceNode is IMemberNode member && nodesWithMissingBase.Contains(member.Parent);
        // There is no base node to give: give the node itself, to learn whether the graph would link it to a base at all
        return isUnderMissingBase && propertyGraph.FindTarget(sourceNode, sourceNode) is not null;
    }

    public override ObjectReference? FindTargetReference(IGraphNode sourceNode, IGraphNode targetNode, ObjectReference sourceReference)
    {
        // Not identifiable - default applies
        if (sourceReference.Index.IsEmpty || sourceReference.ObjectValue is null)
            return base.FindTargetReference(sourceNode, targetNode, sourceReference);

        // Special case for objects that are identifiable: the object must be linked to the base only if it has the same id
        var sourceAssetNode = (AssetObjectNode)sourceNode;
        var targetAssetNode = (AssetObjectNode)targetNode;
        if (!CollectionItemIdHelper.HasCollectionItemIds(sourceAssetNode.Retrieve()))
            return null;

        // Enumerable reference: we look for an object with the same id
        var targetReference = targetAssetNode.ItemReferences;
        var sourceIds = CollectionItemIdHelper.GetCollectionItemIds(sourceNode.Retrieve());
        var targetIds = CollectionItemIdHelper.GetCollectionItemIds(targetNode.Retrieve());
        var itemId = sourceIds[sourceReference.Index.Value];
        var targetKey = targetIds.GetKey(itemId);
        foreach (var targetRef in targetReference)
        {
            if (Equals(targetRef.Index.Value, targetKey))
                return targetRef;
        }

        return null;
    }
}
