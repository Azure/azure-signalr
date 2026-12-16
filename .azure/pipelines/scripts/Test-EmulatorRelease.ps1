# Exercise release integrity checks without publishing packages or images.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$prepare = Join-Path $PSScriptRoot 'Prepare-EmulatorRelease.ps1'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "signalr-release-test-$([guid]::NewGuid())"
$environmentNames = @('BUILD_BUILDID', 'BUILD_SOURCEVERSION', 'EMULATOR_CONTAINER_REGISTRY', 'EMULATOR_CONTAINER_REPOSITORY')
$originalEnvironment = @{}
foreach ($name in $environmentNames) { $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }

function Assert-Rejected([scriptblock] $Test, [string] $Message) {
    try { & $Test }
    catch {
        if ($_.Exception.Message -like "*$Message*") { return }
        throw
    }
    throw "Expected rejection: $Message"
}

try {
    New-Item -ItemType Directory (Join-Path $scratch 'release') -Force | Out-Null
    $env:BUILD_BUILDID = '123'
    $env:BUILD_SOURCEVERSION = 'test-commit'
    $env:EMULATOR_CONTAINER_REGISTRY = 'example'
    $env:EMULATOR_CONTAINER_REPOSITORY = 'signalr/signalr-emulator'
    $package = Join-Path $scratch 'release/Microsoft.Azure.SignalR.Emulator.1.7.0.nupkg'
    $symbols = Join-Path $scratch 'release/Microsoft.Azure.SignalR.Emulator.1.7.0.symbols.nupkg'
    Set-Content $package 'package'
    Set-Content $symbols 'symbols'
    $images = foreach ($architecture in @('amd64', 'arm64')) {
        $archive = Join-Path $scratch "signalr-emulator.1.7.0.linux-$architecture.tar"
        Set-Content $archive "image-$architecture"
        @{
            archiveFile = [IO.Path]::GetFileName($archive)
            archiveSha256 = (Get-FileHash $archive).Hash.ToLowerInvariant()
            imageReference = "signalr-emulator-build:123-$architecture"
            platform = "linux/$architecture"
        }
    }
    $metadata = @{
        buildId = $env:BUILD_BUILDID
        sourceVersion = $env:BUILD_SOURCEVERSION
        version = '1.7.0'
        packageFile = [IO.Path]::GetFileName($package)
        packageSha256 = (Get-FileHash $package).Hash.ToLowerInvariant()
        symbolsSha256 = (Get-FileHash $symbols).Hash.ToLowerInvariant()
        images = @($images)
    }
    foreach ($file in @('package-release.json', 'container-release.json')) {
        $metadata | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $scratch $file)
    }
    foreach ($action in @('package', 'version', 'latest')) {
        & $prepare -ArtifactDirectory $scratch -Action $action
    }
    $env:BUILD_BUILDID = '124'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action package } 'exact pipeline run'
    $env:BUILD_BUILDID = '123'
    $env:BUILD_SOURCEVERSION = 'another-commit'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action version } 'exact pipeline run'
    $env:BUILD_SOURCEVERSION = 'test-commit'
    $metadata.images = @($images[0])
    $metadata | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $scratch 'container-release.json')
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action version } 'Expected tested AMD64 and ARM64 images'
    $metadata.images = @($images[0], $images[0])
    $metadata | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $scratch 'container-release.json')
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action latest } 'Expected tested AMD64 and ARM64 images'
    $metadata.images = @($images)
    $metadata | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $scratch 'container-release.json')
    # Changing ARM64 bytes must block publication even when AMD64 is unchanged.
    Add-Content $archive 'changed'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action latest } 'does not match the bytes'
    Add-Content $package 'changed'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action package } 'does not match the bytes'
    Set-Content $package 'package'
    Add-Content $symbols 'changed'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action package } 'symbol package does not match'

    # OneBranch exports a Docker archive. Only accept the tested package's image.
    $imageDirectory = Join-Path $scratch 'saved-image'
    New-Item -ItemType Directory $imageDirectory | Out-Null
    $containerOutput = Join-Path $scratch 'container-artifact'
    New-Item -ItemType Directory $containerOutput | Out-Null
    foreach ($helper in @('Complete-EmulatorContainer.ps1', 'Prepare-EmulatorRelease.ps1', 'Join-EmulatorContainer.ps1', 'Verify-EmulatorContainer.ps1')) {
        Copy-Item (Join-Path $PSScriptRoot $helper) $scratch
        Add-Content (Join-Path $scratch $helper) '# Artifact copy used by the release test.'
    }
    $complete = Join-Path $scratch 'Complete-EmulatorContainer.ps1'
    $configuration = @{
        os = 'linux'
        architecture = 'amd64'
        config = @{ Labels = @{
            'org.opencontainers.image.version' = $metadata.version
            'org.opencontainers.image.revision' = $metadata.sourceVersion
            'com.azure.signalr.package.sha256' = $metadata.packageSha256
        } }
    }
    # Match OneBranch archives that contain both case-sensitive JSON keys.
    $configuration = $configuration | ConvertTo-Json -Depth 4 | ConvertFrom-Json -AsHashtable
    $configuration.config['labels'] = @{ BaseImage = 'onebranch-test-image:123' }
    $packageMetadata = @{}
    foreach ($key in @('buildId', 'sourceVersion', 'version', 'packageFile', 'packageSha256', 'symbolsSha256')) {
        $packageMetadata[$key] = $metadata[$key]
    }
    $packageMetadata | ConvertTo-Json | Set-Content (Join-Path $scratch 'package-release.json')
    function Save-TestImage([string] $Architecture) {
        $archive = Join-Path $containerOutput "signalr-emulator.$($packageMetadata.version).linux-$Architecture.tar"
        $configPath = Join-Path $imageDirectory 'config.json'
        $configuration | ConvertTo-Json -Depth 4 | Set-Content $configPath
        $configFile = (Get-FileHash $configPath).Hash.ToLowerInvariant() + '.json'
        Copy-Item $configPath (Join-Path $imageDirectory $configFile)
        ConvertTo-Json -InputObject @(@{ Config = $configFile; RepoTags = @("onebranch.azurecr.io/signalr-emulator-build:123-$Architecture") }) |
            Set-Content (Join-Path $imageDirectory 'manifest.json')
        & tar -cf $archive -C $imageDirectory manifest.json $configFile
        if ($LASTEXITCODE -ne 0) { throw 'Could not create test image archive.' }
    }
    foreach ($architecture in @('amd64', 'arm64')) {
        $configuration.architecture = $architecture
        Save-TestImage $architecture
    }
    & $complete -PackageDirectory $scratch -OutputDirectory $containerOutput
    & $prepare -ArtifactDirectory $containerOutput -Action version
    foreach ($helper in @('Prepare-EmulatorRelease.ps1', 'Join-EmulatorContainer.ps1', 'Verify-EmulatorContainer.ps1')) {
        if ((Get-FileHash (Join-Path $scratch $helper)).Hash -cne (Get-FileHash (Join-Path $containerOutput $helper)).Hash) {
            throw 'Container release helpers must preserve the package artifact bytes.'
        }
    }
    if (Test-Path (Join-Path $containerOutput 'Complete-EmulatorContainer.ps1')) {
        throw 'Container artifact must only include publication helpers.'
    }
    $configuration.architecture = 'amd64'
    Save-TestImage arm64
    Assert-Rejected { & $complete -PackageDirectory $scratch -OutputDirectory $containerOutput } 'platform, version, source and package must match'
    $configuration.architecture = 'arm64'
    $configuration.config.Labels.'com.azure.signalr.package.sha256' = 'wrong-package'
    Save-TestImage arm64
    Assert-Rejected { & $complete -PackageDirectory $scratch -OutputDirectory $containerOutput } 'source and package must match'
    $configuration.config.Labels.'com.azure.signalr.package.sha256' = $metadata.packageSha256
    $configuration.config.Labels.'org.opencontainers.image.revision' = 'wrong-commit'
    Save-TestImage arm64
    Assert-Rejected { & $complete -PackageDirectory $scratch -OutputDirectory $containerOutput } 'source and package must match'

    # Preview images remain test artifacts and cannot enter a production release.
    $previewVersion = "$($metadata.version)-preview1-$($metadata.buildId)"
    $packageMetadata.version = $previewVersion
    $packageMetadata.packageFile = "Microsoft.Azure.SignalR.Emulator.$previewVersion.nupkg"
    $packageMetadata | ConvertTo-Json | Set-Content (Join-Path $scratch 'package-release.json')
    $configuration.config.Labels.'org.opencontainers.image.version' = $previewVersion
    $configuration.config.Labels.'org.opencontainers.image.revision' = $metadata.sourceVersion
    foreach ($architecture in @('amd64', 'arm64')) {
        $configuration.architecture = $architecture
        Save-TestImage $architecture
    }
    & $complete -PackageDirectory $scratch -OutputDirectory $containerOutput
    foreach ($previewAction in @('version', 'latest')) {
        Assert-Rejected { & $prepare -ArtifactDirectory $containerOutput -Action $previewAction } 'Invalid emulator release version'
    }
    # Preview NuGet packages use the same provenance and hash checks as stable packages.
    New-Item -ItemType Directory (Join-Path $scratch 'preview') -Force | Out-Null
    $package = Join-Path $scratch "preview/$($packageMetadata.packageFile)"
    $symbols = Join-Path $scratch "preview/Microsoft.Azure.SignalR.Emulator.$previewVersion.symbols.nupkg"
    Set-Content $package 'package'
    Set-Content $symbols 'symbols'
    & $prepare -ArtifactDirectory $scratch -Action package
    Add-Content $package 'changed'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action package } 'does not match the bytes'
    Set-Content $package 'package'
    Add-Content $symbols 'changed'
    Assert-Rejected { & $prepare -ArtifactDirectory $scratch -Action package } 'symbol package does not match'
    Write-Host 'Release integrity checks passed.'
}
finally {
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name]) }
    $resolved = [IO.Path]::GetFullPath($scratch)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if (-not $resolved.StartsWith($tempRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove a directory outside the temporary directory: $resolved"
    }
    if (Test-Path $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
