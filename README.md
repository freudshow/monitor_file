# 远程文件监控 (FileMonitor)

Avalonia 桌面程序：通过 SSH 监控 Linux 开发板上的指定文件，每 10ms 检查一次更新，
有新增内容就实时显示。界面持续高刷新不卡顿。

## 运行

```powershell
dotnet run --project D:\repo\dfe\LinuxApp\monitor_file\FileMonitor.csproj
```

## 工作原理

### 为什么不用每 10ms 一条 SSH 命令

每次 SSH 连接有 TCP 握手、KEX、认证，加上每条命令至少 3 个 RTT，开发板第一个
10ms 内根本来不及完成一次查询，还会把 sshd 拖垮。因此本程序：

1. 建立**一条常驻 SSH 连接**；
2. 在开发板上运行一个 `sh` 轮询循环，**在板卡本地**每 10ms 检查文件大小；
3. 客户端只从 stdout 流式接收新增字节。

10ms 的节奏落在板卡本地 `stat`，与网络往返无关。

### 增量与截断处理

- 远端脚本记录上次读到的偏移 `last` 和 inode；
- 文件增长时只把 `[last, size)` 这段用 `dd` 读出，转十六进制后单行返回；
- 文件变短（被 `ftruncate` 原地截断）或 inode 变化（被替换）时输出 `M R`，
  客户端清屏后从头重读。

### 界面为什么不卡

- 后台线程把增量按行放进 `Queue`；
- UI 线程用 `DispatcherTimer`（约 16ms、60fps）**批量**取走并一次性更新文本；
- 只保留最近 5000 行，单帧最多合并 2000 行，刷新成本与历史长度无关；
- 日志区使用 `SelectableTextBlock` + 外层 `ScrollViewer`，而不是 `TextBox`——
  Avalonia 的 `TextBox` 没有 `AppendText`，每次改 `Text` 都会重新排版整段文本，
  行数一多就卡死。

## 与开发板的兼容性

已在板卡 BusyBox 1.24.1（i.MX6ULL，Linux 4.1.15）上实测。该版本的限制决定了实现方式：

- `sleep` 不支持小数，因此 10ms 间隔用 `usleep 10000`；
- `od` 不支持 `-A`/`-t`、`head` 不支持 `-c`，所以不做十六进制编码，
  直接用 `tail -c +N | dd` 取增量原始文本；
- 文件大小优先 `stat -c %s`，不支持时回退 `wc -c`。

SSH.NET 的一个坑：`SshCommand.CommandTimeout = TimeSpan.Zero` 会被当作**立即超时**，
常驻命令必须给一个足够大的值（本项目设 24 小时），连接存活由 `KeepAliveInterval` 维持。

## 已验证 / 未验证

- 已验证：工程可编译；针对 BusyBox 1.24.1 实板通过 SSH 端到端联调——
  4 秒收到 10 个增量事件、30895 字节，内容为正确的报文日志；
  远端脚本在实板上 `sh -n` 通过语法检查。
- 未验证：GUI 中的自动滚动与超长运行（数小时）稳定性。

## 配置文件

程序在可执行文件同目录读写 `monitor.config.json`，记住上次的连接参数与界面选项：

- 主机、端口、用户名、监控文件绝对路径
- 密码：用当前 Windows 用户的 DPAPI 加密后存为密文，不落明文
- 「自动滚动」「自动换行」勾选状态

写入时机：点击「开始」连接前、以及关闭窗口时。该文件已加入 `.gitignore`，
不会提交到仓库。删除它即可恢复默认值。
