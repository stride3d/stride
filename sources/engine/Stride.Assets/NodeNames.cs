// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Assets;

/// <summary>
/// The names that the 3D importer gives to the nodes of a model, which skeletons and node links refer to.
/// </summary>
public static class NodeNames
{
    /// <summary>
    /// Returns the name the importer gives to a node named <paramref name="itemName"/> in the imported file.
    /// </summary>
    /// <remarks>It drops what follows <c>#</c> or <c>__</c> and the namespace before the last <c>:</c>, and removes spaces.</remarks>
    public static string CleanNodeName(this string itemName)
    {
        if (string.IsNullOrWhiteSpace(itemName)) { return itemName; }
        var itemNameSplitPosition = itemName.IndexOf('#');
        if (itemNameSplitPosition != -1)
        {
            itemName = itemName.Substring(0, itemNameSplitPosition);
        }

        itemNameSplitPosition = itemName.IndexOf("__", StringComparison.Ordinal);
        if (itemNameSplitPosition != -1)
        {
            itemName = itemName.Substring(0, itemNameSplitPosition);
        }

        itemNameSplitPosition = itemName.LastIndexOf(":", StringComparison.Ordinal);
        if (itemNameSplitPosition != -1)
        {
            if (itemName.Length > itemNameSplitPosition + 1)
            {
                itemName = itemName.Substring(itemNameSplitPosition + 1);
            }
        }

        // remove all bad characters
        itemName = itemName.Replace(':', '_');
        itemName = itemName.Replace(" ", string.Empty);

        return itemName;
    }
}
