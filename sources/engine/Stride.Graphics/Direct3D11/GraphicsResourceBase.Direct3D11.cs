// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics;

public abstract unsafe partial class GraphicsResourceBase
{
    private ID3D11DeviceChild* nativeDeviceChild;
    private ID3D11Resource* nativeResource;

    /// <summary>
    ///   Gets the internal Direct3D 11 Resource.
    /// </summary>
    /// <remarks>
    ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
    ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
    /// </remarks>
    protected internal ComPtr<ID3D11Resource> NativeResource => ToComPtr(nativeResource);

    /// <summary>
    ///   Gets or sets the internal <see cref="ID3D11DeviceChild"/>.
    /// </summary>
    /// <remarks>
    ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
    ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
    /// </remarks>
    protected internal ComPtr<ID3D11DeviceChild> NativeDeviceChild
    {
        get => ToComPtr(nativeDeviceChild);
        set
        {
            if (nativeDeviceChild == value.Handle)
                return;

            var previousDeviceChild = nativeDeviceChild;
            if (previousDeviceChild is not null)
                previousDeviceChild->Release();

            nativeDeviceChild = value.Handle;

            if (nativeDeviceChild is null)
                return;

            nativeDeviceChild->AddRef();

            SetDebugName();

            // The device child can be something that is not a Direct3D resource actually,
            // like a Sampler State, for example.
            nativeResource = TryGetResource();
        }
    }

    /// <summary>
    ///   Internal method to detach the internal <see cref="ID3D11DeviceChild"/> without incrementing or decrementing
    ///   the reference count.
    /// </summary>
    protected internal void UnsetNativeDeviceChild()
    {
        nativeDeviceChild = null;
        nativeResource = null;
    }

    /// <summary>
    ///   Internal method to set the internal <see cref="ID3D11DeviceChild"/> without incrementing or decrementing
    ///   the reference count.
    /// </summary>
    protected internal void SetNativeDeviceChild(ComPtr<ID3D11DeviceChild> deviceChild)
    {
        nativeDeviceChild = deviceChild.Handle;

        // The device child can be something that is not a Direct3D resource actually,
        // like a Sampler State, for example.
        nativeResource = TryGetResource();

        SetDebugName();
    }

    /// <summary>
    ///   Attempts to retrieve the Direct3D 11 resource associated with the current device child.
    /// </summary>
    /// <returns>
    ///   A <see cref="ComPtr{ID3D11Resource}"/> representing the Direct3D 11 resource if the operation is successful;
    ///   otherwise, the a <see langword="null"/> COM pointer.
    /// </returns>
    /// <remarks>
    ///   Note the returned resource (which is also the <see cref="ID3D11DeviceChild"/>) reference count
    ///   is incremented if the operation is successful.
    /// </remarks>
    private ComPtr<ID3D11Resource> TryGetResource()
    {
        // NOTE: This increments the reference count of the resource, if it is a valid one
        HResult result = nativeDeviceChild->QueryInterface(out ComPtr<ID3D11Resource> d3dResource);
        if (result.IsSuccess)
        {
            d3dResource.Release();  // Decrement the reference count as it's the same "device child" object
            return d3dResource;
        }
        return default;
    }

    /// <summary>
    ///   Sets the debug name for the Graphics Resource to <see cref="Core.ComponentBase.Name"/>
    ///   if the device writes GPU markers.
    /// </summary>
    private void SetDebugName()
    {
        if (GraphicsDevice is { IsProfilingSupported: true } && nativeDeviceChild is not null)
        {
            NativeDeviceChild.SetDebugName(Name);
        }
    }

    /// <summary>
    ///   Gets the internal Direct3D 11 device (<see cref="ID3D11Device"/>) if the resource is attached to
    ///   a <see cref="Graphics.GraphicsDevice"/>, or <see langword="null"/> if not.
    /// </summary>
    /// <remarks>
    ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
    ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
    /// </remarks>
    protected ComPtr<ID3D11Device> NativeDevice => GraphicsDevice?.NativeDevice ?? default;


    // No Direct3D-specific initialization
    private partial void Initialize() { }

    /// <summary>
    ///   Called when the <see cref="GraphicsDevice"/> has been detected to be internally destroyed,
    ///   or when the <see cref="Destroy"/> methad has been called. Raises the <see cref="Destroyed"/> event.
    /// </summary>
    /// <param name="immediately">
    ///   A value indicating whether the resource should be destroyed immediately (<see langword="true"/>),
    ///   or if it can be deferred until it's safe to do so (<see langword="false"/>).
    /// </param>
    /// <remarks>
    ///   This method releases the underlying native resources (<see cref="ID3D11Resource"/> and <see cref="ID3D11DeviceChild"/>).
    /// </remarks>
    protected internal virtual partial void OnDestroyed(bool immediately = false)
    {
        Destroyed?.Invoke(this, EventArgs.Empty);

        SafeRelease(ref nativeDeviceChild);

        // We do not Release the resource because it is the same as the "device child",
        // and we count it as just a single reference (see TryGetResource method).
        nativeResource = null;
    }

    /// <summary>
    ///   Gets the Direct3D 11 usage of a resource from how the CPU reaches its memory.
    /// </summary>
    /// <remarks>
    ///   <see cref="CpuAccess.None"/> is <see cref="Usage.Default"/>, never <see cref="Usage.Immutable"/>: a resource can be
    ///   written after its creation, with <see cref="CommandList.UpdateSubResource"/>.
    /// </remarks>
    internal static Usage GetUsageFromCpuAccess(CpuAccess cpuAccess)
    {
        return cpuAccess switch
        {
            CpuAccess.None => Usage.Default,
            CpuAccess.Write => Usage.Dynamic,
            CpuAccess.Read => Usage.Staging,

            _ => throw new ArgumentOutOfRangeException(nameof(cpuAccess))
        };
    }

    /// <summary>
    ///   Gets how the CPU reaches the memory of a resource from its Direct3D 11 usage.
    /// </summary>
    internal static CpuAccess GetCpuAccessFromUsage(Usage usage)
    {
        return usage switch
        {
            Usage.Default or Usage.Immutable => CpuAccess.None,
            Usage.Dynamic => CpuAccess.Write,
            Usage.Staging => CpuAccess.Read,

            _ => throw new ArgumentOutOfRangeException(nameof(usage))
        };
    }

    /// <summary>
    ///   Gets the CPU access flags from how the CPU reaches the memory of a resource.
    /// </summary>
    /// <param name="cpuAccess">How the CPU reaches the memory of the resource.</param>
    /// <returns>A combination of one or more <see cref="CpuAccessFlag"/> flags.</returns>
    internal static CpuAccessFlag GetCpuAccessFlagsFromCpuAccess(CpuAccess cpuAccess)
    {
        return cpuAccess switch
        {
            CpuAccess.Write => CpuAccessFlag.Write,
            CpuAccess.Read => CpuAccessFlag.Read | CpuAccessFlag.Write,

            _ => CpuAccessFlag.None
        };
    }

    /// <summary>
    ///   Swaps the Graphics Resource's internal data with another Graphics Resource.
    /// </summary>
    /// <param name="other">The other Graphics Resource.</param>
    internal virtual void SwapInternal(GraphicsResourceBase other)
    {
        var deviceChild = nativeDeviceChild;
        nativeDeviceChild = other.nativeDeviceChild;
        other.nativeDeviceChild = deviceChild;

        var resource = nativeResource;
        nativeResource = other.nativeResource;
        other.nativeResource = resource;
    }
}

#endif
