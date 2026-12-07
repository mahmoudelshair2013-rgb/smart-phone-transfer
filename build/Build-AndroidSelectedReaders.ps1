param(
    [Parameter(Mandatory)][string] $ClangPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$compiler = Get-Item -LiteralPath $ClangPath
if ($compiler.PSIsContainer -or $compiler.Name -cne 'clang.exe' -or
    ($compiler.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'Select an ordinary clang.exe from a trusted LLVM installation.'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Choose a fresh output directory.' }
$parent = Get-Item -LiteralPath (Split-Path -Parent $destination)
if (!$parent.PSIsContainer -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'The output parent must be an existing ordinary directory.'
}
$repository = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repository 'src/FamilySafeTransfer.Adb/Native/safe_commit.c'
$flags = @('-fuse-ld=lld', '-std=c11', '-Os', '-ffreestanding', '-fno-builtin', '-nostdlib', '-fno-stack-protector',
    '-Wall', '-Wextra', '-Werror', '-static', '-fno-unwind-tables', '-fno-asynchronous-unwind-tables', '-fno-ident',
    '-ffunction-sections', '-fdata-sections', '-Wl,--build-id=none', '-Wl,-e,_start', '-Wl,--gc-sections', '-Wl,-s',
    '-Wl,-z,noexecstack', '-Wl,-z,relro', '-Wl,-z,now', '-Wl,-z,max-page-size=4096')
$readOnly = @('-DFST_FAST_SOURCE_READ_LAB', '-DFST_FAST_SOURCE_DIRECTORY_LAB', '-DFST_FAST_SELECTED_READER_CANDIDATE')
$targets = @(
    @{Triple='aarch64-linux-android21'; Name='arm64'; Machine=183; Extra=@(); Bytes=9112
      Sha='e45ebb70e9e4110e955d44e8ef9fc2dcfbae735d7f1aff476524466941b4e9b9'},
    @{Triple='armv7a-linux-androideabi21'; Name='arm'; Machine=40; Extra=@('-marm','-fomit-frame-pointer'); Bytes=10972
      Sha='9a40f866001dad77db96a064c5c30598c9561aa8d8828b423c686d39a3e39102'},
    @{Triple='x86_64-linux-android21'; Name='x64'; Machine=62; Extra=@(); Bytes=9472
      Sha='071e4fe60bcab555001b1dc61dbae7fd218dd554edd2ebdcb501d4dc4804e409'}
)
$null = New-Item -ItemType Directory -Path $destination
$results = foreach ($target in $targets) {
    $name = "selected-candidate-$($target.Name).elf"
    $out = Join-Path $destination $name
    $arguments = @("--target=$($target.Triple)") + $flags + $target.Extra + $readOnly + @($source, '-o', $out)
    & $compiler.FullName @arguments
    if ($LASTEXITCODE -ne 0) { throw "Selected read-only helper build failed for $($target.Name)." }
    $bytes = [IO.File]::ReadAllBytes($out)
    $sha = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($bytes.Length -ne $target.Bytes -or $bytes[0] -ne 127 -or $bytes[1] -ne 69 -or
        $bytes[2] -ne 76 -or $bytes[3] -ne 70 -or $bytes[5] -ne 1 -or
        [BitConverter]::ToUInt16($bytes,18) -ne $target.Machine -or $sha -cne $target.Sha) {
        throw "Selected reader does not match the pinned release input for $($target.Name). Do not use this directory."
    }
    $text = [Text.Encoding]::ASCII.GetString($bytes)
    foreach ($command in @('--observe-selected-directory','--observe-selected-file','--stream-selected-file')) {
        if (!$text.Contains($command + [char]0)) { throw 'Selected reader is missing a required command.' }
    }
    foreach ($command in @('--commit','--exclusive','--mkdir','--probe','--stage','--release-stage','--stream-stage-lab','--publish-stage-lab')) {
        if ($text.Contains($command + [char]0)) { throw 'Write command in the selected read-only build.' }
    }
    [pscustomobject]@{ name=$name; bytes=$bytes.Length; sha256=$sha }
}
$results
