using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Resource;
using LitSSHmcp.Core.Services.SSH;

namespace LitSSHmcp.App.ViewModels;

/// <summary>单个挂载点的磁盘使用情况（df -P 的一行）。</summary>
public sealed class DiskUsageItem
{
    public string Filesystem { get; init; } = string.Empty;
    public string Mount { get; init; } = string.Empty;
    public long TotalKb { get; init; }
    public long UsedKb { get; init; }
    public long AvailableKb { get; init; }
    public int UsedPercent { get; init; }

    public string DisplayText => $"{FormatKb(UsedKb)} / {FormatKb(TotalKb)}";
    public string TooltipText => $"{Filesystem} · 可用 {FormatKb(AvailableKb)} · 使用率 {UsedPercent}%";

    private static string FormatKb(long kb) =>
        kb >= 1024 * 1024 ? $"{kb / 1024.0 / 1024:0.#} GB" : $"{kb / 1024:0} MB";
}

/// <summary>服务器资源监控小面板：定时采集 CPU/内存/磁盘/负载。</summary>
public sealed class ServerMonitorViewModel : INotifyPropertyChanged
{
    private readonly ISshService _ssh;
    private readonly Func<ResourceMetric, Task>? _openAnalysis;
    private readonly Func<ResourceMetric, Task>? _aiAnalysis;
    private readonly DispatcherTimer _timer;
    private bool _busy;
    private long _prevIdle;
    private long _prevTotal;
    private bool _hasPrev;

    public ServerMonitorViewModel(
        SshServerConfig server,
        ISshService ssh,
        Func<ResourceMetric, Task>? openAnalysis = null,
        Func<ResourceMetric, Task>? aiAnalysis = null)
    {
        Server = server;
        _ssh = ssh;
        _openAnalysis = openAnalysis;
        _aiAnalysis = aiAnalysis;
        AnalyzeCommand = new RelayCommand(p => _ = AnalyzeAsync(p), _ => _openAnalysis is not null);
        AiAnalysisCommand = new RelayCommand(p => _ = AnalyzeAiAsync(p), _ => _aiAnalysis is not null);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += (_, _) => _ = RefreshAsync();
    }

    public SshServerConfig Server { get; }
    public string Title => $"资源监控 - {Server.Name}";
    public string Subtitle => $"{Server.Host}:{Server.Port}";

    public ICommand AnalyzeCommand { get; }
    public ICommand AiAnalysisCommand { get; }

    public void Start()
    {
        _ = RefreshAsync();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private int _cpu;
    public int CpuPercent { get => _cpu; private set { _cpu = value; OnPropertyChanged(); } }

    private int _mem;
    public int MemPercent { get => _mem; private set { _mem = value; OnPropertyChanged(); } }

    private string _memText = string.Empty;
    public string MemText { get => _memText; private set { _memText = value; OnPropertyChanged(); } }

    private int _disk;
    public int DiskPercent { get => _disk; private set { _disk = value; OnPropertyChanged(); } }

    private string _diskText = string.Empty;
    public string DiskText { get => _diskText; private set { _diskText = value; OnPropertyChanged(); } }

    /// <summary>全部分区（根分区优先，其余按挂载点排序）；df 的伪文件系统已过滤。</summary>
    public ObservableCollection<DiskUsageItem> Disks { get; } = new();

    private string _loadText = string.Empty;
    public string LoadText { get => _loadText; private set { _loadText = value; OnPropertyChanged(); } }

    private string _uptimeText = string.Empty;
    public string UptimeText { get => _uptimeText; private set { _uptimeText = value; OnPropertyChanged(); } }

    private string _systemText = "系统信息采集中…";
    public string SystemText { get => _systemText; private set { _systemText = value; OnPropertyChanged(); } }

    private string _statusMessage = "采集中…";
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }

    private const string Command =
        "echo ==OS==; (cat /etc/os-release 2>/dev/null | grep '^PRETTY_NAME=' | head -1 | cut -d= -f2-); " +
        "[ -s /etc/redhat-release ] && head -1 /etc/redhat-release; [ -s /etc/issue ] && head -1 /etc/issue; " +
        "echo ==KERNEL==; uname -r; echo ==LOAD==; cat /proc/loadavg; echo ==STAT==; head -1 /proc/stat; " +
        "echo ==MEM==; free -m; echo ==DISK==; df -P; echo ==UP==; cat /proc/uptime; echo ==CPU==; nproc";

    private async Task AnalyzeAsync(object? parameter)
    {
        if (_openAnalysis is null)
        {
            return;
        }

        await _openAnalysis(ParseMetric(parameter));
    }

    private async Task AnalyzeAiAsync(object? parameter)
    {
        if (_aiAnalysis is null)
        {
            return;
        }

        await _aiAnalysis(ParseMetric(parameter));
    }

    private static ResourceMetric ParseMetric(object? parameter)
        => parameter switch
        {
            ResourceMetric metric => metric,
            string text when Enum.TryParse<ResourceMetric>(text, ignoreCase: true, out var metric) => metric,
            _ => ResourceMetric.Overview
        };

    public async Task RefreshAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var result = await _ssh.ExecuteCommandAsync(Server, Command, timeoutSeconds: 15);
            if (!result.Success)
            {
                StatusMessage = "采集失败: " + (string.IsNullOrEmpty(result.Error) ? result.Output : result.Error);
                return;
            }

            var sections = ParseSections(result.Output);
            UpdateSystem(sections);
            UpdateCpu(GetLine(sections, "STAT", 0));
            UpdateLoad(GetLine(sections, "LOAD", 0));
            UpdateMem(sections.TryGetValue("MEM", out var mem) ? mem : new List<string>());
            UpdateDisks(sections.TryGetValue("DISK", out var disks) ? disks : new List<string>());
            UpdateUptime(GetLine(sections, "UP", 0));
            StatusMessage = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusMessage = "采集失败: " + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private static Dictionary<string, List<string>> ParseSections(string output)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? current = null;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("==") && line.EndsWith("=="))
            {
                current = line.Trim('=');
                sections[current] = new List<string>();
            }
            else if (current is not null)
            {
                sections[current].Add(line);
            }
        }
        return sections;
    }

    private static string? GetLine(Dictionary<string, List<string>> sections, string key, int index)
        => sections.TryGetValue(key, out var lines) && index < lines.Count ? lines[index] : null;

    private void UpdateSystem(Dictionary<string, List<string>> sections)
    {
        var os = sections.TryGetValue("OS", out var osLines)
            ? osLines.Select(NormalizeOs).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            : null;
        var kernel = GetLine(sections, "KERNEL", 0)?.Trim();
        var parts = new[] { os, kernel }.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
        SystemText = parts.Length == 0 ? "系统信息未知" : string.Join(" · ", parts);
    }

    private static string NormalizeOs(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        return value.Trim().Trim('"').Replace("\\n", " ").Replace("\\l", " ").Trim();
    }

    private void UpdateCpu(string? statLine)
    {
        if (string.IsNullOrWhiteSpace(statLine))
            return;
        var parts = statLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5)
            return;
        var nums = new List<long>();
        for (var i = 1; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], out var v))
                break;
            nums.Add(v);
        }
        if (nums.Count < 4)
            return;

        var idle = nums[3] + (nums.Count > 4 ? nums[4] : 0);
        var total = nums.Sum();
        if (_hasPrev && total > _prevTotal)
        {
            var dTotal = total - _prevTotal;
            var dIdle = idle - _prevIdle;
            CpuPercent = (int)Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
        }
        _prevIdle = idle;
        _prevTotal = total;
        _hasPrev = true;
    }

    private void UpdateLoad(string? loadLine)
    {
        if (string.IsNullOrWhiteSpace(loadLine))
            return;
        var parts = loadLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        LoadText = parts.Length >= 3 ? $"负载 {parts[0]} / {parts[1]} / {parts[2]}" : loadLine;
    }

    private void UpdateMem(List<string> lines)
    {
        var mem = lines.FirstOrDefault(l => l.StartsWith("Mem:", StringComparison.Ordinal));
        if (mem is null)
            return;
        var parts = mem.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return;
        if (!long.TryParse(parts[1], out var total) || !long.TryParse(parts[2], out var used))
            return;
        MemPercent = total > 0 ? (int)(100.0 * used / total) : 0;
        MemText = $"{used} / {total} MB";
    }

    // df 会列出 tmpfs / cgroup / overlay 等内存或虚拟文件系统，不是真实磁盘分区，不展示。
    private static readonly HashSet<string> PseudoFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs", "devtmpfs", "squashfs", "overlay", "aufs", "none", "proc", "sysfs", "devpts",
        "cgroup", "cgroup2", "securityfs", "debugfs", "ramfs", "fusectl", "mqueue", "hugetlbfs",
        "binfmt_misc", "nsfs", "pstore", "autofs", "nfsd", "rpc_pipefs"
    };

    private void UpdateDisks(List<string> lines)
    {
        var parsed = new List<DiskUsageItem>();
        var mounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            // df -P 固定 6 列：Filesystem 1024-blocks Used Available Capacity Mounted on
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6 || parts[0].Equals("Filesystem", StringComparison.OrdinalIgnoreCase))
                continue;
            if (PseudoFileSystems.Contains(parts[0]))
                continue;
            var mount = parts[5];
            if (mount.StartsWith("/proc", StringComparison.Ordinal) ||
                mount.StartsWith("/sys", StringComparison.Ordinal) ||
                mount.StartsWith("/dev", StringComparison.Ordinal))
                continue;
            if (!mounts.Add(mount) ||
                !long.TryParse(parts[1], out var total) ||
                !long.TryParse(parts[2], out var used))
                continue;
            long.TryParse(parts[3], out var available);
            parsed.Add(new DiskUsageItem
            {
                Filesystem = parts[0],
                Mount = mount,
                TotalKb = total,
                UsedKb = used,
                AvailableKb = available,
                UsedPercent = total > 0 ? (int)Math.Clamp(100.0 * used / total, 0, 100) : 0
            });
        }

        if (parsed.Count == 0)
            return;

        var root = parsed.FirstOrDefault(d => d.Mount == "/");
        var ordered = new List<DiskUsageItem>();
        if (root is not null)
        {
            ordered.Add(root);
            parsed.Remove(root);
        }
        ordered.AddRange(parsed.OrderBy(d => d.Mount, StringComparer.OrdinalIgnoreCase));

        Disks.Clear();
        foreach (var item in ordered)
            Disks.Add(item);

        // 兼容原有单一磁盘属性：取根分区（没有则取第一个）。
        var primary = root ?? ordered[0];
        DiskPercent = primary.UsedPercent;
        DiskText = primary.DisplayText;
    }

    private void UpdateUptime(string? upLine)
    {
        if (string.IsNullOrWhiteSpace(upLine))
            return;
        if (!double.TryParse(upLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var seconds))
            return;
        var ts = TimeSpan.FromSeconds(seconds);
        UptimeText = $"运行 {(int)ts.TotalDays} 天 {ts.Hours} 小时 {ts.Minutes} 分";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
