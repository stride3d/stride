// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Stride.Core.Reflection;
using Xunit;

namespace Stride.Core.Design.Tests;

public class TestAssemblyContainer
{
    [Fact]
    public void DependencyOfDepsJsonResolvesFromFallbackPackageFolder()
    {
        // A build output whose .deps.json names a package that is only in a fallback folder of its NuGet.Config
        using var directory = new TemporaryDirectory();
        var bin = Path.Combine(directory.Path, "bin");
        Directory.CreateDirectory(bin);
        var (packagePath, dependencyName) = EmitPackageWithDependency(bin);
        var packageId = dependencyName.ToLowerInvariant();
        var fallbackFile = Path.Combine(directory.Path, "fallback", packageId, "1.0.0", "lib", "net10.0", dependencyName + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(fallbackFile)!);
        File.Move(Path.Combine(bin, dependencyName + ".dll"), fallbackFile);
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <fallbackPackageFolders>
                <add key="test" value="{Path.Combine(directory.Path, "fallback")}" />
              </fallbackPackageFolders>
            </configuration>
            """);
        File.WriteAllText(Path.ChangeExtension(packagePath, ".deps.json"), $$"""
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "Package/1.0.0": { "dependencies": { "{{dependencyName}}": "1.0.0" }, "runtime": { "{{Path.GetFileName(packagePath)}}": {} } },
                  "{{dependencyName}}/1.0.0": { "runtime": { "lib/net10.0/{{dependencyName}}.dll": {} } }
                }
              },
              "libraries": {
                "Package/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                "{{dependencyName}}/1.0.0": { "type": "package", "serviceable": true, "sha512": "", "path": "{{packageId}}/1.0.0" }
              }
            }
            """);

        var container = new AssemblyContainer();
        var package = container.LoadAssemblyFromPath(packagePath);
        Assert.NotNull(package);
        var dependency = package.GetType("PackageType")?.BaseType?.Assembly;
        Assert.NotNull(dependency);

        Assert.Equal(fallbackFile, Assert.Single(container.LoadedAssemblies, x => x.Assembly == dependency).Path);

        container.UnloadAssembly(package);
        container.UnloadAssembly(dependency);
    }

    /// <summary>
    /// Writes a package assembly whose type derives from a type of a dependency next to it.
    /// </summary>
    private static (string PackagePath, string DependencyName) EmitPackageWithDependency(string directory)
    {
        var dependencyName = "Stride.DependencyProbe" + Guid.NewGuid().ToString("N");
        var dependencyBuilder = new PersistedAssemblyBuilder(new AssemblyName(dependencyName), typeof(object).Assembly);
        dependencyBuilder.DefineDynamicModule(dependencyName).DefineType("DependencyType", TypeAttributes.Public).CreateType();
        var dependencyPath = Path.Combine(directory, dependencyName + ".dll");
        dependencyBuilder.Save(dependencyPath);

        // Only to name its type in the package: a throwaway context, never the one the container loads it in
        var image = File.ReadAllBytes(dependencyPath);
        var dependencyType = new AssemblyLoadContext(null, isCollectible: true).LoadFromStream(new MemoryStream(image)).GetType("DependencyType")!;

        var packageName = "Stride.PackageProbe" + Guid.NewGuid().ToString("N");
        var builder = new PersistedAssemblyBuilder(new AssemblyName(packageName), typeof(object).Assembly);
        var type = builder.DefineDynamicModule(packageName).DefineType("PackageType", TypeAttributes.Public, dependencyType);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        type.CreateType();
        var packagePath = Path.Combine(directory, packageName + ".dll");
        builder.Save(packagePath);
        return (packagePath, dependencyName);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Stride.AssemblyContainer." + Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a file loaded by path stays locked */ }
        }
    }
}
