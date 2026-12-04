// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.Versioning;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// The application bundle of the launcher in <c>~/Applications</c> on macOS. Its executable is the stub of the osx-arm64 tool
/// package (<c>MacAppStub/stride-app-stub.c</c>), which starts the global tool <c>stride-launcher</c> as its child.
/// </summary>
internal static class LauncherBundle
{
    /// <summary>The variable that the stub sets for the tool, to the identifier of its bundle.</summary>
    public const string Variable = "STRIDE_APP_BUNDLE";

    public const string Identifier = "com.stride3d.launcher";

    public static MacAppBundle Bundle { get; } = new(Launcher.ApplicationName, Identifier, 1,
        "Stride Launcher shows your recent projects, which are in the Documents folder by default.",
        "the .NET tool stride-launcher (in ~/.dotnet/tools)");

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Whether the stub starts <paramref name="tool"/>: it starts the global tool of the home folder, not one of <c>--tool-path</c> or <c>DOTNET_CLI_HOME</c>.</summary>
    public static bool StartsTool(ToolMode tool) => tool.ToolPathFor(Path.Combine(Home, ".dotnet", "tools")) == null;

    internal static byte[] Icns() => MacAppBundle.Icns(IconPng());

    static byte[] IconPng() => DesktopEntry.IconPng() ?? throw new InvalidDataException($"The icon of {Bundle.Name} has no PNG image.");

    /// <summary>
    /// Brings the bundle up to date for <paramref name="tool"/>, with the stub that comes with this launcher, then, when this
    /// process runs outside it, as from Terminal, starts a new instance of it with <paramref name="arguments"/>: the tool then
    /// runs under the bundle's permission, not the terminal's. Returns whether the bundle started, which leaves this process
    /// nothing to do. Otherwise, as when <c>open</c> fails without a GUI session (SSH), the tool runs on in this process.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static bool UpdateAndHandOff(ToolMode tool, IReadOnlyList<string> arguments, StrideLog log)
    {
        if (!StartsTool(tool))
        {
            log.Write($"No {Bundle.BundlePath} for {tool.CommandPath}: its stub starts only the global tool of the home folder.");
            return false;
        }
        var stub = Path.Combine(Program.GetExecutableDirectory(), MacAppBundle.StubFileName);
        if (!Bundle.Update(stub, IconPng, log.Write) || Environment.GetEnvironmentVariable(Variable) != null)
            return false;
        if (!MacBundleStart.Open(MacBundleStart.OpenArguments(Bundle.BundlePath, arguments), log.Write))
            return false;
        log.Write($"Started again in {Bundle.BundlePath}.");
        return true;
    }

    /// <summary>Deletes the bundle when it starts <paramref name="tool"/>, which is uninstalled next: <c>dotnet tool uninstall</c> runs no code of the tool.</summary>
    public static void Remove(ToolMode tool, StrideLog log)
    {
        if (StartsTool(tool))
            Bundle.Remove(log.Write);
    }
}
