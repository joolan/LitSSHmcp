using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>第 0 批闸门底座：规则合并、dollar-quote 误报、退役 use、新库方言规则。</summary>
public class SqlFilterHardeningTests
{
    private static SqlFilterService Create() => new(new FakeSecurityOptions());

    // ---------- 1. 规则合并 ----------

    [Fact]
    public void Merge_null_config_returns_defaults()
    {
        var merged = SqlFilterConfig.MergeWithDefaults(null);

        Assert.Contains("select", merged.ReadOnlyStatements);
        Assert.Contains(@"\bdrop\s+(database|table|user|index)\b", merged.BlockedPatterns);
        Assert.Contains(@"\binsert\b", merged.SensitivePatterns);
    }

    [Fact]
    public void Merge_keeps_user_rules_and_adds_new_builtin_rules()
    {
        var oldConfig = new SqlFilterConfig
        {
            // 模拟老用户保存过的配置：只有旧规则，没有本次新增的 SQLite/SQL Server 规则
            BlockedPatterns = [@"\bcustom_danger\b"],
            SensitivePatterns = [@"\bcustom_sensitive\b"],
            ReadOnlyStatements = ["select", "show"]
        };

        var merged = SqlFilterConfig.MergeWithDefaults(oldConfig);

        Assert.Contains(@"\bcustom_danger\b", merged.BlockedPatterns);
        Assert.Contains(@"\bcustom_sensitive\b", merged.SensitivePatterns);
        Assert.Contains(@"\bload_extension\s*\(", merged.BlockedPatterns);
        Assert.Contains(@"^\s*exec(ute)?\s+(xp_|sp_executesql\b|sp_oacreate\b|sp_oamethod\b|sp_addlinkedserver\b|sp_addlinkedsrvlogin\b)", merged.BlockedPatterns);
        Assert.Contains("select", merged.ReadOnlyStatements);
    }

    [Fact]
    public void Merge_is_case_insensitive_dedup_and_idempotent()
    {
        var configured = new SqlFilterConfig
        {
            ReadOnlyStatements = ["SELECT", "custom"],
            BlockedPatterns = [@"\bDROP\s+TABLE\b", @"\bcustom_rule\b", @"\bCUSTOM_RULE\b"]
        };

        var once = SqlFilterConfig.MergeWithDefaults(configured);
        var twice = SqlFilterConfig.MergeWithDefaults(once);

        Assert.Equal(1, once.ReadOnlyStatements.Count(s => string.Equals(s, "select", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, once.BlockedPatterns.Count(s => string.Equals(s, @"\bcustom_rule\b", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(once.BlockedPatterns, twice.BlockedPatterns);
        Assert.Equal(once.SensitivePatterns, twice.SensitivePatterns);
        Assert.Equal(once.ReadOnlyStatements, twice.ReadOnlyStatements);
    }

    [Fact]
    public void Merge_empty_arrays_keep_defaults()
    {
        var merged = SqlFilterConfig.MergeWithDefaults(new SqlFilterConfig
        {
            BlockedPatterns = [],
            SensitivePatterns = [],
            ReadOnlyStatements = []
        });

        Assert.Contains(@"\bdrop\s+(database|table|user|index)\b", merged.BlockedPatterns);
        Assert.Contains(@"\binsert\b", merged.SensitivePatterns);
        Assert.Contains("select", merged.ReadOnlyStatements);
    }

    [Fact]
    public void Merge_drops_retired_use_keyword()
    {
        var merged = SqlFilterConfig.MergeWithDefaults(new SqlFilterConfig
        {
            ReadOnlyStatements = ["use", "select", "USE"]
        });

        Assert.DoesNotContain(merged.ReadOnlyStatements, s => string.Equals(s, "use", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(SqlFilterResult.Blocked, new SqlFilterService(new StubOptions(merged)).CheckReadOnly("USE db"));
    }

    [Fact]
    public void Provider_merges_legacy_saved_config()
    {
        var dir = Path.Combine(Path.GetTempPath(), "litssh-sqlfilter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path,
            """{"security":{"sqlFilter":{"blockedPatterns":["\\bcustom_danger\\b"],"sensitivePatterns":[],"readOnlyStatements":["select","show","use"]}}}""");

        var provider = new SecurityOptionsProvider(path);

        Assert.True(provider.SqlFilter.IsBlocked("SELECT custom_danger"));
        Assert.True(provider.SqlFilter.IsBlocked("SELECT load_extension('x')"));
        Assert.Equal(SqlFilterResult.Blocked, new SqlFilterService(provider).CheckReadOnly("USE db"));
    }

    // ---------- 2. dollar-quote 误报 / 字面量分号 ----------

    [Theory]
    [InlineData("SELECT $$sleep(1)$$")]
    [InlineData("SELECT $tag$benchmark(1,2)$tag$")]
    public void Dollar_quoted_text_does_not_trigger_expensive_warning(string sql)
    {
        Assert.False(SqlFilterConfig.IsExpensive(sql));
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly(sql));
    }

    [Fact]
    public void Dollar_quoted_delete_text_is_not_sensitive()
    {
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly("SELECT $$DELETE FROM users$$"));
    }

    [Fact]
    public void Semicolon_inside_string_literal_is_not_multi_statement()
    {
        Assert.False(SqlFilterConfig.IsMultiStatement("SELECT 'a;b'"));
        Assert.False(SqlFilterConfig.IsMultiStatement("SELECT $$a;b$$"));
        Assert.True(SqlFilterConfig.IsMultiStatement("SELECT 1; DROP TABLE users"));
    }

    [Fact]
    public void Go_batch_separator_counts_as_multi_statement()
    {
        Assert.True(SqlFilterConfig.IsMultiStatement("SELECT 1\nGO\nSELECT 2"));
        Assert.False(SqlFilterConfig.IsMultiStatement("SELECT 1 AS go"));
        Assert.False(SqlFilterConfig.IsMultiStatement("SELECT [a;b]"));
    }

    [Fact]
    public void Real_pg_dollar_quoted_block_still_blocked_by_first_keyword()
    {
        // DO $$...$$ 的首关键字 do 本身就是 Blocked；清洗不能把这条放过去。
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite("DO $$ BEGIN PERFORM 1; END $$"));
    }

    // ---------- 3. SQLite 规则 ----------

    [Theory]
    [InlineData("SELECT load_extension('evil.dll')")]
    [InlineData("SELECT * FROM x UNION SELECT load_extension('evil.dll')")]
    public void Sqlite_load_extension_is_blocked(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckReadOnly(sql));
    }

    [Theory]
    [InlineData("ATTACH DATABASE 'C:\\secret.db' AS s")]
    [InlineData("DETACH DATABASE s")]
    public void Sqlite_attach_and_detach_are_blocked(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
    }

    [Theory]
    [InlineData("PRAGMA writable_schema=ON")]
    [InlineData("PRAGMA journal_mode=DELETE")]
    [InlineData("PRAGMA foreign_keys=OFF")]
    [InlineData("UPDATE sqlite_master SET sql='x'")]
    public void Sqlite_write_pragmas_and_system_table_writes_are_blocked(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
        // AI 的 datasource_query 走只读通道，也必须拦住（pragma 已在只读首关键字白名单里）。
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckReadOnly(sql));
    }

    [Fact]
    public void Sqlite_readonly_pragma_is_allowed()
    {
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly("PRAGMA table_info(users)"));
    }

    [Theory]
    [InlineData("SELECT randomblob(1000000000)")]
    [InlineData("SELECT zeroblob(1000000000)")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT x FROM c")]
    public void Sqlite_resource_exhaustion_is_flagged(string sql)
    {
        Assert.True(SqlFilterConfig.IsExpensive(sql));
    }

    // ---------- 4. SQL Server 规则 ----------

    [Theory]
    [InlineData("EXEC xp_cmdshell 'whoami'")]
    [InlineData("EXECUTE sp_executesql N'SELECT 1'")]
    [InlineData("EXEC sp_OACreate 'WScript.Shell', @o OUT")]
    [InlineData("EXEC sp_addlinkedserver @server='srv'")]
    public void Sqlserver_dangerous_exec_is_blocked(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
    }

    [Theory]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=x')..t.dbo.u")]
    [InlineData("SELECT * FROM OPENQUERY(linked, 'SELECT 1')")]
    public void Sqlserver_external_data_sources_are_blocked(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckReadOnly(sql));
    }

    [Fact]
    public void Sqlserver_bulk_insert_is_blocked()
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite("BULK INSERT t FROM '\\\\share\\x.csv'"));
    }

    [Fact]
    public void Sqlserver_linked_server_exec_is_blocked()
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite("EXEC('SELECT 1') AT linked"));
    }

    [Fact]
    public void Sqlserver_waitfor_delay_is_blocked_in_both_channels()
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckReadOnly("WAITFOR DELAY '00:00:05'"));
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite("WAITFOR DELAY '00:00:05'"));
    }

    [Fact]
    public void Clean_sql_not_false_positive()
    {
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly("SELECT id, name FROM users WHERE id = 1"));
        Assert.Equal(SqlFilterResult.Sensitive, Create().CheckWrite("UPDATE users SET name='x' WHERE id=1"));
    }

    private sealed class StubOptions(SqlFilterConfig filter) : ISecurityOptionsProvider
    {
        public bool Enabled => true;
        public CommandFilterConfig CommandFilter { get; } = new();
        public SqlFilterConfig SqlFilter { get; } = filter;
        public ScriptRiskConfig ScriptRisk { get; } = new();
        public FileTransferConfig FileTransfer { get; } = new();
        public SshHostKeyConfig SshHostKey { get; } = new();
        public DiscoveryConfig Discovery { get; } = new();
        public LimitsConfig Limits { get; } = new();
        public AuditConfig Audit { get; } = new();
        public ApprovalConfig Approval { get; } = new();
        public ConnectionPoolConfig ConnectionPool { get; } = new();
        public void Invalidate() { }
    }
}
