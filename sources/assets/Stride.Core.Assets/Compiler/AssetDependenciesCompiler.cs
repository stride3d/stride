// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Yaml;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Compiler;

/// <summary>
/// An asset compiler that will compile an asset with all its dependencies.
/// </summary>
public class AssetDependenciesCompiler
{
    public readonly BuildDependencyManager BuildDependencyManager;

    /// <summary>
    /// Raised when a single asset has been compiled.
    /// </summary>
    public event EventHandler<AssetCompiledArgs>? AssetCompiled;

    /// <summary>
    /// Whether an asset whose type is not loaded (<see cref="IUnloadable"/>) fails the preparation, as in a game build.
    /// Otherwise (the editor's previews, thumbnails and editor game) it is skipped with a warning, and the other assets
    /// still prepare.
    /// </summary>
    public bool UnloadableAssetIsError { get; init; }

    public AssetDependenciesCompiler(Type compilationContext)
    {
        if (!typeof(ICompilationContext).IsAssignableFrom(compilationContext))
            throw new InvalidOperationException($"{nameof(compilationContext)} should inherit from ICompilationContext");

        BuildDependencyManager = new BuildDependencyManager();
    }

    /// <summary>
    /// Prepare the list of assets to be built, building all the steps and linking them properly
    /// </summary>
    /// <param name="context">The AssetCompilerContext</param>
    /// <param name="assetItems">The assets to prepare for build</param>
    /// <returns></returns>
    public AssetCompilerResult PrepareMany(AssetCompilerContext context, List<AssetItem> assetItems)
    {
        var finalResult = new AssetCompilerResult();
        var compiledItems = new Dictionary<AssetId, BuildStep>();
        foreach (var assetItem in assetItems)
        {
            var visitedItems = new HashSet<(BuildAssetNode Node, bool Compiles)>();
            Prepare(finalResult, context, assetItem, context.CompilationContext, visitedItems, compiledItems);
        }
        return finalResult;
    }

    /// <summary>
    /// Prepare a single asset to be built
    /// </summary>
    /// <param name="context">The AssetCompilerContext</param>
    /// <param name="assetItem">The asset to build</param>
    /// <returns></returns>
    public AssetCompilerResult Prepare(AssetCompilerContext context, AssetItem assetItem)
    {
        var finalResult = new AssetCompilerResult();
        var visitedItems = new HashSet<(BuildAssetNode Node, bool Compiles)>();
        var compiledItems = new Dictionary<AssetId, BuildStep>();
        Prepare(finalResult, context, assetItem, context.CompilationContext, visitedItems, compiledItems);
        return finalResult;
    }

    // A node is visited once in a traversal, except that a link that compiles it (Runtime or CompileContent) visits it again
    // after one that doesn't (CompileAsset), to prepare its build steps.
    private void Prepare(AssetCompilerResult finalResult, AssetCompilerContext context, AssetItem assetItem, Type compilationContext, HashSet<(BuildAssetNode Node, bool Compiles)> visitedItems, Dictionary<AssetId, BuildStep> compiledItems, BuildStep? parentBuildStep = null,
        BuildDependencyType dependencyType = BuildDependencyType.Runtime)
    {
        ArgumentNullException.ThrowIfNull(compilationContext);
        var assetNode = BuildDependencyManager.FindOrCreateNode(assetItem, compilationContext);
        compiledItems.TryGetValue(assetNode.AssetItem.Id, out var assetBuildSteps);
        var compiles = (dependencyType & ~BuildDependencyType.CompileAsset) != 0;

        // Prevent re-entrancy in the same node
        if (!visitedItems.Contains((assetNode, Compiles: true)) && visitedItems.Add((assetNode, compiles)))
        {
            assetNode.Analyze(context);

            // Invoke the compiler to prepare the build step for this asset if the dependency needs to compile it
            if (compiles && assetBuildSteps is null)
            {
                var mainCompiler = BuildDependencyManager.AssetCompilerRegistry.GetCompiler(assetItem.Asset.GetType(), assetNode.CompilationContext);
                if (mainCompiler is null)
                {
                    if (assetItem.Asset is IUnloadable unloadable)
                    {
                        var message = $"Cannot compile asset [{assetItem.Location}]: its type [{unloadable.TypeName}] from [{unloadable.AssemblyName}] is not loaded ({unloadable.Error}). The package providing it is missing.";
                        if (UnloadableAssetIsError)
                            finalResult.Error(message);
                        else
                            finalResult.Warning(message);
                    }
                    return;
                }

                var compilerResult = mainCompiler.Prepare(context, assetItem);

                if ((dependencyType & BuildDependencyType.Runtime) == BuildDependencyType.Runtime && compilerResult.HasErrors) //allow Runtime dependencies to fail
                {
                    assetBuildSteps = new ErrorBuildStep(assetItem, compilerResult.Messages);
                    // AssetCompiled reports the steps that run for the asset: these
                    compilerResult.BuildSteps = (ListBuildStep)assetBuildSteps;
                }
                else
                {

                    assetBuildSteps = compilerResult.BuildSteps;
                    compiledItems.Add(assetNode.AssetItem.Id, assetBuildSteps);

                    // Copy the log to the final result (note: this does not copy or forward the build steps)
                    compilerResult.CopyTo(finalResult);
                    if (compilerResult.HasErrors)
                    {
                        finalResult.Error($"Failed to prepare asset {assetItem.Location}");
                        return;
                    }
                }

                // What the commands of the asset log names the asset and its file
                ItemListCompiler.SetAssetLogger(assetBuildSteps, assetItem.Package, assetItem.ToReference(), assetItem.FullPath.ToOSPath());

                // Add the resulting build steps to the final
                finalResult.BuildSteps.Add(assetBuildSteps);

                AssetCompiled?.Invoke(this, new AssetCompiledArgs(assetItem, compilerResult));
            }

            // Go through the dependencies of the node and prepare them as well
            foreach (var reference in assetNode.References)
            {
                var target = reference.Target;
                Prepare(finalResult, context, target.AssetItem, target.CompilationContext, visitedItems, compiledItems, assetBuildSteps, reference.DependencyType);
                if (finalResult.HasErrors)
                {
                    return;
                }
            }

            // If we didn't prepare any build step for this asset let's exit here.
            if (assetBuildSteps is null)
                return;
        }

        // Link the created build steps to their parent step.
        if (parentBuildStep is not null && assetBuildSteps is not null && (dependencyType & BuildDependencyType.CompileContent) == BuildDependencyType.CompileContent) //only if content is required Content.Load
            BuildStep.LinkBuildSteps(assetBuildSteps, parentBuildStep);
    }

    private class ErrorBuildStep : AssetBuildStep
    {
        private readonly List<ILogMessage> messages;

        public ErrorBuildStep(AssetItem assetItem, IEnumerable<ILogMessage> messages)
            : base(assetItem)
        {
            this.messages = messages.ToList();
        }

        public override Task<ResultStatus> Execute(IExecuteContext executeContext, BuilderContext builderContext)
        {
            var assetItem = AssetItem;
            var assetFullPath = assetItem.FullPath.ToOSPath();
            foreach (var message in messages)
                executeContext.Logger.Log(AssetLogMessage.From(assetItem.Package, assetItem.ToReference(), message, assetFullPath));
            return Task.FromResult(ResultStatus.Failed);
        }
    }
}
