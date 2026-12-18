using System.IO;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

public class PathPrefixMapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-prefix-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Maps_same_path_and_child_by_segment_boundary()
    {
        var oldDir = Path.Combine(_root, "data");
        var newDir = Path.Combine(_root, "new-data");
        var map = PathPrefixMap.Create(new[] { (oldDir, newDir) });

        Assert.True(map.TryMap(oldDir, out var same));
        Assert.Equal(Path.GetFullPath(newDir), same);

        Assert.True(map.TryMap(Path.Combine(oldDir, "workspace", "a.md"), out var child));
        Assert.Equal(Path.Combine(newDir, "workspace", "a.md"), child);

        Assert.False(map.TryMap(oldDir + "2" + Path.DirectorySeparatorChar + "x", out _));
    }

    [Fact]
    public void Longest_prefix_wins_and_case_is_ignored()
    {
        var oldDir = Path.Combine(_root, "data");
        var extDir = Path.Combine(oldDir, "ext");
        var newDir = Path.Combine(_root, "new-data");
        var extTarget = Path.Combine(newDir, "workspace");
        var map = PathPrefixMap.Create(new[]
        {
            (oldDir, newDir),
            (extDir, extTarget)
        });

        Assert.True(map.TryMap(Path.Combine(extDir.ToUpperInvariant(), "logs", "x.md"), out var mapped));
        Assert.Equal(Path.Combine(extTarget, "logs", "x.md"), mapped);

        Assert.True(map.TryMap(Path.Combine(oldDir, "other.txt"), out var other));
        Assert.Equal(Path.Combine(newDir, "other.txt"), other);
    }

    [Fact]
    public void Relative_and_empty_paths_are_not_mapped()
    {
        var map = PathPrefixMap.Create(new[] { (Path.Combine(_root, "data"), Path.Combine(_root, "new")) });

        Assert.False(map.TryMap("relative\\path", out _));
        Assert.False(map.TryMap("", out _));
        Assert.False(map.TryMap(null, out _));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}

public class ConfigPathRewriterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-rewrite-" + Guid.NewGuid().ToString("N"));
    private readonly string _oldDir;
    private readonly string _newDir;
    private readonly PathPrefixMap _map;

    public ConfigPathRewriterTests()
    {
        Directory.CreateDirectory(_root);
        _oldDir = Path.Combine(_root, "old");
        _newDir = Path.Combine(_root, "new");
        Directory.CreateDirectory(_oldDir);
        Directory.CreateDirectory(_newDir);
        _map = PathPrefixMap.Create(new[] { (_oldDir, _newDir) });
    }

    [Fact]
    public void Rewrites_known_config_fields_and_preserves_other_content()
    {
        var configPath = Path.Combine(_oldDir, "config.json");
        var oldEscaped = JsonEscape(_oldDir);
        var json = $$"""
        {
          "servers": [
            { "name": "s1", "password": "enc:keepme" }
          ],
          "agent": {
            "skillsDir": "{{oldEscaped}}\\skills",
            "workspaceDir": "{{oldEscaped}}\\workspace",
            "spillDir": "{{oldEscaped}}\\spills",
            "workLog": { "dir": "{{oldEscaped}}\\worklog" }
          },
          "web": { "jobsRoot": "{{oldEscaped}}\\jobs" }
        }
        """;
        File.WriteAllText(configPath, json);

        var fields = ConfigPathRewriter.RewriteConfigFile(configPath, _map);

        Assert.Equal(new[]
        {
            "agent.skillsDir", "agent.spillDir", "agent.workLog.dir", "agent.workspaceDir", "web.jobsRoot"
        }, fields.OrderBy(x => x, StringComparer.Ordinal));
        var rewritten = File.ReadAllText(configPath);
        Assert.Contains("enc:keepme", rewritten);
        Assert.DoesNotContain(oldEscaped, rewritten);
        var expectedNew = JsonEscape(_newDir);
        Assert.Contains(expectedNew + "\\\\skills", rewritten);
        Assert.Contains(expectedNew + "\\\\workspace", rewritten);
        Assert.Contains(expectedNew + "\\\\spills", rewritten);
        Assert.Contains(expectedNew + "\\\\worklog", rewritten);
        Assert.Contains(expectedNew + "\\\\jobs", rewritten);
    }

    [Fact]
    public void Leaves_external_paths_untouched()
    {
        var configPath = Path.Combine(_oldDir, "config.json");
        var external = Path.Combine(_root, "external-workspace");
        var oldEscaped = JsonEscape(_oldDir);
        var externalEscaped = JsonEscape(external);
        File.WriteAllText(configPath,
            $$"""{ "agent": { "workspaceDir": "{{externalEscaped}}", "skillsDir": "{{oldEscaped}}\\skills" } }""");

        var fields = ConfigPathRewriter.RewriteConfigFile(configPath, _map);

        Assert.Equal(new[] { "agent.skillsDir" }, fields);
        var rewritten = File.ReadAllText(configPath);
        Assert.Contains(externalEscaped, rewritten);
        Assert.Contains(JsonEscape(_newDir) + "\\\\skills", rewritten);
    }

    [Fact]
    public async Task Rewrites_agent_db_workspace_dir_rows()
    {
        var db = Path.Combine(_oldDir, "agent.db");
        await using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE agent_sessions (Id INTEGER PRIMARY KEY, WorkspaceDir TEXT NOT NULL DEFAULT '');
                INSERT INTO agent_sessions(Id, WorkspaceDir) VALUES (1, @inside);
                INSERT INTO agent_sessions(Id, WorkspaceDir) VALUES (2, @outside);
                INSERT INTO agent_sessions(Id, WorkspaceDir) VALUES (3, '');
                """;
            cmd.Parameters.AddWithValue("@inside", Path.Combine(_oldDir, "workspace", "jobs", "s1"));
            cmd.Parameters.AddWithValue("@outside", Path.Combine(_root, "external", "jobs", "s2"));
            await cmd.ExecuteNonQueryAsync();
        }

        var updated = await ConfigPathRewriter.RewriteAgentDbAsync(db, _map);

        Assert.Equal(1, updated);
        await using var verify = new SqliteConnection($"Data Source={db};Pooling=False");
        await verify.OpenAsync();
        await using var select = verify.CreateCommand();
        select.CommandText = "SELECT WorkspaceDir FROM agent_sessions ORDER BY Id;";
        var rows = new List<string>();
        await using (var reader = await select.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));
        }
        Assert.Equal(Path.Combine(_newDir, "workspace", "jobs", "s1"), rows[0]);
        Assert.Equal(Path.Combine(_root, "external", "jobs", "s2"), rows[1]);
        Assert.Equal(string.Empty, rows[2]);
    }

    [Fact]
    public async Task Agent_db_without_session_table_is_noop()
    {
        var db = Path.Combine(_oldDir, "agent.db");
        await using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "CREATE TABLE other (Id INTEGER);";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(0, await ConfigPathRewriter.RewriteAgentDbAsync(db, _map));
        Assert.Equal(0, await ConfigPathRewriter.RewriteAgentDbAsync(Path.Combine(_oldDir, "missing.db"), _map));
    }

    [Fact]
    public void Invalid_config_json_throws_migration_error()
    {
        var configPath = Path.Combine(_oldDir, "config.json");
        File.WriteAllText(configPath, "{ invalid");

        var ex = Assert.Throws<InvalidDataException>(() =>
            ConfigPathRewriter.RewriteConfigFile(configPath, _map));
        Assert.Contains("config.json", ex.Message);
    }

    private static string JsonEscape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
