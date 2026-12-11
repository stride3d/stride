$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.IO.Compression.FileSystem

$packages = Get-ChildItem -Path bin/vsix -Filter '*.nupkg' -File
if (-not $packages) {
    throw 'No VS packages found in bin/vsix'
}

$temp = New-Item -ItemType Directory -Path ([IO.Path]::GetTempPath()) -Name ([guid]::NewGuid().ToString())
try {
    foreach ($package in $packages) {
        $nupkg = [IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            foreach ($name in 'Stride.vsix', 'Stride.Shaders.vsix') {
                $entry = $nupkg.GetEntry("tools/$name")
                if (-not $entry) {
                    throw "$($package.Name) is missing tools/$name"
                }
                $path = Join-Path $temp.FullName $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)

                $opc = [IO.Packaging.Package]::Open($path, 'Open', 'Read')
                try {
                    $signatures = [IO.Packaging.PackageDigitalSignatureManager]::new($opc)
                    $result = $signatures.VerifySignatures($true)
                    if ($result -ne 'Success') {
                        throw "$name has an invalid VSIX signature ($result)"
                    }
                } finally {
                    $opc.Close()
                }

                $vsix = [IO.Compression.ZipFile]::OpenRead($path)
                try {
                    $dlls = $vsix.Entries | Where-Object { $_.Name -like 'Stride*.dll' }
                    if (-not $dlls) {
                        throw "$name has no Stride DLLs"
                    }
                    foreach ($dll in $dlls) {
                        $dllPath = Join-Path $temp.FullName $dll.Name
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($dll, $dllPath, $true)
                        $signature = Get-AuthenticodeSignature -LiteralPath $dllPath
                        if ($signature.Status -ne 'Valid') {
                            throw "$name contains a DLL with an invalid Authenticode signature ($($signature.Status)): $($dll.FullName)"
                        }
                    }
                    Write-Host "Verified $name and its Stride DLLs"
                } finally {
                    $vsix.Dispose()
                }
            }
        } finally {
            $nupkg.Dispose()
        }
    }
} finally {
    Get-ChildItem -LiteralPath $temp.FullName -File | Remove-Item -Force
    Remove-Item -LiteralPath $temp.FullName
}
