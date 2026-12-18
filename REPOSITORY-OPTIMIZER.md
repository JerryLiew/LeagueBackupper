# 一键仓库优化与阶段扩展

本功能在 2.0 中作为正式独立命令。普通 backup/extract 不会自动进入本流程，Pack 还原无需实验开关；既有 v1.4.0 发布包不包含后续合入的这些命令。

## 最简单的用法

```powershell
$exe = 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\bin\Release\net11.0\LeagueBackupper.CommandLine.exe'
& $exe optimize-repository --source 'H:\lol\repo - 副本' --destination 'H:\lol\repo_optimized_new'
```

必须选择不存在的新目标。默认工作目录是 `H:\lol\repo_optimized_new.optimization`，也必须是新目录。命令同步执行整个流程，不调用 AI、不自动联网、不原地修改/删除源、不覆盖已有目标。首次执行可能需要很长时间：分析全部版本、比较候选、生成与逐块复核，再**完整重建并校验 info.json 中全部版本的文件 MD5（不落盘客户端）**，全部通过才改名发布到目标。模拟评分不是实际提速保证，也不自动做冷热缓存性能基准。

输入支持本项目的 Pack 仓库和显式 ZIP 仓库，输出正式 Pack 仓库，可以继续 backup 追加；之后新增块不会自动重排历史布局。此 CLI 要求 2.0 元数据；1.x 请用 `convert-repository --optimize` 直接转换重排，见 `REPOSITORY-CONVERSION.md`。普通 backup/extract 不会自动运行优化，也不再打开 ZIP 后端。

## 阶段与产物

| 阶段 | 操作 | 产物 |
|---|---|---|
| analyze | 读取引用、生成候选并模拟不同内存预算 | analysis/summary.json、metrics.json、*.tsv、input-audit.json |
| select | 固定规则评分或接收外部选择 | selection.json，含全部候选分数、退化限制结果和选中计划 SHA-256 |
| materialize | 按计划生成独立候选，写时块 MD5 + 复读校验 | workspace/candidate-repository，尚未发布最终目标 |
| verify | 所有版本完整文件哈希校验 | validation/*.result.json、可选 *.stats.json、verification.json |
| publish | 再检查源与候选身份，目录改名发布 | 用户目标目录，state.json 标为 success |

settings.json 保存生效配置；state.json 保存状态和阶段边界、源快照、所选计划与候选身份；analysis-artifacts.json 固定分析产物哈希。状态/产物由临时文件写入后替换，降低中断破坏报告的风险，不是断电事务或安全签名系统。

## 人工或其他 AI 介入

1. 运行到分析阶段暂停：

```powershell
& $exe optimize-repository --source 'H:\lol\repo - 副本' --destination 'H:\lol\repo_optimized_new' --stop-after analyze
```

2. 阅读 workspace/analysis 中的指标和计划。候选 ID 默认为 historical-repacked、first-use、version-affinity、batch-affinity-4g。可以显式指定：

```powershell
& $exe optimize-repository --source 'H:\lol\repo - 副本' --destination 'H:\lol\repo_optimized_new' --resume --candidate batch-affinity-4g --stop-after select
```

也可以让人/AI 写一个选择文件，最小格式如下，SHA-256 对应选中 TSV 的完整文件哈希（不是示例字符串）：

```json
{
  "Candidate": "batch-affinity-4g",
  "PlanSha256": "由 Get-FileHash -Algorithm SHA256 计算的64位十六进制字符串",
  "Reason": "选择原因",
  "Scores": []
}
```

从 analyze 暂停状态执行 `--resume --decision-file 'E:\Reports\decision.json'`。外部决定只能从本次分析产生的候选中选择，不允许文件路径逃逸或悄悄替换计划。`--candidate` 和 `--decision-file` 互斥，都属于显式人工审批，**绕过自动评分阈值但不绕过块/文件验证**。不执行选择文件中的任何脚本，不内建联网/AI。

3. `--stop-after select/materialize/verify` 可在相应阶段暂停。继续执行只加 `--resume`，无需重复选择参数。选择一旦完成即锁定；要修改配置、算法、计划或已完成选择，请用新工作目录和新目标，不能编辑 state.json 欺骗流程。

`--resume` 是阶段边界恢复，不是容器中途断点续传。验证失败可修复环境后重新 verify；分析或物化中断若已有未提交目录，会保留现场并拒绝盲目覆盖，请在新工作目录重跑。暂停期间不能向源仓库追加版本：恢复会比较源清单、容器长度/时间及 JSON SHA-256，变化则拒绝。分析的 TSV/JSON 被改也拒绝恢复，外部辅助应写 decision.json，不要改分析文件。

## 可配置策略

`--config 'F:\WorkSpace\C#\LeagueBackupper\optimize-settings.example.json'` 加载严格 JSON 配置（未知字段报错）。配置包含：

- 候选生成器 ID 列表；模拟 2/4/8 GiB 或其他预算；batch-affinity 的目标预算；容器大小；模拟合并读取参数。
- 选择器 balanced / minimum-ranges，可用 `--selector minimum-ranges` 替换。
- 读取区间、读取量、容器访问的评分权重，版本和预算权重；单版本/预算的最大区间退化比及读取量退化比。
- 物化与验证数据缓存预算。物化预算必须至少容纳一个容器；进程实际内存还含索引、临时对象和 GC，不能把它当总内存上限。
- PerformanceStatistics 或 CLI `--no-stats` 关闭可选性能报告，必要的状态、决策、完整性校验结果不能关闭。

默认 balanced 对每个版本/预算计算相对历史模拟基线的归一化成本，按权重求平均（越低越好）；任何工作负载超过退化阈值即淘汰。并列按候选 ID 排序，确定性选择。没有候选通过时会停止，不会随便选一个；最低分也不等于真实性能最优。minimum-ranges 只按区间数评分，仍保留读取量退化限制。

第一次执行即保存配置哈希；恢复时默认读取已保存配置，改变配置需新任务。分析设置是模拟模型，未必等于实际 Pack reader 的全部约束；如调整模型参数应另行确认实际读取器行为，不能当作对读写实现的动态热替换。

## Core 扩展点（可信代码注入）

- `ILayoutCandidateGenerator`：生成块 ID 排列。实现注册到 `DefaultLayoutAnalysis(generators)`；输出必须包含全部 ID 恰好一次，否则分析器拒绝。
- `ILayoutSelectionStrategy`：从 `LayoutAnalysisResult` 选择计划，返回 `LayoutSelection`。在 `RepositoryOptimizer(selectors: ...)` 注册 ID 后可由设置选择。
- `IRepositoryLayoutAnalysis`：替换分析阶段；必须提供兼容的 workspace/analysis 目录与文件格式（由 DefaultLayoutAnalysis.Load 读取）。
- `IRepositoryLayoutMaterialization`：替换物化阶段，必须产生合法 Pack 仓库。默认阶段保留只读源和独立目标边界。
- `IRepositoryOptimizationValidation`：替换验证策略；默认完整验证全部版本。**替换为抽样策略会削弱安全保证，宿主必须明确负责**。
- `IOptimizationStageObserver`：每阶段前后审计或审批，抛异常可以阻止下一步。也可由宿主实现 AI 服务调用；核心不绑定供应商/SDK。

最终 publish 的改名与禁止覆盖检查故意固定在编排器中，不提供任意脚本发布策略，以免策略替换绕过“完整验证后发布”的边界；如需人工审批，在 verify 后暂停或由阶段 observer 在 Publish 前阻止执行即可。

这些是普通依赖注入接口，不是自动加载 DLL 的插件系统，也不是沙箱。自定义阶段是可信宿主代码，必须遵守源只读、数据验证等约定。阶段文件协议适合外部工具/其他 AI，无需引入 AI 依赖。

## 安全与资源限制

源、目标、工作目录必须互不嵌套，拒绝重解析点；已有源文件在任务运行期间保持只读共享锁。workspace 必须和目标在同一卷，发布不悄悄退化为跨卷复制。候选生成前按负载、索引及 1 GiB 余量估算空间；磁盘空间仍可能被其他进程耗尽。并发任务不能共用 workspace。

候选身份记录 Pack 长度/时间及 JSON 哈希，不是全负载签名；普通修改会被发现，但无法防止恶意篡改后恢复时间戳。不要让其他进程修改 workspace 或候选。校验后的磁盘故障、断电、恶意输入不在“绝对安全”承诺内，源仓库与独立备份都应保留。不自动删除失败残留、不原地替换源仓库；发布后允许用户显式向新 Pack 仓库继续 backup。