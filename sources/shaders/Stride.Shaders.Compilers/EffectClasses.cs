// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;
using Stride.Shaders.Parsing;

namespace Stride.Shaders.Compilers;

/// <summary>
/// The classes an effect gives as code (<see cref="ShaderClassString"/>), by name. In a compile of that effect, they come
/// before the shader sources of the same name; they are never added to the shader sources.
/// </summary>
internal sealed class EffectClasses
{
    private readonly Dictionary<string, (string Code, ObjectId Hash)> classes;

    private EffectClasses(Dictionary<string, (string Code, ObjectId Hash)> classes)
    {
        this.classes = classes;

        var builder = new StringBuilder();
        foreach (var (name, (_, hash)) in classes.OrderBy(x => x.Key, StringComparer.Ordinal))
            builder.Append(name).Append(':').Append(hash).Append(';');
        Hash = ObjectId.FromBytes(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    /// <summary>
    /// Gets the hash of all the classes, names and code.
    /// </summary>
    public ObjectId Hash { get; }

    /// <summary>
    /// Collects the classes that <paramref name="source"/> gives as code, in its mixins and compositions.
    /// </summary>
    /// <param name="classes">The classes, or <c>null</c> when it gives none.</param>
    /// <returns><c>false</c> if it gives two different codes under one name (SDSL0168, logged).</returns>
    public static bool TryCollect(ShaderSource source, ILogger log, out EffectClasses? classes)
    {
        classes = null;
        var found = new Dictionary<string, (string Code, ObjectId Hash)>();
        if (!Visit(source))
            return false;

        if (found.Count > 0)
            classes = new EffectClasses(found);
        return true;

        bool Visit(ShaderSource node)
        {
            switch (node)
            {
                case ShaderClassString classString:
                    var code = classString.ShaderSourceCode ?? "";
                    if (found.TryGetValue(classString.ClassName, out var existing))
                    {
                        if (existing.Code == code)
                            return true;
                        log.Error(string.Format(SDSLErrorMessages.SDSL0168, classString.ClassName));
                        return false;
                    }
                    // Hashed like ShaderSourceManager.AddShaderSource
                    found.Add(classString.ClassName, (code, ObjectId.FromBytes(Encoding.UTF8.GetBytes(code))));
                    return true;
                case ShaderArraySource arraySource:
                    return arraySource.Values.All(Visit);
                case ShaderMixinSource mixinSource:
                    return mixinSource.Mixins.All(Visit) && mixinSource.Compositions.Values.All(Visit);
                default:
                    return true;
            }
        }
    }

    /// <summary>
    /// Whether the effect gives the class <paramref name="name"/> as code.
    /// </summary>
    public bool Contains(string name) => classes.ContainsKey(name);

    /// <summary>
    /// Gets the code of the class <paramref name="name"/> and its hash.
    /// </summary>
    public bool TryGet(string name, [MaybeNullWhen(false)] out string code, out ObjectId hash)
    {
        if (classes.TryGetValue(name, out var entry))
        {
            (code, hash) = entry;
            return true;
        }
        code = null;
        hash = default;
        return false;
    }

    /// <summary>
    /// The name the class <paramref name="name"/> is cached under. It holds the hash of all the classes, as each one is
    /// compiled against the others.
    /// </summary>
    public string CacheName(string name) => $"{name}#{Hash}";
}
