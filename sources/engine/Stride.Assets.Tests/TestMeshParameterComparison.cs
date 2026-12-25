// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Models;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Xunit;
using System.Numerics;

namespace Stride.Assets.Tests;

/// <summary>
/// The import merges meshes whose parameters are the same: these tests check how it compares them.
/// </summary>
public class TestMeshParameterComparison
{
    private readonly ValueParameterKey<float> floatKey = ParameterKeys.NewValue<float>(name: "TestMeshParameterComparison.Float");
    private readonly ValueParameterKey<Vector2> vectorKey = ParameterKeys.NewValue<Vector2>(name: "TestMeshParameterComparison.Vector");
    private readonly ObjectParameterKey<object> objectKey = ParameterKeys.NewObject<object>(name: "TestMeshParameterComparison.Object");

    [Fact]
    public void ValuesThatDifferAfterTheirFirstByteDiffer()
    {
        // 1 and 1.5 have the same first byte in memory (0x00): only the bytes after it tell them apart
        var parameters0 = new ParameterCollection();
        parameters0.Set(floatKey, 1.0f);
        var parameters1 = new ParameterCollection();
        parameters1.Set(floatKey, 1.5f);

        Assert.False(ImportModelCommand.IsSubsetOf(parameters0, parameters1));
    }

    [Fact]
    public void ArraysThatDifferInTheirLastElementDiffer()
    {
        var parameters0 = new ParameterCollection();
        parameters0.Set(vectorKey, [new Vector2(1, 2), new Vector2(3, 4)]);
        var parameters1 = new ParameterCollection();
        parameters1.Set(vectorKey, [new Vector2(1, 2), new Vector2(3, 5)]);

        Assert.False(ImportModelCommand.IsSubsetOf(parameters0, parameters1));
    }

    [Fact]
    public void SameValuesAndObjectsAreASubset()
    {
        var shared = new object();
        var parameters0 = new ParameterCollection();
        parameters0.Set(vectorKey, [new Vector2(1, 2), new Vector2(3, 4)]);
        parameters0.Set(objectKey, shared);
        var parameters1 = new ParameterCollection();
        parameters1.Set(objectKey, shared);
        parameters1.Set(floatKey, 1.5f);
        parameters1.Set(vectorKey, [new Vector2(1, 2), new Vector2(3, 4)]);

        Assert.True(ImportModelCommand.IsSubsetOf(parameters0, parameters1));
        Assert.False(ImportModelCommand.IsSubsetOf(parameters1, parameters0));
    }

    [Fact]
    public void DifferentObjectsDiffer()
    {
        var parameters0 = new ParameterCollection();
        parameters0.Set(objectKey, new object());
        var parameters1 = new ParameterCollection();
        parameters1.Set(objectKey, new object());

        Assert.False(ImportModelCommand.IsSubsetOf(parameters0, parameters1));
    }
}
