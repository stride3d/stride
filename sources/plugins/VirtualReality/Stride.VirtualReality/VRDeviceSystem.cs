// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Engine.Design;
using Stride.Games;
using Stride.Graphics;
using Stride.Input;

namespace Stride.VirtualReality
{
    /// <summary>
    /// Finds, starts and updates the VR device that a <c>ForwardRenderer</c> with VR enabled renders to.
    /// </summary>
    [GameSystem]
    public class VRDeviceSystem : GameSystemBase
    {
        private static readonly Logger Logger = GlobalLogger.GetLogger(nameof(VRDeviceSystem));
        private static bool physicalDeviceInUse;
        private VRInputSource inputSource;

        // Started before the graphics device, until a device takes it
        private OpenXRRuntime startedRuntime;

        private int? preferredRefreshRate;
        // Set by code before Initialize, which then doesn't read it from the game settings
        private bool preferredRefreshRateSet;

        public VRDeviceSystem(IServiceRegistry registry) : base(registry)
        {
            EnabledChanged += OnEnabledChanged;

            DrawOrder = -100;
            UpdateOrder = -100;
        }

        public VRApi[] PreferredApis;

        public Dictionary<VRApi, float> PreferredScalings;

        public VRDevice Device { get; private set; }

        public bool RequireMirror;

        public int MirrorWidth;

        public int MirrorHeight;

        public bool RequestPassthrough;

        public float ResolutionScale;

        /// <summary>
        /// Whether the VR runtime starts before the graphics device, or <see langword="null"/> to use
        /// <see cref="VirtualRealitySettings.Startup"/> of the game settings.
        /// </summary>
        /// <remarks>Set it before the game runs, for example from the player's own settings.</remarks>
        public VRStartup? Startup { get; set; }

        /// <summary>
        /// The display refresh rate, in Hz, to ask the headset for, or <see langword="null"/> to keep the rate of the VR runtime.
        /// </summary>
        /// <remarks>
        /// It starts as <see cref="VirtualRealitySettings.PreferredRefreshRate"/> of the game settings, unless code sets it
        /// first. The headset runs at the rate of <see cref="VRDevice.SupportedRefreshRates"/> closest to it (the higher one
        /// when two are as close), and <see cref="VRDevice.RefreshRate"/> gives the rate it runs at. Only OpenXR runtimes
        /// with <c>XR_FB_display_refresh_rate</c>, such as the Meta Quest ones, change the rate.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The rate is not positive.</exception>
        public int? PreferredRefreshRate
        {
            get => preferredRefreshRate;
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "The refresh rate must be positive");
                preferredRefreshRateSet = true;
                if (value == preferredRefreshRate)
                    return;

                preferredRefreshRate = value;
                Device?.RequestRefreshRate(value);
            }
        }

        /// <inheritdoc/>
        public override void Initialize()
        {
            base.Initialize();

            var settings = Services.GetService<IGameSettingsService>()?.Settings?.GetOrCreateConfiguration<VirtualRealitySettings>();
            if (!preferredRefreshRateSet && settings?.PreferredRefreshRate is { } settingsRate)
            {
                if (settingsRate > 0)
                    preferredRefreshRate = settingsRate;
                else
                    Logger.Warning($"The refresh rate {settingsRate} Hz of the game settings is ignored: it must be positive");
            }

            var startup = Startup ?? settings?.Startup ?? VRStartup.Off;
            if (startup == VRStartup.Off)
                return;

            if (GraphicsDevice is not null)
            {
                Logger.Warning($"VR startup {startup} is ignored: the graphics device exists already");
                return;
            }

            // Only OpenXR names the GPU of the headset before the device exists
            startedRuntime = OpenXRRuntime.StartBeforeDevice(required: startup == VRStartup.Required,
                                                            Services.GetService<IGraphicsDeviceManager>() as GraphicsDeviceManager);
        }

        private void OnEnabledChanged(object sender, EventArgs eventArgs)
        {
            if (Enabled && Device == null)
            {
                if (PreferredApis == null)
                {
                    return;
                }

                if (physicalDeviceInUse)
                {
                    Device = null;
                    goto postswitch;
                }

                foreach (var hmdApi in PreferredApis)
                {
                    try
                    {
                        Device = CreateDevice(hmdApi);
                        if (Device == null)
                            continue;

                        Device.Game = Game;
                        if (Device.CanInitialize)
                            break;
                    }
                    catch (Exception e) when (IsMissingNativeLibrary(e))
                    {
                        // The API has no native library for this process (OpenVR has none for Windows on ARM64): nothing native
                        // was created, and the next API is tried
                        Logger.Info($"The {hmdApi} VR API is not available: {e.Message}");
                        Device = null;
                        continue;
                    }

                    Device.Dispose();
                    Device = null;
                }

postswitch:

                var deviceManager = (GraphicsDeviceManager)Services.GetService<IGraphicsDeviceManager>();
                if (Device != null)
                {
                    Device.RenderFrameScaling = PreferredScalings[Device.VRApi];
                    if (PreferredRefreshRate is not null)
                        Device.RequestRefreshRate(PreferredRefreshRate);
                    Device.Enable(GraphicsDevice, deviceManager, RequireMirror, MirrorWidth, MirrorHeight);
                    physicalDeviceInUse = true;
                }
                else
                {
                    //fallback to dummy device
                    Device = new DummyDevice(Services)
                    {
                        Game = Game,
                        RenderFrameScaling = 1.0f,
                    };
                    Device.Enable(GraphicsDevice, deviceManager, RequireMirror, MirrorWidth, MirrorHeight);
                }
            }
        }

        private VRDevice CreateDevice(VRApi api) => api switch
        {
            VRApi.Dummy => new DummyDevice(Services),
#if STRIDE_GRAPHICS_API_DIRECT3D11
            VRApi.OpenVR => new OpenVRHmd(),
            VRApi.OpenXR => OpenXRHmd.New(RequestPassthrough, TakeStartedRuntime()),
#elif STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            VRApi.OpenVR => null,
            VRApi.OpenXR => OpenXRHmd.New(RequestPassthrough, TakeStartedRuntime()),
#else
            VRApi.OpenVR or VRApi.OpenXR => null,
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(api)),
        };

        // The device that takes the runtime disposes it
        private OpenXRRuntime TakeStartedRuntime()
        {
            var runtime = startedRuntime;
            startedRuntime = null;
            return runtime;
        }

        // A native library that can't be found or loaded: DllNotFoundException from P/Invoke or a preload (wrapped by the
        // static constructor that preloads it), FileNotFoundException from the loader of Silk.NET
        private static bool IsMissingNativeLibrary(Exception exception) => exception switch
        {
            DllNotFoundException or FileNotFoundException => true,
            TypeInitializationException { InnerException: { } inner } => IsMissingNativeLibrary(inner),
            _ => false,
        };

        public override void Update(GameTime gameTime)
        {
            if (Services.GetService<InputManager>() is { } input)
            {
                // InputManager.ResetSources removes every source, this one too
                inputSource ??= new VRInputSource(this);
                if (!input.Sources.Contains(inputSource))
                    input.Sources.Add(inputSource);
            }

            Device?.Update(gameTime);
        }

        public override void Draw(GameTime gameTime)
        {
            Device?.Draw(gameTime);
        }

        protected override void Destroy()
        {
            if (inputSource != null)
            {
                Services.GetService<InputManager>()?.Sources.Remove(inputSource);
                inputSource = null;
            }

            if (Device != null)
            {
                if (!(Device is DummyDevice))
                {
                    physicalDeviceInUse = false;
                }

                Device.Dispose();
                Device = null;
            }

            startedRuntime?.Dispose();
            startedRuntime = null;
        }
    }
}
