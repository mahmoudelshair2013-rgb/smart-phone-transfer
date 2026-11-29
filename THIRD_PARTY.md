# Third-party components

The project's [Apache-2.0 license](LICENSE) covers project-authored code, not the third-party dependencies below.

## Android Debug Bridge (ADB)

The Windows portable build uses Android Debug Bridge from Google's [Android SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools), revision 37.0.1 for Windows x64. Upstream ADB source and notices are available from the [Android Open Source Project](https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/). Smart phone transfer is an independent project and is not a Google or Android product.

The local build includes `adb.exe`, `AdbWinApi.dll`, and `AdbWinUsbApi.dll`, together with Google's unmodified `NOTICE.txt` and `source.properties`. The [dependency pins](build/PlatformTools.win-x64.json) specify the exact files and SHA-256 values. Those executable files and the upstream notice are not copied into this source draft; the local build takes them from the supplied Platform-Tools archive contents. See [Building and testing](BUILDING.md).

The SDK download terms distinguish restrictions on redistributing the SDK from the separate terms of components released under open-source licenses (sections 3.4–3.5). This acknowledgement identifies the source of the files; it is not a license or a complete set of notices for an approved binary distribution. Do not remove the original notices.

## Other dependencies

The reviewed SQLite attribution, including pinned version information and source references, is in [SQLite-Attribution.txt](build/notice-texts/SQLite-Attribution.txt). It separates SQLite core from the Microsoft.Data.Sqlite and SQLitePCLRaw package licenses.

The package lock files record the resolved dependencies. This overview is not a complete inventory or attribution for the Windows portable bundle. A project's own source license does not change an upstream dependency's terms.
