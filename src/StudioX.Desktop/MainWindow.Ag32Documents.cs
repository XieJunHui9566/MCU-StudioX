namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Foundation;

public partial class MainWindow
{
    private TextBlock? interconnectLabel;
    private Ag32InterconnectView? InterconnectDocument => Ag32InterconnectTab.Content as Ag32InterconnectView;

    private void ShowInterconnectDocument(Ag32InterconnectView editor, bool activate = true)
    {
        void UpdateTitle()
        {
            if (InterconnectDocument == editor && interconnectLabel != null)

            {
                interconnectLabel.Text = editor.HasDraft ? "AG32 片内互联 *" : "AG32 片内互联";
            }
        }
        editor.DraftChanged += UpdateTitle;
        editor.ExplainRequested += async () => await ExplainInterconnectAsync(editor);
        editor.CommandBindings.Add(new CommandBinding(ApplicationCommands.Help, Ag32IpHelp_Click));
        editor.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None)
            {
                return;
            }
            editor.Back();
            e.Handled = true;
        };
        Ag32InterconnectTab.Content = editor;
        UpdateTitle();
        if (activate)
        {
            ShowDocument(Ag32InterconnectTab);
        }
    }

    private void ShowAg32Import(Ag32ConfigurationPreviewView preview)
    {
        preview.CancelRequested += () => CloseAg32Tab(Ag32ImportTab);
        Ag32ImportTab.Content = preview;
        ShowDocument(Ag32ImportTab);
    }

    private async Task<bool> ConfirmAg32DraftAsync(string action)
    {
        if (InterconnectDocument is not { } editor)
        {
            return true;
        }
        if (editor.Busy)
        {
            Status.Text = "片内互联操作正在进行，请完成或取消后再关闭。";
            return false;
        }
        if (!editor.HasDraft)
        {
            return true;
        }
        ShowDocument(Ag32InterconnectTab);
        var discard = await editor.ConfirmDiscardAsync(action);
        // 整个工程切换完成前保留原文档，防止其他文档取消关闭时丢失草稿。
        if (discard && projectActionsBusy)
        {
            editor.Pages.IsEnabled = false;
        }
        return discard;
    }

    private void CloseAg32Tab(TabItem tab)
    {
        if (tab.Content == null)
        {
            return;
        }
        if (tab.Content is Ag32InterconnectView editor)
        {
            editor.Detach();
        }
        var selected = tab.IsSelected;
        tab.Content = null;
        tab.Visibility = Visibility.Collapsed;
        if (selected && !closing)
        {
            if (Ag32PinMappingTab.Visibility == Visibility.Visible)
            {
                ShowDocument(Ag32PinMappingTab);
            }
            else
            {
                ShowDocument(activeEditor?.Tab ?? WelcomeTab);
            }
        }
    }

    private void ClearAg32Documents()
    {
        CloseAg32Tab(Ag32InterconnectTab);
        CloseAg32Tab(Ag32ImportTab);
    }

    private void RequireAppliedInterconnect()
    {
        if (InterconnectDocument is not ({ HasChanges: true } or { Busy: true }))
        {
            return;
        }
        ShowDocument(Ag32InterconnectTab);
        throw new StudioXException("AG32_INTERCONNECT", "请先完成片内互联操作并应用连线与 IP，再继续。");
    }
}
