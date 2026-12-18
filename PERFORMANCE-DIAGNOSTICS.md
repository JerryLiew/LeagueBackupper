# 性能诊断（只统计，不改变备份格式或 I/O 策略）

## 2.0 Pack 正式路径

普通 backup/extract/validate 已切换 Pack。`--cache-gib` 默认 4，0–64，0 为 Pack 直接流式；不再提供 ZIP 的 `--no-read-cache` 或 Pack 实验门禁。缓存预算之外仍有全仓库索引、清单、排序对象、8 MiB 传输缓冲及 GC。

Pack 按容器路径/精确偏移预取；`pack.file.read` / `pack.write` 记录底层流读写，`pack.bulkRead` / `pack.mergedRanges` / `pack.mergedChunks` / `pack.gapBytes` 记录批读取。备份有 `backup.scanExistingPackDirectories`、`backup.packEntryWrite`、`backup.packFinalize` 计时和 `repository.packFilesScanned`、`pack.entriesCreated` 计数。新增块写入再次核对 MD5，不把这部分校验耗时隐藏成免费操作。历史块归属校验读取历史 JSON，有随版本数增长的启动成本。

**下方 ZIP 优化轮次及 ZIP 专用参数是历史实现记录，不代表当前普通 CLI 行为；旧代码保留用于维护和显式对照。** 通用统计解释仍适用，历史 ZIP 性能不等于 Pack 性能。

## 第四轮优化：GiB 级分批预取

`extract --cache-gib 2` / `--cache-gib 4` / `--cache-gib 8` 设置数据缓存预算，默认 4 GiB，接受 0–64 的整数，0 关闭批量缓存，回到自适应窗口路径。`--no-read-cache` 只关闭 ZIP 小窗口；若需要无批次无窗口的惰性读取基线，请同时传 `--cache-gib 0 --no-read-cache`。预算不是整个进程内存上限：清单、字典、排序临时对象、ZIP 元数据、8 MiB 读窗口及 GC 均额外占用。不会按可用内存自动降低配置，请预留足够内存。

按全版本文件顺序规划有限批次（可跨文件、可在文件中间分批），同批哈希去重，按 ZIP 路径和 ZIP 中央目录 Entry 序号分组排序读取。缓存使用复用的 4 MiB 分段数组，实际数组容量不超过配置字节数，输出仍按原文件/块顺序。超过预算的单个块直接流式处理。原 ZIP 和拆块格式不变，使用框架解压路径，支持已有未压缩/压缩 Entry。ZIP Provider 在完成或异常时释放。

**来源顺序不是通用的物理偏移索引**：本项目以追加 Entry 的方式创建 ZIP，其中央目录序号可作为写入顺序的代理；外部重排过中央目录的 ZIP 不保证物理顺序，但不影响字节正确性。本轮不自写 ZIP/ZIP64 解析器。为来源有序读取启用固定 256 KiB 小窗口，缓存预算 8 MiB；`--no-read-cache` 可用于分离批调度和小窗口影响。

`batch.count/uniqueChunks/prefetchedBytes/cacheReferences/oversizedStreamingChunks` 分别统计批次数、每批唯一块累计数、预取字节、内存输出引用次数、超预算流式块数。`batch.allocatedPayloadBytes` 为本次缓存数组累计分配，数组在批间复用，不超过预算。`batch.payloadSizes` 记录各批实际有效字节。`extract.batchPrefetch` 是输出阶段内的嵌套计时，不能与输出时间相加。跨文件预取会使某文件的读量/耗时包含后续文件工作，请主要比较整次总量。异常时缓存释放，但已写出的部分客户端不自动删除。

## 第三轮优化：自适应预读

固定 256 KiB 窗口完整测试耗时 1690.81 秒，下层数据 ZIP 读取 157369365544 字节（约 4.36 倍输出），因此改为默认从 8 KiB 开始。随机跳转后的缓存缺失恢复 8 KiB；仅在上个窗口内没有向后读取、消费字节至少为窗口的 75%，且下一次读取紧接窗口末尾时，将预读长度翻倍，最大 256 KiB。请求长度达到当次预读长度时直接读取，不额外预读。仍按最大窗口为每个活跃 ZIP 预留数组，所有窗口数组总预算保持 8 MiB；有效填充长度可小于数组容量。

新增 `cache.randomFills` / `cache.sequentialFills` 和 `cache.fillReadSizes` / `cache.bypassReadSizes`，并在 Context 记录 `adaptive-windowed` 及初始窗口字节数。`--no-read-cache` 仍回退至惰性单块无窗口路径。以下“第二轮”一节描述固定窗口实验；第三轮只有实际预读长度和大请求直读阈值调整，统计层级定义保持不变。

## 第二轮优化：可寻址 ZIP 读取窗口

extract/validate 默认启用 256 KiB 读取窗口，由每次操作的所有数据 ZIP Provider 共享最多 8 MiB 数据缓冲预算，LRU 回收；单线程使用。缓存内 Seek 不访问下层文件，足够大的读取绕过预读。索引扫描不使用窗口。使用 `--no-read-cache` 回退到上一轮的惰性单块读取路径，不影响统计开关。

- `zip.logical.read`：ZIP API 对窗口发出的请求，可与旧版 `zip.read` 比较逻辑请求量。
- `zip.file.read`：窗口实际下发给 FileStream 的读取，包含预读；**仍不是物理磁盘读取量**。
- 汇总的 `ObservedStreamReadBytes` 和每文件 `StreamReadBytes` 只累计下层，不重复加上 `zip.logical.read`。
- `cache.fills/prefetchedBytes`：窗口填充次数/字节；`cache.hitReads/servedBytes`：经窗口满足的次数/字节（包含触发填充后立即返回的那次，不能直接作为传统命中率）；`cache.missReads`：未命中窗口的处理次数。
- `cache.bypassReads/bypassBytes`：大请求直读；`cache.inWindowSeeks`：缓存内定位；`cache.evictions`：窗口所有者切换；`cache.allocatedWindowBytes`：累计窗口数组分配，不是进程内存峰值。
- 缓存命中率需结合 fills、底层调用数、预读字节和逻辑有效字节解释，不能把 servedBytes/prefetchedBytes 当作唯一命中率。总耗时、下层字节放大、文件 MD5 是本轮验收重点。
- Read 计时嵌套：逻辑层耗时包含缓存和下层耗时，不可两层相加。已有 ZIP 元数据缓存占用不在 8 MiB 窗口数据预算内。预读可能放大字节量，256 KiB 只是首轮实验参数。

## 运行

建议使用 Release 编译，在自己的客户端和仓库上运行原来的命令即可。统计默认开启。

```powershell
dotnet build 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\LeagueBackupper.CommandLine.csproj' -c Release
& 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\bin\Release\net11.0\LeagueBackupper.CommandLine.exe' backup -g 'D:\Game' -r 'E:\Repository' --stats-file 'E:\Reports\backup.json'
& 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\bin\Release\net11.0\LeagueBackupper.CommandLine.exe' extract -r 'E:\Repository' -v '你的完整版本号' -o 'D:\Extracted' --stats-file 'E:\Reports\extract.json'
& 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\bin\Release\net11.0\LeagueBackupper.CommandLine.exe' extract -r 'E:\Repository' -v '你的完整版本号' --validate-only --stats-file 'E:\Reports\validate.json'
```

路径、版本号按实际情况替换。默认报告在**运行工作目录**的 `logs/stats_<operation>_<UTC时间>_<pid>.json`。`--no-stats` 完全关闭收集，用作开销对照。自定义报告路径重复使用会覆盖，请给每次运行独立文件名。报告可能包含本机绝对路径、错误堆栈，分享前注意隐私。

## 报告内容

- `Context`：操作、路径、版本、Debug/Release；另含运行时、OS、PID、CPU 核数、UTC 起止时间。
- `Timings`：阶段调用次数、累计/最大耗时（毫秒）。包括枚举、全文件哈希、仓库 ZIP 索引扫描、WAD 解析、块哈希、查重、写 Entry、ZIP 收尾、加载清单、打开块流和输出/校验。**包含嵌套耗时，不能相加作为总时间。**
- `Distributions`：数量、总字节、最小/最大/平均大小；分桶为 0、1–256 B、257 B–1 KiB、1–4 KiB、4–16 KiB、16–64 KiB、64–256 KiB、256 KiB–1 MiB、1–4 MiB、>4 MiB（边界详见 JSON）。新块/复用块、各来源及其新/复用分别统计。
- `Counters`：输入/完成文件字节数、资源描述符去重、块引用与新增/复用字节数、查重次数、Entry 数、缓存命中、请求和实际 ZIP 读取切换次数、活动/峰值 Entry 流数、明确分配的 Chunk 数组与每块 1 MiB 写入缓冲区字节数。
- `Streams`：按类别和路径聚合。记录打开/释放次数，读写调用/字节/耗时/大小分布，EOF 次数，Seek 和 Position 赋值次数、距离，非连续/向后读取次数和间隔字节数。`zip.scan.*` 为索引扫描，`zip.read` 为还原 Provider（也包含该 Provider 自身的 ZIP 目录加载），`zip.write` 包括 ZIP 头、数据、目录和收尾。
- `Files`：每文件阶段耗时、进程分配增量、被观测的流读写量、块数量。备份的 `hash:` 和 `backup:` 分开记录。
- `Samples`：约每 5 秒由活动触发采样，另有起止采样；记录 CPU 秒数、累计分配、托管堆、工作集、私有内存、各代 GC、被观测流累计字节、Windows 进程 I/O 增量。周期样本最多 10000 个，长时间无被观测 I/O 的阶段不保证 5 秒采样。速率需用相邻样本的字节差除以**实际时间差**。

`extract.chunksPerFile` 复用分布结构，其数值单位为块数量，不是字节。仓库扫描中备份按 Entry 原始长度统计，extract 的 `repository.entries.compressedBytes` 按压缩长度统计（兼容已有 Provider 的描述符定义）。

## 解释边界

1. 流字节数是 API 实际返回/写入的数据量，**不是物理磁盘读写量**；FileStream 缓冲与 Windows 文件缓存均在其下层。
2. Windows 进程 I/O 是 `GetProcessIoCounters` 的累计增量，也会包含日志等其他进程 I/O，**不能称为 HDD 实际吞吐量**。非 Windows 时为 null。
3. Seek、偏移距离与跨 ZIP 切换只描述逻辑访问，不等于磁头动作次数。
4. WAD 解析器要求原始 FileStream，因此不包裹传入解析器的流；解析耗时单独统计，解析读取不计入 `source.processing`。完整文件哈希读取计入 `source.hash`。
5. GC/分配统计包含诊断自身成本。每次 Read/Write、哈希和查重均计时会增加开销，特别是微小块；用 `--no-stats` 在独立相同输入上对照，不把仪表化运行当作最终优化基准。
6. 不保存逐块轨迹或额外全量哈希集合；仅聚合并保留每文件数据。正常完成或捕获异常后写一次 JSON，无逐块诊断日志；强杀/断电可能没有报告。报告自身序列化/写入不计入最终样本。
7. 第一轮优化后，extract 使用 `SequentialChunkStream` 按需打开一个非空块，读完立即释放；不再提前打开全部 Entry。因此 Entry 打开耗时转移到 `extract.processOutput` 内，不能只比较 `resolveAndOpenChunks` 来认定提速。零长度块不打开 Entry。拆块、ZIP 格式、Provider 缓存生命周期不变。
8. 当前备份异常返回 1；仍应同时检查报告的 `Status` 和 `Error`，不要只看吞吐数字。

## 测试与反馈建议

- 先备份到一个**新的测试仓库**，再向同一个测试仓库备份另一个版本，以分别观察首次备份和增量去重。
- 对同一备份分别做 extract 和 validate-only。输出到新目录，不覆盖重要数据。
- 请保留三类 JSON，同时记录源/仓库/输出各在哪块**物理磁盘**、HDD/SSD/USB、RAM 大小，以及是否刚运行过相同操作（缓存冷热）。不同分区不一定是不同物理磁盘。
- 不要清系统缓存来制造冷读，也不要先删除原始客户端。性能测试完成后检查 validate-only 的结果。
- 若再次出现异常 MB/s，截图保留 Windows 工具页面、计数器名称、单位和时间，用采样时间戳关联。
- 可先算：完整文件哈希读量 / 输入字节、ZIP 读量 / 完成字节、块数 / 有效 MiB、分配字节 / 新块数；再看小块来源、ZIP 切换和阶段耗时。注意分母为 0 或失败时只作部分统计解释。