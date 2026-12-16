// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Analysis;

/// <summary>
/// A package analysis provides methods to validate the integrity of a whole package.
/// </summary>
public sealed class PackageSessionAnalysis
{
    private readonly PackageAnalysisParameters parameters;

    /// <summary>
    /// Initializes a new instance of the <see cref="PackageSessionAnalysis" /> class.
    /// </summary>
    /// <param name="packageSession">The package session.</param>
    /// <param name="parameters">The parameters.</param>
    public PackageSessionAnalysis(PackageSession packageSession, PackageAnalysisParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(packageSession);
        ArgumentNullException.ThrowIfNull(parameters);
        Session = packageSession;
        this.parameters = (PackageAnalysisParameters)parameters.Clone();
        this.parameters.IsPackageCheckDependencies = true;
    }

    /// <summary>
    /// Gets the session.
    /// </summary>
    public PackageSession Session { get; }

    /// <summary>
    /// Gets the parameters.
    /// </summary>
    /// <value>The parameters.</value>
    public PackageAnalysisParameters Parameters
    {
        get
        {
            return parameters;
        }
    }

    /// <summary>
    /// Performs a wide package validation analysis.
    /// </summary>
    /// <returns>Result of the validation.</returns>
    public LoggerResult Run()
    {
        var results = new LoggerResult();
        Run(results);
        return results;
    }

    /// <summary>
    /// Performs a wide package validation analysis.
    /// </summary>
    /// <param name="log">The log to output the result of the validation.</param>
    public void Run(ILogger log)
    {
        ArgumentNullException.ThrowIfNull(log);

        foreach (var package in Session.LocalPackages)
        {
            var analysis = new PackageAnalysis(package, parameters);
            analysis.Run(log);
        }
    }
}
