// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using Xunit;
using Stride.Rendering;

namespace Stride.Engine.Tests
{
    /// <summary>
    /// A bool takes 4 bytes in a cbuffer, where the shader reads a uint: a <see cref="ParameterCollection"/> writes it as a 32-bit 1 or 0.
    /// The bytes of each slot start as 0xFF here, so a 1-byte write would leave the other 3 bytes set.
    /// </summary>
    [EffectKeys]
    public class ParameterCollectionBoolTest
    {
        public static readonly ValueParameterKey<bool> Flag = ParameterKeys.NewValue<bool>();
        public static readonly ValueParameterKey<bool> Flags = ParameterKeys.NewValue<bool>();
        public static readonly ValueParameterKey<bool> FlagOnByDefault = ParameterKeys.NewValue(true);

        [Fact]
        public void SetWritesFourBytes()
        {
            var parameters = new ParameterCollection();
            var accessor = parameters.GetAccessor(Flag);
            var offset = OffsetOf(parameters, Flag);
            Assert.Equal(4, parameters.DataValues.Length);

            Fill(parameters);
            parameters.Set(Flag, false);
            Assert.Equal(0u, ReadUInt(parameters, offset));
            Assert.False(parameters.Get(Flag));

            Fill(parameters);
            var value = true;
            parameters.Set(Flag, ref value);
            Assert.Equal(1u, ReadUInt(parameters, offset));
            Assert.True(parameters.Get(Flag));

            Fill(parameters);
            parameters.Set(accessor, false);
            Assert.Equal(0u, ReadUInt(parameters, offset));
        }

        [Fact]
        public void SetArrayWritesFourBytesPerElement()
        {
            var parameters = new ParameterCollection();
            parameters.GetAccessor(Flags, 3);
            var offset = OffsetOf(parameters, Flags);
            Fill(parameters);

            parameters.Set(Flags, new[] { false, true, false });
            Assert.Equal(new[] { 0u, 1u, 0u }, new[] { 0, 16, 32 }.Select(x => ReadUInt(parameters, offset + x)));
            Assert.Equal(new[] { false, true, false }, parameters.GetValues(Flags));

            Fill(parameters);
            var values = new[] { true, false };
            parameters.Set(Flags, 2, ref values[0]);
            Assert.Equal(new[] { 1u, 0u }, new[] { 0, 16 }.Select(x => ReadUInt(parameters, offset + x)));
        }

        // A value that another writer left in the slot reads as the shader reads it: any bit set is true
        [Fact]
        public void GetReadsTheWholeSlot()
        {
            var parameters = new ParameterCollection();
            parameters.GetAccessor(Flag);
            BitConverter.TryWriteBytes(parameters.DataValues.AsSpan(OffsetOf(parameters, Flag)), 0x100u);
            Assert.True(parameters.Get(Flag));
        }

        [Fact]
        public void DefaultValueWritesFourBytes()
        {
            var parameters = new ParameterCollection();
            parameters.GetAccessor(FlagOnByDefault);
            Assert.Equal(1u, ReadUInt(parameters, OffsetOf(parameters, FlagOnByDefault)));
            Assert.True(parameters.Get(FlagOnByDefault));
        }

        [Fact]
        public void CopyToCopiesFourBytes()
        {
            var source = new ParameterCollection();
            source.Set(Flag, false);
            var destination = new ParameterCollection();
            destination.GetAccessor(Flag);
            Fill(destination);

            source.CopyTo(Flag, destination, Flag);
            Assert.Equal(0u, ReadUInt(destination, OffsetOf(destination, Flag)));
        }

        private static void Fill(ParameterCollection parameters) => parameters.DataValues.AsSpan().Fill(0xFF);

        private static int OffsetOf(ParameterCollection parameters, ParameterKey key) => parameters.ParameterKeyInfos.Single(x => x.Key == key).Offset;

        private static uint ReadUInt(ParameterCollection parameters, int offset) => BitConverter.ToUInt32(parameters.DataValues, offset);
    }
}
