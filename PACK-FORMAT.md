# Pack v1（实验性，只读仓库）

**主分支默认不启用 Pack。** 普通 backup/extract 继续使用 ZIP 与现有批量缓存优化。对 Pack 仓库执行 extract 或 validate-only，必须显式加 `--experimental-pack`；Core 调用者必须传 `enableExperimentalPack: true`，否则拒绝，不自动切换后端。对 ZIP 传该标志也会报错。`migrate-pack` / `benchmark-pack` 是显式的研究命令，不会被普通命令自动调用。

## 安全边界

ZIP 兼容读取与原备份功能保留。Pack v1 目前只实现 ZIP → 新 Pack 仓库迁移、extract、validate-only；**拒绝 backup 追加 Pack 仓库**，不冒险将旧写入流程用于新格式。原 ZIP 仓库不得删除，至少完成迁移和目标版本还原校验后仍建议保留独立备份。

迁移命令：`migrate-pack --source <旧仓库> --destination <不存在的新目录>`，支持 `--stats-file`。源只以 `FileAccess.Read` 打开，保持已有源文件的 `FileShare.Read` 句柄直到结束，阻止普通进程同时修改/删除；不要求更改源权限。拒绝同路径、父子嵌套、已有目标、源或父路径中的重解析点，以及源树中的重解析点。源数据不做原地修改、移动或删除。使用独立 `.incomplete-<guid>` 暂存目录，异常时保留诊断残留，不自动清理；只有全部检查通过才将暂存目录改名到目标。该发布不是断电事务保证，不能替代独立备份。

每个 ZIP 迁移到一个 Pack：复制并解压 Entry、按块 MD5 验证来源字节，完成后 Flush(true)，重新打开并逐块验证目标 MD5。检查所有 info.json 中列出的版本，其清单和块定义长度、引用是否完整。复制 JSON，记录源文件长度/修改时间及 JSON SHA-256，发布前再次比对；新增/删除/更改文件会中止发布。`source-audit.json` 保存该快照（ZIP 不额外计算整文件 SHA-256；Entry 负载已逐一检查）。迁移不等于逐版本验证重建文件 MD5；完整重建校验仍需另跑。

## 二进制格式（小端序，无压缩/无加密）

- 16 字节文件头：8 字节 ASCII `LBPACK01`，Int32 格式版本 1，Int32 保留 0。
- 从偏移 16 开始连续存储 Chunk 原始字节，可含零长度块；不为每块添加头部。
- 数据末尾是固定 32 字节索引记录：16 字节二进制 MD5、Int64 数据偏移、Int64 数据长度。按数据写入顺序排列，要求块哈希唯一、数据连续、无重叠、完全覆盖负载区。
- 64 字节尾部：8 字节 `LBPEND01`，Int64 索引偏移，Int64 条目数，32 字节索引 SHA-256，Int64 完成版本 1。
- 加载检查标记、版本、边界、索引 SHA-256；负载按需读取，普通 extract 不逐块自动 hash，`validate-only` 计算完整输出文件 MD5，迁移时已完整检查每块。
- `pack-format.json` 是仓库级标记，当前版本 1。每个 Pack 自含索引，不依赖外置数据库；没有提交标记的暂存仓库不得用于正式恢复。

## 读取与测试

第二版读取器：索引按 1 MiB 分段加载并保持同样的完整 SHA-256 校验；Pack 合并间隙通过 `--pack-gap-kib` 设置（0–4096，候选默认 256 KiB），区间最大 8 MiB，累计间隙上限为单间隙上限的 8 倍且不超过 4 MiB。不更改已有 Pack 文件或 ZIP 仓库。该默认值是待实测候选，不代表已证明更快。

`benchmark-pack --zip-repo <ZIP根目录> --pack-repo <Pack根目录> --version <版本> --reports <新报告目录>` 对 Global/UI 两个 WAD 做只读、完整文件 MD5 校验的局部对照：ZIP 与 Pack 16/64/256/1024 KiB 间隙策略，第二轮倒序运行。缓存预算统一 2 GiB，结果写入 reports/results.json，冷热缓存和操作顺序未完全控制，因此只用于筛选策略，不替代 8 GiB 完整还原基准。

按仓库标记检查格式，且仅在显式启用实验选项时允许 Pack。保留 `--cache-gib 2/4/8`（默认 4），0 直接流式。批内按 Pack 路径、**精确偏移**排序。合并区间上限 8 MiB（首版单间隙 16 KiB、累计 64 KiB，第二版按上述参数）；超大块分段读取。原文件顺序、细粒度去重语义不变。`pack.file.read` 记录下层流请求而不是物理盘流量，`pack.bulkRead` 是预取内嵌计时，`pack.mergedRanges/mergedChunks/gapBytes` 记录合并效果。传输缓冲区额外 8 MiB，元数据和 GC 不计入 payload 预算。ZIP 读窗口不用于 Pack。

运行前检查磁盘空间；旧仓库约 75.7 GiB，完整转换另需相近空间。必须在新目录测试，不能将 output 或 stats 放进源仓库。测试报告应记录存储格式、预算、版本、盘符和实际路径。迁移同一机械盘会读写竞争，迁移耗时不作为恢复性能对比。