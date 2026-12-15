// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;

using Stride.Core;
using Stride.Core.Diagnostics;

namespace Stride.AssetCompiler
{
    public class PackageBuilderOptions
    {
        public readonly LoggerResult Logger;

        public bool Verbose = false;
        public bool Debug = false;
        // The MSBuild task that runs the compiler gets the verbose lines too, prefixed with their level (StrideExecWithLogLevels).
        public bool LogLevelPrefixes { get; set; }
        // Shows the progress of the build, or null for none (a slave).
        internal IAssetBuildProgressDisplay ProgressDisplay { get; set; }
        // Upgrade verb only: skip the copy-on-write backup of files the in-place upgrade overwrites (on by default).
        public bool NoBackup { get; set; }
        // Upgrade verb only: write every asset in the current format, also the ones the upgrade did not change.
        public bool ResaveAll { get; set; }
        // Upgrade verb only: don't record in the projects the version a completed upgrade moved them to.
        public bool NoUpgradeRecord { get; set; }
        // Upgrade verb only: the file the upgrade report is written to, in Markdown, or null.
        public string UpgradeReportPath { get; set; }
        // Upgrade verb only: after a failed step, keep the files as the upgrade left them instead of putting them back.
        public bool KeepPartialUpgrade { get; set; }
        // Upgrade verb only: after a failed step, ask on the output whether to keep the files, and read the answer on the input.
        public bool AskOnUpgradeFailure { get; set; }
        // Upgrade verb only: upgrade the projects whose code steps can't run without them, instead of stopping their upgrade.
        public bool UpgradeWithoutCodeSteps { get; set; }
        // Upgrade verb only: when the code steps of projects can't run, ask on the output whether to upgrade them without them.
        public bool AskWithoutCodeSteps { get; set; }
        // Upgrade verb only: mark the upgrades kept unfinished as finished before the load, and upgrade.
        public bool MarkUpgradeFinished { get; set; }
        // Upgrade verb only: run again the project steps the upgrades kept unfinished left, and upgrade once none is left.
        public bool RetryUnfinishedUpgrade { get; set; }
        // Upgrade verb only: nothing to upgrade, only mark finished or retry the upgrades kept unfinished.
        public bool UnfinishedUpgradeOnly { get; set; }
        // Upgrade verb only: the version the upgrade starts from, over the version of the record, when the references are above it.
        public string UpgradeFromVersion { get; set; }
        // Upgrade verb only: put back the files of the last upgrade from its backups, and don't upgrade.
        public bool RevertUpgrade { get; set; }
        // This should not be a list
        public bool DisableAutoCompileProjects { get; set; }
        public string ProjectConfiguration { get; set; }
        public string OutputDirectory { get; set; }
        public string BuildDirectory { get; set; }
        public string SolutionFile { get; set; }
        public Guid PackageId { get; set; }
        public PlatformType Platform { get; set; }
        public string PackageFile { get; set; }
        public string PackageManifestFile { get; set; }
        public List<string> PackHostAssemblies = new List<string>();
        public string PackAssetNamespace { get; set; }
        public List<string> PackCompanionPackages = new List<string>();
        public string PackPackageKind { get; set; }
        public string PackPackageToolkit { get; set; }
        public string PackPackageVersion { get; set; }
        public string MSBuildUpToDateCheckFileBase { get; set; }
        public List<string> MonitorPipeNames = new List<string>();
        public bool EnableFileLogging;
        public string CustomLogFileName;
        public string SlavePipe;
        // Slave only: the master's crash run directory this slave writes its crashes into for the master to collect.
        public string CrashRunDirectory;
        // crash-adopt only: directory of createdump minidumps (Linux/macOS) to adopt into the crash store.
        public string NativeDumpDirectory;
        public Dictionary<string, string> Properties = new Dictionary<string, string>();
        public Dictionary<string, string> ExtraCompileProperties;


        public int ThreadCount = Environment.ProcessorCount;

        public string TestName;

        public PackageBuilderOptions(LoggerResult logger)
        {
            if (logger == null) throw new ArgumentNullException("logger");
            Logger = logger;
        }

        /// <summary>
        /// Gets the logger messages type depending on the current options
        /// </summary>
        public LogMessageType LoggerType
        {
            get { return Debug ? LogMessageType.Debug : (Verbose || LogLevelPrefixes ? LogMessageType.Verbose : LogMessageType.Info); }
        }

        /// <summary>
        /// This function indicate if the current builder options mean to execute a slave session
        /// </summary>
        /// <returns>true if the options mean to execute a slave session</returns>
        public bool IsValidForSlave()
        {
            return !string.IsNullOrEmpty(SlavePipe) && !string.IsNullOrEmpty(BuildDirectory);
        }

        /// <summary>
        /// Ensure every parameter is correct for a master execution. Throw an OptionException if a parameter is wrong
        /// </summary>
        /// <exception cref="Mono.Options.OptionException">This tool requires one input file.;filename
        /// or
        /// The given working directory \ + workingDir + \ does not exist.;workingdir</exception>
        public void ValidateOptions()
        {
            if (string.IsNullOrWhiteSpace(BuildDirectory))
                throw new ArgumentException("This tool requires a build path.", "build-path");

            try
            {
                BuildDirectory = Path.GetFullPath(BuildDirectory);
            }
            catch (Exception)
            {
                throw new ArgumentException("The provided path is not a valid path name.", "build-path");
            }

            if (SlavePipe == null)
            {
                if (!string.IsNullOrWhiteSpace(PackageManifestFile))
                {
                    if (!File.Exists(PackageManifestFile))
                        throw new ArgumentException("Build manifest [{0}] doesn't exist".ToFormat(PackageManifestFile), "packageManifestFile");
                }
                else if (string.IsNullOrWhiteSpace(PackageFile))
                {
                    if (string.IsNullOrWhiteSpace(SolutionFile) || PackageId == Guid.Empty)
                    {
                        throw new ArgumentException("This tool requires an input file (package, project, or .sdbuild manifest), or a --solution-file and --package-id.", "inputPackageFile");
                    }
                }
                else if (!File.Exists(PackageFile))
                {
                    throw new ArgumentException("Package file [{0}] doesn't exist".ToFormat(PackageFile), "inputPackageFile");
                }
            }
        }
    }
}
