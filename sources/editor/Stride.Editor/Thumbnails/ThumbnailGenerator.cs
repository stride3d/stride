// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.BuildEngine;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Serialization.Contents;
using Stride.Assets;
using Stride.Assets.Effect;
using Stride.Assets.SpriteFont;
using Stride.Assets.SpriteFont.Compiler;
using Stride.Editor.Preview;
using Stride.Engine;
using Stride.Engine.Design;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.Font;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Fonts;
using Stride.Shaders.Compiler;

namespace Stride.Editor.Thumbnails
{
    public class ThumbnailGenerator : IDisposable
    {
        /// <summary>
        /// A constant string that can be used to identify an attribute of type <see cref="PreviewGame"/> in collections.
        /// </summary>
        public static readonly PropertyKey<ThumbnailGenerator> Key = new PropertyKey<ThumbnailGenerator>("ThumbnailGeneratorKey", typeof(ThumbnailGenerator));

        /// <summary>
        /// The list of services used for the thumbnails
        /// </summary>
        public readonly IServiceRegistry Services;

        /// <summary>
        /// The preview game system collection.
        /// </summary>
        private readonly GameSystemCollection gameSystems;

        // Build threads keep running while the session closes, so the resources are destroyed only once no command uses them.
        private readonly object useLock = new object();
        private int useCount;
        private bool isStopped;
        private bool isDisposed;
        private TaskCompletionSource idleSource;

        /// <summary>
        /// The asset manager to use when building thumbnails.
        /// </summary>
        public readonly ContentManager ContentManager;

        /// <summary>
        /// Gets the instance of graphics device dedicated to thumbnail generation.
        /// </summary>
        public GraphicsDevice GraphicsDevice { get; }

        public CommandList GraphicsCommandList { get; }

        public GraphicsContext GraphicsContext { get; set; }

        private readonly SceneSystem sceneSystem;

        public EffectSystem EffectSystem { get; }

        public IGraphicsDeviceService GraphicsDeviceService { get; private set; }

        /// <summary>
        /// An instance of sprite batch that can be used to draw text or images.
        /// </summary>
        public readonly SpriteBatch SpriteBatch;

        /// <summary>
        /// An instance of ui batch that can be used to draw text or images, including sdf fonts.
        /// </summary>
        public readonly UIBatch UIBatch;

        /// <summary>
        /// A default font that can be used when rendering previews or thumbnails
        /// </summary>
        public readonly SpriteFont DefaultFont;

        private readonly GameTime nullGameTime;

        private readonly GameFontSystem fontSystem;

        private readonly object lockObject = new object();

        private readonly HashSet<GraphicsCompositor> thumbnailGraphicsCompositors = new HashSet<GraphicsCompositor>();

        /// <summary>
        /// The main scene used to render thumbnails.
        /// </summary>
        private Scene thumbnailScene;

        public ThumbnailGenerator(EffectCompilerBase effectCompiler)
        {
            // create base services
            Services = new ServiceRegistry();
            Services.AddService(MicrothreadLocalDatabases.ProviderService);
            ContentManager = new ContentManager(Services);
            Services.AddService<IContentManager>(ContentManager);
            Services.AddService(ContentManager);

            GraphicsDevice = GraphicsDevice.New(StrideConfig.GraphicsDebugMode ? DeviceCreationFlags.Debug : DeviceCreationFlags.None);
            GraphicsContext = new GraphicsContext(GraphicsDevice);
            GraphicsCommandList = GraphicsContext.CommandList;
            Services.AddService(GraphicsContext);
            sceneSystem = new SceneSystem(Services);
            Services.AddService(sceneSystem);
            fontSystem = new GameFontSystem(Services);
            Services.AddService(fontSystem.FontSystem);
            Services.AddService<IFontFactory>(fontSystem.FontSystem);

            GraphicsDeviceService = new GraphicsDeviceServiceLocal(Services, GraphicsDevice);
            Services.AddService(GraphicsDeviceService);

            gameSystems = new GameSystemCollection(Services) { fontSystem };
            Services.AddService<IGameSystemCollection>(gameSystems);

            // initialize base services
            gameSystems.Initialize();

            // create remaining services
            EffectSystem = new EffectSystem(Services);
            Services.AddService(EffectSystem);

            gameSystems.Add(EffectSystem);
            gameSystems.Add(sceneSystem);
            EffectSystem.Initialize();

            // Mount the same database for the cache: the editor's compiler reads the shader files through a provider in front of it
            var fileProvider = effectCompiler.FileProvider;
            var database = (fileProvider as ShaderSourceFileProvider)?.Database as DatabaseFileProvider ?? fileProvider as DatabaseFileProvider;
            EffectSystem.Compiler = EffectCompilerFactory.CreateEffectCompiler(fileProvider, EffectSystem, database: database);

            // Deactivate the asynchronous effect compilation
            ((EffectCompilerCache)EffectSystem.Compiler).CompileEffectAsynchronously = false;
            
            // load game system content
            gameSystems.LoadContent();

            // create the default fonts
            var fontItem = OfflineRasterizedSpriteFontFactory.Create();
            fontItem.FontType.Size = 22;
            DefaultFont = OfflineRasterizedFontCompiler.Compile(fontSystem.FontSystem, fontItem, true);

            // create utility members
            nullGameTime = new GameTime();
            SpriteBatch = new SpriteBatch(GraphicsDevice);
            UIBatch = new UIBatch(GraphicsDevice);

            // create the pipeline
            SetUpPipeline();
        }

        private void SetUpPipeline()
        {
            // create the main preview scene.
            thumbnailScene = new Scene();

            // create and set the main scene instance
            sceneSystem.SceneInstance = new SceneInstance(Services, thumbnailScene, ExecutionMode.Thumbnail);
        }

        /// <summary>
        /// The micro-thread in charge of processing the thumbnail build requests and creating the thumbnails.
        /// </summary>
        private ResultStatus ProcessThumbnailRequests(ThumbnailBuildRequest request)
        {
            // Nothing more goes to a lost device (some drivers crash on commands to it): the studio restarts
            if (GraphicsDeviceLoss.Occurred)
                return ResultStatus.Failed;

            var status = ResultStatus.Successful;

            // Global lock so that only one rendering happens at the same time
            lock (lockObject)
            {
                try
                {
                    lock (AssetBuilderService.OutOfMicrothreadDatabaseLock)
                    {
                        MicrothreadLocalDatabases.MountCommonDatabase();

                        // set the master output
                        var renderTarget = GraphicsContext.Allocator.GetTemporaryTexture2D(request.Size.X, request.Size.Y, request.ColorSpace == ColorSpace.Linear ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
                        var depthStencil = GraphicsContext.Allocator.GetTemporaryTexture2D(request.Size.X, request.Size.Y, PixelFormat.D24_UNorm_S8_UInt, TextureFlags.DepthStencil);

                        // A thumbnail is a frame: without End() the device never releases what a frame leaves behind
                        GraphicsDevice.Begin();
                        try
                        {
                            // Fake presenter
                            // TODO GRAPHICS REFACTOR: Try to remove that
                            GraphicsDevice.Presenter = new RenderTargetGraphicsPresenter(GraphicsDevice, renderTarget, depthStencil.ViewFormat);

                            // Always clear the state of the GraphicsDevice to make sure a scene doesn't start with a wrong setup 
                            GraphicsCommandList.ClearState();

                            // Setup the color space when rendering a thumbnail
                            GraphicsDevice.ColorSpace = request.ColorSpace;

                            // render the thumbnail
                            thumbnailScene.Children.Add(request.Scene);

                            // Store the graphics compositor to use, so we can dispose it when disposing this ThumbnailGenerator
                            thumbnailGraphicsCompositors.Add(request.GraphicsCompositor);
                            sceneSystem.GraphicsCompositor = request.GraphicsCompositor;

                            // Render once to setup render processors
                            // TODO GRAPHICS REFACTOR: Should not require two rendering
                            GraphicsContext.ResourceGroupAllocator.Reset(GraphicsContext.CommandList);
                            gameSystems.Draw(nullGameTime);

                            // Draw
                            gameSystems.Update(nullGameTime);
                            GraphicsContext.ResourceGroupAllocator.Reset(GraphicsContext.CommandList);
                            gameSystems.Draw(nullGameTime);

                            if (request.UsedShaders != null)
                                CollectUsedShaders(request.GraphicsCompositor, request.UsedShaders);

                            // write the thumbnail to the file
                            using (var thumbnailImage = renderTarget.ReadBackImage(GraphicsCommandList).Wait())
                            {
                                // A lost device can read back garbage without failing: such a thumbnail must not reach the build cache
                                var deviceStatus = GraphicsDevice.GraphicsDeviceStatus;
                                if (deviceStatus != GraphicsDeviceStatus.Normal)
                                    throw GraphicsDeviceException.FromLostDevice(GraphicsDevice, deviceStatus);

                                using var outputImageStream = request.FileProvider.OpenStream(request.Url, VirtualFileMode.Create, VirtualFileAccess.Write);

                                request.PostProcessThumbnail?.Invoke(thumbnailImage);

                                ThumbnailBuildHelper.ApplyThumbnailStatus(thumbnailImage, request.DependencyBuildStatus);

                                thumbnailImage.Save(outputImageStream, ImageFileType.Png);

                                request.Logger.Info($"Thumbnail creation successful [{request.Url}] to ({thumbnailImage.Description.Width}x{thumbnailImage.Description.Height},{thumbnailImage.Description.Format})");
                            }
                        }
                        finally
                        {
                            // Cleanup the scene
                            thumbnailScene.Children.Clear();
                            sceneSystem.GraphicsCompositor = null;

                            GraphicsContext.Allocator.ReleaseReference(depthStencil);
                            GraphicsContext.Allocator.ReleaseReference(renderTarget);

                            GraphicsDevice.End();
                        }

                        MicrothreadLocalDatabases.UnmountDatabase();
                    }
                }
                // The first call to notice a lost device can throw anything, so the device status decides, not the exception type
                catch (Exception e) when (e is GraphicsDeviceException { Status: not GraphicsDeviceStatus.Normal } || GraphicsDevice.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal)
                {
                    // The thumbnail device may be the only one to see the loss (no editor open): the studio still restarts
                    status = ResultStatus.Failed;
                    request.Logger.Error("The graphics device was lost while processing thumbnail request.", e);
                    var loss = e is GraphicsDeviceException { Status: not GraphicsDeviceStatus.Normal } deviceLoss
                        ? deviceLoss
                        : GraphicsDeviceException.FromLostDevice(GraphicsDevice, GraphicsDevice.GraphicsDeviceStatus, e);
                    GraphicsDeviceLoss.Report(this, loss);
                }
                catch (Exception e)
                {
                    status = ResultStatus.Failed;
                    request.Logger.Error("An exception occurred while processing thumbnail request.", e);
                }
            }

            return status;
        }

        /// <summary>
        /// Request a thumbnail build action to the preview game.
        /// </summary>
        /// <param name="thumbnailUrl">The url of the thumbnail on the storage</param>
        /// <param name="scene">The scene to use to draw the thumbnail</param>
        /// <param name="graphicsCompositor">The graphics compositor used to render the scene</param>
        /// <param name="provider">The file provider to use when executing the build request.</param>
        /// <param name="thumbnailSize">The size of the thumbnail to create</param>
        /// <param name="colorSpace"></param>
        /// <param name="renderingMode">the rendering mode (hdr or ldr).</param>
        /// <param name="logger">The logger</param>
        /// <param name="logLevel">The dependency build status log level</param>
        /// <param name="postProcessThumbnail">The post-process code to customize thumbnail.</param>
        /// <param name="usedShaders">Receives the names of the shaders the effects of the scene were made of; <c>null</c> to skip it.</param>
        /// <returns>A task on which the user can wait for the thumbnail completion</returns>
        public ResultStatus BuildThumbnail(string thumbnailUrl, Scene scene, GraphicsCompositor graphicsCompositor, DatabaseFileProvider provider, Int2 thumbnailSize, ColorSpace colorSpace, RenderingMode renderingMode, ILogger logger, LogMessageType logLevel, PostProcessThumbnailDelegate postProcessThumbnail = null, ISet<string> usedShaders = null)
        {
            return ProcessThumbnailRequests(new ThumbnailBuildRequest(thumbnailUrl, scene, graphicsCompositor, provider, thumbnailSize, colorSpace, renderingMode, logger, logLevel) { PostProcessThumbnail = postProcessThumbnail, UsedShaders = usedShaders });
        }

        /// <summary>
        /// Finds the source file of a shader the thumbnails use, when the effects read it from a file instead of the database.
        /// </summary>
        /// <param name="shaderName">The name of the shader, as <see cref="BuildThumbnail"/> gives it.</param>
        /// <param name="filePath">The full path of its source file.</param>
        /// <returns><c>true</c> if the shader comes from a file; otherwise, <c>false</c>.</returns>
        public bool TryGetShaderSourceFile(string shaderName, out UFile filePath)
        {
            filePath = null;
            return EffectSystem.FileProvider is ShaderSourceFileProvider shaderSources && shaderSources.TryGetSourceFile(shaderName, out filePath);
        }

        /// <summary>
        /// Adds the shaders of the effects that drew the objects of the scene, in every effect permutation of each object.
        /// </summary>
        private static void CollectUsedShaders(GraphicsCompositor graphicsCompositor, ISet<string> usedShaders)
        {
            foreach (var renderFeature in graphicsCompositor.RenderSystem.RenderFeatures)
            {
                if (renderFeature is not RootEffectRenderFeature effectFeature)
                    continue;

                var slotCount = effectFeature.EffectPermutationSlotCount;
                var renderEffects = effectFeature.RenderData.GetData(effectFeature.RenderEffectKey);
                foreach (var renderObject in effectFeature.RenderObjects)
                {
                    if (renderObject.StaticObjectNode == StaticObjectNodeReference.Invalid)
                        continue;

                    for (var slot = 0; slot < slotCount; slot++)
                    {
                        var bytecode = renderEffects[renderObject.StaticObjectNode * slotCount + slot]?.Effect?.Bytecode;
                        if (bytecode?.HashSources != null)
                            usedShaders.UnionWith(bytecode.HashSources.Keys);
                    }
                }
            }
        }

        /// <summary>
        /// Marks the start of a command that uses the generator. The command must call <see cref="EndUse"/> when it is done.
        /// </summary>
        /// <returns><c>false</c> if the generator is stopped; the command must not use it then.</returns>
        public bool TryBeginUse()
        {
            lock (useLock)
            {
                if (isStopped)
                    return false;
                useCount++;
                return true;
            }
        }

        /// <summary>
        /// Marks the end of a command started with <see cref="TryBeginUse"/>.
        /// </summary>
        public void EndUse()
        {
            TaskCompletionSource idle;
            bool destroy;
            lock (useLock)
            {
                if (--useCount > 0)
                    return;
                idle = idleSource;
                destroy = isDisposed;
            }

            if (destroy)
                DestroyResources();
            idle?.TrySetResult();
        }

        /// <summary>
        /// Refuses new commands.
        /// </summary>
        /// <returns>A task that completes when no command uses the generator anymore.</returns>
        public Task StopAsync()
        {
            lock (useLock)
            {
                isStopped = true;
                if (useCount == 0)
                    return Task.CompletedTask;
                idleSource ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return idleSource.Task;
            }
        }

        /// <summary>
        /// Never blocks: if a command still runs, the resources are destroyed when it ends.
        /// </summary>
        public void Dispose()
        {
            lock (useLock)
            {
                if (isDisposed)
                    return;
                isDisposed = true;
                isStopped = true;
                if (useCount > 0)
                    return;
            }

            DestroyResources();
        }

        private void DestroyResources()
        {
            // destroy all game systems
            thumbnailGraphicsCompositors.ForEach(x => x.Dispose());
            sceneSystem.Dispose();
            fontSystem.Dispose();
            EffectSystem.Dispose();
            GraphicsDevice.Dispose();
        }

        public delegate void PostProcessThumbnailDelegate(Image image);
        
        /// <summary>
        /// Class representing a thumbnail build request. 
        /// </summary>
        private class ThumbnailBuildRequest
        {
            /// <summary>
            /// The command context of the build engine that asked for the thumbnail.
            /// </summary>
            public readonly ILogger Logger;

            /// <summary>
            /// The url to where to save the created thumbnail
            /// </summary>
            public readonly string Url;

            /// <summary>
            /// The size of the thumbnail.
            /// </summary>
            public readonly Int2 Size;

            /// <summary>
            /// The color space of the thumbnail
            /// </summary>
            public readonly ColorSpace ColorSpace;

            /// <summary>
            /// The rendering mode used for the thumbnails.
            /// </summary>
            public readonly RenderingMode RenderingMode;

            /// <summary>
            /// The build drawAction to perform
            /// </summary>
            public readonly Scene Scene;

            /// <summary>
            /// The graphics compositor used to render the thumbnail
            /// </summary>
            public readonly GraphicsCompositor GraphicsCompositor;

            /// <summary>
            /// The file provider to use for the request
            /// </summary>
            public readonly DatabaseFileProvider FileProvider;

            /// <summary>
            /// The dependent build step (to check status against)
            /// </summary>
            public readonly LogMessageType DependencyBuildStatus;

            /// <summary>
            /// Post process the thumbnail.
            /// </summary>
            public PostProcessThumbnailDelegate PostProcessThumbnail;

            /// <summary>
            /// Receives the names of the shaders the effects of the scene were made of, or <c>null</c>.
            /// </summary>
            public ISet<string> UsedShaders;

            /// <summary>
            /// Create a new thumbnail request from entity.
            /// </summary>
            /// <param name="thumbnailUrl">The Url of the thumbnail</param>
            /// <param name="scene">The scene describing the thumbnail to draw</param>
            /// <param name="provider">The provider to use for the request.</param>
            /// <param name="thumbnailSize">The desired size of the thumbnail</param>
            /// <param name="colorSpace">The color space.</param>
            /// <param name="renderingMode">the rendering mode (hdr or ldr).</param>
            /// <param name="logger">The logger</param>
            /// <param name="logLevel">The dependency build status log level</param>
            public ThumbnailBuildRequest(string thumbnailUrl, Scene scene, GraphicsCompositor graphicsCompositor, DatabaseFileProvider provider, Int2 thumbnailSize, ColorSpace colorSpace, RenderingMode renderingMode, ILogger logger, LogMessageType logLevel)
            {
                Logger = logger;
                Url = thumbnailUrl;
                Size = thumbnailSize;
                Scene = scene;
                GraphicsCompositor = graphicsCompositor;
                FileProvider = provider;
                DependencyBuildStatus = logLevel;
                ColorSpace = colorSpace;
                RenderingMode = renderingMode;
            }
        }
    }
}
