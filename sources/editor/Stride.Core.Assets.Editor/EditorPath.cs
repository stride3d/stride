// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;

namespace Stride.Core.Assets.Editor
{
    public static class EditorPath
    {
        public static string EditorTitle { get; set; }

        /// <summary>What this editor process runs on, e.g. ".NET 11.0.0-rc.1, Vulkan"; for windows whose title stays short.</summary>
        public static string EditorEnvironment { get; set; }

        public static string UserDataPath => AppContext.GetData("Stride.Editor.UserDataPath") as string ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ProductNameDirectory);

        public static string DefaultTempPath => Path.Combine(
            Path.GetTempPath(),
            ProductNameDirectory);

        public static string EditorConfigPath => Path.Combine(UserDataPath, "GameStudioSettings.conf");

        public static string InternalConfigPath => Path.Combine(UserDataPath, "GameStudioInternal.conf");

        private static string ProductNameDirectory => "stride";
    }
}
