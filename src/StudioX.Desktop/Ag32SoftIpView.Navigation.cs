namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Engine;

public partial class Ag32SoftIpView
{
    internal event Action? StateChanged;
    internal bool HasChanges => !blocks.SequenceEqual(Original);
    internal int Count => blocks.Length;
    internal bool InDetail => DetailContent.Content != null;
    internal bool Busy => saving || DetailContent.Content is Ag32IpWizardView { IsWriting: true };
    private Action? cancelDetail;
    private IInputElement? previousFocus;

    internal void SetLinks(Ag32InterconnectLink[] draft)
    {
        if (links.SequenceEqual(draft))
        {
            return;
        }
        links = draft;
        Refresh(active, keepField: true);
    }

    private void ToggleTools_Click(object sender, RoutedEventArgs e)
    {
        var panel = sender == ShowPalette ? Palette : sender == ShowExamples ? Examples : PackageActions;
        var expand = panel.Visibility != Visibility.Visible;
        HideTools();
        if (expand)
        {
            panel.Visibility = Visibility.Visible;
        }
    }

    private void HideTools() => Examples.Visibility = Palette.Visibility = PackageActions.Visibility = Visibility.Collapsed;

    private void ShowDetail(string title, FrameworkElement page, Action? onCancel = null)
    {
        HideTools();
        previousFocus = Keyboard.FocusedElement;
        cancelDetail = onCancel;
        DetailTitle.Text = title;
        DetailContent.Content = page;
        Design.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Visible;
        StateChanged?.Invoke();
        if (IsVisible)
        {
            BackToDesign.Focus();
        }
    }

    private void ShowDesign()
    {
        cancelDetail = null;
        Detail.Visibility = Visibility.Collapsed;
        DetailContent.Content = null;
        Design.Visibility = Visibility.Visible;
        StateChanged?.Invoke();
        if (previousFocus is UIElement { IsVisible: true } element)
        {
            element.Focus();
        }
        else
        {
            ShowPalette.Focus();
        }
        previousFocus = null;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Back();
    internal bool Back()
    {
        if (Busy)
        {
            packageCheck?.Cancel();
            return true;
        }
        if (InDetail)
        {
            var cancel = cancelDetail;
            ShowDesign();
            cancel?.Invoke();
            return true;
        }
        if (!Palette.IsVisible && !Examples.IsVisible && !PackageActions.IsVisible)
        {
            return false;
        }
        HideTools();
        return true;
    }

    private void Editor_KeyDown(object sender, KeyEventArgs e)
    {
        if (Busy || InDetail || Keyboard.FocusedElement is TextBox { IsReadOnly: false } ||
            Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.Z or Key.Y))
        {
            return;
        }
        if (e.Key == Key.Z)
        {
            Restore(undo, redo);
        }
        else
        {
            Restore(redo, undo);
        }
        e.Handled = true;
    }

    private void ShowChoices(string title, Panel choices) =>
        ShowDetail(title, new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = choices
        });

    private void AddChoice(Panel choices, string title, Func<Task> action, string? tip = null)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            ToolTip = tip,
            MinWidth = 220,
            MaxWidth = 400,
            Margin = new Thickness(0, 0, 10, 10)
        };
        button.Click += async (_, _) =>
        {
            ShowDesign();
            await action();
        };
        choices.Children.Add(button);
    }
}
