# Changelog

## Visible progress in verified and Fast copy

- Shows a numeric stage percentage when measured, alongside separate file, byte and job details in verified copy.
- Fast copy shows measured written bytes and the number of length-checked files, including progress during a large file. Its completed result still means length checks, not content verification.
- Unknown progress stays explicitly unknown. No file verification, publication, overwrite or USB policy was relaxed.

## Copy review, progress, and reporting

- The verified copy review keeps a compact preview and can search all planned destination paths on demand.
- The footer distinguishes copying, final audit, and completed verification. The report includes planned folders and explains canceled copies and fresh retries.
- No changes to the transfer engine, verification requirements, or available directions.

## Three-route source update

- Verified USB copy using SHA-256 in both directions, and optional length-only Fast copy from Android to Windows on supported destinations.
- Fast copy from Windows to Android is not available. No mode change or weaker publication fallback is automatic.
- Added instructions for rebuilding all three pinned Android read-only helpers from source.

## Initial source snapshot

- Windows 11 x64 desktop application for USB-authorized Android file copy, with Arabic and English UI.
- Verified copy route with SHA-256 content checks, local reporting, and no silent replacement or source deletion.
- Locked build dependency files, instructions for obtaining build inputs separately, and device-free Domain tests.
- The snapshot publishes source only. It does not qualify a portable binary, universal Android compatibility, performance parity with raw ADB, or every recovery scenario.
