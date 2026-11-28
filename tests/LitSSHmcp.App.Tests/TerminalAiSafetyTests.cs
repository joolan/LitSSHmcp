using LitSSHmcp.App.Services.TerminalAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端 AI 第一批安全修复：提权旁路、回喂模型输出脱敏、job 状态提示词契约。</summary>
public class TerminalAiSafetyTests
{
    [Theory]
    [InlineData("sudo apt install -y nginx", true)]
    [InlineData("/usr/bin/sudo apt install -y nginx", true)]
    [InlineData("/bin/su -", true)]
    [InlineData("env -i sudo apt install nginx", true)]
    [InlineData("command sudo apt install nginx", true)]
    [InlineData("nohup sudo ./install.sh", true)]
    [InlineData("sh -c 'sudo systemctl restart nginx'", true)]
    [InlineData("uptime && df -h", false)]
    [InlineData("persudo check", false)]
    [InlineData("sudoers", false)]
    [InlineData("cat /etc/hosts", false)]
    public void MentionsSudo_covers_absolute_paths_and_wrappers(string command, bool expected)
        => Assert.Equal(expected, TerminalCommandSafety.MentionsSudo(command));

    [Fact]
    public void Redact_masks_known_server_credentials_and_common_secret_patterns()
    {
        var server = new SshServerConfig
        {
            Password = "server-secret-1234",
            SudoPassword = "sudo-secret-5678",
            KeyFilePassphrase = "key-secret-9012"
        };
        var output = "TOKEN=abc123def456\n" +
                     "password=hunter2\n" +
                     "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature\n" +
                     "server-secret-1234 sudo-secret-5678 key-secret-9012";

        var safe = TerminalCommandSafety.Redact(output, server);

        Assert.DoesNotContain("server-secret-1234", safe);
        Assert.DoesNotContain("sudo-secret-5678", safe);
        Assert.DoesNotContain("key-secret-9012", safe);
        Assert.DoesNotContain("hunter2", safe);
        Assert.DoesNotContain("abc123def456", safe);
        Assert.Contains("******", safe);
    }

    [Fact]
    public void Job_status_guidance_matches_actual_terminal_job_states()
    {
        var guidance = TerminalAiViewModel.JobStatusGuidance();

        Assert.DoesNotContain("STATUS:STOPPED", guidance, StringComparison.Ordinal);
        Assert.Contains("UNKNOWN", guidance, StringComparison.Ordinal);
        Assert.Contains("BUSY", guidance, StringComparison.Ordinal);
        Assert.Equal("UNKNOWN", TerminalJobTool.ReadState("STATUS:STOPPED"));
        Assert.Equal("COMPLETED", TerminalJobTool.ReadState("STATUS:COMPLETED\nLITSSH_JOB_DONE:0"));
    }
}
