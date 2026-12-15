using System.IO;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;

namespace Stride.GameStudio.Preview;

internal static class ComponentScript
{
    internal static ScriptSourceFileAssetViewModel? Find(SessionViewModel session, Type type)
    {
        var projects = session.LocalPackages.OfType<ProjectViewModel>();
        var project = projects.FirstOrDefault(p => p.LoadedAssemblies.Any(a => a.Assembly == type.Assembly))
            ?? projects.FirstOrDefault(p => p.Name == type.Assembly.GetName().Name);
        if (project == null) return null;
        var name = type.Name.Split('`')[0];
        foreach (var script in project.Assets.OfType<ScriptSourceFileAssetViewModel>().Where(script => !script.IsDeleted)
                     .OrderByDescending(script => Path.GetFileNameWithoutExtension(script.FullPath.ToString()) == name))
        {
            try
            {
                if (Declares(script.Asset.TextAccessor.Get(), type)) return script;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                GlobalLogger.GetLogger("Property Grid").Warning($"Could not read {script.Url}: {error.Message}");
            }
        }
        return null;
    }

    internal static bool Declares(string source, Type type)
    {
        if (type.IsGenericType) type = type.GetGenericTypeDefinition();
        var name = type.Name.Split('`')[0];
        if (!source.Contains(name, StringComparison.Ordinal)) return false;
        foreach (var declaration in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (declaration.Identifier.ValueText != name) continue;
            var path = declaration.AncestorsAndSelf().Reverse();
            var ns = string.Join(".", path.OfType<BaseNamespaceDeclarationSyntax>().Select(n =>
                string.Concat(n.Name.DescendantTokens().Select(token => token.ValueText))));
            var nested = string.Join("+", path.OfType<TypeDeclarationSyntax>().Select(t =>
                t.TypeParameterList is { } p ? $"{t.Identifier.ValueText}`{p.Parameters.Count}" : t.Identifier.ValueText));
            if ((ns.Length == 0 ? nested : ns + "." + nested) == type.FullName) return true;
        }
        return false;
    }
}
