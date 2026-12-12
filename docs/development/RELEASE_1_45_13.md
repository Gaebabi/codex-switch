# Release 1.45.13

## Windows desktop backend

- Open a branch or an attached side chat from a paginated Codex conversation. Follow the original conversation and the exact referenced segment, including when the source has moved to archived sessions.
- Stream Zstandard-compressed history at the original uncompressed byte offsets. Preserve the original files and reject invalid boundaries, ambiguous segments and mismatched accounts.
- Keep native forks subscribed so the first turn and MCP inventory remain available. Only a required model handoff reloads a new fork. Ordinary native history inspection no longer opens the protected checkpoint store.
- Support the reviewed Codex CLI 0.177.3 alongside 0.167.0-alpha.4.1. The model catalog still requires an exact supported client.

The Windows update also includes the [Diagnostic Relay and folder measurement changes from 1.45.12](RELEASE_1_45_12.md). Quit Codex and Switch when work is idle before updating. Preserve the original data directory and connection settings.

## Verification and limits

The backend contracts use a disposable Codex home, the actual CLI and loopback inference. A branch displays the source turn. An attached side chat links to the same source and starts with its own empty visible history. Both accept a follow-up turn. The recovery tests cover compressed parents, a later segment, invalid offsets, duplicate sources and cross-account refusal.

An index entry alone cannot restore missing source files. Provider-specific protected checkpoints remain bound to their original account and conversation. This update does not reconstruct conversations or move them across accounts.

### Windows x64 verification

These offscreen captures show the isolated test harness running the actual Switch backend with Codex CLI 0.177.3 and a fictional conversation. The first request creates an ordinary branch and the second attaches a side chat. Both versions use the same inputs.

| 1.45.12 backend | 1.45.13 backend |
| --- | --- |
| ![Both fork requests failed](../evidence/release-1.45.13/before.png) | ![Both forks and their MCP and turn queries succeeded](../evidence/release-1.45.13/after.png) |
