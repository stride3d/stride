// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stride.Graphics;

namespace Stride.Shaders.Compiler
{
    /// <summary>
    /// One permutation of the shader corpus: the mixin tree given to the shader mixer, before the platform and profile macros
    /// are added. Stored as JSON so it can be committed and diffed, see <see cref="ReadFile"/> / <see cref="WriteFile"/>.
    /// </summary>
    public sealed class ShaderCorpusEntry
    {
        /// <summary>
        /// The version of the JSON layout this Stride writes, in the <c>format</c> of each file. A file without it has format
        /// 0: an array of entries (a corpus file) or one entry (a capture file), each laid out as in format 1.
        /// </summary>
        public const int CurrentFormat = 1;

        // In an indented file, a list or object that holds no object goes on one line when it fits in this many columns
        private const int MaxLineLength = 100;

        /// <summary>
        /// The key of Stride's own version in <see cref="Versions"/>: the name of its package upgrader, as in the
        /// <c>StrideUpgradeRecord</c> of a project.
        /// </summary>
        public const string StrideUpgrader = "Stride";

        private string? hash;

        /// <summary>
        /// Creates an entry with no <see cref="Sources"/>.
        /// </summary>
        /// <param name="effectName">The name of the effect.</param>
        /// <param name="profile">The graphics profile the effect was compiled for.</param>
        /// <param name="mixin">The mixin tree, before the platform and profile macros are added.</param>
        public ShaderCorpusEntry(string effectName, GraphicsProfile profile, ShaderMixinSource mixin)
            : this(effectName, profile, mixin, null)
        {
        }

        /// <summary>
        /// Creates an entry with no <see cref="Sources"/>, which holds the code of the classes no file has.
        /// </summary>
        /// <param name="effectName">The name of the effect.</param>
        /// <param name="profile">The graphics profile the effect was compiled for.</param>
        /// <param name="mixin">The mixin tree, before the platform and profile macros are added.</param>
        /// <param name="classes">The code of the shader classes no file holds, by class name. Can be <see langword="null"/>.</param>
        public ShaderCorpusEntry(string effectName, GraphicsProfile profile, ShaderMixinSource mixin, IEnumerable<KeyValuePair<string, string>>? classes)
        {
            EffectName = effectName;
            Profile = profile;
            Mixin = mixin;
            var classesByName = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, code) in classes ?? [])
                classesByName.Add(name, code);
            Classes = classesByName;
        }

        /// <summary>
        /// The name of the effect.
        /// </summary>
        public string EffectName { get; }

        /// <summary>
        /// The graphics profile the effect was compiled for.
        /// </summary>
        public GraphicsProfile Profile { get; }

        /// <summary>
        /// The mixin tree given to the shader mixer, before the platform and profile macros are added: one entry compiles
        /// for every platform.
        /// </summary>
        public ShaderMixinSource Mixin { get; }

        /// <summary>
        /// The code of the shader classes the mixer finds by name in no file (by class name), such as the classes an
        /// application generates and registers in memory: with them, the entry compiles without the application. Part of
        /// <see cref="Hash"/>.
        /// </summary>
        public IReadOnlyDictionary<string, string> Classes { get; }

        /// <summary>
        /// Where this permutation was seen (effect log path, capture tag). Not part of <see cref="Hash"/>.
        /// </summary>
        public SortedSet<string> Sources { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The versions the permutation was made with, by package upgrader name (as in the <c>StrideUpgradeRecord</c> of a
        /// project): they say which upgrade steps the entry needs. A new entry has the running Stride's
        /// (<see cref="StrideUpgrader"/>, its <c>MajorMinor.Patch</c>); an entry read has those the file names. Not part of
        /// <see cref="Hash"/>.
        /// </summary>
        public SortedDictionary<string, string> Versions { get; } = new(StringComparer.Ordinal) { [StrideUpgrader] = StrideVersion.Version };

        /// <summary>
        /// SHA-256 of the effect name, profile, mixin tree and <see cref="Classes"/>. Two entries with the same hash compile
        /// to the same shader.
        /// </summary>
        public string Hash => hash ??= ComputeHash();

        /// <summary>
        /// Stable, readable identifier: the effect name and the first 10 hex digits of <see cref="Hash"/>.
        /// </summary>
        public string Id => $"{EffectName}.{Hash[..10]}";

        /// <summary>
        /// Adds what another entry of the same permutation knows: its <see cref="Sources"/>, and each of its
        /// <see cref="Versions"/> that is newer or missing here.
        /// </summary>
        /// <param name="other">An entry with the same <see cref="Hash"/>.</param>
        public void Merge(ShaderCorpusEntry other)
        {
            if (other.Hash != Hash)
                throw new ArgumentException($"{other.Id} is another permutation than {Id}", nameof(other));
            Sources.UnionWith(other.Sources);
            foreach (var (name, version) in other.Versions)
                Versions[name] = Newer(Versions.GetValueOrDefault(name), version)!;
        }

        // A version that doesn't parse (or none) counts as older than any other
        private static string? Newer(string? version, string? other)
        {
            if (other == null || !Version.TryParse(other, out var otherVersion))
                return version ?? other;
            if (version == null || !Version.TryParse(version, out var thisVersion))
                return other;
            return otherVersion > thisVersion ? other : version;
        }

        private string ComputeHash()
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
                WriteEntry(writer, this, forHash: true);
            return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
        }

        /// <summary>
        /// Reads a corpus or capture file, of any format up to <see cref="CurrentFormat"/>.
        /// </summary>
        /// <param name="path">The path of the JSON file.</param>
        /// <returns>The entries, in the order of the file.</returns>
        /// <exception cref="InvalidDataException">The file is not a corpus or capture file, or has a newer format; the message names it.</exception>
        public static List<ShaderCorpusEntry> ReadFile(string path)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                return ReadEntries(document.RootElement);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or InvalidCastException or ArgumentException)
            {
                throw new InvalidDataException($"{path} is not a shader corpus or capture file: {e.Message}", e);
            }
        }

        /// <summary>
        /// Reads the entries of a corpus or capture file, or of every <c>*.json</c> of a folder and its subfolders, one entry
        /// per permutation: entries with the same <see cref="Hash"/> are kept once, merged (see <see cref="Merge"/>).
        /// </summary>
        /// <param name="path">A file written by <see cref="WriteFile"/>, or a folder of such files.</param>
        /// <returns>The entries, sorted by <see cref="Id"/>.</returns>
        /// <exception cref="InvalidDataException">A file is not a corpus or capture file; the message names it.</exception>
        public static List<ShaderCorpusEntry> Read(string path)
        {
            IEnumerable<string> files = Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                : [path];
            var entries = new Dictionary<string, ShaderCorpusEntry>();
            foreach (var file in files)
            {
                foreach (var entry in ReadFile(file))
                {
                    if (entries.TryGetValue(entry.Hash, out var existing))
                        existing.Merge(entry);
                    else
                        entries.Add(entry.Hash, entry);
                }
            }
            return entries.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Writes a corpus file (a capture file is one with a single entry), entries sorted by <see cref="Id"/> so the file
        /// only changes where permutations change.
        /// </summary>
        public static void WriteFile(string path, IEnumerable<ShaderCorpusEntry> entries) => File.WriteAllText(path, ToJson(entries));

        /// <summary>
        /// Writes the text of a corpus file: indented JSON, entries sorted by <see cref="Id"/>, <see cref="Sources"/> included.
        /// </summary>
        /// <param name="entries">The entries to write.</param>
        /// <returns>The JSON text, read back by <see cref="FromJson"/>.</returns>
        public static string ToJson(IEnumerable<ShaderCorpusEntry> entries)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("format", CurrentFormat);
                writer.WriteStartArray("entries");
                foreach (var entry in entries.OrderBy(x => x.Id, StringComparer.Ordinal))
                    WriteEntry(writer, entry, forHash: false);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            using var document = JsonDocument.Parse(stream.ToArray());
            var text = new StringBuilder();
            Indent(text, document.RootElement, 0, 0, 0);
            return text.Append('\n').ToString();
        }

        /// <summary>
        /// Reads the text of a corpus or capture file, of any format up to <see cref="CurrentFormat"/>.
        /// </summary>
        /// <param name="json">The JSON text.</param>
        /// <returns>The entries, in the order of the text, with their <see cref="Sources"/>.</returns>
        /// <exception cref="InvalidDataException">The JSON holds a value the corpus format doesn't use, or has a newer format.</exception>
        public static List<ShaderCorpusEntry> FromJson(string json)
        {
            using var document = JsonDocument.Parse(json);
            return ReadEntries(document.RootElement);
        }

        // Format 0 has no header: a corpus file is an array of entries, a capture file one entry
        private static List<ShaderCorpusEntry> ReadEntries(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Array)
                return root.EnumerateArray().Select(ReadEntry).ToList();
            if (!root.TryGetProperty("format", out var formatElement))
                return [ReadEntry(root)];
            var format = formatElement.GetInt32();
            if (format > CurrentFormat)
                throw new InvalidDataException($"The file has format {format}, written by a newer Stride: this one reads formats up to {CurrentFormat}");
            return root.GetProperty("entries").EnumerateArray().Select(ReadEntry).ToList();
        }

        // Writes the element as indented JSON, on one line where MaxLineLength allows: it starts at column, and the comma
        // that follows it, if any, takes the last
        private static void Indent(StringBuilder text, JsonElement element, int indent, int column, int comma)
        {
            if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                text.Append(element.GetRawText());
                return;
            }
            if (OneLine(element) is { } line && column + line.Length + comma <= MaxLineLength)
            {
                text.Append(line);
                return;
            }
            var isObject = element.ValueKind == JsonValueKind.Object;
            text.Append(isObject ? '{' : '[');
            var children = Children(element).ToList();
            for (var i = 0; i < children.Count; ++i)
            {
                var (prefix, value) = children[i];
                text.Append(i == 0 ? "\n" : ",\n").Append(' ', indent + 2).Append(prefix);
                Indent(text, value, indent + 2, indent + 2 + prefix.Length, i < children.Count - 1 ? 1 : 0);
            }
            text.Append('\n').Append(' ', indent).Append(isObject ? '}' : ']');
        }

        // The list or object on one line, or null when it holds an object
        private static string? OneLine(JsonElement element)
        {
            var values = new List<string>();
            foreach (var (prefix, value) in Children(element))
            {
                var line = value.ValueKind switch
                {
                    JsonValueKind.Object => null,
                    JsonValueKind.Array => OneLine(value),
                    _ => value.GetRawText(),
                };
                if (line == null)
                    return null;
                values.Add(prefix + line);
            }
            if (element.ValueKind == JsonValueKind.Array)
                return $"[{string.Join(", ", values)}]";
            return values.Count == 0 ? "{}" : $"{{ {string.Join(", ", values)} }}";
        }

        // The property names are escaped as Utf8JsonWriter escapes them: both use the default encoder
        private static IEnumerable<(string Prefix, JsonElement Value)> Children(JsonElement element) => element.ValueKind == JsonValueKind.Object
            ? element.EnumerateObject().Select(x => ($"\"{JsonEncodedText.Encode(x.Name)}\": ", x.Value))
            : element.EnumerateArray().Select(x => ("", x));

        // The hash leaves out what doesn't change the compiled shader: the versions and the sources
        private static void WriteEntry(Utf8JsonWriter writer, ShaderCorpusEntry entry, bool forHash)
        {
            writer.WriteStartObject();
            if (!forHash && entry.Versions.Count > 0)
            {
                writer.WriteStartObject("versions");
                foreach (var (name, version) in entry.Versions)
                    writer.WriteString(name, version);
                writer.WriteEndObject();
            }
            writer.WriteString("effect", entry.EffectName);
            writer.WriteString("profile", entry.Profile.ToString());
            if (!forHash && entry.Sources.Count > 0)
            {
                writer.WriteStartArray("sources");
                foreach (var source in entry.Sources)
                    writer.WriteStringValue(source);
                writer.WriteEndArray();
            }
            writer.WritePropertyName("mixin");
            WriteSource(writer, entry.Mixin);
            if (entry.Classes.Count > 0)
            {
                writer.WriteStartObject("classes");
                foreach (var (name, code) in entry.Classes)
                    writer.WriteString(name, code);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        private static ShaderCorpusEntry ReadEntry(JsonElement element)
        {
            var mixin = (ShaderMixinSource)ReadSource(element.GetProperty("mixin"));
            var effectName = element.GetProperty("effect").GetString()!;
            mixin.Name = effectName;
            var classes = element.TryGetProperty("classes", out var classesElement)
                ? classesElement.EnumerateObject().Select(x => KeyValuePair.Create(x.Name, x.Value.GetString()!))
                : null;
            var entry = new ShaderCorpusEntry(effectName, Enum.Parse<GraphicsProfile>(element.GetProperty("profile").GetString()!), mixin, classes);
            entry.Versions.Clear();
            if (element.TryGetProperty("versions", out var versions))
            {
                foreach (var version in versions.EnumerateObject())
                    entry.Versions.Add(version.Name, version.Value.GetString()!);
            }
            if (element.TryGetProperty("sources", out var sources))
            {
                foreach (var source in sources.EnumerateArray())
                    entry.Sources.Add(source.GetString()!);
            }
            return entry;
        }

        // Format 1: a file is { format, entries }, an entry { versions?, effect, profile, sources?, mixin, classes? }
        // (versions: { upgrader name: version }, classes: { name: code }). In a mixin tree, a class without generics is a
        // string, other classes are { class, generics?, code? }, a mixin is { mixins, compositions?, macros? } and a
        // composition array is a JSON array.
        private static void WriteSource(Utf8JsonWriter writer, ShaderSource source)
        {
            switch (source)
            {
                case ShaderClassSource { GenericArguments: null or { Length: 0 } } classSource:
                    writer.WriteStringValue(classSource.ClassName);
                    break;
                case ShaderClassCode classCode:
                    writer.WriteStartObject();
                    writer.WriteString("class", classCode.ClassName);
                    if (classCode.GenericArguments is { Length: > 0 })
                    {
                        writer.WriteStartArray("generics");
                        foreach (var argument in classCode.GenericArguments)
                            writer.WriteStringValue(argument);
                        writer.WriteEndArray();
                    }
                    if (classCode is ShaderClassString classString)
                        writer.WriteString("code", classString.ShaderSourceCode);
                    writer.WriteEndObject();
                    break;
                case ShaderArraySource arraySource:
                    writer.WriteStartArray();
                    foreach (var value in arraySource.Values)
                        WriteSource(writer, value);
                    writer.WriteEndArray();
                    break;
                case ShaderMixinSource mixinSource:
                    writer.WriteStartObject();
                    writer.WriteStartArray("mixins");
                    foreach (var mixin in mixinSource.Mixins)
                        WriteSource(writer, mixin);
                    writer.WriteEndArray();
                    if (mixinSource.Compositions.Count > 0)
                    {
                        writer.WriteStartObject("compositions");
                        foreach (var composition in mixinSource.Compositions)
                        {
                            writer.WritePropertyName(composition.Key);
                            WriteSource(writer, composition.Value);
                        }
                        writer.WriteEndObject();
                    }
                    if (mixinSource.Macros.Count > 0)
                    {
                        writer.WriteStartArray("macros");
                        foreach (var macro in mixinSource.Macros)
                        {
                            writer.WriteStartArray();
                            writer.WriteStringValue(macro.Name);
                            writer.WriteStringValue(macro.Definition);
                            writer.WriteEndArray();
                        }
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                    break;
                default:
                    throw new NotSupportedException($"Shader source type {source.GetType().Name} can't be stored in the shader corpus");
            }
        }

        private static ShaderSource ReadSource(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return new ShaderClassSource(element.GetString()!);
                case JsonValueKind.Array:
                    var arraySource = new ShaderArraySource();
                    foreach (var value in element.EnumerateArray())
                        arraySource.Add(ReadSource(value));
                    return arraySource;
                case JsonValueKind.Object when element.TryGetProperty("class", out var className):
                    var generics = element.TryGetProperty("generics", out var genericsElement)
                        ? genericsElement.EnumerateArray().Select(x => x.GetString()!).ToArray()
                        : null;
                    if (element.TryGetProperty("code", out var code))
                        return new ShaderClassString(className.GetString()!, code.GetString()!) { GenericArguments = generics };
                    return new ShaderClassSource(className.GetString()!) { GenericArguments = generics };
                case JsonValueKind.Object:
                    var mixinSource = new ShaderMixinSource();
                    foreach (var mixin in element.GetProperty("mixins").EnumerateArray())
                        mixinSource.Mixins.Add((ShaderClassCode)ReadSource(mixin));
                    if (element.TryGetProperty("compositions", out var compositions))
                    {
                        foreach (var composition in compositions.EnumerateObject())
                            mixinSource.Compositions.Add(composition.Name, ReadSource(composition.Value));
                    }
                    if (element.TryGetProperty("macros", out var macros))
                    {
                        foreach (var macro in macros.EnumerateArray())
                            mixinSource.Macros.Add(new ShaderMacro(macro[0].GetString()!, macro[1].GetString()!));
                    }
                    return mixinSource;
                default:
                    throw new InvalidDataException($"Unexpected JSON value {element.ValueKind} in shader corpus");
            }
        }
    }
}
