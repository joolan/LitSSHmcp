using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

public class AuditChainTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), "litssh-audit-" + Guid.NewGuid().ToString("N") + ".db");

    private AuditLogService NewService(ISecurityOptionsProvider? security = null) => new(security, _dbPath);

    private static CommandAuditLog Command(string text, DateTime? at = null, string? userId = null) => new()
    {
        ServerId = "s1",
        ServerName = "server-1",
        Command = text,
        Status = CommandStatus.Executed,
        Timestamp = at ?? DateTime.UtcNow,
        UserId = userId
    };

    [Fact]
    public async Task Chain_verifies_after_writes()
    {
        var service = NewService();
        await service.InitializeAsync();

        await service.LogCommandAsync(Command("ls -la"));
        await service.LogSqlAsync(new SqlAuditLog
        {
            DataSourceId = "d1",
            DataSourceName = "订单库",
            Operation = SqlOperation.Query,
            Sql = "select 1",
            Status = CommandStatus.Executed,
            Timestamp = DateTime.UtcNow
        });

        var result = await service.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.Checked);
    }

    [Fact]
    public async Task Archive_prune_removes_old_history_and_keeps_chain_valid()
    {
        var security = new FakeSecurityOptions { Audit = new AuditConfig { RetentionDays = 1 } };
        var service = NewService(security);
        await service.InitializeAsync();
        await service.LogCommandAsync(Command("old", DateTime.UtcNow.AddDays(-10)));
        await service.LogCommandAsync(Command("new", DateTime.UtcNow));
        await service.InitializeAsync();   // 把超过 1 天的记录移入归档表

        var removed = await service.PruneHistoryAsync(DateTime.UtcNow.AddDays(-5));

        Assert.Equal(1, removed);
        var verify = await service.VerifyChainAsync();
        Assert.True(verify.Ok, verify.Message);
        var logs = await service.GetLogsAsync(includeHistory: true);
        Assert.Single(logs);
        Assert.Equal("new", logs[0].Command);
    }

    [Fact]
    public async Task Tamper_is_detected()
    {
        var service = NewService();
        await service.InitializeAsync();
        await service.LogCommandAsync(Command("echo a"));
        await service.LogCommandAsync(Command("echo b"));

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AuditLogs SET Command = 'tampered' WHERE Id = 1";
            await cmd.ExecuteNonQueryAsync();
        }

        var result = await service.VerifyChainAsync();
        Assert.False(result.Ok);
        Assert.NotNull(result.FirstBadSeq);
    }

    [Fact]
    public async Task Expired_records_are_archived_to_history_and_chain_stays_valid()
    {
        var security = new FakeSecurityOptions();
        security.Audit.RetentionDays = 1;

        var writer = NewService(security);
        await writer.InitializeAsync();
        await writer.LogCommandAsync(Command("old", DateTime.UtcNow.AddDays(-2)));
        await writer.LogCommandAsync(Command("new", DateTime.UtcNow));

        // 新实例初始化时触发归档（把超期记录移动到历史表）
        var reader = NewService(security);
        await reader.InitializeAsync();

        var live = await reader.GetLogsAsync(null, 100, null, includeHistory: false);
        var all = await reader.GetLogsAsync(null, 100, null, includeHistory: true);

        Assert.Single(live);
        Assert.Equal(2, all.Length);

        var result = await reader.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.Checked);
    }

    [Fact]
    public async Task Category_and_decision_round_trip_and_filter()
    {
        var service = NewService();
        await service.InitializeAsync();

        await service.LogCommandAsync(new CommandAuditLog
        {
            ServerId = "s1",
            ServerName = "server-1",
            Command = "rm -rf x",
            Status = CommandStatus.Approved,
            Category = AuditCategory.Gate,
            Decision = "auto-approve"
        });
        await service.LogCommandAsync(new CommandAuditLog
        {
            ServerId = "s1",
            ServerName = "server-1",
            Command = "df -h",
            Status = CommandStatus.Executed,
            Category = AuditCategory.Exec
        });

        var gates = await service.GetLogsAsync(category: AuditCategory.Gate);
        Assert.Single(gates);
        Assert.Equal(AuditCategory.Gate, gates[0].Category);
        Assert.Equal("auto-approve", gates[0].Decision);

        var execs = await service.GetLogsAsync(category: AuditCategory.Exec);
        Assert.Single(execs);
        Assert.Equal(AuditCategory.Exec, execs[0].Category);

        // 分类/决策纳入哈希链，写入后链仍应完整
        var result = await service.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public async Task UserId_defaults_to_local_and_context_overrides()
    {
        var service = NewService();
        await service.InitializeAsync();

        // 未注入上下文 = 桌面未登录会话，归因 local（评估报告 D1）
        await service.LogCommandAsync(Command("whoami"));
        // 宿主注入的当前用户（Web 登录会话）
        AuditContext.CurrentUserId = "web-user-7";
        try
        {
            await service.LogCommandAsync(Command("df -h"));
        }
        finally
        {
            AuditContext.CurrentUserId = null;
        }
        // 显式指定优先于上下文
        await service.LogCommandAsync(Command("uname -a", userId: "explicit-user"));

        var logs = await service.GetLogsAsync(null, 10);
        Assert.Equal(3, logs.Length);
        var byCommand = logs.ToDictionary(l => l.Command, l => l.UserId);
        Assert.Equal("local", byCommand["whoami"]);
        Assert.Equal("web-user-7", byCommand["df -h"]);
        Assert.Equal("explicit-user", byCommand["uname -a"]);

        var result = await service.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public async Task UserId_is_in_chain_payload_tamper_is_detected()
    {
        var service = NewService();
        await service.InitializeAsync();
        AuditContext.CurrentUserId = "web-user-9";
        try
        {
            await service.LogCommandAsync(Command("id"));
        }
        finally
        {
            AuditContext.CurrentUserId = null;
        }

        var before = await service.VerifyChainAsync();
        Assert.True(before.Ok, before.Message);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AuditLogs SET UserId = 'someone-else' WHERE Id = 1";
            await cmd.ExecuteNonQueryAsync();
        }

        var after = await service.VerifyChainAsync();
        Assert.False(after.Ok, "篡改 UserId 应被哈希链检出");
        Assert.NotNull(after.FirstBadSeq);
    }

    [Fact]
    public async Task Sql_UserId_round_trips_into_chain()
    {
        var service = NewService();
        await service.InitializeAsync();

        await service.LogSqlAsync(new SqlAuditLog
        {
            DataSourceId = "d1",
            DataSourceName = "订单库",
            Operation = SqlOperation.Query,
            Sql = "select 1",
            Status = CommandStatus.Executed,
            UserId = "web-user-3"
        });

        var sqls = await service.GetSqlLogsAsync(null, 10);
        Assert.Single(sqls);
        Assert.Equal("web-user-3", sqls[0].UserId);

        var result = await service.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public async Task Write_without_explicit_initialize_uses_hmac_and_verifies()
    {
        // 模拟 AppLockWindow：new AuditLogService() 后直接写，不 await InitializeAsync。
        var writer = NewService();
        await writer.LogCommandAsync(Command("app_lock_set"));

        Assert.Equal("hmac-sha256", await ReadAlgorithmAsync(1));

        var verifier = NewService();
        var result = await verifier.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.Checked);
        Assert.Equal(0, result.WeakUnkeyed);
    }

    [Fact]
    public async Task Legacy_unkeyed_chain_is_warned_not_reported_as_tampered()
    {
        var writer = NewService();
        await writer.InitializeAsync();
        NullSigningKey(writer);
        await writer.LogCommandAsync(Command("app_lock_set"));

        // 模拟 v6 旧库：链里没有 Algorithm 列值，格式版本仍为 6。
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AuditChain SET Algorithm = NULL; PRAGMA user_version = 6;";
            await cmd.ExecuteNonQueryAsync();
        }

        var verifier = NewService();
        await verifier.InitializeAsync();
        Assert.Equal("sha256", await ReadAlgorithmAsync(1));

        var result = await verifier.VerifyChainAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.WeakUnkeyed);
        Assert.Contains("强度降级", result.Message);

        // 即使是无密钥历史记录，内容被改也必须能检出。
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AuditLogs SET Command = 'tampered' WHERE Id = 1";
            await cmd.ExecuteNonQueryAsync();
        }

        var tampered = await verifier.VerifyChainAsync();
        Assert.False(tampered.Ok);
        Assert.NotNull(tampered.FirstBadSeq);
    }

    [Fact]
    public async Task Missing_key_is_reported_as_unverifiable_not_tampered()
    {
        var writer = NewService();
        await writer.InitializeAsync();
        await writer.LogCommandAsync(Command("df -h"));

        var verifier = NewService();
        await verifier.InitializeAsync();
        NullSigningKey(verifier);

        var result = await verifier.VerifyChainAsync();
        Assert.False(result.Ok);
        Assert.True(result.MissingKey);
        Assert.Contains("缺少签名密钥", result.Message);
        Assert.Contains("无法校验", result.Message);
    }

    [Fact]
    public async Task Lost_key_file_is_not_silently_rotated()
    {
        var writer = NewService();
        await writer.InitializeAsync();
        await writer.LogCommandAsync(Command("df -h"));

        File.Delete(_dbPath + ".key");

        var verifier = NewService();
        await verifier.InitializeAsync();

        Assert.False(File.Exists(_dbPath + ".key"), "丢失密钥后不应静默生成新密钥");
        var result = await verifier.VerifyChainAsync();
        Assert.False(result.Ok);
        Assert.True(result.MissingKey);
        Assert.Contains("无法校验", result.Message);
    }

    [Fact]
    public async Task Old_client_legacy_payload_is_warned_not_reported_as_tamper()
    {
        // 模拟：App 已升级，第三方 AI 客户端仍调用旧版 MCP（旧版 payload 只有前 14 个字段、不哈希 UserId）。
        var service = NewService();
        await service.InitializeAsync();
        await service.LogCommandAsync(Command("new-1"));
        await service.LogCommandAsync(Command("new-2"));

        var oldRowId = await InsertLegacyRowAsync(hashWithHmac: true);
        Assert.Equal(3, oldRowId);

        // 旧库 v6（链无 Algorithm 值）→ 新版本初始化回填算法时应能识别旧格式的 HMAC 记录。
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 6;";
            await cmd.ExecuteNonQueryAsync();
        }

        var verifier = NewService();
        await verifier.InitializeAsync();
        Assert.Equal("hmac-sha256", await ReadAlgorithmAsync(3));

        var ok = await verifier.VerifyChainAsync();
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal(3, ok.Checked);
        Assert.Equal(1, ok.LegacyFormatRows);
        Assert.Equal(3, ok.LegacyFormatFirstSeq);
        Assert.Equal(3, ok.LegacyFormatLastSeq);
        Assert.Equal(0, ok.WeakUnkeyed);
        Assert.Contains("旧版客户端", ok.Message);
        Assert.Contains("不再增加", ok.Message);
        Assert.DoesNotContain("即可消除", ok.Message);

        // 旧格式记录内容被改仍必须检出，不能因兼容旧格式而放过。
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AuditLogs SET Command = 'tampered' WHERE Id = 3;";
            await cmd.ExecuteNonQueryAsync();
        }

        var tampered = await verifier.VerifyChainAsync();
        Assert.False(tampered.Ok);
        Assert.Equal(3, tampered.FirstBadSeq);

        // 还原命令、改为篡改旧格式当时未覆盖的尾部列（UserId）：不允许借“旧格式兼容”绕过。
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AuditLogs SET Command = 'old-mcp-command', UserId = 'forged' WHERE Id = 3;";
            await cmd.ExecuteNonQueryAsync();
        }

        var forged = await verifier.VerifyChainAsync();
        Assert.False(forged.Ok);
        Assert.Equal(3, forged.FirstBadSeq);
    }

    [Fact]
    public async Task Old_client_legacy_unkeyed_payload_is_warned_weak_not_tamper()
    {
        var service = NewService();
        await service.InitializeAsync();
        await service.LogCommandAsync(Command("new-1"));

        // 旧版未加载密钥的实例写入：旧 payload 前缀 + 无密钥 SHA-256 + Algorithm 为空。
        await InsertLegacyRowAsync(hashWithHmac: false);

        var verifier = NewService();
        var verify = await verifier.VerifyChainAsync();
        Assert.True(verify.Ok, verify.Message);
        Assert.Equal(2, verify.Checked);
        Assert.Equal(1, verify.LegacyFormatRows);
        Assert.Equal(1, verify.WeakUnkeyed);
        Assert.Equal(2, verify.LegacyFormatFirstSeq);
        Assert.Equal(2, verify.LegacyFormatLastSeq);
    }

    /// <summary>模拟旧版客户端（v5 及更早）写入一条旧 payload 格式（前 14 字段，不含 UserId）的审计记录与链环。</summary>
    private async Task<long> InsertLegacyRowAsync(bool hashWithHmac)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();

        string prev;
        await using (var readPrev = conn.CreateCommand())
        {
            readPrev.CommandText = "SELECT RecordHash FROM AuditChain ORDER BY Seq DESC LIMIT 1";
            prev = (await readPrev.ExecuteScalarAsync()) as string ?? new string('0', 64);
        }

        var timestamp = DateTime.UtcNow.ToString("O");
        await using var insert = conn.CreateCommand();
        insert.CommandText = @"
INSERT INTO AuditLogs (ServerId, ServerName, Command, Result, Status, Timestamp, ExitCode, IsFileTransfer, FilePath, FileSize, SessionId, Tool, Category, Decision)
VALUES ('s1', 'server-old', 'old-mcp-command', NULL, 'Executed', @ts, NULL, 0, NULL, NULL, 'sess-old', 'ssh_execute_command', 'Exec', NULL);
SELECT last_insert_rowid();";
        insert.Parameters.AddWithValue("@ts", timestamp);
        var id = (long)(await insert.ExecuteScalarAsync())!;

        // 按旧版 payload 字段集从库里读回复算哈希，等价于旧客户端当时写入的 RecordHash。
        var fields = new List<string?>();
        await using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT ServerId, ServerName, Command, Result, Status, Timestamp, ExitCode, IsFileTransfer, FilePath, FileSize, SessionId, Tool, Category, Decision FROM AuditLogs WHERE Id = @Id";
            read.Parameters.AddWithValue("@Id", id);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (var i = 0; i < 14; i++)
                fields.Add(reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture));
        }

        var payload = BuildLegacyPayload(fields);
        var data = Encoding.UTF8.GetBytes($"cmd|{id}|{payload}|{prev}");
        string hash;
        if (hashWithHmac)
        {
            var protectedKey = await File.ReadAllTextAsync(_dbPath + ".key");
            var key = Convert.FromBase64String(new DpapiSecretProtector().Unprotect(protectedKey)!);
            using var hmac = new HMACSHA256(key);
            hash = Convert.ToHexString(hmac.ComputeHash(data));
        }
        else
        {
            hash = Convert.ToHexString(SHA256.HashData(data));
        }

        await using var chain = conn.CreateCommand();
        chain.CommandText = "INSERT INTO AuditChain (Kind, RowId, RecordHash, PrevHash, CreatedAt) VALUES ('cmd', @Id, @Hash, @Prev, @Now)";
        chain.Parameters.AddWithValue("@Id", id);
        chain.Parameters.AddWithValue("@Hash", hash);
        chain.Parameters.AddWithValue("@Prev", prev);
        chain.Parameters.AddWithValue("@Now", DateTime.UtcNow.ToString("O"));
        await chain.ExecuteNonQueryAsync();
        return id;
    }

    private static string BuildLegacyPayload(IReadOnlyList<string?> fields)
    {
        var sb = new StringBuilder();
        foreach (var field in fields)
        {
            var text = field ?? string.Empty;
            sb.Append(text.Length).Append(':').Append(text).Append('|');
        }
        return sb.ToString();
    }

    private static void NullSigningKey(AuditLogService service)
    {
        var field = typeof(AuditLogService).GetField("_signingKey",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(service, null);
    }

    private async Task<string?> ReadAlgorithmAsync(long seq)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Algorithm FROM AuditChain WHERE Seq = @Seq";
        cmd.Parameters.AddWithValue("@Seq", seq);
        return await cmd.ExecuteScalarAsync() as string;
    }

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        try { File.Delete(_dbPath + ".key"); } catch { /* ignore */ }
        try { File.Delete(_dbPath + "-wal"); } catch { /* ignore */ }
        try { File.Delete(_dbPath + "-shm"); } catch { /* ignore */ }
    }
}
