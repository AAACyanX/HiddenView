using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImgZip.Services;

public static class ImageHelper
{
    private static readonly string[] SupportedExtensions =
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };


    /// <summary>字节数组是否是 PNG。</summary>
    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    /// <summary>字节头是否是 MP4/MOV/M4V（ISO-BMFF：偏移 4 起为 "ftyp"）。</summary>
    public static bool IsMp4(ReadOnlySpan<byte> head) => ImageArchiveService.IsMp4(head);

    /// <summary>文件头是否为可作封面的视频（读前 12 字节，不依赖扩展名）。</summary>
    public static bool IsVideoFile(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[12];
            using var fs = File.OpenRead(path);
            return fs.Read(head) >= 12 && IsMp4(head);
        }
        catch { return false; }
    }

    /// <summary>
    /// 用 Windows Shell（资源管理器同款缩略图管线，走系统媒体解码器）取视频首帧。
    /// Shell 的缩略图提供程序对线程套间敏感，放到独立 STA 线程里做，超时放弃退回 null——
    /// 预览失败不影响打包（视频原样进容器）。
    /// </summary>
    public static BitmapSource? LoadVideoThumbnail(string path, int px = 256)
    {
        // 进程内首次调用要初始化系统媒体缩略图解码器，冷启动可能超过 8 秒（实测会超）。
        // 超时不等于文件不可预览：线程正常结束但没图才是真不可预览，那种情况不重试。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            BitmapSource? got = null;
            var th = new Thread(() => got = ShellThumb(path, px));
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            try { th.Start(); }
            catch { return null; }

            th.Join(TimeSpan.FromSeconds(attempt == 0 ? 8 : 15));
            if (!th.IsAlive) return got;   // 正常收工：有就返回，没有就是取不到
        }
        return null;                       // 两次都超时，交给调用方按「无预览」处理
    }

    private static BitmapSource? ShellThumb(string path, int px)
    {
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            var size = new SIZE { cx = px, cy = px };
            // BIGGERSIZEOK(0x1) | THUMBNAILONLY(0x4)：只要真实缩略图，宁可大不小
            if (factory.GetImage(size, SIIGBF.BIGGER_SIZEOK | SIIGBF.THUMBNAILONLY, out hbmp) != 0 || hbmp == IntPtr.Zero)
                return null;
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally { if (hbmp != IntPtr.Zero) DeleteObject(hbmp); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [Flags]
    private enum SIIGBF { RESIZE_TOFIT = 0x0, BIGGER_SIZEOK = 0x1, SPACE_FILL = 0x2, THUMBNAILONLY = 0x4, IN_CACHE_ONLY = 0x8, ONLY_FROM_FILE = 0x10 }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    /// <summary>把任意受支持格式的图片字节统一转成 PNG 字节。</summary>
    public static byte[] ToPngBytes(byte[] bytes)
    {
        if (IsPng(bytes)) return bytes;

        using var ms = new MemoryStream(bytes);
        var frame = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(frame));
        using var outpkg = new MemoryStream();
        png.Save(outpkg);
        return outpkg.ToArray();
    }

    /// <summary>从字节加载 BitmapImage。
    /// 必须走 BeginInit/EndInit 并把流持有到 EndInit，否则延迟加载时流已被 GC。</summary>
    public static BitmapImage LoadBitmapImageFromBytes(byte[] bytes)
    {
        var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = ms;
        bmp.CacheOption = BitmapCacheOption.OnLoad;   // 立即读入内存，之后不再依赖流
        bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bmp.EndInit();
        if (bmp.CanFreeze) bmp.Freeze();              // 冻结后跨线程安全
        ms.Dispose();
        return bmp;
    }

    /// <summary>从文件加载封面缩略图。</summary>
    public static BitmapImage LoadCoverPreview(string path) =>
        LoadBitmapImageFromBytes(File.ReadAllBytes(path));
}