// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Xml.Linq;
using Stride.Assets.Templates;
using Xunit;

namespace Stride.Launcher.Tests;

// The packages an asset pack requires: the tag of its template.json, the line the user reads, and the references added
// to the project that receives the pack.
public sealed class AssetPackRequirementsTests : IDisposable
{
    private static readonly AssetPackRequirement Tessera = new("ColorRise.Tessera", "0.1.0");

    private readonly string root = Directory.CreateTempSubdirectory("stride-pack-requirements-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void TheTagIsReadAndWritten()
    {
        var requirements = AssetPackRequirements.Parse("A/1.0.0;B.C/2.0.0-dev");

        Assert.Equal([new AssetPackRequirement("A", "1.0.0"), new AssetPackRequirement("B.C", "2.0.0-dev")], requirements);
        Assert.Equal("A/1.0.0;B.C/2.0.0-dev", AssetPackRequirements.Format(requirements));
        Assert.Equal(requirements, AssetPackRequirements.Of(new Dictionary<string, string> { ["type"] = "item", ["stride-requires"] = "A/1.0.0;B.C/2.0.0-dev" }));
        Assert.Empty(AssetPackRequirements.Parse(null));
        Assert.Empty(AssetPackRequirements.Parse(""));
        Assert.Empty(AssetPackRequirements.Of(new Dictionary<string, string> { ["type"] = "item" }));
    }

    [Fact]
    public void ASloppyTagIsCleaned()
        => Assert.Equal([new AssetPackRequirement("A", "1.0.0")], AssetPackRequirements.Parse(" A / 1.0.0 ; a/2.0.0;;/3;B"));

    [Fact]
    public void TheNoteNamesWhatIsAdded()
    {
        Assert.Equal("adds ColorRise.Tessera 0.1.0", AssetPackRequirements.Describe([Tessera]));
        Assert.Equal("adds A 1.0.0, B 2.0.0", AssetPackRequirements.Describe([new("A", "1.0.0"), new("B", "2.0.0")]));
        Assert.Null(AssetPackRequirements.Describe([]));
    }

    [Theory]
    [InlineData("A/1.0.0;B/2.0.0-dev.1;C/3;D/1.2.3.4+build", null)]
    [InlineData("A/1.0.0;B/latest;C/1.2.*", "B")]
    [InlineData("A/1.2.*", "A")]
    [InlineData("A/[1.0,2.0)", "A")]
    [InlineData("", null)]
    public void ARequirementWhoseVersionIsNoVersionIsFound(string tag, string? packageId)
        => Assert.Equal(packageId, AssetPackRequirements.FindOddVersion(AssetPackRequirements.Parse(tag))?.PackageId);

    [Fact]
    public void AMissingReferenceIsAdded()
    {
        const string text = """
            <Project Sdk="Microsoft.NET.Sdk">

              <!-- The game's code -->
              <ItemGroup>
                <Compile Remove="Old/**" />
              </ItemGroup>
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.5.0" PrivateAssets="contentfiles;analyzers" />
              </ItemGroup>
            </Project>

            """;
        var project = Project(text);

        var edit = AssetPackRequirements.AddMissingReferences(project, [Tessera]);

        Assert.Equal([Tessera], edit.Added);
        Assert.Empty(edit.NotWritten);
        const string engine = """    <PackageReference Include="Stride.Engine" Version="4.5.0" PrivateAssets="contentfiles;analyzers" />""";
        Assert.Equal(
            text.ReplaceLineEndings("\n").Replace(engine, engine + "\n" + """    <PackageReference Include="ColorRise.Tessera" Version="0.1.0" />"""),
            File.ReadAllText(project).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void TheRestOfTheFileStaysAsWritten()
    {
        const string text = """
            <?xml version='1.0' encoding='utf-8'?>
            <Project Sdk='Microsoft.NET.Sdk'>
              <PropertyGroup Condition="'$(A)' > '1'
                                        And '$(B)' == ''" />
              <ItemGroup>
            	<PackageReference Include="Stride.Engine"
            	                  Version="4.5.0"   />
            	<PackageReference Include="Stride.Core">
            	  <Version>4.5.0</Version>
            	</PackageReference><!-- last -->
              </ItemGroup>
            </Project>
            """;
        var project = Project(text);

        AssetPackRequirements.AddMissingReferences(project, [Tessera, new("Acme.Rocks", "2.0.0")]);

        const string end = "</PackageReference>";
        Assert.Equal(
            text.ReplaceLineEndings("\n").Replace(end, end + "\n\t<PackageReference Include=\"ColorRise.Tessera\" Version=\"0.1.0\" />\n\t<PackageReference Include=\"Acme.Rocks\" Version=\"2.0.0\" />"),
            File.ReadAllText(project).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("\r\n", true)]
    [InlineData("\n", false)]
    public void TheEncodingAndTheLineEndingsOfTheFileStay(string lineEnding, bool byteOrderMark)
    {
        var project = Path.Combine(root, "MyGame.csproj");
        var text = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.5.0" />
              </ItemGroup>
            </Project>
            """.ReplaceLineEndings(lineEnding);
        File.WriteAllText(project, text, new System.Text.UTF8Encoding(byteOrderMark));

        AssetPackRequirements.AddMissingReferences(project, [Tessera]);

        var bytes = File.ReadAllBytes(project);
        Assert.Equal(byteOrderMark, bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble));
        var written = File.ReadAllText(project);
        Assert.Contains($"{lineEnding}    <PackageReference Include=\"ColorRise.Tessera\" Version=\"0.1.0\" />{lineEnding}", written);
        Assert.Equal(lineEnding == "\r\n" ? 5 : 0, written.Count(c => c == (char)13));
    }

    [Theory]
    [InlineData("""<PackageReference Include="colorrise.tessera" Version="0.0.9" />""")]
    [InlineData("""<PackageReference Include="ColorRise.Tessera"><Version>0.0.9</Version></PackageReference>""")]
    [InlineData("""<PackageReference Include="Other;ColorRise.Tessera" Version="0.0.9" />""")]
    public void AReferenceThatIsThereStays(string reference)
    {
        var project = Project($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                {reference}
              </ItemGroup>
            </Project>
            """);
        var before = File.ReadAllBytes(project);

        var edit = AssetPackRequirements.AddMissingReferences(project, [Tessera]);

        Assert.Empty(edit.Added);
        Assert.Empty(edit.NotWritten);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void TwoCallsAddOne()
    {
        var project = Project("""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.5.0" />
              </ItemGroup>
            </Project>
            """);

        Assert.Equal([Tessera], AssetPackRequirements.AddMissingReferences(project, [Tessera, Tessera with { PackageId = "colorrise.tessera" }]).Added);
        Assert.Empty(AssetPackRequirements.AddMissingReferences(project, [Tessera]).Added);

        Assert.Single(References(project), reference => (string?)reference.Attribute("Include") == "ColorRise.Tessera");
        Assert.Equal(2, References(project).Count);
    }

    [Fact]
    public void CentralPackageManagementIsNotEdited()
    {
        var project = Project("""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" />
                <PackageReference Include="Stride.Core" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        var before = File.ReadAllBytes(project);

        var edit = AssetPackRequirements.AddMissingReferences(project, [Tessera]);

        Assert.Empty(edit.Added);
        Assert.Equal([Tessera], edit.NotWritten);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk" />""")]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """)]
    [InlineData("""<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><PropertyGroup /></Project>""")]
    public void AProjectWithoutPackageReferencesGetsAnItemGroup(string text)
    {
        var project = Project(text);

        Assert.Equal([Tessera], AssetPackRequirements.AddMissingReferences(project, [Tessera]).Added);

        var reference = Assert.Single(References(project));
        Assert.Equal("ColorRise.Tessera", (string?)reference.Attribute("Include"));
        Assert.Equal("0.1.0", (string?)reference.Attribute("Version"));
        Assert.Equal("ItemGroup", reference.Parent!.Name.LocalName);
        Assert.Equal(reference.Document!.Root!.Name.Namespace, reference.Name.Namespace);
    }

    // Elements whose name starts with the one of the root, or of a reference
    [Theory]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <ProjectReference Include="../MyGame.Core/MyGame.Core.csproj">
              <Project>{0C2A8B6E-1111-4222-8333-444455556666}</Project>
              <PrivateAssets>contentfiles;analyzers</PrivateAssets>
            </ProjectReference>
          </ItemGroup>
        </Project>
        """)]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <ProjectGuid>{0C2A8B6E-1111-4222-8333-444455556666}</ProjectGuid>
          </PropertyGroup>
        </Project>
        """)]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <!-- </Project> -->
          <PropertyGroup />
        </Project>
        <!-- </Project> -->
        """)]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="Stride.Engine">
              <!-- </PackageReference> -->
              <Version>4.5.0</Version>
            </PackageReference>
          </ItemGroup>
        </Project>
        """)]
    public void TheReferenceGoesInAnItemGroupOfTheProject(string text)
    {
        var project = Project(text);

        Assert.Equal([Tessera], AssetPackRequirements.AddMissingReferences(project, [Tessera]).Added);

        var document = XDocument.Load(project, LoadOptions.PreserveWhitespace);
        var reference = Assert.Single(References(project), element => (string?)element.Attribute("Include") == "ColorRise.Tessera");
        Assert.Equal(["ItemGroup", "Project"], reference.Ancestors().Select(element => element.Name.LocalName));
        // Nothing else has changed
        foreach (var element in document.Descendants().Where(element => (string?)element.Attribute("Include") == "ColorRise.Tessera").ToList())
        {
            if (element.Parent!.Elements().Count() == 1)
                element.Parent.Remove();
            else
                element.Remove();
        }
        Assert.Equal(WithoutSpaces(XDocument.Parse(text)), WithoutSpaces(document));

        static string WithoutSpaces(XDocument document) => string.Concat(document.ToString(SaveOptions.DisableFormatting).Where(c => !char.IsWhiteSpace(c)));
    }

    // Written again as UTF-8, its accents would be lost
    [Fact]
    public void AProjectInAnotherEncodingIsNotEdited()
    {
        var project = Path.Combine(root, "MyGame.csproj");
        File.WriteAllText(project, """
            <?xml version="1.0" encoding="iso-8859-1"?>
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <Company>Société</Company>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.5.0" />
              </ItemGroup>
            </Project>
            """, System.Text.Encoding.Latin1);
        var before = File.ReadAllBytes(project);

        var error = Assert.Throws<InvalidOperationException>(() => AssetPackRequirements.AddMissingReferences(project, [Tessera]));

        Assert.Contains("ColorRise.Tessera 0.1.0", error.Message);
        Assert.Contains(project, error.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
        // Nothing to write
        Assert.Empty(AssetPackRequirements.AddMissingReferences(project, [new("Stride.Engine", "4.5.0")]).Added);
    }

    // The version of a reference under a condition says nothing of the others, and a reference is not added under one.
    [Fact]
    public void AReferenceIsNotAddedUnderACondition()
    {
        var project = Project("""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup Condition="'$(StridePlatform)' == 'Windows'">
                <PackageReference Include="Acme.Windows" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        Assert.Equal([Tessera], AssetPackRequirements.AddMissingReferences(project, [Tessera]).Added);

        var reference = Assert.Single(References(project), element => (string?)element.Attribute("Include") == "ColorRise.Tessera");
        Assert.Null(reference.Parent!.Attribute("Condition"));
    }

    private string Project(string text)
    {
        var project = Path.Combine(root, "MyGame.csproj");
        File.WriteAllText(project, text);
        return project;
    }

    private static List<XElement> References(string project)
        => XDocument.Load(project).Descendants().Where(element => element.Name.LocalName == "PackageReference").ToList();
}
