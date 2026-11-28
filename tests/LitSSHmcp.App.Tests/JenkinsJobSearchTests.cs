using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Services.Jenkins;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class JenkinsJobSearchTests
{
    [Fact]
    public void Matches_name_path_and_description()
    {
        Assert.True(JenkinsJobSearch.TryMatch(Job("deploy-prod", "team/deploy-prod"), "deploy", out _, out _));
        Assert.True(JenkinsJobSearch.TryMatch(Job("release", "team/prod/release"), "team", out _, out _));
        Assert.True(JenkinsJobSearch.TryMatch(
            Job("release", "team/release", "发布到生产环境"), "生产", out _, out _));
    }

    [Fact]
    public void Multiple_keywords_require_all_tokens()
    {
        var job = Job("deploy-prod", "team/deploy-prod", "发布到生产环境");

        Assert.True(JenkinsJobSearch.TryMatch(job, "deploy 生产", out _, out _));
        Assert.False(JenkinsJobSearch.TryMatch(job, "deploy 测试", out _, out _));
    }

    [Fact]
    public void Name_match_ranks_above_description_match()
    {
        JenkinsJobSearch.TryMatch(Job("deploy", "team/deploy"), "deploy", out var nameScore, out _);
        JenkinsJobSearch.TryMatch(
            Job("release", "team/release", "deploy to prod"), "deploy", out var descriptionScore, out _);

        Assert.True(nameScore > descriptionScore);
    }

    [Fact]
    public void Description_html_is_normalized_and_snippet_keeps_keyword()
    {
        var job = Job("release", "team/release", "<b>发布</b>&nbsp;到生产环境");

        Assert.True(JenkinsJobSearch.TryMatch(job, "生产", out _, out var snippet));
        Assert.Contains("生产", snippet, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", snippet, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_polling_without_description_preserves_loaded_description()
    {
        var node = new JenkinsJobNode(Job("deploy", "team/deploy", "发布到生产环境"));

        node.UpdateJob(new JenkinsJob
        {
            Name = "deploy",
            Path = "team/deploy",
            Url = "https://jenkins.example/team/deploy/",
            Color = "blue",
            Buildable = true
        });

        Assert.Equal("发布到生产环境", node.Job.Description);
        Assert.Equal("发布到生产环境", node.NormalizedDescription);
    }

    private static JenkinsJob Job(string name, string path, string description = "")
        => new()
        {
            Name = name,
            Path = path,
            Url = "https://jenkins.example/" + path.TrimStart('/') + "/",
            ClassName = "org.jenkinsci.plugins.workflow.job.WorkflowJob",
            Buildable = true,
            Description = description
        };
}
