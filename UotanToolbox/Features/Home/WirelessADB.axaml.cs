using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SukiUI.Controls;
using SukiUI.Dialogs;
using SukiUI.Toasts;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UotanToolbox.Common;


namespace UotanToolbox.Features.Home;

public partial class WirelessADB : SukiWindow
{
    private const double AspectRatio = 900.0 / 600.0;
    private Size _lastSize = new Size(900, 600);
    private readonly ISukiDialogManager _thisDialogManager = new SukiDialogManager();
    private readonly ISukiToastManager _thisToastManager = new SukiToastManager();
    private static IImage? image;
    private static string GetTranslation(string key) => FeaturesHelper.GetTranslation(key);
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _lanScanCts;
    private readonly ObservableCollection<string> _foundDevices = [];
    private bool _lanScanning;

    // 无操作 30 秒自动关窗：标题栏显示倒计时，光标在输入框里时暂停
    private const int AutoCloseSeconds = 30;
    private readonly DispatcherTimer _autoCloseTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _autoCloseSecondsLeft = AutoCloseSeconds;
    private string _baseTitle = string.Empty;

    public static Bitmap ConvertToBitmap(byte[] imageData)
    {
        using (var stream = new MemoryStream(imageData))
        {
            return new Bitmap(stream);
        }
    }

    public WirelessADB()
    {
        InitializeComponent();
        image = QRCode.Source;
        DialogHost.Manager = _thisDialogManager;
        ToastHost.Manager = _thisToastManager;
        AutoScanButton.Content = GetTranslation("Home_AutoScan");
        ScanTip.Text = GetTranslation("Home_AutoScanTip");
        ScanStatus.Text = string.Empty;
        FoundList.ItemsSource = _foundDevices;
        StartScanm();
        QRCode.Source = ConvertToBitmap(ADBPairHelper.QRCodeInit(Global.serviceID, Global.password));
        this.GetObservable(ClientSizeProperty).Subscribe(OnClientSizeChanged);
        this.CanResize = Global.SetResize;
        Closed += OnClosed;

        _baseTitle = string.IsNullOrWhiteSpace(Title) ? "无线连接" : Title!;
        _autoCloseTimer.Tick += AutoCloseTimer_Tick;
        UpdateAutoCloseTitle(paused: false);
        _autoCloseTimer.Start();
    }

    private void AutoCloseTimer_Tick(object? sender, EventArgs e)
    {
        // 鼠标点进输入框（IP和端口 / 配对码）就不自动关，避免正在输入被关掉
        bool typing = IPAndPort.IsKeyboardFocusWithin || PairingCode.IsKeyboardFocusWithin;
        if (typing)
        {
            UpdateAutoCloseTitle(paused: true);
            return;
        }

        _autoCloseSecondsLeft--;
        if (_autoCloseSecondsLeft <= 0)
        {
            _autoCloseTimer.Stop();
            Close();
            return;
        }

        UpdateAutoCloseTitle(paused: false);
    }

    private void UpdateAutoCloseTitle(bool paused)
    {
        Title = paused
            ? $"{_baseTitle}（自动关闭已暂停：正在输入）"
            : $"{_baseTitle}（{_autoCloseSecondsLeft} 秒后自动关闭）";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _autoCloseTimer.Stop();
        _autoCloseTimer.Tick -= AutoCloseTimer_Tick;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
        _lanScanCts?.Cancel();
        _lanScanCts?.Dispose();
        _lanScanCts = null;
    }

    private void OnClientSizeChanged(Size newSize)
    {
        double deltaWidth = Math.Abs(newSize.Width - _lastSize.Width);
        double deltaHeight = Math.Abs(newSize.Height - _lastSize.Height);

        if (deltaWidth > deltaHeight)
        {
            double expectedHeight = newSize.Width / AspectRatio;
            if (Math.Abs(newSize.Height - expectedHeight) > 1)
                this.Height = expectedHeight;
        }
        else
        {
            double expectedWidth = newSize.Height * AspectRatio;
            if (Math.Abs(newSize.Width - expectedWidth) > 1)
                this.Width = expectedWidth;
        }

        _lastSize = new Size(this.Width, this.Height);
    }

    private async void SetOH(object sender, RoutedEventArgs args)
    {
        if (OHCheck.IsChecked == true)
        {
            WTW.IsEnabled = false;
            PairingCode.IsEnabled = false;
            QRCode.Source = image;
        }
        else
        {
            WTW.IsEnabled = true;
            PairingCode.IsEnabled = true;
            // 重新生成二维码，确保 serviceID/password 与 StartScanm 一致
            QRCode.Source = ConvertToBitmap(ADBPairHelper.QRCodeInit(Global.serviceID, Global.password));
        }
    }

    private async void StartScanm()
    {
        _scanCts = new CancellationTokenSource();
        await ADBPairHelper.ScanmDNS(Global.serviceID, Global.password, _thisDialogManager, _scanCts.Token);
    }

    /// <summary>
    /// 自动扫描：本机模拟器端口 + 局域网 5555 + 主网段模拟器端口，命中后直接 adb connect。
    /// </summary>
    private async void AutoScanClick(object sender, RoutedEventArgs args)
    {
        if (_lanScanning)
        {
            return;
        }

        _lanScanning = true;
        AutoScanButton.IsEnabled = false;
        _foundDevices.Clear();
        ScanStatus.Text = GetTranslation("Home_AutoScanRunning");
        _lanScanCts?.Dispose();
        _lanScanCts = new CancellationTokenSource();
        CancellationToken token = _lanScanCts.Token;
        bool scanFinished = false;

        try
        {
            Progress<string> progress = new(text =>
            {
                // 扫描结束后不再接受扫描器进度文，避免把最终结果行覆盖掉
                if (!scanFinished)
                {
                    ScanStatus.Text = text;
                }
            });
            // 每连上一台就立刻显示，不用等全部扫完
            Progress<AdbScanResult> liveResults = new(result =>
            {
                if (result.State == AdbScanState.Connected &&
                    !_foundDevices.Any(item => item.Contains(result.Endpoint, StringComparison.Ordinal)))
                {
                    _foundDevices.Add($"✔ {result.Endpoint}   {GetTranslation("WirelessADB_Connected")}");
                }
            });
            List<AdbScanResult> results = await AdbLanScanner.ScanAsync(progress, token, liveResults);
            scanFinished = true;
            token.ThrowIfCancellationRequested();

            int connected = 0;
            string firstAddress = string.Empty;
            string firstLanAddress = string.Empty;
            foreach (AdbScanResult result in results)
            {
                bool ok = result.State == AdbScanState.Connected;
                if (ok)
                {
                    connected++;
                    if (string.IsNullOrEmpty(firstAddress))
                    {
                        firstAddress = result.Endpoint;
                    }

                    // 局域网真机优先于本机模拟器端口：IP 框和主界面下拉框都切到它
                    if (string.IsNullOrEmpty(firstLanAddress) &&
                        !result.Endpoint.StartsWith("127.", StringComparison.Ordinal))
                    {
                        firstLanAddress = result.Endpoint;
                    }
                }
                string state = ok ? GetTranslation("WirelessADB_Connected") : result.Message;
                string line = $"{(ok ? "✔" : "✖")} {result.Endpoint}   {state}";
                if (!_foundDevices.Any(item => item.Contains(result.Endpoint, StringComparison.Ordinal)))
                {
                    _foundDevices.Add(line);
                }
            }

            if (connected > 0)
            {
                string targetAddress = string.IsNullOrEmpty(firstLanAddress) ? firstAddress : firstLanAddress;
                IPAndPort.Text = targetAddress;
                ScanStatus.Text = string.Format(GetTranslation("Home_AutoScanDone"), connected) + $"  [{AdbLanScanner.LastSummary}]";
                // 不再弹模态框：结果直接写在状态行，下面列表就是明细，不会挡住任何东西
                // 刷新设备列表 + 切主界面下拉框：整段丢到后台，不再堵住扫描按钮
                _ = AfterConnectAsync(targetAddress);
            }
            else if (results.Count == 0)
            {
                ScanStatus.Text = GetTranslation("Home_AutoScanNone") + $"  [{AdbLanScanner.LastSummary}]";
            }
            else
            {
                ScanStatus.Text = string.Format(GetTranslation("Home_AutoScanFail"), results.Count) + $"  [{AdbLanScanner.LastSummary}]";
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或用户取消，不提示
        }
        catch (Exception ex)
        {
            ScanStatus.Text = ex.Message;
        }
        finally
        {
            _lanScanning = false;
            AutoScanButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 扫描连上之后的后处理：刷新设备列表、刷新主页设备信息、把下拉框切到新设备。
    /// 全部丢在后台跑，失败也不影响已经建立的连接。
    /// </summary>
    private static async Task AfterConnectAsync(string deviceId)
    {
        try
        {
            await Global.DeviceManager.ScanAsync();
            await Global.DeviceManager.ScanAsync();
        }
        catch
        {
            // 刷新失败不影响连接结果
        }

        try
        {
            await GetDevicesInfo.SetDevicesInfoLittle();
        }
        catch
        {
            // 主页信息刷新失败不影响连接结果
        }

        await SwitchMainSelectionAsync(deviceId);
    }

    /// <summary>
    /// 把主界面设备下拉框切到刚连上的设备。不等待、不抛异常，避免拖慢扫描流程。
    /// </summary>
    private static async Task SwitchMainSelectionAsync(string deviceId)
    {
        try
        {
            HomeViewModel? home = GlobalData.MainViewModelInstance?.DemoPages.OfType<HomeViewModel>().FirstOrDefault();
            if (home == null || string.IsNullOrEmpty(deviceId))
            {
                return;
            }

            await home.SelectDeviceAsync(deviceId);
        }
        catch
        {
            // 切换失败不影响连接结果
        }
    }

    private async void WConnect(object sender, RoutedEventArgs args)
    {
        string input = IPAndPort.Text ?? string.Empty;
        string password = PairingCode.Text ?? string.Empty;
        Connect.IsBusy = true;
        ConnectPanel.IsEnabled = false;
        try
        {
            if (string.IsNullOrEmpty(input))
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(GetTranslation("Common_EnterAll")).Dismiss().ByClickingBackground().TryShow();
                return;
            }

            if (OHCheck.IsChecked == true)
            {
                string result = await CallExternalProgram.HDC($"tconn {input}");
                if (result.Contains("Connect OK"))
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("WirelessADB_Connect")).Dismiss().ByClickingBackground().TryShow();
                }
                else
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(result).Dismiss().ByClickingBackground().TryShow();
                }
                return;
            }

            // 场景 1：纯 IP（不含端口）+ 无配对码 → 直接 adb connect <IP>（兼容默认端口或 adbd 已在监听）
            // 场景 2：IP:port 形式 + 有配对码 → adb pair <IP:port> <code>，再 adb connect <IP:5555>
            // 场景 3：IP:port 形式 + 无配对码 → 直接 adb connect <IP:port>
            bool hasPort = input.Contains(':');
            bool hasPairCode = !string.IsNullOrEmpty(password);

            if (!hasPort && !hasPairCode)
            {
                string connectResult = await CallExternalProgram.ADB($"connect {input}");
                if (connectResult.Contains("connected to") || connectResult.Contains("already connected"))
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("WirelessADB_Connect")).Dismiss().ByClickingBackground().TryShow();
                }
                else
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(connectResult).Dismiss().ByClickingBackground().TryShow();
                }
                return;
            }

            if (hasPort && !hasPairCode)
            {
                string connectResult = await CallExternalProgram.ADB($"connect {input}");
                if (connectResult.Contains("connected to") || connectResult.Contains("already connected"))
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("WirelessADB_Connect")).Dismiss().ByClickingBackground().TryShow();
                }
                else
                {
                    _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(connectResult).Dismiss().ByClickingBackground().TryShow();
                }
                return;
            }

            // 有配对码：先 pair，再用 host + 默认端口 connect
            string pairResult = await CallExternalProgram.ADB($"pair {input} {password}");
            if (!pairResult.Contains("Successfully paired to "))
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(pairResult).Dismiss().ByClickingBackground().TryShow();
                return;
            }

            // 从 input 中提取 host，使用默认 5555 端口连接
            string host = input;
            int colonIdx = input.IndexOf(':');
            if (colonIdx >= 0)
            {
                host = input.Substring(0, colonIdx);
            }
            string connectAddr = $"{host}:5555";
            string connectResult2 = await CallExternalProgram.ADB($"connect {connectAddr}");
            if (connectResult2.Contains("connected to") || connectResult2.Contains("already connected"))
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("WirelessADB_Connect")).Dismiss().ByClickingBackground().TryShow();
            }
            else
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(pairResult + "\n" + connectResult2).Dismiss().ByClickingBackground().TryShow();
            }
        }
        finally
        {
            Connect.IsBusy = false;
            ConnectPanel.IsEnabled = true;
        }
    }

    private async void TWConnect(object sender, RoutedEventArgs args)
    {
        if (!await GetDevicesInfo.SetDevicesInfoLittle())
        {
            _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(GetTranslation("Common_NotConnected")).Dismiss().ByClickingBackground().TryShow();
            return;
        }

        MainViewModel sukiViewModel = GlobalData.MainViewModelInstance;
        if (sukiViewModel.Status != GetTranslation("Home_Android"))
        {
            _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(GetTranslation("Common_OpenADB")).Dismiss().ByClickingBackground().TryShow();
            return;
        }

        Connect.IsBusy = true;
        ConnectPanel.IsEnabled = false;
        try
        {
            string output = await CallExternalProgram.ADB($"-s {Global.thisdevice} shell ip addr show to 0.0.0.0/0 scope global");
            string pattern = @"inet\s+(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})/";

            Match match = Regex.Match(output, pattern);

            if (!match.Success)
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(output).Dismiss().ByClickingBackground().TryShow();
                return;
            }

            output = await CallExternalProgram.ADB($"-s {Global.thisdevice} tcpip 5555");
            if (!output.Contains("restarting"))
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(output).Dismiss().ByClickingBackground().TryShow();
                return;
            }

            // 等待 adbd 在 TCP 端口重启，避免竞态条件导致 connect 失败
            await Task.Delay(2000);

            string ip = match.Groups[1].Value;
            string output2 = await CallExternalProgram.ADB($"connect {ip}:5555");
            if (output2.Contains("connected to") || output2.Contains("already connected"))
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Succ")).OfType(NotificationType.Success).WithContent(GetTranslation("WirelessADB_Connect")).Dismiss().ByClickingBackground().TryShow();
            }
            else
            {
                _thisDialogManager.CreateDialog().WithTitle(GetTranslation("Common_Error")).OfType(NotificationType.Error).WithContent(output + "\n" + output2).Dismiss().ByClickingBackground().TryShow();
            }
        }
        finally
        {
            Connect.IsBusy = false;
            ConnectPanel.IsEnabled = true;
        }
    }
}
