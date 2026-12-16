# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

<#
.SYNOPSIS
    Prints the git pathspec of the sources that ship in a project, for the release notes of a tool.
.DESCRIPTION
    The pathspec holds the folder of the project, the files it compiles from other folders (Compile items with
    an Include outside its folder), the folders of the shared projects it imports (.projitems) and the folders
    of the projects it references directly, plus the paths given in -Extra. The paths are relative to the root
    of the repository, with forward slashes, on one line separated by spaces. Projects referenced only through
    other projects are left out: that would bring most engine commits into the notes of a tool.
#>
param(
    # The .csproj, relative to the root of the repository or absolute
    [Parameter(Mandatory)][string]$Project,
    # Other paths that ship with the project, relative to the root of the repository
    [string[]]$Extra = @()
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$projectPath = [IO.Path]::GetFullPath((Join-Path $root $Project))
$projectDir = Split-Path $projectPath -Parent

# The path of $include relative to the root, or of its folder with -Folder.
function Get-RepoPath([string]$baseDir, [string]$include, [switch]$Folder) {
    if ($include -match '[$@%]\(') { throw "$Project`: '$include' uses an MSBuild property or item, which this script doesn't expand." }
    $full = [IO.Path]::GetFullPath((Join-Path $baseDir ($include -replace '\\', '/')))
    if ($Folder) { $full = [IO.Path]::GetDirectoryName($full) }
    $relative = [IO.Path]::GetRelativePath($root, $full) -replace '\\', '/'
    if ($relative.StartsWith('../') -or $relative -match '\s') { throw "$Project`: '$include' is outside the repository or has a space." }
    $relative
}

$xml = [xml](Get-Content -Raw -LiteralPath $projectPath)
$paths = [Collections.Generic.List[string]]::new()
$paths.Add((Get-RepoPath $projectDir '.'))
foreach ($item in $xml.SelectNodes('//*[local-name()="Compile"][@Include]')) {
    $paths.Add((Get-RepoPath $projectDir $item.Include))
}
foreach ($import in $xml.SelectNodes('//*[local-name()="Import"][@Project]')) {
    if ($import.Project.EndsWith('.projitems')) { $paths.Add((Get-RepoPath $projectDir $import.Project -Folder)) }
}
foreach ($reference in $xml.SelectNodes('//*[local-name()="ProjectReference"][@Include]')) {
    $paths.Add((Get-RepoPath $projectDir $reference.Include -Folder))
}
foreach ($path in $Extra) { $paths.Add((Get-RepoPath $root $path)) }

# Drop the paths that another path of the list already holds.
$unique = $paths | Sort-Object -Unique
($unique | Where-Object { $path = $_; -not ($unique | Where-Object { $path.StartsWith("$_/") }) }) -join ' '
