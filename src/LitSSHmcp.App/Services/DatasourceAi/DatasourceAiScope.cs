using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;

namespace LitSSHmcp.App.Services.DatasourceAi;

/// <summary>数据源 AI 的硬作用域：一个会话只允许访问一个数据源与当前库。</summary>
public sealed record DatasourceAiScope(
    DataSourceConfig Datasource,
    string Database,
    string SessionKey,
    bool ReadOnly = true)
{
    public string Kind => Datasource.Type;
    public string DatasourceId => Datasource.Id;

    /// <summary>
    /// AI 会话的生效配置：<see cref="ReadOnly"/> 恒为真，因此强制把只读意图传到连接层
    /// （SQLite provider 据此选 <c>Mode=ReadOnly</c>，作为应用闸门之外的引擎级兜底）。
    /// 工作台是否勾选写入模式不影响此路径。
    /// </summary>
    public DataSourceConfig Effective =>
        DbWorkbenchViewModel.Effective(Datasource, Database, forceReadOnly: ReadOnly);
}
