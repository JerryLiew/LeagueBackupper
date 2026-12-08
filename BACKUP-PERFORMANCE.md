# ZIP 备份性能优化

备份格式、块哈希与拆分边界保持不变：

- ZIP 写入缓冲区整次备份复用一个 1 MiB 数组。
- WAD 使用可增长、跨块复用的数组，只处理有效长度；不把旧尾部写入新块。最大块缓冲仍可能较大。
- 全文件 MD5 流及时释放。
- 先计算输入完整 MD5；历史文件内容哈希匹配时，验证长度、连续偏移和每个引用块存在后复制完整拆块定义到新版本，跳过第二次打开/读取和 WAD 解析。历史匹配记录按 JSON 数组流式扫描，只保留本次需要的定义。
- `--no-file-reuse` 关闭历史文件复用，便于隔离缓冲区优化；完整文件哈希始终计算，不凭时间/名称推断未变。
- 历史块“存在”与原备份去重语义相同，按哈希索引判断，不自动完整复核已有数据负载。备份后仍应 validate-only。损坏历史 JSON 会使备份失败而不是静默引用。
- backup 遇到异常现在返回退出码 1（此前错误返回 0 已修正）。

新增阶段/计数：backup.historyLookupInit、backup.reuseFileDefinition、history.manifestsScanned、matchingFileHashes、rejectedDefinitions、reusedFiles、reusedFileBytes、reusedChunkReferences。复用的块单独计入 history.reusedChunkReferences，不再执行原来的块哈希统计，因此 chunks.references 并非整个版本总引用量；比较新增 ZIP Entry 集合/字节和完整清单，不只比较该计数。

allocation.zipWriteBufferBytes 和 explicitChunkArrayBytes 现在是实际新分配数组累计字节，复用不重复计数。PerformanceStatistics 自身和历史 JSON 解析也有分配，不能把显式计数当作全部 GC 分配。

## 当前实验

源客户端：E:\temp\lol_test\layout_materialization_test\client，版本 16.22.836.1077。仅修改 H:\lol\repo - 副本，原 H:\lol\repo 不动。依赖检查确认保留版本不引用最后两次导入 ZIP 的块后，将两版本 data/patches/chunksinfo 移出仓库（非删除），info.json 留下原件；三轮从同一状态开始：旧版基线、缓冲复用但 --no-file-reuse、完整优化。每轮完整文件校验，再比新增块集合与长度以及 JSON SHA-256；最后还原副本原状态。系统缓存冷热和后台负载未控制，单次耗时不等于统计上可靠的倍数。

报告和独立程序：E:\temp\lol_test\backup_performance_test；版本原件：H:\lol\backup_benchmark_original_versions；三轮新增结果：H:\lol\backup_benchmark_run_results。异常时不自动删除或覆盖任何现存数据，保留状态与回退文件供检查。

## 第二轮：可重建的历史文件位置索引

默认历史查询现在使用 `.cache/history-files-v1.json`，该文件不属于备份权威数据，可删除重建（放在仓库根的独立缓存子目录，不会被 data/chunksinfo 扫描器误读）。索引保存完整文件哈希 → 历史 JSON 文件名、UTF-8 对象偏移和字节长度，不复制全部块清单。

每次初始化以只读共享句柄锁住历史清单，计算所有清单 SHA-256；缓存负载也有 SHA-256。内容变化、删除、缓存损坏会完整重建；仅新增历史清单时增量索引新增文件。匹配项只读取对应对象并核对 FileHash；后续仍校验连续块偏移、总长度及引用块存在。文件 JSON 的大括号/字符串不能靠文本查找定位，构建使用 Utf8JsonReader 解析整个数组（忽略非目标字段但检查 JSON 语法），支持 UTF-8 BOM。索引不是抵御恶意篡改的签名，也不代替已有数据块完整性检查。

`--no-history-index` 回退旧全量 JSON 反序列化扫描；`--no-file-reuse` 禁用整个文件复用。首次构建成本计入备份；后续仍需读历史 JSON 字节做 SHA-256，并不是零 I/O。缓存写入失败不影响本次已构建内存索引，报告 history.indexWriteFailures；其他异常不会悄悄当作备份成功。计数包含 history.indexHits/Misses/IncrementalUpdates/BuiltManifests/ValidatedManifestBytes/DefinitionBytes，阶段为 backup.historyIndexSourceValidation/Build/ReadDefinitions。

实验脚本：E:\temp\lol_test\backup_history_index_test\run-test.py。使用相同副本准备状态运行 scan、index-cold、index-warm，每轮完整文件校验，比较旧基线新增 Entry 集合及 JSON SHA-256，最终移回原件恢复副本；原件/生成数据留在 H:\lol\backup_history_index_results，根缓存保留供后续失效重建。准备阶段用 Python 读取引用清单，不计入备份计时。

## 第三轮：WAD 完整/块哈希合并准备

默认在第一遍顺序读取 WAD 时，同时更新完整 MD5 和各原始分段 MD5，仅保留有序块描述与来源种类（不是整文件数据）。历史整文件复用仍在完整哈希已知后执行；未复用的文件直接使用准备好的块哈希判断存在性，第二阶段只回读新增块，回读后再次核对新增块 MD5 再写 ZIP，避免在源变化时把错误字节写到旧哈希名下。长度和修改时间也检查，但不是原子客户端快照：备份期间仍应保持源目录静止。

`--no-combined-hash` 回退此前两遍路径。普通文件暂不变。新增 backup.combinedHash、backup.newChunkVerifyHash、prepared.files/fileBytes/chunkDescriptors。原 backup.fullFileHash 阶段现在包含合并块哈希的时间，因此不能只比较阶段标签认定提速；应比较总耗时、所有源流读取量、内存和最终完整文件校验。完整文件和块仍各自计算 MD5，并没有减少两种哈希的数学工作；主要是合并读取/缓存局部性以及不再回读已存在块。首次备份或新增比例高时可能收益小甚至退化。

每个 WAD 准备使用 1 MiB 流式缓冲，描述符随全版本暂存，第二阶段处理后释放该文件引用；元数据内存可能增加。复用的未变 WAD 也在准备阶段解析块并计算块哈希，属于保留安全内容哈希和单遍准备之间的取舍，需要通过实测评价。

实验目录 E:\temp\lol_test\backup_combined_hash_test，结果与回退原件在 H:\lol\backup_combined_hash_results；two-pass / combined / combined-repeat 三轮使用相同源和副本初始状态，均完整校验并与最早基线的新增块集合、清单 SHA-256 比对，成功后恢复副本。不控制缓存冷热，重复合并轮也不是严格随机化实验。