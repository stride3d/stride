// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Shaders;

namespace Stride.Graphics.Tests
{
    /// <summary>
    ///   The key an <see cref="Effect"/> finds or creates for a member of a constant buffer has the type the shader key generator writes:
    ///   a uint vector has an IntN key, of the same bits.
    /// </summary>
    public class TestEffectValueKeys
    {
        [Theory]
        [InlineData(2, typeof(Int2))]
        [InlineData(3, typeof(Int3))]
        [InlineData(4, typeof(Int4))]
        public void UIntVectorKeyIsAnIntVector(int size, System.Type keyType)
        {
            var binding = UIntVector($"{nameof(TestEffectValueKeys)}.Created{size}", size);

            Effect.UpdateValueBindingKey(ref binding);

            Assert.Equal(typeof(ValueParameterKey<>).MakeGenericType(keyType), binding.KeyInfo.Key.GetType());
        }

        // The key the generator wrote for the member, not a second one of another type with the same name
        [Fact]
        public void UIntVectorFindsTheGeneratedKey()
        {
            var generated = (ValueParameterKey<Int4>)ParameterKeys.Merge(ParameterKeys.NewValue<Int4>(), typeof(TestEffectValueKeys), $"{nameof(TestEffectValueKeys)}.Generated");
            var binding = UIntVector(generated.Name, 4);
            binding.DefaultValue = new Int4(1, 2, 3, -1);

            Effect.UpdateValueBindingKey(ref binding);

            Assert.Same(generated, binding.KeyInfo.Key);
            Assert.Equal(new Int4(1, 2, 3, -1), generated.DefaultValueMetadataT.DefaultValue);
        }

        private static EffectValueDescription UIntVector(string name, int size) => new()
        {
            Type = new EffectTypeDescription { Class = EffectParameterClass.Vector, Type = EffectParameterType.UInt, RowCount = 1, ColumnCount = size, ElementSize = 4 },
            KeyInfo = new EffectParameterKeyInfo { KeyName = name },
            RawName = name,
            Size = 4 * size,
        };
    }
}
