// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;

namespace Stride.Core.Assets.Templates;

/// <summary>Where the template should be offered.</summary>
[Flags]
public enum TemplateOffer
{
    /// <summary>The template shouldn't be offered anywhere.</summary>
    None = 0,
    /// <summary>The template should be offered when creating a new Stride project.</summary>
    NewSolution = 1,
    /// <summary>The template should be offered when creating a new package for an existing solution.</summary>
    ExistingSolution = 2,
}
