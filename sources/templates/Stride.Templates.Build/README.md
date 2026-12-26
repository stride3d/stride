# Stride.Templates.Build

Makes a package of [Stride](https://stride3d.net) templates with `dotnet pack`. Game Studio and the `stride` CLI offer the templates of such a package: game templates on the start screen and in `stride new`, asset packs in the New Game window.

The package holds the Stride template generator and the build targets that turn your samples into `dotnet new` templates. It adds nothing to the package you make: it is a development dependency.

## A template project

```xml
<Project Sdk="Microsoft.Build.NoTargets/3.7.134">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <PackageId>Acme.Templates</PackageId>
    <Authors>Acme</Authors>
    <Description>A demo game and a pack of rocks for the Acme plugin.</Description>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Stride.Templates.Build" Version="$(AcmeStrideVersion)" PrivateAssets="all" />
    <!-- The engine version these templates are made for: Game Studio and the stride CLI read it -->
    <PackageReference Include="Stride.Core" Version="$(AcmeStrideVersion)" IncludeAssets="contentfiles" />
  </ItemGroup>
  <ItemGroup>
    <StrideSampleTemplate Include="acme-demo" SamplePath="..\samples\Demo" ExcludeFolders="Demo.Tests;tools" />
    <StrideSampleTemplate Include="acme-pack-rocks" SamplePath="packs\Rocks" />
    <StrideTemplatePackageProject Include="..\src\Acme.Plugin\Acme.Plugin.csproj" />
  </ItemGroup>
</Project>
```

- `StrideSampleTemplate`: one template. `Include` is its short name: start it with a prefix of your own, not `stride-`. `SamplePath` is the sample folder, with a `.sdtpl` file that says whether it is a game (`!TemplateSample`) or an asset pack (`!TemplateAssetPack`). `ExcludeFolders` lists folders of the sample to leave out.
- `Requires`, a list in the `.sdtpl` of an asset pack: the packages the pack's assets need, such as your plugin. They are added to the project with the pack. A name alone takes the version of the `StrideTemplatePackageProject` with that package id; `Other.Package/1.2.0` gives one.
- `StrideTemplatePackageProject`: a project of yours that ships as a package. A sample's reference to it becomes a reference to its package, at the version the project packs.
- The reference to `Stride.Core` names the Stride version of the templates. Give it the version of `Stride.Templates.Build`, and keep `IncludeAssets="contentfiles"`: the build checks both.

`dotnet pack` makes the package. `dotnet pack -p:StrideVerifyTemplates=true` also creates a game from each game template, in a folder that nothing above configures, and builds it.

## Templates of a plugin

A plugin names its template package in the project of its runtime, so that Game Studio offers the asset packs in each project that uses the plugin:

```xml
<!-- Acme.Plugin.csproj -->
<StrideCompanionProject Include="..\..\templates\Acme.Templates\Acme.Templates.csproj" Kind="Templates" />
```

Packing the runtime records the id and the version of the template package. Publish both.

What a sample must be, and the other settings: [Stride template packages](https://github.com/stride3d/stride/blob/master/sources/templates/README.md).
