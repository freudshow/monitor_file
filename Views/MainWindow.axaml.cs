using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using FileMonitor.ViewModels;

namespace FileMonitor.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _subscribed;

    public MainWindow()
    {
        InitializeComponent();

        // 关闭窗口时把当前参数写回配置文件（含自动换行等界面选项）
        Closing += (_, _) => _subscribed?.PersistSettings();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        // DataContext 由 App 在创建窗口时赋值，这里统一订阅一次，避免重复挂接
        if (_subscribed is not null)
        {
            _subscribed.ScrollToEndRequested -= ScrollToEnd;
            _subscribed.SaveRequested -= OnSaveRequested;
        }

        _subscribed = DataContext as MainViewModel;
        if (_subscribed is not null)
        {
            _subscribed.ScrollToEndRequested += ScrollToEnd;
            _subscribed.SaveRequested += OnSaveRequested;
        }
    }

    /// <summary>把滚动条移到末尾；目标值未变化时不动，避免无谓重排。</summary>
    private void ScrollToEnd()
    {
        double target = Math.Max(0, LogScrollViewer.Extent.Height - LogScrollViewer.Viewport.Height);
        if (Math.Abs(LogScrollViewer.Offset.Y - target) > 0.5)
        {
            LogScrollViewer.Offset = new Vector(LogScrollViewer.Offset.X, target);
        }
    }

    /// <summary>弹出保存对话框，把展示区内容写入用户选择的文件。</summary>
    private async void OnSaveRequested(string content)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "另存报文",
                SuggestedFileName = $"报文_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("文本文件") { Patterns = new[] { "*.txt", "*.log" } },
                    new FilePickerFileType("所有文件") { Patterns = new[] { "*" } },
                },
            });

            if (file is null)
            {
                _subscribed?.NotifySaved("已取消保存");
                return;
            }

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(content);
            await writer.FlushAsync();

            _subscribed?.NotifySaved($"已保存：{file.Name}");
        }
        catch (Exception ex)
        {
            _subscribed?.NotifySaved($"保存失败：{ex.Message}");
        }
    }
}
