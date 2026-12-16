// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace Stride.Shaders.Compiler
{
    /// <summary>
    /// Records mixin trees given to an effect compiler as <see cref="ShaderCorpusEntry"/> files after the application opts in.
    /// The entry source is <c>STRIDE_SHADER_CORPUS_TAG</c>, else the <see cref="EffectCompilerBase.ShaderCorpusSource"/> of the
    /// compiler, else <see cref="Source"/>, else the entry assembly name (e.g. the game).
    /// </summary>
    public static class ShaderCorpusCapture
    {
        private static string? captureDirectory;
        private static readonly AsyncLocal<bool> NotRecording = new();
        private static readonly ConcurrentDictionary<string, string> Versions = new(StringComparer.Ordinal);
        // The entries this process wrote to the capture folder, whatever their source
        private static readonly ConcurrentDictionary<string, byte> Recorded = new(StringComparer.Ordinal);

        /// <summary>
        /// The entry source when <c>STRIDE_SHADER_CORPUS_TAG</c> and the compiler's
        /// <see cref="EffectCompilerBase.ShaderCorpusSource"/> are unset, for a process whose entry assembly doesn't name it
        /// (e.g. a test assembly run by the test host).
        /// </summary>
        public static string? Source { get; set; }

        /// <summary>
        /// Adds the version of a package with shaders to the entries recorded from now on (see
        /// <see cref="ShaderCorpusEntry.Versions"/>), so that a later version of it can upgrade them.
        /// </summary>
        /// <param name="upgrader">The name of the package upgrader, as in the <c>StrideUpgradeRecord</c> of a project.</param>
        /// <param name="version">The version of the package, or <see langword="null"/> to stop adding it.</param>
        public static void SetVersion(string upgrader, string? version)
        {
            if (version == null)
                Versions.TryRemove(upgrader, out _);
            else
                Versions[upgrader] = version;
        }

        /// <summary>Enables capture for this process when an output directory is available.</summary>
        /// <param name="outputDirectory">The output directory, or <see langword="null"/> to use <c>STRIDE_SHADER_CORPUS_CAPTURE</c>.</param>
        public static void Enable(string? outputDirectory = null)
        {
            Volatile.Write(ref captureDirectory, outputDirectory ?? Environment.GetEnvironmentVariable("STRIDE_SHADER_CORPUS_CAPTURE"));
            Recorded.Clear();
        }

        /// <summary>Stops recording new shader corpus entries in this process.</summary>
        public static void Disable()
        {
            Volatile.Write(ref captureDirectory, null);
            Recorded.Clear();
        }

        /// <summary>
        /// Runs <paramref name="compile"/> without recording. Used for the replay of an effect log by an asset build: the log
        /// holds what was compiled at some point, not what the current code compiles.
        /// </summary>
        public static T WithoutRecording<T>(Func<T> compile)
        {
            var previous = NotRecording.Value;
            NotRecording.Value = true;
            try
            {
                return compile();
            }
            finally
            {
                NotRecording.Value = previous;
            }
        }

        /// <summary>
        /// Writes <paramref name="mixinTree"/> as a corpus entry file in the capture folder. Does nothing when capture is off,
        /// inside <see cref="WithoutRecording{T}"/>, for a tree without a name, or when this permutation was already written:
        /// by this process under any source (the first source that compiles it names it), or by another under the same
        /// source. Never throws: a failed write only skips the entry.
        /// </summary>
        /// <param name="mixinTree">The mixin tree given to the effect compiler, before the platform macros are added.</param>
        /// <param name="effectParameters">The parameters of the compile; their profile is part of the entry.</param>
        public static void Record(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters)
        {
            Record(mixinTree, effectParameters, null);
        }

        /// <inheritdoc cref="Record(ShaderMixinSource, EffectCompilerParameters)"/>
        /// <param name="mixinTree">The mixin tree given to the effect compiler, before the platform macros are added.</param>
        /// <param name="effectParameters">The parameters of the compile; their profile is part of the entry.</param>
        /// <param name="inMemorySource">Gets the code of a shader class the compiler holds in memory, or <see langword="null"/>
        /// for a class of a file. The entry keeps the code of such classes that the tree mixes, and of such classes their
        /// code names, so that it compiles without the application.</param>
        public static void Record(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters, Func<string, string?>? inMemorySource)
        {
            Record(mixinTree, effectParameters, inMemorySource, null);
        }

        internal static void Record(ShaderMixinSource mixinTree, EffectCompilerParameters effectParameters, Func<string, string?>? inMemorySource, string? compilerSource)
        {
            var outputDirectory = Volatile.Read(ref captureDirectory);
            if (string.IsNullOrEmpty(outputDirectory) || NotRecording.Value || string.IsNullOrEmpty(mixinTree.Name))
                return;

            try
            {
                // The entry assembly names tools run by the dotnet host (e.g. the asset compiler), which all share one process name
                var tag = Environment.GetEnvironmentVariable("STRIDE_SHADER_CORPUS_TAG")
                    ?? compilerSource
                    ?? Source
                    ?? Assembly.GetEntryAssembly()?.GetName().Name
                    ?? Process.GetCurrentProcess().ProcessName;
                var entry = new ShaderCorpusEntry(mixinTree.Name, effectParameters.Profile, mixinTree, inMemorySource != null ? InMemoryClasses(mixinTree, inMemorySource) : null);
                // One file per permutation in a process, whatever compiler compiles it again
                if (!Recorded.TryAdd(entry.Id, 0))
                    return;
                entry.Sources.Add(tag);
                foreach (var (upgrader, version) in Versions)
                    entry.Versions[upgrader] = version;

                // One file per permutation and tag: two processes never write the same file, and merging the folder gives
                // each permutation every source that compiled it, whatever the order
                Directory.CreateDirectory(outputDirectory);
                var safeTag = string.Concat(Array.ConvertAll(tag.ToCharArray(), c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
                var path = Path.Combine(outputDirectory, $"{entry.Id}.{safeTag}.json");
                if (File.Exists(path))
                    return;

                // Write then move, so a reader (or another compiler thread) never sees a partial file
                var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tempPath, ShaderCorpusEntry.ToJson([entry]));
                try
                {
                    File.Move(tempPath, path);
                }
                catch (IOException)
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception e)
            {
                // Capture is a debug aid, it must never fail a compile
                Debug.WriteLine($"Shader corpus capture failed for {mixinTree.Name}: {e.Message}");
            }
        }

        // The classes of the tree held in memory, and those their code names (inheritance, compositions, static calls...):
        // every identifier of their code is looked up, as a name that is not a class only costs a lookup
        private static SortedDictionary<string, string> InMemoryClasses(ShaderMixinSource mixinTree, Func<string, string?> inMemorySource)
        {
            var classes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            AddSource(mixinTree);
            while (pending.TryPop(out var name))
            {
                if (inMemorySource(name) is not { } code)
                    continue;
                classes.Add(name, code);
                AddIdentifiers(code);
            }
            return classes;

            void AddSource(ShaderSource source)
            {
                switch (source)
                {
                    case ShaderClassCode classCode:
                        Add(classCode.ClassName);
                        if (classCode is ShaderClassString classString)
                            AddIdentifiers(classString.ShaderSourceCode);
                        break;
                    case ShaderArraySource arraySource:
                        foreach (var value in arraySource.Values)
                            AddSource(value);
                        break;
                    case ShaderMixinSource mixinSource:
                        foreach (var mixin in mixinSource.Mixins)
                            AddSource(mixin);
                        foreach (var composition in mixinSource.Compositions)
                            AddSource(composition.Value);
                        break;
                }
            }

            void AddIdentifiers(string code)
            {
                for (var i = 0; i < code.Length;)
                {
                    if (!char.IsAsciiLetter(code[i]) && code[i] != '_')
                    {
                        i++;
                        continue;
                    }
                    var start = i;
                    while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] == '_'))
                        i++;
                    Add(code[start..i]);
                }
            }

            void Add(string name)
            {
                if (seen.Add(name))
                    pending.Push(name);
            }
        }
    }
}
