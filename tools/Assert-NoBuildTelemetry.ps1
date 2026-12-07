[CmdletBinding()]
param(
    [string[]]$Roots = @('src', 'tests')
)

$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $Roots -Recurse -File |
    Where-Object { $_.Name -like '*.nuget.g.targets' -or $_.Name -like '*.nuget.g.props' })

if ($files.Count -eq 0) {
    throw 'No generated NuGet import files were found; restore the solution first.'
}

foreach ($file in $files) {
    [xml]$document = Get-Content -LiteralPath $file.FullName -Raw
    foreach ($import in $document.SelectNodes("//*[local-name()='Import']")) {
        if ($import.GetAttribute('Project') -match '(?i)avalonia[._]buildservices') {
            throw "Avalonia.BuildServices build import found in $($file.FullName)."
        }
    }
}

Write-Output 'Avalonia.BuildServices telemetry build imports are excluded.'
