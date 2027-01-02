namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Application.Espressif;

public partial class AiSettingsWindow : Window
{
    private readonly AiSettingsService settingsService;
    private readonly AiCredentialStore credentials;
    private readonly WebCredentialStore webCredentials;
    private readonly AiSettings savedSettings;
    private bool hasSavedKey;

    public AiSettingsWindow(AiSettingsService settingsService, AiCredentialStore credentials, WebCredentialStore webCredentials, AiSettings savedSettings,
        EspressifDocumentationService? espressifDocumentation = null, StudioX.Application.Mcp.AiMcpSettingsService? mcpSettings = null)
    {
        InitializeComponent();
        this.settingsService = settingsService;
        this.credentials = credentials;
        this.webCredentials = webCredentials;
        this.savedSettings = savedSettings;
        this.espressifDocumentation = espressifDocumentation;
        this.mcpSettings = mcpSettings;
        _ = LoadMcpAsync();
        BaseUrlInput.Text = savedSettings.BaseUrl;
        ModelInput.Text = savedSettings.Model;
        ContextWindowInput.Text = savedSettings.ContextWindowTokens?.ToString() ?? "";
        InlineCompletion.IsChecked = savedSettings.EnableInlineCompletion;
        BaseUrlInput.TextChanged += (_, _) =>
        {
            // 新地址可能已有独立密钥。即使它可用，也不能继承原地址的自动发送授权或待保存密钥。
            if (InlineCompletion.IsChecked == true)
            {
                InlineCompletion.IsChecked = false;
                AddressNotice.Visibility = Visibility.Visible;
            }
            KeyInput.Clear();
            hasSavedKey = false;
            DeleteKeyButton.IsEnabled = false;
            KeyState.Text = "API Key 按接口地址分别保存。";
        };
        BaseUrlInput.LostFocus += (_, _) => RefreshKeyState();
        InlineCompletion.Checked += (_, _) =>
        {
            AddressNotice.Visibility = Visibility.Collapsed;
            RefreshInlineCompletionHint();
        };
        InlineCompletion.Unchecked += (_, _) => RefreshInlineCompletionHint();
        KeyInput.PasswordChanged += (_, _) => RefreshInlineCompletionHint();
        RefreshKeyState();
        RefreshWebKeyState();
        RefreshEspressifState();
        Closed += EspressifSettings_Closed;
        Closed += (_, _) => mcpTokens.Clear();
    }

    private void RefreshKeyState()
    {
        var address = BaseUrlInput.Text.Trim();
        hasSavedKey = false;
        try
        {
            hasSavedKey = credentials.HasApiKey(address);
            KeyState.Text = hasSavedKey ? "已保存 API Key，留空不会更改。" : "当前地址尚未保存 API Key。";
        }
        catch (StudioX.Foundation.StudioXException ex)
        {
            KeyState.Text = ex.Message;
        }
        DeleteKeyButton.IsEnabled = hasSavedKey && address == savedSettings.BaseUrl;
        RefreshInlineCompletionHint();
    }

    private void RefreshInlineCompletionHint()
    {
        using var pendingKey = KeyInput.SecurePassword;
        InlineCompletionKeyHint.Visibility = InlineCompletion.IsChecked == true && !hasSavedKey && pendingKey.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshWebKeyState()
    {
        var hasKey = webCredentials.HasApiKey();
        var hasEnvironmentKey = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TAVILY_API_KEY"));
        WebKeyState.Text = hasKey ? "已保存 Tavily API Key；留空不会更改。" :
            hasEnvironmentKey ? "当前使用 TAVILY_API_KEY 环境变量；可在此保存密钥。" :
            "使用免密钥模式；可随时添加 API Key。";
        DeleteWebKeyButton.IsEnabled = hasKey;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        try
        {
            var contextText = ContextWindowInput.Text.Trim();
            if (contextText.Length > 0 && !int.TryParse(contextText, out _))
            {
                throw new ArgumentException("上下文窗口必须是正整数 token 数。");
            }
            var settings = savedSettings with
            {
                BaseUrl = BaseUrlInput.Text.Trim(),
                Model = ModelInput.Text.Trim(),
                ContextWindowTokens = contextText.Length == 0 ? null : int.Parse(contextText),
                EnableInlineCompletion = InlineCompletion.IsChecked == true
            };
            AiSettingsService.Validate(settings);
            var key = KeyInput.Password.Trim();
            if (key.Length > 2560 || key.Any(c => c is < '!' or > '~'))
            {
                throw new ArgumentException("API Key 格式无效。");
            }
            var webKey = WebKeyInput.Password.Trim();
            if (webKey.Length > 2560 || webKey.Any(c => c is < '!' or > '~'))
            {
                throw new ArgumentException("Tavily API Key 格式无效。");
            }
            await SaveMcpAsync();
            if (key.Length > 0)
            {
                credentials.SetApiKey(key, settings.BaseUrl);
            }
            if (webKey.Length > 0)
            {
                webCredentials.SetApiKey(webKey);
            }
            // 密钥或其他设置保存失败时，不提前开启自动发送代码的选项。
            await settingsService.SaveAsync(settings);
            KeyInput.Clear();
            WebKeyInput.Clear();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = true;
        }
    }

    private void DeleteKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            credentials.DeleteApiKey(savedSettings.BaseUrl);
            KeyInput.Clear();
            RefreshKeyState();
            ErrorText.Text = "已删除该地址保存的 API Key。";
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void DeleteWebKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            webCredentials.DeleteApiKey();
            WebKeyInput.Clear();
            RefreshWebKeyState();
            ErrorText.Text = "已删除保存的 Tavily API Key。";
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
    }
}
