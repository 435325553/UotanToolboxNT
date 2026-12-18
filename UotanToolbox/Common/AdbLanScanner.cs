using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
/// 局域网 ADB 自动发现。
/// 1) 扫本机回环上的模拟器端口；
/// 2) 扫各在用网段的 5555（无线调试默认端口），超时的目标再用更长超时补扫一次；
/// 3) 只对「确认在线」的主机（端口被拒绝或已开放，说明主机存在）补扫常见模拟器端口，既快又不漏。
/// 命中后逐个 adb connect。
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

    /// <summary>局域网内其它电脑上的模拟器，只探测这几个最常见的端口（5555 已单独扫描）</summary>
    private static readonly int[] LanEmulatorPorts = [7555, 16384, 62001];

    /// <summary>第一轮探测超时。太短会漏掉冷 ARP / Wi-Fi 省电唤醒的主机（实测 192.168.2.113 冷启动约 340ms）</summary>
    private const int ProbeTimeoutMs = 2000;

    /// <summary>对第一轮超时的目标补扫一次用的超时</summary>
    private const int RetryTimeoutMs = 3500;

    /// <summary>本机回环响应很快，不需要等那么久</summary>
    private const int LocalProbeTimeoutMs = 600;

    private const int MaxConcurrency = 192;
    private const int MaxSubnets = 4;

    public static async Task<List<AdbScanResult>> ScanAsync(
        IProgress<string>? progress,
        CancellationToken token,
        IProgress<AdbScanResult>? liveResults = null)
    {
        List<AdbScanResult> results = [];

        // ---- 1. 本机回环上的模拟器端口 ----
        progress?.Report("正在探测本机模拟器端口...");
        List<(string Host, int Port)> localTargets = [.. EmulatorPorts.Select(p => ("127.0.0.1", p))];
        Dictionary<(string Host, int Port), PortProbeState> localProbed =
            await ProbeAsync(localTargets, LocalProbeTimeoutMs, progress, token);
        token.ThrowIfCancellationRequested();

        HashSet<string> aliveHosts = [];
        List<(string Host, int Port)> opened = [];
        foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in localProbed)
        {
            if (pair.Value == PortProbeState.Open)
            {
                opened.Add(pair.Key);
            }
        }

        // ---- 2. 各网段的 5555 ----
        List<Subnet> subnets = GetSubnets();
        if (subnets.Count > 0)
        {
            List<(string Host, int Port)> wirelessTargets = [];
            foreach (Subnet subnet in subnets)
            {
                progress?.Report($"扫描网段 {subnet.Prefix}.0/24 的 {WirelessAdbPort} 端口...");
                for (int i = 1; i <= 254; i++)
                {
                    wirelessTargets.Add(($"{subnet.Prefix}.{i}", WirelessAdbPort));
                }
            }

            Dictionary<(string Host, int Port), PortProbeState> firstPass =
                await ProbeAsync(wirelessTargets, ProbeTimeoutMs, progress, token);
            token.ThrowIfCancellationRequested();

            foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in firstPass)
            {
                if (pair.Value == PortProbeState.Open)
                {
                    opened.Add(pair.Key);
                }
                else if (pair.Value == PortProbeState.Refused)
                {
                    // 端口被拒绝说明主机在线，后面可以补扫它的模拟器端口
                    aliveHosts.Add(pair.Key.Host);
                }
            }

            // 一个都没扫到时才补扫一次（更长超时），避免正常情况白白多等十几秒
            if (!opened.Any(o => o.Port == WirelessAdbPort))
            {
                List<(string Host, int Port)> retryTargets =
                    [.. firstPass.Where(p => p.Value == PortProbeState.Timeout).Select(p => p.Key)];
                if (retryTargets.Count > 0)
                {
                    progress?.Report("暂未发现设备，对超时目标再用更长超时补扫一次...");
                    Dictionary<(string Host, int Port), PortProbeState> retryPass =
                        await ProbeAsync(retryTargets, RetryTimeoutMs, progress, token);
                    token.ThrowIfCancellationRequested();
                    foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in retryPass)
                    {
                        if (pair.Value == PortProbeState.Open)
                        {
                            opened.Add(pair.Key);
                        }
                        else if (pair.Value == PortProbeState.Refused)
                        {
                            aliveHosts.Add(pair.Key.Host);
                        }
                    }
                }
            }

            // ---- 3. 只在确认在线的主机上补扫模拟器端口 ----
            List<(string Host, int Port)> emulatorTargets = [];
            foreach (Subnet subnet in subnets.Where(s => s.HasGateway))
            {
                if (aliveHosts.Add(subnet.LocalIp))
                {
                    foreach (int port in EmulatorPorts)
                    {
                        emulatorTargets.Add((subnet.LocalIp, port));
                    }
                }
            }
            foreach (string host in aliveHosts)
            {
                foreach (int port in LanEmulatorPorts)
                {
                    if (!opened.Contains((host, port)))
                    {
                        emulatorTargets.Add((host, port));
                    }
                }
            }

            if (emulatorTargets.Count > 0)
            {
                progress?.Report($"在 {aliveHosts.Count} 台在线主机上查找模拟器端口...");
                Dictionary<(string Host, int Port), PortProbeState> emulatorProbed =
                    await ProbeAsync(emulatorTargets, RetryTimeoutMs, progress, token);
                token.ThrowIfCancellationRequested();
                foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in emulatorProbed)
                {
                    if (pair.Value == PortProbeState.Open)
                    {
                        opened.Add(pair.Key);
                    }
                }
            }
        }

        // 去重，本机回环优先，其次局域网
        List<(string Host, int Port)> distinct = [.. opened.Distinct()
            .OrderBy(t => t.Host == "127.0.0.1" ? 0 : 1)
            .ThenBy(t => t.Host)
            .ThenBy(t => t.Port)];

        if (distinct.Count == 0)
        {
            return results;
        }

        // ---- 4. 逐个 adb connect ----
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

        foreach ((string host, int port) in distinct)
        {
            token.ThrowIfCancellationRequested();
            AdbScanResult result = new() { Address = host, Port = port };
            string output;
            try
            {
                output = await CallExternalProgram.ADB($"connect {host}:{port}");
            }
            catch (Exception ex)
            {
                result.State = AdbScanState.Failed;
                result.Message = ex.Message;
                results.Add(result);
                liveResults?.Report(result);
                continue;
            }

            if (output.Contains("connected to", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("already connected", StringComparison.OrdinalIgnoreCase))
            {
                result.State = AdbScanState.Connected;
                result.Message = output.Trim();
                progress?.Report($"已连接 {host}:{port}");
            }
            else
            {
                result.State = AdbScanState.Failed;
                result.Message = string.IsNullOrWhiteSpace(output) ? "无响应" : output.Trim();
            }
            results.Add(result);
            liveResults?.Report(result);
        }

        return results;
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

                // 虚拟网卡（Tailscale / WSL / 虚拟机 / VPN 等）单地址 /32、/128，扫了也没用，直接跳过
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

        using SemaphoreSlim gate = new(MaxConcurrency);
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
                    if (count % 80 == 0)
                    {
                        progress?.Report($"已探测 {count}/{targets.Count}...");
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
            // 端口被主动拒绝 = 主机在线但该端口没开；其它（超时、不可达）按超时处理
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



