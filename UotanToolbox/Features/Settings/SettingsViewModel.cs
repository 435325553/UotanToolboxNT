using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Newtonsoft.Json;
using SukiUI;
using SukiUI.Dialogs;
using SukiUI.Enums;
using SukiUI.Models;
using SukiUI.Toasts;
using System;
using System.Net.Http;
using System.Threading.Tasks;
using UotanToolbox.Common;
using UotanToolbox.Utilities;

namespace UotanToolbox.Features.Settings;

public partial class SettingsViewModel : MainPageBase
{
    public Action<SukiBackgroundStyle>? BackgroundStyleChanged { get; set; }
    public Action<bool>? BackgroundAnimationsChanged { get; set; }
    public Action<bool>? BackgroundTransitionsChanged { get; set; }
    public Action<string?>? CustomBackgroundStyleChanged { get; set; }

    public IAvaloniaReadOnlyList<SukiColorTheme> AvailableColors { get; }
    public IAvaloniaReadOnlyList<SukiBackgroundStyle> AvailableBackgroundStyles { get; }
    public IAvaloniaReadOnlyList<string> CustomShaders { get; } = new AvaloniaList<string> { "Space", "Weird", "Clouds" };

    public AvaloniaList<string> LanguageList { get; } = [GetTranslation("Settings_Default"), "English", "简体中文"];
    [ObservableProperty] private string _selectedLanguageList = string.Empty;

    private readonly SukiTheme _theme = SukiTheme.GetInstance();

    [ObservableProperty] private bool _isLightTheme;
    [ObservableProperty] private SukiBackgroundStyle _backgroundStyle;
    [ObservableProperty] private bool _backgroundAnimations;
    [ObservableProperty] private bool _backgroundTransitions;
    [ObservableProperty] private bool _useNative = false;
    [ObservableProperty] private bool _useDebug = false;
    [ObservableProperty] private string _currentVersion = Global.currentVersion;
    [ObservableProperty] private string _binVersion = string.Empty;
    [ObservableProperty] private string _csvPath = Global.BootPatchPath;
    [ObservableProperty] private string _backPath = Global.backup_path;
    [ObservableProperty] private string _mouZei = "@某贼\r\n提供开发思路";
    [ObservableProperty] private string _kCN = "@剧毒的KCN\r\n安装器开发";
    [ObservableProperty] private string _aCA = "@小太阳ACA\r\n依赖支持";
    private string? _customShader;

    private static string GetTranslation(string key)
    {
        return FeaturesHelper.GetTranslation(key);
    }

    public SettingsViewModel() : base(GetTranslation("Sidebar_Settings"), MaterialIconKind.SettingsOutline, -200)
    {
        if (UotanToolbox.Settings.Default.Language is null or "")
        {
            SelectedLanguageList = GetTranslation("Settings_Default");
        }
        else if (UotanToolbox.Settings.Default.Language == "en-US")
        {
            SelectedLanguageList = "English";
        }
        else if (UotanToolbox.Settings.Default.Language == "zh-CN")
        {
            SelectedLanguageList = "简体中文";
        }

        // load user choice for native mode
        UseNative = UotanToolbox.Settings.Default.UseNative;

        _ = CheckBinVersion();
        AvailableBackgroundStyles = new AvaloniaList<SukiBackgroundStyle>(Enum.GetValues<SukiBackgroundStyle>());
        AvailableColors = _theme.ColorThemes;

        IsLightTheme = _theme.ActiveBaseTheme == ThemeVariant.Light;
        _theme.OnBaseThemeChanged += variant =>
            IsLightTheme = variant == ThemeVariant.Light;
        if (Global.isLightThemeChanged == false)
        {
            IsLightTheme = UotanToolbox.Settings.Default.IsLightTheme;
            Global.isLightThemeChanged = true;
        }
        _theme.OnColorThemeChanged += theme =>
        {
            // TODO: Implement a way to make this correct, might need to wrap the thing in a VM, this isn't ideal.
        };
    }

    public async Task CheckBinVersion()
    {
        BinVersion = await StringHelper.GetBinVersion();
    }

    partial void OnIsLightThemeChanged(bool value) =>
        _theme.ChangeBaseTheme(value ? ThemeVariant.Light : ThemeVariant.Dark);

    partial void OnSelectedLanguageListChanged(string value)
    {
        string? OldLanguage = null;
        if (value == GetTranslation("Settings_Default")) OldLanguage = "";
        else if (value == "English") OldLanguage = "en-US";
        else if (value == "简体中文") OldLanguage = "zh-CN";
        if (OldLanguage != UotanToolbox.Settings.Default.Language)
        {
            if (value == GetTranslation("Settings_Default")) UotanToolbox.Settings.Default.Language = "";
            else if (value == "English") UotanToolbox.Settings.Default.Language = "en-US";
            else if (value == "简体中文") UotanToolbox.Settings.Default.Language = "zh-CN";
            UotanToolbox.Settings.Default.Save();
            Global.MainToastManager.CreateToast().WithTitle($"{GetTranslation("Settings_LanguageHasBeenSet")}").WithContent(GetTranslation("Settings_RestartTheApplication")).OfType(NotificationType.Success).Dismiss().ByClicking().Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        }
    }

    [RelayCommand]
    private void SwitchToColorTheme(SukiColorTheme colorTheme)
    {
        _theme.ChangeColorTheme(colorTheme);
    }

    partial void OnUseNativeChanged(bool value)
    {
        UotanToolbox.Settings.Default.UseNative = value;
        UotanToolbox.Settings.Default.Save();
        if (value)
        {
            try
            {
                Global.MainDialogManager.CreateDialog()
                    .WithTitle(GetTranslation("Common_Warn"))
                    .OfType(NotificationType.Error)
                    .WithContent(GetTranslation("Settings_UseNativeTip"))
                    .Dismiss().ByClickingBackground().TryShow();
            }
            catch { }
        }
    }

    partial void OnUseDebugChanged(bool value)
    {
        if (value)
        {
            Environment.SetEnvironmentVariable("FASTBOOT_DEBUG", "1");
        }
        else
        {
            Environment.SetEnvironmentVariable("FASTBOOT_DEBUG", "0");
        }
    }

    partial void OnBackgroundStyleChanged(SukiBackgroundStyle value) =>
        BackgroundStyleChanged?.Invoke(value);

    partial void OnBackgroundAnimationsChanged(bool value) =>
        BackgroundAnimationsChanged?.Invoke(value);

    partial void OnBackgroundTransitionsChanged(bool value) =>
        BackgroundTransitionsChanged?.Invoke(value);

    [RelayCommand]
    private void TryCustomShader(string shaderType)
    {
        _customShader = _customShader == shaderType ? null : shaderType;
        CustomBackgroundStyleChanged?.Invoke(_customShader);
    }

    [RelayCommand]
    private void OpenURL(string url)
    {
        UrlUtilities.OpenURL(url);
    }

    [RelayCommand]
    private async Task GetUpdate()
    {
        try
        {
            using HttpClient client = new HttpClient();
            // 更新源改成本项目自己的 GitHub Release（原实现读官方 toolbox.uotan.cn，且只比较版本字符串是否相等）
            client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("UotanToolboxNT-UpdateChecker");
            client.Timeout = TimeSpan.FromSeconds(20);

            using HttpResponseMessage response = await client.GetAsync("https://api.github.com/repos/435325553/UotanToolboxNT/releases/latest");
            _ = response.EnsureSuccessStatusCode();
            string responseBody = await response.Content.ReadAsStringAsync();

            dynamic convertedBody = JsonConvert.DeserializeObject<dynamic>(responseBody) ?? throw new InvalidOperationException("empty response");
            string latestVersion = (string?)convertedBody.tag_name ?? string.Empty;
            string releaseContent = convertedBody.body == null ? string.Empty : (string)convertedBody.body;
            string releaseUrl = (string?)convertedBody.html_url ?? "https://github.com/435325553/UotanToolboxNT/releases";

            if (IsNewerVersion(latestVersion, Global.currentVersion))
            {
                Global.MainDialogManager.CreateDialog()
                    .WithTitle(GetTranslation("Settings_NewVersionAvailable"))
                    .WithContent(string.IsNullOrWhiteSpace(latestVersion) ? releaseContent : $"{latestVersion}\r\n\r\n{releaseContent}")
                    .OfType(NotificationType.Information)
                    .WithActionButton(GetTranslation("ConnectionDialog_GetUpdate"), _ => UrlUtilities.OpenURL(releaseUrl), true)
                    .WithActionButton(GetTranslation("ConnectionDialog_Cancel"), _ => { }, true)
                    .TryShow();
            }
            else
            {
                Global.MainDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("Settings_UpToDate")).Dismiss().ByClickingBackground().TryShow();
            }
        }
        catch (Exception e)
        {
            Global.MainDialogManager.CreateDialog().OfType(NotificationType.Error).WithTitle(GetTranslation("Common_Error")).WithActionButton(GetTranslation("Common_Know"), _ => { }, true).WithContent(e.Message).TryShow();
        }
    }

    /// <summary>
    /// 只有远端版本严格大于本地版本才算有新版本，避免出现「远端 3.7.2、本地 3.7.4 也提示更新」的情况。
    /// </summary>
    private static bool IsNewerVersion(string remoteVersion, string localVersion)
    {
        Version? remote = ParseVersion(remoteVersion);
        Version? local = ParseVersion(localVersion);
        return remote != null && local != null && remote > local;
    }

    private static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string text = value.Trim().TrimStart('v', 'V');
        int cut = text.IndexOfAny(['-', '+', ' ', '\r', '\n']);
        if (cut >= 0)
        {
            text = text[..cut];
        }
        return Version.TryParse(text, out Version? version) ? version : null;
    }
}