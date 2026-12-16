// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;
using Stride.Rendering;

namespace Stride.Shaders.Compiler
{
    public delegate TaskScheduler TaskSchedulerSelector(ShaderMixinSource mixinTree, EffectCompilerParameters? compilerParameters);

    /// <summary>
    /// Checks if an effect has already been compiled in its cache before deferring to a real <see cref="IEffectCompiler"/>.
    /// </summary>
    [DataSerializerGlobal(null, typeof(KeyValuePair<HashSourceCollection, EffectBytecode>))]
    public class EffectCompilerCache : EffectCompilerChain
    {
        private static readonly Logger Log = GlobalLogger.GetLogger("EffectCompilerCache");
        // Key is EffectBytecode.ComputeId() (hash of bytecode itself)
        private readonly Dictionary<ObjectId, KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>> bytecodes = new Dictionary<ObjectId, KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>>();
        private readonly HashSet<ObjectId> bytecodesByPassingStorage = new HashSet<ObjectId>();
        private const string CompiledShadersKey = "__shaders_bytecode__";
        // db/index.effects: the compiled effects every process that uses the database can find
        private const string SharedIndexName = "effects";

        // Key is effectInputHash (inputs to generate this bytecode) for both of those dictionaries
        // Used for currently compiling shaders (when CompileEffectAsynchronously is true)
        private readonly Dictionary<ObjectId, Task<EffectBytecodeCompilerResult>> compilingShaders = new Dictionary<ObjectId, Task<EffectBytecodeCompilerResult>>();
        // Used when shader is compiled (esp. when CompileEffectAsynchronously is false, but also when true during some specific race conditions)
        private readonly Dictionary<ObjectId, EffectBytecodeCompilerResult> compiledShaders = new Dictionary<ObjectId, EffectBytecodeCompilerResult>();
        // Failures already logged. A failed effect is retried every few seconds, but shader sources stay loaded until ResetCache, so until then it fails the same way.
        private readonly HashSet<string> loggedFailures = [];

        private readonly IDatabaseFileProviderService databaseProvider;
        private readonly TaskSchedulerSelector taskSchedulerSelector;

        private int effectCompileCount;

        public bool CompileEffectAsynchronously { get; set; }

        /// <summary>
        /// If we have to compile a new shader, what kind of cache are we building?
        /// </summary>
        public EffectBytecodeCacheLoadSource CurrentCache { get; set; } = EffectBytecodeCacheLoadSource.DynamicCache;

        public EffectCompilerCache(EffectCompilerBase compiler, DatabaseFileProvider database, TaskSchedulerSelector taskSchedulerSelector = null)
            : this(compiler, new DatabaseFileProviderService(database ?? throw new ArgumentNullException(nameof(database), "Using the cache requires a database.")), taskSchedulerSelector)
        {
        }

        /// <summary>
        /// Creates a cache that uses the database that <paramref name="databaseProvider"/> gives at each <see cref="Compile"/>.
        /// </summary>
        /// <param name="compiler">The compiler to use when the effect is not in the cache.</param>
        /// <param name="databaseProvider">Gives the database of the caller. An asset build has one per command, and saves its index entries when the command ends.</param>
        /// <param name="taskSchedulerSelector">Selects the scheduler of the compile tasks.</param>
        public EffectCompilerCache(EffectCompilerBase compiler, IDatabaseFileProviderService databaseProvider, TaskSchedulerSelector taskSchedulerSelector = null) : base(compiler)
        {
            CompileEffectAsynchronously = true;
            this.databaseProvider = databaseProvider ?? throw new ArgumentNullException(nameof(databaseProvider));
            this.taskSchedulerSelector = taskSchedulerSelector;
        }

        public override void ResetCache(HashSet<string> modifiedShaders)
        {
            // remove old shaders from cache
            lock (bytecodes)
            {
                base.ResetCache(modifiedShaders);
                RemoveObsoleteStoredResults(modifiedShaders);
            }

            // A compiled result is memoized per effect input hash, which doesn't change when a shader
            // file does. Left in place, the first reload would be the only one ever to take effect.
            lock (compilingShaders)
            {
                foreach (var key in compiledShaders
                    .Where(x => x.Value.Bytecode != null && IsBytecodeObsolete(x.Value.Bytecode, modifiedShaders))
                    .Select(x => x.Key).ToList())
                {
                    compiledShaders.Remove(key);
                }

                loggedFailures.Clear();
            }
        }

        public override TaskOrResult<EffectBytecodeCompilerResult> Compile(ShaderMixinSource mixin, EffectCompilerParameters effectParameters, CompilerParameters compilerParameters, ObjectId effectInputHash)
        {
            var database = databaseProvider.FileProvider;

            // Final url of the compiled bytecode
            var compiledUrl = string.Format("{0}/{1}", CompiledShadersKey, effectInputHash);

            var bytecode = new KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>(null, EffectBytecodeCacheLoadSource.JustCompiled);
            lock (bytecodes)
            {
                // ------------------------------------------------------------------------------------------------------------
                // 1) Try to load latest bytecode
                // ------------------------------------------------------------------------------------------------------------
                ObjectId bytecodeId;
                if (database.ContentIndexMap.TryGetValue(compiledUrl, out bytecodeId))
                {
                    bytecode = LoadEffectBytecode(database, bytecodeId);

                    // An asset build rewrites its index from what its commands wrote
                    if (bytecode.Key != null && CurrentCache == EffectBytecodeCacheLoadSource.StartupCache)
                        database.ContentIndexMap[compiledUrl] = bytecodeId;
                }

                // On non Windows platform, we are expecting to have the bytecode stored directly
                if (Compiler is NullEffectCompiler && bytecode.Key == null)
                {
                    var stringBuilder = new StringBuilder();
                    stringBuilder.AppendFormat("Unable to find compiled shaders [{0}] for mixin [{1}] with parameters [{2}]", compiledUrl, mixin, compilerParameters.ToStringPermutationsDetailed());
                    Log.Error(stringBuilder.ToString());
                    throw new InvalidOperationException(stringBuilder.ToString());
                }

                // ------------------------------------------------------------------------------------------------------------
                // 2) Try the index the database shares between processes, where builds write what they compiled
                // ------------------------------------------------------------------------------------------------------------
                if (bytecode.Key == null && database.ObjectDatabase.GetSharedIndex(SharedIndexName, create: false) is { } sharedIndex)
                {
                    sharedIndex.LoadNewValues();
                    if (sharedIndex.TryGetValue(compiledUrl, out var sharedBytecodeId))
                    {
                        bytecode = LoadEffectBytecode(database, sharedBytecodeId);

                        if (bytecode.Key != null)
                        {
                            // If we successfully retrieved it from cache, add it to index map so that it won't be collected and available for faster lookup
                            database.ContentIndexMap[compiledUrl] = sharedBytecodeId;
                        }
                    }
                }

                // ------------------------------------------------------------------------------------------------------------
                // 2.5) Try to load from application cache (DynamicCache entries)
                //      Uses indirection: {effectInputHash}.cache contains the output hash,
                //      then {outputHash} contains the actual bytecode (shared across inputs with same output).
                // ------------------------------------------------------------------------------------------------------------
                if (bytecode.Key == null)
                {
                    var indirectionPath = GetAppCacheIndirectionPath(mixin.Name, effectInputHash);
                    if (VirtualFileSystem.ApplicationCache.FileExists(indirectionPath))
                    {
                        try
                        {
                            // Read the output hash from the indirection file
                            ObjectId outputHash;
                            using (var indirStream = VirtualFileSystem.ApplicationCache.OpenStream(
                                indirectionPath, VirtualFileMode.Open, VirtualFileAccess.Read, VirtualFileShare.Read))
                            {
                                var outputHashBuffer = new byte[ObjectId.HashSize];
                                if (indirStream.Read(outputHashBuffer, 0, ObjectId.HashSize) != ObjectId.HashSize)
                                    throw new InvalidOperationException("Truncated cache indirection file");
                                outputHash = new ObjectId(outputHashBuffer);
                            }

                            // Already loaded or compiled: give the same object, as the effect system makes one Effect per object
                            if (bytecodes.TryGetValue(outputHash, out var loaded) && !IsBytecodeObsolete(loaded.Key))
                            {
                                bytecode = loaded;
                            }

                            // Load bytecode from the shared output file
                            var bytecodePath = GetAppCachePath(mixin.Name, outputHash);
                            if (bytecode.Key == null && VirtualFileSystem.ApplicationCache.FileExists(bytecodePath))
                            {
                                using var stream = VirtualFileSystem.ApplicationCache.OpenStream(
                                    bytecodePath, VirtualFileMode.Open, VirtualFileAccess.Read, VirtualFileShare.Read);
                                var loadedBytecode = EffectBytecode.FromStream(stream);
                                if (loadedBytecode != null && !IsBytecodeObsolete(loadedBytecode))
                                {
                                    bytecode = new KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>(
                                        loadedBytecode, EffectBytecodeCacheLoadSource.DynamicCache);
                                    bytecodes[outputHash] = bytecode;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning($"Failed to load effect bytecode from application cache: {ex.Message}");
                        }
                    }
                }
            }

            if (bytecode.Key != null)
            {
                return new EffectBytecodeCompilerResult(bytecode.Key, bytecode.Value);
            }

            // ------------------------------------------------------------------------------------------------------------
            // 3) Compile the shader
            // ------------------------------------------------------------------------------------------------------------
            lock (compilingShaders)
            {
                // Check if shader is still compiling
                Task<EffectBytecodeCompilerResult> compilingShaderTask;
                if (compilingShaders.TryGetValue(effectInputHash, out compilingShaderTask))
                {
                    return compilingShaderTask;
                }

                // Check if shader is already compiled, it can happen in two cases:
                // - CompileEffectAsynchronously == false: if multiple same shaders waiting on lock (compilingShaders)
                // - CompileEffectAsynchronously == true: race condition when shader is requested after async compilingShaders has been removed but cache was still not filled when we checked earlier
                if (compiledShaders.TryGetValue(effectInputHash, out var result))
                {
                    return result;
                }

                // Compile the mixin in a Task
                if (CompileEffectAsynchronously)
                {
                    var compilerParametersCopy = compilerParameters != null ? new CompilerParameters(compilerParameters) : null;
                    var resultTask = Task.Factory.StartNew(() => CompileBytecode(mixin, effectParameters, compilerParametersCopy, effectInputHash, database, compiledUrl), CancellationToken.None, TaskCreationOptions.None, taskSchedulerSelector != null ? taskSchedulerSelector(mixin, compilerParametersCopy.EffectParameters) : TaskScheduler.Default);

                    compilingShaders.Add(effectInputHash, resultTask);

                    return resultTask;
                }
                else
                {
                    return CompileBytecode(mixin, effectParameters, compilerParameters, effectInputHash, database, compiledUrl);
                }
            }
        }

        private EffectBytecodeCompilerResult CompileBytecode(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters, CompilerParameters compilerParameters, ObjectId effectInputHash, DatabaseFileProvider database, string compiledUrl)
        {
            // Open the database for writing
            var log = new EffectCompileLog(EffectCompileLog.EffectCompilerCacheModule);
            var effectLog = GlobalLogger.GetLogger(EffectCompileLog.EffectCompilerCacheModule);

            // Note: this compiler is expected to not be async and directly write stuff in localLogger
            var compiledShader = default(EffectBytecodeCompilerResult);
            try
            {
                compiledShader = base.Compile(mixinTree, effectParameters, compilerParameters, effectInputHash).WaitForResult();
                compiledShader.CompilationLog.CopyTo(log);
            }
            catch (Exception e)
            {
                // A compiler that throws fails the effect as one that logs its error does, so the error reaches the log
                log.Error(e.Message, e);
            }

            // If there are any errors, return immediately
            if (log.HasErrors)
            {
                bool isNewFailure;
                lock (compilingShaders)
                {
                    compilingShaders.Remove(effectInputHash);
                    isNewFailure = loggedFailures.Add(log.ToText());
                }

                if (isNewFailure)
                    ShaderBackendLog.CopyTo(log, effectLog);
                return new EffectBytecodeCompilerResult(null, log);
            }

            // Compute the bytecodeId
            var newBytecodeId = compiledShader.Bytecode.ComputeId();

            // Check if we really need to store the bytecode
            lock (bytecodes)
            {
                // Using custom serialization to store the bytecode
                var memoryStream = new MemoryStream();
                compiledShader.Bytecode.WriteTo(memoryStream);

                // Write current cache at the end (not part of the pure bytecode, but we use this as meta info)
                var writer = new BinarySerializationWriter(memoryStream);
                writer.Write(CurrentCache);

                memoryStream.Position = 0;

                if (CurrentCache == EffectBytecodeCacheLoadSource.DynamicCache)
                {
                    // Persist to ApplicationCache with content-addressed dedup:
                    //   {effectInputHash}.cache → 16-byte output hash (indirection)
                    //   {outputHash}            → EffectBytecode (shared across inputs with same output)
                    var bytecodePath = GetAppCachePath(mixinTree.Name, newBytecodeId);
                    var indirectionPath = GetAppCacheIndirectionPath(mixinTree.Name, effectInputHash);
                    try
                    {
                        var dir = Path.GetDirectoryName(bytecodePath)!;
                        if (!string.IsNullOrEmpty(dir) && !VirtualFileSystem.ApplicationCache.DirectoryExists(dir))
                            VirtualFileSystem.ApplicationCache.CreateDirectory(dir);

                        // Write bytecode (skip if already exists — another input already wrote the same output)
                        if (!VirtualFileSystem.ApplicationCache.FileExists(bytecodePath))
                        {
                            using var appStream = VirtualFileSystem.ApplicationCache.OpenStream(
                                bytecodePath, VirtualFileMode.Create, VirtualFileAccess.Write);
                            memoryStream.CopyTo(appStream);
                        }

                        // Write indirection file (always, maps this input to its output)
                        using (var indirStream = VirtualFileSystem.ApplicationCache.OpenStream(
                            indirectionPath, VirtualFileMode.Create, VirtualFileAccess.Write))
                        {
                            indirStream.Write((byte[])newBytecodeId, 0, ObjectId.HashSize);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Failed to save effect bytecode to application cache: {ex.Message}");
                    }
                }
                else
                {
                    // StartupCache: persist to DatabaseFileProvider. The id is the hash of the bytecode, so an object stored under it already holds it.
                    database.ObjectDatabase.Write(memoryStream, newBytecodeId);
                    database.ContentIndexMap[compiledUrl] = newBytecodeId;
                    database.ObjectDatabase.GetSharedIndex(SharedIndexName, create: true)[compiledUrl] = newBytecodeId;
                }

                if (bytecodes.TryGetValue(newBytecodeId, out var known))
                {
                    // Another permutation compiled to the same bytecode: give its object, so both get one Effect
                    compiledShader = new EffectBytecodeCompilerResult(known.Key, compiledShader.CompilationLog);
                }
                else
                {
                    // ToStringPermutationsDetailed ends with a line break, and the log listener adds its own
                    log.Verbose($"New effect compiled #{effectCompileCount} [{effectInputHash}] (db: {newBytecodeId})\r\n{compilerParameters?.ToStringPermutationsDetailed()}".TrimEnd());
                    Interlocked.Increment(ref effectCompileCount);

                    // Replace or add new bytecode
                    bytecodes[newBytecodeId] = new KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>(compiledShader.Bytecode, EffectBytecodeCacheLoadSource.JustCompiled);
                }
            }

            lock (compilingShaders)
            {
                compilingShaders.Remove(effectInputHash);
                compiledShaders.Add(effectInputHash, compiledShader);
            }

            ShaderBackendLog.CopyTo(log, effectLog);
            return compiledShader;
        }

        private KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource> LoadEffectBytecode(DatabaseFileProvider database, ObjectId bytecodeId)
        {
            KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource> bytecodePair;

            if (!bytecodes.TryGetValue(bytecodeId, out bytecodePair))
            {
                if (!bytecodesByPassingStorage.Contains(bytecodeId) && database.ObjectDatabase.Exists(bytecodeId))
                {
                    try
                    {
                        using var stream = database.ObjectDatabase.OpenStream(bytecodeId);
                        var bytecode = EffectBytecode.FromStream(stream);

                        // Try to read an integer that would specify what kind of cache it belongs to (if undefined because of old versions, mark it as dynamic cache)
                        var cacheSource = EffectBytecodeCacheLoadSource.DynamicCache;
                        if (stream.Position < stream.Length)
                        {
                            var binaryReader = new BinarySerializationReader(stream);
                            cacheSource = (EffectBytecodeCacheLoadSource)binaryReader.ReadInt32();
                        }
                        bytecodePair = new KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>(bytecode, cacheSource);
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // The cache clean-up of another process deleted it since: compile it again
                    }
                }
                if (bytecodePair.Key != null)
                {
                    bytecodes.Add(bytecodeId, bytecodePair);
                }
            }

            // Always check that the bytecode is in sync with hash sources on all platforms
            if (bytecodePair.Key != null && IsBytecodeObsolete(bytecodePair.Key))
            {
                bytecodes.Remove(bytecodeId);
                bytecodePair = new KeyValuePair<EffectBytecode, EffectBytecodeCacheLoadSource>(null, EffectBytecodeCacheLoadSource.JustCompiled);
            }

            return bytecodePair;
        }

        private void RemoveObsoleteStoredResults(HashSet<string> modifiedShaders)
        {
            // TODO: avoid List<ObjectId> creation?
            var keysToRemove = new List<ObjectId>();
            foreach (var bytecodePair in bytecodes)
            {
                if (IsBytecodeObsolete(bytecodePair.Value.Key, modifiedShaders))
                    keysToRemove.Add(bytecodePair.Key);
            }

            foreach (var key in keysToRemove)
            {
                bytecodes.Remove(key);
                bytecodesByPassingStorage.Add(key);
            }
        }

        private bool IsBytecodeObsolete(EffectBytecode bytecode, HashSet<string> modifiedShaders)
        {
            // Don't use linq
            foreach (KeyValuePair<string, ObjectId> x in bytecode.HashSources)
            {
                if (modifiedShaders.Contains(x.Key)) return true;
            }
            return false;
        }

        private bool IsBytecodeObsolete(EffectBytecode bytecode)
        {
            foreach (var hashSource in bytecode.HashSources)
            {
                if (GetShaderSourceHash(hashSource.Key) != hashSource.Value)
                {
                    return true;
                }
            }
            return false;
        }

        public static string GetEffectCacheDirectory(string mixinName)
            => $"effects/{SanitizeMixinName(mixinName)}";

        public static string GetAppCachePath(string mixinName, ObjectId hash)
            => $"{GetEffectCacheDirectory(mixinName)}/{hash}.sdfxbc";

        public static string GetAppCacheIndirectionPath(string mixinName, ObjectId effectInputHash)
            => $"{GetEffectCacheDirectory(mixinName)}/{effectInputHash}.cache";

        public static string SanitizeMixinName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }
}
