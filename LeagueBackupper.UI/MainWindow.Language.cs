using Avalonia.Controls;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private static readonly (string Key, string Chinese, string English)[] Strings =
    [
        ("LWindow", "LeagueBackupper  ·  备份管理器", "LeagueBackupper · Backup manager"),
        ("LBrand", "客户端备份管理器", "Client backup manager"),
        ("LHistory", "版本记录", "Versions"),
        ("LBackup", "备份客户端", "Back up"),
        ("LRestore", "还原与校验", "Restore & check"),
        ("LOptimize", "仓库优化", "Optimize"),
        ("LAbout", "关于与许可", "About & license"),
        ("LManage", "仓库管理", "Repositories"),
        ("LSettings", "设置", "Settings"),
        ("LExpert", "专家工具", "Expert tools"),
        ("LRust", "Rust 调试", "Rust console"),
        ("LSwitch", "切换仓库", "Switch repository"),
        ("LMyRepos", "我的仓库", "My repositories"),
        ("LInstructions", "添加已有仓库或空文件夹。选择一行即可切换，所有页面会使用这个仓库。移除只会忘记路径，不会删除任何文件。", "Add a repository or an empty folder. Select a row to use it throughout the app. Removing a folder from this list never deletes files."),
        ("LAdd", "添加文件夹…", "Add folder…"),
        ("LReload", "刷新", "Refresh"),
        ("LRemove", "从列表移除", "Remove from list"),
        ("LPreferences", "偏好设置", "Preferences"),
        ("LDetails", "查看详细日志", "Show log"),
        ("LLanguage", "语言 / Language", "Language / 语言"),
        ("LChinese", "简体中文", "简体中文"),
        ("LExpertMode", "启用专家模式", "Enable expert mode"),
        ("LExpertInfo", "显示高级维护和内存选项。关闭后恢复默认缓存，保留已保存的专家设置。", "Show advanced tools and memory settings. Turning this off restores the default cache without losing your custom settings."),
        ("LLocal", "设置自动保存在本机。配置文件：", "Settings are saved on this computer:"),
        ("LSave", "保存设置", "Save settings"),
        ("LCount", "备份版本", "Versions"),
        ("LOriginal", "原始总量", "Original size"),
        ("LStored", "备份占用", "Backup size"),
        ("LSavings", "空间节省率", "Space saved"),
        ("LRescan", "重新统计", "Recalculate"),
        ("LNew", "新建备份", "New backup"),
        ("LEstimated", "≈ 为旧清单修改时间估算，— 表示未知。时间按本地时区显示。", "≈ Estimated from the old manifest timestamp. — Unknown. Times are local."),
        ("LVersion", "版本", "Version"),
        ("LTime", "备份时间", "Backed up"),
        ("LRelease", "发行日期", "Released"),
        ("LSize", "原始大小", "Original"),
        ("LAdded", "新增大小", "Added"),
        ("LDeps", "依赖数", "Deps"),
        ("LUseVersion", "还原", "Restore"),
        ("LStop", "终止任务", "Stop task"),
        ("LConfigChoose", "选择配置目录…", "Choose folder…"),
        ("LConfigApp", "使用程序所在目录", "Use app folder"),
        ("LConfigDefault", "使用默认目录", "Use default folder"),
        ("LRepoSize", "大小为仓库内文件长度总和，不含文件系统分配开销。", "Size is the sum of file lengths, not allocated disk space."),
        ("LEditRelease", "保存发行日期", "Save release date"),
        ("LReleaseNote", "发行日期由你填写，留空保存可清除。相同版本号共用本机记录。", "Enter the release date or save a blank field to clear it. The date is shared locally by version number."),
        ("LGame", "客户端 Game 目录", "Client Game folder"),
        ("LGameHint", "包含 League of Legends.exe 的文件夹", "Folder containing League of Legends.exe"),
        ("LBrowse", "浏览…", "Browse…"),
        ("LBackupHelp", "自动识别游戏版本，只保存新增内容。请先退出游戏和更新程序，不要同时向这个仓库写入数据。", "The version is detected automatically. Only new data is stored. Close the game and updater first. Do not write to this repository from another app."),
        ("LStartBackup", "开始备份", "Start backup"),
        ("LChoose", "选择要还原的版本", "Choose a version"),
        ("LEmpty", "当前没有可用版本", "No versions available"),
        ("LRestoreHelp", "还原时请选择一个新文件夹，避免覆盖现有文件.校验版本不会还原文件,仅校验完整性。", "Restore to a new folder to avoid overwriting existing files. Checking a version only verifies integrity without restoring any files."),
        ("LRestorePath", "还原到全新目录；选择父目录后可修改名称", "Choose a parent folder and name the new destination"),
        ("LParent", "选择父目录…", "Choose parent…"),
        ("LRestoreVersion", "还原版本", "Restore version"),
        ("LValidate", "仅校验", "Check version only"),
        ("LVerifyAll", "检查所有备份", "Check backups"),
        ("LDeep", "深入检查每一份数据是否损坏（更慢）", "Check all saved data for damage (slower)"),
        ("LVerify", "检查整个仓库", "Check entire repository"),
        ("LOptimized", "创建优化后的副本", "Create an optimized copy"),
        ("LOptimizeInfo", "自动整理备份并检查每个版本，原仓库保持不变。过程可能需要数小时，请保持电脑供电，不要断开磁盘或同时备份。", "Reorganize the backups and check every version without changing the original. This can take hours. Keep the computer powered on and disks connected. Do not run backups at the same time."),
        ("LSpace", "请预留能放下完整副本和临时文件的空间。不要选择原仓库内部的目录。完成后可以在仓库管理中添加新副本。", "Allow enough space for a full copy and temporary files. Choose a location outside the original repository. Add the new copy in Repositories when finished."),
        ("LCopyPath", "新副本的完整路径", "Full path for the new copy"),
        ("LOneClick", "一键优化", "Optimize now"),
        ("LCache", "还原与版本检查缓存 (GiB)", "Restore and validation cache (GiB)"),
        ("LCacheHelp", "设为 0 关闭批量预取。缓存预算不是进程内存上限，索引等仍会占用额外内存。", "Set to 0 to disable batch prefetch. This is not a process memory limit. Indexes and metadata require additional memory."),
        ("LMaintenance", "独立维护任务", "Advanced tasks"),
        ("LPlan", "布局计划文件的完整路径", "Full path to the layout plan"),
        ("LTarget", "全新的仓库或报告目录", "New repository or report directory"),
        ("LRunTool", "执行维护任务", "Run task"),
        ("LLicense", "可按 GPLv3 修改和再分发，不提供担保。点击许可名称查看全文。", "You may modify and redistribute under GPLv3. No warranty. Select a license to read it."),
        ("LCheckUpdates", "检查更新", "Check for updates"),
        ("LAutoUpdates", "每次启动时自动检查更新", "Automatically check for updates at startup"),
        ("LViewUpdate", "查看更新 ↗", "View release ↗"),
        ("LLater", "稍后", "Later"),
        ("LLicenseLink", "开源许可与致谢", "Licenses & credits"),
        ("LRun", "运行调用", "Run call"),
        ("LInput", "原始字节数 · original", "Original bytes · original"),
        ("LOutput", "存储字节数 · stored", "Stored bytes · stored"),
        ("LNormal", "常规", "Normal"),
        ("LZero", "零字节", "Zero"),
        ("LOverhead", "存储膨胀", "Overhead"),
        ("LInvalid", "负数报错", "Negative input"),
        ("LMock", "模拟宿主 · 两个版本，含中文版本号（取消勾选使用上方仓库）", "Mock host · two versions (uncheck to use the current repository)"),
        ("LTitle", "报告标题 · UTF-8，最多 4096 字节", "Report title · UTF-8, up to 4096 bytes"),
        ("LCopy", "复制详情", "Copy details"),
        ("LClear", "清空", "Clear"),
        ("LRecent", "最近 20 次", "Last 20 calls"),
        ("LSession", "本次会话的调用记录", "Calls in this session"),
    ];

    private void Translate()
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo(T("zh-CN", "en-US"));
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        System.Globalization.CultureInfo.CurrentUICulture = culture;
        if (PaidExtension.DebugEnabled) { UpdateRustHint(); ShowRustCall(); }
        foreach (var (key, zh, en) in Strings) Resources[key] = T(zh, en);
        _binding = true;
        SortBy.ItemsSource = new[] { T("导入顺序", "Import order"), T("版本号", "Version"), T("备份时间", "Backup time") };
        if (_settings.Sort == 3) _settings.Sort = 0; // Release dates are retained but temporarily hidden.
        SortBy.SelectedIndex = _settings.Sort;
        int tool = Tool.SelectedIndex;
        Tool.ItemsSource = new[] { T("一键优化", "Optimize"), T("分析布局", "Analyze layout"), T("按计划重排", "Apply layout plan"),
            T("1.x 转换为 2.0", "Convert 1.x to 2.0"), T("1.x 转换并优化", "Convert and optimize 1.x"), T("2.x ZIP 迁移到 Pack", "Migrate 2.x ZIP to Pack") };
        Tool.SelectedIndex = tool < 0 ? 1 : tool;
        _binding = false;
        RenderUpdateStatus();
        UpdateTool();
        UpdateState();
        SortRows();
        Navigate();
        Status.Text = T("就绪", "Ready");
    }

    private void UpdateTool()
    {
        var action = (Maintenance)Tool.SelectedIndex;
        PlanFile.IsVisible = action == Maintenance.Materialize;
        ToolNote.Text = action switch
        {
            Maintenance.Analyze => T("只读模拟布局，结果写入新的报告目录。", "Simulate layouts and write reports outside the source."),
            Maintenance.Materialize => T("按与当前仓库匹配的计划创建新仓库。", "Create a new repository using a matching layout plan."),
            Maintenance.Convert or Maintenance.ConvertOptimized => T("只读转换 1.x ZIP 仓库并检查所有版本。", "Convert a read-only 1.x ZIP repository and check every version."),
            Maintenance.Migrate => T("只更换 2.x 容器，不升级 1.x 元数据。", "Change 2.x containers without upgrading 1.x metadata."),
            _ => T("请为新仓库和工作区预留空间。", "Reserve space for a new repository and workspace.")
        };
    }
}
