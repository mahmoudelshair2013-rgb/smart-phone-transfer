# Validation and evidence

The measurements below describe the reviewed source baseline `ad5d298d08e8f0ae0730133cab7650cc386df350` and its corresponding local builds. They are not a certification of another build, a public download, or every Windows/Android combination.

| Check | Recorded result | What it establishes |
| --- | --- | --- |
| Device-free Domain tests | 74 passed, 1 optional million-entry test skipped, 0 failed in the local recovery rebuild | Generated test cases exercise application rules without running ADB. This does not validate physical USB. |
| Build from restored inputs | Windows x64 portable publish succeeded from a clean source extraction and a locked local package feed | The inputs were sufficient for that build. The rebuilt EXE had a different digest; bit-for-bit reproduction was not demonstrated. |
| Native Android build inputs | Three commit helpers and three read-only readers were built and matched their pins | The checked Android ABI inputs were reproduced. This does not authorize installation on a device or prove transfer behavior. |
| Windows desktop checks | 24 local layout cases on the original candidate; startup and shutdown in network-disabled Windows Sandbox | UI coverage and isolated startup/shutdown, not a full USB or network-egress test. |
| Physical USB on the exact original candidate | Full route/device acceptance not recorded | No claim of universal compatibility, crash durability on all media, or approved binary publication. |

To run the checks that don't need a phone, start with [Building and testing](BUILDING.md). For a report or PR, record the source revision or binary digest, route, environment, synthetic fixture, expectations, and actual result. Keep passed, failed, skipped, and not run separate. For USB results, include direction and mode, not a serial number, local path, or private report.

An eventual binary release needs device acceptance on the exact artifact, a scoped privacy review of the package, and a documented right to distribute its third-party contents. Earlier testing on a different artifact does not close those gates.
