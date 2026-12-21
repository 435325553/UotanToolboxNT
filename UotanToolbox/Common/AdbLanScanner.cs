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
/// 局域网 ADB 自动发现，两段式：
/// 1) 先找「活着的设备」：ICMP ping 扫一遍 + 读本机 ARP 邻居表（顺带把 ARP 缓存捂热，后面 TCP 连接就是毫秒级）；
/// 2) 只对存活主机探端口：5555（无线调试）+ 常见模拟器端口。
/// 存活主机上什么都没探到时才退回全 /24 盲扫，保证极端情况也不漏。命中后逐个 adb connect。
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

    /// <summary>局域网内其它电脑上的模拟器，只探这几个最常见的端口（5555 已单独扫描）</summary>
    private static readonly int[] LanEmulatorPorts = [7555, 16384, 62001];

    /// <summary>存活探测的 ping 超时</summary>
    private const int PingTimeoutMs = 700;

    /// <summary>存活主机上的端口探测超时（ARP 已热，通常几毫秒就回）</summary>
    private const int ProbeTimeoutMs = 800;

    /// <summary>退回全 /24 盲扫时的超时</summary>
    private const int BlindTimeoutMs = 2000;

    /// <summary>本机回环响应很快，不需要等那么久</summary>
    private const int LocalProbeTimeoutMs = 600;

    private const int ProbeConcurrency = 192;
    private const int PingConcurrency = 128;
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
        // 本机模拟器端口和局域网扫描并行跑，省掉将近 1 秒
        Task<Dictionary<(string Host, int Port), PortProbeState>> localTask =
            ProbeAsync(localTargets, LocalProbeTimeoutMs, progress, token);

        List<(string Host, int Port)> opened = [];

        // ---- 2. 每个网段：先找存活主机，再只探这些主机的端口 ----
        List<Subnet> subnets = GetSubnets();
        foreach (Subnet subnet in subnets)
        {
            progress?.Report($"正在查找网段 {subnet.Prefix}.0/24 的在线设备...");
            List<string> alive = await GetAliveHostsAsync(subnet, progress, token);
            token.ThrowIfCancellationRequested();

            HashSet<string> aliveSet = [.. alive];
            _ = aliveSet.Add(subnet.LocalIp);
            progress?.Report($"网段 {subnet.Prefix}.0/24 在线 {aliveSet.Count} 台，开始探测端口...");

            List<(string Host, int Port)> targets = [];
            foreach (string host in aliveSet)
            {
                if (host != subnet.LocalIp)
                {
                    targets.Add((host, WirelessAdbPort));
                }
                foreach (int port in LanEmulatorPorts)
                {
                    targets.Add((host, port));
                }
            }
            // 本机自己也可能是模拟器宿主
            foreach (int port in EmulatorPorts)
            {
                targets.Add((subnet.LocalIp, port));
            }

            Dictionary<(string Host, int Port), PortProbeState> probed =
                await ProbeAsync(targets, ProbeTimeoutMs, progress, token);
            token.ThrowIfCancellationRequested();

            bool subnetFound = false;
            foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in probed)
            {
                if (pair.Value == PortProbeState.Open)
                {
                    opened.Add(pair.Key);
                    subnetFound = true;
                }
            }

            // 存活主机上一个 ADB 端口都没有：可能这批主机屏蔽了 ICMP，退回全 /24 盲扫一次
            if (!subnetFound)
            {
                progress?.Report($"网段 {subnet.Prefix}.0/24 在在线设备上未找到端口，改为全段扫描...");
                List<(string Host, int Port)> blindTargets = [];
                for (int i = 1; i <= 254; i++)
                {
                    blindTargets.Add(($"{subnet.Prefix}.{i}", WirelessAdbPort));
                }

                // 已经 ping 过、ARP 是热的，没必要再等 2 秒；只有一台在线主机都没找到时才深度再扫
                bool deepScan = aliveSet.Count <= 1;
                Dictionary<(string Host, int Port), PortProbeState> blind =
                    await ProbeAsync(blindTargets, deepScan ? BlindTimeoutMs : 1200, progress, token);
                token.ThrowIfCancellationRequested();

                List<(string Host, int Port)> blindTimeouts = [];
                foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in blind)
                {
                    if (pair.Value == PortProbeState.Open)
                    {
                        opened.Add(pair.Key);
                        subnetFound = true;
                    }
                    else if (pair.Value == PortProbeState.Timeout)
                    {
                        blindTimeouts.Add(pair.Key);
                    }
                }

                if (!subnetFound && deepScan && blindTimeouts.Count > 0)
                {
                    progress?.Report("暂未发现设备，对超时目标再用更长超时补扫一次...");
                    Dictionary<(string Host, int Port), PortProbeState> retry =
                        await ProbeAsync(blindTimeouts, 3500, progress, token);
                    token.ThrowIfCancellationRequested();
                    foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in retry)
                    {
                        if (pair.Value == PortProbeState.Open)
                        {
                            opened.Add(pair.Key);
                            subnetFound = true;
                        }
                    }
                }
            }
        }

        Dictionary<(string Host, int Port), PortProbeState> localProbed = await localTask;
        foreach (KeyValuePair<(string Host, int Port), PortProbeState> pair in localProbed)
        {
            if (pair.Value == PortProbeState.Open)
            {
                opened.Add(pair.Key);
            }
        }

        // 去重：本机回环优先，其次局域网
        List<(string Host, int Port)> distinct = [.. opened.Distinct()
            .OrderBy(t => t.Host == "127.0.0.1" ? 0 : 1)
            .ThenBy(t => t.Host)
            .ThenBy(t => t.Port)];

        if (distinct.Count == 0)
        {
            return results;
        }

        // ---- 3. 清掉 adb 里已经失联的旧连接，避免「already connected」的假成功 ----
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

        return results;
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

    /// <summary>
    /// 找存活主机：ICMP ping + 本机 ARP 邻居表。
    /// ping 一遍顺带把 ARP 缓存填满，后面 TCP 连接就快；ARP 表能补上「屏蔽 ICMP 但确实是本网段设备」的主机。
    /// </summary>
    private static async Task<List<string>> GetAliveHostsAsync(Subnet subnet, IProgress<string>? progress, CancellationToken token)
    {
        HashSet<string> alive = [.. GetArpNeighbors(subnet.Prefix)];

        using SemaphoreSlim gate = new(PingConcurrency);
        List<Task> tasks = [];
        int finished = 0;
        for (int i = 1; i <= 254; i++)
        {
            string host = $"{subnet.Prefix}.{i}";
            await gate.WaitAsync(token);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    using Ping ping = new();
                    PingReply reply = await ping.SendPingAsync(host, PingTimeoutMs);
                    if (reply.Status == IPStatus.Success)
                    {
                        lock (alive)
                        {
                            _ = alive.Add(host);
                        }
                    }
                }
                catch
                {
                    // 单台探测异常不影响整轮
                }
                finally
                {
                    _ = gate.Release();
                    int count = Interlocked.Increment(ref finished);
                    if (count % 80 == 0)
                    {
                        progress?.Report($"已探测 {count}/254 台主机是否在线...");
                    }
                }
            }, token));
        }

        await Task.WhenAll(tasks);

        lock (alive)
        {
            return [.. alive.OrderBy(a => a)];
        }
    }

    /// <summary>读 Windows ARP 表里本网段的邻居（至少说明它在本网段出现过）</summary>
    private static List<string> GetArpNeighbors(string prefix)
    {
        List<string> hosts = [];
        try
        {
            ProcessStartInfo psi = new("arp", "-a")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process process = Process.Start(psi)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            foreach (string line in output.Split('\n'))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !parts[0].StartsWith(prefix + ".", StringComparison.Ordinal))
                {
                    continue;
                }

                string mac = parts[1].ToLowerInvariant();
                if (!Regex.IsMatch(mac, "^([0-9a-f]{2}-){5}[0-9a-f]{2}$"))
                {
                    continue;
                }
                // 过滤广播 / 组播 / 全零占位
                if (mac.StartsWith("ff-ff-ff") || mac.StartsWith("01-00-5e") ||
                    mac.StartsWith("00-00-00") || mac.StartsWith("33-33"))
                {
                    continue;
                }
                hosts.Add(parts[0]);
            }
        }
        catch
        {
            // 拿不到 ARP 表就只靠 ping
        }
        return hosts;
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


