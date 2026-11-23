using System.ComponentModel;
using System.Windows;

namespace RestoreDesktopIcons.Views;

public partial class SmartLockCountdownBanner : Window
{
    public event Action? CancelRequested;

    private bool _requireOwnerVerification;
    private bool _isWakeInputPrompt;
    private bool _allowProgrammaticClose;

    public SmartLockCountdownBanner()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public void ConfigureMode(bool requireOwnerVerification, bool isWakeInputPrompt)
    {
        _requireOwnerVerification = requireOwnerVerification;
        _isWakeInputPrompt = isWakeInputPrompt;

        if (requireOwnerVerification)
        {
            TxtIcon.Text = isWakeInputPrompt ? "🛡️" : "🔒";
            TxtSubtitle.Text = isWakeInputPrompt
                ? "未识别到主人正脸：请正对摄像头完成核验，期间键鼠操作不会跳过验证"
                : "认主模式已开启：移动键鼠或点击按钮将立即核验原主人身份";
            BtnAction.Content = isWakeInputPrompt ? "立即核验主人" : "我是主人 (立即验主)";
        }
        else
        {
            TxtIcon.Text = "🔒";
            TxtSubtitle.Text = "轻微移动鼠标、按任意键或点击右侧按钮即可立即取消";
            BtnAction.Content = "我在电脑前 (取消)";
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionTopCenter();
    }

    public void UpdateRemainingSeconds(int remainingSeconds, string? extraHint = null)
    {
        BtnAction.IsEnabled = true;

        if (_requireOwnerVerification && _isWakeInputPrompt)
        {
            TxtTitle.Text = $"空闲后检测到操作，请正对镜头核验主人 ({remainingSeconds}s)";
        }
        else if (_requireOwnerVerification)
        {
            TxtTitle.Text = $"检测到离席，即将自动锁屏 ({remainingSeconds}s)";
        }
        else
        {
            TxtTitle.Text = $"检测到屏幕前无人，即将自动锁屏 ({remainingSeconds}s)";
        }

        if (!string.IsNullOrWhiteSpace(extraHint))
        {
            TxtSubtitle.Text = extraHint;
        }
        PositionTopCenter();
    }

    public void ShowVerifyingState(bool verifyingOwner = false)
    {
        BtnAction.IsEnabled = false;
        TxtTitle.Text = verifyingOwner
            ? "正在核验操作者是否为原主人..."
            : "正在最终确认屏幕前是否有人...";
        TxtSubtitle.Text = verifyingOwner
            ? "请保持面向摄像头，确认原主人身份后将自动取消锁屏"
            : "正在静默抽检摄像头，请稍候...";
        PositionTopCenter();
    }

    public void ForceClose()
    {
        _allowProgrammaticClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 认主模式下禁止外部 Alt+F4 绕过倒计时横幅
        if (_requireOwnerVerification && !_allowProgrammaticClose)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void PositionTopCenter()
    {
        if (!IsLoaded) return;
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Top + 28;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        CancelRequested?.Invoke();
    }
}
