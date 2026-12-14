// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Templates.Tests;

/// <summary>
/// A temporary folder for the files of a test, removed when the test ends.
/// </summary>
public sealed class TemplateWorkspace : IDisposable
{
    /// <summary>The full path of the folder.</summary>
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"stride-templates-{Guid.NewGuid():N}");

    /// <summary>The full path of a file or folder of the workspace.</summary>
    public string FullPath(string path) => Path.GetFullPath(Path.Combine(Root, path));

    /// <summary>Writes a file of the workspace, and the folders it is in.</summary>
    public void Write(string path, string text)
    {
        var file = FullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    public void Dispose()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}
