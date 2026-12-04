# Release 1.45.12

## Windows Diagnostic Relay

- Restore project sections and order from Codex's saved project and workspace metadata. Place subagents under their recorded parent and show the parent in the selected subagent's details.
- Show the model and reasoning effort as text, with a lightning icon for Standard, Fast, or UltraFast request speed. Display Ultra reasoning separately and retain the provider's effort in hover details when it differs.
- Show total, input, and output tokens per turn. Live average TPS uses recorded output tokens over the whole elapsed turn. Fixed-width timing columns keep the model and timeline in place as the numbers change.
- Include recently active captures beyond the previous sixteen-file limit. Share the read budget across captures so ready sources can update while larger logs continue loading.

## Windows folder measurement

- Continue pending index work between slices while maintaining the shared metadata budget. Existing cached readings remain available during the scan.
- Use the read-only `--measure-folder` command to report allocated bytes for a selected folder. [Command and report format](../FOLDER_MONITORING.md)

## Verification scope

The images show actual Windows WPF inspector windows with identical fictional metadata and recorded events. The baseline is the `v1.45.11` source. The synthetic run exercises saved workspace membership, a captured parent and child, displayed model settings, and turn token totals.

| 1.45.11 baseline | 1.45.12 candidate |
| --- | --- |
| ![Previous diagnostic inspector with an ungrouped child](../evidence/release-1.45.12/diagnostic-before.png) | ![Current inspector with a grouped subagent and Ultra effort](../evidence/release-1.45.12/diagnostic-after.png) |

The Windows checks cover localized controls, timer boundaries, distinct service tiers and reasoning efforts, token accounting, and concurrent Relay logs. A disposable folder comparison checks allocated bytes and pending work under the existing global query budget. The fixtures use no owner chats or account data.

The official package set retains Windows x64 and macOS Apple Silicon and Intel builds, plus Linux x64 and ARM64 preview packages. Native VM installation is a separate acceptance step.
