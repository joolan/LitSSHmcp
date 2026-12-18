using System.IO;
using System.Reflection;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 目录设置只读展示守门：统一数据目录后 5 个覆盖字段（skills/workspace/spill/workLog.dir/web.jobsRoot）
/// 不再允许在设置页手工修改；界面应只读绑定实际生效路径，保存时也不能把展示路径写回 config.json。
/// </summary>
public class DirectorySettingsReadOnlyTests
{
    private static string ReadSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), Path.Combine(parts)));

    [Fact]
    public void Agent_settings_directory_fields_are_read_only_one_way_displays()
    {
        var xaml = ReadSource("src", "LitSSHmcp.App", "Views", "AgentSettingsWindow.xaml");

        Assert.Contains("Binding SkillsDir, Mode=OneWay", xaml);
        Assert.Contains("Binding WorkspaceDir, Mode=OneWay", xaml);
        Assert.Contains("Binding SpillDir, Mode=OneWay", xaml);
        Assert.Contains("Binding WorkLogDir, Mode=OneWay", xaml);
        Assert.DoesNotContain("Binding SkillsDir, UpdateSourceTrigger", xaml);
        Assert.DoesNotContain("Binding WorkspaceDir, UpdateSourceTrigger", xaml);
        Assert.DoesNotContain("Binding SpillDir, UpdateSourceTrigger", xaml);
        Assert.DoesNotContain("Binding WorkLogDir, UpdateSourceTrigger", xaml);
        Assert.Contains("只读", xaml);
    }

    [Fact]
    public void Settings_save_does_not_write_back_read_only_directory_override_fields()
    {
        var agentVm = ReadSource("src", "LitSSHmcp.App", "ViewModels", "AgentSettingsViewModel.cs");
        Assert.DoesNotContain("config.Agent.SkillsDir =", agentVm);
        Assert.DoesNotContain("config.Agent.WorkspaceDir =", agentVm);
        Assert.DoesNotContain("config.Agent.SpillDir =", agentVm);
        Assert.DoesNotContain("config.Agent.WorkLog.Dir =", agentVm);
        Assert.Contains("ConfigPaths.EffectiveSkillsDir(", agentVm);
        Assert.Contains("ConfigPaths.EffectiveWorkspaceDir(", agentVm);
        Assert.Contains("ConfigPaths.EffectiveSpillsDir(", agentVm);
        Assert.Contains("ConfigPaths.EffectiveWorkLogDir(", agentVm);

        var securityVm = ReadSource("src", "LitSSHmcp.App", "ViewModels", "SecuritySettingsViewModel.cs");
        Assert.DoesNotContain("config.Web.JobsRoot =", securityVm);
        Assert.Contains("ConfigPaths.EffectiveJobsDir(", securityVm);

        var securityCodeBehind = ReadSource("src", "LitSSHmcp.App", "Views", "SecuritySettingsView.xaml.cs");
        Assert.DoesNotContain("OnResetWebJobsRoot", securityCodeBehind);
    }

    private static string FindRepoRoot()
    {
        var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        while (dir is not null && !File.Exists(Path.Combine(dir, "LitSSHmcp.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未找到仓库根（LitSSHmcp.slnx）");
    }
}
