# Stride diagnostics

`Stride.Core.CompilerServices` contains Roslyn code analyzers.

> [!IMPORTANT]
> Analyzers are offline tools used by the compiler to assist programmers. They are not used to collect telemetry on how Stride is being used. These same analyzers are also utilized by your IDE to generate CSXXXX diagnostics.

They analyze the code for possible issues in your project with the `Stride.Core` design.
To avoid unexpected runtime/compile time/editor time behaviour these analyzers try to warn as soon as possible for issues that may occur.
Each of the following pages contain information about diagnostic codes that can be reported by the Roslyn analyzers, which are built into `Stride.Core.CompilerServices`.

The information covers:

- When is the diagnostics reported
- An explanation why it is necessary to report the diagnostic
- Examples when such a diagnostics occurs
- Information about how to resolve the diagnostic

If an error is reported it is possible to click in the IDE on the `diagnostic code` in the information box about the diagnostic. This will open the corresponding information page about the diagnostic.

The `Stride.Core.CompilerServices` is linked to `Stride.Core`, the diagnostic Analysis will only occur if your project references `Stride.Core` in the PackageReferences, this will automatically add the `Stride.Core.CompilerServices` to your project.

> [!WARNING]
> Note that diagnostic feature is experimental and may not work as expected. Warnings may contain solutions that don't work yet.

## Shader compiler (SDSL)

The shader compiler reports `SDSLxxxx` codes when it compiles a shader class (`.sdsl`) or builds an effect: in the asset build, in Game Studio and at run time. The build of a project with shaders also reports some when it generates their parameter keys.

- [SDSL0051](SDSL0051.md): code that ends before the closing brace of a shader, namespace, `cbuffer`, `rgroup`, block or `switch`
- [SDSL0101](SDSL0101.md): a local variable declared twice in the same block
- [SDSL0119](SDSL0119.md): a generic value given as text that the type of its parameter can't take
- [SDSL0151](SDSL0151.md): a texture index with more or fewer values than the texture has coordinates
- [SDSL0167](SDSL0167.md): a method name used as a value
- [SDSL0168](SDSL0168.md): two `ShaderClassString`s with different code under one name in one effect
- [SDSL0180](SDSL0180.md): an append or consume buffer, or a buffer counter (`IncrementCounter`, `DecrementCounter`)
- [SDSL0196](SDSL0196.md): an override of a method that several inherited shaders declare, without the name of one
- [SDSL0197](SDSL0197.md): a call of a method that several inherited shaders declare, without the name of one
- [SDSL0198](SDSL0198.md): a call through a name that is both a member and an inherited shader
- [SDSL0199](SDSL0199.md): a shader name before a method name that names no inherited method to override
- [SDSL0316](SDSL0316.md): a texture, sampler or buffer in a `cbuffer`
- [SDSL0317](SDSL0317.md): a `[Link]` name without quotes that is not a generic parameter
- [SDSL0318](SDSL0318.md): an `[unroll]` count that is not a constant integer greater than 0
- [SDSL0319](SDSL0319.md): `sampler` or `Sampler` as a type, in place of `SamplerState`
- [SDSL0320](SDSL0320.md): a `bool` in a typed buffer, such as `Buffer<bool>`
- [SDSL0321](SDSL0321.md): the initial value of a static that reads what is not set before it, itself or in a method it calls, or that calls a method of its shader, of a shader it inherits or of a composition
- [SDSL0322](SDSL0322.md): the initial value of a static that writes, reads streams or does what only a pixel shader does
- [SDSL0323](SDSL0323.md): a constant whose value reads a member
- [SDSL0324](SDSL0324.md): a `typedef` outside a shader, in a method, with `const`, `row_major`, `column_major` or `struct`, or of a shader
- [SDSL0325](SDSL0325.md): a `typedef` whose name is already the name of a type
- [SDSL0326](SDSL0326.md): a member whose type has no C# type, such as a `float3x3`, which gets no parameter key
- [SDSL0327](SDSL0327.md): a composition or a member whose type is a shader with generic arguments, such as `compose Blur<8> Filter;`
- [SDSL0328](SDSL0328.md): a call of the entry point of another stage, such as `VSMain()` in `PSMain`

## Assets in Game Studio

Game Studio logs these warnings about the assets of a project when it opens the project and when assets are added to it. The name of each page is the code of its message, `AssetLogMessage.MessageCode`.

- [BaseNotFound](BaseNotFound.md): an asset, or some of its parts, whose base (archetype, prefab or UI library) is not in the project

## References

- [Rule of Thumb Serialization](../manual/scripts/serialization.md#rule-of-thumb)
- [Serialisation](../manual/scripts/serialization.md)
