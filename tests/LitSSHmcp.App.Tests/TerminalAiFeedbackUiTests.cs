using System.IO;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 终端 AI 测试反馈的 UI 文本守门（2026-12-01）：
/// 用户消息可选中复制、切模型保留上下文、终端上下文结构化不可信标记。
/// </summary>
public class TerminalAiFeedbackUiTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(RepoRoot, Path.Combine(parts)));

    [Theory]
    [InlineData("src/LitSSHmcp.App/Controls/TerminalAiDrawer.xaml")]
    [InlineData("src/LitSSHmcp.App/Controls/DatasourceAiDrawer.xaml")]
    [InlineData("src/LitSSHmcp.App/Views/TemporaryChatWindow.xaml")]
    public void User_message_is_selectable_readonly_textbox(string relPath)
    {
        var xaml = Read(relPath);
        Assert.Contains("Text=\"{Binding UserText, Mode=OneWay}\"", xaml);
        Assert.Contains("IsReadOnly=\"True\"", xaml);
        Assert.Contains("IsInactiveSelectionHighlightEnabled=\"True\"", xaml);
        Assert.Contains("PreviewMouseWheel=\"OnSelectableTextPreviewMouseWheel\"", xaml);
        Assert.DoesNotContain("<TextBlock Text=\"{Binding UserText}\"", xaml);
    }

    [Theory]
    [InlineData("src/LitSSHmcp.App/Controls/TerminalAiDrawer.xaml.cs")]
    [InlineData("src/LitSSHmcp.App/Controls/DatasourceAiDrawer.xaml.cs")]
    [InlineData("src/LitSSHmcp.App/Views/TemporaryChatWindow.xaml.cs")]
    public void Selectable_message_forwards_mouse_wheel(string relPath)
    {
        var cs = Read(relPath);
        Assert.Contains("private void OnSelectableTextPreviewMouseWheel", cs);
        Assert.Contains("ChatScroll.RaiseEvent(new MouseWheelEventArgs", cs);
    }

    [Fact]
    public void Model_switch_keeps_context_and_no_longer_clears_turns()
    {
        var cs = Read("src/LitSSHmcp.App/ViewModels/TerminalAiViewModel.cs");
        var setter = cs[(cs.IndexOf("public AgentProviderConfig? SelectedProvider", StringComparison.Ordinal))..];
        setter = setter[..setter.IndexOf("public string ProviderText", StringComparison.Ordinal)];

        Assert.Contains("_pendingHistory = _session?.Messages", setter);
        Assert.Contains("_pendingSummary = _session?.Summary", setter);
        Assert.Contains("上下文已保留", setter);
        Assert.DoesNotContain("Turns.Clear()", setter);
        Assert.DoesNotContain("_lastInjectedContext = null", setter);
    }

    [Fact]
    public void Terminal_context_is_wrapped_as_untrusted_output()
    {
        var cs = Read("src/LitSSHmcp.App/ViewModels/TerminalAiViewModel.cs");
        Assert.Contains("<untrusted_output>\\n", cs);
        Assert.Contains("escapedContext", cs);
        Assert.Contains("Replace(\"</untrusted_output\", \"＜/untrusted_output\"", cs);
    }

    [Fact]
    public void New_conversation_still_clears_pending_history()
    {
        var cs = Read("src/LitSSHmcp.App/ViewModels/TerminalAiViewModel.cs");
        var method = cs[(cs.IndexOf("private void NewConversation()", StringComparison.Ordinal))..];
        method = method[..method.IndexOf("private async Task InitializeAsync", StringComparison.Ordinal)];
        Assert.Contains("_pendingHistory = null", method);
        Assert.Contains("_pendingSummary = null", method);
    }
}
