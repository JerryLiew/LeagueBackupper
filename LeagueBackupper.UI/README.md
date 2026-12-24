# LeagueBackupper · Windows 桌面版

作者 JerryLiew · Copyright © MajorPunk 2026 · [原始仓库](https://github.com/JerryLiew/LeagueBackupper)

需要 .NET 11 SDK。UI 只直接引用 Core，使用 Avalonia Win32、Skia、HarfBuzz 和 Fluent；不启动 CLI。CLI 打包脚本仍独立，下面的 publish 仅用于生成本地桌面候选，不代表通过发布验收。请从干净提交构建正式包。

```powershell
$project = 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.UI\LeagueBackupper.UI.csproj'
dotnet run --project $project -c Release
$out = Join-Path $env:TEMP ('LB-standard-' + [guid]::NewGuid())
dotnet publish $project -c Release -r win-x64 --self-contained false --artifacts-path $out
```

运行时需要 Windows x64 和 .NET 11 Runtime。仅使用可信客户端与仓库。在「仓库管理」添加已有仓库或空文件夹，点选即切换。移除只忘记路径，不删文件。空目录在首次备份时才初始化。启动自动加载上次仓库，不会自动执行备份、转换或优化。离线时请检查磁盘后刷新。

「关于与许可」提供手动检查更新，默认每次启动后台检查一次。取消勾选后将 `CheckUpdatesOnStartup` 保存为 false。仅请求 GitHub 的 `JerryLiew/LeagueBackupper` 最新正式 Release，不上传本地仓库或文件信息。标签使用 `vX.Y.Z` 或 `X.Y.Z`，仅推送标签不会触发提醒。发现新版后可打开发布页自行下载，不自动安装。

「设置」支持简体中文与英语切换。默认配置为 `%LOCALAPPDATA%\LeagueBackupper\settings.xml`。可以切换到自选目录或程序所在目录，旧配置保留；默认目录中的 `settings.location` 只记录当前配置路径。目标目录需可写，请勿选在备份仓库中。损坏或离线的配置不会被自动覆盖。普通模式使用默认 4 GiB 数据缓存；专家工具提供缓存调节、分析、重排、1.x 转换和 2.x ZIP 迁移。优化会生成新副本和同级工作区，原仓库不变，可能耗时数小时。

版本默认按导入顺序倒排，可切换到版本号或备份时间。新备份按 UTC 登记，本地时间显示；旧清单修改时间仅作估算（≈），未知显示 —。发行日期暂时隐藏，原有备注保留。右键版本或点该行「还原」进入还原页，再选择还原或检查。仓库管理中的大小累计普通文件长度，跳过重解析点，不读取数据块。版本页展示缓存的 Pack 统计；不同版本共享块，不要按版本删除 Pack。

任务计时从确认执行后开始。整仓快速检查和深入检查均可终止，按已检查的 Pack 文件数显示进度；取消不会修改仓库，也不算检查通过。备份、还原和单版本检查可在最后提交前申请终止。请等待安全检查点，不能用结束进程代替。备份只清理当次未发布的临时 Pack，首次初始化的空仓库可以继续使用；还原写入目标旁的 `.lb-restore-…`，完成后才移动到新目标。清理失败请按日志检查残留。异常退出或断电没有自动恢复保证。速度是当前阶段的逻辑文件字节平均值，不是磁盘吞吐量。备份的检查和存储分开计数，索引阶段不猜测百分比。

同一窗口串行执行；不要与 CLI 或另一实例并发写同一仓库。日志只保留最近 120 行，每行最多 1024 字符。运行时禁止关闭窗口，不支持强行取消。要导出诊断、做单 Pack 检查、读取基准测试或自定义优化阶段，请使用 CLI。

## 原生扩展契约（技术验证，不是发布许可）

默认无原生扩展资源，无目录扫描、下载或启动加载。仅限本地调试：使用独立的 `--artifacts-path` 并同时传入 `-p:MonolithDebug=true`、`-p:PaidDll=$dll` 和 `-p:PaidTerms=$terms`（后两项分别为仓库外可信 Windows DLL 和 UTF-8 协议的绝对路径）。这会嵌入两个资源，不是加密；不要在模块内保存秘密。发布前检查标准版程序集不含 MonolithEngine.dll 和 PaidTerms.txt。

只在显式开发构建的「Rust 调试」页主动申请并同意当次协议后才释放到独立临时目录并加载。拒绝或关闭协议不加载；不持久化授权。原生代码有当前进程全部权限，并非沙箱，可能导致进程崩溃。异常退出可能留下临时文件。

### MonolithEngine ABI 1

本地联调可在同时提供 `PaidDll` 和 `PaidTerms` 时增加 `-p:MonolithDebug=true`，使用独立构建目录。只有该开发构建显示「Rust 调试」，不要用于发布。可测试 ABI、数值、报告和旧入口；模拟数据默认开启，取消勾选后报告和旧入口使用当前仓库。每次调用仍需同意协议。调用记录仅存内存，最近 20 次，复制前检查路径等敏感信息。

仓库根目录提供了一键脚本 `dev-monolith.ps1`：把 Rust 的 DLL 与开发协议拷到指定目录（默认 `.\.monolith-dev\`），并以 `MonolithDebug=true` 启动上面的开发构建。`.\dev-monolith.ps1` 用现有 DLL 直接启动；`.\dev-monolith.ps1 -Rebuild` 先重新编译 Rust；`.\dev-monolith.ps1 -NoRun` 只拷贝不启动。可用 `-RustRoot`、`-TargetDir`、`-Configuration` 改路径与配置。编译条件仍是唯一的显隐开关，脚本只负责传齐参数。

优先探测 `me_abi_version`，只接受版本 1；仅当符号缺失时尝试旧入口 `lb_run_v1`。新协议按次注入统计与按导入顺序读取版本号的回调，不传递托管对象或仓库路径。宿主调用报告和节省量两个示例函数，把报告显示在任务日志。所有字节串均为严格 UTF-8，显式字节长度，不含结尾 NUL。标题非空且不超过 4096 字节，版本缓冲区由 Rust 提供（4096 字节），报告非空且不超过 16384 字节。接收方同步复制，不保留或释放对方指针。报告回调仅调用一次。

```c
#include <stddef.h>
#include <stdint.h>
typedef int32_t (__cdecl *lb_stats_v1)(int64_t *versions, int64_t *original_bytes, int64_t *pack_bytes);
typedef int32_t (__cdecl *lb_version_v1)(int64_t index, uint8_t *buffer, size_t capacity, size_t *written);
typedef int32_t (__cdecl *lb_write_v1)(const uint8_t *data, size_t length);
uint32_t __cdecl me_abi_version(void);
int32_t __cdecl me_saved_bytes_v1(int64_t original, int64_t stored, int64_t *saved);
int32_t __cdecl me_report_v1(const uint8_t *title, size_t length, lb_stats_v1 stats, lb_version_v1 version, lb_write_v1 write);
// 旧接口，兼容未提供 me_abi_version 的模块
__declspec(dllexport) int32_t __cdecl lb_run_v1(lb_stats_v1 stats);
```

Rust `cdylib`，导出同名 C ABI，架构与进程一致。仅允许在入口返回前、同线程同步调用，传有效指针，禁止保存回调、遗留线程或跨 ABI 抛异常。回调从 0 开始索引，成功返回 0，失败返回 -1；除 ABI 版本查询外，入口返回 0 表示成功，1 表示参数或数据错误，2 表示宿主回调失败，3 表示捕获到 Rust panic。入口结束后卸载模块。升级时添加新符号，不原地修改旧签名。

## 许可

「关于与许可 → 开源许可与致谢」列出组件、GitHub 地址和许可。点击许可名称可离线查看并复制对应条款。新增许可时，将 UTF-8 `.txt` 放进 UI 项目的 `Licenses` 目录，并在 `MainWindow.Licenses.cs` 的 `Components` 中登记仓库和 `03.文件名`（不含扩展名）。升级依赖时核对嵌入的版本及声明。

LeagueBackupper 使用 [GNU GPL 第 3 版](../LICENSE)（GPL-3.0-only）。第三方组件保留各自许可。发布前仍需核实本地 LeagueToolkit.dll 的来源、贡献者权利及第三方声明和对应源码义务。原生模块仅限显式本地开发构建，不随正式版分发。