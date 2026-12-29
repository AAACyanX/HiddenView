using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ImageSource = System.Windows.Media.ImageSource;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using ImgZip.Controls;
using ImgZip.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;

namespace ImgZip;

public partial class MainWindow : Window
{
    private enum StatusKind { Idle, Info, Success, Warn, Error }

    /// <summary>列表条目：文件或「一整个文件夹」。文件夹条目只占一格胶囊，
/// 打包时才由 ArchiveTool 递归展开成整棵目录树。</summary>
private sealed record FileEntry(string Name, string SizeText, string FullPath, string RelativePath,
                                    bool IsFolder = false, string Glyph = "");

    /// <summary>Segoe MDL2 文件夹图标码位。</summary>
    private static readonly string FolderGlyph = ((char)0xE8B7).ToString();

    private sealed record BuildReport(long Raw, long Packed, string Path, ArchiveFormat Format, int Level, bool Encrypted);

    private readonly ObservableCollection<FileEntry> _fileEntries = new();
    private readonly ObservableCollection<LegendItem> _legend = new();
    private readonly ObservableCollection<LegendItem> _pkgLegend = new();

    private string? _coverPath;
    private string? _packagePath;
    private ImageSource? _coverPreview;

    // 按当前压缩等级预估的压缩后大小（null = 还没算出来，预览退回原始大小）
    private long? _estimatedArchive;
    // 上一等级的预估：用来回答「调这一级到底有没有用」
    private long? _prevEstimate;
    private CancellationTokenSource? _estimateCts;
    // 列表条目「展开后」的真实文件数与原始总字节（文件夹条目要递归展开才准）
    private int _fileCount;
    private long _rawBytes;
    private ImageSource? _packagePreview;

    private bool _busy;
    private BuildReport? _lastReport;

    private string? _tool7z;
    private string? _toolRar;

    private static readonly Brush BrushCover = Frozen(0x8D, 0xE7, 0xD4);   // 浅青（主色）
    private static readonly Brush BrushData = Frozen(0xFF, 0x4D, 0x5F);    // 赤红
    private static readonly Brush BrushDim = Frozen(0x24, 0x33, 0x35);
    private static readonly Brush BrushAccent = Frozen(0x8D, 0xE7, 0xD4);  // 浅青：选中/完成
    private static readonly Brush BrushSuccess = Frozen(0x4F, 0xE3, 0xC1);
    private static readonly Brush BrushWarn = Frozen(0xF5, 0xB8, 0x4A);
    private static readonly Brush BrushDanger = Frozen(0xFF, 0x4D, 0x5F);
    private static readonly Brush BrushIdle = Frozen(0x2A, 0x3A, 0x3C);
    private static readonly Brush BrushStepIdleBorder = Frozen(0x25, 0x38, 0x3A);
    private static readonly Brush BrushStepIdleText = Frozen(0x5E, 0x70, 0x74);
    private static readonly Brush BrushStepDoneText = Frozen(0x04, 0x22, 0x1C);
    private static readonly Brush BrushLineIdle = Frozen(0x1E, 0x2C, 0x2E);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public MainWindow()
    {
        InitializeComponent();

        FilesList.ItemsSource = _fileEntries;
        LegendList.ItemsSource = _legend;
        PkgLegend.ItemsSource = _pkgLegend;

        OutPathBox.TextChanged += (_, _) => UpdateSteps();
        ExtractDirBox.TextChanged += (_, _) => UpdateSteps();
        UnpackPwdBox.TextChanged += (_, _) => UpdateSteps();
        PwdBox.TextChanged += (_, _) => UpdateSteps();

    }

    // ══════════════ 初始化与工具检测 ══════════════

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        InitToolAvailability();
        RefreshAll();
        // 先让 Slider/Thumb 的模板落地,否则 ThumbDot 取不到
        LevelSlider.UpdateLayout();
        ApplyLevelSkin((int)Math.Round(LevelSlider.Value));
        SetStatus("就绪", StatusKind.Idle);
    }

    private void InitToolAvailability()
    {
        _tool7z = ArchiveTool.Find7z();
        _toolRar = ArchiveTool.FindRar();

        if (_tool7z == null && _toolRar == null)
        {
            Fmt7z.IsEnabled = false;
            FmtRar.IsEnabled = false;
            ToolHint.Text = "未检测到 7-Zip / WinRAR：仅支持 ZIP 打包与解压，不能加密、不能建 7Z / RAR";
            return;
        }

        if (_tool7z != null)
        {
            Fmt7z.IsEnabled = true;
            Fmt7z.ToolTip = _tool7z;
            // 有 7-Zip 时默认选 7Z：同样数据 LZMA2 通常比 ZIP(deflate) 小 15–20%，
            // ZIP 保留给需要系统自带解压器/Windows 资源管理器直接打开的场景
            Fmt7z.IsChecked = true;
        }
        else
        {
            Fmt7z.IsEnabled = false;
            Fmt7z.ToolTip = "未找到 7z.exe";
        }

        if (_toolRar != null)
        {
            FmtRar.IsEnabled = true;
            FmtRar.ToolTip = _toolRar;
        }
        else
        {
            FmtRar.IsEnabled = false;
            FmtRar.ToolTip = "未找到 WinRAR 的 Rar.exe";
        }

        UpdatePwdAvailability();
    }

    private void UpdatePwdAvailability()
    {
        bool encrypt = PwdToggle.IsChecked == true;
        bool canEncrypt = CurrentFormat() == ArchiveFormat.SevenZip
            ? _tool7z != null
            : CurrentFormat() == ArchiveFormat.Rar
                ? _toolRar != null
                : _tool7z != null;

        PwdToggle.IsEnabled = canEncrypt;
        PwdToggle.ToolTip = canEncrypt
            ? (CurrentFormat() == ArchiveFormat.Zip ? "ZIP 用 AES-256 加密（需 7-Zip）" : "加密，解压时需要输入密码")
            : "未找到外部工具，暂不支持该格式加密";

        if (!canEncrypt && encrypt)
        {
            PwdToggle.IsChecked = false;
            PwdBox.Opacity = 0;
            PwdBox.IsHitTestVisible = false;
            PwdBox.IsEnabled = false;
            encrypt = false;
        }

        string hint;
        if (CurrentFormat() == ArchiveFormat.Zip)
        {
            hint = _tool7z != null
                ? "ZIP = deflate，与 Windows 自带「压缩文件夹」同算法 · 想更小请换 7Z（LZMA2）"
                : "未检测 7-Zip：ZIP 可打包但不能加密 · 7Z / RAR 不可用";
        }
        else if (CurrentFormat() == ArchiveFormat.SevenZip)
            hint = _tool7z != null ? "7-Zip 已就绪：LZMA2 压缩率高于 ZIP · 可加密文件名" : "7Z 需要 7-Zip，未检测到";
        else
            hint = _toolRar != null ? "WinRAR 已就绪：加密文件头" : "RAR 需要 WinRAR，未检测到";

        if (encrypt) hint += " · 已设置密码";
        ToolHint.Text = hint;
    }

    private ArchiveFormat CurrentFormat()
    {
        if (Fmt7z.IsChecked == true) return ArchiveFormat.SevenZip;
        if (FmtRar.IsChecked == true) return ArchiveFormat.Rar;
        return ArchiveFormat.Zip;
    }

    // ══════════════ 页签与控件事件 ══════════════

    private void SetMode(bool make)
    {
        // XAML 解析 IsChecked 会在 InitializeComponent 完成前触发 Checked
        if (MakePanel == null || UnpackPanel == null) return;
        MakePanel.Visibility = make ? Visibility.Visible : Visibility.Collapsed;
        UnpackPanel.Visibility = make ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TabMake_Checked(object sender, RoutedEventArgs e) => SetMode(true);

    private void TabUnpack_Checked(object sender, RoutedEventArgs e) => SetMode(false);

    private void Fmt_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdatePwdAvailability();
        ScheduleEstimate();   // 7Z 走 LZMA2 取样预估，ZIP 走 deflate 预估，切换格式要重估
    }

    private void Level_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LevelSlider == null || LevelText == null) return;
        int v = (int)Math.Round(LevelSlider.Value);
        // 标签跟 deflate 的真实收益台阶对齐：1 级最快但体积明显大，2 级是第一跳
        // （实测比 1 级小 34%–48%），3–6 挤在同一收敛区，7 级以上是第二跳。
        LevelText.Text = v switch
        {
            0 => "0 · 仅打包",
            1 => "1 · 极速",
            <= 3 => v + " · 快速",
            <= 6 => v + " · 标准",
            <= 8 => v + " · 高压缩",
            _ => "9 · 极限"
        };
        ApplyLevelSkin(v);
        if (IsLoaded) UpdatePwdAvailability();   // ZIP 高等级时提示换 7Z
        ScheduleEstimate();   // N12：等级变了，重估压缩后大小（预览要跟着变）
    }

    /// <summary>防抖重估压缩后大小：文件/等级变化后 120ms 静默期才算，
    /// 避免拖动滑块时连续做压缩计算。</summary>
    private void ScheduleEstimate()
    {
        if (_fileEntries.Count == 0)
        {
            _estimatedArchive = null;
            _prevEstimate = null;
            RefreshChart();
            return;
        }

        _estimateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _estimateCts = cts;
        var level = (int)Math.Round(LevelSlider.Value);
        var items2 = _fileEntries.Select(ToPackItem).ToList();
        var fmt = CurrentFormat();
        var sevenZip = _tool7z;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120, cts.Token);
                // 一次采样同时估当前级和上一级（按取样外推，毫秒级返回）；
                // 滑块再动时旧任务在下一个检查点就停，不会在后台越积越多。
                // 7Z 走真实的 7z.exe 取样（LZMA2 与 deflate 完全不是一个量级）；
                // ZIP / RAR 用内存 deflate（RAR 只是近似值）。
                var (est, prev) = fmt == ArchiveFormat.SevenZip && sevenZip != null
                    ? ArchiveTool.EstimateSevenZipSizes(items2, level, sevenZip, cts.Token)
                    : ArchiveTool.EstimateZipSizes(items2, level, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(() =>
                {
                    if (cts.Token.IsCancellationRequested) return;
                    _estimatedArchive = est;
                    _prevEstimate = level >= 2 ? prev : null;
                    RefreshChart();
                });
            }
            catch (OperationCanceledException) { }
            catch { /* 估算失败不影响主流程，退回原始大小 */ }
        }, cts.Token);
    }

    // ══════════════ 等级配色：等级越高越红 ══════════════

    private Border? _thumbDot;
    private DropShadowEffect? _thumbGlow;

    /// <summary>等级 → (颜色 RGB, 辉光强度)；0 级为中性灰。</summary>
    private static (byte r, byte g, byte b, double glow) LevelSkin(int level) => level switch
    {
        0 => (0x46, 0x58, 0x5A, 0.0),
        1 or 2 => (0x8D, 0xE7, 0xD4, 0.40),
        3 or 4 => (0x4F, 0xE3, 0xC1, 0.42),
        5 => (0x3F, 0xBF, 0x9E, 0.45),
        6 or 7 => (0xE8, 0xB8, 0x5A, 0.50),
        8 => (0xC9, 0x8F, 0x35, 0.55),
        _ => (0xFF, 0x4D, 0x5F, 0.60)
    };

    /// <summary>取 Thumb 模板里的命名元素。Thumb 是独立的 ControlTemplate，
    /// 命名作用域和 Slider 模板互不相通，必须逐层下钻。</summary>
    private static Border? FindThumbDot(Slider? slider)
    {
        if (slider?.Template == null) return null;
        var track = slider.Template.FindName("PART_Track", slider) as Track;
        var thumb = track?.Thumb;
        if (thumb?.Template == null) return null;
        return thumb.Template.FindName("ThumbDot", thumb) as Border;
    }

    /// <summary>拇指 / 辉光 / 徽章跟着等级走：青 → 薄荷 → 琥珀 → 赤红。</summary>
    private void ApplyLevelSkin(int level)
    {
        // (rgb, 辉光强度)；0 级为中性灰
        (byte r, byte g, byte b, double glow) = LevelSkin(level);
        var col = Color.FromRgb(r, g, b);

        _thumbDot ??= FindThumbDot(LevelSlider);
        _thumbGlow ??= _thumbDot?.Effect as DropShadowEffect;

        if (_thumbDot != null) _thumbDot.Background = new SolidColorBrush(col);
        if (_thumbGlow != null)
        {
            _thumbGlow.Color = col;
            _thumbGlow.Opacity = glow;
        }

        if (LevelBadge != null)
        {
            byte wash = level >= 6 ? (byte)0x2E : (byte)0x1F;
            LevelBadge.Background = new SolidColorBrush(
                level == 0 ? Color.FromRgb(0x10, 0x18, 0x1A) : Color.FromArgb(wash, col.R, col.G, col.B));
            LevelBadge.BorderBrush = new SolidColorBrush(
                level == 0 ? Color.FromRgb(0x2E, 0x4A, 0x47) : col);
        }
        if (LevelText != null)
            LevelText.Foreground = new SolidColorBrush(
                level == 0 ? Color.FromRgb(0x9D, 0xB0, 0xB0) : col);
    }

    private void PwdToggle_Changed(object sender, RoutedEventArgs e)
    {
        // 预留位原地淡入：不改布局，下面内容不会被往下挤
        bool on = PwdToggle.IsChecked == true;
        PwdBox.Opacity = on ? 1 : 0;
        PwdBox.IsHitTestVisible = on;
        PwdBox.IsEnabled = on;
        if (on) PwdBox.Focus();
        UpdatePwdAvailability();
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMax_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        MaxIcon.Text = WindowState == WindowState.Maximized
            ? ((char)0xE923).ToString()   // restore-down icon when maximized
            : ((char)0xE922).ToString();  // maximize icon
        if (WindowState == WindowState.Maximized)
        {
            RootBorder.Margin = new Thickness(6);
        }
        else
        {
            RootBorder.Margin = new Thickness(0);
        }
    }

    // ══════════════ 封面与文件 ══════════════

    private void BtnSelectCover_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择封面（图片或视频）",
            Filter = "图片 / 视频|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.mp4;*.mov;*.m4v" +
                     "|图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp" +
                     "|视频（MP4/MOV）|*.mp4;*.mov;*.m4v"
        };
        if (dlg.ShowDialog(this) == true)
            SetCover(dlg.FileName);
    }

    /// <summary>输出容器默认扩展名：视频封面 → .mp4，图片封面 → .png。</summary>
    private string CoverOutExt =>
        _coverPath != null && ImageHelper.IsVideoFile(_coverPath) ? ".mp4" : ".png";

    /// <summary>
    /// 默认输出路径：封面旁边，文件名 = 封面名 + "-hidden" + 容器扩展名。
    /// 带 -hidden 后缀是为了绝不与封面本身重名（PNG 封面输出也是 .png，
    /// 否则「留空」时默认路径就是封面文件，确认覆盖会毁掉原封面）。
    /// </summary>
    private string DefaultOutPath()
    {
        string dir = _coverPath != null
            ? Path.GetDirectoryName(Path.GetFullPath(_coverPath))!
            : AppContext.BaseDirectory;
        string stem = _coverPath != null
            ? Path.GetFileNameWithoutExtension(_coverPath) + "-hidden"
            : "output";
        return Path.Combine(dir, stem + CoverOutExt);
    }

    private void SetCover(string path)
    {
        // 视频封面：WPF 解不了码，缩略图走系统 Shell 管线（独立线程，不卡 UI）。
        // 缩略图失败不否决封面——打包只用原始字节，预览只是锦上添花。
        if (ImageHelper.IsVideoFile(path))
        {
            _coverPath = path;
            _coverPreview = null;
            RefreshAll();
            SetStatus($"已选择视频封面：{Path.GetFileName(path)}（正在生成缩略图…）", StatusKind.Success);
            _ = Task.Run(() =>
            {
                var thumb = ImageHelper.LoadVideoThumbnail(path);
                Dispatcher.InvokeAsync(() =>
                {
                    if (_coverPath != path) return;   // 用户已经换掉了
                    _coverPreview = thumb;
                    RefreshAll();
                    SetStatus(thumb != null
                        ? $"已选择视频封面：{Path.GetFileName(path)}"
                        : $"已选择视频封面：{Path.GetFileName(path)}（系统取不到预览帧，不影响打包）",
                        StatusKind.Success);
                });
            });
            return;
        }

        _coverPath = path;
        try
        {
            _coverPreview = ImageHelper.LoadCoverPreview(path);
        }
        catch
        {
            // P1-1：失败要连选择一起清掉并刷新，否则残留旧封面的缩略图/完成态/图表段
            _coverPath = null;
            _coverPreview = null;
            RefreshAll();
            SetStatus("封面加载失败，请换一张图片或视频", StatusKind.Error);
            return;
        }
        RefreshAll();
        SetStatus($"已选择封面：{Path.GetFileName(path)}", StatusKind.Success);
    }

    private void BtnAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要打包的文件（可多选）",
            Filter = "所有文件|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
            foreach (var f in dlg.FileNames)
                AddFile(f);
    }

    private void BtnAddFolder_Click(object sender, RoutedEventArgs e)
    {
        // 用 OpenFileDialog 的“文件夹选择”变通：直接输目录或用系统树；
        // 更稳的做法是用 OpenFolderDialog（.NET 9+），本机 TFM 是 net10.0-windows，可用。
        var dlg = new OpenFolderDialog
        {
            Title = "选择要打包的文件夹（整包加入，保留目录结构）",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            AddFolder(dlg.FolderName);
    }

    private void AddFile(string path)
    {
        // N3 去重：大小写不敏感（Windows 路径语义），避免同文件两个名字进列表、
        // 到打包 staging 又被静默覆盖
        if (_fileEntries.Any(x => string.Equals(x.FullPath, path, StringComparison.OrdinalIgnoreCase))) return;

        long len;
        try
        {
            len = new FileInfo(path).Length;   // N2：文件被删/无权限时不会崩
        }
        catch
        {
            SetStatus($"无法读取文件：{Path.GetFileName(path)}", StatusKind.Warn);
            return;
        }
        _fileEntries.Add(new FileEntry(Path.GetFileName(path), SizeFormat.Human(len), path, Path.GetFileName(path)));
        _estimatedArchive = null;
        _prevEstimate = null;
        RefreshAll();
    }

    /// <summary>把文件夹作为「一个条目」加入（列表里只占一格胶囊，
    /// 打包时才递归展开、保留目录结构）。返回它包含的文件数（0 = 空/已加过）。</summary>
    private int AddFolder(string folderPath)
    {
        string name = Path.GetFileName(folderPath.TrimEnd((char)92, (char)47));
        if (string.IsNullOrEmpty(name)) name = folderPath;   // 盘符根等取不到名字时兜底

        if (_fileEntries.Any(x => string.Equals(x.FullPath, folderPath, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"文件夹已经在列表里：{name}", StatusKind.Warn);
            return 0;
        }

        // 统计一次，用来写胶囊副标题；真正展开留给打包/预估阶段
        int files = 0;
        long bytes = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                files++;
                try { bytes += new FileInfo(f).Length; } catch { }
            }
        }
        catch (Exception ex)
        {
            SetStatus($"读取文件夹出错：{ex.Message}", StatusKind.Error);
            return 0;
        }

        if (files == 0)
        {
            SetStatus($"文件夹是空的：{name}", StatusKind.Warn);
            return 0;
        }

        _fileEntries.Add(new FileEntry(name, $"{files} 个文件 · {SizeFormat.Human(bytes)}",
            folderPath, name, IsFolder: true, Glyph: FolderGlyph));
        _estimatedArchive = null;
        _prevEstimate = null;
        RefreshAll();
        SetStatus($"已加入文件夹 {name}：整包收录 {files} 个文件（保留目录结构）", StatusKind.Success);
        return files;
    }

    /// <summary>重算「展开后」的文件数与原始总字节：文件夹条目递归展开后才准。
    /// 只在条目变化后的刷新里跑一次，结果供图表/生成流程复用。</summary>
    private void RecountTotals()
    {
        int c = 0;
        long b = 0;
        try
        {
            foreach (var it in ArchiveTool.ExpandItems(_fileEntries.Select(ToPackItem).ToList()))
            {
                c++;
                try { b += new FileInfo(it.FullPath).Length; } catch { }
            }
        }
        catch { /* 遍历出错就用已统计到的部分，不炸 UI */ }
        _fileCount = c;
        _rawBytes = b;
    }

    private static PackItem ToPackItem(FileEntry x) => new(x.FullPath, x.RelativePath, x.IsFolder);

    private void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            var item = _fileEntries.FirstOrDefault(x => x.FullPath == path);
            if (item != null) { _fileEntries.Remove(item); ScheduleEstimate(); }
            RefreshAll();
        }
    }

    // ══════════════ 生成 ══════════════

    private async void BtnGenerate_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_coverPath == null)
        {
            SetStatus("请先选择封面图片", StatusKind.Warn);
            return;
        }
        if (_fileEntries.Count == 0)
        {
            SetStatus("请先添加要打包的文件", StatusKind.Warn);
            return;
        }

        var fmt = CurrentFormat();
        int level = (int)Math.Round(LevelSlider.Value);
        string? password = PwdToggle.IsChecked == true ? PwdBox.Text : null;
        if (PwdToggle.IsChecked == true && string.IsNullOrEmpty(password))
        {
            SetStatus("勾选了解压密码，请输入密码", StatusKind.Warn);
            return;
        }

        string outPath = !string.IsNullOrWhiteSpace(OutPathBox.Text)
            ? OutPathBox.Text.Trim()
            : DefaultOutPath();

        // N9：输出已存在时不让它静默覆盖上一个包
        if (File.Exists(outPath))
        {
            var r = MessageBox.Show(this,
                $"“{Path.GetFileName(outPath)}”已存在。\n覆盖它？取消则本次不会生成。",
                "确认覆盖", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK)
            {
                SetStatus("已取消，未覆盖已有文件");
                return;
            }
        }

        SetBusy(true, "正在打包…");
        try
        {
            // 1) 图片封面统一转 PNG；视频封面原样保留（只规整 box 链并截尾，绝不转码）
            byte[] coverBytes = File.ReadAllBytes(_coverPath!);
            coverBytes = ImageHelper.IsMp4(coverBytes)
                ? ImageArchiveService.PrepareMp4Cover(coverBytes)
                : ImageHelper.ToPngBytes(coverBytes);

            // 2) 压缩（文件夹条目在这里才展开成整棵目录树）
            RecountTotals();
            long raw = _rawBytes;
            var items2 = _fileEntries.Select(ToPackItem).ToList();
            var progress = new Progress<double>(p =>
                SetStatus($"正在打包… {p * 100:F0}%"));
            byte[] archiveBytes = await ArchiveTool.BuildAsync(items2, fmt, level, password, progress);

            // 3) 拼接并落盘
            byte[] pkg = ImageArchiveService.CreatePackage(coverBytes, archiveBytes);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            await File.WriteAllBytesAsync(outPath, pkg);

            _lastReport = new BuildReport(raw, pkg.Length, outPath, fmt, level, password != null);

            RefreshAll();
            SetBusy(false);
            SetStatus($"已生成 {Path.GetFileName(outPath)} · {SizeFormat.Human(pkg.Length)}", StatusKind.Success);

            // 打开新包并跳到解包页
            OpenPackageByPath(outPath);
            if (password != null) UnpackPwdBox.Text = password;
            SetMode(false);
            TabUnpack.IsChecked = true;
        }
        catch (Exception ex)
        {
            SetBusy(false);
            SetStatus($"生成失败：{ex.Message}", StatusKind.Error);
        }
    }

    // ══════════════ 解包 ══════════════

    private void BtnOpenPackage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "打开压缩包",
            Filter = "压缩包 / 伪装包|*.imgzip;*.png;*.mp4;*.zip;*.7z;*.rar|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) == true)
            OpenPackageByPath(dlg.FileName);
    }

    private void OpenPackageByPath(string path)
    {
        try
        {
            _packagePath = path;

            // P0-1：先看文件头。PNG 签名 → 伪装包（IEND 定位切段）；ftyp 签名 → 视频伪装包
            // （box 链尾定位切段）；否则是普通压缩包（.zip/.7z/.rar/.imgzip-裸包），
            // 整文件当压缩段、无封面。
            Span<byte> head = stackalloc byte[12];
            int hn;
            using (var hfs = File.OpenRead(path)) hn = hfs.Read(head);
            bool isPng = hn >= 8 && ImageHelper.IsPng(head);
            bool isMp4 = hn >= 12 && ImageHelper.IsMp4(head);

            ArchiveFormat fmt;
            long coverLen;
            byte[] archiveBytes;

            if (isPng || isMp4)
            {
                (fmt, archiveBytes) = ImageArchiveService.OpenPackage(path);
                coverLen = new FileInfo(path).Length - archiveBytes.Length;
                if (isMp4)
                {
                    // 视频封面不整段读进内存：伪装包本身就是可播放 mp4，
                    // 直接让 Shell 从包文件取首帧（后台线程，到了再刷新）
                    _packagePreview = null;
                    string pkgPath = path;
                    _ = Task.Run(() =>
                    {
                        var thumb = ImageHelper.LoadVideoThumbnail(pkgPath);
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (_packagePath != pkgPath || thumb == null) return;
                            _packagePreview = thumb;
                            RefreshPkgInfo();
                        });
                    });
                }
                else
                {
                    // N6：只切一次封面段，不再整文件读第二遍
                    var coverBytes = new byte[coverLen];
                    using (var fs = File.OpenRead(path))
                    {
                        fs.ReadExactly(coverBytes, 0, (int)coverLen);
                    }
                    _packagePreview = ImageHelper.LoadBitmapImageFromBytes(coverBytes);
                }
            }
            else
            {
                archiveBytes = File.ReadAllBytes(path);
                fmt = ArchiveTool.DetectFormat(archiveBytes);
                coverLen = 0;
                _packagePreview = null;   // 无封面
            }

            RefreshAll();
            string coverNote = coverLen > 0 ? "" : " · 无封面（普通压缩包）";
            SetStatus($"已打开 {Path.GetFileName(path)} · {ArchiveTool.ExtensionOf(fmt).TrimStart('.')} 格式{coverNote}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _packagePath = null;
            _packagePreview = null;
            RefreshAll();
            SetStatus($"打开失败：{ex.Message}", StatusKind.Error);
        }
    }

    private async void BtnExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_packagePath == null)
        {
            SetStatus("请先打开压缩包", StatusKind.Warn);
            return;
        }

        string outDir;
        if (!string.IsNullOrWhiteSpace(ExtractDirBox.Text))
        {
            outDir = ExtractDirBox.Text.Trim();
        }
        else
        {
            outDir = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(_packagePath))!,
                Path.GetFileNameWithoutExtension(_packagePath));
        }
        Directory.CreateDirectory(outDir);

        string? password = string.IsNullOrEmpty(UnpackPwdBox.Text) ? null : UnpackPwdBox.Text;

        SetBusy(true, "正在解压…");
        try
        {
            // P0-1：普通压缩包整文件就是压缩段；伪装包（PNG / 视频）才切封面段
            byte[] bytes;
            if (IsPackageFile(_packagePath)) bytes = ImageArchiveService.OpenPackage(_packagePath).Item2;
            else bytes = File.ReadAllBytes(_packagePath);

            var fmt = ArchiveTool.DetectFormat(bytes);
            int count = await ArchiveTool.ExtractAsync(bytes, fmt, password, outDir,
                new Progress<double>(p => SetStatus($"正在解压… {p * 100:F0}%")));

            SetBusy(false);
            SetStatus($"已解压 {count} 个文件到 {outDir}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            SetStatus($"解压失败：{ex.Message}", StatusKind.Error);
        }
    }

    private static bool IsPngHead(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[8];
            int n;
            using (var fs = File.OpenRead(path)) n = fs.Read(head);
            return n >= 8 && ImageHelper.IsPng(head);
        }
        catch { return false; }
    }

    /// <summary>文件是否是伪装包（PNG 头或 MP4/MOV 头），只读前 12 字节。</summary>
    private static bool IsPackageFile(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[12];
            int n;
            using (var fs = File.OpenRead(path)) n = fs.Read(head);
            return (n >= 8 && ImageHelper.IsPng(head)) || (n >= 12 && ImageHelper.IsMp4(head));
        }
        catch { return false; }
    }

    private void BtnExtractCover_Click(object sender, RoutedEventArgs e)
    {
        if (_packagePath == null)
        {
            SetStatus("请先打开压缩包", StatusKind.Warn);
            return;
        }
        // 视频伪装包提出的是可播放的 .mp4，图片包提出 .png
        bool videoPkg = IsPackageFile(_packagePath) && !IsPngHead(_packagePath);
        var dlg = new SaveFileDialog
        {
            Title = "保存封面",
            FileName = Path.GetFileNameWithoutExtension(_packagePath) + (videoPkg ? "-cover.mp4" : "-cover.png"),
            Filter = videoPkg ? "MP4 视频|*.mp4" : "PNG 图片|*.png",
            DefaultExt = videoPkg ? ".mp4" : ".png"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            ImageArchiveService.ExtractCoverAsync(_packagePath, dlg.FileName).GetAwaiter().GetResult();
            SetStatus($"封面已保存：{dlg.FileName}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus($"保存失败：{ex.Message}", StatusKind.Error);
        }
    }

    private void BtnExportArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_packagePath == null)
        {
            SetStatus("请先打开压缩包", StatusKind.Warn);
            return;
        }
        try
        {
            // P0-1：普通压缩包整文件就是压缩段
            bool isImgZip = ImageHelper.IsPng(File.ReadAllBytes(_packagePath).AsSpan(0, Math.Min(8, (int)new FileInfo(_packagePath).Length)));
            ArchiveFormat fmt = isImgZip
                ? ImageArchiveService.OpenPackage(_packagePath).Item1
                : ArchiveTool.DetectFormat(File.ReadAllBytes(_packagePath));
            var dlg = new SaveFileDialog
            {
                Title = "导出标准压缩包",
                FileName = Path.GetFileNameWithoutExtension(_packagePath) + ArchiveTool.ExtensionOf(fmt),
                Filter = ArchiveTool.ExtensionOf(fmt).TrimStart('.') + " 文件|*" + ArchiveTool.ExtensionOf(fmt),
                DefaultExt = ArchiveTool.ExtensionOf(fmt)
            };
            if (dlg.ShowDialog(this) != true) return;
            // 保存对话框本身就是用户的覆盖确认，直接导出（旧版这里会静默跳过）
            ImageArchiveService.ExportArchiveAsync(_packagePath, dlg.FileName).GetAwaiter().GetResult();
            SetStatus($"已导出 {dlg.FileName}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}", StatusKind.Error);
        }
    }

    private void BtnBrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择输出目录",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            OutPathBox.Text = Path.Combine(dlg.FolderName, Path.GetFileName(DefaultOutPath()));
    }

    private void BtnBrowseExtract_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择解压目录",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            ExtractDirBox.Text = dlg.FolderName;
    }

    // ══════════════ 刷新 ══════════════

    private void RefreshAll()
    {
        RecountTotals();
        RefreshCoverCard();
        RefreshFilesUi();
        RefreshChart();
        RefreshPkgInfo();
        UpdateSteps();
        ScheduleEstimate();   // 文件/封面变化后按当前等级重估，保持预览最新
    }

    private void RefreshCoverCard()
    {
        bool hasCover = _coverPath != null && File.Exists(_coverPath);
        bool video = hasCover && ImageHelper.IsVideoFile(_coverPath!);
        if (hasCover)
        {
            // 视频缩略图是异步生成的，还没回来时也要显示文件名（否则像没选中）
            CoverThumb.Background = ThumbBrush(_coverPreview);
            CoverName.Text = Path.GetFileName(_coverPath!);
            string ext = Path.GetExtension(_coverPath!).TrimStart('.').ToUpperInvariant();
            string size = SizeFormat.Human(SafeLen(_coverPath!));
            CoverMeta.Text = video ? $"{size} · {ext} · 视频原样保留" : $"{size} · {ext}";
        }
        else
        {
            CoverThumb.Background = null;
            CoverName.Text = "未选择封面";
            CoverMeta.Text = "PNG / JPG / MP4";
        }
        GenLabel.Text = video ? "生成视频压缩包" : "生成图片压缩包";
    }

    /// <summary>缩略图专用画刷：ImageBrush 居中裁剪铺满（Image 的 UniformToFill 不居中）。</summary>
    private static Brush? ThumbBrush(ImageSource? img) =>
        img == null
            ? null
            : new ImageBrush(img)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };

    private void RefreshFilesUi()
    {
        int folders = _fileEntries.Count(x => x.IsFolder);
        FilesCountText.Text = folders > 0
            ? $"· {_fileEntries.Count} 项 · {_fileCount} 个文件"
            : "· " + _fileCount;
        bool empty = _fileEntries.Count == 0;
        FilesEmptyBox.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        FilesList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>更新步骤编号圆点与连线的完成状态。</summary>
    private void UpdateSteps()
    {
        if (StepCoverDot == null) return;

        bool ready = _coverPath != null && _fileEntries.Count > 0;

        SetStepState(StepCoverDot, StepCoverNum, _coverPath != null, MakeCoverLine);
        SetStepState(StepFilesDot, StepFilesNum, _fileEntries.Count > 0, MakeFilesLine);
        SetStepState(StepPackDot, StepPackNum, ready, MakePackLine);
        // 输出路径留空时也有默认值（封面旁边的 xxx-hidden.png/.mp4），封面+文件齐了就算就绪
        SetStepState(StepOutDot, StepOutNum, ready);

        SetStepState(StepPkgDot, null, _packagePath != null, UnpackPkgLine);
        SetStepState(StepPwdDot, null, !string.IsNullOrEmpty(UnpackPwdBox.Text), UnpackPwdLine);
        SetStepState(StepDirDot, null, !string.IsNullOrWhiteSpace(ExtractDirBox.Text));
    }

    private static void SetStepState(Border dot, TextBlock? num, bool done, Border? line = null)
    {
        if (done)
        {
            dot.Background = BrushAccent;
            dot.BorderBrush = BrushAccent;
            if (num != null) num.Foreground = BrushStepDoneText;
        }
        else
        {
            dot.Background = null;
            dot.BorderBrush = BrushStepIdleBorder;
            if (num != null) num.Foreground = BrushStepIdleText;
        }
        if (line != null)
            line.Background = done ? BrushAccent : BrushLineIdle;
    }

    /// <summary>安全取文件长度；文件不存在/不可读时返回 0（外部删除场景）。</summary>
    private static long SafeLen(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private void RefreshChart(bool animate = false)
    {
        if (Donut == null) return;

        _legend.Clear();

        if (_coverPath != null && File.Exists(_coverPath))
        {
            // P1-3：文件可能被外部删掉/移动——读不到就按 0 算，不让 RefreshAll 崩
            long coverBytes = SafeLen(_coverPath);
            long rawBytes = _rawBytes;   // 文件夹条目已按展开后的真实文件统计
            // N12：有文件时用「按当前等级预估的压缩后大小」，预览随等级实时变化；
            // 还没有预估结果时先退回原始大小，估完会自动刷新
            long dataBytes = _fileEntries.Count > 0 && _estimatedArchive.HasValue
                ? _estimatedArchive.Value
                : rawBytes;

            var segs = new List<DonutSegment>();
            if (coverBytes > 0) segs.Add(new DonutSegment("封面图", coverBytes, BrushCover));
            if (dataBytes > 0) segs.Add(new DonutSegment("待打包文件", dataBytes, BrushData));

            double total = segs.Sum(s => s.Value);
            Donut.SetData(segs, SizeFormat.Precise((long)total), "预估", animate);

            if (coverBytes > 0) _legend.Add(new LegendItem("封面", SizeFormat.Human(coverBytes), BrushCover));
            if (dataBytes > 0)
            {
                bool estimated = _fileEntries.Count > 0 && _estimatedArchive.HasValue;
                _legend.Add(new LegendItem(
                    estimated ? "内容≈" : "内容",
                    SizeFormat.Precise(dataBytes),
                    BrushData, BrushData));
            }

            ChartHeadline.Text = "打包内容构成";
            int lv = (int)Math.Round(LevelSlider.Value);
            double totalEst = coverBytes + dataBytes;
            int folders = _fileEntries.Count(x => x.IsFolder);
            string scope = _fileEntries.Count == 0 ? "" :
                folders > 0 ? $"{_fileCount} 个文件 · 含 {folders} 个文件夹" : $"{_fileCount} 个文件";
            string gain = GainHint(lv);
            if (_fileEntries.Count > 0 && lv > 0 && rawBytes > 0 && dataBytes >= rawBytes * 0.9)
                gain += " · 数据多为已压缩格式（图片/视频/压缩包），收益有限";
            if (_fileEntries.Count > 0 && CurrentFormat() == ArchiveFormat.Rar)
                gain += " · RAR 预估按 deflate 近似";
            ChartNote.Text = _fileEntries.Count == 0
                ? "还没有内容，包里将只有封面"
                : $"{scope} · 等级 {lv} · 整包预估 {SizeFormat.Precise((long)totalEst)}"
                  + $"（封面 {SizeFormat.Human(coverBytes)} + 内容压缩后 {SizeFormat.Precise(dataBytes)} / 原始 {SizeFormat.Human(rawBytes)}）{gain}";
        }
        else
        {
            Donut.SetData(Array.Empty<DonutSegment>(), "—", "", animate);
            ChartHeadline.Text = "打包内容构成";
            ChartNote.Text = "选择封面并添加文件后显示构成";
        }
    }

    /// <summary>
    /// 「调这一级到底有没有用」的真实回答。deflate/LZMA 在相邻等级上经常产出完全相同的
    /// 字节（尤其是 2–6 档挤在同一收敛区），把这件事显示出来，用户才不会误以为滑块坏了。
    /// </summary>
    private string GainHint(int lv)
    {
        if (_estimatedArchive == null) return "";
        if (_prevEstimate is not long prev || _prevEstimate.Value <= 0) return "";
        long cur = _estimatedArchive.Value;
        if (prev == cur)
            return $" · 较 {lv - 1} 级无变化：算法已达极限";
        if (cur > prev)
            return $" · 较 {lv - 1} 级略大 {SizeFormat.Precise(cur - prev)}：此数据上 {lv - 1} 级更好";
        double pct = (prev - cur) * 100.0 / prev;
        if (pct < 0.5)
            return $" · 较 {lv - 1} 级小 {pct.ToString("0.0", CultureInfo.CurrentCulture)}%（收益很小）";
        return $" · 较 {lv - 1} 级小 {pct.ToString("0.##", CultureInfo.CurrentCulture)}%";
    }

    private void RefreshPkgInfo()
    {
        if (PkgDonut == null) return;
        _pkgLegend.Clear();

        if (_packagePath == null)
        {
            PkgDonut.SetData(Array.Empty<DonutSegment>(), "—", "");
            PkgChartNote.Text = "打开 .imgzip / .zip / .7z / .rar 后显示构成";
            PkgName.Text = "未打开";
            PkgMeta.Text = ".imgzip / .zip / .7z / .rar";
            PkgThumb.Background = null;
            return;
        }

        PkgThumb.Background = ThumbBrush(_packagePreview);
        PkgName.Text = Path.GetFileName(_packagePath);
        try
        {
            // P0-1：普通压缩包（没有 PNG / MP4 容器头）不能走 Inspect（它会抛“不是合法的伪装包”），
            // 用 OpenPackageByPath 已算好的封面/数据信息直接渲染。
            int n = 0;
            byte[] head12 = new byte[12];
            using (var hfs = File.OpenRead(_packagePath)) n = hfs.Read(head12, 0, 12);
            bool hasCover = (n >= 8 && ImageHelper.IsPng(head12.AsSpan(0, 8))) ||
                            (n >= 12 && ImageHelper.IsMp4(head12));
            ArchiveFormat fmt;
            long coverLen, dataLen;

            if (hasCover)
            {
                var info = ImageArchiveService.Inspect(_packagePath);
                fmt = info.Format; coverLen = info.CoverLength; dataLen = info.DataLength;
            }
            else
            {
                fmt = ArchiveTool.DetectFormat(File.ReadAllBytes(_packagePath));
                coverLen = 0; dataLen = new FileInfo(_packagePath).Length;
            }

            var segs = new List<DonutSegment>();
            if (coverLen > 0) segs.Add(new("封面图", coverLen, BrushCover));
            segs.Add(new(dataLen > 0 ? "隐藏数据" : "压缩数据", dataLen, BrushData));
            double total = coverLen + dataLen;
            PkgDonut.SetData(segs, SizeFormat.Human(total), "包大小");
            PkgMeta.Text = $"{ArchiveTool.ExtensionOf(fmt).TrimStart('.').ToUpperInvariant()} · {SizeFormat.Human(dataLen)}";

            if (coverLen > 0) _pkgLegend.Add(new LegendItem("封面", SizeFormat.Human(coverLen), BrushCover));
            _pkgLegend.Add(new LegendItem(coverLen > 0 ? "隐藏" : "内容", SizeFormat.Human(dataLen), BrushData, BrushData));

            PkgChartNote.Text = coverLen > 0
                ? $"封面在前，数据隐藏在后 · 数据占 {dataLen * 100.0 / total:F1}%"
                : "普通压缩包，直接解压即可";

            if (_lastReport != null && _lastReport.Path == _packagePath)
            {
                string fmtName = ArchiveTool.ExtensionOf(_lastReport.Format).TrimStart('.').ToUpperInvariant();
                string enc = _lastReport.Encrypted ? " · 已加密" : "";
                if (coverLen > 0)
                {
                    // 有封面时分母不能算封面，否则比例会被封面尺寸淹没（视频封面尤其明显）
                    long dataPacked = Math.Max(0, _lastReport.Packed - coverLen);
                    PkgReport.Text = $"本次生成：内容 {SizeFormat.Human(_lastReport.Raw)} → {SizeFormat.Human(dataPacked)}" +
                        $"（{RatioText(_lastReport.Raw, dataPacked)}）" +
                        $" · 封面 {SizeFormat.Human(coverLen)} · 整包 {SizeFormat.Human(_lastReport.Packed)}" +
                        $" · {fmtName} · 等级 {_lastReport.Level}" + enc;
                }
                else
                {
                    PkgReport.Text = $"本次生成：原始 {SizeFormat.Human(_lastReport.Raw)} → 包 {SizeFormat.Human(_lastReport.Packed)}" +
                        $"（{RatioText(_lastReport.Raw, _lastReport.Packed)}）" +
                        $" · {fmtName} · 等级 {_lastReport.Level}" + enc;
                }
                PkgReport.Visibility = Visibility.Visible;
            }
            else
            {
                PkgReport.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            PkgMeta.Text = ex.Message;
            PkgChartNote.Text = "无法解析该文件";
        }
    }

    private static string RatioText(long raw, long packed)
    {
        if (raw <= 0) return "—";
        return (packed - raw) * 100.0 / raw >= 0
            ? $"+{(packed - raw) * 100.0 / raw:F1}%"
            : $"{(packed - raw) * 100.0 / raw:F1}%";
    }

    // ══════════════ 状态 ══════════════

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        BtnGenerate.IsEnabled = !busy;
        BtnExtract.IsEnabled = !busy;
        // N10/N11：构建中把页签、格式、滑块和辅助按钮一起锁上，避免状态错乱
        TabMake.IsEnabled = !busy;
        TabUnpack.IsEnabled = !busy;
        FmtZip.IsEnabled = !busy;
        Fmt7z.IsEnabled = !busy;
        FmtRar.IsEnabled = !busy;
        LevelSlider.IsEnabled = !busy;
        PwdToggle.IsEnabled = !busy;
        BtnSelectCover.IsEnabled = !busy;
        BtnAddFiles.IsEnabled = !busy;
        BtnExtractCover.IsEnabled = !busy;
        BtnExportArchive.IsEnabled = !busy;
        if (message != null) SetStatus(message);
    }

    private void SetStatus(string text, StatusKind kind = StatusKind.Info)
    {
        StatusText.Text = text;
        StatusDot.Fill = kind switch
        {
            StatusKind.Idle => BrushIdle,
            StatusKind.Success => BrushSuccess,
            StatusKind.Warn => BrushWarn,
            StatusKind.Error => BrushDanger,
            _ => BrushAccent
        };
        if (kind == StatusKind.Success)
        {
            var anim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.55,
                Duration = TimeSpan.FromMilliseconds(450),
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(2),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            StatusDot.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            StatusDot.BeginAnimation(OpacityProperty, null);
            StatusDot.Opacity = 1.0;
        }
    }

    // ══════════════ 拖放 ══════════════

    /// <summary>可作为封面外表的文件扩展名（图片 + MP4/MOV 视频，与 SetCover 支持集一致）。</summary>
    private static readonly string[] CoverableExts =
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".mp4", ".mov", ".m4v" };
    private bool _dropSplit;         // 本次拖拽是否处于「封面区 / 内容区」双区模式
    private double _dropBoundaryY;   // 双区分界线（封面步骤底部，overlay 坐标系）

    private static string[]? DroppedFiles(DragEventArgs e)
    {
        try { return e.Data.GetData(DataFormats.FileDrop) as string[]; }
        catch { return null; }   // 拖拽早期 COM 数据可能未就绪，退回单区模式即可
    }

    private static bool HasCoverableImage(string[]? files) =>
        files != null && files.Any(f => CoverableExts.Contains(Path.GetExtension(f).ToLowerInvariant()));

    private void HandleIncomingFile(string path, bool imageAsContent = false)
    {
        // N2：文件夹 / 不存在的路径一律拒绝——FileInfo.Length 对它们会抛异常、
        // 冒泡到 Drop 处理器就是未处理异常崩溃
        if (Directory.Exists(path))
        {
            AddFolder(path);
            return;
        }
        if (!File.Exists(path))
        {
            SetStatus($"文件不存在或不可访问：{Path.GetFileName(path)}", StatusKind.Warn);
            return;
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        // 解包页里拖进来的 PNG / MP4 按「伪装包」解释，不该被当成新封面
        if (UnpackPanel is { IsVisible: true } && IsPackageFile(path))
        {
            OpenPackageByPath(path);
            return;
        }
        if (ext is ".imgzip" or ".zip" or ".7z" or ".rar")
        {
            OpenPackageByPath(path);
            SetMode(false);
            TabUnpack.IsChecked = true;   // P0-3：页签状态与面板同步
        }
        else if (CoverableExts.Contains(ext))
        {
            // 双区模式的下半区：图片明确是「要压缩的内容」，不许抢封面
            if (imageAsContent) AddFile(path);
            else SetCover(path);
        }
        else
        {
            AddFile(path);
        }
    }

    /// <summary>分界线 = 封面步骤块底部在窗口坐标系的 Y（拖放层铺满窗口，两者等价）。
    /// 用窗口而不是 overlay 做参照：overlay 处于 Collapsed 时不参与布局，TransformToVisual 会抛。
    /// 解包页 / 取不到几何时退回默认值。</summary>
    private double ComputeCoverBoundary()
    {
        try
        {
            if (StepCoverBlock is { IsVisible: true })
            {
                var gt = StepCoverBlock.TransformToVisual(this);
                double y = gt.Transform(new Point(0, StepCoverBlock.ActualHeight)).Y;
                if (y > 60)
                    return Math.Clamp(y, 120, Math.Max(140, ActualHeight * 0.6));
            }
        }
        catch { /* 视觉树未就绪时退回默认 */ }
        return 220;
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is { Length: > 0 } files && HasCoverableImage(files)
            && MakePanel is { IsVisible: true })
        {
            // 拖进来的东西里有能当封面的图片 → 启用双区，让用户自己决定放哪
            _dropSplit = true;
            _dropBoundaryY = ComputeCoverBoundary();
            DropZoneCoverRow.Height = new GridLength(_dropBoundaryY);
            DropZoneCover.Opacity = 1;
            DropZoneContent.Opacity = 1;
            DropOverlaySplit.Visibility = Visibility.Visible;
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Effects = DragDropEffects.Copy;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _dropSplit = false;
            DropOverlay.Visibility = Visibility.Visible;
            DropOverlaySplit.Visibility = Visibility.Collapsed;
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        if (_dropSplit && e.Effects == DragDropEffects.Copy)
        {
            // 悬停高亮：指针所在区全亮，另一区压暗
            bool inCoverZone = e.GetPosition(this).Y <= _dropBoundaryY;
            DropZoneCover.Opacity = inCoverZone ? 1 : 0.45;
            DropZoneContent.Opacity = inCoverZone ? 0.45 : 1;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        DropOverlaySplit.Visibility = Visibility.Collapsed;
        _dropSplit = false;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        bool split = _dropSplit;
        double boundary = _dropBoundaryY;
        DropOverlaySplit.Visibility = Visibility.Collapsed;
        _dropSplit = false;

        if (DroppedFiles(e) is { Length: > 0 } files)
        {
            if (split)
            {
                bool inCoverZone = e.GetPosition(this).Y <= boundary;
                if (inCoverZone)
                {
                    // 上半区：第一张可用图片设为封面（排除同名目录等坏路径），其余文件一律按内容处理
                    string? first = files.FirstOrDefault(f =>
                        CoverableExts.Contains(Path.GetExtension(f).ToLowerInvariant())
                        && File.Exists(f) && !Directory.Exists(f));
                    if (first != null) SetCover(first);
                    foreach (var f in files)
                        if (f != first) HandleIncomingFile(f, imageAsContent: true);
                }
                else
                {
                    foreach (var f in files) HandleIncomingFile(f, imageAsContent: true);
                }
            }
            else
            {
                foreach (var f in files) HandleIncomingFile(f);
            }
        }
        e.Handled = true;
    }
}
/// <summary>尾流渐变宽度 = 轨道宽 − 拇指宽：让渐变正好铺满拇指行程（等级越高露出的红色越多）。</summary>
public sealed class WakeWidthConverter : IValueConverter
{
    private const double ThumbW = 13;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double w ? Math.Max(8, w - ThumbW) : 196 - ThumbW;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
