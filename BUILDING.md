# Building and testing

The source targets Windows x64 for the desktop application. Use the .NET SDK version specified in `global.json` and restore the committed NuGet lock files. Developer dependency preparation may require network access. The ordinary installed or portable application must not download components at startup.

## Run a local, device-free test

From the repository root, use PowerShell:

```powershell
dotnet restore tests/FamilySafeTransfer.Domain.Tests/FamilySafeTransfer.Domain.Tests.csproj --locked-mode
dotnet test tests/FamilySafeTransfer.Domain.Tests/FamilySafeTransfer.Domain.Tests.csproj --no-restore -c Release
```

The Domain suite tests validation and transfer rules with generated data. It does not launch ADB, perform a live transfer, or qualify the Windows package.

## Build the full desktop release

The product build needs the pinned Windows USB transport inputs and notices, the brand assets, and the reviewed Android helpers. Keep privately supplied SDK binaries and built EXEs outside the source tree. Local build success does not settle permission to publish the bundled EXE. See [Third-party components](THIRD_PARTY.md). Do not substitute an unpinned SDK binary to work around missing inputs.

To prepare a fresh local checkout, supply a lawfully obtained, unpacked Platform-Tools 37.0.1 Windows x64 directory and explicitly select a trusted Clang installation. The source draft contains the dependency pins, not the SDK binaries. Clang 22.1.0 reproduced the reviewed native helper pins in the tested build environment.

```powershell
$clang = (Get-Command clang.exe -ErrorAction Stop).Source
$platformTools = Read-Host 'Enter the path to your unpacked Platform-Tools directory'
.\build\Initialize-LocalUsbBuildInputs.ps1 -PlatformToolsDirectory $platformTools -ClangPath $clang
```

The initializer verifies the exact SDK asset lengths and SHA-256 values, then builds and verifies the ARM, ARM64 and x64 helpers before writing the ignored local build inputs. It refuses existing build inputs rather than overwriting them. It does not download anything, install anything on a phone, or grant redistribution rights. To independently build only the helpers into a fresh directory, use `Build-AndroidCommitHelper.ps1` with `-ClangPath` and `-OutputDirectory`.

Once the approved dependencies are in place, build the ordinary portable app from the repository root:

```powershell
$project = 'src/FamilySafeTransfer.Desktop/FamilySafeTransfer.Desktop.csproj'
$output = './portable-build'
$readers = Join-Path (Get-Location).Path 'portable-selected-readers'
$pathMap = '-p:PathMap=' + (Get-Location).Path + '=/_/source'
if (Test-Path -LiteralPath $output) { throw 'Choose a new build output directory.' }
.\build\Build-AndroidSelectedReaders.ps1 -ClangPath $clang -OutputDirectory $readers
$readerInput = "-p:FstSelectedReaderAssetRoot=$readers"
dotnet restore $project --locked-mode -p:PortableSingleFile=true $readerInput
if ($LASTEXITCODE -ne 0) { throw 'Locked restore failed.' }
dotnet publish $project -c Release --no-restore -p:PortableSingleFile=true $readerInput $pathMap -o $output
if ($LASTEXITCODE -ne 0) { throw 'Portable build failed.' }
```

The desktop project already selects Windows x64. Do not pass a global runtime override to the locked restore: it changes the runtime identities of the library projects. A reviewed local dependency feed can be supplied explicitly when building offline. The compiler path mapping avoids tying compilation inputs to a particular checkout location. A successful build alone is not a claim of bit-for-bit reproducibility or release acceptance.

The reader build verifies the exact pinned files for all three phone ABIs before embedding. The generated ELF files are build inputs, not separate downloads for app users. Omitting the reader build and its property makes a verified-only build. Even with the readers, Fast copy from PC to Android is not available.

Do not enable hardware or laboratory build options for the ordinary release. Tests that require a specific device, media or an isolated fault environment are not equivalent to routine local tests. Use only approved synthetic fixtures.

### Reviewed notice build

After a locked restore, the optional `build/Stage-PortableNotices.ps1 -NuGetPackagesDirectory <path>` stages seven original .NET, Windows App SDK and WebView2 SDK license/notice files from the indicated local package cache and four SQLite-related texts from the source checkout. It verifies the eleven exact SHA-256 values and never replaces an existing stage. Add `-p:FstIncludeReviewedPortableNotices=true` to the portable publish command above to include them inside the EXE. The build checks the staged bytes again. Only the checked SQLite texts are included in the source handoff; the locally supplied Microsoft runtime texts are not. This is a reviewed subset and does not establish a complete notice set or permission to redistribute the resulting binary.
