// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;

namespace Stride.Graphics;

/// <summary>
///   The <see cref="BarrierLayout"/> the command lists submitted so far left each subresource of a resource in
///   (<see langword="null"/> while unknown). Keeps a single layout while every subresource shares it, so that a
///   whole-resource record is replayed with one check.
/// </summary>
internal struct SubmittedSubresourceLayouts
{
    private int subresourceCount;
    private BarrierLayout? singleLayout;
    // Only valid while `mixed` is set; kept allocated otherwise
    private BarrierLayout?[]? perSubresource;
    private bool mixed;

    /// <summary>
    ///   Gets the layout the submitted command lists left a subresource in, or <see langword="null"/> if unknown.
    /// </summary>
    public readonly BarrierLayout? Get(uint subresource) => mixed ? perSubresource![subresource] : singleLayout;

    /// <summary>
    ///   Replays a layout change on the submitted layouts and adds to <paramref name="corrections"/> a barrier for each
    ///   subresource found in another layout than the one the change assumed.
    /// </summary>
    /// <param name="resource">The resource the change was recorded on.</param>
    /// <param name="subresource">The subresource it changes, or <see cref="uint.MaxValue"/> for the whole resource.</param>
    /// <param name="layoutBefore">The layout the command list assumed.</param>
    /// <param name="layoutAfter">The layout the command list left.</param>
    /// <param name="count">The number of subresources of the resource, at least 1; unknown layouts start again when it changes.</param>
    /// <param name="corrections">The list to add the barriers to.</param>
    public void Replay(GraphicsResource resource, uint subresource, BarrierLayout layoutBefore, BarrierLayout layoutAfter, int count, List<RecordedTransition> corrections)
    {
        if (subresourceCount != count)
        {
            this = default;
            subresourceCount = count;
        }

        if (!mixed && (subresource == uint.MaxValue || count == 1))
        {
            AddCorrection(resource, subresource, singleLayout, layoutBefore, corrections);
            singleLayout = layoutAfter;
            return;
        }

        if (subresource == uint.MaxValue)
        {
            for (int i = 0; i < perSubresource!.Length; i++)
                AddCorrection(resource, (uint) i, perSubresource[i], layoutBefore, corrections);
            singleLayout = layoutAfter;
            mixed = false;
            return;
        }

        if (!mixed)
        {
            perSubresource ??= new BarrierLayout?[count];
            Array.Fill(perSubresource, singleLayout);
            mixed = true;
        }
        AddCorrection(resource, subresource, perSubresource![subresource], layoutBefore, corrections);
        perSubresource[subresource] = layoutAfter;
    }

    private static void AddCorrection(GraphicsResource resource, uint subresource, BarrierLayout? submitted, BarrierLayout layoutBefore, List<RecordedTransition> corrections)
    {
        // Unknown before the first submission; Undefined is met by any layout, the command list discards the content
        if (submitted is { } layout && layout != layoutBefore && layoutBefore != BarrierLayout.Undefined)
            corrections.Add(new RecordedTransition(resource, subresource, layout, layoutBefore));
    }
}
