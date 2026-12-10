using System.IO;
using LitSSHmcp.App.Controls;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端绝对行选区与「复制全部」守门。</summary>
public class TerminalCopyAllTests
{
    [Fact]
    public void Absolute_selection_range_is_independent_of_scroll_offset()
    {
        var model = new TerminalModel(6, 3);
        model.Feed("abc\r\ndef\r\nghi\r\njkl");

        var scrollback = model.ScrollbackCount;
        Assert.True(scrollback > 0);
        // 同一缓冲区范围：视图签名带 scrollOffset，绝对签名不带，结果必须一致。
        var viaView = TerminalView.ExtractText(model, 0, 0, 1, 5, scrollback, 6);
        var viaAbs = TerminalView.ExtractTextAbs(model, 0, 0, 1, 5, 6);

        Assert.Equal(viaView, viaAbs);
        Assert.Contains("abc", viaAbs);
        Assert.Contains("def", viaAbs);
    }

    [Fact]
    public void Legacy_view_signature_still_maps_to_absolute_lines()
    {
        var model = new TerminalModel(10, 3);
        model.Feed("line1\r\nline2");

        var legacy = TerminalView.ExtractText(model, 0, 0, 1, 4, 0, 10);
        var absolute = TerminalView.ExtractTextAbs(model, model.ScrollbackCount, 0, model.ScrollbackCount + 1, 4, 10);

        Assert.Equal(legacy, absolute);
        Assert.Equal("line1\nline2", legacy);
    }

    [Fact]
    public void Build_all_text_keeps_scrollback_and_screen_lines()
    {
        var model = new TerminalModel(8, 3);
        model.Feed("alpha\r\nbeta\r\ngamma");

        var text = TerminalView.BuildAllText(model, 8);

        Assert.Contains("alpha", text);
        Assert.Contains("beta", text);
        Assert.Contains("gamma", text);
        Assert.Contains("\n", text);
    }

    [Fact]
    public void Build_all_text_joins_soft_wrapped_rows()
    {
        var model = new TerminalModel(6, 3);
        model.Feed("abcdefghij\r\nK");

        var text = TerminalView.BuildAllText(model, 6);

        Assert.Contains("abcdefghij", text);
        Assert.DoesNotContain("abcdef\n", text);
    }

    [Fact]
    public void Terminal_view_uses_absolute_anchor_and_edge_auto_scroll()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(),
            "src", "LitSSHmcp.App", "Controls", "TerminalView.cs"));

        Assert.Contains("_selStartAbs", source);
        Assert.Contains("_autoScrollTimer", source);
        Assert.Contains("OnAutoScrollTick", source);
        Assert.Contains("public string GetAllText()", source);
        Assert.Contains("public void CopyAll()", source);
        Assert.DoesNotContain("_selStartRow", source);
        Assert.DoesNotContain("_selEndRow", source);
    }

    [Fact]
    public void Both_terminals_wire_copy_all_button()
    {
        var root = FindRepoRoot();
        var sshXaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Controls", "TerminalTabView.xaml"));
        var sshCode = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Controls", "TerminalTabView.xaml.cs"));
        var localXaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Controls", "LocalTerminalTabView.xaml"));
        var localCode = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Controls", "LocalTerminalTabView.xaml.cs"));

        Assert.Contains("Copy24", sshXaml);
        Assert.Equal(2, CountOccurrences(sshXaml, "Click=\"OnCopyAll\""));
        Assert.Contains("private void OnCopyAll", sshCode);
        Assert.Contains("Copy24", localXaml);
        Assert.Contains("Click=\"OnCopyAll\"", localXaml);
        Assert.Contains("private void OnCopyAll", localCode);
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "LitSSHmcp.App")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }
}
