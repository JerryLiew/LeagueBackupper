# LeagueBackupper · Windows 桌面版

作者 JerryLiew · Copyright © MajorPunk 2026 · [原始仓库](https://github.com/JerryLiew/LeagueBackupper)

需要 .NET 11 SDK。UI 只直接引用 Core，使用 Avalonia Win32、Skia、HarfBuzz 和 Fluent；不启动 CLI。CLI 打包脚本仍独立，下面的 publish 仅用于生成本地桌面候选，不代表通过发布验收。请从干净提交构建正式包。

```powershell
$project = 'F:\WorkSpace\C#\LeagueBackupper\LeagueBackupper.UI\LeagueBackupper.UI.csproj'
dotnet run --project $project -c Release
$out = Join-Path $env:TEMP ('LB-standard-' + [guid]::NewGuid())
dotnet publish $project -c Release -r win-x64 --self-contained false --artifacts-path $out
```

运行时需要 Windows x64 和 .NET 11 Runtime。仅使用可信客户端与仓库。选择已有仓库并读取，或在备份页指定空目录和包含 League of Legends.exe 的 Game 目录。概览读取缓存统计，重新统计只读扫描。版本按导入顺序倒排；不同版本共享块，不要按版本删除 Pack。还原及维护只接受全新目标。1.x 请直接在维护页转换，不要先用普通读取入口。维护任务使用 Core 默认配置，工作区在目标旁；保留失败现场，不自动恢复。

同一窗口串行执行；不要与 CLI 或另一实例并发写同一仓库。日志只保留最近 120 行，每行最多 1024 字符。运行时禁止关闭窗口，不支持强行取消。要导出诊断、做单 Pack 检查、读取基准测试或自定义优化阶段，请使用 CLI。

## 原生扩展契约（技术验证，不是发布许可）

默认无付费资源，无目录扫描、下载或启动加载。单独构建时，在上述 publish 命令中使用**另一个全新** `--artifacts-path`，并同时传入 `-p:PaidDll=$dll` 和 `-p:PaidTerms=$terms`（分别为仓库外可信 Windows DLL 和 UTF-8 协议的绝对路径）。这会嵌入两个资源，不是加密；不要在模块内保存秘密。不要混用标准版和扩展版的构建目录。发布前检查标准版程序集不含 MonolithEngine.dll 和 PaidTerms.txt，核验并签名分发包。

只有“关于与许可”中主动申请并同意当次协议后才释放到独立临时目录并加载。拒绝或关闭协议不加载；不持久化授权。原生代码有当前进程全部权限，并非沙箱，可能导致进程崩溃。异常退出可能留下临时文件。协议应写明功能、数据访问、费用、网络行为及隐私条款。当前未实现计费、联网或商业授权验证。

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

## 授权待定

本说明不是许可证。拟采用 GPLv3 强互惠并保留合理署名和原仓库出处，尚未正式授权。发布前必须核实各贡献者权利、本地 LeagueToolkit.dll 的实际来源和授权，以及直接和传递依赖的许可、声明和对应源码义务。不要假设原生扩展可因动态加载、单独收费或用户同意而免受上游条款约束；权利未解决前不要分发闭源组合包。