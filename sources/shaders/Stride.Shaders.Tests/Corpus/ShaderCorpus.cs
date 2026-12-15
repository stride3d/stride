// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Stride.Core.Storage;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Tools;

namespace Stride.Shaders.Parsers.Tests.Corpus;

/// <summary>
/// The permutations the corpus test compiles: the captured corpus (<c>corpus.json</c>, or the file or folder
/// STRIDE_SHADER_CORPUS_PATH names, see <c>Corpus/README.md</c>) plus one entry per <c>RenderTests</c> shader.
/// </summary>
static class ShaderCorpus
{
    /// <summary>
    /// Every corpus entry is compiled for each of these: shaders have <c>#if</c> on the graphics API, and the mixer binds
    /// resources per register bank for Direct3D11 but with one unified scheme for Vulkan (and Direct3D12, Android, iOS).
    /// </summary>
    public static readonly GraphicsPlatform[] Platforms = [GraphicsPlatform.Direct3D11, GraphicsPlatform.Vulkan];

    /// <summary>
    /// The platforms of this run: all of them, or those listed in STRIDE_SHADER_CORPUS_PLATFORMS (comma-separated; each CI
    /// job checks one).
    /// </summary>
    public static GraphicsPlatform[] SelectedPlatforms { get; } = Environment.GetEnvironmentVariable("STRIDE_SHADER_CORPUS_PLATFORMS") is { Length: > 0 } platforms
        ? platforms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Enum.Parse<GraphicsPlatform>).ToArray()
        : Platforms;

    // Folders searched for the .sdsl files of the captured corpus (recursively, bin/obj excluded); the first one wins on a name clash.
    static readonly string[] ShaderRoots =
    [
        "sources/engine",
        "sources/plugins",
        "sources/editor",
        "samples",
    ];

    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public static string CorpusDirectory => Path.Combine(RepositoryRoot, "sources", "shaders", "Stride.Shaders.Tests", "Corpus");

    /// <summary>
    /// Written by Stride.Shaders.CorpusCapture: <c>corpus.json</c> of this folder, or the file or folder STRIDE_SHADER_CORPUS_PATH
    /// names (the corpus of an application, see <see cref="ShaderCorpusEntry.Read"/>).
    /// </summary>
    public static string CorpusPath => CorpusPathFrom(Environment.GetEnvironmentVariable("STRIDE_SHADER_CORPUS_PATH"));

    internal static string CorpusPathFrom(string? variable) => variable is { Length: > 0 } ? Path.GetFullPath(variable) : Path.Combine(CorpusDirectory, "corpus.json");

    /// <summary>
    /// Folders outside the repository searched after the shader roots, for the shaders of an application's corpus:
    /// STRIDE_SHADER_CORPUS_SHADER_ROOTS, separated by the path separator of the OS (<c>;</c> on Windows, <c>:</c> elsewhere).
    /// Their classes are not engine shader classes.
    /// </summary>
    public static IReadOnlyList<ExternalShaderRoot> ExternalShaderRoots { get; } = ParseExternalShaderRoots(Environment.GetEnvironmentVariable("STRIDE_SHADER_CORPUS_SHADER_ROOTS"));

    /// <summary>
    /// The roots of a STRIDE_SHADER_CORPUS_SHADER_ROOTS value, each with the name the reports give its files: <c>@</c> and its
    /// folder name, numbered when two roots have the same name.
    /// </summary>
    public static IReadOnlyList<ExternalShaderRoot> ParseExternalShaderRoots(string? value)
    {
        var roots = new List<ExternalShaderRoot>();
        foreach (var root in (value ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var name = $"@{Path.GetFileName(path)}";
            for (var number = 2; roots.Any(x => x.Name == name); number++)
                name = $"@{Path.GetFileName(path)}.{number}";
            roots.Add(new ExternalShaderRoot(path, name));
        }
        return roots;
    }

    public static List<ShaderCorpusEntry> ReadEntries() => ShaderCorpusEntry.Read(CorpusPath);

    /// <summary>
    /// The engine shader classes the corpus should reach (name → file, relative to the repository): the .sdsl files of the
    /// shader roots apart from the samples, without the shaders of test projects.
    /// </summary>
    public static SortedDictionary<string, string> EngineShaderClasses()
    {
        var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in ShaderRoots.Where(x => x != "samples"))
        {
            var directory = Path.Combine(RepositoryRoot, root);
            if (!Directory.Exists(directory))
                continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*.sdsl", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/');
                var folders = relative.Split('/')[..^1];
                // bin / obj, and test projects such as Stride.Engine.Tests or Stride.Graphics.Tests.11_0
                if (folders.Any(x => x is "bin" or "obj" || x.EndsWith(".Tests", StringComparison.Ordinal) || x.Contains(".Tests.", StringComparison.Ordinal)))
                    continue;
                names.TryAdd(Path.GetFileNameWithoutExtension(file), relative);
            }
        }
        return names;
    }

    static string RenderTestsDirectory => Path.Combine(RepositoryRoot, "sources", "shaders", "assets", "SDSL", "RenderTests");

    static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "sources", "shaders", "Stride.Shaders.Tests")))
                return directory.FullName;
        }
        throw new InvalidOperationException($"Can't find the repository root above {AppContext.BaseDirectory}");
    }

    public static IReadOnlyList<CorpusItem> LoadItems()
    {
        var items = new List<CorpusItem>();
        foreach (var entry in ReadEntries())
            items.Add(CorpusItem.FromEntry(entry));
        foreach (var file in Directory.EnumerateFiles(RenderTestsDirectory, "*.sdsl").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            items.Add(new CorpusItem($"RenderTests.{name}", name, GraphicsProfile.Level_11_0, file, () => ShaderMixinManager.Contains(name)
                ? ShaderMixinManager.Generate(name, new CompilerParameters())
                : new ShaderMixinSource { Name = name, Mixins = { new ShaderClassSource(name) } }));
        }
        return items;
    }

    // Class name → .sdsl file, for the shader roots then the external ones
    static Dictionary<string, string> CreateShaderIndex(IReadOnlyList<ExternalShaderRoot> externalRoots)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rootPath in ShaderRoots.Select(x => Path.Combine(RepositoryRoot, x)).Concat(externalRoots.Select(x => x.Path)))
        {
            if (!Directory.Exists(rootPath))
                continue;
            // Sorted on the '/' form of the path, so a name clash resolves the same way on every OS
            var files = Directory.EnumerateFiles(rootPath, "*.sdsl", SearchOption.AllDirectories)
                .Select(file => (File: file, Relative: "/" + Path.GetRelativePath(rootPath, file).Replace('\\', '/')))
                .Where(x => !x.Relative.Contains("/bin/") && !x.Relative.Contains("/obj/"))
                .OrderBy(x => x.Relative, StringComparer.Ordinal);
            foreach (var (file, _) in files)
                index.TryAdd(Path.GetFileNameWithoutExtension(file), file);
        }
        return index;
    }

    /// <summary>
    /// Loader for the captured corpus: shared by all its entries, so each shader class is parsed once.
    /// </summary>
    /// <param name="externalRoots">Default: <see cref="ExternalShaderRoots"/>.</param>
    public static IndexShaderLoader CreateLoader(IReadOnlyList<ExternalShaderRoot>? externalRoots = null) => new(CreateShaderIndex(externalRoots ?? ExternalShaderRoots));

    /// <param name="optimize">Also fills <see cref="CorpusResult.Optimized"/>.</param>
    public static CorpusResult Compile(CorpusItem item, GraphicsPlatform platform, IndexShaderLoader sharedLoader, bool optimize = false)
    {
        var log = new Stride.Core.Diagnostics.LoggerResult();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        if (!Mix(item, platform, sharedLoader, log, collectExplanation: true, out var bytecode, out var reflection, out var explanation))
        {
            var errors = log.Messages.Where(m => m.Type >= Stride.Core.Diagnostics.LogMessageType.Error).ToList();
            var error = errors.Count > 0 ? string.Join(Environment.NewLine, errors.Select(m => m.Text)) : "MergeSDSL failed without an error message";
            // The stack trace goes in the file only: line numbers would change the hash on unrelated edits
            var detail = string.Join(Environment.NewLine, errors.Select(m => m is Stride.Core.Diagnostics.LogMessage { Exception: { } exception } ? $"{m.Text}{Environment.NewLine}{exception}" : m.Text));
            return new CorpusResult(item, error, detail.Length > 0 ? detail : error, null, null, null, null, null, null) { Platform = platform };
        }

        var mixTime = stopwatch.Elapsed;
        var words = MemoryMarshal.Cast<byte, int>(bytecode).ToArray();
        int[]? legalizedWords = null;
        string? legalizationError = null;
        try
        {
            legalizedWords = MemoryMarshal.Cast<uint, int>(SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<int, uint>(words.AsSpan()))).ToArray();
        }
        catch (Exception e)
        {
            legalizationError = $"; legalization failed: {e.Message}{Environment.NewLine}";
        }
        var legalizeTime = stopwatch.Elapsed - mixTime;

        string? optimized = null;
        if (optimize && legalizedWords != null)
        {
            try
            {
                var words2 = SpirvTools.OptimizeForPerformance(MemoryMarshal.Cast<int, uint>(legalizedWords.AsSpan()));
                words2 = SpirvTools.Optimize(words2, ["--unify-const", "--canonicalize-ids"]);
                optimized = SpirvNormalizer.Normalize(MemoryMarshal.Cast<uint, int>(words2.AsSpan()), keepNames: false);
            }
            catch (Exception e)
            {
                optimized = $"; optimization failed: {e.Message}{Environment.NewLine}";
            }
        }

        var strictLocations = new List<SourceLocation?>();
        var legalizedLocations = new List<SourceLocation?>();
        var result = new CorpusResult(item, null, null,
            Strict: SpirvNormalizer.Normalize(words, keepNames: false),
            StrictNamed: SpirvNormalizer.Normalize(words, keepNames: true, strictLocations),
            Legalized: legalizedWords != null ? SpirvNormalizer.Normalize(legalizedWords, keepNames: false) : legalizationError,
            LegalizedNamed: legalizedWords != null ? SpirvNormalizer.Normalize(legalizedWords, keepNames: true, legalizedLocations) : legalizationError,
            Reflection: ReflectionText(reflection!),
            Explain: explanation ?? "")
        {
            Platform = platform,
            StrictLocations = strictLocations,
            LegalizedLocations = legalizedWords != null ? legalizedLocations : null,
            Optimized = optimized,
            MixTime = mixTime,
            LegalizeTime = legalizeTime,
            NormalizeTime = stopwatch.Elapsed - mixTime - legalizeTime,
        };
        return result;
    }

    /// <summary>
    /// Mixes a permutation for a platform, as the effect compiler does. False, with the errors in <paramref name="log"/>, when it doesn't compile.
    /// </summary>
    public static bool Mix(CorpusItem item, GraphicsPlatform platform, IndexShaderLoader sharedLoader, Stride.Core.Diagnostics.LoggerResult log, bool collectExplanation,
        out byte[] bytecode, out EffectReflection? reflection, out string? explanation)
    {
        // RenderTests files hold several shaders and reuse names across files: each one gets its own loader. The classes an
        // entry holds get a cache of their own, as two entries can hold different code under one name.
        var loader = item.SourceFile != null ? new IndexShaderLoader(sharedLoader.Index, extraFile: item.SourceFile)
            : item.Classes.Count > 0 ? new IndexShaderLoader(sharedLoader.Index, new EntryShaderCache(sharedLoader.Cache, item.Classes), classes: item.Classes)
            : sharedLoader;

        var mixer = new ShaderMixer(loader) { CollectExplanation = collectExplanation };
        bool success;
        bytecode = [];
        reflection = null;
        try
        {
            var mixin = new ShaderMixinSource();
            mixin.DeepCloneFrom(item.CreateMixin());
            mixin.Name = item.EffectName;
            // RenderTests are compiled without macros, like RenderingTests does
            if (item.SourceFile == null)
                EffectCompiler.AddPlatformMacros(mixin, new EffectCompilerParameters { Platform = platform, Profile = item.Profile });

            // Registers every shader of the file, under the macros the mixer looks them up with
            if (item.SourceFile != null)
                loader.LoadExternalBuffer(item.EffectName, mixin.Macros.ToArray(), out _, out _, out _);

            success = mixer.MergeSDSL(mixin, EffectCompiler.GetMixerOptions(platform), log, out var spirv, out reflection, out _, out _);
            bytecode = spirv.ToArray();
        }
        catch (Exception e)
        {
            log.Error($"{e.GetType().Name}: {e.Message}", e);
            success = false;
        }
        explanation = mixer.Explanation;
        return success && !log.HasErrors;
    }

    static string ReflectionText(EffectReflection reflection)
    {
        var builder = new StringBuilder();
        foreach (var cbuffer in reflection.ConstantBuffers)
        {
            builder.AppendLine($"cbuffer {cbuffer.Name} size {cbuffer.Size}");
            foreach (var member in cbuffer.Members)
                builder.AppendLine($"  {member.Offset,5} {member.Size,5} {member.RawName} => {member.KeyInfo.KeyName} : {TypeText(member.Type)} [{member.LogicalGroup}]");
        }
        foreach (var binding in reflection.ResourceBindings)
            builder.AppendLine($"binding {binding.Stage} {binding.Class} {binding.Type} {binding.RawName} => {binding.KeyInfo.KeyName} slot {binding.SlotStart}+{binding.SlotCount} group {binding.ResourceGroup} [{binding.LogicalGroup}]");
        foreach (var group in reflection.ResourceGroups)
        {
            builder.AppendLine($"group {group.Name}");
            foreach (var entry in group.Entries)
                builder.AppendLine($"  {entry.Class} {entry.Type} {entry.RawName} => {entry.KeyInfo.KeyName} stages {entry.Stages} slot {entry.SlotStart}+{entry.SlotCount} [{entry.LogicalGroup}]");
        }
        foreach (var attribute in reflection.InputAttributes ?? [])
            builder.AppendLine($"input {attribute.Location} {attribute.SemanticName}{attribute.SemanticIndex}");
        return builder.ToString();

        static string TypeText(EffectTypeDescription type) => $"{type.Class} {type.Type} {type.RowCount}x{type.ColumnCount}{(type.Elements > 0 ? $"[{type.Elements}]" : "")}";
    }

    /// <summary>
    /// Hash of a snapshot part, the same on every OS (line endings), checkout (repository path) and machine (the paths of
    /// the external shader roots).
    /// </summary>
    public static string ShortHash(string text)
    {
        text = text.Replace("\r\n", "\n").Replace(RepositoryRoot, "<repo>").Replace(RepositoryRoot.Replace('\\', '/'), "<repo>");
        foreach (var root in ExternalShaderRoots)
            text = text.Replace(root.Path, root.Name).Replace(root.Path.Replace('\\', '/'), root.Name);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
    }

    // The folder of the classes an entry holds, in the file names they are compiled under: "@entry/<hash of the code>/<class>.sdsl",
    // which the reports name them by. Its file name is the class name, which the loader finds a cached class's sources by.
    const string EntryClassFolder = "@entry";

    // The code of the classes entries hold, by the file name they were compiled under
    static readonly ConcurrentDictionary<string, string> EntryClassFiles = new(StringComparer.Ordinal);

    /// <summary>
    /// The code of a class an entry holds, by the file name it was compiled under, or <c>null</c> for another file.
    /// </summary>
    public static string? EntryClassText(string name) => EntryClassFiles.GetValueOrDefault(name);

    /// <summary>
    /// The name the reports give the source file <paramref name="file"/> of a compiled line: relative to the repository,
    /// <c>@root/...</c> under an external shader root, <c>@entry/...</c> for a class an entry holds; <c>null</c> elsewhere.
    /// </summary>
    /// <param name="externalRoots">Default: <see cref="ExternalShaderRoots"/>.</param>
    public static string? SourceName(string file, IReadOnlyList<ExternalShaderRoot>? externalRoots = null)
    {
        if (file.StartsWith(EntryClassFolder + "/", StringComparison.Ordinal))
            return file;
        foreach (var root in externalRoots ?? ExternalShaderRoots)
        {
            if (RelativeInside(root.Path, file) is { } inRoot)
                return $"{root.Name}/{inRoot}";
        }
        return RelativeInside(RepositoryRoot, file);

        static string? RelativeInside(string folder, string file)
        {
            var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
            return relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
        }
    }

    /// <summary>
    /// The path of a source file by the name <see cref="SourceName"/> gave it.
    /// </summary>
    public static string SourcePath(string name, IReadOnlyList<ExternalShaderRoot>? externalRoots = null)
        => (externalRoots ?? ExternalShaderRoots).FirstOrDefault(x => name.StartsWith(x.Name + "/", StringComparison.Ordinal)) is { } root
            ? Path.Combine(root.Path, name[(root.Name.Length + 1)..])
            : Path.Combine(RepositoryRoot, name);

    /// <summary>
    /// Finds shader classes in an index of files (class name → path); the classes an entry holds come first.
    /// </summary>
    /// <param name="cache">Default: a cache of its own.</param>
    /// <param name="extraFile">Found by its file name before the index (a RenderTests file).</param>
    /// <param name="classes">The classes an entry holds (name → code).</param>
    public sealed class IndexShaderLoader(Dictionary<string, string> index, IShaderCache? cache = null, string? extraFile = null, IReadOnlyDictionary<string, string>? classes = null)
        : ShaderLoaderBase(cache ?? new ShaderCache())
    {
        public Dictionary<string, string> Index => index;

        bool TryFind(string name, out string path)
        {
            if (extraFile != null && Path.GetFileNameWithoutExtension(extraFile) == name)
            {
                path = extraFile;
                return true;
            }
            return index.TryGetValue(name, out path!);
        }

        protected override bool ExternalFileExists(string name) => classes?.ContainsKey(name) == true || TryFind(name, out _);

        public override bool LoadExternalFileContent(string name, out string filename, out string code, out ObjectId hash)
        {
            if (classes != null && classes.TryGetValue(name, out var classCode))
            {
                // Hashed like ShaderSourceManager.AddShaderSource
                var bytes = Encoding.UTF8.GetBytes(classCode);
                hash = ObjectId.FromBytes(bytes);
                filename = $"{EntryClassFolder}/{Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant()}/{name}.sdsl";
                EntryClassFiles.TryAdd(filename, classCode);
                code = classCode;
                return true;
            }

            if (!TryFind(name, out var path))
            {
                filename = code = "";
                hash = default;
                return false;
            }

            var fileData = File.ReadAllBytes(path);
            hash = ObjectId.FromBytes(fileData);
            // StreamReader skips the UTF-8 BOM
            using var reader = new StreamReader(new MemoryStream(fileData), Encoding.UTF8);
            code = reader.ReadToEnd();
            filename = path;
            return true;
        }
    }

    /// <summary>
    /// The classes an entry holds in a cache of their own, every other class in the cache shared by the corpus.
    /// </summary>
    sealed class EntryShaderCache(IShaderCache shared, IReadOnlyDictionary<string, string> classes) : IShaderCache
    {
        readonly ShaderCache own = new();

        IShaderCache For(string name) => classes.ContainsKey(name) ? own : shared;

        public void RegisterShader(string name, string? generics, ReadOnlySpan<ShaderMacro> defines, ShaderBuffers bytecode, ObjectId? hash) => For(name).RegisterShader(name, generics, defines, bytecode, hash);

        public bool Exists(string name) => For(name).Exists(name);

        public bool TryLoadFromCache(string name, string? generics, ReadOnlySpan<ShaderMacro> defines, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out ShaderBuffers buffer, out ObjectId hash)
            => For(name).TryLoadFromCache(name, generics, defines, out buffer, out hash);
    }
}

/// <param name="Path">The full path of the folder.</param>
/// <param name="Name">What the reports call it: <c>@</c> and its folder name.</param>
sealed record ExternalShaderRoot(string Path, string Name);

/// <param name="SourceFile">The RenderTests file of the entry.</param>
sealed record CorpusItem(string Id, string EffectName, GraphicsProfile Profile, string? SourceFile, Func<ShaderMixinSource> CreateMixin)
{
    /// <summary>
    /// The shader classes the entry holds (name → code): classes the application registered in memory.
    /// </summary>
    public IReadOnlyDictionary<string, string> Classes { get; init; } = new Dictionary<string, string>();

    public static CorpusItem FromEntry(ShaderCorpusEntry entry) => new(entry.Id, entry.EffectName, entry.Profile, null, () => entry.Mixin) { Classes = entry.Classes };
}

/// <summary>
/// Normalized output of one corpus entry for one platform; <see cref="Error"/> is set instead when it doesn't compile.
/// </summary>
sealed record CorpusResult(CorpusItem Item, string? Error, string? ErrorDetail, string? Strict, string? StrictNamed, string? Legalized, string? LegalizedNamed, string? Reflection, string? Explain)
{
    public GraphicsPlatform Platform { get; init; }

    /// <summary>
    /// Snapshot key and output path: <c>Vulkan/StrideForwardShadingEffect.98f4d62b70</c>.
    /// </summary>
    public string Key => $"{Platform}/{Item.Id}";

    /// <summary>
    /// The source line of each line of <see cref="StrictNamed"/> and <see cref="LegalizedNamed"/>. Not hashed: a line that
    /// moved in a .sdsl file is not a change.
    /// </summary>
    public IReadOnlyList<SourceLocation?>? StrictLocations { get; init; }

    /// <inheritdoc cref="StrictLocations"/>
    public IReadOnlyList<SourceLocation?>? LegalizedLocations { get; init; }

    /// <summary>
    /// The legalized code after <c>spirv-opt -O --unify-const --canonicalize-ids</c>, normalized: what runs, whatever the
    /// order of functions and declarations. Not hashed; baseline runs compare it when the legalized code changed.
    /// </summary>
    public string? Optimized { get; init; }

    public TimeSpan MixTime { get; init; }
    public TimeSpan LegalizeTime { get; init; }
    public TimeSpan NormalizeTime { get; init; }
}
