namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>文件服务器配置文档：独立于 config.json，便于单独备份/恢复。</summary>
public sealed class FileServerDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public FileServerOptions Options { get; set; } = new();

    public void Normalize()
    {
        SchemaVersion = CurrentSchemaVersion;
        Options ??= new FileServerOptions();
        Options.Normalize();
    }
}
