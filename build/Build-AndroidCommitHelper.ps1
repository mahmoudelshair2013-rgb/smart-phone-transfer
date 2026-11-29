param(
    [Parameter(Mandatory)][string]$ClangPath,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$NativeSourceDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$workspacePrefix = $repositoryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
function Get-NativeBuildItem([string]$Path, [bool]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force
    $excluded = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band $excluded) -ne 0) {
        throw 'Unexpected or redirected native build input.'
    }
    $item
}
$compiler = Get-NativeBuildItem $ClangPath $false
if ($compiler.Name -ine 'clang.exe') { throw 'Expected an explicitly selected clang.exe.' }
$nativeDirectory = if ($NativeSourceDirectory) { [IO.Path]::GetFullPath($NativeSourceDirectory) }
    else { Join-Path $repositoryRoot 'src\FamilySafeTransfer.Adb\Native' }
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
foreach ($path in @($nativeDirectory,$outputRoot)) {
    if (!$path.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Native source and output must be inside the project workspace.'
    }
}
foreach ($name in @('safe_commit.c','safe_probe.h','fast_upload_stage_lab.h')) {
    $item = Get-NativeBuildItem (Join-Path $nativeDirectory $name) $false
    for ($directory = $item.Directory; $null -ne $directory; $directory = $directory.Parent) {
        $null = Get-NativeBuildItem $directory.FullName $true
    }
}
if (Test-Path -LiteralPath $outputRoot) { throw 'Native helper output directory must be new.' }
$parent = Get-NativeBuildItem (Split-Path -Parent $outputRoot) $true
for ($directory = $parent; $null -ne $directory; $directory = $directory.Parent) {
    $null = Get-NativeBuildItem $directory.FullName $true
}
$null = New-Item -ItemType Directory -Path $outputRoot
$null = Get-NativeBuildItem $outputRoot $true
$source = Join-Path $nativeDirectory 'safe_commit.c'
$targets = @(
    @{ Target = 'aarch64-linux-android21'; Name = 'safe-commit-arm64.bin'; Extra = @() },
    @{ Target = 'armv7a-linux-androideabi21'; Name = 'safe-commit-arm.bin'; Extra = @('-marm', '-fomit-frame-pointer') },
    @{ Target = 'x86_64-linux-android21'; Name = 'safe-commit-x64.bin'; Extra = @() }
)

foreach ($target in $targets) {
    $output = Join-Path $outputRoot $target.Name
    $compilerArguments = @(
        "--target=$($target.Target)", '-fuse-ld=lld', '-std=c11', '-Os',
        '-ffreestanding', '-fno-builtin', '-nostdlib', '-static',
        '-fno-stack-protector', '-fno-unwind-tables', '-fno-asynchronous-unwind-tables',
        '-fno-ident', '-ffunction-sections', '-fdata-sections',
        '-Wall', '-Wextra', '-Werror',
        '-Wl,--build-id=none', '-Wl,-e,_start', '-Wl,--gc-sections', '-Wl,-s',
        '-Wl,-z,noexecstack', '-Wl,-z,relro', '-Wl,-z,now', '-Wl,-z,max-page-size=4096'
    ) + $target.Extra + @($source, '-o', $output)
    & $compiler.FullName @compilerArguments
    if ($LASTEXITCODE -ne 0) { throw "Android helper compilation failed for $($target.Target)." }
    $file = Get-NativeBuildItem $output $false
    [pscustomobject]@{
        Name = $file.Name
        Bytes = $file.Length
        Sha256 = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
