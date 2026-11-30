using LitSSHmcp.Core.Models;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// 生效配置构建：SQL 用选中库，Redis 用选中 DB，SQLite 透传本机文件路径。
/// <paramref name="forceReadOnly"/> 默认真——读路径与 AI 会话由此拿到引擎级只读意图
/// （SQLite provider 据此选 <c>Mode=ReadOnly</c>）；仅工作台显式写入模式传 false。
/// 从 <see cref="DbWorkbenchViewModel"/> 拆出以守住其结构行数预算。
/// </summary>
internal static class DatasourceEffective
{
    internal static DataSourceConfig Build(DataSourceConfig ds, string? database, bool forceReadOnly = true)
    {
        var sameDatabase = string.IsNullOrWhiteSpace(database) ||
                           string.Equals(ds.DefaultDatabase, database, StringComparison.Ordinal);
        if (sameDatabase && !forceReadOnly && !ds.ForceReadOnly)
            return ds;

        return new DataSourceConfig
        {
            Id = ds.Id,
            Name = ds.Name,
            Type = ds.Type,
            Host = ds.Host,
            Port = ds.Port,
            Username = ds.Username,
            Password = ds.Password,
            DefaultDatabase = sameDatabase ? ds.DefaultDatabase : database,
            FilePath = ds.FilePath,
            SqliteLocation = ds.SqliteLocation,
            RemoteServerId = ds.RemoteServerId,
            RemotePath = ds.RemotePath,
            RemoteSqlite3Path = ds.RemoteSqlite3Path,
            InstanceName = ds.InstanceName,
            AccessMode = ds.AccessMode,
            TunnelServerId = ds.TunnelServerId,
            Description = ds.Description,
            MaxRows = ds.MaxRows,
            TimeoutSeconds = ds.TimeoutSeconds,
            ReadOnly = ds.ReadOnly,
            ForceReadOnly = forceReadOnly || ds.ForceReadOnly,
            WriteApproval = ds.WriteApproval,
            UsePooling = ds.UsePooling,
            SslMode = ds.SslMode,
            AllowPublicKeyRetrieval = ds.AllowPublicKeyRetrieval,
            SslCaFile = ds.SslCaFile
        };
    }
}
