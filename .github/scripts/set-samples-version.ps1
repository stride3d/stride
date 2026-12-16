# Sets the content version (_StrideCommittedSamplesVersion) in StrideSamplesVersion.props, keeping the rest of the file as it is.
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$File = 'sources/templates/StrideSamplesVersion.props'
)

$ErrorActionPreference = 'Stop'
$path = (Resolve-Path $File).Path
$doc = [System.Xml.XmlDocument]::new()
$doc.PreserveWhitespace = $true
$doc.Load($path)
$node = $doc.SelectSingleNode("//*[local-name()='_StrideCommittedSamplesVersion']")
if (-not $node) {
    Write-Output "::error::$File has no _StrideCommittedSamplesVersion"
    exit 1
}
$node.InnerText = $Version

$settings = [System.Xml.XmlWriterSettings]::new()
$settings.Encoding = [System.Text.UTF8Encoding]::new($false)
$settings.OmitXmlDeclaration = $true
$writer = [System.Xml.XmlWriter]::Create($path, $settings)
try { $doc.Save($writer) } finally { $writer.Dispose() }
