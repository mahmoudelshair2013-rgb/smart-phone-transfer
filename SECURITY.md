# Security and privacy

## Reporting a security issue

Use the repository's **Security → Report a vulnerability** channel if enabled. Do not post details that could expose user data or security weaknesses in a public issue or pull request. If the private channel is unavailable, wait for a private contact method.

Include the commit or release digest, affected transfer direction, and Windows and Android versions. Describe the behavior using generated files, with all personal details removed. Never send phone serials, credentials, ADB authorization keys, private file names, an unredacted transfer report, or a local recovery database. There is no promised response timeline or supported binary version in this source-only snapshot.

## Operating boundaries

- Approve USB debugging only for a computer you trust. The app does not require disabling antivirus, SmartScreen, access controls or driver signature checks. If Windows blocks an untrusted file, stop.
- Copy does not authorize deleting originals or performing actions from local report history. “Verified” is a scoped audit result; it is not proof of ongoing integrity or hardware durability.
- The app can generate private reports and recovery state. Keep them local and do not share them unredacted. Windows and any third-party sync configured for a destination are outside the project's control.
