using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileMonitor.Services;

namespace FileMonitor.ViewModels;

/// <summary>
/// 主窗口视图模型。后台线程只把增量写入队列，UI 线程按固定节拍批量取走，
/// 避免每 10ms 触碰控件导致界面卡死。
/// </summary>
public partial class MainViewModel : ViewModelBase
{
    // 界面上最多保留的行数；超出后丢弃最旧的行，保证刷新成本与历史长度无关
    private const int MaxLines = 5000;

    // 单次刷新最多合并的行数，避免一帧占用 UI 线程过久
    private const int MaxLinesPerTick = 2000;

    private readonly StringBuilder _builder = new();
    private readonly Queue<string> _lines = new();
    private readonly DispatcherTimer _uiTimer;

    private SshFileMonitor? _monitor;
    private CancellationTokenSource? _pumpCts;
    private CancellationTokenSource? _connectCts;
    private Task? _pumpTask;
    private long _totalLines;

    public MainViewModel()
    {
        // UI 线程创建，Tick 回到 UI 线程；约 60fps 合并刷新
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Background, OnUiTick);

        LoadSettings();
    }

    /// <summary>从配置文件恢复上次的连接参数与界面选项。</summary>
    private void LoadSettings()
    {
        var settings = AppSettings.Load();
        Host = settings.Host;
        Port = settings.Port;
        UserName = settings.UserName;
        Password = AppSettings.UnprotectPassword(settings.PasswordProtected);
        RemotePath = settings.RemotePath;
        AutoScroll = settings.AutoScroll;
        AutoWrap = settings.AutoWrap;
    }

    /// <summary>把当前连接参数与界面选项写入配置文件；连接前调用。</summary>
    public void PersistSettings()
    {
        var settings = AppSettings.Load();
        settings.Host = Host;
        settings.Port = Port;
        settings.UserName = UserName;
        settings.PasswordProtected = AppSettings.ProtectPassword(Password);
        settings.RemotePath = RemotePath;
        settings.AutoScroll = AutoScroll;
        settings.AutoWrap = AutoWrap;
        settings.Save();
    }

    [ObservableProperty]
    private string _host = "192.168.1.100";

    [ObservableProperty]
    private string _port = "22";

    [ObservableProperty]
    private string _userName = "root";

    [ObservableProperty]
    private string _password = "";

    [ObservableProperty]
    private string _remotePath = "/tmp/port-monitor/traffic.log";

    [ObservableProperty]
    private string _statusText = "未连接";

    [ObservableProperty]
    private string _logText = "";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _autoScroll = true;

    /// <summary>是否自动换行；为 false 时长行横向滚动。</summary>
    [ObservableProperty]
    private bool _autoWrap = true;

    /// <summary>供日志控件绑定的换行模式。</summary>
    public TextWrapping TextWrappingMode => AutoWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;

    /// <summary>
    /// 换行时禁用横向滚动条。ScrollViewer 一旦允许横向滚动就会给内容无限宽度，
    /// TextWrapping=Wrap 便没有可折行的边界，长行仍然不会自动换行。
    /// </summary>
    public ScrollBarVisibility HorizontalScrollMode =>
        AutoWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    partial void OnAutoWrapChanged(bool value)
    {
        OnPropertyChanged(nameof(TextWrappingMode));
        OnPropertyChanged(nameof(HorizontalScrollMode));
    }

    public string ToggleButtonText => IsRunning ? "停止" : "开始";

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(ToggleButtonText));

    /// <summary>View 在需要滚动到底部时订阅（由 UI 线程触发）。</summary>
    public event Action? ScrollToEndRequested;

    [RelayCommand]
    private void Toggle()
    {
        if (IsRunning)
        {
            Stop();
        }
        else
        {
            Start();
        }
    }

    /// <summary>连接放到后台线程，避免 SSH 握手时卡住界面；期间可随时取消。</summary>
    private async void Start()
    {
        if (!int.TryParse(Port, out int port))
        {
            StatusText = "端口号无效";
            return;
        }

        // 连接前记住本次参数，下次启动自动带回
        PersistSettings();

        IsRunning = true;
        StatusText = "连接中...";
        _connectCts = new CancellationTokenSource();
        var connectToken = _connectCts.Token;

        var monitor = new SshFileMonitor(Host, port, UserName, Password, RemotePath, 10);
        monitor.StatusChanged += OnMonitorStatus;

        ChannelReader<MonitorEvent> reader;
        try
        {
            // Connect/Execute 都是阻塞调用，放到线程池执行
            reader = await Task.Run(() => monitor.Start(connectToken), connectToken);
        }
        catch (OperationCanceledException)
        {
            monitor.Dispose();
            StatusText = "已取消";
            IsRunning = false;
            return;
        }
        catch (Exception ex)
        {
            monitor.Dispose();
            StatusText = $"连接失败：{ex.Message}";
            IsRunning = false;
            return;
        }

        if (connectToken.IsCancellationRequested)
        {
            monitor.Dispose();
            StatusText = "已停止";
            IsRunning = false;
            return;
        }

        _monitor = monitor;
        _pumpCts = new CancellationTokenSource();
        _pumpTask = Task.Run(() => PumpAsync(reader, _pumpCts.Token));
        StatusText = "监控中";
        _uiTimer.Start();
    }

    private void Stop()
    {
        // 先取消可能正在进行的连接
        _connectCts?.Cancel();

        _uiTimer.Stop();
        _pumpCts?.Cancel();

        var monitor = _monitor;
        _monitor = null;
        monitor?.Dispose();

        _connectCts?.Dispose();
        _connectCts = null;
        _pumpCts?.Dispose();
        _pumpCts = null;

        IsRunning = false;
        StatusText = "已停止";
    }

    private void OnMonitorStatus(string text) =>
        Dispatcher.UIThread.Post(() => StatusText = text, DispatcherPriority.Background);

    /// <summary>后台消费增量事件，按行拆好放入队列；UI 线程定时批量取走。</summary>
    private async Task PumpAsync(ChannelReader<MonitorEvent> reader, CancellationToken token)
    {
        var lineBuilder = new StringBuilder();
        try
        {
            while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var evt))
                {
                    if (evt.IsReset)
                    {
                        // 文件被截断或重建：清空已显示内容，重新开始
                        Dispatcher.UIThread.Post(ResetLog, DispatcherPriority.Background);
                        lineBuilder.Clear();
                        continue;
                    }

                    if (evt.Data is null)
                    {
                        continue;
                    }

                    AppendBytesAsLines(evt.Data, lineBuilder);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            OnMonitorStatus($"读取异常：{ex.Message}");
        }
    }

    /// <summary>把一批原始字节解码为文本并按换行拆行，整行才入队。</summary>
    private void AppendBytesAsLines(byte[] data, StringBuilder lineBuilder)
    {
        string text = Encoding.UTF8.GetString(data);
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                EnqueueLine(lineBuilder.ToString().TrimEnd('\r'));
                lineBuilder.Clear();
            }
            else
            {
                lineBuilder.Append(ch);
            }
        }
    }

    private void EnqueueLine(string line)
    {
        lock (_lines)
        {
            _lines.Enqueue(line);
            Interlocked.Increment(ref _totalLines);
            while (_lines.Count > MaxLines)
            {
                _lines.Dequeue();
            }
        }
    }

    private void ResetLog()
    {
        lock (_lines)
        {
            _lines.Clear();
        }

        LogText = "";
        StatusText = "文件已重置";
    }

    /// <summary>UI 线程：把队列里的行合并成一次文本更新。</summary>
    private void OnUiTick(object? sender, EventArgs e)
    {
        string batch;
        lock (_lines)
        {
            if (_lines.Count == 0)
            {
                return;
            }

            _builder.Clear();
            int taken = 0;
            while (_lines.Count > 0 && taken < MaxLinesPerTick)
            {
                _builder.Append(_lines.Dequeue()).Append('\n');
                taken++;
            }

            batch = _builder.ToString();
        }

        LogText = TrimToMaxLines(LogText + batch);
        StatusText = $"监控中，共 {Interlocked.Read(ref _totalLines)} 行";

        if (AutoScroll)
        {
            ScrollToEndRequested?.Invoke();
        }
    }

    /// <summary>只保留最后 MaxLines 行，避免文本无限增长拖慢渲染。</summary>
    private static string TrimToMaxLines(string text)
    {
        int newlines = 0;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == '\n' && ++newlines >= MaxLines)
            {
                return text[(i + 1)..];
            }
        }

        return text;
    }

    [RelayCommand]
    private void ClearLog()
    {
        lock (_lines)
        {
            _lines.Clear();
        }

        LogText = "";
        StatusText = "已清空";
    }

    /// <summary>
    /// 请求把展示区内容另存为文件。实际弹保存对话框由 View 处理，
    /// 这里只把当前文本交给订阅者。
    /// </summary>
    public event Action<string>? SaveRequested;

    [RelayCommand]
    private void SaveAs()
    {
        string content = LogText ?? string.Empty;
        if (content.Length == 0)
        {
            StatusText = "没有可保存的内容";
            return;
        }

        SaveRequested?.Invoke(content);
    }

    /// <summary>View 完成保存后回写状态。</summary>
    public void NotifySaved(string message) => StatusText = message;
}
