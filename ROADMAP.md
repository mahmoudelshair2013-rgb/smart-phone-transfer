# Roadmap

This is a prioritized plan, not an announcement of new compatibility or a delivery date. Today the project copies accessible files over authorized USB between Windows and Android as described in the [supported mode table](README.md#choose-a-copy-mode).

## 1. Make Android compatibility easier to verify

- Record results by Windows version, Android version and CPU ABI, storage capability, transfer direction, and mode. Include small, large, and mixed-size generated file sets; same-name conflicts; interrupted copies; and destinations unable to publish a completed file safely.
- Organize test results so a device configuration can be marked supported, limited, or untested. An unsupported case must be explained, not routed silently to a weaker mode.
- Add clear UI diagnostics for driver problems, missing authorization, and storage limitations without collecting serial numbers or personal reports.

## 2. Improve speed and predictability without changing guarantees

- Measure transfer, verification, and final audit times separately. Compare changes using the same synthetic workload, cable, destination type, and verification scope.
- Look for redundant work and interface stalls before considering new copy paths. Keep device authorization, destination checks, preservation of originals, and the advertised verification level.
- Treat any new transport, direction, or commit policy as a separately reviewed feature. Do not call a length check content verification or promise a performance target before measurements.

## 3. Investigate Apple devices without promising support

- Begin with feasibility for limited local workflows that Apple supports on Windows, such as [file sharing with participating apps](https://support.apple.com/guide/devices-windows/transfer-files-between-your-devices-mchl4bd77d3a/windows). That is not general access to the iPhone filesystem.
- Before writing an adapter, check which documented interfaces are available to third-party programs, their authorization model, redistribution terms, destination guarantees, and test-device coverage. A workflow in Apple Devices is not evidence that a third-party API is available.
- Keep a proposed iPhone/iPad adapter separate from ADB. It must have its own permission, failure, verification, and privacy tests. No jailbreak, pairing bypass, cloud requirement, or support promise.

See [the maintenance workflow](MAINTENANCE.md) for the review and evidence expected before changing what the app claims to support.
