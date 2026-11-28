using LitSSHmcp.Core.Models;

namespace LitSSHmcp.App.Services.DatasourceAi;

/// <summary>
/// 数据源 AI 的默认查询结果脱敏规则。
/// 用户未配置任何规则时启用，避免手机号/邮箱/证件号/凭据列原样进入模型上下文；
/// 用户显式配置过规则时完全尊重其配置（含只保留部分规则），不合并、不覆盖。
/// </summary>
internal static class DatasourceAiMasking
{
    public static MaskingConfig Resolve(MaskingConfig? configured)
        => configured is { Rules.Length: > 0 } ? configured : new MaskingConfig { Rules = Defaults() };

    internal static MaskRule[] Defaults() =>
    [
        new() { Column = @"phone|mobile|tel|cellphone", Mode = "phone" },
        new() { Column = @"email|mail", Mode = "email" },
        new() { Column = @"idcard|id_card|identity|ssn|passport", Mode = "last4" },
        new() { Column = @"password|passwd|pwd|token|secret|apikey|api_key", Mode = "full" }
    ];
}
