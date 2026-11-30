[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ArtifactDirectory,
    [Parameter(Mandatory)][ValidateSet('package', 'version', 'latest')][string] $Action
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path $ArtifactDirectory).Path
$metadataFile = if ($Action -eq 'package') { 'package-release.json' } else { 'container-release.json' }
$metadata = Get-Content (Join-Path $root $metadataFile) -Raw | ConvertFrom-Json
if ($metadata.buildId -cne $env:BUILD_BUILDID -or $metadata.sourceVersion -cne $env:BUILD_SOURCEVERSION) {
    throw 'The release artifact must come from this exact pipeline run and source commit.'
}
$version = [string] $metadata.version
$versionPattern = if ($Action -eq 'package') { '^\d+\.\d+\.\d+(?:\.\d+)?(?:-preview1-\d+)?$' } else { '^\d+\.\d+\.\d+(?:\.\d+)?$' }
if ($version -cnotmatch $versionPattern) { throw 'Invalid emulator release version.' }
if ($Action -eq 'package') {
    if ($metadata.packageFile -cne "Microsoft.Azure.SignalR.Emulator.$version.nupkg") { throw 'Invalid package filename.' }
    $packageDirectory = if ($version.Contains('-')) { 'preview' } else { 'release' }
    $path = Join-Path $root "$packageDirectory/$($metadata.packageFile)"
    if ((Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $metadata.packageSha256) {
        throw 'The release artifact does not match the bytes validated by the build stage.'
    }
    $symbols = Join-Path $root "$packageDirectory/Microsoft.Azure.SignalR.Emulator.$version.symbols.nupkg"
    if ((Get-FileHash $symbols -Algorithm SHA256).Hash.ToLowerInvariant() -cne $metadata.symbolsSha256) {
        throw 'The symbol package does not match the bytes validated by the build stage.'
    }
    return
}

$platforms = @($metadata.images.platform | Sort-Object)
if (($platforms -join ',') -cne 'linux/amd64,linux/arm64') {
    throw 'Expected tested AMD64 and ARM64 images.'
}
foreach ($image in $metadata.images) {
    $architecture = $image.platform.Split('/')[-1]
    if ($image.archiveFile -cne "signalr-emulator.$version.linux-$architecture.tar") { throw 'Invalid image archive filename.' }
    $path = Join-Path $root $image.archiveFile
    if ((Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $image.archiveSha256) {
        throw 'The release artifact does not match the bytes validated by the build stage.'
    }
}

$registryName = $env:EMULATOR_CONTAINER_REGISTRY
if ($registryName -cnotmatch '^[a-zA-Z0-9]+$') { throw 'Set EmulatorContainerRegistry to the ACR name.' }
$repository = $env:EMULATOR_CONTAINER_REPOSITORY
if ($repository -cnotmatch '^[a-z0-9]+(?:[._/-][a-z0-9]+)*$') { throw 'Invalid emulator container repository.' }
$registry = $registryName.ToLowerInvariant() + '.azurecr.io'
$tag = if ($Action -eq 'latest') { 'latest' } else { $version }
Write-Host "##vso[task.setvariable variable=emulatorRegistry]$registry"
foreach ($image in $metadata.images) {
    $architecture = $image.platform.Split('/')[-1]
    Write-Host "##vso[task.setvariable variable=emulatorImageReference_$architecture]$($image.imageReference)"
    Write-Host "##vso[task.setvariable variable=emulatorArchivePath_$architecture]$(Join-Path $root $image.archiveFile)"
}
Write-Host "##vso[task.setvariable variable=emulatorImageReference]signalr-emulator:$version"
Write-Host "##vso[task.setvariable variable=emulatorTargetImage]${registry}/${repository}:$tag"
