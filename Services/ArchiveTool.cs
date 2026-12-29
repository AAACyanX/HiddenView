using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImgZip.Services;

public enum ArchiveFormat { Zip, SevenZip, Rar }

/// <summary>打包条目：磁盘全路径 + 包内相对路径（相对路径保留目录结构，
/// 支持整文件夹加入；单文件加入时条目名就是文件名；<see cref="IsFolder"/>
/// 为 true 时 <see cref="FullPath"/> 是文件夹，打包时递归展开成整棵目录树）。</summary>
public sealed record PackItem(string FullPath, string EntryName, bool IsFolder = false);

public static class ArchiveTool
{
    /// <summary>把同步阻塞动作丢到线程池执行，避免占用 UI 线程。
    /// 异常原样抛回（AggregateException 已由 await 展开为原始异常）。</summary>
    private static async Task RunCpuBound(Action work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Run(work, ct).ConfigureAwait(false);
    }

    private static async Task<T> RunCpuBound<T>(Func<T> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await Task.Run(work, ct).ConfigureAwait(false);
    }
    // ---------- 工具检测 ----------

    /// <summary>定位 7-Zip 的 7z.exe；找不到返回 null。</summary>
    public static string? Find7z()
    {
        var env = Environment.GetEnvironmentVariable("HIDDENVIEW_7Z");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var local = Path.Combine(AppContext.BaseDirectory, "tools");
        var candidates = new[]
        {
            Path.Combine(local, "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVIDIA App", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "NVIDIA Corporation", "NVIDIA App", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", "7z.exe"),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // PATH 上找
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "7z.exe");
                if (File.Exists(p)) return p;
                p = Path.Combine(dir.Trim(), "7za.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>定位 WinRAR 的 Rar.exe；找不到返回 null。</summary>
    public static string? FindRar()
    {
        var env = Environment.GetEnvironmentVariable("HIDDENVIEW_RAR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "Rar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR", "Rar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRAR", "Rar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR", "RaR.exe"),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "Rar.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>格式当前是否可用（7Z 需要 7z.exe；RAR 需要 Rar.exe；ZIP 永远可用，有 7z 才可加密）。</summary>
    public static bool IsFormatAvailable(ArchiveFormat fmt, string? sevenZip, string? rar) => fmt switch
    {
        ArchiveFormat.Zip => true,
        ArchiveFormat.SevenZip => sevenZip != null,
        ArchiveFormat.Rar => rar != null,
        _ => false
    };

    // ---------- 格式识别 ----------

    public static ArchiveFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 'P' && data[1] == 'K')
            return ArchiveFormat.Zip;
        if (data.Length >= 6 && data[0] == 0x37 && data[1] == 0x7A && data[2] == 0xBC && data[3] == 0xAF && data[4] == 0x27 && data[5] == 0x1C)
            return ArchiveFormat.SevenZip;
        if (data.Length >= 4 && data[0] == 'R' && data[1] == 'a' && data[2] == 'r' && data[3] == '!')
            return ArchiveFormat.Rar;
        return ArchiveFormat.Zip;
    }

    public static string ExtensionOf(ArchiveFormat fmt) => fmt switch
    {
        ArchiveFormat.Zip => ".zip",
        ArchiveFormat.SevenZip => ".7z",
        ArchiveFormat.Rar => ".rar",
        _ => ".zip"
    };

    // ---------- 打包 ----------

    /// <summary>把一批文件打成压缩字节。ZIP 且设了密码时走 7z.exe（AES-256）。</summary>
    public static Task<byte[]> BuildAsync(
        IReadOnlyList<PackItem> items,
        ArchiveFormat fmt,
        int level,
        string? password,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (items.Count == 0) throw new ArgumentException("没有待打包的文件");
        // 整包丢线程池：文件拷贝、ZIP 写入、外部进程全部不占用 UI 线程
        return RunCpuBound(() => BuildAsyncCore(items, fmt, level, password, progress, ct), ct);
    }

    private static byte[] BuildAsyncCore(
        IReadOnlyList<PackItem> items,
        ArchiveFormat fmt,
        int level,
        string? password,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var (stream, path) = BuildToFileCore(items, fmt, level, password, null, progress, ct);
        try
        {
            using (stream)
            {
                using var ms = new MemoryStream();
                stream.Position = 0;
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        finally
        {
            // 内存里已经拿到压缩字节，临时包用完即删（否则每次「生成」都在 %TEMP%\HiddenView 留一份）
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    /// <summary>打包到临时文件，返回（文件流, 路径）。调用方负责释放流与删除文件。</summary>
    public static Task<(FileStream Stream, string Path)> BuildToFileAsync(
        IReadOnlyList<PackItem> items,
        ArchiveFormat fmt,
        int level,
        string? password,
        string? workDir,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (items.Count == 0) throw new ArgumentException("没有待打包的文件");
        return RunCpuBound(() => BuildToFileCore(items, fmt, level, password, workDir, progress, ct), ct);
    }

    private static (FileStream Stream, string Path) BuildToFileCore(
        IReadOnlyList<PackItem> items,
        ArchiveFormat fmt,
        int level,
        string? password,
        string? workDir,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        string dir = workDir ?? Path.Combine(Path.GetTempPath(), "HiddenView");
        Directory.CreateDirectory(dir);
        // 不预创建文件，避免 File.CreateNew / ZipFile.Open(Create) 的 "already exists"
        string staging = Path.Combine(dir, "stage_" + Guid.NewGuid().ToString("N"));
        string outFile = staging + ExtensionOf(fmt);
        Directory.CreateDirectory(staging);

        // 先把「用户视角的条目」展开成「磁盘上的文件 + 包内相对路径」：
        // 文件夹条目递归展开成整棵目录树（保留内部层级），单文件条目原样加入
        var flat = ExpandItems(items);
        if (flat.Count == 0)
            throw new ArgumentException("没有待打包的文件（文件夹里可能是空的）");

        // 条目名规范化 + 冲突保护；目录结构原样保留，
        // 同名不同目录的两个 readme.txt 各占其位，绝不静默覆盖。
        // 冲突有三种：重名文件、新文件挡住已规划的目录、新目录被已有文件挡住 ——
        // 后两种在 staging 里会把 File.Copy / CreateDirectory 直接弄崩，统统改名 (n)
        var stagingPlan = new List<(string Src, string Dest, string Entry)>();
        var usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 已规划的落地文件
        var usedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);    // 已规划的落地目录（祖先链）
        long totalSrcBytes = 0;
        foreach (var it in flat)
        {
            ct.ThrowIfCancellationRequested();
            string rel = NormalizeEntryName(it.EntryName);
            string dest = Path.Combine(staging, rel);

            for (int n = 2; n < 66; n++)
            {
                bool clash = usedFiles.Contains(dest) || usedDirs.Contains(dest)
                    || Ancestors(dest).Any(usedFiles.Contains);
                if (!clash) break;
                string stem = Path.GetFileNameWithoutExtension(rel);
                string parent = Path.GetDirectoryName(rel)!;
                string ext = Path.GetExtension(rel);
                rel = string.IsNullOrEmpty(parent)
                    ? $"{stem} ({n}){ext}"
                    : Path.Combine(parent, $"{stem} ({n}){ext}");
                dest = Path.Combine(staging, rel);
            }

            usedFiles.Add(dest);
            foreach (var a in Ancestors(dest)) usedDirs.Add(a);
            stagingPlan.Add((it.FullPath, dest, rel));
            try { totalSrcBytes += new FileInfo(it.FullPath).Length; } catch { /* 坏文件由压缩阶段报错 */ }
        }

        try
        {
            // 1) 拷贝到 staging，按已复制字节报进度（占整个打包的前 50%）
            long copied = 0;
            foreach (var (src, dest, _) in stagingPlan)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (File.Exists(dest)) File.Delete(dest);
                File.Copy(src, dest);
                try { copied += new FileInfo(src).Length; } catch { }
                if (totalSrcBytes > 0)
                    progress?.Report(0.5 * copied / totalSrcBytes);
            }

            bool encrypt = !string.IsNullOrEmpty(password);

            // 2a) 无密码 ZIP：手写条目，压缩级别精确到 1–9（.NET 的 CompressionLevel
            // 只有 4 档，1-9 滑块会被压成「只有 1 级会变」——这里直接用整数级 deflate）
            if (fmt == ArchiveFormat.Zip && !encrypt)
            {
                using (var fs = File.Create(outFile))
                    WriteZipExact(fs, stagingPlan, level, progress, ct);
            }
            else
            {
                string? tool = fmt switch
                {
                    ArchiveFormat.SevenZip => Find7z(),
                    ArchiveFormat.Rar => FindRar(),
                    _ => Find7z()   // ZIP + 密码也需要 7z
                };
                if (tool == null)
                    throw new InvalidOperationException(fmt == ArchiveFormat.Rar
                        ? "未找到 WinRAR 的 Rar.exe，无法创建 RAR"
                        : "未找到 7-Zip 的 7z.exe，无法创建带密码的 ZIP");

                var args = new StringBuilder();
                if (fmt == ArchiveFormat.SevenZip) args.Append("a -t7z ");
                else if (fmt == ArchiveFormat.Rar) args.Append("a -r ");
                else args.Append("a -tzip -mem=AES256 ");
                args.Append($"-mx={Math.Clamp(level, 0, 9)} ");
                if (encrypt)
                {
                    args.Append($"-p{Quote(password!)} ");
                    if (fmt == ArchiveFormat.SevenZip) args.Append("-mhe=on ");
                }
                args.Append(Quote(outFile)).Append(char.ConvertFromUtf32(32)).Append(Quote(staging + char.ConvertFromUtf32(92) + "*"));

                // 外部进程无法中途报进度：前半 0.5 已由拷贝阶段给出，这里只报 0.5→1 的起止
                progress?.Report(0.5);
                RunSync(tool, args.ToString(), ct);
                if (!File.Exists(outFile)) throw new InvalidOperationException("压缩工具未生成输出文件");
            }

            progress?.Report(1);
            var outpkgStream = new FileStream(outFile, FileMode.Open, FileAccess.Read);
            return (outpkgStream, outFile);
        }
        finally
        {
            // P0-2：无论成功失败都清掉 staging 目录（外进程输出文件仍留给调用方释放后删除）
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    /// <summary>
    /// 把用户条目展开成「磁盘文件 + 包内相对路径」列表：
    /// 条目是文件夹时递归吃掉整棵树（保留内部目录层级，根名 = 文件夹条目名）。
    /// </summary>
    public static List<PackItem> ExpandItems(IReadOnlyList<PackItem> items)
    {
        var flat = new List<PackItem>();
        foreach (var it in items)
        {
            if (!it.IsFolder || !Directory.Exists(it.FullPath))
            {
                flat.Add(it);
                continue;
            }
            string root = NormalizeEntryName(it.EntryName);
            foreach (var f in Directory.EnumerateFiles(it.FullPath, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(it.FullPath, f);
                flat.Add(new PackItem(f, string.IsNullOrEmpty(root) ? rel : root + char.ConvertFromUtf32(92) + rel));
            }
        }
        return flat;
    }

    /// <summary>条目名里的反斜杠换成斜杠后的 ZIP 显示名（UTF-8 字节数按这个算）。</summary>
    private static string UnicodeNameOf(string entry) => entry.Replace(char.ConvertFromUtf32(92)[0], char.ConvertFromUtf32(47)[0]);

    /// <summary>自底向上枚举目录祖先链（staging 冲突检测用）。</summary>
    private static IEnumerable<string> Ancestors(string path)
    {
        for (var d = Path.GetDirectoryName(path); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
            yield return d;
    }

    // ── 手写 ZIP（精确压缩级别）──

    private static readonly uint[] CrcTable = BuildCrcTable();
    private static ReadOnlySpan<byte> SigLocalFile => new byte[] { 0x50, 0x4B, 0x03, 0x04 };
    private static ReadOnlySpan<byte> SigCentralDir => new byte[] { 0x50, 0x4B, 0x01, 0x02 };
    private static ReadOnlySpan<byte> SigEocd => new byte[] { 0x50, 0x4B, 0x05, 0x06 };
    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    /// <summary>流式 CRC-32（ZIP 使用的 IEEE 多项式）。</summary>
    private static uint Crc32(uint crc, ReadOnlySpan<byte> b)
    {
        crc ^= 0xFFFFFFFFu;
        foreach (var x in b) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static (ushort Time, ushort Date) DosStamp()
    {
        // 固定时间戳：同样输入 → 同样输出，便于复现与测试
        return ((ushort)((12 << 11) | (0 << 5) | 0), (ushort)(((2020 - 1980) << 9) | (1 << 5) | 1));
    }

    /// <summary>
    /// 手写标准 ZIP：本地文件头（大小/CRC 写完回填）+ 条目数据 + 中央目录 + EOCD。
    /// 压缩级别用整数 0–9：0 = 原样存储（Stored），1–9 = 对应 deflate 级别 ——
    /// 每一级都真实改变输出，不再像 CompressionLevel 那样把 1-9 压成 4 档。
    /// 结构完全遵循 APPNOTE，.NET / 7-Zip / 资源管理器均严格可读。
    /// </summary>
    private static void WriteZipExact(
        Stream outStream,
        List<(string Src, string Dest, string Entry)> plan,
        int level,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        int lv = Math.Clamp(level, 0, 9);
        bool store = lv == 0;
        (ushort dt, ushort dd) = DosStamp();
        var cdBuf = new MemoryStream();          // 中央目录
        void WI(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        void W16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }

        // 固定 64KB 缓冲：读源、算 CRC、喂压缩流一次完成
        var buf = new byte[65536];

        for (int i = 0; i < plan.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (src, _, entryRaw) = plan[i];
            string name = UnicodeNameOf(NormalizeEntryName(entryRaw));
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            const ushort flags = 0x0800;                                  // bit11：条目名为 UTF-8
            ushort method = store ? (ushort)0 : (ushort)8;

            long headerPos = outStream.Position;
            // 本地文件头（30 字节）+ 名称；CRC / 大小先写 0，写完数据回来回填
            outStream.Write(SigLocalFile);
            W16(outStream, 20); W16(outStream, flags); W16(outStream, method);
            W16(outStream, dt); W16(outStream, dd);
            long crcPos = outStream.Position; WI(outStream, 0);
            long compPos = outStream.Position; WI(outStream, 0);
            long rawPos = outStream.Position; WI(outStream, 0);
            W16(outStream, (ushort)nameBytes.Length); W16(outStream, 0);
            outStream.Write(nameBytes);

            long dataPos = outStream.Position;
            uint crc = 0;
            long rawSize = 0;
            if (store)
            {
                using var srcFs = File.OpenRead(src);
                int n;
                while ((n = srcFs.Read(buf, 0, buf.Length)) > 0)
                {
                    crc = Crc32(crc, buf.AsSpan(0, n));
                    outStream.Write(buf, 0, n);
                    rawSize += n;
                }
            }
            else
            {
                using var srcFs = File.OpenRead(src);
                using var ds = new DeflateStream(outStream, new ZLibCompressionOptions { CompressionLevel = lv }, leaveOpen: true);
                int n;
                while ((n = srcFs.Read(buf, 0, buf.Length)) > 0)
                {
                    crc = Crc32(crc, buf.AsSpan(0, n));
                    ds.Write(buf, 0, n);
                    rawSize += n;
                }
            }
            long compSize = outStream.Position - dataPos;
            long endPos = outStream.Position;

            // 回填本地头里的 CRC / 压缩大小 / 原始大小
            outStream.Position = crcPos; WI(outStream, crc);
            outStream.Position = compPos; WI(outStream, (uint)compSize);
            outStream.Position = rawPos; WI(outStream, (uint)rawSize);
            outStream.Position = endPos;

            // 中央目录条目（46 字节定长头 + 名称）
            cdBuf.Write(SigCentralDir);
            W16(cdBuf, 20); W16(cdBuf, 20); W16(cdBuf, flags); W16(cdBuf, method);
            W16(cdBuf, dt); W16(cdBuf, dd);
            WI(cdBuf, crc); WI(cdBuf, (uint)compSize); WI(cdBuf, (uint)rawSize);
            W16(cdBuf, (ushort)nameBytes.Length);
            W16(cdBuf, 0); W16(cdBuf, 0); W16(cdBuf, 0); W16(cdBuf, 0);   // extra / comment / 磁盘号 / 内部属性
            WI(cdBuf, 0);                              // 外部属性
            WI(cdBuf, (uint)headerPos);                // 本地头偏移
            cdBuf.Write(nameBytes);

            progress?.Report(0.5 + 0.5 * (i + 1) / plan.Count);
        }

        // 中央目录 + EOCD
        long cdStart = outStream.Position;
        cdBuf.Position = 0;
        cdBuf.CopyTo(outStream);
        long cdSize = outStream.Position - cdStart;
        outStream.Write(SigEocd);
        W16(outStream, 0); W16(outStream, 0);
        W16(outStream, (ushort)plan.Count); W16(outStream, (ushort)plan.Count);
        WI(outStream, (uint)cdSize); WI(outStream, (uint)cdStart);
        W16(outStream, 0);
    }

    /// <summary>条目名规范化：统一反斜杠、去盘符、丢 . / .. 段与非法字符，
    /// 既保留目录结构又杜绝 Zip Slip 式越界条目。</summary>
    private static string NormalizeEntryName(string name)
    {
        string n = name.Replace(char.ConvertFromUtf32(47)[0], char.ConvertFromUtf32(92)[0]).Trim().TrimStart(char.ConvertFromUtf32(92)[0]);
        int colon = n.IndexOf(char.ConvertFromUtf32(58));
        if (colon is >= 0 and <= 2) n = n[(colon + 1)..].TrimStart(char.ConvertFromUtf32(92)[0]);

        var invalid = Path.GetInvalidFileNameChars();
        char sep = (char)92;
        char under = (char)95;
        var parts = n.Split(sep, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => new string(p.ToCharArray().Select(c => invalid.Contains(c) ? under : c).ToArray()))
            .Where(p => p != "." && p != "..")
            .ToArray();

        return parts.Length == 0 ? "unnamed" : string.Join(sep, parts);
    }
    /// <summary>估算取样上限：单文件最多取 4MB 压一遍，全局最多取 48MB。
    /// 取样之外的文件按已采样的整体压缩比外推——预览响应时间是毫秒级，而不是把 800MB 真压两遍。</summary>
    private const int EstimateSamplePerFile = 4 << 20;
    private const long EstimateSampleBudget = 48L << 20;

    /// <summary>
    /// 估算按指定等级打包后的大小（内存 deflate，不落盘、不起进程）。
    /// 小文件精确压；大文件取首/中/尾三段取样后按比例外推。
    /// </summary>
    public static long EstimateZipSize(IReadOnlyList<PackItem> items, int level, CancellationToken ct = default)
        => EstimateZipSizes(items, level, ct).Size;

    /// <summary>一次采样同时估算当前等级与上一级：两者共用同一份取样数据，不重复读盘。</summary>
    public static (long Size, long Prev) EstimateZipSizes(IReadOnlyList<PackItem> items, int level, CancellationToken ct = default)
    {
        int lv = Math.Clamp(level, 0, 9);
        bool wantPrev = lv >= 2;
        long total = 22, prevTotal = 22;   // EOCD
        double sampledRaw = 0, sampledCur = 0, sampledPrev = 0;
        long budgetLeft = EstimateSampleBudget;

        foreach (var it in ExpandItems(items))
        {
            ct.ThrowIfCancellationRequested();
            long raw;
            try { raw = new FileInfo(it.FullPath).Length; } catch { continue; }

            string entry = NormalizeEntryName(it.EntryName);
            long overhead = 30 + 46 + System.Text.Encoding.UTF8.GetByteCount(UnicodeNameOf(entry)) * 2;

            // 0 级 = 原样存储（Stored），与真实打包一致：不走 deflate
            if (lv <= 0)
            {
                total += raw + overhead;
                continue;
            }

            double curRatio, prevRatio;
            if (raw == 0)
            {
                curRatio = prevRatio = 0;
            }
            else if (raw <= EstimateSamplePerFile && raw <= budgetLeft)
            {
                byte[] data;
                try { data = File.ReadAllBytes(it.FullPath); } catch { continue; }
                budgetLeft -= data.Length;
                long c = DeflateSize(data, lv);
                long p = wantPrev ? DeflateSize(data, lv - 1) : 0;
                sampledRaw += data.Length; sampledCur += c; sampledPrev += p;
                curRatio = (double)c / data.Length;
                prevRatio = wantPrev ? (double)p / data.Length : curRatio;
            }
            else if (budgetLeft > 0)
            {
                int take = (int)Math.Min(EstimateSamplePerFile, budgetLeft);
                byte[] sample = ReadSample(it.FullPath, raw, take, ct);
                if (sample.Length == 0) continue;
                budgetLeft -= sample.Length;
                long c = DeflateSize(sample, lv);
                long p = wantPrev ? DeflateSize(sample, lv - 1) : 0;
                sampledRaw += sample.Length; sampledCur += c; sampledPrev += p;
                curRatio = (double)c / sample.Length;
                prevRatio = wantPrev ? (double)p / sample.Length : curRatio;
            }
            else
            {
                curRatio = sampledRaw > 0 ? sampledCur / sampledRaw : 1.0;
                prevRatio = wantPrev ? (sampledRaw > 0 ? sampledPrev / sampledRaw : 1.0) : curRatio;
            }

            total += (long)Math.Round(raw * curRatio) + overhead;
            if (wantPrev) prevTotal += (long)Math.Round(raw * prevRatio) + overhead;
        }

        return (total, wantPrev ? prevTotal : 0);
    }

    /// <summary>7Z 预估取样上限：单文件 2MB、全局 16MB（LZMA2 比 deflate 慢，取样小一点保证拖动滑块时预览跟手）。</summary>
    private const int Estimate7zPerFile = 2 << 20;
    private const long Estimate7zBudget = 16L << 20;

    /// <summary>
    /// 估算按指定等级打 7Z（LZMA2）后的大小：把取样文件拼进临时目录，真实跑 7z.exe。
    /// 两遍：非 solid 一遍拿**每个文件各自的**压缩后大小（大文件按比例外推），
    /// 再 solid 一遍拿整包长度算跨文件共享收益系数 k = solid / 非solid。
    /// 只汇总一个全局比例会把「不可压的大文件」和「极好压的小文件」混在一起，
    /// 混合数据上误差能到 30%（实测），所以按文件外推。当前级 + 上一级各跑一遍。
    /// 返回 (当前级估计, 上一级估计)；等级 &lt; 2 时上一级为 0。
    /// </summary>
    public static (long Size, long Prev) EstimateSevenZipSizes(
        IReadOnlyList<PackItem> items, int level, string sevenZipExe, CancellationToken ct = default)
    {
        int lv = Math.Clamp(level, 0, 9);
        bool wantPrev = lv >= 2;
        var flat = ExpandItems(items);

        long totalRaw = 0, overhead = 32;
        foreach (var it in flat)
        {
            try { totalRaw += new FileInfo(it.FullPath).Length; } catch { continue; }
            string entry = NormalizeEntryName(it.EntryName);
            overhead += 16 + System.Text.Encoding.UTF8.GetByteCount(UnicodeNameOf(entry));
        }
        // 0 级 = -mx=0 仅存储：原样大小 + 头开销
        if (lv <= 0) return (totalRaw + overhead, 0);

        string root = Path.Combine(Path.GetTempPath(), "HiddenView", "est_" + Guid.NewGuid().ToString("N"));
        string sampleDir = Path.Combine(root, "s");
        try
        {
            Directory.CreateDirectory(sampleDir);
            long budgetLeft = Estimate7zBudget;
            int idx = 0;
            // 样本序号 → (原始文件大小, 实际取样字节数)：外推每个原件用
            var meta = new Dictionary<string, (long Raw, long Sample)>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in flat)
            {
                ct.ThrowIfCancellationRequested();
                if (budgetLeft <= 0) break;
                long raw;
                try { raw = new FileInfo(it.FullPath).Length; } catch { continue; }
                if (raw <= 0) continue;

                string name = "f" + idx + ".bin";
                string dst = Path.Combine(sampleDir, name);
                long got;
                if (raw <= Estimate7zPerFile && raw <= budgetLeft)
                {
                    try { File.Copy(it.FullPath, dst, true); } catch { continue; }
                    got = raw;
                }
                else
                {
                    int take = (int)Math.Min(Estimate7zPerFile, budgetLeft);
                    byte[] sample = ReadSample(it.FullPath, raw, take, ct);
                    if (sample.Length == 0) continue;
                    File.WriteAllBytes(dst, sample);
                    got = sample.Length;
                }
                budgetLeft -= got;
                meta[name] = (raw, got);
                idx++;
            }

            if (meta.Count == 0) return (totalRaw + overhead, 0);

            long cur = Estimate7zOneLevel(sevenZipExe, sampleDir, root, lv, meta, ct);
            long prev = wantPrev ? Estimate7zOneLevel(sevenZipExe, sampleDir, root, lv - 1, meta, ct) : 0;
            return (cur + overhead, wantPrev ? prev + overhead : 0);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 7z 跑失败（被杀/权限/损坏）：退回原始大小，不影响主流程
            return (totalRaw + overhead, 0);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>一个等级的估算：非 solid 逐文件取 packed，再 solid 取整包比例 k。</summary>
    private static long Estimate7zOneLevel(
        string exe, string sampleDir, string root, int lv,
        Dictionary<string, (long Raw, long Sample)> meta, CancellationToken ct)
    {
        // 1) 非 solid：每个样本文件各自的 Packed Size
        string nsFile = Path.Combine(root, "ns" + lv + ".7z");
        var (nsLen, packed) = Run7zSample(exe, sampleDir, nsFile, lv, solid: false, ct);

        long scaled = 0;
        foreach (var (name, (raw, sample)) in meta)
        {
            long p = packed.TryGetValue(name, out long v) ? v : sample;   // 没列出来就当没压动
            scaled += (long)Math.Round(raw * ((double)p / sample));
        }

        // 2) solid：跨文件共享收益系数 k（同样本两遍压缩，较慢但只在取样上跑）
        string sFile = Path.Combine(root, "s" + lv + ".7z");
        var (sLen, _) = Run7zSample(exe, sampleDir, sFile, lv, solid: true, ct);

        double k = nsLen > 0 ? (double)sLen / nsLen : 1.0;
        if (k <= 0 || k > 1.05) k = 1.0;
        return (long)Math.Round(scaled * k);
    }

    /// <summary>对取样目录真实跑一遍 7z，返回 (.7z 长度, 非 solid 时每文件 Packed Size) 并删掉临时包。</summary>
    private static (long Length, Dictionary<string, long> Packed) Run7zSample(
        string exe, string sampleDir, string outFile, int lv, bool solid, CancellationToken ct)
    {
        string args = $"a -t7z -mx={Math.Clamp(lv, 0, 9)} {(solid ? "" : "-ms=off ")}-mhe=off -bso0 -bsp0 -bd -y "
            + Quote(outFile) + " " + Quote(Path.Combine(sampleDir, "*"));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 7z.exe");
        // 取消（滑块又动了/文件变了）→ 立刻杀掉 7z，别让旧估算占着 CPU
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0)
            throw new InvalidOperationException("7z 取样失败: " + Truncate(se.GetAwaiter().GetResult(), 200));
        _ = so;

        long len = new FileInfo(outFile).Length;
        var packed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (!solid)
        {
            // 7z l -slt 的每文件块：Path = ... / Size = ... / Packed Size = ...
            var (_, listing, _) = RunSync(exe, "l -slt " + Quote(outFile), ct);
            string? curName = null;
            long curPacked = -1;
            void Flush()
            {
                if (curName != null && curPacked >= 0) packed[curName] = curPacked;
                curName = null; curPacked = -1;
            }
            foreach (var rawLine in listing.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    Flush();
                    curName = Path.GetFileName(line[7..].Trim());
                    // 首行是压缩包自身
                    if (curName.Equals(Path.GetFileName(outFile), StringComparison.OrdinalIgnoreCase)) curName = null;
                }
                else if (line.StartsWith("Packed Size = ", StringComparison.Ordinal))
                {
                    var s = line[14..].Trim();
                    if (long.TryParse(s, out long v)) curPacked = v;
                }
            }
            Flush();
        }
        try { File.Delete(outFile); } catch { }
        return (len, packed);
    }

    /// <summary>把数据压一遍只为量长度（与 WriteZipExact 同一压缩通路）。</summary>
    private static long DeflateSize(byte[] data, int level)
    {
        using var dst = new MemoryStream();
        using (var ds = new DeflateStream(dst, new ZLibCompressionOptions { CompressionLevel = Math.Clamp(level, 1, 9) }, leaveOpen: true))
            ds.Write(data, 0, data.Length);
        return dst.Length;
    }

    /// <summary>大文件取样：首 / 中 / 尾三段拼接，最多 take 字节。</summary>
    private static byte[] ReadSample(string path, long len, int take, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (len <= take) return File.ReadAllBytes(path);
            int seg = take / 3, last = take - seg * 2;
            var buf = new byte[take];
            using var fs = File.OpenRead(path);
            int filled = 0;
            foreach (var (off, want) in new[] { (0L, seg), ((len - seg) / 2, seg), (len - last, last) })
            {
                fs.Position = off;
                int got = 0;
                while (got < want)
                {
                    int n = fs.Read(buf, filled + got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                filled += got;
                if (got < want) break;
            }
            if (filled == buf.Length) return buf;
            Array.Resize(ref buf, filled);
            return buf;
        }
        catch { return Array.Empty<byte>(); }
    }
    // ---------- 解压 ----------

    /// <summary>解压压缩字节到目标目录。zip 用 .NET 或 7z；7z/rar 走外部工具。</summary>
    public static Task<int> ExtractAsync(
        byte[] archiveBytes,
        ArchiveFormat fmt,
        string? password,
        string outDir,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        RunCpuBound(() => ExtractCore(archiveBytes, fmt, password, outDir, progress, ct), ct);

    private static int ExtractCore(
        byte[] archiveBytes,
        ArchiveFormat fmt,
        string? password,
        string outDir,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        string fullOutDir = Path.GetFullPath(outDir);

        if (fmt == ArchiveFormat.Zip && string.IsNullOrEmpty(password))
        {
            using var ms = new MemoryStream(archiveBytes);
            using var za = new ZipArchive(ms, ZipArchiveMode.Read);
            int count = 0;
            int total = za.Entries.Count;
            foreach (var entry in za.Entries)
            {
                ct.ThrowIfCancellationRequested();
                // Zip Slip 防护：条目拼出的绝对路径必须留在目标目录内
                string dest = Path.GetFullPath(Path.Combine(fullOutDir, entry.FullName));
                if (!dest.StartsWith(fullOutDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"压缩包含非法路径条目：{entry.FullName}");

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using var es = entry.Open();
                using var fs = File.Create(dest);
                es.CopyTo(fs);
                count++;
                progress?.Report(Math.Min(1.0, (double)count / Math.Max(1, total)));
            }
            progress?.Report(1);
            return count;
        }

        string? tool = fmt == ArchiveFormat.Zip ? Find7z() : (fmt == ArchiveFormat.Rar ? FindRar() : Find7z());
        if (tool == null)
            throw new InvalidOperationException(fmt == ArchiveFormat.Rar
                ? "未找到 WinRAR 的 Rar.exe，无法解压 RAR"
                : "未找到 7-Zip 的 7z.exe，无法解压带密码或 7Z 压缩包");

        Directory.CreateDirectory(outDir);
        // 临时目录要先建好：新机器上用户可能没做过「生成」就直接解包，%TEMP%\HiddenView 尚不存在
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "HiddenView"));
        string tmp = Path.Combine(Path.GetTempPath(), "HiddenView",
            "_hv_" + Guid.NewGuid().ToString("N") + ExtensionOf(fmt));
        File.WriteAllBytes(tmp, archiveBytes);
        try
        {
            var args = new StringBuilder("x -y ");
            args.Append($"-o{Quote(outDir)} ");
            if (!string.IsNullOrEmpty(password)) args.Append($"-p{Quote(password!)} ");
            args.Append(Quote(tmp));
            var (exit, _, stderr) = RunSync(tool, args.ToString(), ct);

            if (exit != 0)
            {
                string combined = stderr ?? string.Empty;
                if (combined.Contains("Wrong password", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("Can not open file as archive", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("Data error", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("CRC failed", StringComparison.OrdinalIgnoreCase)
                    || exit == 2)
                    throw new InvalidOperationException("解压失败：密码错误或文件损坏");
                throw new InvalidOperationException($"解压失败（外部工具退出码 {exit}）：{Truncate(combined, 120)}");
            }

            int count = Directory.EnumerateFiles(fullOutDir, "*", SearchOption.AllDirectories).Count();
            progress?.Report(1);
            return count;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
    // ---------- 外部进程 ----------

    /// <summary>同步执行外部工具（调用方已在 Task.Run 里，阻塞无妨）。
/// 返回 (退出码, stdout, stderr)；非零退出码不抛，由调用方映射友好消息。</summary>
    private static (int Exit, string Stdout, string Stderr) RunSync(string exe, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动外部工具");
        // 取消时直接杀掉外部工具，否则关闭窗口/中途取消要等 7z 干完
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        string so = p.StandardOutput.ReadToEnd();
        string se = p.StandardError.ReadToEnd();
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, so, se);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>给进程参数加引号（含空格/引号安全）。</summary>
    private static string Quote(string s)
    {
        if (string.IsNullOrEmpty(s)) return "\"\"";
        if (!s.Contains(' ') && !s.Contains('"')) return s;
        return "\"" + s.Replace("\"", "\\\"") + "\"";
    }
}