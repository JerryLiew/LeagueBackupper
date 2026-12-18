# LeagueBackupper

**Windows 桌面版（开发中）**：[使用说明、仓库管理与设置](LeagueBackupper.UI/README.md)。

Copyright © 2026 MajorPunk · JerryLiew. LeagueBackupper is licensed under the [GNU General Public License, version 3 only](LICENSE) (`GPL-3.0-only`), without warranty. Third-party components retain their respective licenses.

## For developers and AI coding agents

**Before working in this repository, read [AGENTS.md](AGENTS.md), then [CONTRIBUTING.md](CONTRIBUTING.md).** These documents define repository safety, compatibility, performance acceptance/rollback, testing, and RC/stable release rules. They are the persistent handoff instructions; do not rely on a previous chat session.

## 2.0 release preparation (unreleased)

The 2.0 development branch uses repository format version `2.0.0.0`. `info.json` records `PatchVersions` in import order and `PatchDependencies` maps each version to the earlier versions whose data blocks it reuses. Ordinary commands reject 1.x; use the explicit `convert-repository` command to create a new fully verified 2.0 Pack repository, optionally reordered during conversion. See `REPOSITORY-CONVERSION.md`.

**Pack is the official and only ordinary backup/extract/validate backend in 2.0.** Initial and incremental backups write only new chunks into new immutable Pack files. Layout analysis, materialization and optimization are official, explicit commands supporting Pack inputs and new Pack outputs; optimized repositories support further backup. ZIP implementations and tests remain in code for maintenance and explicit migration/comparison, but ordinary commands reject ZIP rather than silently converting it. See `RELEASE-NOTES-2.0.0.md`.

The CLI options `--experimental-pack` and ZIP-only `--no-read-cache`, and the corresponding Core extraction Builder parameters, have been removed. `migrate-pack` changes containers only, not 1.x metadata: never edit info.json to bypass the version check.

`verify-pack --path <file-or-directory>` checks Pack structure and index integrity by default. Add `--verify-payload` only when full per-chunk MD5 verification is required. `verify-repository --repository <repo>` runs extensible repository checks; its Pack check uses the same default.

## 1.4.0 headline: dramatically faster ZIP extraction

**Historical 1.4.0 results, not Pack performance claims.** In our same-version, 33.61 GiB client test, the ZIP restore path improved from **47m01s to 10m38s with an 8 GiB payload cache**: approximately **4.42× the throughput and 77% less elapsed time**. With the default 4 GiB cache, that test took 12m40s. These results concern the old ZIP path, retained in code, not 2.0 Pack/reordering performance.

Batch prefetch is enabled by default. Add `--cache-gib 8` to your existing extract command if you have sufficient memory; total process memory exceeds the payload budget (about 9.66 GiB peak working set in that 8 GiB test). The source was a USB external disk and output an NVMe SSD; cache state/background load were not controlled, so results are workload-specific, not a speed guarantee. All 633 output files passed length and MD5 verification.

See `RELEASE-NOTES-1.4.0.md` for historical details and limitations. The 2.0 default format is Pack; old release tags/packages are not changed.

Build/package with Python 3.11+ and .NET 11 SDK: run `python build.py` from `F:\WorkSpace\C#\LeagueBackupper`. The default Windows x64 package requires .NET 11 Runtime. Local artifacts are written under `F:\WorkSpace\C#\LeagueBackupper\artifacts`; packaging never pushes or overwrites an existing package.

A tool for backing up multiple versions of the League of Legends client with minimal disk footprint.

## How it works

LeagueBackupper stores only the **differences** between client versions, rather than duplicating every identical file for each version. When you need a specific version, it fully reconstructs the original client from the stored data.

## Usage

### Backup a game client

```bash
LeagueBackupper.Commandline.exe backup -g <game_root_folder_path> -r <repo_path>
```

- `<game_root_folder_path>`: The root folder of the game client you want to back up.
- `<repo_path>`: The folder where your backup repository stores the backed-up data.

### Extract a game client from your repository

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> -o <output>
```

- `<repo_path>`: The folder where your backup repository is stored.
- `<patch_version>`: The game version you want to extract.
- `<output>`: The destination folder where the extracted client files will be placed (this becomes the root directory of the game).

### Validate a backed-up client

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> --validate-only
```

Same as `extract`, but does not write any files — it only verifies that all backed-up client files are intact and correct.

### Storage savings and per-version statistics

Successful Pack backups, conversions and 2.0 reorganization outputs persist small `StorageStatistics` summaries in `info.json`, including original sizes, Pack file sizes, new chunks/bytes, historical reuse and within-version reuse. No per-file records are added. `--no-stats` disables performance diagnostics, not these storage counters.

For existing repositories, `repository-stats --repository <pack_repo> [--output <new_external_json>]` calculates a read-only report from indexes/manifests without reading payloads or modifying the repository. Storage ratio means Pack file bytes / total original bytes, excluding metadata/reports/filesystem allocation. See `STORAGE-STATISTICS.md` for exact definitions, costs and limitations.

### Pack extraction memory budget

Normal backup and extraction use Pack storage. Extraction batches source reads with a configurable payload cache:

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> -o <output> --cache-gib 8
```

`--cache-gib` defaults to 4; use 2, 4, 8, or another integer from 0 through 64. Zero disables batch prefetch. Metadata and runtime memory are additional to this payload budget. Performance statistics are enabled by default; see `PERFORMANCE-DIAGNOSTICS.md` for report details.

### Official Pack storage and repository optimization

Convert an existing 1.x ZIP repository (source remains read-only):

```text
LeagueBackupper.CommandLine.exe convert-repository --source <1.x_repo> --destination <new_2.0_pack_repo>
LeagueBackupper.CommandLine.exe convert-repository --source <1.x_repo> --destination <new_2.0_pack_repo> --optimize
```

Default: no reordering. `--optimize` analyzes first and writes reordered Pack directly from ZIP, without an intermediate Pack copy. Both modes fully validate every version before publishing the destination. Workspace defaults to `<destination>.conversion`; `--cache-gib` defaults to 4 (1–64), `--no-stats` disables optional reports only. Existing destination/workspace and ambiguous legacy imports are rejected; no automatic resume. Keep the original repository. See `REPOSITORY-CONVERSION.md`.

`analyze-layout`, `materialize-layout`, and `optimize-repository` are official commands. They run **only when explicitly invoked**; ordinary backup/extract never trigger them. Pack and explicit legacy ZIP inputs are supported. Copy-only optimization creates a NEW Pack repository with full-version validation, configurable strategy selection and stage pauses/resume; see `REPOSITORY-OPTIMIZER.md`. Existing v1.4.0 tags/packages are unchanged.

No experimental opt-in is needed for backup, extraction or validation:

```bash
LeagueBackupper.Commandline.exe extract -r <pack_repo_path> -v <patch_version> -o <output> --cache-gib 8
LeagueBackupper.Commandline.exe optimize-repository --source <pack_repo_path> --destination <new_nonexistent_directory>
```

Initial backup requires a new/empty directory; subsequent backups append different client versions, sharing existing chunks and never overwriting old Packs. `migrate-pack` explicitly converts a ZIP repository with supported 2.0 metadata into a separate new Pack repository; it is not a 1.x upgrade tool. Keep the source repository and independent backups. See `PACK-FORMAT.md` for safety checks.



## Libraries

- [LeagueToolkit](https://github.com/LeagueToolkit/LeagueToolkit) — a library for parsing and editing League of Legends assets. Used here to parse WAD files in the game client.

## Known Issues

- Restore startup reads repository-wide indexes; incremental backup also reads historical chunk manifests for validation/ownership. Time and memory grow with repository size. Cache budgets do not cap total process memory. Large-scale 200–300 GiB growth performance has not been validated.
- Backup is not transactionally committed; interruptions may leave incomplete files, unregistered complete Packs or metadata. Incomplete files are not indexed as Packs; existing outputs and unowned chunks cause append to fail rather than overwrite. Inspect recovery before retrying; do not blindly delete data. A repository file lock prevents ordinary concurrent backups to the same repository. Core Shared state is process-global: do not run different repository backups concurrently in a host process.
- `verify-pack` / `verify-repository` default to structure/index/duplicate checks, not full version restorability. `--verify-payload` adds per-chunk MD5; use `extract --validate-only` for complete reconstructed-file MD5. Keep original clients and independent backups.

## ⚠️ Note

Although this tool has been tested across many game versions, Riot Games may introduce changes in future updates that could cause the backup process to fail.

**After backing up your game client, do not delete the original files first.** Run `extract --validate-only` (or manually test the extracted client) before removing the original.
