# Smart phone transfer

<img src="src/FamilySafeTransfer.Desktop/Assets/SmartPhoneTransfer.png" width="64" alt="Smart phone transfer icon">

Copy files between a Windows 11 x64 PC and a USB-authorized Android device. Browse both devices, review the destination before copying, and see what was verified, skipped, or left incomplete. The interface is available in English and Arabic. [اقرأ بالعربية](README.ar.md)

**Source code and build instructions are available. No Windows EXE is published from this repository.** Do not use binaries linked from issues or unofficial mirrors.

## Why use it?

- **Know what happened to your files.** Verified copy compares SHA-256 content fingerprints. Matching destination files do not need to be copied again, and conflicts are not silently overwritten.
- **Separate speed from verification.** Fast copy is an explicit choice for compatible Android-to-PC jobs. A length check is not proof that file contents match.
- **Keep transfers and reports local.** The app uses authorized USB and keeps originals. It has no cloud account, telemetry, wireless phone transfer, or runtime component download.

## Choose a copy mode

| Mode | Direction | What the result tells you |
| --- | --- | --- |
| **Verified copy** | Android ↔ Windows, where device and storage capabilities permit | File contents are checked with SHA-256. A matching destination can be kept without re-copying; a conflicting file can be left unchanged or kept under a different name. |
| **Fast copy** | Android → Windows only, to a supported local NTFS destination | Copied file lengths are checked, not content. Requires a compatible USB session and a build with the pinned read-only Android helper. |

To get started with a build, connect an authorized Android device with a data-capable USB cable, approve USB debugging, select a destination, and review the proposed copy. Keep your originals until you've reviewed the result. The app never switches copy modes silently.

### Important limits

- Access depends on the device, storage, and Windows driver. Fast copy may ask permission to place its read-only helper in a technical phone folder; it is not automatically removed. There is no raw ADB mode, fast copy to Android, source deletion, full-phone backup, or iPhone support.
- If a phone destination cannot safely publish a completed file under its final name, the default verified route stops. An explicit exclusive-create option, where offered, may leave a partial file after interruption, but does not overwrite an existing file.
- A portable build can extract dependencies and store reports, recovery state, and ADB authorization data on the PC. Reports may contain names, paths, and hashes; do not attach them to public issues. Local ADB loopback is not wireless phone transport. Separately configured folder synchronization is outside the app's control.
- A verified result describes the completed checks in that job. It is not a guarantee against later edits, disk failure, or power loss.

## Build, validate, or contribute

- [Build and run the tests](BUILDING.md) · [Recorded results and their limits](VALIDATION.md)
- [Roadmap: more devices, transfer routes, and iPhone feasibility](ROADMAP.md) · [Maintenance workflow](MAINTENANCE.md)
- [Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md) · [Security and private reporting](SECURITY.md)

Project-authored code and build scripts are under [Apache-2.0](LICENSE). [Third-party components](THIRD_PARTY.md) have their own terms. This is an independent project, not a product of Google, Microsoft, or Apple.
