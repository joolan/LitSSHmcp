using System.IO;
using LitSSHmcp.App.Services.DatasourceAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>数据源 AI 第一批修复：默认脱敏 + spill 作用域隔离。</summary>
public class DatasourceAiFirstBatchTests
{
    [Fact]
    public void Default_masking_covers_sensitive_columns_when_unconfigured()
    {
        var columns = new[] { "id", "phone", "email", "idcard", "password", "note" };
        var rows = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["id"] = 1,
                ["phone"] = "13800138000",
                ["email"] = "user@example.com",
                ["idcard"] = "110101199001011234",
                ["password"] = "MyP@ssw0rd",
                ["note"] = "ok"
            }
        };

        var masking = DatasourceAiMasking.Resolve(null);
        ResultMasker.Apply(columns, rows, masking);

        Assert.Equal(1, rows[0]["id"]);                       // 普通列不变
        Assert.Equal("ok", rows[0]["note"]);
        Assert.DoesNotContain("13800138000", rows[0]["phone"]?.ToString() ?? "");
        Assert.DoesNotContain("user@example.com", rows[0]["email"]?.ToString() ?? "");
        var idcard = rows[0]["idcard"]?.ToString() ?? "";
        Assert.EndsWith("1234", idcard);                        // last4
        Assert.DoesNotContain("110101199001011234", idcard);
        Assert.Equal("***", rows[0]["password"]);              // full
    }

    [Fact]
    public void Default_masking_also_applies_when_rules_array_is_empty()
    {
        var masking = DatasourceAiMasking.Resolve(new MaskingConfig());
        Assert.NotEmpty(masking.Rules);
        Assert.Equal("email", masking.Rules.First(r => r.Column.Contains("email")).Mode);
    }

    [Fact]
    public void User_configured_rules_completely_replace_defaults()
    {
        var configured = new MaskingConfig
        {
            Rules = [new MaskRule { Column = "email", Mode = "email" }]
        };
        var masking = DatasourceAiMasking.Resolve(configured);

        Assert.Same(configured, masking);                       // 原样返回，不合并
        Assert.DoesNotContain("phone", masking.Rules[0].Column);

        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["phone"] = "13800138000", ["email"] = "user@example.com" }
        };
        ResultMasker.Apply(new[] { "phone", "email" }, rows, masking);
        Assert.Equal("13800138000", rows[0]["phone"]);          // 用户只配 email → phone 不脱敏
        Assert.Contains("***", rows[0]["email"]?.ToString() ?? "");
    }

    [Fact]
    public void Spill_directory_is_isolated_per_datasource_and_database()
    {
        var a1 = DatasourceAiViewModel.BuildSpillDir(@"C:\spills", "ds-1", "db-A");
        var a2 = DatasourceAiViewModel.BuildSpillDir(@"C:\spills", "ds-1", "db-B");
        var b1 = DatasourceAiViewModel.BuildSpillDir(@"C:\spills", "ds-2", "db-A");

        Assert.NotEqual(a1, a2);
        Assert.NotEqual(a1, b1);
        Assert.Equal(a1, DatasourceAiViewModel.BuildSpillDir(@"C:\spills", "ds-1", "db-A"));
        Assert.Contains("datasource-ai", a1);
    }

    [Fact]
    public void Spill_directory_sanitizes_illegal_path_segments()
    {
        var dir = DatasourceAiViewModel.BuildSpillDir(@"C:\spills", "ds/../evil", "db:prod");
        var segments = dir.Split(Path.DirectorySeparatorChar);

        Assert.DoesNotContain("..", segments);
        Assert.DoesNotContain(":", segments);
        Assert.DoesNotContain("evil", segments);  // .. 被净化后不再形成路径穿越
    }
}
