using System.Runtime.Versioning;
using System.Windows;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;

namespace RestoreDesktopIcons.Views;

[SupportedOSPlatform("windows6.0.6000")]
public partial class OwnerSamplesManagerWindow : Window
{
    private sealed class SampleRowViewModel
    {
        public required string Id { get; init; }
        public required string IndexTag { get; init; }
        public required string Label { get; init; }
        public required string TimeAndIdText { get; init; }
    }

    public bool HasChanges { get; private set; }

    public OwnerSamplesManagerWindow()
    {
        InitializeComponent();
        RefreshSamples();
    }

    private void RefreshSamples()
    {
        var samples = FaceOwnerRecognitionService.GetEnrolledSamples();
        var rows = new List<SampleRowViewModel>(samples.Count);
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            rows.Add(new SampleRowViewModel
            {
                Id = s.Id,
                IndexTag = $"#{i + 1}",
                Label = string.IsNullOrWhiteSpace(s.Label) ? $"样本 #{i + 1}" : s.Label,
                TimeAndIdText = $"录入时间：{s.EnrolledAt:yyyy-MM-dd HH:mm:ss}   ·   ID: {s.Id}"
            });
        }

        SamplesListBox.ItemsSource = rows;
        TxtSummary.Text = $"已录入 {samples.Count}/{FaceOwnerRecognitionService.MaxEnrolledSamples} 个主人人脸特征样本";
        TxtEmptyHint.Visibility = samples.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnClearAll.IsEnabled = samples.Count > 0;
    }

    private void BtnDeleteSample_Click(object sender, RoutedEventArgs e)
    {
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止删除主人人脸样本");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            ModernMessageBox.ShowWarning("正在执行认主核验或警戒待验，禁止在此期间删除主人样本。", "安全保护", this);
            return;
        }

        if (sender is not WpfButton btn || btn.Tag is not string id || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (FaceOwnerRecognitionService.RemoveOwnerSample(id))
        {
            HasChanges = true;
            SmartLockService.AddHistoryLog(
                "删除样本",
                "#F1F5F9",
                "#475569",
                $"用户已删除单条主人人脸样本 (ID={id})，当前剩余 {FaceOwnerRecognitionService.EnrolledSampleCount} 个样本");
            SmartLockService.NotifyOwnerProfileChanged();
            TrayIconService.UpdateMenuStates();
            RefreshSamples();
        }
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (FaceOwnerRecognitionService.EnrolledSampleCount == 0) return;

        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止清空全部主人人脸样本");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            ModernMessageBox.ShowWarning("正在执行认主核验或警戒待验，禁止在此期间清空主人样本。", "安全保护", this);
            return;
        }

        bool confirm = ModernMessageBox.ConfirmDelete(
            $"确定清空全部 {FaceOwnerRecognitionService.EnrolledSampleCount} 个已录入的主人人脸特征样本吗？\n清空后将自动退回基础人脸检测模式，直到您重新录入。",
            "清空主人样本",
            "确认清空",
            this);
        if (!confirm) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "确认弹窗期间进入认主核验/倒计时，已阻止清空全部主人样本");
            return;
        }

        FaceOwnerRecognitionService.ClearOwnerProfile();
        HasChanges = true;
        SmartLockService.AddHistoryLog("清空样本", "#F1F5F9", "#64748B", "用户已在样本管理中清空本地全部主人人脸特征样本");
        SmartLockService.NotifyOwnerProfileChanged();
        TrayIconService.UpdateMenuStates();
        RefreshSamples();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
