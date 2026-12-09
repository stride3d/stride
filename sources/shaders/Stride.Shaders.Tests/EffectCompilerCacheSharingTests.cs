// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;
using Stride.Graphics;
using Stride.Shaders.Compiler;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Processes that use the same database, such as Game Studio and the builds of a game, get the effects the others compiled
/// without compiling them again. Here a process is an object database, a compiler and a cache of its own on the same folder.
/// </summary>
public sealed class EffectCompilerCacheSharingTests : IDisposable
{
    private readonly string shaderName = $"CacheSharingTest{Guid.NewGuid():N}";
    private readonly DirectoryInfo sourceDir;
    private readonly FileSystemProvider sourceProvider;
    private readonly string databaseDirectory = Directory.CreateTempSubdirectory("stride-effect-cache-").FullName;
    private readonly FileSystemProvider databaseProvider;
    private readonly string databaseUrl;

    public EffectCompilerCacheSharingTests()
    {
        sourceDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"cache-src-{Guid.NewGuid():N}"));
        sourceProvider = new FileSystemProvider($"/cachesharing-src-{Guid.NewGuid():N}", AppContext.BaseDirectory);
        var mountPoint = $"/cachesharing-db-{Guid.NewGuid():N}";
        databaseProvider = new FileSystemProvider(mountPoint, databaseDirectory);
        databaseUrl = mountPoint + "/db";
        WriteShader(red: 1);
    }

    public void Dispose()
    {
        databaseProvider.Dispose();
        sourceProvider.Dispose();
        Directory.Delete(databaseDirectory, recursive: true);
        sourceDir.Delete(recursive: true);
    }

    [Fact]
    public void AnotherProcessGetsTheEffectWithoutCompiling()
    {
        ObjectId compiled;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
        {
            compiled = build.Compile(shaderName).ComputeId();
            Assert.Equal(1, build.CompileCount);
        }

        using var nextBuild = Open(EffectBytecodeCacheLoadSource.StartupCache);
        Assert.Equal(compiled, nextBuild.Compile(shaderName).ComputeId());
        Assert.Equal(0, nextBuild.CompileCount);
    }

    [Fact]
    public void EditorGetsAnEffectABuildCompiled()
    {
        ObjectId compiled;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            compiled = build.Compile(shaderName).ComputeId();

        // Game Studio, thumbnails and skyboxes compile into the dynamic cache
        using var editor = Open(EffectBytecodeCacheLoadSource.DynamicCache);
        Assert.Equal(compiled, editor.Compile(shaderName).ComputeId());
        Assert.Equal(0, editor.CompileCount);
    }

    [Fact]
    public void EditorCompileWritesNothingInTheDatabase()
    {
        using var editor = Open(EffectBytecodeCacheLoadSource.DynamicCache);
        var before = DatabaseFiles();

        editor.Compile(shaderName);

        Assert.Equal(1, editor.CompileCount);
        Assert.Equal(before, DatabaseFiles());
    }

    [Fact]
    public void EditedShaderIsCompiledOnceAndThenShared()
    {
        ObjectId first;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            first = build.Compile(shaderName).ComputeId();

        WriteShader(red: 0);

        ObjectId edited;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
        {
            edited = build.Compile(shaderName).ComputeId();
            Assert.Equal(1, build.CompileCount);
        }
        Assert.NotEqual(first, edited);

        using var nextBuild = Open(EffectBytecodeCacheLoadSource.StartupCache);
        Assert.Equal(edited, nextBuild.Compile(shaderName).ComputeId());
        Assert.Equal(0, nextBuild.CompileCount);
    }

    [Fact]
    public void ProcessAlreadyOpenGetsWhatAnotherOneCompiles()
    {
        using var editor = Open(EffectBytecodeCacheLoadSource.DynamicCache);
        using var build = Open(EffectBytecodeCacheLoadSource.StartupCache);

        var compiled = build.Compile(shaderName).ComputeId();

        Assert.Equal(compiled, editor.Compile(shaderName).ComputeId());
        Assert.Equal(0, editor.CompileCount);
    }

    [Fact]
    public void SameCacheCompilesOnce()
    {
        using var build = Open(EffectBytecodeCacheLoadSource.StartupCache);

        var compiled = build.Compile(shaderName).ComputeId();

        Assert.Equal(compiled, build.Compile(shaderName).ComputeId());
        Assert.Equal(1, build.CompileCount);
    }

    [Fact]
    public void DeletedBytecodeIsCompiledAgain()
    {
        ObjectId compiled;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            compiled = build.Compile(shaderName).ComputeId();

        // The cache clean-up deletes what no index lists and nothing used for a while
        File.Delete(StoredObjectPath(compiled));

        using var nextBuild = Open(EffectBytecodeCacheLoadSource.StartupCache);
        Assert.Equal(compiled, nextBuild.Compile(shaderName).ComputeId());
        Assert.Equal(1, nextBuild.CompileCount);
    }

    [Fact]
    public void StoredBytecodeIsNotWrittenAgain()
    {
        ObjectId compiled;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            compiled = build.Compile(shaderName).ComputeId();
        var stored = StoredObjectPath(compiled);
        var writeTime = DateTime.UtcNow - TimeSpan.FromDays(1);
        File.SetLastWriteTimeUtc(stored, writeTime);

        // A macro the shader doesn't read: another permutation, the same bytecode
        var withMacro = new ShaderMixinSource { Name = shaderName };
        withMacro.Mixins.Add(new ShaderClassSource(shaderName));
        withMacro.AddMacro("UNUSED_BY_THE_SHADER", 1);
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
        {
            Assert.Equal(compiled, build.Compile(withMacro).ComputeId());
            Assert.Equal(1, build.CompileCount);
        }

        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(stored));
        using var nextBuild = Open(EffectBytecodeCacheLoadSource.StartupCache);
        Assert.Equal(compiled, nextBuild.Compile(withMacro).ComputeId());
        Assert.Equal(0, nextBuild.CompileCount);
    }

    [Fact]
    public void RevertedShaderIsCompiledOnceToItsFirstBytecode()
    {
        ObjectId first;
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            first = build.Compile(shaderName).ComputeId();
        var stored = StoredObjectPath(first);
        var writeTime = DateTime.UtcNow - TimeSpan.FromDays(1);
        File.SetLastWriteTimeUtc(stored, writeTime);

        WriteShader(red: 0);
        using (var build = Open(EffectBytecodeCacheLoadSource.StartupCache))
            Assert.NotEqual(first, build.Compile(shaderName).ComputeId());

        // The link names the edited bytecode, outdated once the file is reverted. A build that kept the result of its
        // effect command for these inputs skips it; without that result, the effect is compiled once.
        WriteShader(red: 1);
        using var revertedBuild = Open(EffectBytecodeCacheLoadSource.StartupCache);
        Assert.Equal(first, revertedBuild.Compile(shaderName).ComputeId());
        Assert.Equal(1, revertedBuild.CompileCount);
        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(stored));
    }

    private string StoredObjectPath(ObjectId id)
    {
        var name = id.ToString();
        return Path.Combine(databaseDirectory, "db", name[..2], name[2..]);
    }

    private Process Open(EffectBytecodeCacheLoadSource currentCache) => new(databaseUrl, sourceProvider, sourceDir, currentCache);

    private void WriteShader(int red)
    {
        var shaderPath = Path.Combine(sourceDir.FullName, $"{shaderName}.sdsl");
        File.WriteAllText(shaderPath, $$"""
            shader {{shaderName}} : SpriteBase
            {
                stage override float4 Shading()
                {
                    return float4({{red}}, 0, 0, 1);
                }
            };
            """);
    }

    /// <summary>
    /// The files of the database, with their size and last write time.
    /// </summary>
    private string[] DatabaseFiles()
    {
        var root = Path.Combine(databaseDirectory, "db");
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => $"{Path.GetRelativePath(root, file)} {new FileInfo(file).Length} {File.GetLastWriteTimeUtc(file).Ticks}")
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class Process : IDisposable
    {
        private readonly ObjectDatabase database;
        private readonly CountingCompiler compiler;
        private readonly EffectCompilerCache cache;

        public Process(string databaseUrl, FileSystemProvider sourceProvider, DirectoryInfo sourceDir, EffectBytecodeCacheLoadSource currentCache)
        {
            database = new ObjectDatabase(databaseUrl, string.Empty, loadDefaultBundle: false);
            compiler = new CountingCompiler(sourceProvider);
            compiler.SourceDirectories.Add(sourceDir.Name);
            compiler.SourceDirectories.Add("assets/Stride/SDSL");
            foreach (var file in sourceDir.EnumerateFiles("*.sdsl"))
                compiler.UrlToFilePath[$"{sourceDir.Name}/{file.Name}"] = file.FullName;

            // Each process has its own index, as each command of a build has
            cache = new EffectCompilerCache(compiler, new DatabaseFileProvider(ContentIndexMap.CreateInMemory(), database)) { CurrentCache = currentCache };
        }

        public int CompileCount => compiler.CompileCount;

        public EffectBytecode Compile(string shaderName) => Compile(new ShaderClassSource(shaderName));

        public EffectBytecode Compile(ShaderSource source)
        {
            // Vulkan: it consumes SPIR-V directly, so this compiles on every platform
            var parameters = new CompilerParameters
            {
                EffectParameters = EffectCompilerParameters.Default with { Platform = GraphicsPlatform.Vulkan },
            };
            var completed = cache.Compile(source, parameters).Bytecode.WaitForResult();
            Assert.False(completed.CompilationLog.HasErrors,
                string.Join(Environment.NewLine, completed.CompilationLog.Messages.Select(m => m.Text)));
            return completed.Bytecode;
        }

        public void Dispose()
        {
            cache.Dispose();
            compiler.Dispose();
            database.Dispose();
        }
    }

    private sealed class CountingCompiler(IVirtualFileProvider fileProvider) : EffectCompiler(fileProvider)
    {
        private int compileCount;

        public int CompileCount => compileCount;

        public override TaskOrResult<EffectBytecodeCompilerResult> Compile(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters, CompilerParameters compilerParameters, ObjectId mixinObjectId)
        {
            Interlocked.Increment(ref compileCount);
            return base.Compile(mixinTree, effectParameters, compilerParameters, mixinObjectId);
        }
    }
}
