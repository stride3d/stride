// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Threading;

namespace Stride.Core.Assets;

/// <summary>
/// Advisory "an instance runs from this directory" marker for the launcher's uninstall check: an editor run by the
/// <c>dotnet</c> muxer (re-executed on another .NET major, or on macOS and Linux, where its package has no apphost) is a
/// dotnet process, so its main module doesn't point into the install.
/// </summary>
public static class HostInstanceMutex
{
    // On Windows, the logon session, as older editors hold it. Elsewhere .NET would scope it to the Unix session, and macOS
    // starts each app in a session of its own: the editor started through its bundle, the launcher through another.
    private static readonly NamedWaitHandleOptions AnySessionOfUser = new() { CurrentUserOnly = true, CurrentSessionOnly = false };

    public static string NameFor(string appDirectory) => (OperatingSystem.IsWindows() ? @"Local\" : "") + "Stride.Host." + DotNetHostSelector.PathHash(appDirectory);

    /// <summary>Holds the marker; keep the mutex alive for the process lifetime.</summary>
    public static Mutex Hold(string appDirectory)
        => OperatingSystem.IsWindows() ? new(false, NameFor(appDirectory)) : new(false, NameFor(appDirectory), AnySessionOfUser);

    public static bool IsHeld(string appDirectory)
    {
        try
        {
            var name = NameFor(appDirectory);
            if (!(OperatingSystem.IsWindows() ? Mutex.TryOpenExisting(name, out var mutex) : Mutex.TryOpenExisting(name, AnySessionOfUser, out mutex)))
                return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Exists but owned by a process we cannot open (an elevated editor): held.
            return true;
        }
    }
}
