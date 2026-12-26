// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;
using Stride.Core;
using Stride.Core.Diagnostics;

namespace Stride.Graphics
{
    /// <summary>
    ///   A virtual adapter that can be used for creating GPU resources (buffers, textures, states, shaders, etc),
    ///   and to manipulate <see cref="CommandList"/>s.
    /// </summary>
    public partial class GraphicsDevice : ComponentBase
    {
        /// <summary>
        ///   Cache of Pipeline States, keyed by their descriptions.
        ///   It optimizes performance by avoiding redundant state creation.
        /// </summary>
        internal readonly Dictionary<PipelineStateDescriptionWithHash, PipelineState> CachedPipelineStates = [];
        /// <summary>
        ///   Cache of Sampler States, keyed by their descriptions.
        ///   It helps optimize performance by avoiding redundant creation of identical Sampler States.
        /// </summary>
        internal readonly Dictionary<SamplerStateDescription, SamplerState> CachedSamplerStates = [];

        private static readonly Logger Log = GlobalLogger.GetLogger(nameof(GraphicsDevice));

        /// <summary>
        ///   Gets the features supported by the Graphics Device.
        /// </summary>
        public ref readonly GraphicsDeviceFeatures Features => ref features;
        private GraphicsDeviceFeatures features;
        private GraphicsDeviceFeatures deviceFeatures;

        /// <summary>
        ///   The set of Graphics Resources currently managed by the Graphics Device.
        /// </summary>
        internal HashSet<GraphicsResourceBase> Resources = [];

        /// <summary>
        ///   The currently active Effect being used by the Graphics Device.
        /// </summary>
        internal Effect CurrentEffect;

        // A dictionary of shared data created for this Graphics Device which can be shared between multiple components.
        // For example, the shared 2x2 White Texture, or the Full-screen Triangle primitive.
        private readonly Dictionary<object, IDisposable> sharedDataPerDevice = [];
        private readonly List<IDisposable> sharedDataToDispose = [];

        /// <summary>
        ///   The default Pipeline State object used by the Graphics Device.
        /// </summary>
        internal PipelineState DefaultPipelineState;

        /// <summary>
        ///   The main Command List used by the Graphics Device.
        /// </summary>
        internal CommandList InternalMainCommandList;

        /// <summary>
        ///   A cached primitive object that can be used to draw quads (rectangles composed of two triangles).
        /// </summary>
        internal PrimitiveQuad PrimitiveQuad;  // TODO: This is not a quad, but a fullscreen triangle! Maybe this class should be renamed?

        private ColorSpace colorSpace;

        /// <summary>
        ///   The number of triangles drawn in the last frame.
        /// </summary>
        public uint FrameTriangleCount;  // TODO: Public mutable fields?
        /// <summary>
        ///   The number of draw calls made in the last frame.
        /// </summary>
        public uint FrameDrawCalls;

        private long bufferMemory;
        private long textureMemory;

        /// <summary>
        ///   Gets the amount of GPU memory currently allocated to Buffers, in bytes.
        /// </summary>
        public long BuffersMemory => Interlocked.Read(ref bufferMemory);

        /// <summary>
        ///   Gets the amount of GPU memory currently allocated to Textures, in bytes.
        /// </summary>
        public long TextureMemory => Interlocked.Read(ref textureMemory);

        /// <summary>
        ///   Gets the graphics platform (and the graphics API) the Graphics Device is using.
        /// </summary>
        public static GraphicsPlatform Platform => GraphicPlatform;

        /// <summary>
        ///   Gets a string that identifies the underlying device used by the Graphics Device to render.
        /// </summary>
        /// <remarks>
        ///   In the case of Direct3D and Vulkan, for example, this will return the name of the Graphics Adapter
        ///   (e.g. <c>"nVIDIA GeForce RTX 2080"</c>). Other platforms may return a different string.
        /// </remarks>
        public string RendererName => GetRendererName();

        /// <inheritdoc cref="RendererName"/>
        private partial string GetRendererName();

        /// <summary>
        ///   Gets what the graphics API kept about the loss of the device, for the exception that reports it.
        /// </summary>
        /// <returns>The details, or <see langword="null"/> if the API kept none.</returns>
        internal partial string GetDeviceLostDetails();


        /// <summary>
        ///   Initializes a new instance of the <see cref="GraphicsDevice"/> class.
        /// </summary>
        /// <param name="adapter">The physical Graphics Adapter for which to create a Graphics Device.</param>
        /// <param name="graphicsProfiles">
        ///   <para>
        ///     A list of the graphics profiles to try, in order of preference. This parameter cannot be <see langword="null"/>,
        ///     but if an empty array is passed, the default fallback profiles will be used.
        ///   </para>
        ///   <para>
        ///     The default fallback profiles are: <see cref="GraphicsProfile.Level_11_0"/>, <see cref="GraphicsProfile.Level_10_1"/>,
        ///     <see cref="GraphicsProfile.Level_10_0"/>, <see cref="GraphicsProfile.Level_9_3"/>, <see cref="GraphicsProfile.Level_9_2"/>, and
        ///     <see cref="GraphicsProfile.Level_9_1"/>.
        ///   </para>
        /// </param>
        /// <param name="creationFlags">
        ///   A combination of <see cref="DeviceCreationFlags"/> flags that determines how the Graphics Device will be created.
        /// </param>
        /// <param name="windowHandle">
        ///   The <see cref="WindowHandle"/> specifying the window the Graphics Device will present to,
        ///   or <see langword="null"/> if the device should not depend on a window.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="adapter"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="graphicsProfiles"/> is <see langword="null"/>.</exception>
        protected GraphicsDevice(GraphicsAdapter adapter, GraphicsProfile[] graphicsProfiles, DeviceCreationFlags creationFlags, WindowHandle windowHandle)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            ArgumentNullException.ThrowIfNull(graphicsProfiles); // TODO: Why different from Array.Empty?

            Adapter = adapter;
            creationFlags = ApplyMarkersOverride(ApplyDebugOverride(creationFlags));
            IsDebugMode = creationFlags.HasFlag(DeviceCreationFlags.Debug);

            // Default fallback
            if (graphicsProfiles.Length == 0)
                graphicsProfiles = [ GraphicsProfile.Level_11_0, GraphicsProfile.Level_10_1, GraphicsProfile.Level_10_0, GraphicsProfile.Level_9_3, GraphicsProfile.Level_9_2, GraphicsProfile.Level_9_1 ];

            // Initialize this instance
            InitializePlatformDevice(graphicsProfiles, creationFlags, windowHandle);

            // Checks the features supported by the new Graphics Device
            deviceFeatures = new GraphicsDeviceFeatures(this);
            Log.Info($"Graphics device: {Adapter?.Description ?? "unknown adapter"} ({Platform})\n  {deviceFeatures}");
            LimitFeaturesToEffectProfile();

            // Initialize the internal states of the new Graphics Device
            SamplerStates = new SamplerStateFactory(this);
#if !STRIDE_GRAPHICS_API_NULL
            TransientBuffers = new TransientBufferPool(this);
#endif

            var defaultPipelineStateDescription = new PipelineStateDescription();
            defaultPipelineStateDescription.SetDefaults();
            AdjustDefaultPipelineStateDescription(ref defaultPipelineStateDescription);
            DefaultPipelineState = PipelineState.New(this, defaultPipelineStateDescription);

            InitializePostFeatures();

            // Helpers
            PrimitiveQuad = new PrimitiveQuad(this);
        }

        /// <summary>
        ///   Applies <c>STRIDE_GRAPHICS_DEBUG</c>: <c>1</c> creates a debug device and <c>0</c> a normal one, whatever the code
        ///   asked for. A debug device validates every call, which can halve the frame rate, so the log says when it is on.
        /// </summary>
        private static DeviceCreationFlags ApplyDebugOverride(DeviceCreationFlags creationFlags)
        {
            var variable = Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_DEBUG");
            var overridden = variable switch
            {
                "1" => creationFlags | DeviceCreationFlags.Debug,
                "0" => creationFlags & ~DeviceCreationFlags.Debug,
                _ => creationFlags,
            };
            if (overridden.HasFlag(DeviceCreationFlags.Debug))
            {
                Log.Info(variable == "1"
                    ? "Creating a graphics debug device (STRIDE_GRAPHICS_DEBUG=1)"
                    : "Creating a graphics debug device, which validates every call and slows rendering (STRIDE_GRAPHICS_DEBUG=0 turns it off)");
            }
            else if (creationFlags.HasFlag(DeviceCreationFlags.Debug))
            {
                Log.Info("Creating a normal graphics device instead of the debug device asked for (STRIDE_GRAPHICS_DEBUG=0)");
            }
            return overridden;
        }

        /// <summary>
        ///   Applies <c>STRIDE_GRAPHICS_MARKERS=1</c>, which adds <see cref="DeviceCreationFlags.GpuMarkers"/> whatever the code asked for.
        /// </summary>
        private static DeviceCreationFlags ApplyMarkersOverride(DeviceCreationFlags creationFlags)
        {
            if (Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_MARKERS") == "1")
                creationFlags |= DeviceCreationFlags.GpuMarkers;

            if (creationFlags.HasFlag(DeviceCreationFlags.GpuMarkers))
                Log.Info("Creating a graphics device with GPU markers");

            return creationFlags;
        }

        /// <summary>
        ///   Initialize the platform-specific implementation of the Graphics Device.
        /// </summary>
        /// <param name="graphicsProfiles">A non-<see langword="null"/> list of the graphics profiles to try, in order of preference.</param>
        /// <param name="deviceCreationFlags">The device creation flags.</param>
        /// <param name="windowHandle">The window handle.</param>
        private unsafe partial void InitializePlatformDevice(GraphicsProfile[] graphicsProfiles, DeviceCreationFlags deviceCreationFlags, object windowHandle);

        /// <summary>
        ///   Initializes the platform-specific features of the Graphics Device once it has been fully initialized.
        /// </summary>
        private unsafe partial void InitializePostFeatures();

        /// <inheritdoc/>
        protected override void Destroy()
        {
            // Wait for all GPU work to complete before releasing resources
            WaitForGPUIdle();

#if !STRIDE_GRAPHICS_API_NULL
            // Before the Resources below: the pools destroy their own Buffers
            TransientBuffers.Dispose();
#endif
            readbackPool?.Dispose();

            SamplerStates.Dispose();
            SamplerStates = null;

            DefaultPipelineState.Dispose();

            PrimitiveQuad.Dispose();

            DisposeSharedData();

            // Notify listeners
            Disposing?.Invoke(this, EventArgs.Empty);

            // Destroy resources
            lock (Resources)
            {
                foreach (var resource in Resources)
                {
                    // Resources still alive go with the device
                    if (resource.LifetimeState != GraphicsResourceLifetimeState.Destroyed)
                    {
                        resource.OnDestroyed();
                        resource.LifetimeState = GraphicsResourceLifetimeState.Destroyed;
                    }
                }
                Resources.Clear();
            }

            // Destroy all the associated resources first (Command Lists, Pipeline States, etc)
            base.Destroy();

            DestroyPlatformDevice();

            //
            // Disposes all the shared data created by this Graphics Device.
            //
            void DisposeSharedData()
            {
                // Disposes in reverse order so that the last created data is disposed first
                for (int index = sharedDataToDispose.Count - 1; index >= 0; index--)
                    sharedDataToDispose[index].Dispose();

                sharedDataToDispose.Clear();
                sharedDataPerDevice.Clear();
            }
        }

        /// <summary>
        ///   Waits for all submitted GPU work to complete. Called before releasing resources during teardown.
        /// </summary>
        partial void WaitForGPUIdle();

        /// <summary>Blocks until all in-flight GPU work completes. Used by mobile platforms before OS suspend.</summary>
        public void WaitForGpuIdle() => WaitForGPUIdle();

        /// <summary>
        ///   Releases the platform-specific Graphics Device and all its associated resources.
        /// </summary>
        protected partial void DestroyPlatformDevice();

        /// <summary>
        ///   Adds the pipelines of an earlier run to the device's pipeline cache, as <see cref="GetPipelineCacheData"/>
        ///   returned them, so the driver does not build those pipelines again when a pipeline state is created for them
        ///   from here on. Data that is not of this device and driver (<see cref="AdapterDriverInfo.PipelineCacheUuid"/>)
        ///   in this version of it (<see cref="AdapterDriverInfo.DriverVersion"/>), or that was damaged since it was
        ///   returned, is dropped and never given to the driver.
        /// </summary>
        /// <param name="data">The data of an earlier run; <see langword="null"/> or empty for none.</param>
        /// <returns>
        ///   <see langword="true"/> if the data was merged; <see langword="false"/> if it was dropped, or on an API without
        ///   an exposed pipeline cache (Direct3D).
        /// </returns>
        /// <remarks>
        ///   Can be called from any thread at any time in the device's life: it takes the lock pipeline states are
        ///   created under. The pipelines built before the merge are in the cache already; the merge spares the ones
        ///   created after it.
        /// </remarks>
        public bool MergePipelineCache(byte[] data)
        {
            if (data is null || !PipelineCacheData.TryUnwrap(data, PipelineCacheDriverVersion, out var driverData))
                return false;

            var merged = false;
            lock (CachedPipelineStates)
                MergePipelineCachePlatform(driverData, ref merged);
            return merged;
        }

        /// <summary>
        ///   Gets the device's pipeline cache, the pipelines built so far as the driver serializes them, to keep for
        ///   <see cref="MergePipelineCache"/> in a later run. The data is opaque, and for a device with the same
        ///   <see cref="AdapterDriverInfo.PipelineCacheUuid"/> and <see cref="AdapterDriverInfo.DriverVersion"/>.
        /// </summary>
        /// <returns>The serialized pipeline cache; empty on an API without an exposed pipeline cache (Direct3D).</returns>
        /// <remarks>Can be called from any thread at any time in the device's life.</remarks>
        public byte[] GetPipelineCacheData()
        {
            byte[] driverData = null;
            lock (CachedPipelineStates)
                GetPipelineCacheDataPlatform(ref driverData);
            return driverData is { Length: > 0 } ? PipelineCacheData.Wrap(driverData, PipelineCacheDriverVersion) : [];
        }

        /// <summary>The version of the driver the device's pipeline cache data is made by, and the only one it is given back to.</summary>
        private string PipelineCacheDriverVersion => Adapter?.DriverInfo?.DriverVersion ?? string.Empty;

        /// <summary>Merges the driver's blob of an earlier run, after the envelope was checked; the platform checks the blob's own header.</summary>
        partial void MergePipelineCachePlatform(ReadOnlySpan<byte> driverData, ref bool merged);

        /// <summary>Gets the driver's blob of the device's pipeline cache; leaves <paramref name="driverData"/> <see langword="null"/> for none.</summary>
        partial void GetPipelineCacheDataPlatform(ref byte[] driverData);


        /// <summary>
        ///   Occurs while this component is disposing but before it is disposed.
        /// </summary>
        public event EventHandler<EventArgs> Disposing;

        /// <summary>
        ///   A delegate called to create shareable data.
        /// </summary>
        /// <typeparam name="T">Type of the data to create.</typeparam>
        /// <returns>A new instance of the data to share.</returns>
        /// <remarks>
        ///   Because this method is being called from a <see langword="lock"/> region, this method should not be time consuming.
        /// </remarks>
        public delegate T CreateSharedData<out T>(GraphicsDevice device) where T : class, IDisposable;

        /// <summary>
        ///   Gets the physical Graphics Adapter the Graphics Device is attached to.
        /// </summary>
        public GraphicsAdapter Adapter { get; private set; }

        /// <summary>
        ///   Gets a value indicating whether the Graphics Device is in "Debug mode".
        /// </summary>
        /// <value>
        ///   <see langword="true"/> if the Graphics Device is initialized in "Debug mode"; otherwise, <see langword="false"/>.
        /// </value>
        public bool IsDebugMode { get; private set; }

        /// <summary>
        ///   Gets a value indicating wether the Graphics Device allows for concurrent building and deferred submission
        ///   of <see cref="CommandList"/>s.
        /// </summary>
        /// <value>
        ///   <see langword="true"/> if the Graphics Device allows deferred execution; otherwise, <see langword="false"/>.
        /// </value>
        public bool IsDeferred { get; private set; }

        /// <summary>
        ///   Gets a value indicating whether the Graphics Device passes the names of profile scopes to graphics debuggers, as GPU markers.
        /// </summary>
        /// <value>
        ///   <see langword="true"/> if the Graphics Device was created with <see cref="DeviceCreationFlags.Debug"/> or
        ///   <see cref="DeviceCreationFlags.GpuMarkers"/> and can write GPU markers; otherwise, <see langword="false"/>.
        /// </value>
        public bool IsProfilingSupported { get; private set; }

        /// <summary>
        ///   Gets or sets the default color space of the Graphics Device.
        /// </summary>
        public ColorSpace ColorSpace
        {
            get => features.HasSRgb ? colorSpace : ColorSpace.Gamma;
            set => colorSpace = value;
        }

        /// <summary>
        ///   Gets or sets the current presenter used to display frames with the Graphics Device.
        /// </summary>
        public virtual GraphicsPresenter Presenter { get; set; }

        /// <summary>
        ///   Gets the factory that can be used to retrieve commonly used Sampler States.
        /// </summary>
        public SamplerStateFactory SamplerStates { get; private set; }

        /// <summary>
        ///   Gets the graphics profile the effects are compiled against, when it is set apart from the Graphics Device.
        /// </summary>
        internal GraphicsProfile? ShaderProfile
        {
            get => shaderProfile;
            set
            {
                shaderProfile = value;
                LimitFeaturesToEffectProfile();
                Log.Info($"Effects compiled for {EffectProfile}");
            }
        }
        private GraphicsProfile? shaderProfile;

        /// <summary>
        ///   Gets the graphics profile the effects are compiled against. The Graphics Device can run at a higher level.
        /// </summary>
        internal GraphicsProfile EffectProfile => shaderProfile ?? deviceFeatures.RequestedProfile;

        private void LimitFeaturesToEffectProfile()
        {
            features = deviceFeatures.LimitedTo(EffectProfile);
        }


        /// <summary>
        ///   Creates a new <see cref="GraphicsDevice"/>.
        /// </summary>
        /// <param name="creationFlags">
        ///   A combination of <see cref="DeviceCreationFlags"/> flags that determines how the Graphics Device will be created.
        /// </param>
        /// <param name="graphicsProfiles">
        ///   <para>
        ///     A list of the graphics profiles to try, in order of preference. This parameter cannot be <see langword="null"/>,
        ///     but if an empty array is passed, the default fallback profiles will be used.
        ///   </para>
        ///   <para>
        ///     The default fallback profiles are: <see cref="GraphicsProfile.Level_11_0"/>, <see cref="GraphicsProfile.Level_10_1"/>,
        ///     <see cref="GraphicsProfile.Level_10_0"/>, <see cref="GraphicsProfile.Level_9_3"/>, <see cref="GraphicsProfile.Level_9_2"/>, and
        ///     <see cref="GraphicsProfile.Level_9_1"/>.
        ///   </para>
        /// </param>
        /// <returns>The new instance of <see cref="GraphicsDevice"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="graphicsProfiles"/> is <see langword="null"/>.</exception>
        public static GraphicsDevice New(DeviceCreationFlags creationFlags = DeviceCreationFlags.None, params GraphicsProfile[] graphicsProfiles)
        {
            return New(GraphicsAdapterFactory.DefaultAdapter, creationFlags, graphicsProfiles);
        }

        /// <summary>
        ///   Creates a new <see cref="GraphicsDevice"/>.
        /// </summary>
        /// <param name="adapter">
        ///   The Graphics Adapter the new device will use, or <see langword="null"/> to use the system's default adapter.
        /// </param>
        /// <param name="creationFlags">
        ///   A combination of <see cref="DeviceCreationFlags"/> flags that determines how the Graphics Device will be created.
        /// </param>
        /// <param name="graphicsProfiles">
        ///   <para>
        ///     A list of the graphics profiles to try, in order of preference. This parameter cannot be <see langword="null"/>,
        ///     but if an empty array is passed, the default fallback profiles will be used.
        ///   </para>
        ///   <para>
        ///     The default fallback profiles are: <see cref="GraphicsProfile.Level_11_0"/>, <see cref="GraphicsProfile.Level_10_1"/>,
        ///     <see cref="GraphicsProfile.Level_10_0"/>, <see cref="GraphicsProfile.Level_9_3"/>, <see cref="GraphicsProfile.Level_9_2"/>, and
        ///     <see cref="GraphicsProfile.Level_9_1"/>.
        ///   </para>
        /// </param>
        /// <returns>The new instance of <see cref="GraphicsDevice"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="adapter"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="graphicsProfiles"/> is <see langword="null"/>.</exception>
        public static GraphicsDevice New(GraphicsAdapter adapter, DeviceCreationFlags creationFlags = DeviceCreationFlags.None, params GraphicsProfile[] graphicsProfiles)
        {
            return new GraphicsDevice(adapter ?? GraphicsAdapterFactory.DefaultAdapter, graphicsProfiles, creationFlags, windowHandle: null);
        }

        /// <summary>
        ///   Creates a new <see cref="GraphicsDevice"/>.
        /// </summary>
        /// <param name="adapter">
        ///   The Graphics Adapter the new device will use, or <see langword="null"/> to use the system's default adapter.
        /// </param>
        /// <param name="creationFlags">
        ///   A combination of <see cref="DeviceCreationFlags"/> flags that determines how the Graphics Device will be created.
        /// </param>
        /// <param name="windowHandle">
        ///   The <see cref="WindowHandle"/> specifying the window the Graphics Device will present to,
        ///   or <see langword="null"/> if the device should not depend on a window.
        /// </param>
        /// <param name="graphicsProfiles">
        ///   <para>
        ///     A list of the graphics profiles to try, in order of preference. This parameter cannot be <see langword="null"/>,
        ///     but if an empty array is passed, the default fallback profiles will be used.
        ///   </para>
        ///   <para>
        ///     The default fallback profiles are: <see cref="GraphicsProfile.Level_11_0"/>, <see cref="GraphicsProfile.Level_10_1"/>,
        ///     <see cref="GraphicsProfile.Level_10_0"/>, <see cref="GraphicsProfile.Level_9_3"/>, <see cref="GraphicsProfile.Level_9_2"/>, and
        ///     <see cref="GraphicsProfile.Level_9_1"/>.
        ///   </para>
        /// </param>
        /// <returns>The new instance of <see cref="GraphicsDevice"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="adapter"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="graphicsProfiles"/> is <see langword="null"/>.</exception>
        public static GraphicsDevice New(GraphicsAdapter adapter, DeviceCreationFlags creationFlags = DeviceCreationFlags.None, WindowHandle windowHandle = null, params GraphicsProfile[] graphicsProfiles)
        {
            return new GraphicsDevice(adapter ?? GraphicsAdapterFactory.DefaultAdapter, graphicsProfiles, creationFlags, windowHandle);
        }


        /// <summary>
        ///   Gets a shared data object for the Graphics Device context with a delegate to create the shared data if it is not present.
        /// </summary>
        /// <typeparam name="T">Type of the shared data to get or create.</typeparam>
        /// <param name="key">The key that identifies the shared data.</param>
        /// <param name="sharedDataCreator">A delegate that will be called to create the shared data.</param>
        /// <returns>
        ///   An instance of the shared data. It will be disposed by this <see cref="GraphicsDevice"/> instance.
        /// </returns>
        public T GetOrCreateSharedData<T>(object key, CreateSharedData<T> sharedDataCreator) where T : class, IDisposable
        {
            lock (sharedDataPerDevice)
            {
                if (!sharedDataPerDevice.TryGetValue(key, out IDisposable localValue))
                {
                    localValue = sharedDataCreator(this);
                    if (localValue is null)
                    {
                        return null;
                    }

                    sharedDataToDispose.Add(localValue);
                    sharedDataPerDevice.Add(key, localValue);
                }
                return (T) localValue;
            }
        }

        /// <summary>
        ///   Adds or subtracts to the texture memory amount the Graphics Device has allocated.
        /// </summary>
        /// <param name="memoryChange">The texture memory delta: positive to increase, negative to decrease.</param>
        internal void RegisterTextureMemoryUsage(long memoryChange)
        {
            Interlocked.Add(ref textureMemory, memoryChange);
        }

        /// <summary>
        ///   Adds or subtracts to the buffer memory amount the Graphics Device has allocated.
        /// </summary>
        /// <param name="memoryChange">The buffer memory delta: positive to increase, negative to decrease.</param>
        internal void RegisterBufferMemoryUsage(long memoryChange)
        {
            Interlocked.Add(ref bufferMemory, memoryChange);
        }

        /// <summary>
        ///   Makes platform-specific adjustments to the Pipeline State objects created by the Graphics Device.
        /// </summary>
        /// <param name="pipelineStateDescription">A Pipeline State description that can be modified and adjusted.</param>
        private partial void AdjustDefaultPipelineStateDescription(ref PipelineStateDescription pipelineStateDescription);

        /// <summary>
        ///   Gets where consecutive subresources of a Texture with a description lie in a Buffer they are copied to or from,
        ///   before the Texture exists: to plan the upload memory of a Texture, for example.
        /// </summary>
        /// <param name="description">The description of the whole Texture.</param>
        /// <param name="firstSubresource">The index of the first subresource: <c>arraySlice * MipLevelCount + mipLevel</c>.</param>
        /// <param name="footprints">Receives one footprint per subresource, from <paramref name="firstSubresource"/> on.</param>
        /// <param name="baseOffset">
        ///   Where the subresources start in the Buffer. The first footprint starts at the next offset the graphics API accepts
        ///   (see <see cref="GraphicsDeviceFeatures.TextureCopyPlacementAlignment"/>).
        /// </param>
        /// <param name="plane">
        ///   The plane of a depth-stencil format with a stencil, which a copy takes one at a time; <see langword="null"/> for
        ///   any other format.
        /// </param>
        /// <returns>The bytes from <paramref name="baseOffset"/> to the end of the last subresource.</returns>
        /// <remarks>
        ///   <see cref="Texture.GetCopyableFootprints"/> gives the same footprints for a Texture with that description.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The subresources are not all in the Texture.</exception>
        /// <exception cref="ArgumentException"><paramref name="plane"/> doesn't fit the format.</exception>
        /// <exception cref="NotSupportedException">The Texture is multi-sampled.</exception>
        public long GetCopyableFootprints(in TextureDescription description, int firstSubresource, Span<TextureFootprint> footprints, long baseOffset = 0, TexturePlane? plane = null)
        {
            Texture.CheckPlane(description.Format, plane);
            if (description.MultisampleCount > MultisampleCount.None)
                throw new NotSupportedException("A multi-sampled Texture can't be copied to or from a Buffer: resolve it into a Texture that is not multi-sampled first (CommandList.CopyMultisample).");
            var subresourceCount = description.MipLevelCount * description.ArraySize;
            if (firstSubresource < 0 || firstSubresource + footprints.Length > subresourceCount)
                throw new ArgumentOutOfRangeException(nameof(firstSubresource), $"The Texture has {subresourceCount} subresources.");
            ArgumentOutOfRangeException.ThrowIfNegative(baseOffset);

            if (footprints.IsEmpty)
                return 0;

            Texture.GetCopyableFootprintsImpl(this, in description, firstSubresource, footprints, baseOffset, plane);

            var last = footprints[^1];
            return last.Offset + last.Size - baseOffset;
        }

        /// <summary>
        ///   Gets where one subresource of a Texture with a description lies in a Buffer it is copied to or from, before the
        ///   Texture exists.
        /// </summary>
        /// <param name="description">The description of the whole Texture.</param>
        /// <param name="subresource">The index of the subresource: <c>arraySlice * MipLevelCount + mipLevel</c>.</param>
        /// <param name="offset">
        ///   Where the subresource starts in the Buffer, aligned up to what the graphics API accepts
        ///   (see <see cref="GraphicsDeviceFeatures.TextureCopyPlacementAlignment"/>).
        /// </param>
        /// <param name="plane">
        ///   The plane of a depth-stencil format with a stencil, which a copy takes one at a time; <see langword="null"/> for
        ///   any other format.
        /// </param>
        /// <returns>The footprint of the subresource.</returns>
        public TextureFootprint GetCopyableFootprint(in TextureDescription description, int subresource, long offset = 0, TexturePlane? plane = null)
        {
            Span<TextureFootprint> footprint = stackalloc TextureFootprint[1];
            GetCopyableFootprints(in description, subresource, footprint, offset, plane);
            return footprint[0];
        }

        /// <summary>
        ///   Gets where a box of texels of one subresource of a Texture with a description lies in a Buffer it is copied to or
        ///   from, before the Texture exists.
        /// </summary>
        /// <param name="description">The description of the whole Texture.</param>
        /// <param name="subresource">The index of the subresource: <c>arraySlice * MipLevelCount + mipLevel</c>.</param>
        /// <param name="region">
        ///   The box of texels in the subresource. For a block-compressed format, it starts on a block, and ends on a block or
        ///   at the edge of the subresource.
        /// </param>
        /// <param name="offset">
        ///   Where the box starts in the Buffer, aligned up to what the graphics API accepts
        ///   (see <see cref="GraphicsDeviceFeatures.TextureCopyPlacementAlignment"/>).
        /// </param>
        /// <param name="plane">
        ///   The plane of a depth-stencil format with a stencil, as for the other copies; <see langword="null"/> for any other
        ///   format. A depth-stencil Texture is copied whole, so a box of one has no footprint yet.
        /// </param>
        /// <returns>The footprint of the box, with its size in texels.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The subresource is not in the Texture, or the box is not all in it.</exception>
        /// <exception cref="ArgumentException">
        ///   <paramref name="plane"/> doesn't fit the format, or the box of a block-compressed Texture doesn't start and end on blocks.
        /// </exception>
        /// <exception cref="NotSupportedException">The Texture is a depth-stencil one, which is copied whole.</exception>
        public TextureFootprint GetCopyableFootprint(in TextureDescription description, int subresource, ResourceRegion region, long offset = 0, TexturePlane? plane = null)
        {
            Texture.CheckPlane(description.Format, plane);
            if (Texture.IsDepthStencilFormat(description.Format))
                throw new NotSupportedException("A depth-stencil Texture is copied whole: Direct3D 11 copies no box of one.");
            var subresourceCount = description.MipLevelCount * description.ArraySize;
            if ((uint) subresource >= (uint) subresourceCount)
                throw new ArgumentOutOfRangeException(nameof(subresource), $"The Texture has {subresourceCount} subresources.");
            CheckCopyRegion(in description, subresource % description.MipLevelCount, region);

            // The footprint of a one-mip Texture of the size of the box, in whole blocks
            var format = description.Format;
            var blockWidth = format.IsCompressed ? format.BlockWidth : 1;
            var blockHeight = format.IsCompressed ? format.BlockHeight : 1;
            var boxDescription = description with
            {
                Width = (region.Width + blockWidth - 1) / blockWidth * blockWidth,
                Height = (region.Height + blockHeight - 1) / blockHeight * blockHeight,
                Depth = region.Depth,
                ArraySize = 1,
                MipLevelCount = 1,
            };
            return GetCopyableFootprint(in boxDescription, subresource: 0, offset) with { Width = region.Width, Height = region.Height };
        }

        /// <summary>
        ///   Checks that a box of texels is all in a mip-level of a Texture, on whole blocks for a block-compressed format.
        /// </summary>
        internal static void CheckCopyRegion(in TextureDescription description, int mipLevel, ResourceRegion region)
        {
            var width = Texture.CalculateMipSize(description.Width, mipLevel);
            var height = Texture.CalculateMipSize(description.Height, mipLevel);
            var depth = Texture.CalculateMipSize(description.Depth, mipLevel);
            if (region.Left < 0 || region.Top < 0 || region.Front < 0 || region.Right > width || region.Bottom > height || region.Back > depth ||
                region.Width <= 0 || region.Height <= 0 || region.Depth <= 0)
                throw new ArgumentOutOfRangeException(nameof(region), $"The box is not all in mip-level {mipLevel} ({width} x {height} x {depth}), or it is empty.");

            var format = description.Format;
            if (format.IsCompressed &&
                (region.Left % format.BlockWidth != 0 || region.Top % format.BlockHeight != 0 ||
                 (region.Right % format.BlockWidth != 0 && region.Right != width) || (region.Bottom % format.BlockHeight != 0 && region.Bottom != height)))
                throw new ArgumentException($"A box of a {format} Texture starts on a block, and ends on a block or at the edge of the mip-level.", nameof(region));
        }

        /// <summary>
        ///   Tags a Graphics Resource as no having alive references, meaning it should be safe to dispose it
        ///   or discard its contents during the next <see cref="Buffer.Map"/> or <c>SetData</c> operation.
        /// </summary>
        /// <param name="resourceLink">
        ///   A <see cref="GraphicsResourceLink"/> object identifying the Graphics Resource along some related allocation information.
        /// </param>
        internal partial void TagResourceAsNotAlive(GraphicsResourceLink resourceLink);

        /// <summary>Maximum frames the CPU is allowed to be ahead of the GPU (bounds deferred-release queues).</summary>
        internal const int MaxFramesInFlight = 3;

        /// <summary>Maximum frames the CPU is allowed to be ahead of the uploads of the copy queues.</summary>
        internal const int MaxFramesOfUploads = 60;

        private long frameNumber;
        private volatile bool isInFrame;
        private ReadbackPool readbackPool;

        /// <summary>
        ///   Gets the number of frames <c>Begin</c> started.
        /// </summary>
        internal long FrameNumber => Interlocked.Read(ref frameNumber);

        /// <summary>
        ///   Gets a value indicating whether a frame is running, between <c>Begin</c> and <c>End</c>: a wait for the GPU then
        ///   is a stall (see <see cref="GpuStalls"/>).
        /// </summary>
        internal bool IsInFrame => isInFrame;

        /// <summary>
        ///   Gets the pool of the read-backs of <see cref="Buffer.ReadBack{T}(CommandList)"/> and <see cref="Texture.ReadBack{T}"/>.
        /// </summary>
        internal ReadbackPool Readbacks
        {
            get
            {
                if (readbackPool is { } pool)
                    return pool;
                var created = new ReadbackPool(this);
                return Interlocked.CompareExchange(ref readbackPool, created, null) ?? created;
            }
        }

        /// <summary>
        ///   Starts a frame, at the start of the <c>Begin</c> of each graphics API.
        /// </summary>
        private void BeginFrame()
        {
            Interlocked.Increment(ref frameNumber);
            isInFrame = true;
        }

        /// <summary>
        ///   Ends a frame, at the start of the <c>End</c> of each graphics API: the waits of its frame pacing are no stalls.
        /// </summary>
        private void EndFrame()
        {
            isInFrame = false;
            readbackPool?.EndFrame(FrameNumber);
        }
    }
}
