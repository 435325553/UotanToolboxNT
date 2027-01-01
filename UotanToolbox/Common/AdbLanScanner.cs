using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UotanToolbox.Common;

internal enum AdbScanState
{
    PortOpen,
    Connected,
    Failed
}

internal enum PortProbeState
{
    Open,
    Refused,
    Timeout
}

internal sealed class AdbScanResult
{
    public string Address { get; init; } = "";
    public int Port { get; init; }
    public AdbScanState State { get; set; } = AdbScanState.PortOpen;
    public string Message { get; set; } = "";
    public string Endpoint => $"{Address}:{Port}";

    public override string ToString() => Endpoint;
}

/// <summary>
/// 局域网 ADB 自动发现。3.9.0 起改为「全段直扫」：
/// 对每个网段的 254 个地址逐个做 TCP 连接（5555），不依赖 ICMP ping、也不依赖 ARP 表里先有记录。
/// TCP 连接本身会让内核顺手做 ARP 解析，所以即使手机屏蔽 ping（息屏 Doze、路由器 ICMP 过滤），
/// 只要 5555 在监听就一定能被发现。
/// 扫到「有响应」（端口开放或被拒绝）的地址后，再补探常见模拟器端口；一台都没连上时自动重试。
/// </summary>
internal static class AdbLanScanner
{
    /// <summary>无线调试默认端口</summary>
    public const int WirelessAdbPort = 5555;

    /// <summary>常见模拟器的 adb 端口</summary>
    public static readonly int[] EmulatorPorts =
    [
        5555,                        // Android 官方模拟器、雷电、BlueStacks、Genymotion
        5557, 5565, 5585,            // 多开实例（官方模拟器/BlueStacks 依次递增）
        7555,                        // MuMu 模拟器 6
        16384,                       // MuMu 模拟器 12
        62001, 62025, 62026, 62027,  // 夜神模拟器
        21503,                       // 逍遥模拟器
    ];

    /// <summary>局域网内其它电脑上的模拟器，只探这几个最常见的端口（5555 已单独全段扫描）</summary>
    private static readonly int[] LanEmulatorPorts = [7555, 16384, 62001];

    /// <summary>全段探测单个地址的超时（ARP 命中通常几毫秒，未命中会等满这个时间）</summary>
    private const int ProbeTimeoutMs = 900;

    /// <summary>本机回环响应很快，不需要等那么久</summary>
    private const int LocalProbeTimeoutMs = 600;

    private const int ProbeConcurrency = 254;
    private const int MaxSubnets = 4;

    /// <summary>一台都没连上时的总扫描轮数（覆盖手机刚重启、adbd 还没监听的窗口）</summary>
    private const int MaxAttempts = 3;

    /// <summary>重试间隔（秒）</summary>
    private const int RetryDelaySeconds = 4;

    /// <summary>最近一次扫描的实测摘要，供界面显示（探测地址数 / 开放端口数 / 耗时）</summary>
    public static string LastSummary { get; private set; } = "";

    public static async Task<List<AdbScanResult>> ScanAsync(
        IProgress<string>? progress,
        CancellationToken token,
        IProgress<AdbScanResult>? liveResults = null)
    {
        Stopwatch watch = Stopwatch.StartNew();
        List<AdbScanResult> results = [];
        int addresses = 0;
        int openPorts = 0;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            (results, addresses, openPorts) = await ScanOnceAsync(progress, token, liveResults, attempt);
            LastSummary = $"{addresses} addr · {openPorts} open · {watch.Elapsed.TotalSeconds:F1}s";

            bool connected = results.Any(r => r.State == AdbScanState.Connected);
            if (connected || attempt >= MaxAttempts)
            {
                break;
            }

            // 没连上：可能是手机刚重启、adbd 还没开始监听，等一会儿再扫一遍
            progress?.Report($"未发现可连接的设备（{LastSummary}），{RetryDelaySeconds} 秒后重试（第 {attempt + 1}/{MaxAttempts} 轮）...");
            await Task.Delay(RetryDelaySeconds * 1000, token);
        }

        return results;
    }

    private static async Task<(List<AdbScanResult> Results, int Addresses, int OpenPorts)> ScanOnceAsync(
        IProgress<string>? progress,
        CancellationToken token,
        IProgress<AdbScanResult>? liveResults,
        int attempt)
    {
        List<(string Host, int Port)> opened = [];
        int addresses = 0;

        // ---- 1. 本机回环上的模拟器端口（和局域网扫描并行跑） ----
        progress?.Report(attempt > 1 ? $"第 {attempt} 轮：正在探测本机模拟器端口..." : "正在探测本机模拟器端口...");
        List<(string Host, int Port)> localTargets = [.. EmulatorPorts.Select(p => ("127.0.0.1", p))];
        Task<Dictionary<(string Host, int Port), PortProbeState>> localTask =
            ProbeAsync(localTargets, LocalProbeTimeoutMs, progress, token);

        // ---- 2. 每个网段：254 个地址全段直扫 5555 ----
        foreach (Subnet subnet in GetSubnets())
        {
            progress?.Report($"正在扫描网段 {subnet.Prefix}.0/24：254 个地址逐个探测 {WirelessAdbPort}...");

            List<(string Host, int Port)> sweep = [];
            for (int i = 1; i <= 254; i++)
            {
                sweep.Add(($"{subnet.Prefix}.{i}", WirelessAdbPort));
            }

            Dictionary<(string Host, int Port), PortProbeState> probed =
                await ProbeAsync(sweep, ProbeTimeoutMs, progress, token);
            token.ThrowIfCancellationRequested();
            addresses += sweep.Count;

            // 端口开放 = 就是它；端口被拒绝 = 主机在线但没开 5555（这些地址顺手补探模拟器端口）
            HashSet<string> responsive = [];
            int openInSubnet = 0;
            foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in probed)
            {
                if (pair.Value == PortProbeState.Open)
                {
                    opened.Add(pair.Key);
                    openInSubnet++;
                    _ = responsive.Add(pair.Key.Host);
                }
                else if (pair.Value == PortProbeState.Refused)
                {
                    _ = responsive.Add(pair.Key.Host);
                }
            }

            progress?.Report($"网段 {subnet.Prefix}.0/24：254 个地址扫描完成，响应 {responsive.Count} 台，开放 {WirelessAdbPort} 端口 {openInSubnet} 个");

            List<(string Host, int Port)> extra = [];
            foreach (string host in responsive)
            {
                foreach (int port in LanEmulatorPorts)
                {
                    extra.Add((host, port));
                }
            }
            // 本机自己也可能被模拟器监听在局域网地址上
            foreach (int port in EmulatorPorts)
            {
                extra.Add((subnet.LocalIp, port));
            }

            if (extra.Count > 0)
            {
                Dictionary<(string Host, int Port), PortProbeState> more =
                    await ProbeAsync(extra, ProbeTimeoutMs, progress, token);
                token.ThrowIfCancellationRequested();
                foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in more)
                {
                    if (pair.Value == PortProbeState.Open && !opened.Contains(pair.Key))
                    {
                        opened.Add(pair.Key);
                    }
                }
            }
        }

        // ---- 3. 收拢本机回环结果 ----
        Dictionary<(string Host, int Port), PortProbeState> localProbed = await localTask;
        foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in localProbed)
        {
            if (pair.Value == PortProbeState.Open && !opened.Contains(pair.Key))
            {
                opened.Add(pair.Key);
            }
        }

        // 去重：本机回环优先，其次局域网
        List<(string Host, int Port)> distinct = [.. opened.Distinct()
            .OrderBy(t => t.Host == "127.0.0.1" ? 0 : 1)
            .ThenBy(t => t.Host)
            .ThenBy(t => t.Port)];

        int openPorts = distinct.Count;
        if (distinct.Count == 0)
        {
            return ([], addresses, 0);
        }

        // ---- 4. 清理 adb 里已经失联的旧连接，避免「already connected」的假成功 ----
        Dictionary<string, string> states = await GetAdbStatesAsync();
        List<string> staleEndpoints = [.. states
            .Where(s => s.Key.Contains(':') && !string.Equals(s.Value, "device", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Key)];
        foreach (string stale in staleEndpoints)
        {
            try
            {
                _ = await CallExternalProgram.ADB($"disconnect {stale}");
            }
            catch
            {
                // 清理失败不影响后续连接
            }
        }

        // ---- 5. 逐个 adb connect ----
        progress?.Report($"发现 {distinct.Count} 个开放端口，正在尝试 adb 连接...");
        try
        {
            // 先把 adb server 拉起来：server 未启动时第一次 connect 会被拖慢甚至误判失败
            _ = await CallExternalProgram.ADB("start-server");
        }
        catch
        {
            // 启动失败就交给后面的 connect 自己报错
        }

        List<AdbScanResult> results = [];
        foreach ((string host, int port) in distinct)
        {
            token.ThrowIfCancellationRequested();
            AdbScanResult result = new() { Address = host, Port = port };
            string endpoint = $"{host}:{port}";
            string output;
            try
            {
                output = await CallExternalProgram.ADB($"connect {endpoint}");
            }
            catch (Exception ex)
            {
                result.State = AdbScanState.Failed;
                result.Message = ex.Message;
                results.Add(result);
                liveResults?.Report(result);
                continue;
            }

            // adb 对「记录里还有这条连接」的地址会直接回 already connected，
            // 哪怕设备早已失联，所以必须用 devices 的真实状态确认。
            string state = await GetSingleAdbStateAsync(endpoint);
            if (!string.Equals(state, "device", StringComparison.OrdinalIgnoreCase) &&
                output.Contains("already connected", StringComparison.OrdinalIgnoreCase))
            {
                // 记录是假的：断开后重连一次
                _ = await CallExternalProgram.ADB($"disconnect {endpoint}");
                output = await CallExternalProgram.ADB($"connect {endpoint}");
                state = await GetSingleAdbStateAsync(endpoint);
            }

            if (string.Equals(state, "device", StringComparison.OrdinalIgnoreCase))
            {
                result.State = AdbScanState.Connected;
                result.Message = output.Trim();
                progress?.Report($"已连接 {endpoint}");
            }
            else
            {
                result.State = AdbScanState.Failed;
                result.Message = state switch
                {
                    "offline" => "已失联（offline），已清理该连接记录",
                    "unauthorized" => "未授权，请在看板上确认 USB 调试",
                    "" => string.IsNullOrWhiteSpace(output) ? "无响应" : output.Trim(),
                    _ => string.IsNullOrWhiteSpace(state) ? output.Trim() : state
                };
                if (string.Equals(state, "offline", StringComparison.OrdinalIgnoreCase))
                {
                    _ = await CallExternalProgram.ADB($"disconnect {endpoint}");
                }
            }
            results.Add(result);
            liveResults?.Report(result);
        }

        return (results, addresses, openPorts);
    }

    /// <summary>读取 adb devices 的 地址->状态 映射</summary>
    private static async Task<Dictionary<string, string>> GetAdbStatesAsync()
    {
        Dictionary<string, string> states = [];
        try
        {
            string output = await CallExternalProgram.ADB("devices");
            foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) ||
                    trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("*", StringComparison.Ordinal))
                {
                    continue;
                }
                string[] parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    states[parts[0]] = parts[1];
                }
            }
        }
        catch
        {
            // 读不到状态就按未知处理
        }
        return states;
    }

    private static async Task<string> GetSingleAdbStateAsync(string endpoint)
    {
        Dictionary<string, string> states = await GetAdbStatesAsync();
        return states.TryGetValue(endpoint, out string? state) ? state : string.Empty;
    }

    private sealed record Subnet(string Prefix, bool HasGateway, string LocalIp);

    private static List<Subnet> GetSubnets()
    {
        List<Subnet> subnets = [];
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                // 虚拟网卡（Tailscale / WSL / VPN 等）单地址 /32，扫了也没用，直接跳过
                bool hasGateway = nic.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress ip = addr.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    if (addr.PrefixLength > 30)
                    {
                        continue;
                    }

                    byte[] bytes = ip.GetAddressBytes();
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254))
                    {
                        continue;
                    }

                    string prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}";
                    if (subnets.Any(s => s.Prefix == prefix && s.LocalIp == ip.ToString()))
                    {
                        continue;
                    }
                    subnets.Add(new Subnet(prefix, hasGateway, ip.ToString()));
                }
            }
        }
        catch
        {
            // 拿不到网卡信息时只扫描本机模拟器端口
        }

        return [.. subnets.OrderByDescending(s => s.HasGateway).Take(MaxSubnets)];
    }

    private static async Task<Dictionary<(string Host, int Port), PortProbeState>> ProbeAsync(
        List<(string Host, int Port)> targets,
        int timeoutMs,
        IProgress<string>? progress,
        CancellationToken token)
    {
        Dictionary<(string Host, int Port), PortProbeState> states = [];
        if (targets.Count == 0)
        {
            return states;
        }

        using SemaphoreSlim gate = new(ProbeConcurrency);
        List<Task> tasks = [];
        int finished = 0;

        foreach ((string host, int port) in targets)
        {
            await gate.WaitAsync(token);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    PortProbeState state = await IsPortOpenAsync(host, port, timeoutMs, token);
                    lock (states)
                    {
                        states[(host, port)] = state;
                    }
                }
                finally
                {
                    _ = gate.Release();
                    int count = Interlocked.Increment(ref finished);
                    if (count % 80 == 0 && targets.Count > 80)
                    {
                        progress?.Report($"已探测 {count}/{targets.Count} 个地址...");
                    }
                }
            }, token));
        }

        await Task.WhenAll(tasks);
        lock (states)
        {
            return new Dictionary<(string Host, int Port), PortProbeState>(states);
        }
    }

    private static async Task<PortProbeState> IsPortOpenAsync(string host, int port, int timeoutMs, CancellationToken token)
    {
        using TcpClient client = new();
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            return PortProbeState.Open;
        }
        catch (SocketException ex)
        {
            // 端口被主动拒绝 = 主机在线但该端口没开
            return ex.SocketErrorCode == SocketError.ConnectionRefused
                ? PortProbeState.Refused
                : PortProbeState.Timeout;
        }
        catch (OperationCanceledException)
        {
            return PortProbeState.Timeout;
        }
        catch
        {
            return PortProbeState.Timeout;
        }
    }
}
