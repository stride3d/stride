// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;

namespace Stride.Graphics;

/// <summary>
///   Identifies how the CPU reaches the memory of a <see cref="Buffer"/> or a <see cref="Texture"/>, which decides the kind
///   of memory the resource gets.
/// </summary>
/// <remarks>
///   Each value is one kind of memory. The graphics API picks the memory of that kind that fits the device best.
/// </remarks>
[DataContract]
public enum CpuAccess
{
    /// <summary>
    ///   The CPU doesn't reach the memory: the resource is in the memory of the GPU, the fastest for the GPU. Its content comes
    ///   from its initial data, from the GPU, or from a copy, such as <see cref="CommandList.UpdateSubResource"/>.
    /// </summary>
    None = 0,

    /// <summary>
    ///   The CPU writes the memory and never reads it: write-combined memory, which the CPU writes in order and the GPU reads,
    ///   such as upload memory, or memory of the GPU that the CPU can reach when the device has it. A read from the CPU is very
    ///   slow there.
    /// </summary>
    /// <remarks>
    ///   A <see cref="Texture"/> takes it only for <see cref="CommandList.MapSubResource"/>, a path kept for compatibility:
    ///   update a texture with <see cref="CommandList.UpdateSubResource"/> instead.
    /// </remarks>
    Write = 1,

    /// <summary>
    ///   The CPU reads the memory, and may write it: memory cached by the CPU, to read back what the GPU copied there. The GPU only
    ///   copies to and from such a resource.
    /// </summary>
    Read = 2,
}
