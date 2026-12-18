using System.Runtime.InteropServices;
using System.Text;
using LeagueBackupper.Core.Pack;

// 方向约定：
//   C# 调用 Rust = C# 主动调用 DLL 里的导出函数（函数体在 Rust）。
//   Rust 调用 C# = C# 写给 Rust 的回调（函数体在 C#，Rust 反过来调用）。
//   C# 内部      = 只在 C# 这一侧使用，不跨语言。
namespace LeagueBackupper.UI;

internal static class PaidExtension
{
    private static readonly System.Reflection.Assembly Package = typeof(PaidExtension).Assembly;
    public static bool Included => Package.GetManifestResourceInfo("MonolithEngine.dll") != null;

    // Rust 调用 C# 的 stats 回调：函数体是下面的 Read。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetStats(out long versions, out long originalBytes, out long packBytes);

    // C# 调用 Rust：lb_run_v1，旧 UI 兼容入口，函数体在 DLL。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RunV1(GetStats getStats);

    // C# 调用 Rust：me_abi_version，查询 ABI 版本，函数体在 DLL。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersion();

    // C# 调用 Rust：me_saved_bytes_v1，算节省字节数，函数体在 DLL。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SavedBytes(long original, long stored, out long saved);

    // Rust 调用 C# 的 version 回调：函数体是下面的 VersionAt。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetVersion(long index, IntPtr buffer, nuint capacity, out nuint written);

    // Rust 调用 C# 的 write 回调：函数体是下面的 Receive。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteText(IntPtr data, nuint length);

    // C# 调用 Rust：me_report_v1，生成报告，参数里带了上面三个 Rust 调用 C# 的回调。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Report([In] byte[] title, nuint length, GetStats stats, GetVersion version, WriteText write);

    public static bool DebugEnabled =>
#if MONOLITH_DEBUG
        Included;
#else
        false;
#endif

    internal enum Function { SavedBytes, Abi, Report, Legacy }
    internal sealed record Probe(Function Function, long Original, long Stored, string Title, bool Mock, Action<string> Trace);

    // C# 调用 Rust 的正式入口：“关于与许可”里主动申请时调用，probe 为 null 表示不走调试。
    public static Task<string> RequestAsync(string repository, Func<string, Task<bool>> consent) =>
        AuthorizeAsync(repository, consent, null);

    // C# 调用 Rust 的调试入口：仅 MonolithDebug 构建可用，带 Probe 记录调用轨迹。
    public static Task<string> DebugAsync(string repository, Func<string, Task<bool>> consent, Probe probe)
    {
        if (!DebugEnabled) throw new InvalidOperationException("未启用 Rust 调试。");
        return AuthorizeAsync(repository, consent, probe);
    }

    // C# 内部：读协议 → 等用户同意 → 切后台线程；不同意就根本不加载 DLL。
    private static async Task<string> AuthorizeAsync(string repository, Func<string, Task<bool>> consent, Probe? probe)
    {
        if (!Included) throw new InvalidOperationException("此构建没有付费扩展。");
        using var terms = new StreamReader(Package.GetManifestResourceStream("PaidTerms.txt")!, new UTF8Encoding(false, true));
        var text = await terms.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("缺少扩展协议，拒绝加载。");
        if (!await consent(text)) throw new OperationCanceledException();
        return await Task.Run(() => Run(repository, probe));
    }

    // C# 内部：主动解包内嵌 DLL → 加载 → 调 Invoke → 卸载并删临时文件。
    private static string Run(string repository, Probe? probe)
    {
        if (probe == null || (!probe.Mock && probe.Function is Function.Report or Function.Legacy))
            LeagueBackupper.Core.Shared.EnsureSupportedVersion(repository);
        var directory = Directory.CreateTempSubdirectory("LeagueBackupper-");
        var path = Path.Combine(directory.FullName, "MonolithEngine.dll");
        try
        {
            using (var source = Package.GetManifestResourceStream("MonolithEngine.dll")!)
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(output);
            var library = NativeLibrary.Load(path, Package, DllImportSearchPath.System32);
            try
            {
                probe?.Trace("已加载内嵌 DLL");
                return Invoke(library, repository, probe);
            }
            finally { NativeLibrary.Free(library); probe?.Trace("已卸载 DLL"); }
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    // C# 内部：主动调用 DLL 的导出函数；下面的 Read / VersionAt / Receive 是交给 Rust 调用的 C# 回调。
    // 委托仅随本次同步调用传递。闭包绑定已获同意的仓库，不向 DLL 暴露任意路径操作。
    private static string Invoke(IntPtr library, string repository, Probe? probe)
    {
        T Export<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

        Exception? failure = null;
        string? result = null;
        var utf8 = new UTF8Encoding(false, true);
        var stats = new Lazy<RepositoryStorageStatistics>(() => RepositoryStorageAnalyzer.Analyze(repository));
        var order = new Lazy<List<string>>(() => RepositoryActions.Open(repository).PatchVersions!);

        // Rust 调用 C# 的 stats 回调：Rust 调它取版本数 / 原始字节 / Pack 字节。
        int Read(out long versions, out long original, out long stored)
        {
            versions = original = stored = 0;
            try
            {
                if (probe?.Mock == true) (versions, original, stored) = (2, 4096, 1024);
                else
                {
                    versions = stats.Value.Versions.Count;
                    original = stats.Value.OriginalBytes;
                    stored = stats.Value.PackFileBytes;
                }
                probe?.Trace($"Rust → C#  stats() = ({versions}, {original}, {stored})");
                return 0;
            }
            catch (Exception error) { failure = error; return -1; }
        }

        // Rust 调用 C# 的 version 回调：Rust 调它按索引取版本名，写进 Rust 提供的缓冲区。
        int VersionAt(long index, IntPtr buffer, nuint capacity, out nuint written)
        {
            written = 0;
            try
            {
                bool mock = probe?.Mock == true;
                List<string> versions = mock ? ["15.2", "15.1-补录"] : order.Value;
                if ((!mock && versions.Count != stats.Value.Versions.Count) || index < 0 || index >= versions.Count)
                    throw new InvalidDataException("仓库发生变化或版本索引越界。");
                string version = versions[(int)index];
                if ((!mock && !stats.Value.Versions.ContainsKey(version)) || buffer == IntPtr.Zero ||
                    (nuint)utf8.GetByteCount(version) > capacity) throw new InvalidDataException("版本或缓冲区无效。");
                var bytes = utf8.GetBytes(version);
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                written = (nuint)bytes.Length;
                probe?.Trace($"Rust → C#  version({index}) = {version}");
                return 0;
            }
            catch (Exception error) { failure = error; return -1; }
        }

        // Rust 调用 C# 的 write 回调：Rust 调它把报告文本送回 C#，这里当场复制成托管字符串。
        int Receive(IntPtr data, nuint length)
        {
            try
            {
                if (result != null || data == IntPtr.Zero || length is 0 or > 16384)
                    throw new InvalidDataException("扩展报告无效。");
                var bytes = new byte[(int)length];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                result = utf8.GetString(bytes);
                probe?.Trace($"Rust → C#  write({length} UTF-8 bytes)");
                return 0;
            }
            catch (Exception error) { failure = error; return -1; }
        }

        // C# 内部：检查 Rust 返回码和 Rust 调用 C# 回调期间记录的错误；0 成功，1/2/3 为各类失败。
        void Check(int code)
        {
            probe?.Trace($"Rust 返回码 = {code}");
            if (failure != null) throw new IOException("扩展回调失败。", failure);
            if (code != 0) throw new InvalidOperationException($"扩展返回错误 {code}（1 参数，2 回调，3 Rust panic）。");
        }

        // C# 调用 Rust：先探测 me_abi_version；符号缺失才退到旧入口 lb_run_v1。
        if (probe?.Function == Function.Legacy || !NativeLibrary.TryGetExport(library, "me_abi_version", out var abi))
        {
            if (probe != null && probe.Function != Function.Legacy) throw new EntryPointNotFoundException("me_abi_version");
            // C# 调用 Rust：调用 lb_run_v1，并把 Read 回调（Rust 调用 C#）传进去。
            Check(Export<RunV1>("lb_run_v1")(Read));
            return "旧版扩展执行完成。";
        }
        // C# 调用 Rust：调用 me_abi_version。
        uint version = Marshal.GetDelegateForFunctionPointer<AbiVersion>(abi)();
        probe?.Trace($"me_abi_version() = {version}");
        if (probe?.Function == Function.Abi) return $"ABI 版本 {version} · " + (version == 1 ? "兼容" : "不兼容");
        if (version != 1)
            throw new NotSupportedException("不兼容的 MonolithEngine ABI。");
        if (probe?.Function == Function.SavedBytes)
        {
            // C# 调用 Rust：调用 me_saved_bytes_v1。
            Check(Export<SavedBytes>("me_saved_bytes_v1")(probe.Original, probe.Stored, out long value));
            return $"{value} B";
        }
        // C# 调用 Rust：调用 me_report_v1，把三个回调（Rust 调用 C#）Read / VersionAt / Receive 一起传进去。
        var report = Export<Report>("me_report_v1");
        var title = utf8.GetBytes(probe?.Title ?? "MonolithEngine 仓库报告");
        Check(report(title, (nuint)title.Length, Read, VersionAt, Receive));
        if (probe != null) return result ?? throw new InvalidDataException("未收到报告回调。");
        if (result == null || !stats.IsValueCreated) throw new InvalidDataException("扩展没有生成统计报告。");
        var savedBytes = Export<SavedBytes>("me_saved_bytes_v1");
        Check(savedBytes(stats.Value.OriginalBytes, stats.Value.PackFileBytes, out long saved));
        if (saved != stats.Value.OriginalBytes - stats.Value.PackFileBytes)
            throw new InvalidDataException("扩展计算的节省字节数不一致。");
        return result;
    }
}
