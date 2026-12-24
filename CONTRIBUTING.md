# 开发、性能实验与发布流程

**先读 `AGENTS.md`。** 本文给开发者和 AI 提供可复用工作流程。规则与代码冲突时，先核对并报告，不凭文档假定功能存在；不要自行绕过安全要求。

## 1. 开始工作

在实际 clone 根目录运行，路径以下以当前开发机为例：

```powershell
$root = 'F:\WorkSpace\C#\LeagueBackupper'
git.exe -C $root rev-parse --show-toplevel
git.exe -C $root status --short
git.exe -C $root branch -vv
git.exe -C $root log -5 --oneline
```

先阅读相关项目文件和调用链；不覆盖用户改动，不自动 pull/rebase/reset。远程分支可能已分叉，应查看实际状态并单独处理，不强推解决。

### 模块职责

| 项目 | 职责 |
|---|---|
| LeagueBackupper.CommandLine | 参数、日志、退出码、管线构造 |
| LeagueBackupper.Core | 文件清单、拆块去重、存储、还原与校验 |
| LeagueBackupper.Common | 公共工具 |
| LeagueBackupper.Utility | 客户端查找等辅助操作；部分操作会改目录 |
| LeagueBackupper.Tester | 外部 CLI 批量实验工具；运行前必须审查路径及配置 |
| Test | MSTest 回归与临时样本测试 |

`Pipeline/Builder` 构造后端，`ChunkDataProvider` / `ChunkDataStorager` 等隔离数据读写。2.0 默认 Pack，ZIP 代码保留但不作为普通后端；不要破坏旧实现的已验证优化。对格式、CLI、公开 Core API、内存默认值的修改都属于兼容性审查范围。Pack 追加按首次引用的导入版本确定块归属，不凭容器文件名猜测；备份共享状态为进程级，不并行运行不同仓库备份。

## 2. 构建与安全测试

当前环境：Windows、.NET 11 SDK；发布脚本还需要 Python 3.11+。仅依赖已有包/本地 DLL，版本以项目文件为准。

```powershell
dotnet build 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.sln' -c Release --nologo --tl:off
dotnet test 'F:\WorkSpace\C#\LeagueBackupper\Test\Test.csproj' -c Release --no-build --no-restore --filter 'FullyQualifiedName!~ClientUtilityTest' --nologo --tl:off
git.exe -C 'F:\WorkSpace\C#\LeagueBackupper' diff --check
```

`--no-restore` 只用于已完成还原且项目依赖未变化的场景。`ClientUtilityTest` 被排除是因为旧测试会重命名外部目录，不是为了隐藏失败；新增此类危险测试应先隔离/标记，不能悄悄放入默认回归。

变化应补自动测试，至少检查：正常还原、空文件/空块、重复块、短读取、损坏/截断失败、资源释放、失败退出码、默认后端及必要开关。发布前还要测试实际 publish 程序，不只测试开发目录 DLL。

1.x 升级只通过独立 `convert-repository`，支持可选 `--optimize` 直接从 ZIP 重排到 Pack，不生成中间 Pack。保留源 PatchVersions 顺序并生成依赖，逐块及全版本文件验证后才发布新目录；缺失顺序/残留/重复块不猜测修复。转换工作目录无自动恢复。详见 `REPOSITORY-CONVERSION.md`；build.py 冒烟需覆盖两种转换模式及源字节保持不变。

空间汇总定义见 `STORAGE-STATISTICS.md`。空间统计与可选性能诊断独立，`--no-stats` 不关闭 info.json 中的汇总；普通备份复用已有索引/历史清单扫描和当前块计数，禁止为统计额外读取负载或建立持久化逐块数据库。缓存汇总可缺失/过期，不能用于数据正确性或删除决策；已有仓库 repository-stats 只读导出。测试需校对空数据、重复文件、历史/版内复用、转换和重排后的口径一致性。

依赖告警必须披露和跟踪，不为了使日志干净而全局禁用审计。辅助项目有告警不等于 CLI 一定受影响，也不等于可以声称整个仓库审计无问题。升级依赖单独评估和测试，不在性能改动中顺手大规模升级。

## 3. 性能实验协议

### 开始前

- 明确假设、验收指标、退出条件和代码维护成本。
- 保存基线提交/独立程序；确认源客户端版本和内容、仓库初始状态及回退办法。
- 使用明确获授权的测试仓库；列出实际路径。首次/增量备份分开，ZIP/Pack/重排分开。
- 检查目标空间、可用物理与可提交内存、运行中的任务；数据缓存不是总进程内存。
- 若撤回某次备份，先验证保留版本是否依赖其块，完整保存相关 ZIP、两份清单和 info.json；移出扫描目录，不永久删除。

### 执行和验收

- 每轮恢复相同数据状态。新块已写入时直接跑第二轮，不能叫公平对照。
- 同条件重复；记录执行顺序和冷热缓存。未控制变量时称为单次实测，不宣传稳定倍数。
- 比较总耗时、CPU、分配/GC、峰值内存、读写量、定位和请求分布。
- 校验新增块哈希/长度集合、清单内容、最终文件长度和 MD5；仅确认新增块数量相同不够。
- API I/O 不是实际磁盘吞吐，逻辑 Seek 不是磁头移动；嵌套计时不可相加。
- 容量验证不能用小型 100 容器测试代替几百万块/数百 GiB 的真实性能验证。
- 收尾恢复测试副本，保留报告。异常中断检查残留和进程，不盲目重启或自动覆盖。

### 接受或回退

优先保留小而明显有效的改动。收益在波动内、回归其他场景、依赖昂贵扫描或维护成本过高时，回退实现及多余 API/开关。用 revert/后续提交保留历史，不修改实验数据来制造成功。

参考 `BACKUP-PERFORMANCE.md` 的已否决实验，以及 `PERFORMANCE-DIAGNOSTICS.md` 的统计口径。2.0 将分析/重排/一键优化列为正式独立命令，支持 Pack 输入，但旧发布标签可能不包含，先查当前树和 CLI；普通命令不得自动触发迁移/重排。正式定位不是规模或性能保证。

## 4. 版本与分支规则

- `master`：以实际分支代码和已发布标签为准；2.0 发布分支已切换正式 Pack，不据此声称 master 或历史标签已同步。
- `feature/...` / `perf/...` / `experiment/...`：开发与实验，不因存在就自动成为发布范围。
- `release/X.Y.Z`：冻结本次范围，只做修复、测试与发布说明；后续开发不要随便并入。
- 日常合并无需升级版本号；确定要交付新批次时才更新目标版本。
- 建议含义：向后兼容修复用 patch，新功能/大幅兼容改进用 minor，不兼容格式/CLI/Core 契约变化评估 major，并给迁移方案。性能改变也要检查资源默认值和异常行为。

## 5. RC 候选到正式发布

### A. 冻结与候选

1. 明确发布范围、非目标、已知风险；不把整条实验分支粗暴合并。
2. 更新项目 `Ver`（基础版本）和本次升级说明；突出本次 Pack 正式化、增量备份和优化能力，不用历史 ZIP 测速宣传 Pack。
3. 发布候选使用 `vX.Y.Z-rc.1`、`rc.2` 等；每次候选有变动且要再交付，就使用新 RC 编号，不覆盖旧包。
4. 实际程序产品版本、标签、包名、manifest 必须能对应，不允许只把文件名改成 RC。
5. 运行安全回归、实际包冒烟、格式/CLI 兼容检查，按影响决定是否需要真实数据性能验证。

**工具范围：** `python build.py` 默认一键打包 `win-x64` `self-contained` 版本的 CLI（默认单文件 `PublishSingleFile=true`，可用 `--no-cli-single-file` 关闭）与桌面版 UI；可通过 `--target all|cli|ui`、`--flavor self-contained|framework-dependent|both`、`--suffix rc.N`、`--output-dir <路径>` 组合控制。产品版本和包名带后缀，数值 FileVersion 保持基础版本。输出统一归档到 `artifacts/releases/<产品版本>/<模式>/packages/`（压缩包与 `.sha256`）与 `unpacked/`（解压目录），不包含仓库预览截图。检查两个版本的 manifest、哈希、许可材料和产品版本，避免将开发模块打入发行包。

RC publish 示例（准备目标版本、提交代码、选用全新输出目录后）：

```powershell
dotnet publish 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.CommandLine\LeagueBackupper.CommandLine.csproj' -c Release --self-contained false -p:Suffix=rc.1 -p:PublishTrimmed=false -p:PublishSingleFile=false -o 'F:\WorkSpace\C#\LeagueBackupper\artifacts\candidate-X.Y.Z-rc.1'
```

这只是 publish，不等于全部验证/打包完成。必须对该程序执行与 build.py 等价的备份、0/批量缓存还原、完整校验、失败退出码及统计开关检查，再手动生成对应 RC 包/manifest/SHA-256，或先扩展并测试打包脚本。核对可执行文件产品版本，不只看命令成功。

### B. 正式版

1. RC 验收后去掉先行后缀，收齐代码、说明、构建工具和测试，提交最终发布源代码。
2. 从干净、确定的提交构建正式包；最终二进制版本变化也要跑冒烟测试，不直接把 RC ZIP 改名。
3. 当前正式打包入口是 `python 'F:\WorkSpace\C#\LeagueBackupper\build.py'`（支持 `--target`、`--flavor`、`--suffix`、`--output-dir`）：构建、安全回归、publish、CLI 实包冒烟 + UI 产物/版本/依赖校验、ZIP、manifest、SHA-256。
4. 当前 build.py 按基础版本选择 RELEASE-NOTES-X.Y.Z.md，目标平台固定为 win-x64，发布下一版本前必须核查；遇到已有目标目录或压缩包时拒绝覆盖，这是保护，不要直接删除别人发布包来绕过。Pack 冒烟包含新建备份、0/批量缓存还原、逐块校验、优化后追加第二版本及新旧版本完整校验。
5. 核对退出码、程序版本、包内容、SHA-256、manifest 的 Commit 与 WorkingTreeDirty=false。构建脚本不应被描述为保证逐字节可重复构建，ZIP 时间戳等未实现规范化。
6. 给**构建的同一个提交**打 annotated 正式标签；如果标签已在构建前创建，也必须构建该精确提交，不用后来变动的 HEAD 冒充。
7. 整合到 master 时若产生新合并提交，可在发布记录中分别记载包源提交与合并提交；标签必须明确指向实际发布源，不把未构建的合并结果当作已验收包。
8. 用户明确授权后，才推送分支/标签、上传附件或创建远程 Release；只完成本地步骤就称“本地发布候选/本地版本包”。

### C. 正式发布后

- 已分享的正式标签、RC 标签和包均不可同名替换。新修复发布 X.Y.(Z+1)，新增功能准备下一 minor。
- 普通文档修改正常提交即可，无需每次升级或重新打包；需要重新交付变动内容时使用清晰的新发布身份，不能静默替换旧附件。
- 未分享的标签若需要调整，必须先确认确实没分享并取得授权，不默认强制移动。
- 自动化不得擅自 force-push、重打标签或替换远程 Release 附件。

**历史注意：** 1.4.0 曾在标签之后补充性能亮点文档，并刷新本地同名 ZIP；因此单看包名不能保证与标签全部文件逐字一致。保留现有包 manifest 中的源码 Commit/DocumentationCommit 与 SHA-256 追溯，不自动重写历史标签。后续严格按以上冻结顺序做，不沿用这个例外。

## 6. 文档与维护要求

- 面向用户：README、对应版本升级说明、运行环境、参数与资源需求、兼容/迁移说明。
- 面向 AI/开发者：本文件、AGENTS.md、有关格式与实验记录。
- 不把单机路径、单次耗时或已发布标签的当前状态作为永久环境事实；运行前核实。
- 若更改构建入口、运行时、统计开关、后端默认值、测试筛选或发布工具，同步更新规范。
- 提交说明建议使用 `feat:` / `fix:` / `perf:` / `refactor:` / `test:` / `docs:` / `release:`，一个提交尽量聚焦一件事。
- 纯文档任务核验文件、命令/链接和差异即可，不必冒险运行真实数据任务或重发已有包；代码任务必须实际构建和相关测试。

## 7. 交接检查表

- [ ] 说明实际改动及未做事项，标明稳定功能/实验功能。
- [ ] 保留源仓库安全边界，说明测试副本是否恢复、有无失败残留。
- [ ] 报告真实构建、测试、性能结果与局限，未运行不称通过。
- [ ] 说明当前分支/提交，是否已合并、打标签、推送或仅本地构建。
- [ ] 长任务记录进程、阶段、日志、恢复办法；发布记录版本、提交、运行时、包校验值。
- [ ] 不因“已写完”而保留无收益复杂度，不隐瞒回归或已知安全告警。