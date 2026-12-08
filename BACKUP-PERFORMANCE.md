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