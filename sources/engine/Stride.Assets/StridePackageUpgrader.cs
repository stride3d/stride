// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Stride.Core.Assets;
using Stride.Core;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Assets.Serializers;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Core.Storage;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;
using Stride.TextureConverter;
using Stride.Assets.Effect;
using Stride.Assets.Templates;
using Stride.Graphics;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.CodeAnalysis.CSharp;
using Stride.Core.Annotations;
using static Stride.Assets.CodeUpgrades;

namespace Stride.Assets
{
    [PackageUpgrader(new[] { "Stride.Foundation", "Stride.Core", "Stride.Engine" }, "4.0.0.0", CurrentVersion, Name = UpgraderName, HelpLinkFormat = "https://doc.stride3d.net/en/upgrade/{version}.html#{id}")]
    public partial class StridePackageUpgrader : CodePackageUpgrader
    {
        // Should match Stride.nupkg
        public const string CurrentVersion = StrideVersion.NuGetVersion;

        /// <summary>
        /// The name of this upgrader, which names the record of the Stride version a project was last upgraded to, or
        /// created with (see <see cref="PackageUpgrader.UpgradeRecordItem"/>).
        /// </summary>
        public const string UpgraderName = "Stride";

        public static readonly string DefaultGraphicsCompositorLevel9Url = "/Stride.Engine/DefaultGraphicsCompositorLevel9";
        public static readonly string DefaultGraphicsCompositorLevel10Url = "/Stride.Engine/DefaultGraphicsCompositorLevel10";

        public static readonly Guid DefaultGraphicsCompositorLevel9CameraSlot = new Guid("bbfef2cb-8c63-4cab-9caf-6ae48f44a8ba");
        public static readonly Guid DefaultGraphicsCompositorLevel10CameraSlot = new Guid("d0a6bf72-b3cd-4bd4-94ca-69952999d537");

        public static readonly Guid UpdatePlatformsTemplateId = new Guid("446B52D3-A6A8-4274-A357-736ADEA87321");

        /// <summary>
        /// Rewrites every <c>Stride.*</c> <c>PackageReference</c> in the csproj at
        /// <paramref name="csprojPath"/> to <see cref="CurrentVersion"/>, after renaming
        /// <c>xunit.runner.stride</c> to <c>Stride.XunitRunner</c>. Standalone — no
        /// <see cref="PackageSession"/> or <see cref="Stride.Core.Reflection.AssemblyContainer"/>
        /// involved. Common building block for fresh-template instantiation and legacy
        /// session-load paths.
        /// </summary>
        /// <returns>False when the project could not be changed (the failure is logged).</returns>
        public static bool UpgradeProjectVersions(string csprojPath, ILogger log)
        {
            ArgumentNullException.ThrowIfNull(csprojPath);
            try
            {
                var project = VSProjectHelper.LoadProject(csprojPath);
                var isDirty = false;

                foreach (var package in project.GetItems("PackageReference").ToList())
                {
                    // 4.5: the test runner package xunit.runner.stride was renamed Stride.XunitRunner; the version is set below
                    if (string.Equals(package.EvaluatedInclude, "xunit.runner.stride", StringComparison.OrdinalIgnoreCase))
                    {
                        package.Rename("Stride.XunitRunner");
                        isDirty = true;
                    }

                    if (IsSkippedPackage(package.EvaluatedInclude))
                        continue;

                    if (package.EvaluatedInclude.StartsWith("Stride.", StringComparison.Ordinal)
                        && package.GetMetadataValue("Version") != CurrentVersion)
                    {
                        package.SetMetadataValue("Version", CurrentVersion).Xml.ExpressedAsAttribute = true;
                        foreach (var metadata in package.Metadata)
                            metadata.Xml.ExpressedAsAttribute = true;
                        isDirty = true;
                    }
                }

                if (isDirty)
                    VSProjectHelper.Save(project);

                project.ProjectCollection.UnloadAllProjects();
                project.ProjectCollection.Dispose();
                return true;
            }
            catch (Exception e)
            {
                log.Error($"Unable to upgrade Stride.* PackageReference versions in [{Path.GetFileName(csprojPath)}]", e);
                return false;
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every <c>Stride.*</c> reference above <paramref name="fromVersion"/> goes back to it, and <c>Stride.XunitRunner</c> back
        /// to its name before 4.5. The references that steps above it add stay: those packages exist at every version an upgrade
        /// starts from, and the steps add them only when they are missing. A reference set in an imported file
        /// (<c>Directory.Build.props</c>) is shared with other projects, so the project is left as it is.
        /// </remarks>
        public override bool DowngradeProjectReferences(UFile projectFullPath, string fromVersion, UpgradeBackup backup, ILogger log)
        {
            var from = new PackageVersion(fromVersion);
            var projectPath = projectFullPath.ToOSPath();
            try
            {
                var project = VSProjectHelper.LoadProject(projectPath);
                try
                {
                    var references = project.GetItems("PackageReference")
                        .Where(x => x.EvaluatedInclude.StartsWith("Stride.", StringComparison.Ordinal) && !IsSkippedPackage(x.EvaluatedInclude))
                        .Where(x => PackageVersion.TryParse(x.GetMetadataValue("Version"), out var version) && version.Version > from.Version)
                        .ToList();
                    if (references.Count == 0 || references.Any(x => x.IsImported || x.GetMetadata("Version").IsImported))
                        return false;

                    foreach (var reference in references)
                    {
                        if (from.Version < new System.Version(4, 5) && string.Equals(reference.EvaluatedInclude, "Stride.XunitRunner", StringComparison.OrdinalIgnoreCase))
                            reference.Rename("xunit.runner.stride");
                        reference.SetMetadataValue("Version", fromVersion).Xml.ExpressedAsAttribute = true;
                    }
                    backup?.Snapshot(projectPath);
                    VSProjectHelper.Save(project);
                    return true;
                }
                finally
                {
                    project.ProjectCollection.UnloadAllProjects();
                    project.ProjectCollection.Dispose();
                }
            }
            catch (Exception e)
            {
                log.Error($"Unable to put the Stride references of [{Path.GetFileName(projectPath)}] back to version [{fromVersion}]", e);
                return false;
            }
        }

        /// <inheritdoc/>
        /// <remarks>Every <c>Stride.*</c> reference, as a game references the packages of one build.</remarks>
        public override bool PinProjectReferences(UFile projectFullPath, string fromVersion, string version, UpgradeBackup backup, ILogger log)
            => SetPackageReferences(projectFullPath, x => x.StartsWith("Stride.", StringComparison.Ordinal) && !IsSkippedPackage(x), fromVersion, version, backup, log);

        /// <summary>
        /// Declares the Roslyn-driven source-code migrations. Names are literal strings frozen at
        /// authoring time (never <c>nameof</c>) so a later engine refactor can't retarget an old gate.
        /// The runner resolves these symbols against the from-version closure and rewrites every
        /// reference; the per-version gate decides which run.
        /// </summary>
        public override void DeclareUpgrades(UpgradeRegistry registry)
        {
            // 4.4: PixelFormat members IsSRgb/IsHDR/Is32bppWithAlpha/SizeInBytes changed from extension
            // methods to (extension) properties (fmt.IsSRgb() -> fmt.IsSRgb).
            registry.Code("4.4.0.0",
            [
                Rewrite("Read the `PixelFormat` helpers `IsSRgb`, `IsHDR`, `Is32bppWithAlpha` and `SizeInBytes` as properties",
                    MethodToProperty("Stride.Graphics.PixelFormatExtensions", "IsSRgb"),
                    MethodToProperty("Stride.Graphics.PixelFormatExtensions", "IsHDR"),
                    MethodToProperty("Stride.Graphics.PixelFormatExtensions", "Is32bppWithAlpha"),
                    MethodToProperty("Stride.Graphics.PixelFormatExtensions", "SizeInBytes")),

                // 4.4: IndexBufferBinding constructor parameter `count` was renamed `indexCount`,
                // breaking named arguments at call sites (#3249).
                Rewrite(
                    ParameterRename("Stride.Graphics.IndexBufferBinding", ".ctor", "count", "indexCount")),

                // 4.4: the memory helpers of Stride.Core.Utilities moved to Stride.Core.MemoryUtilities,
                // some renamed along with their parameters (#1715).
                Rewrite("Move the memory helpers of `Utilities` to `MemoryUtilities`",
                    StaticMemberMove("Stride.Core.Utilities", "CopyWithAlignmentFallback", "Stride.Core.MemoryUtilities"),
                    StaticMemberMove("Stride.Core.Utilities", "Clear", "Stride.Core.MemoryUtilities"),
                    StaticMemberMove("Stride.Core.Utilities", "Swap", "Stride.Core.MemoryUtilities"),
                    StaticMemberMove("Stride.Core.Utilities", "AllocateMemory", "Stride.Core.MemoryUtilities", "Allocate"),
                    StaticMemberMove("Stride.Core.Utilities", "AllocateClearedMemory", "Stride.Core.MemoryUtilities", "AllocateCleared"),
                    StaticMemberMove("Stride.Core.Utilities", "FreeMemory", "Stride.Core.MemoryUtilities", "Free"),
                    StaticMemberMove("Stride.Core.Utilities", "IsMemoryAligned", "Stride.Core.MemoryUtilities", "IsAligned"),
                    ParameterRename("Stride.Core.Utilities", "AllocateMemory", "align", "alignment"),
                    ParameterRename("Stride.Core.Utilities", "AllocateClearedMemory", "align", "alignment"),
                    ParameterRename("Stride.Core.Utilities", "IsMemoryAligned", "align", "alignment"),
                    ParameterRename("Stride.Core.Utilities", "IsMemoryAligned", "memoryPtr", "memoryAddress")),

                // 4.4: a lost graphics device is no longer recovered, so the reload hooks are gone:
                // Buffer.RecreateWith returned its receiver, Reload and the DeviceReset events had no
                // other use than being assigned or subscribed to.
                Rewrite("Remove the uses of the graphics device reload and reset hooks",
                    FluentCallRemove("Stride.Graphics.Buffer", "RecreateWith"),
                    AssignmentRemove("Stride.Graphics.GraphicsResourceBase", "Reload"),
                    AssignmentRemove("Stride.Graphics.IGraphicsDeviceService", "DeviceReset"),
                    AssignmentRemove("Stride.Graphics.IGraphicsDeviceService", "DeviceResetting"),
                    AssignmentRemove("Stride.Games.GraphicsDeviceManager", "DeviceReset"),
                    AssignmentRemove("Stride.Games.GraphicsDeviceManager", "DeviceResetting")),

                // 4.4: SharpDX and SharpFont were dropped, Vortice no longer flows to game projects,
                // and Stride.Core.Shaders was retired by the sdsl rewrite; their leftover (unused)
                // using directives would no longer compile (#3249).
                RemoveUnusedUsings("SharpDX", "SharpFont", "Vortice", "Stride.Core.Shaders"),
            ]);

            registry.Code("4.5.0.0",
            [
                // 4.5: audio left Stride.Engine for the optional Stride.Audio package; Game.Audio is an extension property
                // there (a bare `Audio` in a game needs `this.` and the using) and a script reaches it as Game.Audio.
                Rewrite("Use `Game.Audio` as an extension member of `Stride.Audio`",
                    MemberToExtension("Stride.Engine.Game", "Audio", "Stride.Audio"),
                    MemberToExtension("Stride.Engine.ScriptComponent", "Audio", "Stride.Audio", throughMember: "Game")),

                // 4.5: the assembly processor no longer names hand-written parameter keys; a source generator does, for
                // the types marked [EffectKeys] (#3584). A type left without it still compiles, and its keys have no name.
                AddAttributeToStaticFieldHolders("Stride.Rendering.ParameterKey", "Stride.Rendering.EffectKeysAttribute") with { MayChangeBehaviour = true },

                // 4.5: the assembly processor no longer pools the delegates passed to the Dispatcher; its callbacks take
                // their captures as a state, in a static lambda (#3680).
                DispatcherCallbacksToStaticLambdas(),
            ]);

            registry.Code("4.5.1.0",
            [
                // 4.5.1: CommandList members that only some graphics APIs had are gone (#3858):
                // UnsetRenderTargets becomes ResetTargets, which unbinds the same targets and also forgets them;
                // ResetQueryPool had nothing to do (Vulkan resets a pool itself, Direct3D 12's was empty);
                // SetStreamTargets bound buffers no shader could write since 4.4 (SDSL0170).
                Rewrite("Replace the `CommandList` members that only some graphics APIs had",
                    MemberRename("Stride.Graphics.CommandList", "UnsetRenderTargets", "ResetTargets"),
                    FluentCallRemove("Stride.Graphics.CommandList", "ResetQueryPool"),
                    FluentCallRemove("Stride.Graphics.CommandList", "SetStreamTargets")),
            ]);

            registry.Code("4.5.2.0",
            [
                // 4.5.2: Bepu's MaxStepPerFrame was replaced by MaximumTimeSpanToProcess (no 1:1 mapping)
                Rewrite(AssignmentRemove("Stride.BepuPhysics.BepuSimulation", "MaxStepPerFrame")),
            ]);

            registry.Code("4.5.3.0",
            [
                // 4.5.3: input devices hold their capture state, so a device that implements the input interfaces itself
                // rather than through an engine base class needs one.
                InterfaceMemberAdd("Stride.Input.IInputDevice", "public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();", "Stride.Input"),

                // 4.5.3: GamePadDeviceBase.State is no longer virtual, so that it can hide a captured gamepad;
                // custom gamepads provide their state through RawState instead.
                PropertyOverrideRename("Stride.Input.GamePadDeviceBase", "State", "RawState", SyntaxKind.ProtectedKeyword),
            ]);

            registry.Code("4.5.4.0",
            [
                // 4.5.4: the TouchController queries are no longer virtual, so that they can hide a captured controller;
                // custom backends provide their input through the raw members instead.
                Combine("Move the overrides of the `TouchController` queries to their `protected` raw members, such as `Trigger` to `RawTrigger`",
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "Trigger", "RawTrigger", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "Grip", "RawGrip", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "IndexPointing", "RawIndexPointing", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "IndexResting", "RawIndexResting", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "ThumbUp", "RawThumbUp", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "ThumbResting", "RawThumbResting", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "ThumbAxis", "RawThumbAxis", SyntaxKind.ProtectedKeyword),
                    PropertyOverrideRename("Stride.VirtualReality.TouchController", "ThumbstickAxis", "RawThumbstickAxis", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsPressedDown", "IsRawPressedDown", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsPressed", "IsRawPressed", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsPressReleased", "IsRawPressReleased", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsTouchedDown", "IsRawTouchedDown", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsTouched", "IsRawTouched", SyntaxKind.ProtectedKeyword),
                    MethodOverrideRename("Stride.VirtualReality.TouchController", "IsTouchReleased", "IsRawTouchReleased", SyntaxKind.ProtectedKeyword)),
            ]);

            registry.Code("4.5.10.0",
            [
                // 4.5.10: VR left Stride.Engine for the optional Stride.VirtualReality package: Game.VRDeviceSystem and
                // ForwardRenderer.VRSettings are extension properties there, and the compositing types moved to its namespace.
                Rewrite("Use `Game.VRDeviceSystem` and `ForwardRenderer.VRSettings` as extension members of `Stride.VirtualReality`",
                    MemberToExtension("Stride.Engine.Game", "VRDeviceSystem", "Stride.VirtualReality"),
                    MemberToExtension("Stride.Rendering.Compositing.ForwardRenderer", "VRSettings", "Stride.VirtualReality")),
                Rewrite("Move the VR compositing types to `Stride.VirtualReality`, and rename `VRRendererSettings` to `VRHeadsetProvider`",
                    TypeRename("Stride.Rendering.Compositing.VRRendererSettings", "Stride.VirtualReality.VRHeadsetProvider"),
                    TypeRename("Stride.Rendering.Compositing.VRDeviceDescription", "Stride.VirtualReality.VRDeviceDescription"),
                    TypeRename("Stride.Rendering.Compositing.VROverlayRenderer", "Stride.VirtualReality.VROverlayRenderer")),

                // 4.5.10: the Oculus API is gone; Meta's runtime implements OpenXR.
                Rewrite("Use `VRApi.OpenXR` in place of `VRApi.Oculus`, whose API is gone",
                    MemberRename("Stride.VirtualReality.VRApi", "Oculus", "OpenXR")) with { MayChangeBehaviour = true },
            ]);

            // 4.6.1: Vector2, Vector3, Vector4, Quaternion, Matrix and Plane are the System.Numerics types.
            registry.Code("4.6.1.0", [MathTypesToSystemNumerics()]);

            // 4.6.2: the functions of the math types that stayed return their result, and take no ref.
            registry.Code("4.6.2.0", [BoundingTypesAndColorsReturnTheirResult()]);

            string[] textureTypes = ["Stride.Graphics.Texture", "Stride.Graphics.TextureDescription"];
            registry.Code("4.6.3.0",
            [
                // 4.6.3: GraphicsResourceUsage became CpuAccess, which says how the CPU reaches the memory of a resource.
                // Immutable merged into None with Default, so a test of Immutable alone stays, for the compile error; so do
                // uses as numbers, as the values moved. A Dynamic Texture becomes None, which SetData writes, where the value
                // certainly goes to a Texture, as only Direct3D 11 makes a dynamic Texture; elsewhere Write.
                Rewrite("Replace `GraphicsResourceUsage` with `CpuAccess`: `Default` and `Immutable` become `None`, `Dynamic` becomes `None` for a Texture and `Write` otherwise, and `Staging` becomes `Read` except for a Texture, where it stays for the compile error",
                    TypeRename("Stride.Graphics.GraphicsResourceUsage", "CpuAccess"),
                    EnumMemberRename("Stride.Graphics.GraphicsResourceUsage", "Default", "None"),
                    EnumMemberRename("Stride.Graphics.GraphicsResourceUsage", "Dynamic", "None", onlyFor: textureTypes),
                    EnumMemberRename("Stride.Graphics.GraphicsResourceUsage", "Dynamic", "Write", exceptFor: textureTypes),
                    // No CpuAccess gives a staging Texture: the CPU reads a Texture through a Buffer
                    EnumMemberRename("Stride.Graphics.GraphicsResourceUsage", "Staging", "Read", exceptFor: textureTypes),
                    MemberRename("Stride.Graphics.BufferDescription", "Usage", "CpuAccess", leaveNumericUses: true),
                    MemberRename("Stride.Graphics.TextureDescription", "Usage", "CpuAccess", leaveNumericUses: true),
                    MemberRename("Stride.Graphics.Buffer", "Usage", "CpuAccess", leaveNumericUses: true),
                    MemberRename("Stride.Graphics.Texture", "Usage", "CpuAccess", leaveNumericUses: true),
                    MemberRename("Stride.Graphics.Data.BufferData", "Usage", "CpuAccess", leaveNumericUses: true),
                    ParameterRename("Stride.Graphics.BufferDescription", ".ctor", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Argument", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Constant", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Index", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Raw", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Typed", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Buffer+Vertex", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "New", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "New1D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "New2D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "New3D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "NewCube", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.Texture", "Load", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.TextureDescription", "New1D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.TextureDescription", "New2D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.TextureDescription", "New3D", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.TextureDescription", "NewCube", "usage", "cpuAccess"),
                    ParameterRename("Stride.Graphics.TextureDescription", "FromDescription", "usage", "cpuAccess"),
                    ParameterRename("Stride.Rendering.RendererCoreBase", "NewScopedTypedBuffer", "usage", "cpuAccess"),
                    // Last: it removes switch labels and arms that hold edits of the rewrites above
                    EnumMemberRename("Stride.Graphics.GraphicsResourceUsage", "Immutable", "None", mergedWith: "Default")),

                // 4.6.3: with Immutable gone, a cloneable description is the description itself.
                Rewrite(FluentCallRemove("Stride.Graphics.TextureDescription", "ToCloneableDescription")),

                // 4.6.3: the BufferPool of a ResourceGroupAllocator takes its memory from CommandList.AllocateTransient: no
                // allocator. BufferPool itself is internal now, so its own uses don't compile any more: no rewrite for them.
                Rewrite("Remove the `allocator` argument of the `ResourceGroupAllocator` constructor",
                    ArgumentRemove("Stride.Graphics.ResourceGroupAllocator", ".ctor", "allocator")),
            ]);

            // Structural csproj migrations, gated by the version each change landed at. Run against the
            // NEW-version project (after the reference bump) by UpgradeBeforeAssembliesLoaded.
            registry.Project("4.1.0.0", "Target .NET 6, and remove the `Stride` reference of Linux and macOS executables", UpgradeProjectTo41);
            registry.Project("4.2.0.0", "Target .NET 8 instead of .NET 6", UpgradeProjectTo42);
            registry.Project("4.3.0.0", "Target .NET 10 instead of .NET 8", UpgradeProjectTo43);
            registry.Project("4.4.0.0", "Reference `Stride.AssetCompiler`, and rename the generated `.sdsl.cs` and `.sdfx.cs` files to `.bak`", UpgradeProjectTo44);
            registry.Project("4.4.2.0", "Declare effects with `effect` instead of `shader` in `.sdfx` files", UpgradeEffectShaderKeywords);
            registry.Project("4.5.0.0", "Add a `Stride.Audio` reference, since audio left `Stride.Engine`", UpgradeProjectTo45);
            registry.Project("4.5.0.0", "Add the plugin packages whose assets the project has", AddPluginPackageReferences);
            registry.Project("4.5.5.0", "Change the `osx-x64` runtime of macOS projects to `osx-arm64`", UpgradeMacOSToArm64);
            registry.Project("4.5.7.0", "Raise the minimum Android version (`SupportedOSPlatformVersion`) of Android projects to Android 13 (API 33)", UpgradeAndroidToApi33);
            registry.Project("4.5.8.0", "Give an executable that names no platform the platform of the machine that upgrades it (`net10.0-windows` on Windows), since such an executable now runs on every desktop OS, with Vulkan only", UpgradePortableExecutable);
            registry.Project("4.5.9.0", "Set `StrideContainsAssetTypes` on a library that targets Windows only, since the asset compiler and Game Studio now load such a library only when it asks for it", UpgradeWindowsOnlyLibrary);
            registry.Project("4.5.10.0", "Add a `Stride.VirtualReality` reference to a project that uses VR, since VR left `Stride.Engine`", UpgradeVirtualRealityPackage);
            registry.Project("4.5.11.0", "Declare the textures, samplers and buffers of a `cbuffer` block in an `rgroup` of the same name in `.sdsl` files", UpgradeResourcesInCBuffers);
            registry.Project("4.5.12.0", "Write `SamplerState` in place of the types `sampler` and `Sampler` in `.sdsl` files", UpgradeSamplerTypes);
        }

        private static bool IsSkippedPackage(string packageName)
        {
            for (int i = 0; i < StridePackagesToSkipUpgrade.PackageNames.Length; i++)
            {
                if (packageName.StartsWith(StridePackagesToSkipUpgrade.PackageNames[i])
                    || StridePackagesToSkipUpgrade.PackageNames[i].Equals(packageName))
                {
                    return true;
                }
            }
            return false;
        }

        // Bump every Stride.* PackageReference to the current version (also used standalone by the
        // fresh-template path). The base then runs the gated r.Project structural migrations.
        protected override bool UpgradeProjectReferences(UFile projectFullPath, ILogger log)
        {
            return UpgradeProjectVersions(projectFullPath.ToOSPath(), log);
        }

        [CanBeNull]
        private static ProjectProperty GetTargetFramework(Project project)
        {
            var tfm = project.GetProperty("TargetFramework");
            if (tfm is null || tfm.IsGlobalProperty)
                tfm = project.GetProperty("TargetFrameworks");

            return tfm is null || tfm.IsGlobalProperty ? null : tfm;
        }

        // A value that the project or its own imports set, not a default of the .NET SDK, of MSBuild, or of the packages the
        // project restored before the upgrade (such as the targets of the old Stride packages)
        private static bool IsSetByProject(Project project, string name)
        {
            var property = project.GetProperty(name);
            if (property is null || property.EvaluatedValue.Length == 0)
                return false;
            if (property.Xml is null)
                return property.IsGlobalProperty || property.IsEnvironmentProperty;

            var file = property.Xml.ContainingProject.FullPath;
            return !new[] { "NuGetPackageRoot", "NetCoreRoot", "MSBuildExtensionsPath" }
                .Select(project.GetPropertyValue)
                .Any(root => root.Length > 0 && file.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        // 4.1: drop the old Stride ref from Linux/macOS executables (no longer needed for runtime.json),
        // and bump net4.x/net5/netstandard2.0 to net6.0.
        private static void UpgradeProjectTo41(ProjectUpgradeContext context)
        {
            var project = context.Project;
            var solutionProject = context.SolutionProject;

            // Remove Stride reference for older executable projects (it was necessary in the past due to runtime.json)
            if (solutionProject.Type == ProjectType.Executable
                && (solutionProject.Platform == PlatformType.macOS || solutionProject.Platform == PlatformType.Linux))
            {
                var strideReference = project.GetItems("PackageReference").FirstOrDefault(x => x.EvaluatedInclude == "Stride");
                if (strideReference != null)
                {
                    project.RemoveItem(strideReference);
                    context.IsDirty = true;
                }
            }

            var tfm = project.GetProperty("TargetFramework");
            if (tfm != null)
            {
                // Library
                if (tfm.EvaluatedValue == "netstandard2.0"
                    || (tfm.EvaluatedValue.StartsWith("net4", StringComparison.Ordinal) && solutionProject.Type == ProjectType.Library))
                {
                    tfm.UnevaluatedValue = "net6.0";
                    context.IsDirty = true;
                    project.ReevaluateIfNecessary();
                }
                // Executable
                else if ((tfm.EvaluatedValue.StartsWith("net4", StringComparison.Ordinal) || tfm.EvaluatedValue.StartsWith("net5", StringComparison.Ordinal)) && solutionProject.Type == ProjectType.Executable)
                {
                    tfm.UnevaluatedValue = solutionProject.Platform == PlatformType.Windows ? "net6.0-windows" : "net6.0";
                    context.IsDirty = true;
                    project.ReevaluateIfNecessary();
                }
            }
        }

        // 4.2: bump net6 to net8.
        internal static void UpgradeProjectTo42(ProjectUpgradeContext context) => UpgradeTargetFrameworks(context, "net6", "net8.0");

        // 4.3: bump net8 to net10.
        internal static void UpgradeProjectTo43(ProjectUpgradeContext context) => UpgradeTargetFrameworks(context, "net8", "net10.0");

        // Moves each `oldPrefix` entry of the target frameworks to `version`. In a library, the entry loses its platform, as the
        // Game library of the templates targets a plain `version` on every platform. In an executable, the entry keeps its
        // platform (`-windows`, `-android`, `-ios`), and an entry without one gets `-windows` on Windows.
        private static void UpgradeTargetFrameworks(ProjectUpgradeContext context, string oldPrefix, string version)
        {
            var project = context.Project;
            var solutionProject = context.SolutionProject;
            if (GetTargetFramework(project) is not { } tfm)
                return;

            var entries = tfm.EvaluatedValue.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!entries.Any(x => x.StartsWith(oldPrefix, StringComparison.Ordinal)))
                return;

            tfm.UnevaluatedValue = string.Join(';', entries.Select(UpgradeEntry).Distinct());
            context.IsDirty = true;
            project.ReevaluateIfNecessary();

            string UpgradeEntry(string entry)
            {
                if (!entry.StartsWith(oldPrefix, StringComparison.Ordinal))
                    return entry;
                if (solutionProject.Type == ProjectType.Library)
                    return version;

                var platformStart = entry.IndexOf('-');
                return platformStart >= 0 ? version + entry[platformStart..]
                    : solutionProject.Platform == PlatformType.Windows ? version + "-windows"
                    : version;
            }
        }

        // 4.4: rename the asset-compiler PackageReference (Stride.Core.Assets.CompilerApp -> Stride.AssetCompiler)
        // and retire the on-disk .sdsl.cs/.sdfx.cs siblings now produced by the Roslyn source generator into obj/.
        internal static void UpgradeProjectTo44(ProjectUpgradeContext context)
        {
            var project = context.Project;
            var log = context.Log;

            // Asset compiler package was renamed Stride.Core.Assets.CompilerApp -> Stride.AssetCompiler.
            // Also normalize its asset flow to build;buildTransitive: the reference lives on the Game
            // library, and the build targets only reach the executable (which actually compiles assets)
            // when they propagate transitively. Drop the inert PrivateAssets (the package ships no
            // contentfiles/analyzers).
            foreach (var compilerRef in project.Xml.ItemGroups
                .SelectMany(g => g.Items)
                .Where(x => x.ItemType == "PackageReference"
                    && (x.Include == "Stride.Core.Assets.CompilerApp" || x.Include == "Stride.AssetCompiler"))
                .ToArray())
            {
                // A retry runs the step again on the reference it already changed: then it changes nothing
                if (compilerRef.Include == "Stride.Core.Assets.CompilerApp")
                {
                    compilerRef.Include = "Stride.AssetCompiler";
                    context.IsDirty = true;
                }

                var includeAssets = compilerRef.Metadata.FirstOrDefault(m => m.Name == "IncludeAssets");
                if (includeAssets == null)
                {
                    compilerRef.AddMetadata("IncludeAssets", "build;buildTransitive", true);
                    context.IsDirty = true;
                }
                else if (includeAssets.Value != "build;buildTransitive")
                {
                    includeAssets.Value = "build;buildTransitive";
                    context.IsDirty = true;
                }

                var privateAssets = compilerRef.Metadata.FirstOrDefault(m => m.Name == "PrivateAssets");
                if (privateAssets != null)
                {
                    compilerRef.RemoveChild(privateAssets);
                    context.IsDirty = true;
                }
            }

            // .sdsl/.sdfx generated C# now comes from a Roslyn source generator into obj/, so rename any
            // on-disk siblings to .bak (recoverable, inert in build) and strip leftover csproj items /
            // Generator metadata. The renames happen once the step returned.
            var projectDir = context.ProjectFullPath.GetFullDirectory().ToOSPath();
            int renamedCount = 0;
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                if (!(file.EndsWith(".sdsl.cs", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".sdfx.cs", StringComparison.OrdinalIgnoreCase)))
                    continue;

                // Skip build output (Roslyn-generated copies live in obj/, copies may be staged in bin/) and backups
                var rel = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                if (IsBuildOutputOrBackup(rel))
                    continue;

                context.MoveFile(file, file + ".bak", $"Renamed legacy generated shader file: {rel} -> {rel}.bak");
                renamedCount++;
            }

            // Strip leftover csproj item nodes referencing .sdsl.cs / .sdfx.cs paths
            foreach (var item in project.Xml.ItemGroups
                .SelectMany(g => g.Items)
                .Where(x =>
                {
                    var path = x.Include ?? x.Update ?? string.Empty;
                    return path.EndsWith(".sdsl.cs", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".sdfx.cs", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray())
            {
                item.Parent.RemoveChild(item);
                context.IsDirty = true;
            }

            // Strip obsolete Generator/LastGenOutput metadata from .sdsl/.sdfx items.
            // Walk the project XML directly — project.Items returns evaluated items
            // (including ones from imported SDK props), which can't be mutated.
            foreach (var item in project.Xml.ItemGroups
                .SelectMany(g => g.Items)
                .Where(x =>
                {
                    var path = x.Include ?? x.Update ?? string.Empty;
                    return path.EndsWith(".sdsl", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".sdfx", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray())
            {
                foreach (var metadata in item.Metadata.ToArray())
                {
                    if (metadata.Name == "Generator" || metadata.Name == "LastGenOutput")
                    {
                        item.RemoveChild(metadata);
                        context.IsDirty = true;
                    }
                }
            }

            if (renamedCount > 0)
                log.Info($"Renaming {renamedCount} legacy generated shader file(s) to .bak. The Roslyn source generator now produces these into obj/. Delete the .bak files when you've verified the upgrade.");
        }

        // 4.5: Stride.Engine no longer depends on Stride.Audio (an optional package now): a project that had audio
        // through the engine keeps it with a reference of its own, shaped like its Stride.Engine one.
        internal static void UpgradeProjectTo45(ProjectUpgradeContext context)
        {
            var project = context.Project;
            WarnIfBelowCSharp14(context, "Game.Audio is now an extension property", "Services.GetService<AudioSystem>()");

            var packageReferences = project.Xml.ItemGroups.SelectMany(g => g.Items).Where(x => x.ItemType == "PackageReference").ToArray();
            if (packageReferences.Any(x => string.Equals(x.Include, "Stride.Audio", StringComparison.OrdinalIgnoreCase))
                || project.GetItems("PackageReference").Any(x => string.Equals(x.EvaluatedInclude, "Stride.Audio", StringComparison.OrdinalIgnoreCase)))
                return;

            var engineReference = packageReferences.FirstOrDefault(x => string.Equals(x.Include, "Stride.Engine", StringComparison.OrdinalIgnoreCase));
            if (engineReference != null)
            {
                AddPackageReference(context, engineReference, "Stride.Audio", "audio is no longer part of Stride.Engine; remove it if this project does not use audio");
            }
            else if (project.GetItems("PackageReference").Any(x => string.Equals(x.EvaluatedInclude, "Stride.Engine", StringComparison.OrdinalIgnoreCase)))
            {
                // Stride.Engine comes from an imported file (Directory.Build.props): no reference to copy. A project that
                // gets it through a project reference gets audio the same way.
                context.UnitFailed(context.ProjectFullPath.ToOSPath(), "audio is no longer part of Stride.Engine, which this project gets from an imported file: if it uses audio, add a Stride.Audio reference where it gets Stride.Engine.");
            }
        }

        // Adds a package reference after the template one, with the same condition and metadata (version, assets)
        private static void AddPackageReference(ProjectUpgradeContext context, ProjectItemElement template, string packageId, string reason)
        {
            var reference = template.ContainingProject.CreateItemElement("PackageReference", packageId);
            template.Parent.InsertAfterChild(reference, template);
            reference.Condition = template.Condition;
            foreach (var metadata in template.Metadata)
                reference.AddMetadata(metadata.Name, metadata.Value, metadata.ExpressedAsAttribute);
            context.IsDirty = true;
            context.Log.Info($"Added the {packageId} package reference: {reason}.");
        }

        // Warns a project that sets a LangVersion below C# 14, which extension members need. The default of an old framework
        // (C# 10 for net6.0) is not the project's choice: it gets C# 14 on net10.0.
        private static void WarnIfBelowCSharp14(ProjectUpgradeContext context, string change, string instead)
        {
            var languageVersion = context.Project.GetPropertyValue("LangVersion");
            if (IsSetByProject(context.Project, "LangVersion") && double.TryParse(languageVersion, NumberStyles.Float, CultureInfo.InvariantCulture, out var version) && version < 14)
                context.Log.Warning($"[{context.ProjectFullPath.GetFileName()}] sets LangVersion {languageVersion}: {change}, and extension members need C# 14. Raise LangVersion, or use {instead} instead.");
        }

        // The asset file extensions whose asset types a plugin package's Assets companion holds, with that package:
        // Stride.Assets held them before 4.5, so a project could have such assets without referencing the package.
        private static readonly (string Extension, string PackageId)[] PluginAssetExtensions =
        [
            (".sdhull", "Stride.BepuPhysics"),
            (".sdvid", "Stride.Video"),
            (".sdphy", "Stride.Physics"),
            (".sdhmap", "Stride.Physics"),
            (".sdnavmesh", "Stride.Navigation"), // its runtime type; Stride.Navigation brings Stride.Physics, whose Assets package holds the asset
            (".sdss4s", "Stride.SpriteStudio.Runtime"),
            (".sdss4a", "Stride.SpriteStudio.Runtime"),
            (".sdsnd", "Stride.Audio"),
            (".sduipage", "Stride.UI"),
            (".sduilib", "Stride.UI"),
        ];

        /// <summary>
        /// The ID of the upgrade step that adds the plugin packages whose assets a project has.
        /// </summary>
        public const string PluginPackagesStepId = "Stride-4.5.0-P2";

        // 4.5: a project with assets of a plugin package it does not reference gets that package, shaped like its
        // Stride.Engine reference, so those assets keep loading and compiling.
        internal static void AddPluginPackageReferences(ProjectUpgradeContext context)
        {
            var project = context.Project;
            var packageReferences = project.Xml.ItemGroups.SelectMany(g => g.Items).Where(x => x.ItemType == "PackageReference").ToArray();
            var engineReference = packageReferences.FirstOrDefault(x => string.Equals(x.Include, "Stride.Engine", StringComparison.OrdinalIgnoreCase));
            // The assets are in the asset folders of the project's .sdpkg (../Assets/Shared in the template layout)
            var assetFolders = context.SolutionProject is { IsImplicitProject: false } solutionProject
                ? solutionProject.Package.GetDistinctAssetFolderPaths().Select(x => x.ToOSPath()).ToList()
                : [context.ProjectFullPath.GetFullDirectory().ToOSPath()];
            // The references of imported files count, so that a retry finds the packages added there by hand
            var evaluatedPackages = project.GetItems("PackageReference").Select(x => x.EvaluatedInclude).ToList();
            var missingPackages = FindMissingPluginPackages(assetFolders, packageReferences.Select(x => x.Include).Concat(evaluatedPackages)).ToList();
            if (engineReference == null)
            {
                if (missingPackages.Count == 0)
                    return;
                // Stride.Engine comes from an imported file (Directory.Build.props): no reference to copy. Through a project
                // reference, the referenced project may bring the packages.
                if (evaluatedPackages.Contains("Stride.Engine", StringComparer.OrdinalIgnoreCase))
                    context.UnitFailed(context.ProjectFullPath.ToOSPath(), $"the project has assets of the {string.Join(", ", missingPackages)} package(s), which Stride.Assets no longer holds, and gets Stride.Engine from an imported file: add them where it gets Stride.Engine.");
                else
                    context.Log.Warning($"The project has assets of the {string.Join(", ", missingPackages)} package(s), which Stride.Assets no longer holds, but no Stride.Engine reference in its project file to add them next to: add them where the project gets Stride.Engine.");
                return;
            }

            foreach (var packageId in missingPackages)
                AddPackageReference(context, engineReference, packageId, "the project has assets of its types, which Stride.Assets no longer holds");
        }

        /// <summary>
        /// The plugin packages owning the asset files under <paramref name="folders"/> (build output and backups excluded) that
        /// <paramref name="referencedPackages"/> lacks.
        /// </summary>
        internal static IEnumerable<string> FindMissingPluginPackages(IEnumerable<string> folders, IEnumerable<string> referencedPackages)
        {
            var assetExtensions = folders
                .Where(Directory.Exists)
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*.sd*", SearchOption.AllDirectories)
                    .Where(file => !IsBuildOutputOrBackup(Path.GetRelativePath(folder, file).Replace('\\', '/'))))
                .Select(Path.GetExtension)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var referenced = referencedPackages.ToHashSet(StringComparer.OrdinalIgnoreCase);

            return PluginAssetExtensions
                .Where(x => assetExtensions.Contains(x.Extension) && !referenced.Contains(x.PackageId))
                .Select(x => x.PackageId)
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Reports the asset files of <paramref name="package"/> whose type no loaded assembly registers: a build skips them, and the
        /// game fails when it loads them. When the type is in a plugin package that Stride.Assets held before 4.5, the report is an
        /// error coded <see cref="PluginPackagesStepId"/> that names the package; otherwise it is a warning.
        /// </summary>
        /// <param name="package">The package whose asset folders are read.</param>
        /// <param name="log">The logger receiving one <see cref="AssetLogMessage"/> per file.</param>
        public static void ReportAssetFilesOfUnknownType(Package package, ILogger log)
            => ReportAssetFilesOfUnknownType(package, AssetRegistry.IsAssetFileExtension, log);

        internal static void ReportAssetFilesOfUnknownType(Package package, Func<string, bool> isRegistered, ILogger log)
        {
            foreach (var file in Package.ListAssetFiles(package, listAssetsInMsbuild: false, listUnregisteredAssets: false, listAssetsOfUnknownType: true))
            {
                var extension = file.FilePath.GetFileExtension();
                if (isRegistered(extension))
                    continue;

                var packageId = PluginAssetExtensions.FirstOrDefault(x => string.Equals(x.Extension, extension, StringComparison.OrdinalIgnoreCase)).PackageId;
                var message = packageId is null
                    ? new AssetLogMessage(package, null, LogMessageType.Warning, AssetMessageCode.AssetOfUnknownType, extension)
                    : new AssetLogMessage(package, null, LogMessageType.Error,
                        $"The type of this asset is in the {packageId} package, which no project of this build references, so the build skips the asset, and the game fails when it loads it. "
                        + $"Add a {packageId} package reference where the project gets Stride.Engine (the upgrade step {PluginPackagesStepId} does it): {GetPluginPackagesStepHelpLink()}")
                    {
                        Code = PluginPackagesStepId,
                    };
                message.File = file.FilePath.ToOSPath();
                log.Log(message);
            }
        }

        private static string GetPluginPackagesStepHelpLink()
            => typeof(StridePackageUpgrader).GetCustomAttribute<PackageUpgraderAttribute>()!.GetHelpLink(PluginPackagesStepId, new PackageVersion("4.5.0"));

        // Gives each file of the project that matches searchPattern, out of its build output and backups, to upgrade, which returns
        // the new text and what changed, or null to leave the file as it is. The file keeps its encoding and its BOM.
        private static void UpgradeTextFiles(ProjectUpgradeContext context, string searchPattern, Func<string, (string Text, string Change)?> upgrade)
        {
            var projectDir = context.ProjectFullPath.GetFullDirectory().ToOSPath();
            foreach (var file in Directory.EnumerateFiles(projectDir, searchPattern, SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                if (IsBuildOutputOrBackup(relative))
                    continue;

                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var hasBom = bytes is [0xEF, 0xBB, 0xBF, ..];
                    var encoding = new UTF8Encoding(hasBom);
                    var text = encoding.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
                    if (upgrade(text) is not { } upgraded)
                        continue;

                    context.WriteFile(file, upgraded.Text, encoding, $"[{relative}]: {upgraded.Change}");
                }
                catch (Exception e)
                {
                    context.UnitFailed(file, e);
                }
            }
        }

        // The files under bin/ and obj/, and the copies of an upgrade backup, which is in the project folder when the solution is
        internal static bool IsBuildOutputOrBackup(string relativePath)
            => relativePath.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) || relativePath.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase) || relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || UpgradeBackup.IsInBackupFolder(relativePath);
    }
}
