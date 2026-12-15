// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using System.Reflection.Emit;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Reflection;
using Stride.Core.Serialization;
using Stride.Core.Storage;
using Stride.Engine;
using Stride.Rendering.ProceduralModels;

namespace Stride.Assets.Editor.Tests.Helpers;

/// <summary>
/// Two builds of one game assembly: a component and a procedural model, each with a field, then the same types
/// with one more field. The component also has a property whose getter can be made to throw. Each test gets its own assembly name and data contract aliases, so that no other test sees
/// its types.
/// </summary>
/// <remarks>
/// The assembly processor gives a game assembly the binary serializers of its types and a module initializer that
/// registers them, and the assembly as Engine: the module initializer of a probe calls <see cref="ReloadProbeModule"/>.
/// </remarks>
internal sealed class ProbeAssemblies : IAsyncDisposable
{
    /// <summary>
    /// The full name of the probe component.
    /// </summary>
    public const string TypeName = "ReloadProbe.ProbeComponent";

    /// <summary>
    /// The full name of the probe procedural model.
    /// </summary>
    public const string ModelTypeName = "ReloadProbe.ProbeModel";

    /// <summary>
    /// A property of the probe component whose getter throws while the static field <see cref="ThrowsName"/> is set, as a
    /// getter of user code can.
    /// </summary>
    public const string ThrowingPropertyName = "Broken";

    /// <summary>
    /// The static field of the probe component that makes the getter of <see cref="ThrowingPropertyName"/> throw.
    /// </summary>
    public const string ThrowsName = "Throws";

    private readonly string name = "Stride.ReloadProbe" + Guid.NewGuid().ToString("N");
    private readonly string directory;
    private readonly List<(AssemblyContainer Container, PackageLoadedAssembly Loaded)> loaded = [];

    public ProbeAssemblies()
    {
        directory = Path.Combine(Path.GetTempPath(), name);
        FirstVersionPath = Emit("v1", withRange: false);
        SecondVersionPath = Emit("v2", withRange: true);
    }

    public string FirstVersionPath { get; }

    public string SecondVersionPath { get; }

    public Assembly? FirstVersion { get; private set; }

    /// <summary>
    /// The project file the probe builds from, when it is loaded with one.
    /// </summary>
    public string ProjectPath => Path.Combine(directory, name + ".csproj");

    /// <summary>
    /// Loads the first build in the session, as a package assembly of its project.
    /// </summary>
    /// <param name="fixture">The session.</param>
    /// <param name="withProject">Whether the package references the project of the probe, at <see cref="ProjectPath"/>.</param>
    public PackageLoadedAssembly LoadFirstVersion(AssetsSessionFixture fixture, bool withProject = false)
    {
        var container = fixture.Session.AssemblyContainer;
        FirstVersion = container.LoadAssemblyFromPath(FirstVersionPath) ?? throw new InvalidOperationException("The probe did not load.");
        // Its module initializer registered it as Engine; the package load registers it as Assets
        AssemblyRegistry.Register(FirstVersion, AssemblyCommonCategories.Assets);
        var loadedAssembly = new PackageLoadedAssembly(withProject ? new ProjectReference(Guid.NewGuid(), ProjectPath, ProjectType.Library) : null!, FirstVersionPath) { Assembly = FirstVersion };
        fixture.Package.Package.LoadedAssemblies.Add(loadedAssembly);
        loaded.Add((container, loadedAssembly));
        return loadedAssembly;
    }

    public ValueTask DisposeAsync()
    {
        // Whichever copy is current goes, and the copy the reload took out too
        foreach (var (container, loadedAssembly) in loaded)
        {
            foreach (var assembly in new[] { loadedAssembly.Assembly, FirstVersion }.OfType<Assembly>().Distinct())
            {
                AssemblyRegistry.Unregister(assembly);
                DataSerializerFactory.UnregisterSerializationAssembly(assembly);
                container.RemoveAssembly(assembly);
            }
        }
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort
        }
        return ValueTask.CompletedTask;
    }

    private string Emit(string version, bool withRange)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var module = builder.DefineDynamicModule(name);
        var type = module.DefineType(TypeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(EntityComponent));
        type.SetCustomAttribute(new CustomAttributeBuilder(typeof(DataContractAttribute).GetConstructor([typeof(string)])!, [name]));
        type.DefineField("Speed", typeof(int), FieldAttributes.Public);
        if (withRange)
            type.DefineField("Range", typeof(float), FieldAttributes.Public);
        DefineThrowingProperty(type);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        type.CreateType();

        var model = module.DefineType(ModelTypeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(object), [typeof(IProceduralModel)]);
        model.SetCustomAttribute(new CustomAttributeBuilder(typeof(DataContractAttribute).GetConstructor([typeof(string)])!, [name + ".Model"]));
        model.DefineField("Size", typeof(int), FieldAttributes.Public);
        if (withRange)
            model.DefineField("Range", typeof(float), FieldAttributes.Public);
        model.DefineDefaultConstructor(MethodAttributes.Public);
        foreach (var method in typeof(IProceduralModel).GetMethods())
        {
            if (method.ReturnType.IsValueType && method.ReturnType != typeof(void))
                throw new NotSupportedException($"The probe model can only stub methods of IProceduralModel that return void or a reference type: {method}");
            var stub = model.DefineMethod(method.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                method.ReturnType, method.GetParameters().Select(x => x.ParameterType).ToArray());
            var stubIl = stub.GetILGenerator();
            if (method.ReturnType != typeof(void))
                stubIl.Emit(OpCodes.Ldnull);
            stubIl.Emit(OpCodes.Ret);
        }
        model.CreateType();

        var initializer = module.DefineGlobalMethod(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig, typeof(void), Type.EmptyTypes);
        var il = initializer.GetILGenerator();
        var getTypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!;
        il.Emit(OpCodes.Ldtoken, type);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Ldtoken, model);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Ldstr, name);
        il.Emit(OpCodes.Call, typeof(ReloadProbeModule).GetMethod(nameof(ReloadProbeModule.Initialize))!);
        il.Emit(OpCodes.Ret);
        module.CreateGlobalFunctions();

        var versionDirectory = Path.Combine(directory, version);
        Directory.CreateDirectory(versionDirectory);
        var path = Path.Combine(versionDirectory, name + ".dll");
        builder.Save(path);
        return path;
    }

    private static void DefineThrowingProperty(TypeBuilder type)
    {
        var throws = type.DefineField(ThrowsName, typeof(bool), FieldAttributes.Public | FieldAttributes.Static);
        var accessorAttributes = MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig;
        var getter = type.DefineMethod("get_" + ThrowingPropertyName, accessorAttributes, typeof(int), Type.EmptyTypes);
        var il = getter.GetILGenerator();
        var returns = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, throws);
        il.Emit(OpCodes.Brfalse_S, returns);
        il.Emit(OpCodes.Newobj, typeof(NullReferenceException).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Throw);
        il.MarkLabel(returns);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        var setter = type.DefineMethod("set_" + ThrowingPropertyName, accessorAttributes, typeof(void), [typeof(int)]);
        setter.GetILGenerator().Emit(OpCodes.Ret);
        var property = type.DefineProperty(ThrowingPropertyName, PropertyAttributes.None, typeof(int), null);
        property.SetGetMethod(getter);
        property.SetSetMethod(setter);
    }
}

/// <summary>
/// The binary serializer the assembly processor would generate for a probe component: its base, then its fields.
/// </summary>
public sealed class ProbeSerializer<T> : ClassDataSerializer<T> where T : EntityComponent, new()
{
    private DataSerializer<EntityComponent>? parentSerializer;
    private SerializerSelector? selector;

    public override void Initialize(SerializerSelector serializerSelector)
    {
        selector = serializerSelector;
        parentSerializer = serializerSelector.GetSerializer<EntityComponent>();
    }

    public override void Serialize(ref T obj, ArchiveMode mode, SerializationStream stream)
    {
        EntityComponent component = obj;
        parentSerializer!.Serialize(ref component, mode, stream);
        foreach (var field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            var value = field.GetValue(obj);
            selector!.GetSerializer(field.FieldType)!.Serialize(ref value!, mode, stream);
            if (mode == ArchiveMode.Deserialize)
                field.SetValue(obj, value);
        }
    }
}

/// <summary>
/// What the module initializer of a processed game assembly does, for the probes of <see cref="ProbeAssemblies"/>:
/// it registers the binary serializers and the data contract aliases of its component and its procedural model,
/// then the assembly as Engine.
/// </summary>
public static class ReloadProbeModule
{
    public static void Initialize(Type componentType, Type modelType, string alias)
    {
        var serializers = new AssemblySerializers(componentType.Assembly);
        serializers.DataContractAliases.Add(new AssemblySerializers.DataContractAlias(alias, componentType, false));
        serializers.DataContractAliases.Add(new AssemblySerializers.DataContractAlias(alias + ".Model", modelType, false));
        serializers.Profiles["Default"] =
        [
            new AssemblySerializerEntry(ObjectId.FromBytes(System.Text.Encoding.UTF8.GetBytes(componentType.FullName!)), componentType, typeof(ProbeSerializer<>).MakeGenericType(componentType)),
            new AssemblySerializerEntry(ObjectId.FromBytes(System.Text.Encoding.UTF8.GetBytes(modelType.FullName!)), modelType, typeof(ProbeModelSerializer<>).MakeGenericType(modelType)),
        ];
        DataSerializerFactory.RegisterSerializationAssembly(serializers);
        AssemblyRegistry.Register(componentType.Assembly, AssemblyCommonCategories.Engine);
    }
}

/// <summary>
/// The binary serializer the assembly processor would generate for a probe model: its fields.
/// </summary>
public sealed class ProbeModelSerializer<T> : ClassDataSerializer<T> where T : class, new()
{
    private SerializerSelector? selector;

    public override void Initialize(SerializerSelector serializerSelector) => selector = serializerSelector;

    public override void Serialize(ref T obj, ArchiveMode mode, SerializationStream stream)
    {
        foreach (var field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            var value = field.GetValue(obj);
            selector!.GetSerializer(field.FieldType)!.Serialize(ref value!, mode, stream);
            if (mode == ArchiveMode.Deserialize)
                field.SetValue(obj, value);
        }
    }
}
