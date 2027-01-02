namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;

public partial class Ag32InterconnectView
{
    private TaskCompletionSource<bool>? discardDecision;
    private Ag32SoftIpView? ipEditor;
    internal event Action? DraftChanged;
    internal event Action? ExplainRequested;
    private void ExplainAi_Click(object sender, RoutedEventArgs e) => ExplainRequested?.Invoke();
    internal bool HasChanges => !Links.SequenceEqual(plan.Links) || ipEditor?.HasChanges == true;
    internal bool HasDraft => HasChanges || !string.IsNullOrWhiteSpace(PortName.Text) || ipEditor?.DetailContent.Content is Ag32IpWizardView;
    internal bool Busy => saving || ipEditor?.Busy == true;

    internal void ShowApplyError(string message)
    {
        if (IpTab.IsSelected && ipEditor != null)
        {
            ipEditor.Report(message, true);
        }
        else
        {
            Report(message, true);
        }
    }

    private void Page_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Pages || plan == null)
        {
            return;
        }
        if (IpTab.IsSelected)
        {
            if (ipEditor == null)
            {
                ipEditor = new Ag32SoftIpView(snapshot, Links, ApplyIpsAsync)
                {
                    SelfTest = SelfTest,
                    CheckPackage = CheckPackage,
                    IpLibrary = IpLibrary,
                    CheckPendingPort = UnfinishedPort
                };
                ipEditor.StateChanged += UpdateDraftState;
                ipEditor.ExplainAi.Click += ExplainAi_Click;
                IpTab.Content = ipEditor;
            }
            else
            {
                ipEditor.SetLinks(Links);
            }
        }
        else
        {
            ApplyButton.IsEnabled = validDraft && HasChanges;
            QueueWires();
        }
        UpdateDraftState();
    }

    private Task ApplyIpsAsync(Ag32SoftIp[] ips) => save(Links, ips);

    private void UpdateDraftState()
    {
        var count = ipEditor?.Count ?? plan.Ips.Length;
        var ipChanged = ipEditor?.HasChanges == true;
        var busy = ipEditor?.Busy == true;
        IpTab.Header = $"轻量 IP · {count}" + (ipChanged ? " *" : "");
        GpioTab.Header = Links.SequenceEqual(plan.Links) ? "GPIO 连线" : "GPIO 连线 *";
        GpioTab.IsEnabled = !busy && ipEditor?.InDetail != true;
        ApplyButton.Content = ipChanged ? "检查 IP 与连线" : "应用并生成";
        ApplyButton.ToolTip = ipChanged ? "请在轻量 IP 的端口清单中确认自动分配的 GPIO。" : null;
        DraftChanged?.Invoke();
    }

    internal void Back()
    {
        if (discardDecision != null)
        {
            CompleteDecision(false);
        }
        else if (IpTab.IsSelected && ipEditor?.Back() == true)
        {
            return;
        }
        else if (IpTab.IsSelected)
        {
            GpioTab.IsSelected = true;
        }
    }

    internal Task<bool> ConfirmDiscardAsync(string action)
    {
        if (Busy || discardDecision != null)
        {
            return Task.FromResult(false);
        }
        if (!HasDraft)
        {
            return Task.FromResult(true);
        }
        discardDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var wizard = ipEditor?.DetailContent.Content is Ag32IpWizardView;
        ExitReason.Text = (wizard ? "制作向导尚未完成。" : "片内互联草稿尚未应用。") + $"放弃更改并{action}？";
        Pages.IsEnabled = false;
        ExitNotice.Visibility = Visibility.Visible;
        KeepEditing.Focus();
        return discardDecision.Task;
    }

    private void Keep_Click(object sender, RoutedEventArgs e) => CompleteDecision(false);
    private void Discard_Click(object sender, RoutedEventArgs e) => CompleteDecision(true);
    private void CompleteDecision(bool discard)
    {
        var decision = discardDecision;
        discardDecision = null;
        ExitNotice.Visibility = Visibility.Collapsed;
        Pages.IsEnabled = true;
        (IpTab.IsSelected ? IpTab : GpioTab).Focus();
        decision?.TrySetResult(discard);
    }

    internal void Detach()
    {
        CancelSearch();
        ipEditor?.CancelPreview();
        if (discardDecision != null)
        {
            CompleteDecision(false);
        }
        if (ipEditor?.InDetail == true)
        {
            ipEditor.Back();
        }
    }

    internal Task ApplyDraftAsync()
    {
        if (Busy || !Pages.IsEnabled || ipEditor?.InDetail == true)
        {
            return Task.CompletedTask;
        }
        return IpTab.IsSelected && ipEditor != null ? ipEditor.ApplyDraftAsync() : ApplyLinksAsync();
    }
}
