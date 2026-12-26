using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Views;

[SupportedOSPlatform("windows6.0.6000")]
public partial class ExplorerPopupGuardConfigWindow : Window
{
    private readonly ObservableCollection<ExplorerPopupGuardRecord> _records = [];
    private bool _isInitializing = true;
    private bool _isClosed;
    private bool _isManualRecoveryRunning;
    private bool _isDiagnosticRunning;
    private CancellationTokenSource? _diagnosticCts;

    private static readonly SolidColorBrush RunningPillBg = CreateFrozenBrush(0xDC, 0xFC, 0xE7);
    private static readonly SolidColorBrush RunningPillBorder = CreateFrozenBrush(0x86, 0xEF, 0xAC);
    private static readonly SolidColorBrush RunningDotBrush = CreateFrozenBrush(0x16, 0xA3, 0x4A);
    private static readonly SolidColorBrush RunningTextBrush = CreateFrozenBrush(0x15, 0x80, 0x3D);

    private static readonly SolidColorBrush StoppedPillBg = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush StoppedPillBorder = CreateFrozenBrush(0xCB, 0xD5, 0xE1);
    private static readonly SolidColorBrush StoppedDotBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush StoppedTextBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);

    private static readonly SolidColorBrush BannerSuccessBg = CreateFrozenBrush(0xF0, 0xFD, 0xF4);
    private static readonly SolidColorBrush BannerSuccessBorder = CreateFrozenBrush(0x86, 0xEF, 0xAC);
    private static readonly SolidColorBrush BannerSuccessTitle = CreateFrozenBrush(0x15, 0x80, 0x3D);

    private static readonly SolidColorBrush BannerInfoBg = CreateFrozenBrush(0xEF, 0xF6, 0xFF);
    private static readonly SolidColorBrush BannerInfoBorder = CreateFrozenBrush(0xBF, 0xDB, 0xFE);
    private static readonly SolidColorBrush BannerInfoTitle = CreateFrozenBrush(0x1E, 0x40, 0xAF);

    private static readonly SolidColorBrush BannerWarningBg = CreateFrozenBrush(0xFF, 0xFB, 0xEB);
    private static readonly SolidColorBrush BannerWarningBorder = CreateFrozenBrush(0xFD, 0xE6, 0x8A);
    private static readonly SolidColorBrush BannerWarningTitle = CreateFrozenBrush(0xB4, 0x53, 0x09);

    public ExplorerPopupGuardConfigWindow()
    {
        InitializeComponent();
        HistoryItemsControl.ItemsSource = _records;

        LoadInitialState();

        ExplorerPopupGuardService.StatusChanged += OnServiceStatusChanged;
        ExplorerPopupGuardService.RecordAdded += OnServiceRecordAdded;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void LoadInitialState()
    {
        _isInitializing = true;
        try
        {
            var settings = LayoutStorageService.LoadSettings();
            int maxCount = ExplorerPopupGuardService.NormalizeEvidenceMaxCount(settings.ExplorerPopupEvidenceMaxCount);

            ChkEnableAutoGuard.IsChecked = settings.ExplorerPopupGuardEnabled;
            ChkEnableEvidenceCapture.IsChecked = settings.ExplorerPopupEvidenceCaptureEnabled;
            ChkEnableEvidenceCapture.Content = $"触发恢复或诊断时自动截屏取证（自动保留最近 {maxCount} 张）";

            RefreshRuntimeStatusUi();
            ReloadHistoryList();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void RefreshRuntimeStatusUi()
    {
        if (_isClosed) return;

        var status = ExplorerPopupGuardService.GetRuntimeStatus();
        bool active = status.IsMonitoringEnabled && status.IsRunning;

        if (active)
        {
            StatusPillBorder.Background = RunningPillBg;
            StatusPillBorder.BorderBrush = RunningPillBorder;
            StatusDot.Fill = RunningDotBrush;
            TxtGuardStatus.Foreground = RunningTextBrush;
            TxtGuardStatus.Text = "自动守护运行中";
        }
        else if (status.IsMonitoringEnabled)
        {
            StatusPillBorder.Background = BannerWarningBg;
            StatusPillBorder.BorderBrush = BannerWarningBorder;
            StatusDot.Fill = BannerWarningTitle;
            TxtGuardStatus.Foreground = BannerWarningTitle;
            TxtGuardStatus.Text = "自动守护待启动";
        }
        else
        {
            StatusPillBorder.Background = StoppedPillBg;
            StatusPillBorder.BorderBrush = StoppedPillBorder;
            StatusDot.Fill = StoppedDotBrush;
            TxtGuardStatus.Foreground = StoppedTextBrush;
            TxtGuardStatus.Text = "自动守护已关闭";
        }

        string lastText = status.LastRecoveryTime.HasValue
            ? $" · 最近修复 {status.LastRecoveryTime.Value:HH:mm:ss}"
            : string.Empty;
        TxtRuntimeStats.Text =
            $"本次运行：自动修复 {status.AutoRecoveredCount} 次 · 手动修复 {status.ManualRecoveredCount} 次{lastText}";
    }

    private void ReloadHistoryList()
    {
        if (_isClosed) return;

        var list = ExplorerPopupGuardService.GetHistoryRecords();
        _records.Clear();
        foreach (var item in list)
        {
            _records.Add(item);
        }
        UpdateHistoryEmptyState();
    }

    private void UpdateHistoryEmptyState()
    {
        bool hasRecords = _records.Count > 0;
        TxtRecordCount.Text = $"{_records.Count} 条";
        EmptyStatePanel.Visibility = hasRecords ? Visibility.Collapsed : Visibility.Visible;
        HistoryScrollViewer.Visibility = hasRecords ? Visibility.Visible : Visibility.Collapsed;
        BtnClearHistory.IsEnabled = hasRecords;
    }

    private void OnServiceStatusChanged()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed) return;
            RefreshRuntimeStatusUi();
            var latestRecords = ExplorerPopupGuardService.GetHistoryRecords();
            if (latestRecords.Count != _records.Count)
            {
                ReloadHistoryList();
            }
        });
    }

    private void OnServiceRecordAdded(ExplorerPopupGuardRecord record)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed) return;

            if (_records.All(r => !string.Equals(r.Id, record.Id, StringComparison.Ordinal)))
            {
                _records.Insert(0, record);
                while (_records.Count > 100)
                {
                    _records.RemoveAt(_records.Count - 1);
                }
                UpdateHistoryEmptyState();
            }
        });
    }

    private void ShowResultBanner(string title, string body, BannerTone tone)
    {
        TxtResultTitle.Text = title;
        TxtResultBody.Text = body;

        switch (tone)
        {
            case BannerTone.Success:
                ResultBannerBorder.Background = BannerSuccessBg;
                ResultBannerBorder.BorderBrush = BannerSuccessBorder;
                TxtResultTitle.Foreground = BannerSuccessTitle;
                break;
            case BannerTone.Warning:
                ResultBannerBorder.Background = BannerWarningBg;
                ResultBannerBorder.BorderBrush = BannerWarningBorder;
                TxtResultTitle.Foreground = BannerWarningTitle;
                break;
            default:
                ResultBannerBorder.Background = BannerInfoBg;
                ResultBannerBorder.BorderBrush = BannerInfoBorder;
                TxtResultTitle.Foreground = BannerInfoTitle;
                break;
        }

        ResultBannerBorder.Visibility = Visibility.Visible;
    }

    private void ChkEnableAutoGuard_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        bool enabled = ChkEnableAutoGuard.IsChecked == true;
        var latest = LayoutStorageService.LoadSettings();
        latest.ExplorerPopupGuardEnabled = enabled;
        LayoutStorageService.SaveSettings(latest);
        ExplorerPopupGuardService.ApplySettings(latest);
        RefreshRuntimeStatusUi();
    }

    private void ChkEnableEvidenceCapture_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        bool captureEnabled = ChkEnableEvidenceCapture.IsChecked == true;
        var latest = LayoutStorageService.LoadSettings();
        latest.ExplorerPopupEvidenceCaptureEnabled = captureEnabled;
        LayoutStorageService.SaveSettings(latest);
        ExplorerPopupGuardService.ApplySettings(latest);
        RefreshRuntimeStatusUi();
    }

    private async void BtnManualRecover_Click(object sender, RoutedEventArgs e)
    {
        if (_isManualRecoveryRunning) return;
        _isManualRecoveryRunning = true;
        BtnManualRecover.IsEnabled = false;
        BtnManualRecover.Content = "⏳ 正在扫描修复...";

        try
        {
            var result = await ExplorerPopupGuardService.RunManualRecoveryAsync();
            if (!IsLoaded || _isClosed) return;

            if (result.FoundPopupCount == 0)
            {
                ShowResultBanner("未发现滞留弹窗", result.Summary, BannerTone.Info);
            }
            else if (result.HiddenPopupCount > 0)
            {
                ShowResultBanner(
                    $"手动修复完成（已隐藏 {result.HiddenPopupCount}/{result.FoundPopupCount} 个滞留弹窗）",
                    result.Summary,
                    BannerTone.Success);
            }
            else
            {
                ShowResultBanner("检测到滞留弹窗但未成功隐藏", result.Summary, BannerTone.Warning);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("[ExplorerPopupGuardUI] 手动一键修复异常", ex);
            if (!IsLoaded || _isClosed) return;
            ShowResultBanner("手动修复发生异常", ex.Message, BannerTone.Warning);
        }
        finally
        {
            _isManualRecoveryRunning = false;
            if (IsLoaded && !_isClosed)
            {
                BtnManualRecover.Content = "🔧 一键修复点击失灵";
                BtnManualRecover.IsEnabled = true;
                RefreshRuntimeStatusUi();
            }
        }
    }

    private async void BtnBlindSpotDiag_Click(object sender, RoutedEventArgs e)
    {
        if (_isDiagnosticRunning) return;
        _isDiagnosticRunning = true;
        BtnBlindSpotDiag.IsEnabled = false;

        _diagnosticCts?.Cancel();
        _diagnosticCts?.Dispose();
        _diagnosticCts = new CancellationTokenSource();
        var ct = _diagnosticCts.Token;

        var progress = new Progress<int>(sec =>
        {
            if (!IsLoaded || _isClosed) return;
            BtnBlindSpotDiag.Content = $"⏳ 请将鼠标移至失灵处 ({sec}s)...";
        });

        try
        {
            var record = await ExplorerPopupGuardService.RunBlindSpotDiagnosticAsync(progress, ct);
            if (!IsLoaded || _isClosed) return;

            string detail = $"{record.Summary}\n{record.HitComparisonText}";
            ShowResultBanner("🔍 盲区诊断抓取完成", detail, BannerTone.Info);
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或主动取消
        }
        catch (Exception ex)
        {
            AppLogger.Error("[ExplorerPopupGuardUI] 延时盲区诊断异常", ex);
            if (!IsLoaded || _isClosed) return;
            ShowResultBanner("盲区诊断发生异常", ex.Message, BannerTone.Warning);
        }
        finally
        {
            _isDiagnosticRunning = false;
            if (IsLoaded && !_isClosed)
            {
                BtnBlindSpotDiag.Content = "🔍 延时3秒盲区诊断";
                BtnBlindSpotDiag.IsEnabled = true;
            }
        }
    }

    private void BtnDismissBanner_Click(object sender, RoutedEventArgs e)
    {
        ResultBannerBorder.Visibility = Visibility.Collapsed;
    }

    private void BtnOpenEvidenceDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = ExplorerPopupGuardService.EvidenceDirectoryPath;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[ExplorerPopupGuardUI] 打开取证截图目录失败", ex);
            ModernMessageBox.ShowWarning($"无法打开取证目录：{ex.Message}", "打开取证目录", this);
        }
    }

    private void BtnOpenAppLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string logPath = AppLogger.LogFilePath;
            if (!File.Exists(logPath))
            {
                ModernMessageBox.ShowInfo($"运行日志文件尚未生成：\n{logPath}", "查看运行日志", this);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = logPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[ExplorerPopupGuardUI] 打开运行日志文件失败", ex);
            ModernMessageBox.ShowWarning($"打开运行日志失败：{ex.Message}", "查看运行日志", this);
        }
    }

    private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_records.Count == 0) return;

        bool confirmed = ModernMessageBox.Confirm(
            "确定要清空所有恢复与诊断历史记录吗？\n（已保存在取证目录中的 PNG 截图不会被删除。）",
            "确认清空记录",
            "清空记录",
            "取消",
            this);

        if (!confirmed) return;

        ExplorerPopupGuardService.ClearHistoryRecords();
        ReloadHistoryList();
        ResultBannerBorder.Visibility = Visibility.Collapsed;
    }

    private void BtnViewEvidence_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string fileName || string.IsNullOrWhiteSpace(fileName))
            return;

        string fullPath = ExplorerPopupGuardService.GetEvidenceFileFullPath(fileName);
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
        {
            ModernMessageBox.ShowInfo("该取证截图已超出保留上限并自动清理。", "查看取证截图", this);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fullPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ExplorerPopupGuardUI] 打开取证截图失败: {fullPath}", ex);
            ModernMessageBox.ShowWarning($"无法打开取证截图：{ex.Message}", "查看取证截图", this);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        ExplorerPopupGuardService.StatusChanged -= OnServiceStatusChanged;
        ExplorerPopupGuardService.RecordAdded -= OnServiceRecordAdded;

        if (_diagnosticCts != null)
        {
            try { _diagnosticCts.Cancel(); } catch { }
            try { _diagnosticCts.Dispose(); } catch { }
            _diagnosticCts = null;
        }

        base.OnClosed(e);
    }

    private enum BannerTone
    {
        Info,
        Success,
        Warning
    }
}
