// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

// Shared by source between Game Studio and the Visual Studio extension.
namespace Stride;

/// <summary>
///   Tells other processes which solution a Game Studio has open, or is opening: a named shared-memory block, named
///   after the full path of the solution, holds the ID of the Game Studio process. Windows removes it when that
///   process ends.
/// </summary>
/// <remarks>
///   The name and the content of the block are a contract with the Game Studios already released (4.4.4 and later):
///   never change them.
/// </remarks>
internal static class GameStudioSession
{
    // A Game Studio has one session: the block of this process, and its name
    private static MemoryMappedFile? announced;
    private static string? announcedName;

    /// <summary>
    ///   Announces that this process opens <paramref name="solutionPath"/>, in place of the solution it announced
    ///   before, until <see cref="Withdraw"/> or the end of the process.
    /// </summary>
    /// <returns><c>false</c> when it can't be announced, such as when another Game Studio has the solution open.</returns>
    public static bool Announce(string solutionPath)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var name = BlockName(solutionPath);
        if (name == announcedName)
            return true;

        Withdraw();
        try
        {
            var block = MemoryMappedFile.CreateNew(name, sizeof(int));
            using (var view = block.CreateViewAccessor(0, sizeof(int)))
                view.Write(0, Environment.ProcessId);
            (announced, announcedName) = (block, name);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    ///   Withdraws the solution this process announced, if any.
    /// </summary>
    public static void Withdraw()
    {
        announced?.Dispose();
        (announced, announcedName) = (null, null);
    }

    /// <summary>
    ///   Finds the Game Studio process that has <paramref name="solutionPath"/> open, or is opening it.
    /// </summary>
    /// <returns>The ID of that process, or <c>null</c> when no Game Studio announced the solution.</returns>
    public static int? FindProcessId(string solutionPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var block = MemoryMappedFile.OpenExisting(BlockName(solutionPath), MemoryMappedFileRights.Read);
            using var view = block.CreateViewAccessor(0, sizeof(int), MemoryMappedFileAccess.Read);
            return view.ReadInt32(0);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // Local\: the block is seen only in the user's logon session. The path is case-insensitive, like Windows paths.
    private static string BlockName(string solutionPath)
    {
        var path = Path.GetFullPath(solutionPath).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)), 0, 16);
        return $@"Local\Stride.GameStudio.Session.{hash}";
    }
}
