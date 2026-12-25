# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

<#
.SYNOPSIS
    Adds the entry of a release at the top of the "## Changelog" of a release notes page of stride-docs.
.DESCRIPTION
    Leaves the page as it is when it lists the version already. compact-notes.ps1 writes the entry.
#>
param(
    [Parameter(Mandatory)][string]$Page,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Entry
)

$ErrorActionPreference = 'Stop'

$text = Get-Content $Page -Raw
$newLine = $text.Contains("`r`n") ? "`r`n" : "`n"
$heading = [regex]::Match($text, '(?m)^## Changelog[ \t]*\r?\n(?:[ \t]*\r?\n)*')
if (-not $heading.Success) { throw "$Page has no '## Changelog'." }
if ($text -match "(?m)^[*-] \*\*$([regex]::Escape($Version))\*\*") { return }

$lines = (Get-Content $Entry -Raw).Trim() -split '\r?\n' -join $newLine
$end = $heading.Index + $heading.Length
# A Changelog without any entry yet
$separator = $text.Substring($end) -match '^[*-] ' ? $newLine : "$newLine$newLine"
Set-Content $Page ($text.Insert($end, "$lines$separator")) -NoNewline
