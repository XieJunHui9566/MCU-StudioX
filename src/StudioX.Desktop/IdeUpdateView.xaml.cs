namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application.Updates;

public partial class IdeUpdateView : UserControl
{
    public IdeUpdateView() => InitializeComponent();

    internal void ShowState(IdeUpdateState? state, IdeUpdateProgress? progress, bool canCancel,
        string? notice = null, bool failed = false)
    {
        var idle = progress is null;
        Installed.Text = state is null ? ProductInfo.DisplayName : $"MCU StudioX {state.Version}  ·  本机修订 {state.Revision}";
        Set(CheckedAt, state?.LastChecked is { } time ? $"上次检查  {time.ToLocalTime():yyyy-MM-dd HH:mm}" : null);
        Set(Previous, string.IsNullOrWhiteSpace(state?.LastResult) ? null : $"上次更新  {state.LastResult}");
        Set(Offer, state?.Offer is { } offer ? $"在线修订 {offer.Revision}  ·  {Bytes(offer.Size)}" : null);
        Set(Notes, state?.Offer?.Notes);
        Message.SetResourceReference(TextBlock.ForegroundProperty, failed ? "DiagnosticError" : "Text");
        if (progress is null)
        {
            Message.Text = notice ?? state?.Message ?? "尚未检查更新。";
            Transfer.IsIndeterminate = false;
            Transfer.Visibility = Visibility.Collapsed;
        }
        else
        {
            Report(progress);
        }

        var available = state is { Ready: true } or { Offer: not null };
        GetUpdate.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        GetUpdate.Content = state?.Ready == true ? "重启并更新" : "后台下载";
        GetUpdate.IsEnabled = idle;
        CheckNow.SetResourceReference(StyleProperty, available ? typeof(Button) : "PrimaryButton");
        CheckNow.IsEnabled = idle;
        Cancel.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        AutoCheck.IsChecked = state?.AutoCheck == true;
        AutoDownload.IsChecked = state?.AutoDownload == true;
        AutoCheck.IsEnabled = idle && state != null;
        AutoDownload.IsEnabled = idle && state?.AutoCheck == true;
    }

    internal void Report(IdeUpdateProgress progress)
    {
        Transfer.Visibility = Visibility.Visible;
        Transfer.IsIndeterminate = progress.Total <= 0;
        Transfer.Maximum = Math.Max(1, progress.Total);
        Transfer.Value = Math.Clamp(progress.Received, 0, Transfer.Maximum);
        Message.Text = progress.Total <= 0 ? progress.Message
            : $"{progress.Message}  ·  {Bytes(progress.Received)} / {Bytes(progress.Total)}";
    }

    private static string Bytes(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576d:0.##} MiB"
        : bytes >= 1024 ? $"{bytes / 1024d:0.##} KiB" : $"{bytes} B";

    private static void Set(TextBlock label, string? text)
    {
        label.Text = text;
        label.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }
}
