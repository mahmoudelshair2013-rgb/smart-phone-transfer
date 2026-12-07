# Smart phone transfer

A Windows 11 x64 desktop app for copying files between a PC and a USB-authorized Android device. The interface is available in English and Arabic. [العربية](README.ar.md)

**This repository publishes source code and build instructions. It does not advertise a downloadable Windows release.** Do not download builds from links in issues, comments, or unofficial mirrors.

## What the app does

- Browse accessible folders on the PC and phone, select files and folders, and copy in either direction. A data-capable USB cable, Windows device support and approval of USB debugging on the phone are required.
- **Verified copy (SHA-256):** available in both directions. The app checks file contents, keeps originals, and does not replace existing files. It can leave a conflict unchanged or keep both under different names.
- **Fast copy (length check only):** from Android to PC only, on a compatible USB session and a supported local NTFS destination, when built with the pinned read-only reader. It checks the length of copied files and does not confirm content matches. The app asks before placing the reader in a technical phone directory for the job; it does not remove it automatically.
- **Fast copy from PC to Android is not available.** Use verified copy to send files to the phone. The app never changes modes automatically.
- Use USB for phone transfers. There is no Wi-Fi transfer option, account sign-in, cloud feature, built-in telemetry, or runtime component download. The private ADB service uses the local loopback interface on the PC; that is not a wireless phone connection.

## Limits and local data

- Access depends on the phone, its permissions, drivers and storage. Some phone destinations cannot publish the completed file safely under its final name; in that case the default verified route stops rather than silently downgrading. An explicitly selected exclusive-create option, where offered, can leave an incomplete destination file after interruption. It does not overwrite an existing file.
- “Verified” is an audit result for the files and observations in a completed job. It is not an ongoing guarantee against later changes, disk failure, or power loss. There is no raw ADB mode, source deletion, iOS support, or full-phone backup.
- A portable build is distributed as one file but can extract its dependencies at startup and store reports, recovery state, and ADB authorization material locally. Reports can include file names, paths, and fingerprints. Never attach them to public issues. Third-party sync configured for a destination is outside the app's control.

## Build, licensing and security

- [Build and run the device-free tests](BUILDING.md). The build requires pinned dependencies, including a separately obtained Android SDK Platform-Tools input. It does not require a Google account or Google Play services at runtime.
- [Apache-2.0 license](LICENSE) for project-authored code and build scripts. [Third-party components and notices](THIRD_PARTY.md) have their own terms. This project is independent of Google and Microsoft.
- [Contributing](CONTRIBUTING.md) · [Security and privacy](SECURITY.md). Use private reporting for security concerns. Do not disable Windows or Android protections to use this software.
