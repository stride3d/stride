using System.Globalization;
using System.Runtime.InteropServices;

namespace Stride.Shaders.Parsers.Tests;

public abstract class FrameRenderer(uint width = 800, uint height = 600)
{
    protected uint width = width;
    protected uint height = height;

    public Dictionary<string, string> Parameters { get; } = new();

    /// <summary>
    /// The bytes of cbuffers, by name, that a test gives in place of "cbuffer.X" test parameters.
    /// </summary>
    public Dictionary<string, byte[]> CBufferContents { get; } = new();

    public EffectReflection EffectReflection { get; set; }

    public abstract void SetupTest();

    public abstract void RenderFrame(Span<byte> result);

    public abstract void Compute();

    /// <summary>
    /// The contents of the buffer a "structuredbuffer.X" test parameter created, after <see cref="RenderFrame"/> or <see cref="Compute"/>.
    /// </summary>
    public abstract byte[] ReadBuffer(string resourceName);

    public abstract void PresentAndFinish();

    /// <summary>
    /// Builds the byte contents of a cbuffer from a "cbuffer.Name=(Member=Value ...)" test parameter,
    /// using the reflection layout.
    /// </summary>
    protected unsafe byte[] BuildCBufferData(string resourceName, string value)
    {
        if (CBufferContents.TryGetValue(resourceName, out var contents))
            return contents;

        var cbReflection = FindCBuffer(resourceName);
        var cbufferData = new byte[cbReflection.Size];
        foreach (var cbufferParameter in TestHeaderParser.ParseParameters(value))
        {
            var cbMemberReflection = cbReflection.Members.Single(x => IsKeyOf(x.KeyInfo.KeyName, cbufferParameter.Key));

            fixed (byte* cbufferDataPtr = cbufferData)
            {
                FillData(cbufferParameter.Value, cbMemberReflection.Type, cbMemberReflection.Offset, cbufferDataPtr);
            }
        }
        return cbufferData;
    }

    protected EffectConstantBufferDescription FindCBuffer(string name)
    {
        foreach (var group in EffectReflection.ResourceGroups)
            if (group.ConstantBuffer?.Name == name)
                return group.ConstantBuffer;
        return EffectReflection.ConstantBuffers.Single(x => x.Name == name);
    }

    /// <summary>
    /// The contents of a "structuredbuffer.X" test parameter: <c>"stride: w0 w1 ..."</c>, the element stride in bytes, then 32-bit words
    /// in memory order: floats, or uints written with a <c>u</c> suffix (<c>7u</c>).
    /// </summary>
    protected static (int Stride, byte[] Data) ParseStructuredBufferData(string value)
    {
        var colon = value.IndexOf(':');
        var stride = int.Parse(value[..colon], CultureInfo.InvariantCulture);
        var words = value[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.EndsWith('u')
                ? uint.Parse(x[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture)
                : BitConverter.SingleToUInt32Bits(float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)))
            .ToArray();
        return (stride, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
    }

    /// <summary>
    /// Matches "cbuffer.X", "texture.X", "buffer.X" and "structuredbuffer.X" test parameters to their reflection resource bindings.
    /// </summary>
    protected IEnumerable<(EffectResourceBindingDescription Binding, string ResourceType, string Value)> MatchResourceParameters()
    {
        foreach (var parameter in Parameters)
        {
            var dotIndex = parameter.Key.IndexOf('.');
            if (dotIndex == -1)
                continue;
            var resourceType = parameter.Key.Substring(0, dotIndex);
            if (resourceType is not ("cbuffer" or "texture" or "buffer" or "structuredbuffer"))
                continue;
            var resourceName = parameter.Key.Substring(dotIndex + 1);
            yield return (FindResourceBinding(resourceName), resourceType, parameter.Value);
        }
        foreach (var cbufferName in CBufferContents.Keys)
            yield return (FindResourceBinding(cbufferName), "cbuffer", string.Empty);
    }

    protected EffectResourceBindingDescription FindResourceBinding(string resourceName)
        => EffectReflection.ResourceBindings.Single(x => IsKeyOf(x.KeyInfo.KeyName, resourceName));

    // A key is named after its shader: "Shader.Member"
    static bool IsKeyOf(string keyName, string memberName) => keyName == memberName || keyName.EndsWith($".{memberName}", StringComparison.Ordinal);

    protected static unsafe void FillData(string value, EffectTypeDescription type, int offset, byte* cbufferDataPtr)
    {
        switch (type)
        {
            case { Elements: > 1 }:
                int index = 0;
                // Each element starts a register; a matrix takes one register per vector (its ElementSize is the size of a component)
                var arrayStride = type.Class switch
                {
                    EffectParameterClass.MatrixRows => 16 * type.RowCount,
                    EffectParameterClass.MatrixColumns => 16 * type.ColumnCount,
                    _ => (type.ElementSize + 15) / 16 * 16,
                };
                foreach (var elementValue in TestHeaderParser.SplitArgs(value))
                {
                    FillData(elementValue, type with { Elements = 1 }, offset + arrayStride * index, cbufferDataPtr);
                    index++;
                }
                break;
            case { Class: EffectParameterClass.Struct }:
                var structParameters = TestHeaderParser.ParseParameters(value);
                foreach (var member in type.Members)
                {
                    if (structParameters.TryGetValue(member.Name, out var memberValue))
                        FillData(memberValue, member.Type, offset + member.Offset, cbufferDataPtr);
                }
                break;
            // Values in memory order (rows of a row_major matrix, columns of a column_major one), 16 bytes per row / column
            case { Class: EffectParameterClass.MatrixRows or EffectParameterClass.MatrixColumns, Type: EffectParameterType.Float }:
                var vectorSize = type.Class == EffectParameterClass.MatrixRows ? type.ColumnCount : type.RowCount;
                int matrixIndex = 0;
                foreach (var comp in TestHeaderParser.SplitArgs(value))
                {
                    *((float*)&cbufferDataPtr[offset + matrixIndex / vectorSize * 16 + matrixIndex % vectorSize * sizeof(float)]) = float.Parse(comp, NumberStyles.Float, CultureInfo.InvariantCulture);
                    matrixIndex++;
                }
                break;
            case { Class: EffectParameterClass.Vector }:
                int compIndex = 0;
                foreach (var comp in TestHeaderParser.SplitArgs(value))
                {
                    if (type.Type == EffectParameterType.Float)
                        *((float*)&cbufferDataPtr[offset + compIndex * sizeof(float)]) = float.Parse(comp, NumberStyles.Float, CultureInfo.InvariantCulture);
                    else if (type.Type is EffectParameterType.Int or EffectParameterType.Bool)
                        *((int*)&cbufferDataPtr[offset + compIndex * sizeof(int)]) = int.Parse(comp, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    else if (type.Type == EffectParameterType.UInt)
                        *((uint*)&cbufferDataPtr[offset + compIndex * sizeof(uint)]) = uint.Parse(comp, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    compIndex++;
                }
                break;
            // A bool takes 4 bytes in a cbuffer: 0 or 1
            case { Type: EffectParameterType.Int or EffectParameterType.Bool }:
                *((int*)&cbufferDataPtr[offset]) = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                break;
            case { Type: EffectParameterType.UInt }:
                *((uint*)&cbufferDataPtr[offset]) = uint.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                break;
            case { Type: EffectParameterType.Float }:
                *((float*)&cbufferDataPtr[offset]) = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                break;
            default:
                throw new NotImplementedException();
        }
    }

    protected static uint ParseColor(string value)
    {
        if (!value.StartsWith("#"))
            throw new NotSupportedException();

        var hexColor = value.Substring(1);
        uint color = uint.Parse(hexColor.Substring(0, 8), NumberStyles.HexNumber);
        color = (((color << 24) & 0xff000000) |
            ((color << 8) & 0xff0000) |
            ((color >> 8) & 0xff00) |
            ((color >> 24) & 0xff));
        return color;
    }
}
