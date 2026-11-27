using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32; // OpenFolderDialog
using ShapePath = System.Windows.Shapes.Path; // System.IO.Path 同名，图形一律用别名

namespace NetPeek.Installer;

public partial class MainWindow : Window
{
    private enum Phase { Welcome, Running, Failed, Done }
    private enum StepState { Pending, Running, Done, Failed }

    private sealed class StepRow(Border glyph, TextBlock title, TextBlock detail)
    {
        public Border Glyph { get; } = glyph;
        public TextBlock Title { get; } = title;
        public TextBlock Detail { get; } = detail;
        public RotateTransform? Spin { get; set; }
    }

    private readonly bool _preview;
    private readonly bool _autoRun;
    private readonly string? _registeredDir;
    /// 动词随场景变：全新「安装」、版本不同「更新」、同版本「重新安装」。标题/按钮/失败文案共用。
    private readonly string _verb = "安装";
    /// 所需空间只算一次：payload 大小在进程生命周期内不变，没必要每敲一个字重算。
    private readonly long _need = InstallFlow.RequiredBytes();
    private InstallFlow? _flow;
    private Phase _phase = Phase.Welcome;
    /// 安装中止信号。取消只能到步骤边界（sc/msiexec 等子进程无法从外部安全中断），
    /// 但「确认退出后不再启动下一步」已经能把半装状态从「随机多走几步」收到
    /// 「最多停在当前一步」；失败面板也据此跳过 —— 窗口都关了再改 UI 没有意义。
    private CancellationTokenSource? _cts;
    private readonly List<StepRow> _rows = new();

    public MainWindow(bool preview = false, bool autoRun = false)
    {
        InitializeComponent();
        _preview = preview;
        _autoRun = autoRun;
        var version = InstallFlow.VersionText();
        BrandVersion.Text = "版本 " + version + (preview ? "（预览模式）" : "");
        DirBox.Text = Defs.DefaultInstallDir;
        if (preview)
        {
            // 预览模式：照常走三页，只是步骤动作换成假推进（见 RunSteps 的 preview 分支）
            Title += "（预览）";
        }
        else if (InstallFlow.FindExisting() is { } existing)
        {
            // 已装过：默认装回原位置（换目录会让旧目录的主程序成孤儿），文案说清楚数据去留
            _verb = existing.Version == version ? "重新安装" : "更新";
            _registeredDir = existing.Dir;
            DirBox.Text = existing.Dir;
            WelcomeTitle.Text = _verb == "更新" ? "更新 NetPeek" : "重新安装 NetPeek";
            WelcomeNote.Text = (_verb == "更新"
                                   ? $"检测到已安装 {existing.Version}，将更新到 {version}。"
                                   : $"检测到已安装同版本 {version}，将覆盖程序文件并重建采集服务。")
                               + "历史记录与设置会保留。";
            InstallBtn.Content = "开始" + _verb;
        }
        DirBox.TextChanged += (_, _) => RefreshDirHint();
        RefreshDirHint();

        SourceInitialized += (_, _) => ApplyWindowCorners();
        if (preview && autoRun)
        {
            // 截屏验收用：启动即自动进进度页慢速推进，无需人点按钮
            Loaded += (_, _) => TryStartRun(DirBox.Text);
        }
        // App 是 OnExplicitShutdown：窗口关了进程不会自己退（正常完成/中途取消都走
        // Close）。不显式收场就留下一个**持互斥锁**的僵尸进程 —— 下一次安装/卸载
        // 会被「已在运行」永久挡住（二次复审 P0）。
        Closed += (_, _) => Application.Current.Shutdown();
        MouseLeftButtonDown += (_, ev) =>
        {
            if (ev.Source is ButtonBase or TextBox) return;
            try { DragMove(); } catch { /* 拖动中还原等场景忽略 */ }
        };
    }

    // ---------- 窗控与拖动 ----------

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Source is Button) return;
        try { DragMove(); } catch { /* 拖动中还原等场景忽略 */ }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        // 安装中途关闭 = 中止：步骤不原子（旧服务已删、文件写了一半），
        // 提示一句再放走；非安装中直接关。
        if (_phase == Phase.Running)
        {
            var ok = MessageBox.Show(this, _verb + "尚未完成，确定退出吗？\n\n退出后旧版本可能已被移除，建议重新运行安装程序完成" + _verb + "。",
                "NetPeek 安装程序", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.No;
            if (!ok) return;
            _cts?.Cancel(); // 确认退出：RunSteps 跑完当前一步后不再启动后续步骤
        }
        Close();
    }

    /// WindowStyle=None 的窗口在 Win11 上是直角无描边，贴在浅色桌面上边缘发虚。
    /// 让 DWM 画系统圆角 + 1px line 色描边（与主窗口 chrome 同色）。Win10 不认这两个属性，
    /// 调用返回失败码，忽略即可——维持直角。
    private void ApplyWindowCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
        int border = 0x003E3632; // COLORREF 0x00BBGGRR = #32363E（tokens: line）
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ---------- 欢迎页 ----------

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择安装位置",
            InitialDirectory = Directory.Exists(DirBox.Text) ? DirBox.Text : null,
        };
        if (dialog.ShowDialog(this) != true) return;
        DirBox.Text = ResolveBrowseDir(dialog.FolderName, _registeredDir);
    }

    private static string ResolveBrowseDir(string picked, string? registeredDir)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        // 选回已登记的目录时保留原位置，即使目录不叫 NetPeek。
        if (string.Equals(full, registeredDir, StringComparison.OrdinalIgnoreCase)) return registeredDir!;
        // 新位置仍把所选父目录（包括盘根）当作 NetPeek 子目录的上一级。
        return string.Equals(Path.GetFileName(full), "NetPeek", StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.Combine(full, "NetPeek");
    }

    /// 目录下方的提示行：平时显示所需/可用空间，校验失败时由 ShowDirError 换成红字。
    private void RefreshDirHint()
    {
        DirHint.Foreground = (Brush)FindResource("Text3Brush");
        try
        {
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(DirBox.Text));
            var drive = new DriveInfo(root!);
            DirHint.Text = drive.IsReady
                ? $"所需空间约 {InstallFlow.FormatSize(_need)}，{drive.Name.TrimEnd('\\')} 可用 {InstallFlow.FormatSize(drive.AvailableFreeSpace)}"
                : "";
        }
        catch
        {
            DirHint.Text = ""; // 输入到一半的路径（空串、只有盘符…）不提示，点安装时再统一校验
        }
    }

    private void ShowDirError(string message)
    {
        DirHint.Foreground = (Brush)FindResource("ErrBrush");
        DirHint.Text = message;
    }

    private void OnInstallClick(object sender, RoutedEventArgs e) => TryStartRun(DirBox.Text);

    private void TryStartRun(string path)
    {
        string dir;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("请填写安装位置。");
            dir = InstallFlow.ValidateDir(path.Trim());
            if (!_preview) InstallFlow.Preflight(dir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            ShowStartError("安装位置不是有效的路径，请重新填写。");
            return;
        }
        catch (Exception ex)
        {
            ShowStartError(ex.Message);
            return;
        }

        if (_phase == Phase.Failed && !_preview) SetupLog.Write("用户点击重试");
        StartRun(dir);
    }

    private void ShowStartError(string message)
    {
        if (_phase == Phase.Failed)
        {
            // 未开始任何步骤：留在失败页，不重置进度，也不再次补偿。
            FailReason.Text = "重试前检查未通过：" + message;
            FailDetail.Text = "未开始重试，也未执行清理。";
        }
        else
        {
            ShowDirError(message);
        }
    }

    // ---------- 进度页：运行 / 失败 / 重试 ----------

    private void StartRun(string dir)
    {
        _cts = new CancellationTokenSource();
        _flow = new InstallFlow(dir, DesktopShortcutBox.IsChecked == true);
        var steps = _flow.BuildSteps();
        SwitchTo(ProgressPage);
        ResetProgress(steps);
        RunSteps(steps, dir);
    }

    /// 失败后重试：同一目录，重新预检通过后再从头跑。步骤本身可重入，不需要额外回滚。
    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_phase == Phase.Failed && _flow is { } flow) TryStartRun(flow.InstallDir);
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        _phase = Phase.Welcome;
        SwitchTo(WelcomePage);
        RefreshDirHint();
        DirBox.Focus();
        DirBox.SelectAll();
    }

    /// 经 explorer 打开日志：本进程持管理员令牌，直接 Start 记事本会得到一个提权的编辑器；
    /// explorer 把请求转给用户会话里已在跑的 shell，以普通身份用默认程序打开。
    private void OnOpenLogClick(object sender, RoutedEventArgs e)
    {
        var target = File.Exists(SetupLog.FilePath) ? SetupLog.FilePath : SetupLog.Dir;
        var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { Process.Start(new ProcessStartInfo(explorer, "\"" + target + "\"") { UseShellExecute = true }); }
        catch { /* 打不开就算了，路径已经写在失败面板里 */ }
    }

    private void ResetProgress(IReadOnlyList<InstallFlow.Step> steps)
    {
        _phase = Phase.Running;
        ProgressTitle.Text = _preview ? "正在预览" + _verb + "流程…" : "正在" + _verb + "…";
        FailPanel.Visibility = Visibility.Collapsed;
        Bar.Foreground = (Brush)FindResource("AccentBrush");
        SetBar(0, animate: false);
        BuildStepList(steps);
    }

    private void ShowFailure(int index, string stepTitle, Exception ex)
    {
        _phase = Phase.Failed;
        MarkStep(index, StepState.Failed, "失败");
        // 没跑到的步骤收起来：失败面板要占三四行，六行步骤全留着会把标题和按钮挤出窗口
        for (var i = index + 1; i < _rows.Count; i++)
            ((FrameworkElement)StepList.Children[i]).Visibility = Visibility.Collapsed;
        ProgressTitle.Text = _verb + "失败";
        Bar.Foreground = (Brush)FindResource("ErrBrush");
        var (reason, raw) = SetupErrors.Describe(ex);
        FailReason.Text = $"「{stepTitle}」没有完成：{reason}";
        var detail = new List<string>();
        if (!string.IsNullOrEmpty(raw) && raw != reason) detail.Add("系统信息：" + raw);
        if (!_preview)
        {
            detail.Add("已撤销本次注册的服务与卸载项；已写入的文件保留，重试会覆盖。");
            detail.Add("日志：" + SetupLog.FilePath);
        }
        FailDetail.Text = string.Join("\n", detail);
        FailPanel.Visibility = Visibility.Visible;
    }

    /// 步骤驱动。preview 模式：不执行动作，按固定节奏推进，供截屏验收。
    /// 真实流程每步写 ProgramData\NetPeek\setup.log（用户报障的唯一证据面），
    /// 失败时调 Compensate 尽力清理已注册的服务/快捷方式/卸载键，然后原地展开失败面板。
    private async void RunSteps(IReadOnlyList<InstallFlow.Step> steps, string dir)
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        if (!_preview) SetupLog.Write(_verb + "开始，目标目录=" + dir + "，版本=" + InstallFlow.VersionText());
        for (var i = 0; i < steps.Count; i++)
        {
            if (ct.IsCancellationRequested) return; // 用户已确认退出：止步于当前进度
            ProgressCount.Text = $"{i + 1} / {steps.Count}";
            MarkStep(i, StepState.Running);
            try
            {
                string? note = null;
                if (_preview)
                {
                    // 慢速推进：给截屏留时间窗（autoRun 档由跨进程编排触发，节奏放宽到 3s/步）
                    await Task.Delay(_autoRun ? 3000 : 600, ct);
                }
                else
                {
                    note = await Task.Run(steps[i].Run);
                    SetupLog.Write($"步骤完成[{i}]：{steps[i].Title}" + (string.IsNullOrEmpty(note) ? "" : "（" + note + "）"));
                }
                MarkStep(i, StepState.Done, note);
                SetBar((i + 1) * 100.0 / steps.Count);
            }
            catch (OperationCanceledException)
            {
                return; // 等待推进时被取消：与循环头的检查同语义，安静收场
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return; // 窗口已关：不再补偿、不再改界面

                if (!_preview)
                {
                    SetupLog.Write($"步骤失败[{i}]：{steps[i].Title}：{SetupErrors.ForLog(ex)}");
                    MarkStep(i, StepState.Failed, "失败");
                    ProgressTitle.Text = "正在撤销本次改动…";
                    var comp = new List<string>();
                    var failed = i; // 闭包里不能捕获循环变量的后续值
                    try { await Task.Run(() => _flow!.Compensate(failed, comp)); }
                    catch { /* 补偿尽力而为 */ }
                    foreach (var line in comp) SetupLog.Write("补偿清理：" + line);
                }

                ShowFailure(i, steps[i].Title, ex);
                return;
            }
        }
        if (!_preview) SetupLog.Write(_verb + "完成");
        _phase = Phase.Done;
        SetBar(100);
        SwitchTo(DonePage);
        DoneTitle.Text = _verb + "完成";
        DoneNote.Text = "已安装到 " + dir +
                        (_preview ? "\n（预览模式：未写入任何文件、未注册任何服务）"
                                  : "\n采集服务已随系统启动，打开主界面即可查看实时流量。");
    }

    private void OnFinishClick(object sender, RoutedEventArgs e)
    {
        if (RunNowBox.IsChecked == true && _preview == false)
        {
            // 提权进程直接 Start 子进程会继承管理员令牌；主应用不需要也不该要管理员。
            // 经 explorer 拉起即以普通用户身份运行。explorer.exe 在 Windows 目录（非 System32），
            // 用绝对路径避免裸名按搜索顺序被植入劫持。
            var exe = Path.Combine(_flow!.InstallDir, Defs.AppExeName);
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, "\"" + exe + "\"")
            {
                UseShellExecute = true,
            });
        }
        Close();
    }

    // ---------- 离屏验收（App.ShotAll 调用）----------

    /// 进度页：「2 完成 + 1 进行」。
    public void EnterProgressShot()
    {
        SwitchTo(ProgressPage);
        var steps = new InstallFlow(Defs.DefaultInstallDir).BuildSteps();
        ResetProgress(steps);
        MarkStep(0, StepState.Done, "没有发现旧版本");
        MarkStep(1, StepState.Done, Defs.DefaultInstallDir);
        MarkStep(2, StepState.Running);
        ProgressCount.Text = $"3 / {steps.Count}";
        SetBar(2 * 100.0 / steps.Count, animate: false);
    }

    /// 失败页：用本次报障的真实异常（系统英文原文）走一遍翻译，看最终呈现。
    public void EnterFailShot()
    {
        SwitchTo(ProgressPage);
        var steps = new InstallFlow(Defs.DefaultInstallDir).BuildSteps();
        ResetProgress(steps);
        MarkStep(0, StepState.Done, "没有发现旧版本");
        ProgressCount.Text = $"2 / {steps.Count}";
        SetBar(100.0 / steps.Count, animate: false);
        var inner = new InvalidOperationException("The security identifier is not allowed to be the owner of this object.");
        ShowFailure(1, steps[1].Title, new InvalidOperationException(
            "无法设置安装目录的访问权限（" + Defs.DefaultInstallDir + "）。请换一个本机 NTFS 磁盘上的目录后重试。", inner));
    }

    public void EnterDoneShot()
    {
        SwitchTo(DonePage);
        SetBar(100, animate: false);
        DoneNote.Text = "已安装到 " + Defs.DefaultInstallDir +
                        "\n采集服务已随系统启动，打开主界面即可查看实时流量。";
    }

    // ---------- 页面切换与步骤渲染 ----------

    private void SwitchTo(UIElement page)
    {
        WelcomePage.Visibility = page == WelcomePage ? Visibility.Visible : Visibility.Collapsed;
        ProgressPage.Visibility = page == ProgressPage ? Visibility.Visible : Visibility.Collapsed;
        DonePage.Visibility = page == DonePage ? Visibility.Visible : Visibility.Collapsed;
    }

    /// 进度条缓动到目标值：WebView2 这类长步骤之后硬跳一大截很突兀。
    /// 系统关了动画（客户区动画）时直接跳；截图走 animate:false 拿确定值。
    private void SetBar(double value, bool animate = true)
    {
        value = Math.Clamp(value, 0, 100);
        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            Bar.BeginAnimation(RangeBase.ValueProperty, null);
            Bar.Value = value;
            return;
        }
        Bar.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private void BuildStepList(IReadOnlyList<InstallFlow.Step> steps)
    {
        StepList.Children.Clear();
        _rows.Clear();
        foreach (var step in steps)
        {
            var glyph = new Border { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            var title = new TextBlock
            {
                Text = step.Title,
                FontSize = 13,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var detail = new TextBlock
            {
                FontSize = 12,
                Foreground = (Brush)FindResource("Text3Brush"),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var line = new DockPanel { Margin = new Thickness(0, 9, 0, 0), LastChildFill = true };
            DockPanel.SetDock(glyph, Dock.Left);
            DockPanel.SetDock(title, Dock.Left);
            line.Children.Add(glyph);
            line.Children.Add(title);
            line.Children.Add(detail);
            StepList.Children.Add(line);
            var row = new StepRow(glyph, title, detail);
            _rows.Add(row);
            MarkStep(_rows.Count - 1, StepState.Pending);
        }
    }

    /// 状态语义色对齐 v2：进行=反白（accent）、完成=--ok、失败=--error、待办=text-3。
    /// 细节行放步骤返回的说明（目录、服务名、WebView2 版本…），满了就省略号截断。
    private void MarkStep(int index, StepState state, string? detail = null)
    {
        if (index < 0 || index >= _rows.Count) return;
        var row = _rows[index];
        row.Spin?.BeginAnimation(RotateTransform.AngleProperty, null); // 停掉上一态的转圈
        row.Spin = null;

        var (titleBrush, glyph) = state switch
        {
            StepState.Running => ("TextBrush", (UIElement)SpinnerGlyph(row)),
            StepState.Done => ("Text2Brush", StrokeGlyph("M4,8.5 L7,11.5 L12.5,5", "OkBrush")),
            StepState.Failed => ("ErrBrush", StrokeGlyph("M5,5 L11,11 M11,5 L5,11", "ErrBrush")),
            _ => ("Text3Brush", (UIElement)new System.Windows.Shapes.Ellipse
            {
                Width = 5, Height = 5,
                Fill = (Brush)FindResource("Text3Brush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            }),
        };
        row.Glyph.Child = glyph;
        row.Title.Foreground = (Brush)FindResource(titleBrush);
        row.Detail.Text = detail ?? "";
        row.Detail.Foreground = (Brush)FindResource(state == StepState.Failed ? "ErrBrush" : "Text3Brush");
    }

    private ShapePath StrokeGlyph(string data, string brushKey) => new()
    {
        Data = Geometry.Parse(data),
        Stroke = (Brush)FindResource(brushKey),
        StrokeThickness = 1.6,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
    };

    /// 进行中：270° 细弧匀速转圈。纯字符「▸」看不出有没有卡死，转圈能。
    private ShapePath SpinnerGlyph(StepRow row)
    {
        var spin = new RotateTransform(0, 8, 8);
        var arc = new ShapePath
        {
            Data = Geometry.Parse("M8,2.5 A5.5,5.5 0 1 1 2.5,8"),
            Stroke = (Brush)FindResource("TextBrush"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = spin,
        };
        if (SystemParameters.ClientAreaAnimation)
        {
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
            row.Spin = spin;
        }
        return arc;
    }
}
