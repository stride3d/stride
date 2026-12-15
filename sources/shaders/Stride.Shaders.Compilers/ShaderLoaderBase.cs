using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Parsing;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Stride.Shaders.Compilers;

public abstract class ShaderLoaderBase : IExternalShaderLoader
{
    protected ShaderLoaderBase(IShaderCache fileCache)
    {
        FileCache = fileCache;
        Cache = new CompilationCache(this, fileCache);
        GenericCache = new(CacheName);
    }

    /// <summary>
    /// Gets the cache of the classes of the shader sources, shared by every compile.
    /// </summary>
    protected IShaderCache FileCache { get; }

    /// <summary>
    /// Gets the cache of the current compile: the classes of its effect (<see cref="EffectClasses"/>) in memory, under
    /// <see cref="EffectClasses.CacheName"/>, and the other classes in <see cref="FileCache"/>.
    /// </summary>
    public IShaderCache Cache { get; }

    public GenericShaderCache GenericCache { get; }

    /// <summary>
    /// Ensures only one thread compiles a given shader at a time. Other threads wait for the result.
    /// </summary>
    private readonly ConcurrentDictionary<(string Name, int MacrosHash), Lazy<(ShaderBuffers Buffer, ObjectId Hash)>> compilingShaders = new();

    private readonly AsyncLocal<ILogger?> compilationLog = new();
    private ILogger? defaultLog;

    private readonly AsyncLocal<EffectClasses?> compilationClasses = new();

    /// <summary>
    /// Optional logger for compilation errors. If not set, errors are thrown as exceptions.
    /// </summary>
    public ILogger? Log
    {
        get => compilationLog.Value ?? defaultLog;
        set => defaultLog = value;
    }

    /// <summary>
    /// Sets the logger of the current compilation, until the result is disposed. Compilations that run at the same time on this loader each keep their own.
    /// </summary>
    public IDisposable UseLog(ILogger log)
    {
        var previousLog = compilationLog.Value;
        compilationLog.Value = log;
        return new AnonymousDisposable(() => compilationLog.Value = previousLog);
    }

    /// <summary>
    /// Sets the classes the effect of the current compilation gives as code, until the result is disposed. Compilations that
    /// run at the same time on this loader each keep their own.
    /// </summary>
    internal IDisposable UseClasses(EffectClasses? classes)
    {
        var previousClasses = compilationClasses.Value;
        compilationClasses.Value = classes;
        return new AnonymousDisposable(() => compilationClasses.Value = previousClasses);
    }

    private bool IsEffectClass(string name) => compilationClasses.Value?.Contains(name) == true;

    private string CacheName(string name) => compilationClasses.Value is { } classes && classes.Contains(name) ? classes.CacheName(name) : name;

    public bool Exists(string name) => IsEffectClass(name) || Cache.Exists(name) || ExternalFileExists(name);

    protected abstract bool ExternalFileExists(string name);
    public abstract bool LoadExternalFileContent(string name, out string filename, out string code, out ObjectId hash);

    /// <summary>
    /// Gets the code of a class: from the effect of the current compilation, else from the shader sources.
    /// </summary>
    private bool LoadClassContent(string name, out string? filename, out string code, out ObjectId hash)
    {
        if (compilationClasses.Value is { } classes && classes.TryGet(name, out code, out hash))
        {
            filename = $"{name}.sdsl";
            return true;
        }

        var result = LoadExternalFileContent(name, out var path, out code, out hash);
        filename = path;
        return result;
    }

    public bool LoadExternalBuffer(string name, ReadOnlySpan<ShaderMacro> defines, [MaybeNullWhen(false)] out ShaderBuffers buffer, out ObjectId hash, out bool isFromCache)
    {
        isFromCache = Cache.TryLoadFromCache(name, null, defines, out buffer, out hash);
        if (isFromCache)
        {
            if (ValidateCachedHashes(buffer))
                return true;
            // A dependency changed — invalidate and recompile
            isFromCache = false;
        }

        // Coordinate parallel compilations: only one thread compiles a given (name, macros) pair.
        var macrosHash = ComputeMacrosHash(defines);
        var macrosArray = defines.ToArray();
        var key = (CacheName(name), macrosHash);

        var lazy = compilingShaders.GetOrAdd(key, _ => new Lazy<(ShaderBuffers, ObjectId)>(() =>
        {
            // Double-check cache (another thread may have finished between our check and this factory)
            if (Cache.TryLoadFromCache(name, null, macrosArray, out var buf, out var h) && ValidateCachedHashes(buf))
                return (buf, h);

            var isEffectClass = IsEffectClass(name);
            if (!isEffectClass && !ExternalFileExists(name))
                throw new InvalidOperationException($"Shader {name} could not be found");

            if (!LoadClassContent(name, out var filename, out var code, out h))
                throw new InvalidOperationException($"Shader {name} could not be loaded");

            // A class of the shader sources is cached for every compile, so it sees only the shader sources
            using (isEffectClass ? null : UseClasses(null))
            {
                if (!LoadFromCode(filename, code, h, macrosArray, out buf))
                    throw new InvalidOperationException($"Shader {name} could not be compiled");
            }

            return (buf, h);
        }, LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            var result = lazy.Value;
            buffer = result.Buffer;
            hash = result.Hash;
            isFromCache = false;
            return true;
        }
        finally
        {
            compilingShaders.TryRemove(key, out _);
        }
    }

    public bool LoadExternalBuffer(string name, string? filename, string code, ObjectId sourceHash, ReadOnlySpan<ShaderMacro> defines, [MaybeNullWhen(false)] out ShaderBuffers buffer, out ObjectId hash, out bool isFromCache)
    {
        isFromCache = Cache.TryLoadFromCache(name, null, defines, out buffer, out hash) && ValidateCachedHashes(buffer);
        if (isFromCache)
            return true;

        hash = sourceHash;
        // Don't auto-register in SDSLC — the caller (InstantiateMemberNames) registers under the cache key
        if (!LoadFromCode(filename, code, hash, defines, out buffer, registerInCache: false))
        {
            // If a logger is set, errors are already logged — just return false
            if (Log != null)
                return false;
            throw new InvalidOperationException($"Shader {name} could not be compiled");
        }

        return true;
    }

    public bool IsCachedBufferCurrent(ShaderBuffers buffer) => ValidateCachedHashes(buffer);

    /// <summary>
    /// Validates all OpSourceHashSDSL entries in a cached buffer against current file content.
    /// Returns false if any dependency has changed or can't be found anymore.
    /// </summary>
    private bool ValidateCachedHashes(ShaderBuffers buffer)
    {
        foreach (var i in buffer.Context)
        {
            if (i.Op == Specification.Op.OpSourceHashSDSL && (OpSourceHashSDSL)i is { } sourceHash)
            {
                var cachedHash = new ObjectId((uint)sourceHash.Hash1, (uint)sourceHash.Hash2, (uint)sourceHash.Hash3, (uint)sourceHash.Hash4);

                // Resolve filename from OpString
                string? filename = null;
                foreach (var s in buffer.Context)
                {
                    if (s.Op == Specification.Op.OpString && ((OpString)s).ResultId == sourceHash.File)
                    {
                        filename = ((OpString)s).Value;
                        break;
                    }
                }
                if (filename == null)
                    continue;

                // Extract shader name from filename (strip path and extension)
                var shaderName = Path.GetFileNameWithoutExtension(filename);
                if (!LoadClassContent(shaderName, out _, out _, out var currentHash) || cachedHash != currentHash)
                    return false;
            }
        }
        return true;
    }

    private static int ComputeMacrosHash(ReadOnlySpan<ShaderMacro> macros)
    {
        unchecked
        {
            int hash = 0;
            foreach (var m in macros)
                hash = hash * 397 ^ m.GetHashCode();
            return hash;
        }
    }

    protected virtual bool LoadFromCode(string? filename, string code, ObjectId hash, ReadOnlySpan<ShaderMacro> macros, out ShaderBuffers buffer, bool registerInCache = true)
    {
        var defines = new (string Name, string Definition)[macros.Length];
        for (int i = 0; i < macros.Length; ++i)
            defines[i] = (macros[i].Name, macros[i].Definition);

        var sdslc = new SDSLC
        {
            ShaderLoader = this,
        };

        // Use provided logger, or a temporary one that throws on errors
        var log = Log ?? new LoggerResult();
        buffer = default!;
        var text = Preprocess(code, filename, defines, log);
        if (text == null || !sdslc.Compile(filename, text, hash, macros, log, out buffer, new() { RegisterInCache = registerInCache, OriginalCode = code }))
        {
            if (log is LoggerResult loggerResult && loggerResult.HasErrors)
            {
                var errors = loggerResult.Messages.Where(m => m.Type >= LogMessageType.Error).ToList();
                throw log == Log ? new ShaderErrorsLoggedException(log, errors) : new InvalidOperationException(ShaderErrorsLoggedException.Format(errors));
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Keeps the classes of an effect in memory, under their <see cref="EffectClasses.CacheName"/>: their code belongs to
    /// one effect, so they never go to the shared cache.
    /// </summary>
    private sealed class CompilationCache(ShaderLoaderBase loader, IShaderCache fileCache) : IShaderCache
    {
        private readonly ShaderCache effectClasses = new();

        private (IShaderCache Cache, string Name) For(string name)
            => loader.IsEffectClass(name) ? (effectClasses, loader.CacheName(name)) : (fileCache, name);

        public void RegisterShader(string name, string? generics, ReadOnlySpan<ShaderMacro> defines, ShaderBuffers bytecode, ObjectId? hash)
        {
            var (cache, cacheName) = For(name);
            cache.RegisterShader(cacheName, generics, defines, bytecode, hash);
        }

        public bool Exists(string name)
        {
            var (cache, cacheName) = For(name);
            return cache.Exists(cacheName);
        }

        public bool TryLoadFromCache(string name, string? generics, ReadOnlySpan<ShaderMacro> defines, [MaybeNullWhen(false)] out ShaderBuffers buffer, out ObjectId hash)
        {
            var (cache, cacheName) = For(name);
            return cache.TryLoadFromCache(cacheName, generics, defines, out buffer, out hash);
        }
    }

    private static string? Preprocess(string code, string? filename, ReadOnlySpan<(string Name, string Definition)> defines, ILogger log)
    {
        try
        {
            return MonoGamePreProcessor.Run(code, filename, warning => log.Warning(warning), defines);
        }
        catch (ShaderPreprocessorException e)
        {
            log.Error(e.Message);
            return null;
        }
    }
}
