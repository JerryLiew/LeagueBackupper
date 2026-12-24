<p align="right">
  <a href="README.en.md">English</a> · 简体中文
</p>

# LeagueBackupper

[下载正式版](https://github.com/JerryLiew/LeagueBackupper/releases/latest) · [2.0 升级说明](RELEASE-NOTES-2.0.0.md)

Windows x64 · 需要 .NET 11 Runtime。桌面用户请选择 `LeagueBackupper.UI` 压缩包；脚本用户请选择命令行包。1.x 仓库需先转换到新目录，保留原仓库。

以极小的磁盘占用，备份英雄联盟客户端的多个版本，并在需要时完整还原任意一个版本。它只保存各版本之间的差异块，相同的数据在所有版本间共享；备份的版本越多、更新越频繁，节省的空间越明显。

由于采用差异备份，首次备份时仓库里还没有历史数据可复用，会退化为一次全量备份；从第二次开始，新版本命中此前已保存的数据块时，才会体现出空间节省。相邻两个版本差距越大，能命中的旧块就越少，当次需要新增保存的数据也就越多。因此在典型使用场景中，**备份越频繁、相邻版本越接近，每次需要增量保存的内容越少，整体越省空间**；反之，跳着备份或间隔很久再备份，单次新增的体积就会更大。

以我自己的仓库为例：**37 个客户端版本，原始占用约 1.1 TB，备份后仅占 77.1 GB，空间节省率高达 93%**——几乎只花原来十分之一的磁盘空间，就能把所有历史版本都留下来，随时一键还原。

![LeagueBackupper 主界面（简体中文）](screenshot-zh.png)

Copyright © 2026 MajorPunk · JerryLiew，基于 [GPL-3.0-only](LICENSE) 授权，不提供任何担保。第三方组件保留各自许可。

## 工作原理

LeagueBackupper 只保存各客户端版本之间的**差异**，而不是为每个版本重复保存每一份相同的文件。需要某个特定版本时，它会从已存储的数据中完整重建出原始客户端。

## 命令行工具的使用

### 备份游戏客户端

```bash
LeagueBackupper.Commandline.exe backup -g <game_root_folder_path> -r <repo_path>
```

- `<game_root_folder_path>`：要备份的游戏客户端根目录。
- `<repo_path>`：存放备份数据的仓库目录。

### 从仓库还原游戏客户端

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> -o <output>
```

- `<repo_path>`：备份仓库目录。
- `<patch_version>`：要还原的游戏版本号。
- `<output>`：还原出的客户端文件将放到此目录（即游戏根目录）。

### 校验已备份的客户端

```bash
LeagueBackupper.Commandline.exe extract -r <repo_path> -v <patch_version> --validate-only
```

与 `extract` 相同，但不写出任何文件，只验证所有已备份的客户端文件是否完整、正确。

## 依赖库

- [LeagueToolkit](https://github.com/LeagueToolkit/LeagueToolkit) — 用于解析和编辑英雄联盟资源的库，此处用于解析游戏客户端中的 WAD 文件。

## 已知问题

- 还原启动时会读取全仓库索引；增量备份也会读取历史块清单用于校验与归属判断。耗时与内存随仓库规模增长。缓存预算不限制进程总内存。200–300 GiB、上百版本的大规模增长性能尚未验证。

## ⚠️ 注意

尽管本工具已在多个游戏版本上测试，Riot Games 仍可能在未来更新中引入变化，导致备份失败。

**备份客户端后，请先不要删除原始文件。** 先运行 `extract --validate-only`（或手动测试还原出的客户端）确认无误后再移除原文件。

> **⚠️ 兼容性警告**：本软件的仓库格式**不兼容 1.0 仓库**，无法直接读取旧仓库。命令行提供了 `convert-repository` 转换工具，可将 1.0 仓库转换为新格式。

## 开发者与 AI 编码助手

**在本仓库工作前，请先阅读 [AGENTS.md](AGENTS.md)，再阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。** 这两份文档定义了仓库安全、兼容性、性能验收与回退、测试以及 RC/正式发布规则，是持续的交接说明，请勿依赖上一次对话的上下文。
