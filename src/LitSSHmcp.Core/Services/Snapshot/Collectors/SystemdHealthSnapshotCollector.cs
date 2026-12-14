using LitSSHmcp.Core.Services.SSH;

namespace LitSSHmcp.Core.Services.Snapshot.Collectors;

/// <summary>
/// systemd 单元健康聚合：全量 service 单元的 LOAD/ACTIVE/SUB 计数、失败单元清单与 is-system-running 总态。
/// 同时采集当前登录用户的 user manager（systemctl --user）：Linger 开机自启、用户级 service 单元、
/// enabled/running 状态与 @reboot crontab 兜底——覆盖"业务服务全部跑在 systemd --user 下"的机器。
/// 两段探测都不提权（--user 必须以登录用户身份执行，sudo 后会查到 root 的 user manager 而非目标用户）。
/// 非 systemd 系统（无 systemctl / 无输出）→ skipped，不算快照失败。
/// </summary>
public sealed class SystemdHealthSnapshotCollector : ISnapshotCollector
{
    public string Name => "systemd";
    public int Order => 40;

    // 先做系统级单元，再拼 user 段。XDG_RUNTIME_DIR/DBUS 显式指向登录用户的 runtime dir：
    // Linger=yes 时 user manager 常驻，即使无人登录也能连上；普通账号即可读，不需要 sudo。
    private const string ProbeCommand =
        "systemctl list-units --type=service --all --no-legend --no-pager 2>/dev/null | head -400; " +
        "echo '##state'; systemctl is-system-running 2>/dev/null; " +
        "echo '##userctx'; printf 'USER=%s\\nUID=%s\\n' \"$(id -un)\" \"$(id -u)\"; " +
        "echo '##userstmt'; XDG_RUNTIME_DIR=/run/user/$(id -u) systemctl --user is-system-running 2>/dev/null; " +
        "echo '##userunits'; XDG_RUNTIME_DIR=/run/user/$(id -u) systemctl --user list-units --type=service --all --no-legend --no-pager 2>/dev/null | head -400; " +
        "echo '##userfiles'; XDG_RUNTIME_DIR=/run/user/$(id -u) systemctl --user list-unit-files --type=service --no-legend --no-pager 2>/dev/null | head -600; " +
        "echo '##linger'; if [ -f /var/lib/systemd/linger/$(id -un) ]; then echo yes; else echo no; fi; " +
        "echo '##crontab'; crontab -l 2>/dev/null | grep -iE '^[[:space:]]*@reboot' | head -30; true";

    public async Task<CollectorResult> CollectAsync(SnapshotContext context, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await context.ExecuteAsync(ProbeCommand, false, ct);

        // 传输层错误优先（认证/断网等整体失败）
        if (!result.Success && result.ErrorKind is not null)
            return CollectorResult.FromCommandFailure(result) with { DurationMs = sw.Elapsed.TotalMilliseconds };

        var sections = ResourceSnapshotCollector.SplitSections(result.Output);
        var unitLines = sections.GetValueOrDefault(string.Empty) ?? string.Empty;
        var state = sections.GetValueOrDefault("state")?.Trim();

        if (string.IsNullOrWhiteSpace(unitLines) && string.IsNullOrWhiteSpace(state))
            return CollectorResult.Skip("systemctl 不可用(非 systemd 系统或命令失败)") with { DurationMs = sw.Elapsed.TotalMilliseconds };

        var units = ParseUnits(unitLines);
        var userManager = ParseUserManager(sections);
        var counts = new Dictionary<string, long>();
        var failed = new List<Dictionary<string, object?>>();
        foreach (var unit in units)
        {
            counts[unit.Active] = counts.GetValueOrDefault(unit.Active) + 1;
            if (unit.Active.Equals("failed", StringComparison.OrdinalIgnoreCase))
            {
                failed.Add(new Dictionary<string, object?>
                {
                    ["unit"] = unit.Name,
                    ["sub"] = unit.Sub,
                    ["description"] = unit.Description
                });
            }
        }

        var data = new Dictionary<string, object?>
        {
            ["systemState"] = string.IsNullOrWhiteSpace(state) ? null : state,
            ["total"] = units.Count,
            ["counts"] = counts,
            ["failed"] = failed,
            ["units"] = units.Select(u => new Dictionary<string, object?>
            {
                ["unit"] = u.Name,
                ["load"] = u.Load,
                ["active"] = u.Active,
                ["sub"] = u.Sub,
                ["description"] = u.Description
            }).ToList(),
            ["userManager"] = userManager.ToDictionary()
        };

        sw.Stop();
        return CollectorResult.Ok(data) with { DurationMs = sw.Elapsed.TotalMilliseconds };
    }

    public sealed record UnitInfo(string Name, string Load, string Active, string Sub, string Description);

    /// <summary>
    /// 用户级 systemd manager 快照。Available=false 表示该用户无 user manager（Linger 未开、无图形会话、
    /// 或 systemd --user 命令不可用）；此时其余字段为空，不算采集失败，只是本维度不可用。
    /// Linger=true 意味着 user manager 常驻，enabled 的用户单元开机即自启（无需用户登录）。
    /// </summary>
    public sealed record UserManagerInfo(
        bool Available,
        string? User,
        long Uid,
        bool Linger,
        string? SystemState,
        List<UnitInfo> Units,
        List<(string Unit, string State)> UnitFiles,
        List<string> CrontabReboot)
    {
        public Dictionary<string, object?> ToDictionary()
        {
            var enabled = UnitFiles.Where(f => f.State.Equals("enabled", StringComparison.OrdinalIgnoreCase)).Select(f => f.Unit).ToList();
            var running = Units.Where(u => u.Active.Equals("active", StringComparison.OrdinalIgnoreCase)).Select(u => u.Name).ToList();
            return new Dictionary<string, object?>
            {
                ["available"] = Available,
                ["user"] = User,
                ["uid"] = Uid,
                ["linger"] = Linger,
                ["systemState"] = SystemState,
                ["summary"] = new Dictionary<string, object?>
                {
                    ["total"] = Units.Count,
                    ["running"] = running.Count,
                    ["enabled"] = enabled.Count,
                    ["crontabReboot"] = CrontabReboot.Count
                },
                ["enabled"] = enabled,
                ["running"] = running,
                ["units"] = Units.Select(u => new Dictionary<string, object?>
                {
                    ["unit"] = u.Name,
                    ["load"] = u.Load,
                    ["active"] = u.Active,
                    ["sub"] = u.Sub,
                    ["description"] = u.Description
                }).ToList(),
                ["unitFiles"] = UnitFiles.Select(f => new Dictionary<string, object?>
                {
                    ["unit"] = f.Unit,
                    ["state"] = f.State
                }).ToList(),
                ["crontabReboot"] = CrontabReboot
            };
        }
    }

    /// <summary>解析 user manager 段：userctx(USER/UID)、userstmt、userunits(复用系统单元解析)、
    /// userfiles(UNIT FILE STATE)、linger(yes/no)、crontab(@reboot 行)。</summary>
    public static UserManagerInfo ParseUserManager(Dictionary<string, string> sections)
    {
        var ctx = sections.GetValueOrDefault("userctx") ?? string.Empty;
        string? user = null;
        long uid = 0;
        foreach (var line in ctx.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("USER=", StringComparison.Ordinal))
                user = trimmed["USER=".Length..].Trim();
            else if (trimmed.StartsWith("UID=", StringComparison.Ordinal) &&
                     long.TryParse(trimmed["UID=".Length..].Trim(), out var parsed))
                uid = parsed;
        }

        var unitLines = sections.GetValueOrDefault("userunits") ?? string.Empty;
        var fileLines = sections.GetValueOrDefault("userfiles") ?? string.Empty;
        var units = ParseUnits(unitLines);
        var unitFiles = ParseUnitFiles(fileLines);
        var state = sections.GetValueOrDefault("userstmt")?.Trim();
        var linger = (sections.GetValueOrDefault("linger") ?? string.Empty).Trim().Equals("yes", StringComparison.OrdinalIgnoreCase);
        var crontabReboot = (sections.GetValueOrDefault("crontab") ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("@reboot", StringComparison.OrdinalIgnoreCase))
            .Take(30)
            .ToList();

        // 系统没有 user manager 时，list-units/list-unit-files 都为空；is-system-running 也可能为空。
        // 至少有单元数据或明确的总态才算可用（Linger/crontab 单独不作为可用判据，避免无 systemctl 时误报）。
        var available = units.Count > 0 || unitFiles.Count > 0 ||
                        !string.IsNullOrWhiteSpace(state) &&
                        !state.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase) &&
                        !state.Contains("not running", StringComparison.OrdinalIgnoreCase) &&
                        !state.Contains("command not found", StringComparison.OrdinalIgnoreCase);
        if (!available)
            return new UserManagerInfo(false, user, uid, linger, null, new List<UnitInfo>(), new List<(string, string)>(), crontabReboot);

        return new UserManagerInfo(true, user, uid, linger,
            string.IsNullOrWhiteSpace(state) ? null : state, units, unitFiles, crontabReboot);
    }

    /// <summary>解析 systemctl --user list-unit-files --type=service 行: <c>nginx-user.service enabled enabled</c>
    /// → (单元名, STATE)。跳过表头/回显碎片与不合法单元名。</summary>
    public static List<(string Unit, string State)> ParseUnitFiles(string output)
    {
        var result = new List<(string, string)>();
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimStart('●', ' ', '\t').Trim();
            if (line.Length == 0)
                continue;
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
                continue;
            if (!tokens[0].EndsWith(".service", StringComparison.Ordinal))
                continue;
            var state = tokens[1];
            if (state is not ("enabled" or "disabled" or "static" or "masked" or "generated" or "transient" or "indirect" or "enabled-runtime" or "masked-runtime") &&
                !state.StartsWith("disabled", StringComparison.Ordinal))
                continue;   // 过滤 PTY 回显的命令碎片
            result.Add((tokens[0], state));
        }
        return result;
    }

    /// <summary>
    /// 解析 systemctl list-units 行: <c>nginx.service loaded active running A high performance web server</c>。
    /// failed 单元行首的 <c>●</c> 标记（非 --plain 时也会出现）先剥掉。
    /// </summary>
    public static List<UnitInfo> ParseUnits(string output)
    {
        var units = new List<UnitInfo>();
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimStart('●', ' ', '\t').Trim();
            if (line.Length == 0)
                continue;

            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 4)
                continue;
            if (!tokens[0].EndsWith(".service", StringComparison.Ordinal))
                continue;

            units.Add(new UnitInfo(
                tokens[0],
                tokens[1],
                tokens[2],
                tokens[3],
                tokens.Length > 4 ? string.Join(' ', tokens[4..]) : string.Empty));
        }
        return units;
    }
}
