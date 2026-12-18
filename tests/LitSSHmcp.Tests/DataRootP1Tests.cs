using System.IO;
using System.Text.Json;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

public class DataRootP1Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-p1-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDir;
    private readonly string _legacyDir;
    private readonly string _appBase;
    private readonly DataRootStore _store;
    private readonly string _configPath;

    public DataRootP1Tests()
    {
        Directory.CreateDirectory(_root);
        _dataDir = Path.Combine(_root, "data");
        _legacyDir = Path.Combine(_root, "legacy-docs", "LitSSH");
        _appBase = Path.Combine(_root, "app");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_appBase);
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
        _configPath = Path.Combine(_dataDir, "config.json");
    }

    private LegacyWorkspaceUpgradeOptions Options(bool checkProcesses = false) => new()
    {
        LegacyWorkspaceDir = _legacyDir,
        AppBase = _appBase,
        CheckRunningProcesses = checkProcesses,
        SkipFreeSpaceCheck = true
    };

    private void WriteConfig(string json) => File.WriteAllText(_configPath, json);

    private static string JsonEscape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static void CreateFile(string path, string content = "data")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async Task WriteAgentDbAsync(string dbPath, params (long Id, string WorkspaceDir)[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS agent_sessions
                (Id INTEGER PRIMARY KEY, WorkspaceDir TEXT NOT NULL DEFAULT '');
                """;
            await create.ExecuteNonQueryAsync();
        }
        foreach (var (id, dir) in rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT OR REPLACE INTO agent_sessions(Id, WorkspaceDir) VALUES (@id, @dir);";
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@dir", dir);
            await insert.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string> ReadWorkspaceDirAsync(string dbPath, long id)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT WorkspaceDir FROM agent_sessions WHERE Id=@id;";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static string? GetConfigField(string json, params string[] path)
    {
        using var doc = JsonDocument.Parse(json);
        var current = doc.RootElement;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    // ---------------- ConfigOverrideCollector ----------------

    [Fact]
    public void Collector_adopts_legacy_default_workspace_when_config_field_empty()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "# assets");
        WriteConfig("{}");

        var analysis = ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase);

        Assert.True(analysis.NeedsChange);
        var adopt = Assert.Single(analysis.AdoptSources);
        Assert.Equal(_legacyDir, adopt.SourcePath);
        Assert.Equal("workspace", adopt.TargetRelativePath);
        Assert.Equal(ConfigOverrideCollector.LegacyWorkspaceDisplayField, adopt.Field);
        Assert.Contains(analysis.Mappings, m => DataRootPathPolicy.PathEquals(m.OldPrefix, _legacyDir) &&
                                                 DataRootPathPolicy.PathEquals(m.NewPrefix, Path.Combine(_dataDir, "workspace")));
    }

    [Fact]
    public void Collector_skips_legacy_default_when_target_workspace_already_has_content()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "# old");
        CreateFile(Path.Combine(_dataDir, "workspace", "new.md"), "# new");
        WriteConfig("{}");

        var analysis = ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase);

        Assert.False(analysis.NeedsChange);
        Assert.Empty(analysis.AdoptSources);
    }

    [Fact]
    public void Collector_marks_all_five_explicit_overrides_and_targets()
    {
        var extWs = Path.Combine(_root, "ext-ws");
        var extSkills = Path.Combine(_root, "ext-skills");
        var extSpills = Path.Combine(_root, "ext-spills");
        var extLogs = Path.Combine(_root, "ext-logs");
        var extJobs = Path.Combine(_root, "ext-jobs");
        CreateFile(Path.Combine(extWs, "OPS_ASSETS.md"));
        CreateFile(Path.Combine(extSkills, "s.md"));
        CreateFile(Path.Combine(extSpills, "spill.txt"));
        CreateFile(Path.Combine(extLogs, "2026-12-17.md"));
        CreateFile(Path.Combine(extJobs, "w1", "s1", "a.md"));
        WriteConfig($$"""
        {
          "agent": {
            "skillsDir": "{{JsonEscape(extSkills)}}",
            "workspaceDir": "{{JsonEscape(extWs)}}",
            "spillDir": "{{JsonEscape(extSpills)}}",
            "workLog": { "dir": "{{JsonEscape(extLogs)}}" }
          },
          "web": { "jobsRoot": "{{JsonEscape(extJobs)}}" }
        }
        """);

        var analysis = ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase);

        Assert.Equal(5, analysis.AdoptSources.Count);
        Assert.Equal(5, analysis.Normalizations.Count);
        Assert.All(analysis.Normalizations, n => Assert.True(n.Adopted));
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.WorkspaceField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, extWs) &&
                                                     s.TargetRelativePath == "workspace");
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.SkillsField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, extSkills) &&
                                                     s.TargetRelativePath == "skills");
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.SpillField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, extSpills) &&
                                                     s.TargetRelativePath == "spills");
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.WorkLogField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, extLogs) &&
                                                     PathEqualsNormalized(s.TargetRelativePath, "workspace/worklogs"));
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.WebJobsField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, extJobs) &&
                                                     s.TargetRelativePath == "jobs");
    }

    [Fact]
    public void Collector_skips_missing_sources_but_records_normalization()
    {
        var missing = Path.Combine(_root, "not-there");
        WriteConfig($$"""
        {
          "agent": { "skillsDir": "{{JsonEscape(missing)}}" }
        }
        """);

        var analysis = ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase);

        Assert.True(analysis.NeedsChange);
        Assert.Empty(analysis.AdoptSources);
        var n = Assert.Single(analysis.Normalizations);
        Assert.Equal(ConfigOverrideCollector.SkillsField, n.Field);
        Assert.False(n.Adopted);
    }

    [Fact]
    public void Collector_resolves_relative_skills_against_app_base_and_relative_worklog_against_workspace()
    {
        var appSkills = Path.Combine(_appBase, "my-skills");
        CreateFile(Path.Combine(appSkills, "a.md"));
        CreateFile(Path.Combine(_legacyDir, "my-logs", "a.md"));
        WriteConfig("""
        {
          "agent": { "skillsDir": "my-skills", "workLog": { "dir": "my-logs" } },
          "web": { "jobsRoot": "relative-jobs" }
        }
        """);

        var analysis = ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase);

        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.SkillsField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, appSkills));
        Assert.Contains(analysis.AdoptSources, s => s.Field == ConfigOverrideCollector.WorkLogField &&
                                                     DataRootPathPolicy.PathEquals(s.SourcePath, Path.Combine(_legacyDir, "my-logs")));
        var jobs = analysis.Normalizations.Single(n => n.Field == ConfigOverrideCollector.WebJobsField);
        Assert.Null(jobs.ResolvedSource);
        Assert.False(jobs.Adopted);
    }

    [Fact]
    public void Collector_rejects_invalid_config_json()
    {
        WriteConfig("{ invalid");
        Assert.Throws<InvalidDataException>(() =>
            ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase));
    }

    [Fact]
    public void Collector_rejects_source_that_is_a_file()
    {
        var file = Path.Combine(_root, "not-a-dir.txt");
        CreateFile(file);
        WriteConfig($$"""{ "agent": { "skillsDir": "{{JsonEscape(file)}}" } }""");
        var ex = Assert.Throws<DataRootMigrationException>(() =>
            ConfigOverrideCollector.Analyze(_configPath, _dataDir, _dataDir, _legacyDir, _appBase));
        Assert.Contains("不是目录", ex.Message);
    }

    private static bool PathEqualsNormalized(string left, string right) =>
        string.Equals(left.Replace('/', '\\').Trim('\\'), right.Replace('/', '\\').Trim('\\'),
            StringComparison.OrdinalIgnoreCase);

    // ---------------- LegacyWorkspaceUpgradeService ----------------

    [Fact]
    public async Task Upgrade_copies_legacy_workspace_rewrites_db_and_clears_config()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "# assets");
        CreateFile(Path.Combine(_legacyDir, "jobs", "s1", "a.md"), "session");
        CreateFile(Path.Combine(_legacyDir, "worklogs", "2026", "2026-12-17.md"), "# log");
        WriteConfig("""
        {
          "servers": [ { "name": "s1" } ],
          "agent": { "workspaceDir": "" }
        }
        """);
        await WriteAgentDbAsync(Path.Combine(_dataDir, "agent.db"),
            (1, Path.Combine(_legacyDir, "jobs", "s1")),
            (2, Path.Combine(_dataDir, "other", "s2")));

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options());

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspace", "OPS_ASSETS.md")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspace", "jobs", "s1", "a.md")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspace", "worklogs", "2026", "2026-12-17.md")));
        // 旧目录保留不删
        Assert.True(File.Exists(Path.Combine(_legacyDir, "OPS_ASSETS.md")));

        var config = await File.ReadAllTextAsync(_configPath);
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "workspaceDir"));
        Assert.Contains("\"name\": \"s1\"", config);

        Assert.Equal(Path.Combine(_dataDir, "workspace", "jobs", "s1"),
            await ReadWorkspaceDirAsync(Path.Combine(_dataDir, "agent.db"), 1));
        Assert.Equal(Path.Combine(_dataDir, "other", "s2"),
            await ReadWorkspaceDirAsync(Path.Combine(_dataDir, "agent.db"), 2));

        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        var record = Assert.Single(loaded.Anchor!.Migrations);
        Assert.Equal(Path.GetFullPath(_dataDir), record.OldDataDir);
        Assert.Equal(Path.GetFullPath(_dataDir), record.NewDataDir);
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, _legacyDir));
        Assert.Empty(record.Rewrite!.ClearedOverrideFields);
        Assert.True(record.Rewrite.FilesCopied >= 3);

        // 第二次执行不需要升级
        var second = await new LegacyWorkspaceUpgradeService().RunAsync(_store, loaded.Anchor, _dataDir, Options());
        Assert.True(second.NotNeeded);
    }

    [Fact]
    public async Task Upgrade_adopts_five_explicit_overrides_clears_fields_and_rewrites_db()
    {
        var extWs = Path.Combine(_root, "ext-ws");
        var extSkills = Path.Combine(_root, "ext-skills");
        var extSpills = Path.Combine(_root, "ext-spills");
        var extLogs = Path.Combine(_root, "ext-logs");
        var extJobs = Path.Combine(_root, "ext-jobs");
        CreateFile(Path.Combine(extWs, "OPS_ASSETS.md"), "ws");
        CreateFile(Path.Combine(extSkills, "s.md"), "skill");
        CreateFile(Path.Combine(extSpills, "spill.txt"), "spill");
        CreateFile(Path.Combine(extLogs, "2026-12-17.md"), "log");
        CreateFile(Path.Combine(extJobs, "u1", "s1", "a.md"), "job");
        WriteConfig($$"""
        {
          "agent": {
            "skillsDir": "{{JsonEscape(extSkills)}}",
            "workspaceDir": "{{JsonEscape(extWs)}}",
            "spillDir": "{{JsonEscape(extSpills)}}",
            "workLog": { "dir": "{{JsonEscape(extLogs)}}" }
          },
          "web": { "jobsRoot": "{{JsonEscape(extJobs)}}" }
        }
        """);
        await WriteAgentDbAsync(Path.Combine(_dataDir, "agent.db"),
            (1, Path.Combine(extWs, "jobs", "s1")));

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options());

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspace", "OPS_ASSETS.md")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "skills", "s.md")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "spills", "spill.txt")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspace", "worklogs", "2026-12-17.md")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "jobs", "u1", "s1", "a.md")));
        // 源目录保留
        Assert.True(File.Exists(Path.Combine(extWs, "OPS_ASSETS.md")));
        Assert.True(File.Exists(Path.Combine(extSkills, "s.md")));

        var config = await File.ReadAllTextAsync(_configPath);
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "workspaceDir"));
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "skillsDir"));
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "spillDir"));
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "workLog", "dir"));
        Assert.Equal(string.Empty, GetConfigField(config, "web", "jobsRoot"));

        Assert.Equal(Path.Combine(_dataDir, "workspace", "jobs", "s1"),
            await ReadWorkspaceDirAsync(Path.Combine(_dataDir, "agent.db"), 1));

        var record = Assert.Single(_store.TryLoad().Anchor!.Migrations);
        Assert.Equal(5, record.Overrides?.Count(o => o.Adopted));
        Assert.Equal(5, record.Rewrite!.ClearedOverrideFields.Length);
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, extWs));
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, extSkills));
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, extLogs));
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, extJobs));
    }

    [Fact]
    public async Task Upgrade_fails_on_non_empty_target_pointing_to_legacy_and_keeps_config()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "old");
        CreateFile(Path.Combine(_dataDir, "workspace", "existing.md"), "keep");
        var originalConfig = $$"""{ "agent": { "workspaceDir": "{{JsonEscape(_legacyDir)}}" } }""";
        WriteConfig(originalConfig);

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options());

        Assert.False(result.Succeeded);
        Assert.Contains("冲突", result.ErrorMessage);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(_dataDir, "workspace", "existing.md")));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_legacyDir, "OPS_ASSETS.md")));
        Assert.Equal(originalConfig, await File.ReadAllTextAsync(_configPath));
        Assert.False(_store.TryLoad().Exists && _store.TryLoad().Anchor!.Migrations.Count > 0);
    }

    [Fact]
    public async Task Upgrade_blocks_nested_source_overlap()
    {
        CreateFile(Path.Combine(_legacyDir, "worklogs", "x.md"), "old log");
        var extLogs = Path.Combine(_root, "ext-logs");
        CreateFile(Path.Combine(extLogs, "y.md"), "new log");
        var originalConfig = $$"""
        {
          "agent": {
            "workspaceDir": "{{JsonEscape(_legacyDir)}}",
            "workLog": { "dir": "{{JsonEscape(extLogs)}}" }
          }
        }
        """;
        WriteConfig(originalConfig);

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options());

        Assert.False(result.Succeeded);
        Assert.Contains("重叠", result.ErrorMessage);
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspace")));
        Assert.Equal(originalConfig, await File.ReadAllTextAsync(_configPath));
    }

    [Fact]
    public async Task Upgrade_is_blocked_by_running_processes_without_changes()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "old");
        WriteConfig("{}");
        var options = new LegacyWorkspaceUpgradeOptions
        {
            LegacyWorkspaceDir = _legacyDir,
            AppBase = _appBase,
            SkipFreeSpaceCheck = true,
            ProcessDetector = () => new[] { new DataRootProcessInfo("LitSSHmcp.McpServer", 4321) }
        };

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, options);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedByProcesses);
        Assert.Single(result.BlockingProcesses);
        Assert.Contains("4321", result.ErrorMessage);
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspace")));
        Assert.Equal("{}", await File.ReadAllTextAsync(_configPath));
    }

    [Fact]
    public async Task Upgrade_cancellation_keeps_config_and_cleans_temp()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "old");
        WriteConfig("{}");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options(),
            null, cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Equal("{}", await File.ReadAllTextAsync(_configPath));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspace")));
        Assert.Empty(Directory.GetDirectories(_dataDir, "workspace.litssh-migrating-*"));
    }

    [Fact]
    public async Task Upgrade_with_only_missing_sources_normalizes_fields_without_copying()
    {
        var missing = Path.Combine(_root, "missing-skills");
        WriteConfig($$"""{ "agent": { "skillsDir": "{{JsonEscape(missing)}}" } }""");

        var result = await new LegacyWorkspaceUpgradeService().RunAsync(_store, null, _dataDir, Options());

        Assert.True(result.Succeeded, result.ErrorMessage);
        var config = await File.ReadAllTextAsync(_configPath);
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "skillsDir"));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "skills")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspace")));
    }

    [Fact]
    public void Defer_sets_workspace_dir_back_to_legacy_and_skips_future_upgrade()
    {
        CreateFile(Path.Combine(_legacyDir, "OPS_ASSETS.md"), "old");
        WriteConfig("""{ "agent": { "skillsDir": "" } }""");
        var service = new LegacyWorkspaceUpgradeService();

        Assert.True(service.IsUpgradeNeeded(null, _dataDir, Options()));
        Assert.True(service.Defer(_store, null, _dataDir, _legacyDir, _appBase));

        var config = File.ReadAllText(_configPath);
        Assert.Equal(Path.GetFullPath(_legacyDir), GetConfigField(config, "agent", "workspaceDir"));
        var anchor = _store.TryLoad().Anchor;
        Assert.NotNull(anchor);
        Assert.True(anchor!.LegacyUpgradeDeferred);
        Assert.False(service.IsUpgradeNeeded(anchor, _dataDir, Options()));
    }

    // ---------------- Config 字段工具与归一化 ----------------

    [Fact]
    public void ClearOverrideFields_only_clears_non_empty_and_preserves_other_fields()
    {
        WriteConfig("""
        {
          "schemaVersion": 9,
          "agent": {
            "workspaceDir": "D:\\ext\\ws",
            "skillsDir": "",
            "spillDir": "D:\\ext\\spills",
            "workLog": { "dir": "D:\\ext\\logs", "enabled": true }
          },
          "web": { "jobsRoot": "D:\\ext\\jobs" }
        }
        """);

        var cleared = ConfigPathRewriter.ClearOverrideFields(_configPath);

        Assert.Equal(4, cleared.Count);
        Assert.Equal("D:\\ext\\ws", cleared["agent.workspaceDir"]);
        var config = File.ReadAllText(_configPath);
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "workspaceDir"));
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "spillDir"));
        Assert.Equal(string.Empty, GetConfigField(config, "agent", "workLog", "dir"));
        Assert.Equal(string.Empty, GetConfigField(config, "web", "jobsRoot"));
        using var doc = JsonDocument.Parse(config);
        Assert.Equal(9, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(doc.RootElement.GetProperty("agent").GetProperty("workLog").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void SetOverrideField_creates_missing_agent_object_and_invalid_json_throws()
    {
        WriteConfig("{}");
        Assert.True(ConfigPathRewriter.SetOverrideField(_configPath, "agent.workspaceDir", @"C:\legacy\LitSSH"));
        Assert.Equal(@"C:\legacy\LitSSH", GetConfigField(File.ReadAllText(_configPath), "agent", "workspaceDir"));

        WriteConfig("{ bad");
        Assert.Throws<InvalidDataException>(() => ConfigPathRewriter.ClearOverrideFields(_configPath));
        Assert.Throws<InvalidDataException>(() => ConfigPathRewriter.SetOverrideField(_configPath, "agent.workspaceDir", "x"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
