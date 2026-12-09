using Stride.Core.Serialization;

namespace Stride.Core.Assets.Tests.Compilers;

public class CompilerTestBase : IDisposable
{
    public CompilerTestBase()
    {
        TestCompilerBase.ClearCompiledAssets();
    }

    public void Dispose()
    {
        TestCompilerBase.ClearCompiledAssets();
        GC.SuppressFinalize(this);
    }

    protected static TContentType CreateRef<TContentType>(AssetItem assetItem) where TContentType : class, new()
    {
        return AttachedReferenceManager.CreateProxyObject<TContentType>(assetItem.Id, assetItem.Location);
    }
}
