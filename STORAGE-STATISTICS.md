# 去重存储统计

2.0 Pack 目前不对块额外编码压缩，空间收益来自内容去重。`info.json.StorageStatistics` 保存可重建的小型汇总，不保存逐文件/逐块明细，也不用于决定读取、删除或数据完整性。没有该字段的已有 2.0 仓库仍可使用。

## 仓库口径

- `OriginalBytes` / `FileCount`：所有版本文件清单的字节数/文件数之和，相同文件在不同版本或路径中重复计入。
- `UniqueChunkCount` / `UniquePayloadBytes`：整个仓库实际保存的独立块数量/原始负载字节数。
- `PackCount` / `PackFileBytes`：当前 `.lbp` 容器数量/文件长度之和，包含 Pack 索引、文件头尾。
- `ContainerOverheadBytes`：Pack 文件总长度减独立负载字节数。
- `StorageRatio`：PackFileBytes / OriginalBytes，越低越省空间；`SpaceSavingRatio` = 1 − StorageRatio。JSON 用 0–1 数值，命令行按百分比显示。极小仓库可能比例大于 100%、节省为负；原始字节为 0 时比例为 null，不伪造为 0% 或 100%。
- `SchemaVersion` / `CalculatedUtc`：统计口径版本及计算时间。不是仓库创建时间，也不是最近一次完整负载校验时间。

**实际存储口径仅为 Pack 文件长度**，不含 info/清单 JSON、分析报告、日志、临时文件、文件系统簇分配、稀疏/压缩文件属性及独立备份。不是“整个目录占用空间”。

## 每个版本

`Versions` 按 info.json 原导入顺序计算，而不是版本号大小；重排后不按 Pack 文件名猜测归属。

- `FileCount` / `OriginalBytes`：该版本原始文件数/字节数。
- `ChunkReferences`：重建全部文件所需的块引用次数，重复块和空块也计次数。
- `NewChunkCount` / `NewPayloadBytes`：首次引入仓库的独立块数量/字节数，一个新块即使本版引用多次也只计一次。
- `HistoricalReusedReferences` / `HistoricalReusedBytes`：引用先前导入版本已经引入的块的次数/字节数，按使用次数累计。
- `WithinVersionReusedReferences` / `WithinVersionReusedBytes`：本次首次引入的块，在本版本后续重复使用的次数/字节数。
- `ReusedReferences` / `ReusedBytes`：上述两种复用之和。
- `IncrementalPayloadRatio`：NewPayloadBytes / OriginalBytes，不含容器开销。

恒等式：**原始字节 = 新增负载字节 + 历史复用字节 + 本版内部复用字节**。空块有数量但没有字节贡献。首次引入的归属取决于导入顺序，不是版权/资源的原始来源，也不是“删掉此版本可释放的空间”。每版本不记录物理占用：重排后多个版本混合在同一容器中，强行分摊没有唯一合理答案。

## 更新与已有仓库

成功备份、1.x 转换和 2.0 迁移/重排产生新目标时记录统计。普通备份复用既有索引和历史清单校验，并对当前块增加整数计数，不额外读取负载、不额外维护块集合；没有依赖可选性能统计，因此 `--no-stats` 也照常记录空间汇总。

已有仓库可显式运行只读分析，不自动改写 info.json：

```text
LeagueBackupper.CommandLine.exe repository-stats --repository <Pack仓库>
LeagueBackupper.CommandLine.exe repository-stats --repository <Pack仓库> --output <仓库外不存在的JSON文件>
```

该命令读 Pack 索引和全部历史清单，不读负载、不重新 hash 客户端，不代表完整性验证。成本为 O(全部历史文件/块引用 + 仓库独立块)，内存为仓库索引、块归属及单版本清单；不是瞬时或恒定内存操作。拒绝缺块/长度冲突/孤立块等状态，不能用来修复仓库。运行期间不要备份/修改源；源现有文件只读共享锁和前后快照用于检查普通变化。

统计是可重建快照，手工改文件或旧版程序备份后可能过期；请用命令重新计算。新备份会重新计算历史统计，不盲信缓存。导出只允许仓库外新文件，不覆盖已有报告，也不写源仓库。

## 暂不增加

删除某版本能回收多少空间、任意两个版本的差异矩阵、完整逐块引用数据库不属于低成本汇总，暂不实现。备份耗时、CPU、内存、GC、设备和详细 I/O 沿用可选性能报告，不塞入仓库 info，不将导入时间伪造为转换时间。