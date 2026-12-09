// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Platform;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Avalonia.Windows;

namespace Stride.GameStudio.Avalonia.Desktop;

/// <summary>
/// Game Studio runs in its macOS bundle, <see cref="MacAppBundle.GameStudio"/>, so that the Dock shows its name and macOS asks
/// for the Documents folder in its name. It writes the bundle when it is missing or older, with the stub of its package, and a
/// Game Studio started outside of it starts again inside (<see cref="MacBundleStart"/>).
/// </summary>
internal static class GameStudioBundle
{
    /// <summary>Set, Game Studio runs where it is started, as from a terminal whose output it should keep.</summary>
    public const string OptOutVariable = "STRIDE_NO_APP_BUNDLE";

    /// <summary>The MSBuild node salt of Game Studio in its bundle: fixed, so that the next Game Studio reuses the nodes.</summary>
    const string NodeSalt = "Stride.GameStudio.Bundle";

    /// <summary>What this process does with the bundle.</summary>
    public enum Use
    {
        /// <summary>Runs here, and starts its next processes itself.</summary>
        None,
        /// <summary>Runs here, inside the bundle, and starts its next processes through it.</summary>
        Inside,
        /// <summary>Starts again through the bundle, and exits.</summary>
        HandOff,
    }

    /// <summary>
    /// Brings the bundle up to date, and returns what this process does with it. Outside the bundle, Game Studio runs where it
    /// is started under a debugger, from a build folder rather than a package, or with <see cref="OptOutVariable"/>.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static Use Prepare(string appDllPath, Logger log)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(appDllPath))!;
        var inside = Environment.GetEnvironmentVariable(MacBundleStart.GameStudioVariable) != null;
        // Only this process is inside: those it starts itself, such as a Game Studio when the bundle can't be opened, are not.
        Environment.SetEnvironmentVariable(MacBundleStart.GameStudioVariable, null);
        // The salt keeps the builds of the bundle off the MSBuild nodes of a terminal or an IDE: macOS counts the Documents access
        // of a node against the app that started it. The processes it starts get the salt as they get the bundle's permission.
        if (inside)
            Environment.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", NodeSalt);
        // A package keeps it in lib/<framework>/.
        var fromPackage = Path.GetFileName(Path.GetDirectoryName(folder)) == "lib";
        if (!inside && (!fromPackage || Debugger.IsAttached || Environment.GetEnvironmentVariable(OptOutVariable) != null))
            return Use.None;

        var installed = MacBundleStart.InstalledVersion(MacAppBundle.GameStudio.BundlePath);
        var updated = MacAppBundle.GameStudio.Update(Path.Combine(folder, "stride-app-stub.bin"), IconPng, message => log.Warning(message));
        // A stub older than the requests that this Game Studio writes may not run them as written: start again in the new one.
        if (inside)
            return installed >= MacBundleStart.MinimumGameStudioVersion || !updated ? Use.Inside : Use.HandOff;
        return updated ? Use.HandOff : Use.None;
    }

    static byte[] IconPng()
    {
        // A loader of its own, not AssetLoader: Avalonia hasn't started.
        using var stream = new StandardAssetLoader().Open(new Uri("avares://Stride.GameStudio.Avalonia/Assets/GameStudio.ico"));
        return MacDockIcon.LargestPng(stream) ?? throw new InvalidDataException("The icon of Game Studio has no PNG image.");
    }
}
