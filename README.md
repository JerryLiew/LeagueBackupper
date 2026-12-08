# LeagueBackupper

## For developers and AI coding agents

**Before working in this repository, read [AGENTS.md](AGENTS.md), then [CONTRIBUTING.md](CONTRIBUTING.md).** These documents define repository safety, compatibility, performance acceptance/rollback, testing, and RC/stable release rules. They are the persistent handoff instructions; do not rely on a previous chat session.

## 2.0 development (unreleased)

The 2.0 development branch uses repository format version `2.0.0.0`. `info.json` records `PatchVersions` in import order and `PatchDependencies` maps each version to the earlier versions whose data blocks it reuses. Version 1.x repositories are rejected; no 1.x-to-2.0 conversion tool is included yet.

`verify-pack --path <file-or-directory>` checks Pack structure and index integrity by default. Add `--verify-payload` only when full per-chunk MD5 verification is required. `verify-repository --repository <repo>` runs extensible repository checks; its Pack check uses the same default.

## 1.4.0 headline: dramatically faster ZIP extraction

**Major ZIP extraction speedup — no repository conversion or reorganization required.** In our same-version, 33.61 GiB client test, the ZIP restore path improved from **47m01s to 10m38s with an 8 GiB payload cache**: approximately **4.42× the throughput and 77% less elapsed time**. With the default 4 GiB cache, that test took 12m40s. These are the ZIP improvements included in this release, not experimental Pack/reordering results.

Batch prefetch is enabled by default. Add `--cache-gib 8` to your existing extract command if you have sufficient memory; total process memory exceeds the payload budget (about 9.66 GiB peak working set in that 8 GiB test). The source was a USB external disk and output an NVMe SSD; cache state/background load were not controlled, so results are workload-specific, not a speed guarantee. All 633 output files passed length and MD5 verification.

ZIP remains the default format. Small backup allocation fixes, performance reports, and regression coverage are also included. See `RELEASE-NOTES-1.4.0.md` for details and limitations.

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

### ZIP extraction memory budget

Normal backup and extraction use ZIP storage. Extraction batches source reads with a configurable payload cache:

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> -o <output> --cache-gib 8
```

`--cache-gib` defaults to 4; use 2, 4, 8, or another integer from 0 through 64. Zero disables batch prefetch. Metadata and runtime memory are additional to this payload budget. Performance statistics are enabled by default; see `PERFORMANCE-DIAGNOSTICS.md` for report details.

### Experimental Pack storage (disabled by default)

Current master includes experimental `analyze-layout`, `materialize-layout`, and `optimize-repository` commands. They run **only when explicitly invoked**; ordinary ZIP backup/extract never trigger them. For copy-only automatic repository reorganization with configurable strategy selection, stage pauses/resume, and full-version validation, see `REPOSITORY-OPTIMIZER.md`. This creates a new experimental Pack repository; it never converts the source in place. These additions are after the existing v1.4.0 tag and are not retroactively added to that release package.

Pack code and migration/benchmark commands are retained for research, not as the default backend. A Pack repository requires explicit opt-in for extraction **and** validation:

```bash
LeagueBackupper.Commandline.exe extract -r <pack_repo_path> -v <patch_version> -o <output> --experimental-pack --cache-gib 8
```

Without `--experimental-pack`, Pack repositories are rejected rather than automatically enabled. Core callers must pass `enableExperimentalPack: true` to `DefaultPatchExtractPipelineBuilder`. Pack v1 does not support backup append. ZIP repositories are never converted automatically; `migrate-pack` only creates a separate new repository. See `PACK-FORMAT.md` for limitations and safety checks. Keep the original ZIP repository.



## Libraries

- [LeagueToolkit](https://github.com/LeagueToolkit/LeagueToolkit) — a library for parsing and editing League of Legends assets. Used here to parse WAD files in the game client.

## Known Issues

- Restore startup still reads repository-wide indexes; total index memory can grow with the number of chunks. Data cache budgets do not cap total process memory. Large-scale 200–300 GiB growth performance has not been validated.
- Backup is not transactionally committed; interrupted new backups may leave partial output. Keep original clients and independent backups until validation succeeds.

## ⚠️ Note

Although this tool has been tested across many game versions, Riot Games may introduce changes in future updates that could cause the backup process to fail.

**After backing up your game client, do not delete the original files first.** Run `extract --validate-only` (or manually test the extracted client) before removing the original.
