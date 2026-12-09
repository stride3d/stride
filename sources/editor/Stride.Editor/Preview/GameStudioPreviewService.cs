// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Stride.Core.Assets;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Compiler;
using Stride.Core.Assets.Editor.Extensions;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.BuildEngine;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Controls;
using Stride.Core.Presentation.Services;
using Stride.Assets;
using Stride.Editor.Build;
using Stride.Editor.Engine;
using Stride.Games;
using Stride.Graphics;

namespace Stride.Editor.Preview
{
    public class GameStudioPreviewService : IAssetPreviewService, IPreviewBuilder
    {
        public static bool DisablePreview = false;

        // Set when the game loop has ended (a lost device, the exit): nothing can be posted to the game anymore
        private volatile bool previewGameEnded;

        // Set by Dispose: a game the thread has not created yet never starts
        private bool previewStopped;

        // The last visibility of the preview panel, applied to the game when the thread creates it
        private bool isPreviewHidden;

        private readonly SessionViewModel session;

        private readonly AutoResetEvent initializationSignal = new AutoResetEvent(false);
        private readonly GameEngineHost host;
        private readonly IDebugPage loggerDebugPage;
        private IAssetPreview currentPreview;
        private IntPtr windowHandle;
        private EmbeddedGameForm gameForm;
        private object previewView;

        private AssetViewModel previewBuildQueue;
        private readonly SemaphoreSlim previewChangeLock = new SemaphoreSlim(1, 1);
        /// <summary>
        /// A lock used to access the <see cref="currentPreview"/>, <see cref="previewBuildQueue"/>, <see cref="previewStopped"/>,
        /// <see cref="isPreviewHidden"/> fields and the <see cref="PreviewGame"/> property safely.
        /// </summary>
        private readonly object previewLock = new object();
        private readonly Thread previewGameThread;
        private readonly Dictionary<Type, AssetPreviewFactory> assetPreviewFactories = new Dictionary<Type, AssetPreviewFactory>();

        private readonly AssetCompilerContext previewCompileContext = new AssetCompilerContext { Platform = PlatformType.Windows };
        private readonly AssetDependenciesCompiler previewCompiler = new AssetDependenciesCompiler(typeof(PreviewCompilationContext));

        private readonly GameSettingsAsset previewGameSettings;
        private readonly GameSettingsProviderService gameSettingsProvider;

        public GameStudioPreviewService(SessionViewModel session)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            this.session = session;
            Dispatcher = session.Dispatcher;
            AssetBuilderService = session.ServiceProvider.Get<GameStudioBuilderService>();
            gameSettingsProvider = session.ServiceProvider.Get<GameSettingsProviderService>();

            Logger = GlobalLogger.GetLogger("Preview");
            loggerDebugPage = EditorDebugTools.CreateLogDebugPage(Logger, "Preview");

            previewGameSettings = GameSettingsFactory.Create();
            previewGameSettings.GetOrCreate<RenderingSettings>().DefaultGraphicsProfile = GraphicsProfile.Level_11_0;
            UpdateGameSettings(gameSettingsProvider.CurrentGameSettings);
            previewCompileContext.SetGameSettingsAsset(previewGameSettings);
            previewCompileContext.CompilationContext = typeof(PreviewCompilationContext);

            previewGameThread = new Thread(SafeAction.Wrap(StrideUIThread)) { IsBackground = true, Name = "PreviewGame Thread" };
            previewGameThread.SetApartmentState(ApartmentState.STA);
            previewGameThread.Start();

            // Wait for the window handle to be generated on the proper thread
            initializationSignal.WaitOne();
            host = new GameEngineHost(windowHandle);

            session.AssetPropertiesChanged += OnAssetPropertyChanged;
            gameSettingsProvider.GameSettingsChanged += OnGameSettingsChanged;
        }

        /// <summary>
        /// Gets whether this instance of <see cref="GameStudioPreviewService"/> has been disposed.
        /// </summary>
        public bool IsDisposed { get; private set; }

        public GameStudioBuilderService AssetBuilderService { get; }

        public IDispatcherService Dispatcher { get; }

        public Logger Logger { get; }

        public PreviewGame PreviewGame { get; private set; }

        public event EventHandler<EventArgs> PreviewAssetUpdated;

        public void Dispose()
        {
            if (!IsDisposed)
            {
                // Terminate preview control thread
                previewBuildQueue = null;

                session.AssetPropertiesChanged -= OnAssetPropertyChanged;
                gameSettingsProvider.GameSettingsChanged -= OnGameSettingsChanged;

                PreviewGame previewGame;
                lock (previewLock)
                {
                    previewStopped = true;
                    previewGame = PreviewGame;
                }
                // The game may not exist yet: the thread then ends without starting it
                if (previewGame is not null && !previewGameEnded)
                {
                    if (previewGame.IsRunning)
                    {
                        previewGame.Exit();
                    }
                    else
                    {
                        // A game still starting (device, shaders) cannot exit yet: its first update does
                        previewGame.Script.AddTask(() =>
                        {
                            previewGame.Exit();
                            return Task.CompletedTask;
                        });
                    }
                }

                // Wait for the game thread to terminate
                JoinServingComCalls(previewGameThread);


                //Game = null;
                host.Dispose();
                //host = null;
                //gameForm = null;
                //windowHandle = IntPtr.Zero;
                previewCompileContext?.Dispose();

                EditorDebugTools.UnregisterDebugPage(loggerDebugPage);

                IsDisposed = true;
            }
        }

        // An STA thread ends by releasing its COM objects through the finalizer, which can call into the apartment of the
        // thread that waits for it. WaitOne serves those calls on an STA thread; Thread.Join of .NET 11 doesn't.
        private static void JoinServingComCalls(Thread thread)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            {
                thread.Join();
                return;
            }

            using var neverSet = new ManualResetEvent(false);
            while (!thread.Join(0))
                neverSet.WaitOne(10);
        }

        private void StrideUIThread()
        {
            gameForm = new EmbeddedGameForm { TopLevel = false, Visible = false };
            windowHandle = gameForm.Handle;

            initializationSignal.Set();

            var previewGame = new PreviewGame(AssetBuilderService.EffectCompiler);
            lock (previewLock)
            {
                if (previewStopped)
                {
                    previewGameEnded = true;
                    previewGame.Dispose();
                    return;
                }

                PreviewGame = previewGame;
                // The preview panel may have been hidden before the game existed
                if (isPreviewHidden)
                    PreviewGame.IsEditorHidden = true;
                // An asset selected before the game existed (the asset of the editors that open with the session) shows first
                if (previewBuildQueue != null)
                    PreviewGame.Script.AddTask(ChangePreviewAsset);
            }
            var context = new GameContextWinforms(gameForm) { InitializeDatabase = false };

            // Wait for shaders to be loaded
            AssetBuilderService.WaitForShaders();

            if (!DisablePreview)
            {
                PreviewGame.GraphicsDeviceManager.DeviceCreated += GraphicsDeviceManagerDeviceCreated;
                try
                {
                    PreviewGame.Run(context);
                }
                catch (GraphicsDeviceException ex) when (ex.Status != GraphicsDeviceStatus.Normal)
                {
                    // The loss ends the run; every device of the process went with it, so the studio restarts
                    GraphicsDeviceLoss.Report(PreviewGame, ex);
                }
                finally
                {
                    previewGameEnded = true;
                    PreviewGame.Dispose();
                }
            }
        }

        private void OnGameSettingsChanged(object sender, GameSettingsChangedEventArgs e)
        {
            UpdateGameSettings(e.GameSettings);
        }

        private void UpdateGameSettings(GameSettingsAsset currentGameSettings)
        {
            previewGameSettings.GetOrCreate<EditorSettings>().RenderingMode = currentGameSettings.GetOrCreate<EditorSettings>().RenderingMode;
            previewGameSettings.GetOrCreate<RenderingSettings>().ColorSpace = currentGameSettings.GetOrCreate<RenderingSettings>().ColorSpace;
        }

        private void OnAssetPropertyChanged(object sender, AssetChangedEventArgs e)
        {
            lock (previewLock)
            {
                var allAssets = AssetViewModel.ComputeRecursiveReferencerAssets(e.Assets);
                allAssets.AddRange(e.Assets);
                if (currentPreview != null && allAssets.Contains(currentPreview.AssetViewModel) && !previewGameEnded)
                {
                    PreviewGame.Script.AddTask(UpdatePreviewAsset);
                }
            }
        }

        private void GraphicsDeviceManagerDeviceCreated(object sender, EventArgs e)
        {
            // Transmit actual GraphicsProfile to preview and thumbnail builder context
            var graphicsProfile = PreviewGame.GraphicsDeviceManager.GraphicsDevice.Features.CurrentProfile;
            //ThumbnailService.ThumbnailBuilderContext.GetGameSettingsAsset().Get<RenderingSettings>().DefaultGraphicsProfile = graphicsProfile;
            previewCompileContext.GetGameSettingsAsset().GetOrCreate<RenderingSettings>().DefaultGraphicsProfile = graphicsProfile;
        }

        public void SetAssetToPreview(AssetViewModel asset)
        {
            lock (previewLock)
            {
                previewBuildQueue = asset;
                // The game thread has not created the game yet: it takes the asset when it does
                if (PreviewGame is null)
                    return;
            }
            if (!previewGameEnded)
                PreviewGame.Script.AddTask(ChangePreviewAsset);
        }

        public AssetCompilerResult Compile(AssetItem asset)
        {
            return previewCompiler.Prepare(previewCompileContext, asset);
        }

        public FrameworkElement GetStrideView()
        {
            return !IsDisposed ? host : null;
        }

        private async Task UpdatePreviewAsset()
        {
            if (!previewChangeLock.Wait(0))
                return;

            try
            {
                // copy currentPreview to a local variable because it might be modified in a different thread.
                IAssetPreview localPreview = currentPreview;
                if (localPreview != null)
                {
                    await localPreview.Update();
                }
                Logger.Info("Preview updated following to a a property change.");
            }
            catch (Exception e)
            {
                Logger.Error("Unable to update the preview after a property change.", e);
            }
            finally
            {
                previewChangeLock.Release();
            }
        }

        private async Task ChangePreviewAsset()
        {
            if (!previewChangeLock.Wait(0))
                return;

            AssetViewModel asset = null;
            IAssetPreview nextPreview = null;
            try
            {
                if (currentPreview != null)
                {
                    IAssetPreview previousPreview;
                    // Ensure that the current preview won't be disposed twice with a lock
                    lock (previewLock)
                    {
                        previousPreview = currentPreview;
                        currentPreview = null;
                    }
                    await previousPreview.IsInitialized();
                    await previousPreview.Dispose();
                    Logger.Info($"Unloaded previous preview of {previousPreview.AssetViewModel.Url}.");
                }

                lock (previewLock)
                {
                    if (previewBuildQueue != null)
                    {
                        asset = previewBuildQueue;
                        nextPreview = GetPreviewForAsset(previewBuildQueue);
                        previewBuildQueue = null;
                    }
                    currentPreview = nextPreview;
                }

                if (asset != null && nextPreview != null)
                {
                    previewView = await nextPreview.Initialize(asset, this);
                    if (previewView != null)
                        Logger.Info($"Initialized preview of {nextPreview.AssetViewModel.Url}.");
                }
                else
                {
                    previewView = null;
                }
            }
            catch (Exception e)
            {
                lock (previewLock)
                {
                    currentPreview = null;
                }
                previewView = null;
                Logger.Error("An exception occurred while changing the previewed asset", e);
            }
            finally
            {
                previewChangeLock.Release();
            }

            // Notify that the previewed asset has changed, so the editor view can update its visual tree.
            PreviewAssetUpdated?.Invoke(this, EventArgs.Empty);
        }

        private IAssetPreview GetPreviewForAsset(AssetViewModel asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));

            var assetType = asset.Asset.GetType();
            while (assetType != null)
            {
                AssetPreviewFactory factory;
                if (assetPreviewFactories.TryGetValue(assetType, out factory))
                {
                    var assetPreview = factory(this, PreviewGame, asset.AssetItem);
                    return assetPreview;
                }
                assetType = assetType.BaseType;
            }
            return null;
        }

        public object GetCurrentPreviewView()
        {
            return previewView;
        }

        public void RegisterAssetPreviewFactories(IReadOnlyDictionary<Type, AssetPreviewFactory> factories)
        {
            factories.ForEach(x => assetPreviewFactories.Add(x.Key, x.Value));
        }

        public void OnShowPreview()
        {
            SetPreviewHidden(false);
        }

        public void OnHidePreview()
        {
            SetPreviewHidden(true);
        }

        private void SetPreviewHidden(bool hidden)
        {
            lock (previewLock)
            {
                isPreviewHidden = hidden;
                // The game thread has not created the game yet: it applies the visibility when it does
                if (PreviewGame is not null)
                    PreviewGame.IsEditorHidden = hidden;
            }
        }
    }
}
