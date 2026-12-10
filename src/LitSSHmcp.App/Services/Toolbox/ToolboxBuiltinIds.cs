namespace LitSSHmcp.App.Services.Toolbox;

/// <summary>
/// 内置工具 ID 集中定义：注册（ToolboxService）与窗口分发（ToolboxBuiltinWindowLauncher）共用，
/// 避免新增工具时只注册了条目、却忘了接打开分支（表现为快速启动点击无反应）。
/// </summary>
public static class ToolboxBuiltinIds
{
    public const string Hosts = "hosts";
    public const string Password = "password";
    public const string Vault = "vault";
    public const string PasswordVault = "password-vault";
    public const string Certificate = "certificate";
    public const string TextCodec = "text-codec";
    public const string SshKey = "ssh-key";
    public const string LocalPort = "local-port";
    public const string WakeOnLan = "wake-on-lan";
    public const string HttpProxy = "http-proxy";
    public const string EnvironmentVariables = "environment-variables";
    public const string DnsServer = "dns-server";
    public const string FileServer = "file-server";

    public static readonly string[] All =
    {
        Hosts,
        Password,
        Vault,
        PasswordVault,
        Certificate,
        TextCodec,
        SshKey,
        LocalPort,
        WakeOnLan,
        HttpProxy,
        EnvironmentVariables,
        DnsServer,
        FileServer
    };
}
