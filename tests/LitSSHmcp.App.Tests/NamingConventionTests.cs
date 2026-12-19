using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 命名规范守门：对外展示文案必须统一为官方名 LitSSHmcp（见 docs/NAMING.md），
/// 禁止历史遗留的带空格写法与短名。技术标识（环境变量 / 配置键 / 路径 / 程序集名）豁免。
/// </summary>
public class NamingConventionTests
{
    private static readonly string[] TextExtensions = [".md", ".cs", ".xaml", ".json", ".ps1", ".html"];
    private static readonly string[] SkippedDirectories =
        ["bin", "obj", ".git", ".workbuddy", "artifacts", "release", "publish", "maybe-to", "maybe-todo"];

    // 规范文档自身是规则的载体（含禁用写法示例），守门测试本身含正则，均排除。
    private static readonly string[] ExcludedFiles =
    [
        Path.Combine("docs", "NAMING.md"),
        Path.Combine("tests", "LitSSHmcp.App.Tests", "NamingConventionTests.cs")
    ];

    private static readonly Regex[] Forbidden =
    [
        new(@"LitSSH\s+MCP", RegexOptions.Compiled),
        new(@"LitSSH\s+(?:桌面|运维|使用|提供|管理|宠物|助手|的服务器)", RegexOptions.Compiled),
        new(@"LitSSH\s+App\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"LITSSHMCP|Litsshmcp", RegexOptions.Compiled)
    ];

    [Fact]
    public void Display_text_uses_the_official_name()
    {
        var root = FindRepoRoot();
        var violations = new List<string>();

        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!TextExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                continue;
            var relative = Path.GetRelativePath(root, path);
            if (ExcludedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase))
                continue;
            if (relative.Split(Path.DirectorySeparatorChar).Any(p => SkippedDirectories.Contains(p, StringComparer.OrdinalIgnoreCase)))
                continue;

            var text = File.ReadAllText(path);
            // CHANGELOG 允许保留历史名「LitSSH MCP Manager」作为被替换的旧称。
            if (string.Equals(relative, Path.Combine("docs", "CHANGELOG.md"), StringComparison.OrdinalIgnoreCase))
                text = text.Replace("LitSSH MCP Manager", string.Empty);

            foreach (var pattern in Forbidden)
            {
                foreach (Match match in pattern.Matches(text))
                {
                    var line = text[..match.Index].Count(c => c == '\n') + 1;
                    violations.Add($"{relative}:{line} 命中禁用写法 \"{match.Value}\"");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "命名不符合 docs/NAMING.md：\n" + string.Join("\n", violations.Take(30)));
    }

    [Fact]
    public void Canonical_display_strings_are_present()
    {
        var root = FindRepoRoot();
        Assert.StartsWith("# LitSSHmcp", File.ReadAllText(Path.Combine(root, "README.md")));
        Assert.Contains("Title=\"LitSSHmcp 桌面端\"",
            File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "MainWindow.xaml")));
        Assert.Contains("关于 LitSSHmcp 桌面端",
            File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "AboutView.xaml")));
        Assert.Contains("LitSSHmcp Web 助手",
            File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.Web", "wwwroot", "index.html")));
        Assert.Contains("LitSSHmcp（内置）",
            File.ReadAllText(Path.Combine(root, "config", "config.example.json")));
        Assert.True(File.Exists(Path.Combine(root, "docs", "NAMING.md")));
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
