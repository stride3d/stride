// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;

namespace Stride.Core.Assets.Tests.Helpers;

/// <summary>
/// Finds the files of the repository for tests that build fixture projects importing Stride's targets.
/// </summary>
public static class RepositoryFiles
{
    /// <summary>
    /// The import of Stride.BuildTasks.targets, which a fixture project puts before a targets file that declares tasks.
    /// </summary>
    /// <remarks>
    /// The SDK and Stride.Core.targets import it in a real project: without it, the UsingTask of the tested file has no assembly.
    /// </remarks>
    public static string BuildTasksImport => $"""<Import Project="{Find("sources", "core", "Stride.Core", "build", "Stride.BuildTasks.targets")}" />""";

    /// <summary>
    /// Gets the full path of a file of the repository, from the parts of its path relative to the root.
    /// </summary>
    public static string Find(params string[] relativePath)
    {
        // The test runs from its output directory inside the repository
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine([directory.FullName, .. relativePath]);
            if (File.Exists(path))
                return path;
        }
        throw new InvalidOperationException($"Could not find {Path.Combine(relativePath)} above {AppContext.BaseDirectory}.");
    }
}
