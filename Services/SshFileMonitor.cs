using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Renci.SshNet;

namespace FileMonitor.Services;

/// <summary>
/// 远程文件增量监控。在开发板上运行一段常驻 shell 循环，本机以固定周期
/// 检查文件大小变化，只把新增字节经 stdout 流式取回。
/// 10ms 的检查发生在板卡本地，避免每条 10ms 都建立 SSH 连接。
/// </summary>
public sealed class SshFileMonitor : IDisposable
{
    // 远端脚本拼接用的转义常量，避免源码中出现难以阅读的多重转义
    private const string NL = "\n";
    private const string DQ = "\"";
    private const string SQ = "'";
    private const char BS = (char)92;

    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string _password;
    private readonly string _remotePath;
    private readonly int _intervalMs;

    private SshClient? _client;
    private SshCommand? _command;
    private CancellationTokenSource? _cts;
    private Task? _pump;

    /// <summary>连接与读取过程中的状态文本，供 UI 显示。</summary>
    public event Action<string>? StatusChanged;

    public SshFileMonitor(string host, int port, string user, string password, string remotePath, int intervalMs)
    {
        _host = host;
        _port = port;
        _user = user;
        _password = password;
        _remotePath = remotePath;
        _intervalMs = intervalMs <= 0 ? 10 : intervalMs;
    }

    /// <summary>
    /// 建立连接并启动远端轮询。返回的 Channel 按到达顺序输出新增文本块；
    /// 远端文件被截断或重建时先输出一条控制标记 Reset 再继续。
    /// </summary>
    public ChannelReader<MonitorEvent> Start(CancellationToken cancel = default)
    {
        var channel = Channel.CreateBounded<MonitorEvent>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });

        _cts = new CancellationTokenSource();

        _client = new SshClient(new ConnectionInfo(_host, _port, _user,
            new PasswordAuthenticationMethod(_user, _password))
        {
            Timeout = TimeSpan.FromSeconds(15),
        });
        _client.KeepAliveInterval = TimeSpan.FromSeconds(30);
        _client.Connect();
        StatusChanged?.Invoke($"已连接 {_user}@{_host}:{_port}");

        // 连接期间用户可能已点击停止，连上后立即放弃
        if (cancel.IsCancellationRequested)
        {
            _client.Dispose();
            throw new OperationCanceledException(cancel);
        }

        _command = _client.CreateCommand(BuildRemoteScript(_remotePath, _intervalMs));
        // 常驻命令需要长期运行。SSH.NET 把 CommandTimeout=Zero 视为“立即超时”，
        // 必须给一个足够大的值；连接存活由 KeepAliveInterval 维持。
        _command.CommandTimeout = TimeSpan.FromHours(24);
        _command.ExecuteAsync(_cts.Token);

        _pump = Task.Run(() => PumpAsync(_command.OutputStream, channel.Writer, _cts.Token));

        return channel.Reader;
    }

    /// <summary>
    /// 后台读取远端 stdout。远端脚本每发现文件变化就输出固定分隔头，
    /// 客户端据此切分增量数据块并识别重置。
    /// </summary>
    private async Task PumpAsync(Stream stdout, ChannelWriter<MonitorEvent> writer, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        // 跨读保留的尾部数据：用于识别被拆开的 \x01MR\x01 重置标记
        var carry = new List<byte>();
        var marker = System.Text.Encoding.UTF8.GetBytes(ResetMarker);
        try
        {
            while (!token.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await stdout.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                for (int i = 0; i < read; i++)
                {
                    carry.Add(buffer[i]);
                }

                // 按标记切分：标记之前的数据是一段原始文本，遇到标记则先发数据再发重置
                while (true)
                {
                    int idx = IndexOf(carry, marker);
                    if (idx < 0)
                    {
                        // 保留可能残缺的标记前缀，其余作为数据发出
                        int keep = Math.Min(carry.Count, marker.Length - 1);
                        int emit = carry.Count - keep;
                        if (emit > 0)
                        {
                            writer.TryWrite(MonitorEvent.FromData(carry.GetRange(0, emit).ToArray()));
                            carry.RemoveRange(0, emit);
                        }
                        break;
                    }

                    if (idx > 0)
                    {
                        writer.TryWrite(MonitorEvent.FromData(carry.GetRange(0, idx).ToArray()));
                    }
                    writer.TryWrite(MonitorEvent.Reset());
                    carry.RemoveRange(0, idx + marker.Length);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusChanged?.Invoke($"读取中断：{ex.Message}");
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary>在字节列表中查找子串，返回起始下标，找不到返回 -1。</summary>
    private static int IndexOf(List<byte> haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Count; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }


    /// <summary>
    /// 生成远端轮询脚本。每 <paramref name="intervalMs"/> 毫秒检查一次文件大小，
    /// 只输出新增部分的十六进制；文件变小或 inode 变化时输出 M R 重置标记。
    /// </summary>
    private static string BuildRemoteScript(string path, int intervalMs)
    {
        // BusyBox 1.24 实测限制：sleep 不支持小数（用 usleep），
        // od 不支持 -A/-t，head 不支持 -c。因此用 tail -c +N 取增量，直接输出原始文本。
        // 远端 stdout 只承载文件新增内容；文件被截断或替换时输出重置标记行。
        string sleepCmd = "usleep " + (intervalMs * 1000);

        // 远端轮询脚本（POSIX sh，兼容 BusyBox）：
        // 1) 每轮取文件大小：stat -c %s，失败回退 wc -c；
        // 2) 文件变小或 inode 变化：输出重置标记，last 归零；
        // 3) 有新增：tail -c +(last+1) 后取前 n 字节，原样写到 stdout；
        // 4) 循环 sleep 用 usleep 毫秒级。
        string s = string.Empty;
        s += "F=" + QuoteShell(path) + NL;
        s += "last=0" + NL;
        s += "prev_ino=" + NL;
        s += "while :; do" + NL;
        s += "  if [ -e " + DQ + "$F" + DQ + " ]; then" + NL;
        s += "    sz=$(stat -c %s " + DQ + "$F" + DQ + " 2>/dev/null)" + NL;
        s += "    [ -z " + DQ + "$sz" + DQ + " ] && sz=$(wc -c < " + DQ + "$F" + DQ + " 2>/dev/null)" + NL;
        s += "    [ -z " + DQ + "$sz" + DQ + " ] && sz=0" + NL;
        s += "    ino=$(stat -c %i " + DQ + "$F" + DQ + " 2>/dev/null)" + NL;
        s += "    if [ " + DQ + "$sz" + DQ + " -lt " + DQ + "$last" + DQ + " ]; then" + NL;
        s += "      printf '" + RESET_MARKER_ESC + "\n'; last=0" + NL;
        s += "    fi" + NL;
        s += "    if [ -n " + DQ + "$prev_ino" + DQ + " ] && [ " + DQ + "$ino" + DQ + " != " + DQ + "$prev_ino" + DQ + " ]; then" + NL;
        s += "      printf '" + RESET_MARKER_ESC + "\n'; last=0" + NL;
        s += "    fi" + NL;
        s += "    if [ " + DQ + "$sz" + DQ + " -gt " + DQ + "$last" + DQ + " ]; then" + NL;
        s += "      n=$((sz-last))" + NL;
        s += "      tail -c +$((last+1)) " + DQ + "$F" + DQ + " 2>/dev/null | dd bs=$n count=1 2>/dev/null" + NL;
        s += "      last=$sz" + NL;
        s += "    fi" + NL;
        s += "    prev_ino=$ino" + NL;
        s += "  fi" + NL;
        s += "  " + sleepCmd + NL;
        s += "done" + NL;

        return s;
    }

    /// <summary>重置标记：以 \x01 开头，正常日志文本不会出现该控制字符。</summary>
    public const string ResetMarker = "\x01MR\x01";

    private const string RESET_MARKER_ESC = "\\001MR\\001";

    /// <summary>把路径包成单引号形式供远端 sh 使用；内部单引号按标准写法转义。</summary>
    private static string QuoteShell(string value) =>
        SQ + value.Replace(SQ, SQ + BS + SQ + SQ) + SQ;



    /// <summary>
    /// 请求停止并释放 SSH 连接。本身不阻塞：取走资源引用后交给后台线程释放，
    /// 避免在 UI 线程等待网络关闭而卡住界面。
    /// </summary>
    public void Stop()
    {
        var cts = _cts;
        var command = _command;
        var client = _client;
        var pump = _pump;

        _cts = null;
        _command = null;
        _client = null;
        _pump = null;

        if (cts is null && command is null && client is null)
        {
            return;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 取消失败也要继续释放资源
        }

        // 立即断开连接，唤醒可能正阻塞在 Connect/Read 上的线程
        try
        {
            client?.Disconnect();
        }
        catch
        {
            // 未连接或已断开时忽略
        }

        // 释放放到线程池，UI 线程立即返回；CancelAsync/Dispose 可能耗时数百毫秒
        _ = Task.Run(() =>
        {
            try
            {
                command?.CancelAsync();
            }
            catch
            {
                // 远端命令可能已结束，忽略
            }

            try
            {
                pump?.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // 读取线程异常结束时无需处理
            }

            try
            {
                command?.Dispose();
            }
            catch
            {
                // 忽略释放异常
            }

            try
            {
                client?.Dispose();
            }
            catch
            {
                // 忽略释放异常
            }

            cts?.Dispose();
        });
    }

    public void Dispose() => Stop();
}

/// <summary>监控产生的事件：增量数据或重置标记。</summary>
public readonly record struct MonitorEvent(bool IsReset, byte[]? Data)
{
    public static MonitorEvent Reset() => new(true, null);
    public static MonitorEvent FromData(byte[] bytes) => new(false, bytes);
}
