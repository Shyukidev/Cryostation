[CmdletBinding()]
param(
    [string]$BepInExArchive
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$expectedPackageSize = 642076
$expectedPackageSha256 = '6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755'
$packageUri = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip'
$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ('Cryostation.SampleMod.' + [Guid]::NewGuid().ToString('N'))
$temporaryDirectoryCreated = $false

try {
    if (Test-Path -LiteralPath $temporaryDirectory) {
        throw 'A unique temporary build directory could not be allocated.'
    }

    New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null
    $temporaryDirectoryCreated = $true

    $archivePath = if ([string]::IsNullOrWhiteSpace($BepInExArchive)) {
        $downloadPath = Join-Path $temporaryDirectory 'BepInEx.zip'
        $curl = Get-Command curl.exe -CommandType Application -ErrorAction Stop
        & $curl.Source `
            '--fail' '--location' '--silent' '--show-error' `
            '--proto' '=https' '--proto-redir' '=https' '--max-redirs' '5' `
            '--connect-timeout' '15' '--max-time' '60' '--max-filesize' "$expectedPackageSize" `
            '--output' $downloadPath $packageUri
        if ($LASTEXITCODE -ne 0) {
            throw 'The pinned BepInEx reference archive could not be downloaded.'
        }

        $downloadPath
    }
    else {
        (Resolve-Path -LiteralPath $BepInExArchive -ErrorAction Stop).Path
    }

    $archive = Get-Item -LiteralPath $archivePath
    if ($archive.Length -ne $expectedPackageSize) {
        throw 'The BepInEx reference archive has an unexpected size.'
    }

    $archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($archiveHash -cne $expectedPackageSha256) {
        throw 'The BepInEx reference archive does not match the pinned SHA-256.'
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entry = $zip.GetEntry('BepInEx/core/BepInEx.dll')
        if ($null -eq $entry -or $entry.Length -le 0 -or $entry.Length -gt 1048576) {
            throw 'The pinned archive does not contain a valid BepInEx assembly.'
        }

        $bepInExPath = Join-Path $temporaryDirectory 'BepInEx.dll'
        $inputStream = $entry.Open()
        $outputStream = [IO.File]::Create($bepInExPath)
        try {
            $inputStream.CopyTo($outputStream)
        }
        finally {
            $outputStream.Dispose()
            $inputStream.Dispose()
        }
    }
    finally {
        $zip.Dispose()
    }

    $bepInExAssembly = [Reflection.AssemblyName]::GetAssemblyName($bepInExPath)
    if ($bepInExAssembly.Name -cne 'BepInEx' -or $bepInExAssembly.Version -ne [Version]'5.4.23.6') {
        throw 'The pinned archive contains an unexpected BepInEx assembly.'
    }

    $dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction Stop
    Push-Location $repositoryRoot
    try {
        $sdkVersion = (& $dotnet.Source --version).Trim()
        if ($LASTEXITCODE -ne 0) {
            throw 'The repository .NET SDK could not be selected.'
        }
    }
    finally {
        Pop-Location
    }

    $dotnetRoot = Split-Path -Parent $dotnet.Source
    $compiler = Join-Path $dotnetRoot "sdk\$sdkVersion\Roslyn\bincore\csc.dll"
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
        throw 'The selected .NET SDK does not contain the C# compiler.'
    }

    $frameworkReferences = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v2.0.50727'
    $mscorlib = Join-Path $frameworkReferences 'mscorlib.dll'
    if (-not (Test-Path -LiteralPath $mscorlib -PathType Leaf)) {
        throw 'The .NET Framework 2.0 reference assembly is required for BepInEx 5.'
    }

    $sampleDirectory = Join-Path $repositoryRoot 'mods\CryostationSampleMod'
    $unitySource = Join-Path $sampleDirectory 'UnityEngineReference.cs'
    $pluginSource = Join-Path $sampleDirectory 'CryostationSamplePlugin.cs'
    $unityShim = Join-Path $temporaryDirectory 'UnityEngine.dll'
    $outputDirectory = Join-Path $sampleDirectory 'bin'
    $pluginOutput = Join-Path $outputDirectory 'Cryostation.SampleMod.dll'
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

    $compilerArguments = @(
        'exec', $compiler,
        '/noconfig', '/nologo', '/target:library', '/deterministic+', '/nostdlib+', '/optimize+',
        ("/reference:$mscorlib")
    )

    & $dotnet.Source @compilerArguments ("/out:$unityShim") $unitySource
    if ($LASTEXITCODE -ne 0) {
        throw 'The compile-only Unity reference shim could not be built.'
    }

    & $dotnet.Source @compilerArguments `
        ("/out:$pluginOutput") `
        ("/reference:$bepInExPath") `
        ("/reference:$unityShim") `
        $pluginSource
    if ($LASTEXITCODE -ne 0) {
        throw 'The sample plugin could not be compiled.'
    }

    $pluginAssembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($pluginOutput)
    $pluginAssemblyName = $pluginAssembly.GetName()
    if ($pluginAssemblyName.Name -cne 'Cryostation.SampleMod' -or $pluginAssemblyName.Version -ne [Version]'1.0.0.0') {
        throw 'The sample plugin assembly identity is unexpected.'
    }

    $references = @($pluginAssembly.GetReferencedAssemblies())
    $expectedReferences = @('BepInEx:5.4.23.6', 'mscorlib:2.0.0.0')
    $actualReferences = @(
        $references | ForEach-Object { "$($_.Name):$($_.Version)" } | Sort-Object
    )
    $referenceDifference = Compare-Object $actualReferences ($expectedReferences | Sort-Object) -CaseSensitive
    if ($actualReferences.Count -ne $expectedReferences.Count -or $null -ne $referenceDifference) {
        throw 'The sample plugin references unexpected assemblies.'
    }

    if ((Get-Item -LiteralPath $pluginOutput).Length -gt 1048576) {
        throw 'The sample plugin exceeds the fixture size limit.'
    }

    $fixtureGenerator = Join-Path $repositoryRoot 'tools\fixtures\generate_development_catalog.py'
    & python $fixtureGenerator --sample-mod-dll $pluginOutput
    if ($LASTEXITCODE -ne 0) {
        throw 'The development catalog fixture could not be generated.'
    }

    Write-Output 'Built the C5 sample plugin and regenerated the unsigned development UMOD fixture.'
}
finally {
    if ($temporaryDirectoryCreated -and (Test-Path -LiteralPath $temporaryDirectory)) {
        Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
    }
}
