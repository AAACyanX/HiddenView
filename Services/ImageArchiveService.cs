using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImgZip.Services;

/// <summary>伪装包的构成信息。</summary>
public sealed record PackageInfo(long CoverLength, long DataLength, ArchiveFormat Format);

public static class ImageArchiveService
{
    public const int PngSignatureLength = 8;

    private static ReadOnlySpan<byte> PngSig =>
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>字节头是否是 ISO-BMFF 视频（MP4 / MOV / M4V：偏移 4 起为 "ftyp"）。</summary>
    public static bool IsMp4(ReadOnlySpan<byte> head) =>
        head.Length >= 12 &&
        head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p';

    /// <summary>
    /// 流式扫描封面容器，返回其后（压缩数据起点）的文件偏移。
    /// PNG：找 IEND（校验长度字段为 0）；MP4/MOV：遍历顶层 box 链，链尾即追加点
    /// （播放器只认 box 链范围内的数据，尾部追加字节被忽略——同 SFX 原理）。
    /// </summary>
    public static long FindArchiveStart(Stream stream)
    {
        if (!stream.CanSeek) throw new InvalidOperationException("stream must be seekable");
        long origin = stream.Position;
        try
        {
            Span<byte> sig = stackalloc byte[12];
            if (!FillAt(stream, 0, sig)) throw new InvalidDataException("文件太小");

            if (sig[..8].SequenceEqual(PngSig)) return FindPngEnd(stream);
            if (IsMp4(sig)) return FindMp4End(stream);
            throw new InvalidDataException("不是合法的 PNG / MP4 伪装包");
        }
        finally
        {
            if (stream.CanSeek) stream.Position = origin;
        }
    }

    private static long FindPngEnd(Stream stream)
    {
        stream.Position = 8;
        Span<byte> header = stackalloc byte[8];
        while (true)
        {
            header.Clear();
            if (!Fill(stream, header)) throw new InvalidDataException("PNG 分块头不完整");
            uint len = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            string type = Encoding.ASCII.GetString(header[4..]);

            if (type == "IEND")
            {
                if (len != 0) throw new InvalidDataException("IEND 分块长度异常");
                // 跳过 4 字节 CRC，其后即压缩数据
                return stream.Position + 4;
            }

            if (len > 0x7FFFFFFF) throw new InvalidDataException("PNG 分块长度异常");
            stream.Seek(len + 4, SeekOrigin.Current);
        }
    }

    /// <summary>遍历顶层 box 链。链尾若正好是压缩包签名则返回其起点；
    /// 走到文件末尾仍无签名 → 返回长度（调用方报「没有隐藏数据」）。</summary>
    private static long FindMp4End(Stream stream)
    {
        long len = stream.Length;
        long pos = 0;
        Span<byte> hdr = stackalloc byte[8];   // CA2014：循环外一次性分配
        while (pos + 8 <= len)
        {
            if (LooksLikeArchiveAt(stream, pos, len)) return pos;

            if (!FillAt(stream, pos, hdr)) break;
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            long headerLen = 8;
            long size;
            if (size32 == 1)
            {
                if (pos + 16 > len) throw new InvalidDataException("MP4 分块头不完整");
                if (!FillAt(stream, pos + 8, hdr)) throw new InvalidDataException("MP4 分块头不完整");
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr);
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                if (!IsEofExtendingBox(hdr[4..8])) break;   // 零填充垃圾：box 链到此为止
                // 合法 size=0 尾块声明延伸到文件末尾——本程序打包时会改写为显式长度，
                // 走到这里说明是外部文件，无法在其后区分「媒体 vs 隐藏数据」
                throw new InvalidDataException("MP4 分块声明延伸到文件末尾，无法定位隐藏数据");
            }
            else size = size32;

            if (size < headerLen || pos + size > len)
                throw new InvalidDataException("MP4 结构异常：分块长度越界或损坏");
            pos += size;
        }
        // 链尾有归档签名才认作压缩段起点，否则视为无隐藏数据
        return LooksLikeArchiveAt(stream, pos, len) ? pos : len;
    }

    /// <summary>规范里允许 size=0（延伸到文件末尾）的顶层 box 类型。</summary>
    private static bool IsEofExtendingBox(ReadOnlySpan<byte> type) =>
        type.SequenceEqual("mdat"u8) || type.SequenceEqual("free"u8) ||
        type.SequenceEqual("idat"u8) || type.SequenceEqual("mfrl"u8);

    private static bool LooksLikeArchiveAt(Stream s, long pos, long len)
    {
        Span<byte> m = stackalloc byte[8];
        int n = ReadAt(s, pos, m, len);
        if (n >= 4 && m[0] == 'P' && m[1] == 'K') return true;
        if (n >= 6 && m[0] == 0x37 && m[1] == 0x7A && m[2] == 0xBC && m[3] == 0xAF) return true;
        if (n >= 4 && m[0] == 'R' && m[1] == 'a' && m[2] == 'r' && m[3] == '!') return true;
        return false;
    }

    /// <summary>
    /// 把 MP4/MOV 规整成「可安全追加压缩包」的形态：
    /// 校验顶层 box 链、把 size=0 的尾块改写为显式长度、截掉链尾之后的垃圾字节。
    /// 返回数组的末尾就是压缩段拼接点，之后 FindMp4End 能确定性地走回同一位置。
    /// </summary>
    public static byte[] PrepareMp4Cover(byte[] video)
    {
        if (!IsMp4(video)) throw new InvalidOperationException("不是 MP4/MOV 视频（缺 ftyp 头）");
        long len = video.Length;
        long pos = 0;
        byte[]? patched = null;
        while (pos + 8 <= len)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(video.AsSpan((int)pos, 4));
            long headerLen = 8;
            long size;
            if (size32 == 1)
            {
                if (pos + 16 > len) throw new InvalidOperationException("MP4 分块头不完整");
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(video.AsSpan((int)pos + 8, 8));
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                // size=0 仅对「可延伸到文件末尾」的类型合法（mdat/free/idat/mfrl）；
                // 否则这 4 个零字节是链尾垃圾，到此为止、后面截掉
                if (!IsEofExtendingBox(video.AsSpan((int)pos + 4, 4))) break;
                size = len - pos;
                if (size > uint.MaxValue - 1)
                    throw new InvalidOperationException("MP4 单块超过 4GB，无法作为封面");
                patched ??= (byte[])video.Clone();
                BinaryPrimitives.WriteUInt32BigEndian(patched.AsSpan((int)pos, 4), (uint)size);
                pos += size;
                break;   // size=0 只能出现在链尾
            }
            else size = size32;

            if (size < headerLen || pos + size > len)
                throw new InvalidOperationException("MP4 分块长度异常，文件可能损坏");
            pos += size;
        }
        if (pos == 0) throw new InvalidOperationException("MP4 结构无法解析");

        var result = patched ?? video;
        if (pos < result.LongLength) Array.Resize(ref result, (int)pos);
        return result;
    }

    private static int ReadAt(Stream s, long pos, Span<byte> buffer, long maxLen)
    {
        s.Position = pos;
        int avail = (int)Math.Min(buffer.Length, maxLen - pos);
        if (avail <= 0) return 0;
        return s.Read(buffer[..avail]);
    }

    private static bool FillAt(Stream stream, long pos, Span<byte> buffer)
    {
        stream.Position = pos;
        return Fill(stream, buffer);
    }

    private static bool Fill(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    /// <summary>拼接：PNG 封面在前，压缩数据在后。</summary>
    public static byte[] CreatePackage(byte[] coverBytes, byte[] archiveBytes)
    {
        ArgumentNullException.ThrowIfNull(coverBytes);
        ArgumentNullException.ThrowIfNull(archiveBytes);

        // ZIP 的中央目录偏移默认相对“ZIP 自身起点”。前置封面后，严格读取器
        // （Windows 资源管理器、.NET ZipArchive）会按文件绝对位置去找，落进 PNG 区
        // →“文件损坏”。这里把偏移重基成文件绝对值（自解压式写法），
        // 宽容读取器（MT管理器 / 7z）两种写法都能读。
        byte[]? rebased = TryRebaseZipOffsets(archiveBytes, coverBytes.Length);

        var outpkg = new byte[coverBytes.Length + (rebased?.Length ?? archiveBytes.Length)];
        Buffer.BlockCopy(coverBytes, 0, outpkg, 0, coverBytes.Length);
        Buffer.BlockCopy(rebased ?? archiveBytes, 0, outpkg, coverBytes.Length, (rebased?.Length ?? archiveBytes.Length));
        return outpkg;
    }

    // ── ZIP 偏移重基（相对 ZIP 起点 ↔ 文件绝对位置） ──

    /// <summary>
    /// 把 ZIP 内所有“本地头偏移 / 中央目录偏移”整体平移 delta。
    /// 非 ZIP 数据或 Zip64 结构原样返回 null（调用方用原始字节）。
    /// </summary>
    private static byte[]? TryRebaseZipOffsets(byte[] zip, long delta, long? cdPosOverride = null)
    {
        if (zip.Length < 22) return null;
        if (!(zip[0] == 'P' && zip[1] == 'K')) return null;   // 只处理 ZIP

        // EOCD：从尾部找签名 PK\x05\x06（允许注释，但 .NET 写的无注释）
        int eocd = -1;
        for (int i = zip.Length - 22; i >= 0; i--)
            if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 0x05 && zip[i + 3] == 0x06) { eocd = i; break; }
        if (eocd < 0) return null;

        long cdOff = BitConverter.ToUInt32(zip, eocd + 16);
        long cdSize = BitConverter.ToUInt32(zip, eocd + 12);
        long entries = BitConverter.ToUInt16(zip, eocd + 10);
        if (cdOff == 0xFFFFFFFF || cdSize == 0xFFFFFFFF) return null;   // Zip64：不处理

        // CD 物理位置：新建包用存储值（相对 ZIP 起点）；反方向归一化时
        // 存储值已是绝对位置，要由调用方减掉封面长度传进来
        long cdPos = cdPosOverride ?? cdOff;
        if (cdPos < 0 || cdPos + cdSize > zip.Length) return null;

        var copy = (byte[])zip.Clone();

        // EOCD 的中央目录偏移
        WriteU32(copy, eocd + 16, (uint)(cdOff + delta));

        // 逐条目改“本地文件头偏移”（中央目录条目固定 46 字节头 + 变长名称/扩展）
        int pos = (int)cdPos;
        for (long i = 0; i < entries && pos + 46 <= copy.Length; i++)
        {
            if (!(copy[pos] == 0x50 && copy[pos + 1] == 0x4B && copy[pos + 2] == 0x01 && copy[pos + 3] == 0x02))
                return null;                                        // 结构不符，放弃
            long localOff = BitConverter.ToUInt32(copy, pos + 42);
            if (localOff != 0xFFFFFFFF) WriteU32(copy, pos + 42, (uint)(localOff + delta));
            long nameLen = BitConverter.ToUInt16(copy, pos + 28);
            long extraLen = BitConverter.ToUInt16(copy, pos + 30);
            long commentLen = BitConverter.ToUInt16(copy, pos + 32);
            pos += 46 + (int)nameLen + (int)extraLen + (int)commentLen;
        }
        return copy;
    }

    private static void WriteU32(byte[] buf, int off, uint v) =>
        Buffer.BlockCopy(BitConverter.GetBytes(v), 0, buf, off, 4);

    /// <summary>打开伪装包：返回压缩数据段与其格式识别。</summary>
    public static (ArchiveFormat Format, byte[] ArchiveBytes) OpenPackage(string packagePath)
    {
        using var fs = File.OpenRead(packagePath);
        long start = FindArchiveStart(fs);
        fs.Position = start;
        long len = fs.Length - start;
        if (len <= 0) throw new InvalidDataException("压缩包中没有隐藏数据");

        var buf = new byte[len];
        fs.ReadExactly(buf);

        // CreatePackage 把偏移重基成了“文件绝对位置”（封面长度已含在里面）。
        // 自己读 / 导出标准压缩包都需要“相对 ZIP 起点”的写法，这里先检测是哪种
        // 写法再决定是否平移，避免误改坏旧版（相对偏移）伪装包。
        byte[]? normalized = TryNormalizeZipToRelative(buf, start);
        if (normalized != null) buf = normalized;

        return (ArchiveTool.DetectFormat(buf), buf);
    }

    /// <summary>
    /// 检测 ZIP 偏移写法并归一化为“相对 ZIP 起点”：
    /// cdOff + cdSize == EOCD 位置 → 已是相对写法，返回 null 不动；
    /// cdOff - start + cdSize == EOCD 位置 → 重基写法，减回封面长度。
    /// </summary>
    private static byte[]? TryNormalizeZipToRelative(byte[] zip, long start)
    {
        if (zip.Length < 22 || !(zip[0] == 'P' && zip[1] == 'K')) return null;
        int eocd = -1;
        for (int i = zip.Length - 22; i >= 0; i--)
            if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 0x05 && zip[i + 3] == 0x06) { eocd = i; break; }
        if (eocd < 0) return null;
        long cdOff = BitConverter.ToUInt32(zip, eocd + 16);
        long cdSize = BitConverter.ToUInt32(zip, eocd + 12);
        if (cdOff == 0xFFFFFFFF) return null;
        // 相对写法：CD 位置 = cdOff，EOCD 应紧跟其后
        if (cdOff + cdSize == eocd) return null;
        // 绝对写法：减去封面长度即得相对
        if (cdOff - start + cdSize == eocd) return TryRebaseZipOffsets(zip, -start, cdOff - start);
        return null;
    }

    /// <summary>分析伪装包构成：封面长度 / 隐藏数据长度 / 格式。</summary>
    public static PackageInfo Inspect(string packagePath)
    {
        using var fs = File.OpenRead(packagePath);
        long start = FindArchiveStart(fs);
        var format = DetectFormatAt(fs, start);
        return new PackageInfo(start, fs.Length - start, format);
    }

    private static ArchiveFormat DetectFormatAt(FileStream fs, long start)
    {
        Span<byte> magic = stackalloc byte[8];
        fs.Position = start;
        int read = fs.Read(magic);
        if (read >= 4 && magic[0] == 'P' && magic[1] == 'K')
            return ArchiveFormat.Zip;
        if (read >= 6 && magic[0] == 0x37 && magic[1] == 0x7A && magic[2] == 0xBC && magic[3] == 0xAF)
            return ArchiveFormat.SevenZip;
        if (read >= 4 && magic[0] == 'R' && magic[1] == 'a' && magic[2] == 'r' && magic[3] == '!')
            return ArchiveFormat.Rar;
        return ArchiveFormat.Zip;
    }

    /// <summary>把隐藏的压缩段导出为标准压缩包。</summary>
    public static async Task ExportArchiveAsync(string packagePath, string outPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(packagePath);
        long start = FindArchiveStart(fs);
        fs.Position = start;
        await using var outpkg = File.Create(outPath);
        var buffer = new byte[81920];
        long remaining = fs.Length - start;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, remaining);
            n = fs.Read(buffer, 0, n);
            if (n <= 0) break;
            await outpkg.WriteAsync(buffer.AsMemory(0, n), ct);
            remaining -= n;
            progress?.Report(1.0 - remaining / (double)Math.Max(1, fs.Length - start));
        }
    }

    /// <summary>把封面提取为 PNG 文件。</summary>
    public static async Task ExtractCoverAsync(string packagePath, string outPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(packagePath);
        long start = FindArchiveStart(fs);
        fs.Position = 0;
        await using var outpkg = File.Create(outPath);
        var buffer = new byte[81920];
        long remaining = start;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, remaining);
            n = fs.Read(buffer, 0, n);
            if (n <= 0) break;
            await outpkg.WriteAsync(buffer.AsMemory(0, n), ct);
            remaining -= n;
            progress?.Report(1.0 - remaining / (double)Math.Max(1, start));
        }
    }
}