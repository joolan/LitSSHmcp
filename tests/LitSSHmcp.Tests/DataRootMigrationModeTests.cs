using System.IO;
using System.Text.Json;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

public class DataRootMigrationModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-mode-" + Guid.NewGuid().ToString("N"));
    private readonly DataRootStore _store;
    private readonly string _oldDir;
    private readonly string _newDir;
    private readonly string _legacyDir;

    public DataRootMigrationModeTests()
    {
        Directory.CreateDirectory(_root);
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
        _oldDir = Path.Combine(_root, "old-data");
        _newDir = Path.Combine(_root, "new-data");
        _legacyDir = Path.Combine(_root, "legacy-workspace-nonexistent");
        Directory.CreateDirectory(_oldDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    private DataRootMigrationOptions Opt(bool checkProcesses = false) => new()
    {
        CheckRunningProcesses = checkProcesses,
        LegacyWorkspaceDir = _legacyDir,
        AppBase = _root
    };

    private DataRootAnchor CreatePendingAnchor(string oldDataDir, string target, DataRootMigrationMode mode,
        string migrationId = "mid-mode")
    {
        var anchor = new DataRootAnchor
        {
            DataDir = oldDataDir,
            Pending = new PendingDataRootMigration
            {
                Target = target,
                Raw = target,
                AppBase = _root,
                RequestedAt = DateTimeOffset.Now.ToString("O"),
                MigrationId = migrationId,
                Mode = mode
            }
        };
        _store.Save(anchor);
        return anchor;
    }

    private async Task CreateOldDataAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "config.json"), """
            {
              "servers": [ { "name": "old-server" } ],
              "agent": {
                "skillsDir": "",
                "workspaceDir": "",
                "spillDir": "",
                "workLog": { "dir": "" }
              },
              "web": { "jobsRoot": "" }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "old-only.txt"), "old");
        await WriteAgentDbAsync(Path.Combine(_oldDir, "agent.db"),
            (1, Path.Combine(_oldDir, "workspace", "jobs", "u1", "s1")));
    }

    private static async Task WriteAgentDbAsync(string dbPath, params (long Id, string WorkspaceDir)[] rows)
    {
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
        foreach (var (id, workspaceDir) in rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO agent_sessions (Id, WorkspaceDir) VALUES (@id, @dir);";
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@dir", workspaceDir);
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

    private static string JsonEscape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    [Fact]
    public void Validate_allow_non_empty_reports_flags_and_allows_save()
    {
        var target = Path.Combine(_root, "occupied");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(target, "config.json"), "{}");

        var allowed = DataRootPathPolicy.Validate(_oldDir, target, _root, null, 0, allowNonEmptyTarget: true);
        Assert.True(allowed.IsValid, string.Join("；", allowed.Errors));
        Assert.True(allowed.TargetHasExistingContent);
        Assert.True(allowed.TargetHasConfigFile);

        var rejected = DataRootPathPolicy.Validate(_oldDir, target, _root, null, 0);
        Assert.False(rejected.IsValid);
        Assert.Contains(rejected.Errors, e => e.Contains("非空"));
        Assert.True(rejected.TargetHasExistingContent);

        var withoutConfig = Path.Combine(_root, "occupied-no-config");
        Directory.CreateDirectory(withoutConfig);
        File.WriteAllText(Path.Combine(withoutConfig, "keep.txt"), "keep");
        var allowedNoConfig = DataRootPathPolicy.Validate(_oldDir, withoutConfig, _root, null, 0,
            allowNonEmptyTarget: true);
        Assert.True(allowedNoConfig.IsValid, string.Join("；", allowedNoConfig.Errors));
        Assert.True(allowedNoConfig.TargetHasExistingContent);
        Assert.False(allowedNoConfig.TargetHasConfigFile);
    }

    [Fact]
    public async Task Overwrite_mode_backs_up_existing_target_and_replaces_it()
    {
        await CreateOldDataAsync();
        Directory.CreateDirectory(_newDir);
        await File.WriteAllTextAsync(Path.Combine(_newDir, "existing.txt"), "target-old");
        var anchor = CreatePendingAnchor(_oldDir, _newDir, DataRootMigrationMode.Overwrite);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, Opt());

        Assert.True(result.Succeeded, result.ErrorMessage);
        var record = Assert.IsType<DataRootMigrationRecord>(result.Record);
        Assert.Equal(DataRootMigrationMode.Overwrite, record.Mode);
        Assert.False(string.IsNullOrWhiteSpace(record.ReplacedTargetBackupDir));
        var backup = record.ReplacedTargetBackupDir!;
        Assert.True(Directory.Exists(backup));
        Assert.Equal("target-old", await File.ReadAllTextAsync(Path.Combine(backup, "existing.txt")));
        Assert.False(File.Exists(Path.Combine(_newDir, "existing.txt")));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_newDir, "old-only.txt")));
        Assert.True(File.Exists(Path.Combine(_newDir, "config.json")));

        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        Assert.Equal(Path.GetFullPath(_newDir), loaded.Anchor?.DataDir);
        Assert.Null(loaded.Anchor?.Pending);
        Assert.Equal(DataRootMigrationMode.Overwrite, Assert.Single(loaded.Anchor!.Migrations).Mode);
        Assert.Equal(backup, loaded.Anchor!.Migrations.Single().ReplacedTargetBackupDir);
    }

    [Fact]
    public async Task Relink_mode_switches_pointer_rewrites_target_paths_and_keeps_files()
    {
        await CreateOldDataAsync();
        Directory.CreateDirectory(_newDir);
        var newEscaped = JsonEscape(_newDir);
        var oldEscaped = JsonEscape(_oldDir);
        await File.WriteAllTextAsync(Path.Combine(_newDir, "config.json"), $$"""
            {
              "servers": [ { "name": "target-server" } ],
              "agent": {
                "skillsDir": "D:\\OldPC\\LitSSH\\skills",
                "workspaceDir": "",
                "spillDir": "{{newEscaped}}\\custom-spills",
                "workLog": { "dir": "{{oldEscaped}}\\workspace\\worklogs" }
              },
              "web": { "jobsRoot": "D:\\OldPC\\LitSSH\\jobs" }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(_newDir, "target-custom.txt"), "target-keep");
        await WriteAgentDbAsync(Path.Combine(_newDir, "agent.db"),
            (1, Path.Combine(_oldDir, "workspace", "jobs", "u1", "s1")),
            (2, @"D:\OtherUser\AppData\Roaming\LitSSH\workspace\jobs\u2\s2"),
            (3, Path.Combine(_newDir, "workspace", "jobs", "u3", "s3")));
        var anchor = CreatePendingAnchor(_oldDir, _newDir, DataRootMigrationMode.Relink);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, Opt());

        Assert.True(result.Succeeded, result.ErrorMessage);
        var record = Assert.IsType<DataRootMigrationRecord>(result.Record);
        Assert.Equal(DataRootMigrationMode.Relink, record.Mode);
        Assert.Equal(0, record.Rewrite!.FilesCopied);
        Assert.Equal(0, record.Rewrite.BytesCopied);
        Assert.Equal(2, record.Rewrite.SessionWorkspaceRows);
        Assert.Contains("agent.workLog.dir", record.Rewrite.ConfigFields);
        Assert.Contains("agent.skillsDir", record.Rewrite.ClearedOverrideFields);
        Assert.Contains("web.jobsRoot", record.Rewrite.ClearedOverrideFields);
        Assert.DoesNotContain("agent.spillDir", record.Rewrite.ClearedOverrideFields);
        Assert.Contains(_oldDir, record.RetainedDirs);
        Assert.Null(record.ReplacedTargetBackupDir);

        // 目标目录现有文件保持，旧目录文件不复制
        Assert.Equal("target-keep", await File.ReadAllTextAsync(Path.Combine(_newDir, "target-custom.txt")));
        Assert.False(File.Exists(Path.Combine(_newDir, "old-only.txt")));

        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_newDir, "config.json"))))
        {
            var agent = doc.RootElement.GetProperty("agent");
            Assert.Equal(string.Empty, agent.GetProperty("skillsDir").GetString());
            Assert.Equal(string.Empty, agent.GetProperty("workspaceDir").GetString());
            Assert.Equal(Path.Combine(_newDir, "custom-spills"), agent.GetProperty("spillDir").GetString());
            Assert.Equal(Path.Combine(_newDir, "workspace", "worklogs"),
                agent.GetProperty("workLog").GetProperty("dir").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("web").GetProperty("jobsRoot").GetString());
            Assert.Equal("target-server", doc.RootElement.GetProperty("servers")[0].GetProperty("name").GetString());
        }

        Assert.Equal(Path.Combine(_newDir, "workspace", "jobs", "u1", "s1"),
            await ReadWorkspaceDirAsync(Path.Combine(_newDir, "agent.db"), 1));
        Assert.Equal(Path.Combine(_newDir, "workspace", "jobs", "u2", "s2"),
            await ReadWorkspaceDirAsync(Path.Combine(_newDir, "agent.db"), 2));
        Assert.Equal(Path.Combine(_newDir, "workspace", "jobs", "u3", "s3"),
            await ReadWorkspaceDirAsync(Path.Combine(_newDir, "agent.db"), 3));

        // 旧目录保持完整（未复制、未删除）
        Assert.True(File.Exists(Path.Combine(_oldDir, "old-only.txt")));
        Assert.True(File.Exists(Path.Combine(_oldDir, "agent.db")));

        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        Assert.Equal(Path.GetFullPath(_newDir), loaded.Anchor?.DataDir);
        Assert.Null(loaded.Anchor?.Pending);
        Assert.Equal(DataRootMigrationMode.Relink, Assert.Single(loaded.Anchor!.Migrations).Mode);
    }

    [Fact]
    public async Task Relink_requires_target_config_json_and_preserves_files()
    {
        await CreateOldDataAsync();
        Directory.CreateDirectory(_newDir);
        await File.WriteAllTextAsync(Path.Combine(_newDir, "keep.txt"), "keep");
        var anchor = CreatePendingAnchor(_oldDir, _newDir, DataRootMigrationMode.Relink);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, Opt());

        Assert.False(result.Succeeded);
        Assert.Contains("config.json", result.ErrorMessage);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(_newDir, "keep.txt")));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
        Assert.Equal(Path.GetFullPath(_oldDir), _store.TryLoad().Anchor?.DataDir);
    }

    [Fact]
    public async Task Relink_rejects_missing_or_empty_target()
    {
        await CreateOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir, DataRootMigrationMode.Relink);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, Opt());

        Assert.False(result.Succeeded);
        Assert.Contains("为空或不存在", result.ErrorMessage);
        Assert.False(Directory.Exists(_newDir));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
    }

    [Fact]
    public async Task Relink_failure_restores_target_config_and_db()
    {
        await CreateOldDataAsync();
        Directory.CreateDirectory(_newDir);
        var invalidConfig = "{ not-json";
        await File.WriteAllTextAsync(Path.Combine(_newDir, "config.json"), invalidConfig);
        var dbPath = Path.Combine(_newDir, "agent.db");
        await WriteAgentDbAsync(dbPath, (1, @"D:\Other\workspace\jobs\u\s"));
        var configPath = Path.Combine(_newDir, "config.json");
        var anchor = CreatePendingAnchor(_oldDir, _newDir, DataRootMigrationMode.Relink);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, Opt());

        Assert.False(result.Succeeded);
        Assert.Equal(invalidConfig, await File.ReadAllTextAsync(configPath));
        Assert.Equal(@"D:\Other\workspace\jobs\u\s", await ReadWorkspaceDirAsync(dbPath, 1));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
        Assert.Equal(Path.GetFullPath(_oldDir), _store.TryLoad().Anchor?.DataDir);
    }

    [Fact]
    public async Task Anchor_mode_roundtrips_and_legacy_pending_defaults_to_copy()
    {
        var anchor = new DataRootAnchor
        {
            DataDir = _oldDir,
            Pending = new PendingDataRootMigration
            {
                Target = _newDir,
                RequestedAt = DateTimeOffset.Now.ToString("O"),
                MigrationId = "m-relink",
                Mode = DataRootMigrationMode.Relink
            }
        };
        _store.Save(anchor);
        Assert.Contains("\"relink\"", await File.ReadAllTextAsync(_store.AnchorPath),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(DataRootMigrationMode.Relink, _store.TryLoad().Anchor?.Pending?.Mode);

        // 旧版本锚点（无 mode 字段）默认 Copy
        var legacyPath = Path.Combine(_root, "legacy-anchor", "data-root.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        await File.WriteAllTextAsync(legacyPath, $$"""
            {
              "version": 1,
              "dataDir": "{{JsonEscape(_oldDir)}}",
              "pending": {
                "target": "{{JsonEscape(_newDir)}}",
                "requestedAt": "2026-01-01T00:00:00+08:00",
                "migrationId": "legacy"
              }
            }
            """);
        var legacy = new DataRootStore(legacyPath).TryLoad();
        Assert.Null(legacy.Error);
        Assert.Equal(DataRootMigrationMode.Copy, legacy.Anchor?.Pending?.Mode);
    }
}
