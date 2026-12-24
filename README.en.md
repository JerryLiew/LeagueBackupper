<p align="right">
  English · <a href="README.md">简体中文</a>
</p>

# LeagueBackupper

[Download](https://github.com/JerryLiew/LeagueBackupper/releases/latest) · [2.0 upgrade notes](RELEASE-NOTES-2.0.0.md)

Windows x64 · Requires the .NET 11 Runtime. Choose the `LeagueBackupper.UI` archive for the desktop app or the CLI archive for scripting. Convert 1.x repositories to a new directory and keep the original.

Back up multiple versions of the League of Legends client with minimal disk usage, and restore any version in full. It stores only the differing chunks between versions and shares identical data across all versions — the more versions you back up and the more often you update, the more space you save.

Because this is differential backup, the first backup has no existing data to reuse and effectively becomes a full backup. Space is saved from the second backup onward, when a new version hits chunks already stored. The farther apart two versions are, the fewer old chunks can be reused, and the more new data that backup must add. In typical use, **backing up frequently — so adjacent versions stay close — means less incremental data each time and better overall savings**; skipping versions or waiting a long time between backups makes each new backup larger.

In my own repository: **37 client versions with about 1.1 TB of original data take only 77.1 GB after backup — a 93% space saving**. That means keeping every historical version, ready to restore at any time, for roughly one-tenth of the disk space.

![LeagueBackupper main window (English)](screenshot-en.png)

Copyright © 2026 MajorPunk · JerryLiew, licensed under [GPL-3.0-only](LICENSE), without warranty. Third-party components retain their respective licenses.

## How it works

LeagueBackupper stores only the **differences** between client versions, rather than duplicating every identical file for each version. When you need a specific version, it fully reconstructs the original client from the stored data.

## Command-line tool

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

## Libraries

- [LeagueToolkit](https://github.com/LeagueToolkit/LeagueToolkit) — a library for parsing and editing League of Legends assets. Used here to parse WAD files in the game client.

## Known Issues

- Restore startup reads repository-wide indexes; incremental backup also reads historical chunk manifests for validation/ownership. Time and memory grow with repository size. Cache budgets do not cap total process memory. Large-scale 200–300 GiB growth performance has not been validated.

## ⚠️ Note

Although this tool has been tested across many game versions, Riot Games may introduce changes in future updates that could cause the backup process to fail.

**After backing up your game client, do not delete the original files first.** Run `extract --validate-only` (or manually test the extracted client) before removing the original.

> **⚠️ Compatibility warning**: This repository format is **not compatible with 1.0 repositories** and cannot read old repositories directly. The command-line tool `convert-repository` is provided to convert 1.0 repositories to the new format.

## For developers and AI coding agents

**Before working in this repository, read [AGENTS.md](AGENTS.md), then [CONTRIBUTING.md](CONTRIBUTING.md).** These documents define repository safety, compatibility, performance acceptance/rollback, testing, and RC/stable release rules. They are the persistent handoff instructions; do not rely on a previous chat session.
