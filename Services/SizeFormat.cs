using System;

/// <summary>字节大小的友好格式化。</summary>
public static class SizeFormat
{
    /// <summary>把字节数格式化为 B / KB / MB / GB。</summary>
    public static string Human(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return bytes + " B";

        double v = bytes / 1024.0;
        if (v < 1024) return v.ToString("0.#") + " KB";

        v /= 1024.0;
        if (v < 1024) return v.ToString("0.##") + " MB";

        v /= 1024.0;
        return v.ToString("0.##") + " GB";
    }

    public static string Human(double bytes) => Human((long)Math.Round(bytes));

    /// <summary>
    /// 预估专用：KB 保留 2 位小数。压缩等级相邻档的真实产物可能只差几百字节，
    /// 1 位小数会被四舍五入吞掉，这里提高显示精度让变化可见。
    /// </summary>
    public static string Precise(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return bytes + " B";

        double v = bytes / 1024.0;
        if (v < 1024) return v.ToString("0.##") + " KB";

        v /= 1024.0;
        if (v < 1024) return v.ToString("0.###") + " MB";

        return (v / 1024.0).ToString("0.###") + " GB";
    }
}