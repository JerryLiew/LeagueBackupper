# LeagueBackupper 2.0.0 — Windows 桌面版与 Pack 增量备份

## 下载与运行

Windows x64，需要 **.NET 11 Runtime x64**。下载一个 ZIP，完整解压后运行，不要把两个包混在同一目录。

- **桌面版（推荐）**：下载 `LeagueBackupper.UI-` 开头的包，启动 `LeagueBackupper.UI.exe`。支持简体中文和英语、多仓库切换、版本记录、任务进度及安全终止。默认启动时检查 GitHub 正式版，可在「关于与许可」关闭，不会自动安装。
- **命令行版**：下载 `LeagueBackupper-` 开头的包，使用 `LeagueBackupper.CommandLine.exe --help` 查看命令。适用于脚本与批处理。
- 对照同名 `.zip.sha256` 校验文件。PowerShell 示例：`Get-FileHash -Algorithm SHA256 .\LeagueBackupper.UI-2.0.0-win-x64-framework-dependent.zip`。

**从 1.x 升级请先保留原仓库。** 在桌面版添加旧仓库，开启专家模式执行转换；或运行以下命令，目标必须是全新且不与源嵌套的目录：

```powershell
.\LeagueBackupper.CommandLine.exe convert-repository --source 'D:\LeagueBackup-v1' --destination 'E:\LeagueBackup-v2'
```

## 核心变化

- 新增低成本仓库/版本去重存储汇总，记录在 info.json；只读 `repository-stats` 支持已有仓库导出。区分新增独立负载、历史复用和版内复用，不读取负载、不增加逐文件明细；详见 `STORAGE-STATISTICS.md`。

- Pack 成为正式备份、还原、完整文件校验的默认且唯一普通后端，无需实验开关。
- 新增 Pack 首次/增量备份：历史索引去重、新增块写入独立新 Pack、记录导入顺序和跨版本依赖，不覆盖历史 Pack。
- 布局分析、重排、一键优化转为正式独立功能，支持 Pack 输入、输出新 Pack，输出可继续备份；保留显式 ZIP 输入和迁移/对照能力。
- 保留按需流、来源有序批量预取、批内去重、缓存预算与性能统计；WAD 拆块和原始字节重建语义不变。
- Pack 写入逐块核对长度和 MD5，完整收尾后发布 `.lbp`；失败释放句柄，暂存输出不作为正式容器扫描。仓库锁阻止同仓库正常并发备份。

## 不兼容变更与升级

- 仓库元数据格式为 `2.0.0.0`，普通入口不直接兼容 1.x。新增 `convert-repository`：只读 1.x ZIP 源 → 新 2.0 Pack；`--optimize` 可直接重排转换，不生成中间 Pack。保留导入顺序、生成依赖，逐块及全版本完整文件验证后才发布。详见 `REPOSITORY-CONVERSION.md`。
- ZIP 相关实现及回归保留，但普通 backup/extract 拒绝 ZIP，不自动迁移。`migrate-pack` 不负责 1.x 元数据升级。
- CLI 删除 `--experimental-pack` 和 `--no-read-cache`；Core 默认还原 Builder 删除对应实验/ZIP 开关。
- 优化计划新表头采用 SourceContainer / SourceOffset，物化仍可读取旧 SourceZip 表头。

## 安全和资源限制

- 不删除原客户端或原仓库；先完成 `extract --validate-only`，并保留独立备份。
- 数据缓存默认 4 GiB，不是进程内存上限；全仓库索引、历史清单与运行时额外占用。
- 单次导入建立一个 Pack，超大导入目前不自动分卷。
- 备份不是完整事务。中断可能留下未登记 Pack/JSON；拒绝覆盖已有 Pack、同版本元数据及无法确定归属的块，需人工检查恢复。
- 正式定位不等于已完成数百 GiB/上百版本容量或性能验收，不把 1.4.0 的 ZIP 测速当成 Pack 实测。

## License

LeagueBackupper © 2026 MajorPunk · JerryLiew，GPL-3.0-only。见 `LICENSE` 和 `THIRD-PARTY-NOTICES.md`。