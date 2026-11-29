# Build-time only. Uses a Platform-Tools directory supplied by the builder;
# never downloads anything and never installs or contacts a device.
param(
    [Parameter(Mandatory)][string]$PlatformToolsDirectory,
    [Parameter(Mandatory)][string]$ClangPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$excluded = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device

function Get-OrdinaryLocalBuildItem([string]$path, [bool]$directory) {
    $item = Get-Item -LiteralPath $path -Force
    if ($item.PSIsContainer -ne $directory) { throw 'Unexpected build dependency input type.' }
    for ($part = $item; $null -ne $part; $part = if ($part.PSIsContainer) {$part.Parent} else {$part.Directory}) {
        if (($part.Attributes -band $excluded) -ne 0) { throw 'Redirected build dependency input.' }
    }
    $item
}

function Read-PinnedBuildInput([string]$path, [string]$expectedHash, [long]$expectedLength = -1) {
    $item = Get-OrdinaryLocalBuildItem $path $false
    if ($item.Length -le 0 -or $item.Length -gt 16MB -or
        ($expectedLength -ge 0 -and $item.Length -ne $expectedLength) -or $expectedHash -cnotmatch '^[a-f0-9]{64}$') {
        throw 'Build dependency length or pin was refused.'
    }
    $file = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $digest = [Security.Cryptography.SHA256]::Create()
    try {
        if ($file.Length -ne $item.Length) { throw 'Build dependency input changed.' }
        $buffer = New-Object byte[] ([int]$file.Length)
        $offset = 0
        while ($offset -lt $buffer.Length) {
            $count = $file.Read($buffer, $offset, $buffer.Length-$offset)
            if ($count -eq 0) { throw 'Build dependency input changed.' }
            $offset += $count
        }
        if ([BitConverter]::ToString($digest.ComputeHash($buffer)).Replace('-', '').ToLowerInvariant() -cne $expectedHash) {
            throw 'Build dependency SHA-256 did not match.'
        }
        return ,$buffer
    } finally { $file.Dispose(); $digest.Dispose() }
}

function Write-NewBuildInput([string]$path, [byte[]]$bytes) {
    $out = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $out.Write($bytes, 0, $bytes.Length) } finally { $out.Dispose() }
}

$source = (Get-OrdinaryLocalBuildItem $PlatformToolsDirectory $true).FullName
$null = Get-OrdinaryLocalBuildItem $root $true
$pinsAt = Join-Path $PSScriptRoot 'PlatformTools.win-x64.json'
$provenance = Read-PinnedBuildInput $pinsAt '0a63a21860f9675e771e3f50e565d7189774156aed142d5247f2c016ceb8a7a4'
$pins = [Text.UTF8Encoding]::new($false, $true).GetString($provenance).TrimStart([char]0xFEFF) | ConvertFrom-Json
$known = @('adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','NOTICE.txt','source.properties')
if ($pins.revision -cne '37.0.1' -or $pins.architecture -cne 'windows-x64' -or
    $pins.networkTransportAllowed -ne $false -or @($pins.files).Count -ne $known.Count) {
    throw 'The SDK manifest does not match this build.'
}
$sdkInputs = [Collections.Generic.Dictionary[string,byte[]]]::new([StringComparer]::Ordinal)
foreach ($file in $pins.files) {
    if ($file.name -cnotin $known) { throw 'Unexpected SDK input.' }
    $sdkInputs.Add($file.name, (Read-PinnedBuildInput (Join-Path $source $file.name) $file.sha256 $file.bytes))
}
$sdkInputs.Add('PROVENANCE.json', $provenance)

$native = (Get-OrdinaryLocalBuildItem (Join-Path $root 'src/FamilySafeTransfer.Adb/Native') $true).FullName
$helperPins = [ordered]@{
    'safe-commit-arm.bin' = 'dfe3aeb07ea6628c4224c41b724261dc3f49bddb5062da5ab0613b412c38509a'
    'safe-commit-arm64.bin' = '8b15c9a2378fa0f5a3beabef094f09b844335de05ab9ebb707cce5dcd5eae27c'
    'safe-commit-x64.bin' = '65604538bf7ebe77d0b14f5c0f6763060426b98d2c1db1a5bdf697447bd93242'
}
$vendorRoot = Join-Path $root 'vendor'
if ((Test-Path -LiteralPath $vendorRoot) -or @($helperPins.Keys | Where-Object {
    Test-Path -LiteralPath (Join-Path $native $_)
}).Count -ne 0) { throw 'Initialize only a new source checkout; existing build inputs were not overwritten.' }

$scratch = Join-Path $root ('native-build-' + [Guid]::NewGuid().ToString('N'))
$built = @(& (Join-Path $PSScriptRoot 'Build-AndroidCommitHelper.ps1') -ClangPath $ClangPath -OutputDirectory $scratch)
if ($built.Count -ne 3 -or @($built | Where-Object { $_.Name -cnotin @($helperPins.Keys) -or
    $_.Sha256 -cne $helperPins[$_.Name] }).Count -ne 0) { throw 'Native helper reproduction did not match all pins.' }
$helperInputs = [ordered]@{}
foreach ($name in $helperPins.Keys) {
    $helperInputs[$name] = Read-PinnedBuildInput (Join-Path $scratch $name) $helperPins[$name]
}

# Only now populate the checkout's ignored generated build inputs.
$null = New-Item -ItemType Directory -Path $vendorRoot
$sdk = [IO.Directory]::CreateDirectory((Join-Path $vendorRoot 'android-platform-tools/37.0.1/windows-x64'))
foreach ($name in $sdkInputs.Keys) { Write-NewBuildInput (Join-Path $sdk.FullName $name) $sdkInputs[$name] }
foreach ($name in $helperInputs.Keys) { Write-NewBuildInput (Join-Path $native $name) $helperInputs[$name] }
Write-Output 'Prepared pinned local-only build inputs: 6 SDK entries and 3 generated native helpers. No device operation.'
