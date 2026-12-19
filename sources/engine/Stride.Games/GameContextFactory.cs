// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using Stride.Core;

namespace Stride.Games
{
    /// <summary>
    /// Given a <see cref="AppContextType"/> creates the corresponding GameContext instance based on the current executing platform.
    /// </summary>
    public static class GameContextFactory
    {
        /// <summary>
        /// Whether the Windows Forms windowing backend is available. Set the "Stride.Games.WinFormsBackendEnabled"
        /// feature switch to <c>false</c> to let trimming/AOT drop Stride.Games.GameContextWinforms and System.Windows.Forms.
        /// </summary>
        [FeatureSwitchDefinition("Stride.Games.WinFormsBackendEnabled")]
        public static bool WinFormsBackendEnabled
            => !AppContext.TryGetSwitch("Stride.Games.WinFormsBackendEnabled", out var enabled) || enabled;

        /// <summary>
        /// Whether the SDL windowing backend is available. Set the "Stride.Games.SDLBackendEnabled" feature switch
        /// to <c>false</c> to let trimming/AOT drop <see cref="GameContextSDL"/> and the SDL windowing dependency.
        /// </summary>
        [FeatureSwitchDefinition("Stride.Games.SDLBackendEnabled")]
        public static bool SDLBackendEnabled
            => !AppContext.TryGetSwitch("Stride.Games.SDLBackendEnabled", out var enabled) || enabled;

        /// <summary>
        /// Given a <paramref name="type"/> create the appropriate game Context for the current executing platform.
        /// </summary>
        /// <returns></returns>
        public static GameContext NewGameContext(AppContextType type, int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
            GameContext res = null;
            switch (type)
            {
                case AppContextType.Android:
                    res = NewGameContextAndroid();
                    break;
                case AppContextType.DesktopWinForms:
                    if (WinFormsBackendEnabled)
                        res = NewGameContextDesktop(requestedWidth, requestedHeight, isUserManagingRun);
                    break;
                case AppContextType.DesktopSDL:
                    if (SDLBackendEnabled)
                        res = NewGameContextSDL(requestedWidth, requestedHeight, isUserManagingRun);
                    break;
                case AppContextType.DesktopWPF:
                    res = NewGameContextWpf(requestedWidth, requestedHeight, isUserManagingRun);
                    break;
                case AppContextType.iOS:
                    res = NewGameContextiOS();
                    break;
                case AppContextType.Headless:
                    res = new GameContextHeadless(requestedWidth, requestedHeight);
                    break;
            }

            if (res == null)
            {
                throw new InvalidOperationException("Requested type and current platform are incompatible.");
            }

            return res;
        }

        /// <summary>
        /// Creates a game context for a WinUI 3 swap-chain panel.
        /// </summary>
        /// <param name="panel">The panel provider the game renders into.</param>
        /// <param name="requestedWidth">The requested back-buffer width, in pixels.</param>
        /// <param name="requestedHeight">The requested back-buffer height, in pixels.</param>
        /// <param name="isUserManagingRun">Whether the caller manages the game loop.</param>
        public static GameContext NewGameContextWinUI3(Stride.Graphics.ISwapChainPanelProvider panel, int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
            return new GameContextWinUI3(panel, requestedWidth, requestedHeight, isUserManagingRun);
        }

        /// <summary>
        /// Creates a game context for a native platform view.
        /// </summary>
        /// <param name="surface">The native surface provider the game renders into.</param>
        /// <param name="requestedWidth">The requested back-buffer width, in pixels.</param>
        /// <param name="requestedHeight">The requested back-buffer height, in pixels.</param>
        /// <param name="isUserManagingRun">Whether the caller manages the game loop.</param>
        public static GameContext NewGameContextNativeSurface(Stride.Graphics.INativeSurfaceProvider surface, int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
            return new GameContextNativeSurface(surface, requestedWidth, requestedHeight, isUserManagingRun);
        }

        public static GameContext NewGameContextiOS()
        {
#if STRIDE_PLATFORM_IOS
            return new GameContextiOS(null);
#else
            return null;
#endif
        }

        public static GameContext NewGameContextAndroid()
        {
#if STRIDE_PLATFORM_ANDROID
            return new GameContextAndroid(null, null);
#else
            return null;
#endif
        }

        public static GameContext NewGameContextDesktop(int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
            if (Platform.Type != PlatformType.Windows)
                return null;
#if STRIDE_UI_SDL && !STRIDE_UI_WINFORMS && !STRIDE_UI_WPF
            return new GameContextSDL(null, requestedWidth, requestedHeight, isUserManagingRun);
#elif (STRIDE_UI_WINFORMS || STRIDE_UI_WPF)
            return new GameContextWinforms(null, requestedWidth, requestedHeight, isUserManagingRun);
#else
            return null;
#endif
        }

        public static GameContext NewGameContextSDL(int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
#if STRIDE_UI_SDL
            return new GameContextSDL(null, requestedWidth, requestedHeight, isUserManagingRun);
#else
            return null;
#endif
        }

        public static GameContext NewGameContextWpf(int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        {
            // Not supported for now.
            return null;
        }
    }
}
