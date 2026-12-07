# Maintenance workflow

Maintainers are responsible for reviewing changes and release claims. Each change should connect a reported problem to a reproducible check. The [validation record](VALIDATION.md) gives examples of evidence and its limits.

| Work | Proposed use of Codex | Maintainer check |
| --- | --- | --- |
| Triage and diagnostics | Group similar public reports, identify the affected route, and draft a small reproducer using synthetic files. | Confirm relevance and remove identifiers. Redirect security details to the private reporting process. |
| Regression tests and review | Propose focused tests for safety rules, filenames, RTL/LTR behavior, interruption and mode-specific results; review small diffs against those rules. | Read and run the tests. Reject changes that weaken data checks or expand USB access without review. |
| Compatibility and performance | Analyze redacted benchmark summaries and propose testable improvements. Help build mock adapters before attempting hardware work. | Accept only measured gains under the same test scope and documented device capabilities. |
| Release preparation | Draft notes and track open test and dependency obligations. | Pin the tested revision and verify the artifact, privacy screen, redistribution basis, and checksum. Only the maintainer approves publication. |

Codex is a development tool, not part of the distributed app or its runtime. This workflow does not enable access to personal payloads, ADB keys, unredacted reports, credentials, or private device identifiers. It does not give an automated process permission to access a physical device, publish a release, or change security policy. All contributions follow [the contribution guide](CONTRIBUTING.md).
