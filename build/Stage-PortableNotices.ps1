param(
    [Parameter(Mandatory)][string]$NuGetPackagesDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$pins = @(
    @{ input = 'microsoft.netcore.app.runtime.win-x64/10.0.15/LICENSE.TXT'; name = 'DotNet-License.txt'; size = 1139; hash = 'd7a68596ab69b06f51ca278a6545148e4269a9381c26d597c13df5d88e08cf5b' }
    @{ input = 'microsoft.netcore.app.runtime.win-x64/10.0.15/THIRD-PARTY-NOTICES.TXT'; name = 'DotNet-Notices.txt'; size = 78041; hash = '6d15e10a101c6bfff2ab4429ed061bf76c456fc4b23ad6b03e0d0f8377148a21' }
    @{ input = 'microsoft.web.webview2/1.0.3719.77/LICENSE.txt'; name = 'WebView2-Sdk-License.txt'; size = 1487; hash = '0af8f1b807512aae39c2ac1aa4d0cae65cabecb6fd554b8439a5162a0d6eca55' }
    @{ input = 'microsoft.web.webview2/1.0.3719.77/NOTICE.txt'; name = 'WebView2-Sdk-Notices.txt'; size = 3894; hash = '106423785c5b7eba0a8e61d1837f2132e9c828e20ad530f565d981c1df60dd90' }
    @{ input = 'microsoft.windowsappsdk.runtime/2.6.5/license.txt'; name = 'WindowsAppSdk-License.txt'; size = 12637; hash = '5b11e6347756e40fe0274bc08c97f89201b94f0d50181a09a00f1f4740840501' }
    @{ input = 'microsoft.windowsappsdk.runtime/2.6.5/NOTICE.txt'; name = 'WindowsAppSdk-Runtime-Notices.txt'; size = 340893; hash = '572b43d41dea717dae7dc5de69acb20a74df025e8f5a3c0aa6f7bca02615e23c' }
    @{ input = 'microsoft.windowsappsdk.winui/2.6.5/NOTICE.txt'; name = 'WindowsAppSdk-WinUI-Notices.txt'; size = 2061; hash = 'e25393c0d340a1821827b093fa4dbbfcccd8feb7bf769e7fa773e3955cd5314b' }
    @{ input = 'build/notice-texts/Microsoft.Data.Sqlite-License.txt'; local = $true; name = 'Microsoft.Data.Sqlite-License.txt'; size = 1116; hash = 'cfc21f5e8bd655ae997eec916138b707b1d290b83272c02a95c9f821b8c87310' }
    @{ input = 'build/notice-texts/SQLite-Attribution.txt'; local = $true; name = 'SQLite-Attribution.txt'; size = 1315; hash = '40a8c3b69d69817e52e14acf9759527991dd9fb7abe3245ea0c365e26f5e7295' }
    @{ input = 'build/notice-texts/SQLitePCLRaw-Applicable-Notice.txt'; local = $true; name = 'SQLitePCLRaw-Applicable-Notice.txt'; size = 1696; hash = '942340ac4026e754129edbddc46d37fdfaf778a1f00d98233c50504ad885665b' }
    @{ input = 'LICENSE'; local = $true; name = 'SQLitePCLRaw-License.txt'; size = 11358; hash = 'cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30' }
)

function Get-NoticeItem([string]$path, [bool]$directory) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
    $exclude = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device
    if ($item.PSProvider.Name -cne 'FileSystem' -or $item.PSIsContainer -ne $directory -or ($item.Attributes -band $exclude) -ne 0) {
        throw 'PORTABLE_NOTICE_PATH_NOT_ORDINARY'
    }
    for ($parent = $(if ($directory) { $item.Parent } else { $item.Directory }); $null -ne $parent; $parent = $parent.Parent) {
        if (($parent.Attributes -band $exclude) -ne 0) { throw 'PORTABLE_NOTICE_PATH_REDIRECTED' }
    }
    $item
}

$cache = Get-NoticeItem $NuGetPackagesDirectory $true
$vendor = Get-NoticeItem (Join-Path $repository 'vendor') $true
$output = Join-Path $vendor.FullName 'portable-notices-win-x64-v2'
if (Test-Path -LiteralPath $output) { throw 'PORTABLE_NOTICE_OUTPUT_EXISTS' }

$verified = [Collections.Generic.Dictionary[string,byte[]]]::new([StringComparer]::OrdinalIgnoreCase)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    foreach ($pin in $pins) {
        $root = if ($pin.local) { $repository } else { $cache.FullName }
        $path = Join-Path $root $pin.input
        # The private development checkout stores the public LICENSE template below.
        if ($pin.input -ceq 'LICENSE' -and !(Test-Path -LiteralPath $path)) {
            $path = Join-Path $repository 'docs/public-draft/LICENSE'
        }
        $item = Get-NoticeItem $path $false
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ($stream.Length -ne $pin.size) { throw 'PORTABLE_NOTICE_INPUT_LENGTH_MISMATCH' }
            $bytes = New-Object byte[] $pin.size
            $offset = 0
            while ($offset -lt $bytes.Length) {
                $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
                if ($read -lt 1) { throw 'PORTABLE_NOTICE_INPUT_TRUNCATED' }
                $offset += $read
            }
            $digest = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()
            if ($digest -cne $pin.hash) { throw 'PORTABLE_NOTICE_INPUT_HASH_MISMATCH' }
            $verified.Add($pin.name, $bytes)
        }
        finally { $stream.Dispose() }
    }
}
finally { $sha.Dispose() }

# Never overwrite existing notice output. Inputs are checked before creating the output.
$null = New-Item -Path $output -ItemType Directory -ErrorAction Stop
foreach ($pin in $pins) {
    $data = $verified[$pin.name]
    $writer = [IO.File]::Open((Join-Path $output $pin.name), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $writer.Write($data, 0, $data.Length); $writer.Flush($true) }
    finally { $writer.Dispose() }
}
Write-Output "Staged $($pins.Count) byte-verified notices for the Windows x64 portable build."
