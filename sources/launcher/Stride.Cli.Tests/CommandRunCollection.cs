// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Cli.Tests;

// The tests that run a command set the current directory and the console of the process: one at a time.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CommandRunCollection
{
    public const string Name = "Command runs";
}
