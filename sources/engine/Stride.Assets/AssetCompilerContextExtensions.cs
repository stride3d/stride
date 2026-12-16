// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core;
using Stride.Graphics;

namespace Stride.Assets
{
    public static class AssetCompilerContextExtensions
    {
        private static readonly PropertyKey<GameSettingsAsset> GameSettingsAssetKey = new PropertyKey<GameSettingsAsset>("GameSettingsAsset", typeof(AssetCompilerContextExtensions));
        private static readonly PropertyKey<GraphicsPlatform> GraphicsPlatformKey = new PropertyKey<GraphicsPlatform>("GraphicsPlatform", typeof(AssetCompilerContextExtensions));

        public static GameSettingsAsset GetGameSettingsAsset(this AssetCompilerContext context)
        {
            return context.Properties.Get(GameSettingsAssetKey);
        }

        public static ColorSpace GetColorSpace(this AssetCompilerContext context)
        {
            var settings = context.GetGameSettingsAsset().GetOrCreate<RenderingSettings>();
            return settings.ColorSpace;
        }

        public static void SetGameSettingsAsset(this AssetCompilerContext context, GameSettingsAsset gameSettingsAsset)
        {
            context.Properties.Set(GameSettingsAssetKey, gameSettingsAsset);
        }

        /// <summary>
        /// Gets the graphics API the effects and textures are compiled for: the one set with <see cref="SetGraphicsPlatform"/>, else the default of the platform.
        /// </summary>
        public static GraphicsPlatform GetGraphicsPlatform(this AssetCompilerContext context, Package package)
        {
            return context.Properties.TryGet(GraphicsPlatformKey, out var graphicsPlatform)
                ? graphicsPlatform
                : context.Platform.GetDefaultGraphicsPlatform();
        }

        /// <summary>
        /// Sets the graphics API the effects and textures are compiled for.
        /// </summary>
        public static void SetGraphicsPlatform(this AssetCompilerContext context, GraphicsPlatform graphicsPlatform)
        {
            context.Properties.Set(GraphicsPlatformKey, graphicsPlatform);
        }

        public static GraphicsPlatform GetDefaultGraphicsPlatform(this PlatformType platformType)
        {
            switch (platformType)
            {
                case PlatformType.Windows:
#pragma warning disable CS0618 // PlatformType.UWP: a package can still name it
                case PlatformType.UWP:
#pragma warning restore CS0618
                    return GraphicsPlatform.Direct3D11;
                case PlatformType.Android:
                case PlatformType.iOS:
                case PlatformType.Linux:
                case PlatformType.macOS:
                    return GraphicsPlatform.Vulkan;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        // TODO: Move that as extension method?
        public static CompilationMode GetCompilationMode(this AssetCompilerContext context)
        {
            var compilationMode = CompilationMode.Debug;
            switch (context.BuildConfiguration)
            {
                case "Debug":
                    compilationMode = CompilationMode.Debug;
                    break;
                case "Release":
                    compilationMode = CompilationMode.Release;
                    break;
                case "AppStore":
                    compilationMode = CompilationMode.AppStore;
                    break;
                case "Testing":
                    compilationMode = CompilationMode.Testing;
                    break;
            }
            return compilationMode;
        }
    }
}
