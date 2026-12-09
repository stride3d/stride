
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Compiler;
using Stride.Core.Serialization.Contents;

namespace Stride.Core.Assets.Tests.Compilers;

public abstract class TestCompilerBase : IAssetCompiler
{
    // Locked: the build runs the commands of independent assets on several threads.
    private static readonly HashSet<AssetItem> compiledAssets = [];

    /// <summary>
    /// Gets a copy of the assets compiled since the last <see cref="ClearCompiledAssets"/>.
    /// </summary>
    public static HashSet<AssetItem> CompiledAssets
    {
        get
        {
            lock (compiledAssets)
                return [.. compiledAssets];
        }
    }

    /// <summary>
    /// Records that a command compiled the given asset.
    /// </summary>
    public static void AddCompiledAsset(AssetItem assetItem)
    {
        lock (compiledAssets)
            compiledAssets.Add(assetItem);
    }

    /// <summary>
    /// Forgets the assets compiled so far.
    /// </summary>
    public static void ClearCompiledAssets()
    {
        lock (compiledAssets)
            compiledAssets.Clear();
    }

    public abstract AssetCompilerResult Prepare(AssetCompilerContext context, AssetItem assetItem);

    public virtual IEnumerable<Type> GetRuntimeTypes(AssetItem assetItem) { yield break; }

    public virtual IEnumerable<ObjectUrl> GetInputFiles(AssetItem assetItem) { yield break; }

    public virtual IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem) { yield break; }

    public virtual IEnumerable<Type> GetInputTypesToExclude(AssetItem assetItem) { yield break; }

    public virtual bool AlwaysCheckRuntimeTypes { get; } = true;
}
