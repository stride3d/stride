// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Stride.Assets.Templates;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Packaging.Tests;

/// <summary>
/// The stride-plugin template added to a game's solution by <see cref="AddPluginGenerator"/>: its projects join the
/// session and the game builds with the plugin.
/// </summary>
public class PluginTemplateTests : IDisposable
{
    private readonly ITestOutputHelper output;
    private readonly List<string> caseDirs = [];
    public PluginTemplateTests(ITestOutputHelper output) => this.output = output;

    // xUnit creates an instance per test: its case trees go once the test is done with them
    public void Dispose()
    {
        foreach (var caseDir in caseDirs)
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
    }

    private static readonly Guid NewGameTemplateId = new("81d2adea-37b1-4711-834c-0d73a05c206c");
    private static readonly Guid PluginTemplateId = new("2B7C0A5E-8593-4ECC-8F04-13673C443B23");

    // A dotted name, the NuGet convention: the projects and namespaces keep the dots, the types take the last segment
    private const string PluginName = "Acme.Fog";
    private const string PluginTypeName = "Fog";

    [Fact]
    public void AddPluginJoinsTheSolutionAndTheGameBuildsWithIt()
    {
        const string gameName = "PluginHost";
        const string pluginName = PluginName;
        TestEnvironment.EnsureSharedPackages();
        var solutionPath = TestEnvironment.GenerateSample(NewGameTemplateId, gameName);
        caseDirs.Add(TestEnvironment.CaseDirectory(solutionPath));
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        var logger = new LoggerResult();
        logger.MessageLogged += (_, e) => output.WriteLine(e.Message.ToString());

        // Assemblies are not loaded: the plugin's would be a second copy next to the ones the other cases load
        var loadParameters = PackageLoadParameters.Default();
        loadParameters.AutoCompileProjects = false;
        loadParameters.LoadAssemblyReferences = false;
        lock (TestEnvironment.InProcessLock)
        {
            var result = new PackageSessionResult();
            PackageSession.Load(solutionPath, result, loadParameters);
            AssertNoPluginError(result);
            using var session = result.Session;

            var description = TemplateManager.FindTemplates(session).First(t => t.Id == PluginTemplateId);
            var parameters = new SessionTemplateGeneratorParameters
            {
                Session = session,
                Unattended = true,
                Description = description,
                Name = pluginName,
                Namespace = pluginName,
                OutputDirectory = new UDirectory(solutionDir),
                Logger = logger,
            };
            var gitignore = File.ReadAllText(Path.Combine(solutionDir, ".gitignore"));
            var generator = new AddPluginGenerator(null, loadParameters);
            Assert.True(generator.PrepareForRun(parameters).Result, "PrepareForRun returned false.");
            Assert.True(generator.Generate(parameters), "Generate returned false.");
            Assert.False(logger.HasErrors, "The generator reported errors.");

            // The three projects are in the session, the game library references the runtime only, the template's own
            // solution file is gone
            foreach (var name in new[] { pluginName, pluginName + ".Assets", pluginName + ".Editor" })
                Assert.Contains(session.Projects.OfType<SolutionProject>(), p => p.Name == name);
            var gameProject = File.ReadAllText(Path.Combine(solutionDir, $"{gameName}.Game", $"{gameName}.Game.csproj"));
            Assert.Contains($"{pluginName}.csproj", gameProject);
            Assert.DoesNotContain($"{pluginName}.Assets.csproj", gameProject);
            Assert.DoesNotContain($"{pluginName}.Editor.csproj", gameProject);
            Assert.False(File.Exists(Path.Combine(solutionDir, pluginName + ".slnx")), "The template's solution file must not stay next to the game's.");
            // The game's own files stay as they were
            Assert.Equal(gitignore, File.ReadAllText(Path.Combine(solutionDir, ".gitignore")));
            session.Save(logger);
            Assert.False(logger.HasErrors, "Saving the session reported errors.");
        }

        // The game builds: the executable builds the Assets companion for the asset compiler, and does not ship it
        var platformSuffix = TestEnvironment.HostPlatform == "linux" ? "Linux"
                           : TestEnvironment.HostPlatform == "macos" ? "macOS"
                           : "Windows";
        var executableDir = Path.Combine(solutionDir, $"{gameName}.{platformSuffix}");
        NuGetConsumerFeed.WriteStrictNuGetConfig(solutionDir);
        var build = ConsumerBuild.Run(Path.Combine(executableDir, $"{gameName}.{platformSuffix}.csproj"), solutionDir, output, timeoutMin: 10);
        Assert.True(build.ExitCode == 0, $"Game build should succeed (exit {build.ExitCode}).");
        Assert.DoesNotContain("was not found", build.Output);
        // The runtime declares the asset file extension its Assets companion's asset type compiles to
        Assert.DoesNotContain("STRDIAG014", build.Output);
        Assert.True(File.Exists(Path.Combine(solutionDir, pluginName + ".Assets", "bin", "Debug", "net10.0", pluginName + ".Assets.dll")), "The executable must build the Assets companion.");
        // The game's outputs go under the solution's Bin folder
        Assert.Empty(Directory.GetFiles(Path.Combine(solutionDir, "Bin"), pluginName + ".Assets.dll", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(solutionDir, "Bin"), pluginName + ".dll", SearchOption.AllDirectories));

        lock (TestEnvironment.InProcessLock)
        {
            // The reloaded solution in Game Studio: the runtime declares both companions, found as solution projects. The Editor
            // project is toolkit-neutral (net10.0, Stride.Assets.Editor), so it builds with the game on every platform.
            var reloaded = new PackageSessionResult();
            loadParameters.LoadEditorPackages = true;
            loadParameters.EditorToolkit = "Wpf";
            PackageSession.Load(solutionPath, reloaded, loadParameters);
            AssertNoPluginError(reloaded);
            using var reloadedSession = reloaded.Session;
            var runtime = Assert.Single(reloadedSession.Packages, p => p.Meta.Name == pluginName);
            var companions = new[] { pluginName + ".Assets", pluginName + ".Editor" };
            Assert.Equal(companions, runtime.CompanionPackages.Select(c => c.Name).OrderBy(n => n));
            Assert.Contains(runtime.CompanionPackages, c => c.Kind == PackageKind.Assets);
            var editorProject = Assert.IsType<SolutionProject>(Assert.Single(reloadedSession.Packages, p => p.Meta.Name == pluginName + ".Editor").Container);
            Assert.True(editorProject.ShouldLoadAssemblyInEditor);
            // The Assets companion's asset template, listed by its .sdpkg, is what Add asset offers
            Assert.Contains(TemplateManager.FindTemplates(TemplateScope.Asset, reloadedSession), t => t.Name == pluginName && t is TemplateAssetDescription);

            // The Editor project references no editor toolkit, so the editors of both toolkits load its assembly
            var editorDeclaration = Assert.Single(runtime.CompanionPackages, c => c.Kind == PackageKind.Editor);
            Assert.True(string.IsNullOrEmpty(editorDeclaration.Toolkit), $"The Editor project should be toolkit-neutral, not {editorDeclaration.Toolkit}.");
            var otherEditor = new PackageSessionResult();
            loadParameters.EditorToolkit = "Avalonia";
            PackageSession.Load(solutionPath, otherEditor, loadParameters);
            AssertNoPluginError(otherEditor);
            using var otherEditorSession = otherEditor.Session;
            var otherEditorProject = (SolutionProject)Assert.Single(otherEditorSession.Packages, p => p.Meta.Name == pluginName + ".Editor").Container;
            Assert.True(otherEditorProject.ShouldLoadAssemblyInEditor);

            // The game loads first and pulls in the plugin's assembly; the plugin package must still register it.
            // The Editor project is left out: only Game Studio builds and loads it.
            var solutionText = File.ReadAllText(solutionPath);
            var projectLines = solutionText.Split('\n').Where(l => l.Contains("<Project ", StringComparison.Ordinal) && !l.Contains(".Editor", StringComparison.Ordinal)).Select(l => l.TrimEnd('\r')).ToList();
            var gameFirst = projectLines.Where(l => l.Contains(gameName, StringComparison.Ordinal)).Concat(projectLines.Where(l => !l.Contains(gameName, StringComparison.Ordinal)));
            File.WriteAllText(solutionPath, "<Solution>" + Environment.NewLine + string.Join(Environment.NewLine, gameFirst) + Environment.NewLine + "</Solution>" + Environment.NewLine);
            var withAssemblies = new PackageSessionResult();
            var assemblyLoadParameters = PackageLoadParameters.Default();
            assemblyLoadParameters.AutoCompileProjects = false;
            assemblyLoadParameters.LoadEditorPackages = false;
            PackageSession.Load(solutionPath, withAssemblies, assemblyLoadParameters);
            AssertNoPluginError(withAssemblies);
            using var assemblySession = withAssemblies.Session;
            Assert.Contains(Stride.Core.Reflection.AssemblyRegistry.Find(Stride.Core.Reflection.AssemblyCommonCategories.Assets), a => a.GetName().Name == pluginName);
            Assert.Contains(Stride.Core.Extensions.TypeDescriptorExtensions.GetInheritedInstantiableTypes(typeof(Stride.Engine.EntityComponent)), t => t.FullName == $"{pluginName}.{PluginTypeName}Component");

            // The plugin's data is content: a member of its type references an asset of the plugin
            var dataType = Stride.Core.Reflection.AssemblyRegistry.Find(Stride.Core.Reflection.AssemblyCommonCategories.Assets).First(a => a.GetName().Name == pluginName).GetType($"{pluginName}.{PluginTypeName}Data", throwOnError: true)!;
            Assert.True(AssetRegistry.IsExactContentType(dataType));
            Assert.True(AssetRegistry.CanPropertyHandleAssets(dataType, out var dataAssetTypes));
            Assert.Contains(dataAssetTypes, t => t.Name == PluginTypeName + "Asset");
        }
    }

    /// <summary>
    /// A headless session over a game without its assemblies reports unloadable engine types and missing engine
    /// assets; only an error about the plugin fails the test.
    /// </summary>
    private void AssertNoPluginError(PackageSessionResult result)
    {
        foreach (var message in result.Messages)
            output.WriteLine(message.ToString());
        Assert.NotNull(result.Session);
        Assert.DoesNotContain(result.Messages, m => m.Type == LogMessageType.Error && m.Text.Contains(PluginName, StringComparison.Ordinal));
    }
}
