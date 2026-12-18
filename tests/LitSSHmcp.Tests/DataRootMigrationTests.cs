using System.IO;
using System.Text.Json;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

public class DataRootMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-migration-" + Guid.NewGuid().ToString("N"));
    private readonly DataRootStore _store;
    private readonly string _oldDir;
    private readonly string _newDir;
    private readonly string _legacyDir;

    public DataRootMigrationTests()
    {
        Directory.CreateDirectory(_root);
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
        _oldDir = Path.Combine(_root, "old-data");
        _newDir = Path.Combine(_root, "new-data");
        _legacyDir = Path.Combine(_root, "legacy-workspace-nonexistent");
        Directory.CreateDirectory(_oldDir);
    }

    private DataRootMigrationOptions Opt(bool checkProcesses = false) => new()
    {
        CheckRunningProcesses = checkProcesses,
        LegacyWorkspaceDir = _legacyDir,
        AppBase = _root
    };

    private async Task CreateStandardOldDataAsync()
    {
        var oldEscaped = JsonEscape(_oldDir);
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "config.json"), $$"""
        {
          "servers": [ { "name": "s1", "password": "enc:secret" } ],
          "agent": {
            "skillsDir": "{{oldEscaped}}\\skills",
            "workspaceDir": "{{oldEscaped}}\\workspace",
            "spillDir": "{{oldEscaped}}\\spills",
            "workLog": { "dir": "{{oldEscaped}}\\worklog" }
          },
          "web": { "jobsRoot": "{{oldEscaped}}\\jobs" }
        }
        """);
        await WriteAgentDbAsync(Path.Combine(_oldDir, "agent.db"), 1,
            Path.Combine(_oldDir, "workspace", "jobs", "s1"));
        Directory.CreateDirectory(Path.Combine(_oldDir, "workspace"));
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "workspace", "OPS_ASSETS.md"), "# assets");
        Directory.CreateDirectory(Path.Combine(_oldDir, "logs"));
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "logs", "a.log"), "log");
        Directory.CreateDirectory(Path.Combine(_oldDir, "empty-dir"));
        Directory.CreateDirectory(Path.Combine(_oldDir, "skills"));
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "skills", "s.md"), "skill");
    }

    private DataRootAnchor CreatePendingAnchor(string oldDataDir, string target, string migrationId = "mid-1")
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
                MigrationId = migrationId
            }
        };
        _store.Save(anchor);
        return anchor;
    }

    private static async Task WriteAgentDbAsync(string dbPath, long id, string workspaceDir)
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
        await using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO agent_sessions(Id, WorkspaceDir) VALUES (@id, @dir);";
        insert.Parameters.AddWithValue("@id", id);
        insert.Parameters.AddWithValue("@dir", workspaceDir);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadAgentDbWorkspaceDirAsync(string dbPath, long id)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT WorkspaceDir FROM agent_sessions WHERE Id=@id;";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? string.Empty;
    }

    [Fact]
    public async Task Migrates_copies_rewrites_and_switches_atomically()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_newDir, "workspace", "OPS_ASSETS.md")));
        Assert.True(File.Exists(Path.Combine(_newDir, "logs", "a.log")));
        Assert.True(Directory.Exists(Path.Combine(_newDir, "empty-dir")));

        var newEscaped = JsonEscape(_newDir);
        var config = await File.ReadAllTextAsync(Path.Combine(_newDir, "config.json"));
        using (var doc = JsonDocument.Parse(config))
        {
            // P1：5 个旧目录覆盖字段统一置空并跟随新默认布局（workspace/skills/spills/jobs）
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("agent").GetProperty("skillsDir").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("agent").GetProperty("workspaceDir").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("agent").GetProperty("spillDir").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("agent").GetProperty("workLog").GetProperty("dir").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("web").GetProperty("jobsRoot").GetString());
        }
        Assert.Contains("enc:secret", config);
        Assert.DoesNotContain(JsonEscape(_oldDir), config);
        Assert.DoesNotContain(newEscaped, config);

        Assert.Equal(Path.Combine(_newDir, "workspace", "jobs", "s1"),
            await ReadAgentDbWorkspaceDirAsync(Path.Combine(_newDir, "agent.db"), 1));

        // 旧目录完整保留（复制不删除）
        Assert.True(File.Exists(Path.Combine(_oldDir, "workspace", "OPS_ASSETS.md")));
        Assert.True(File.Exists(Path.Combine(_oldDir, "agent.db")));

        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        Assert.Equal(Path.GetFullPath(_newDir), loaded.Anchor?.DataDir);
        Assert.Null(loaded.Anchor?.Pending);
        var record = Assert.Single(loaded.Anchor!.Migrations);
        Assert.Equal(Path.GetFullPath(_oldDir), record.OldDataDir);
        Assert.Equal(Path.GetFullPath(_newDir), record.NewDataDir);
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, _oldDir));
        Assert.Equal(5, record.Rewrite?.ConfigFields.Length);
        Assert.Equal(1, record.Rewrite?.SessionWorkspaceRows);
        Assert.True(record.Rewrite!.FilesCopied >= 5);

        Assert.Empty(Directory.GetDirectories(_root, "new-data.litssh-migrating-*"));
        Assert.False(File.Exists(Path.Combine(_newDir, ".litssh-write-probe")));
    }

    [Fact]
    public async Task Skips_anchor_internal_files_when_old_dir_is_anchor_dir()
    {
        var anchorDir = _store.AnchorDir;
        Directory.CreateDirectory(anchorDir);
        await File.WriteAllTextAsync(Path.Combine(anchorDir, "config.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(anchorDir, "data.txt"), "hello");
        var anchor = CreatePendingAnchor(anchorDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, anchorDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_newDir, "data.txt")));
        Assert.True(File.Exists(Path.Combine(_newDir, "config.json")));
        Assert.False(File.Exists(Path.Combine(_newDir, DataRootStore.FileName)));
        Assert.False(File.Exists(Path.Combine(_newDir, DataRootStore.FileName + ".bak")));
        Assert.False(File.Exists(Path.Combine(_newDir, DataRootStore.MigrationLockFileName)));
        Assert.True(File.Exists(_store.AnchorPath));
        Assert.Equal(Path.GetFullPath(_newDir), _store.TryLoad().Anchor?.DataDir);
    }

    [Fact]
    public async Task Running_processes_block_migration_hard()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        var options = new DataRootMigrationOptions
        {
            LegacyWorkspaceDir = _legacyDir,
            AppBase = _root,
            ProcessDetector = () => new[]
            {
                new DataRootProcessInfo("LitSSHmcp.Web", 1234),
                new DataRootProcessInfo("LitSSHmcp.McpServer", 5678)
            }
        };

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir, options);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedByProcesses);
        Assert.Equal(2, result.BlockingProcesses.Count);
        Assert.Contains("LitSSHmcp.Web", result.ErrorMessage);
        Assert.Contains("1234", result.ErrorMessage);
        Assert.Contains("关闭", result.ErrorMessage);
        Assert.False(Directory.Exists(_newDir));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
    }

    [Fact]
    public async Task Sqlite_databases_use_online_backup_and_skip_stale_wal()
    {
        await CreateStandardOldDataAsync();

        // 旧目录放一个带未 checkpoint WAL 数据的 SQLite 库（迁移期间连接保持打开）与伴随密钥文件。
        var oldAudit = Path.Combine(_oldDir, "audit.db");
        await using var holder = new SqliteConnection($"Data Source={oldAudit};Pooling=False");
        await holder.OpenAsync();
        await using (var wal = holder.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            Assert.Equal("wal", Convert.ToString(await wal.ExecuteScalarAsync()));
        }
        await using (var autockpt = holder.CreateCommand())
        {
            autockpt.CommandText = "PRAGMA wal_autocheckpoint=0;";
            await autockpt.ExecuteNonQueryAsync();
        }
        await using (var setup = holder.CreateCommand())
        {
            setup.CommandText =
                "CREATE TABLE entries(v TEXT NOT NULL);" +
                "INSERT INTO entries(v) VALUES ('in-wal-1');" +
                "INSERT INTO entries(v) VALUES ('in-wal-2');";
            await setup.ExecuteNonQueryAsync();
        }
        Assert.True(File.Exists(oldAudit + "-wal"));
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "audit.db.key"), "key-material");

        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.True(result.Succeeded, result.ErrorMessage);
        var newAudit = Path.Combine(_newDir, "audit.db");
        Assert.True(File.Exists(newAudit));
        Assert.False(File.Exists(newAudit + "-wal"));
        Assert.False(File.Exists(newAudit + "-shm"));
        Assert.Equal("key-material", await File.ReadAllTextAsync(newAudit + ".key"));

        // 新库是包含 WAL 已提交行的自洽快照，不依赖旧 -wal 文件。
        await using var check = new SqliteConnection($"Data Source={newAudit};Pooling=False");
        await check.OpenAsync();
        await using var query = check.CreateCommand();
        query.CommandText = "SELECT v FROM entries ORDER BY rowid;";
        var values = new List<string>();
        await using (var reader = await query.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                values.Add(reader.GetString(0));
        }
        Assert.Equal(new[] { "in-wal-1", "in-wal-2" }, values);
    }

    [Fact]
    public async Task Non_empty_target_fails_and_preserves_everything()
    {
        await CreateStandardOldDataAsync();
        Directory.CreateDirectory(_newDir);
        await File.WriteAllTextAsync(Path.Combine(_newDir, "existing.txt"), "keep");
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.False(result.Succeeded);
        Assert.Contains("非空", result.ErrorMessage);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(_newDir, "existing.txt")));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
        Assert.True(File.Exists(Path.Combine(_oldDir, "config.json")));
    }

    [Fact]
    public async Task Cancellation_cleans_staging_and_keeps_old_anchor()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root }, null, cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.False(Directory.Exists(_newDir));
        Assert.Empty(Directory.GetDirectories(_root, "new-data.litssh-migrating-*"));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
    }

    [Fact]
    public async Task Cancellation_during_copy_removes_staging()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnCopyProgress(cts);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root }, progress, cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.False(Directory.Exists(_newDir));
        Assert.Empty(Directory.GetDirectories(_root, "new-data.litssh-migrating-*"));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
        Assert.True(File.Exists(Path.Combine(_oldDir, "config.json")));
    }

    [Fact]
    public async Task Extra_source_is_copied_and_paths_are_rewritten()
    {
        var extDir = Path.Combine(_root, "external-workspace");
        Directory.CreateDirectory(extDir);
        await File.WriteAllTextAsync(Path.Combine(extDir, "OPS_ASSETS.md"), "ext");
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "config.json"),
            $$"""{ "agent": { "workspaceDir": "{{JsonEscape(extDir)}}" } }""");
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions
            {
                CheckRunningProcesses = false,
                LegacyWorkspaceDir = _legacyDir,
                AppBase = _root,
                ExtraSources = new[] { new DataRootMigrationSource(extDir, "workspace") }
            });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("ext", await File.ReadAllTextAsync(Path.Combine(_newDir, "workspace", "OPS_ASSETS.md")));
        var config = await File.ReadAllTextAsync(Path.Combine(_newDir, "config.json"));
        using (var doc = JsonDocument.Parse(config))
        {
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("agent").GetProperty("workspaceDir").GetString());
            if (doc.RootElement.GetProperty("agent").TryGetProperty("skillsDir", out var skillsDir))
                Assert.Equal(string.Empty, skillsDir.GetString());
            if (doc.RootElement.GetProperty("agent").TryGetProperty("spillDir", out var spillDir))
                Assert.Equal(string.Empty, spillDir.GetString());
            if (doc.RootElement.GetProperty("agent").TryGetProperty("workLog", out var workLog) &&
                workLog.TryGetProperty("dir", out var workLogDir))
                Assert.Equal(string.Empty, workLogDir.GetString());
            if (doc.RootElement.TryGetProperty("web", out var web) &&
                web.TryGetProperty("jobsRoot", out var jobsRoot))
                Assert.Equal(string.Empty, jobsRoot.GetString());
        }
        var record = Assert.Single(_store.TryLoad().Anchor!.Migrations);
        Assert.Contains(record.Overrides ?? new List<DataRootOverrideRecord>(),
            o => o.Field == "agent.workspaceDir" && o.Adopted);
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, extDir));
        Assert.Contains(record.RetainedDirs, dir => DataRootPathPolicy.PathEquals(dir, _oldDir));
    }

    [Fact]
    public async Task Extra_source_conflicting_with_existing_target_fails()
    {
        var extDir = Path.Combine(_root, "external-workspace");
        Directory.CreateDirectory(extDir);
        await File.WriteAllTextAsync(Path.Combine(extDir, "OPS_ASSETS.md"), "ext");
        Directory.CreateDirectory(Path.Combine(_oldDir, "workspace"));
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "workspace", "existing.md"), "keep");
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "config.json"), "{}");
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions
            {
                CheckRunningProcesses = false,
                LegacyWorkspaceDir = _legacyDir,
                AppBase = _root,
                ExtraSources = new[] { new DataRootMigrationSource(extDir, "workspace") }
            });

        Assert.False(result.Succeeded);
        Assert.Contains("冲突", result.ErrorMessage);
        Assert.False(Directory.Exists(_newDir));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
    }

    [Fact]
    public async Task Missing_extra_source_is_skipped_without_error()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        var missing = Path.Combine(_root, "not-there");

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions
            {
                CheckRunningProcesses = false,
                LegacyWorkspaceDir = _legacyDir,
                AppBase = _root,
                ExtraSources = new[] { new DataRootMigrationSource(missing, "workspace-extra") }
            });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(Directory.Exists(Path.Combine(_newDir, "workspace-extra")));
        Assert.DoesNotContain(_store.TryLoad().Anchor!.Migrations[0].RetainedDirs,
            dir => DataRootPathPolicy.PathEquals(dir, missing));
    }

    [Fact]
    public async Task Overlapping_targets_are_rejected()
    {
        await CreateStandardOldDataAsync();
        var nested = Path.Combine(_oldDir, "nested-target");
        var anchor = CreatePendingAnchor(_oldDir, nested);

        var nestedResult = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });
        Assert.False(nestedResult.Succeeded);
        Assert.Contains("不能位于旧数据目录内", nestedResult.ErrorMessage);

        var parentAnchor = CreatePendingAnchor(_oldDir, _root);
        var parentResult = await new DataRootMigrationService().RunPendingAsync(_store, parentAnchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });
        Assert.False(parentResult.Succeeded);
        Assert.Contains("父目录", parentResult.ErrorMessage);
    }

    [Fact]
    public async Task Stale_staging_directory_is_cleaned_before_migration()
    {
        await CreateStandardOldDataAsync();
        var stale = Path.Combine(_root, "new-data.litssh-migrating-stale");
        Directory.CreateDirectory(stale);
        await File.WriteAllTextAsync(Path.Combine(stale, "junk.txt"), "junk");
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(Directory.Exists(stale));
        Assert.Empty(Directory.GetDirectories(_root, "new-data.litssh-migrating-*"));
    }

    [Fact]
    public async Task Invalid_config_fails_after_copy_and_cleans_staging()
    {
        await File.WriteAllTextAsync(Path.Combine(_oldDir, "config.json"), "{ invalid");
        var anchor = CreatePendingAnchor(_oldDir, _newDir);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.False(result.Succeeded);
        Assert.Contains("config.json", result.ErrorMessage);
        Assert.False(Directory.Exists(_newDir));
        Assert.Empty(Directory.GetDirectories(_root, "new-data.litssh-migrating-*"));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
        Assert.True(File.Exists(Path.Combine(_oldDir, "config.json")));
    }

    [Fact]
    public async Task Concurrent_migration_is_blocked_by_lock_file()
    {
        await CreateStandardOldDataAsync();
        var anchor = CreatePendingAnchor(_oldDir, _newDir);
        Directory.CreateDirectory(_store.AnchorDir);
        await using var held = new FileStream(_store.MigrationLockPath, FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);

        var result = await new DataRootMigrationService().RunPendingAsync(_store, anchor, _oldDir,
            new DataRootMigrationOptions { CheckRunningProcesses = false, LegacyWorkspaceDir = _legacyDir, AppBase = _root });

        Assert.False(result.Succeeded);
        Assert.Contains("另一个数据目录迁移正在执行", result.ErrorMessage);
        Assert.False(Directory.Exists(_newDir));
        Assert.NotNull(_store.TryLoad().Anchor?.Pending);
    }

    private static string JsonEscape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private sealed class CancelOnCopyProgress : IProgress<DataRootMigrationProgress>
    {
        private readonly CancellationTokenSource _cts;

        public CancelOnCopyProgress(CancellationTokenSource cts) => _cts = cts;

        public void Report(DataRootMigrationProgress value)
        {
            if (value.BytesCopied > 0 && value.Phase.StartsWith("正在复制", StringComparison.Ordinal))
                _cts.Cancel();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
