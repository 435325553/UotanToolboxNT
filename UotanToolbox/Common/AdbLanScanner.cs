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
/// 局域网 ADB 自动发现：先在本地网段做 TCP 端口探测，再对开放端口执行 adb connect。
/// 探测范围 = 本机回环的模拟器端口 + 各网段的 5555（无线调试默认端口）+ 主网段上的模拟器端口。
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

    private const int ProbeTimeoutMs = 350;
    private const int MaxConcurrency = 128;
    private const int MaxSubnets = 4;

    public static async Task<List<AdbScanResult>> ScanAsync(IProgress<string>? progress, CancellationToken token)
    {
        List<(string Host, int Port)> targets = BuildTargets(progress);
        progress?.Report($"共 {targets.Count} 个探测目标，开始扫描...");

        List<(string Host, int Port)> opened = await ProbeAsync(targets, progress, token);
        token.ThrowIfCancellationRequested();

        List<AdbScanResult> results = [];
        if (opened.Count == 0)
        {
            return results;
        }

        progress?.Report($"发现 {opened.Count} 个开放端口，正在尝试 adb 连接...");
        foreach ((string host, int port) in opened)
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
        }

        return results;
    }

    private static List<(string Host, int Port)> BuildTargets(IProgress<string>? progress)
    {
        List<(string Host, int Port)> targets = [];
        HashSet<string> seen = [];

        void Add(string host, int port)
        {
            if (seen.Add($"{host}:{port}"))
            {
                targets.Add((host, port));
            }
        }

        // 本机回环：模拟器一般把 adb 端口开在 localhost 上
        foreach (int port in EmulatorPorts)
        {
            Add("127.0.0.1", port);
        }

        List<(string Prefix, bool HasGateway, string LocalIp)> subnets = GetSubnets();
        foreach ((string prefix, bool hasGateway, string localIp) in subnets)
        {
            progress?.Report($"扫描网段 {prefix}.0/24 的 {WirelessAdbPort} 端口...");
            for (int i = 1; i <= 254; i++)
            {
                Add($"{prefix}.{i}", WirelessAdbPort);
            }

            // 只有带默认网关的主网段才额外扫描模拟器端口，避免虚拟网卡把探测数量放大
            if (hasGateway)
            {
                foreach (int port in EmulatorPorts)
                {
                    Add(localIp, port);
                }
                for (int i = 1; i <= 254; i++)
                {
                    string host = $"{prefix}.{i}";
                    if (host == localIp)
                    {
                        continue;
                    }
                    foreach (int port in LanEmulatorPorts)
                    {
                        Add(host, port);
                    }
                }
            }
        }

        return targets;
    }

    private static List<(string Prefix, bool HasGateway, string LocalIp)> GetSubnets()
    {
        List<(string Prefix, bool HasGateway, string LocalIp)> subnets = [];
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                bool hasGateway = nic.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress ip = addr.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork)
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
                    subnets.Add((prefix, hasGateway, ip.ToString()));
                }
            }
        }
        catch
        {
            // 拿不到网卡信息时只扫描本机模拟器端口
        }

        return [.. subnets.OrderByDescending(s => s.HasGateway).Take(MaxSubnets)];
    }

    private static async Task<List<(string Host, int Port)>> ProbeAsync(
        List<(string Host, int Port)> targets,
        IProgress<string>? progress,
        CancellationToken token)
    {
        List<(string Host, int Port)> opened = [];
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
                    if (await IsPortOpenAsync(host, port, token))
                    {
                        lock (opened)
                        {
                            opened.Add((host, port));
                        }
                    }
                }
                finally
                {
                    _ = gate.Release();
                    int count = Interlocked.Increment(ref finished);
                    if (count % 60 == 0)
                    {
                        progress?.Report($"已探测 {count}/{targets.Count}...");
                    }
                }
            }, token));
        }

        await Task.WhenAll(tasks);
        lock (opened)
        {
            return [.. opened];
        }
    }

    private static async Task<bool> IsPortOpenAsync(string host, int port, CancellationToken token)
    {
        using TcpClient client = new();
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(ProbeTimeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
