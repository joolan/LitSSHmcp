using LitSSHmcp.Core.Services.FileServer;
using Xunit;

namespace LitSSHmcp.Tests.FileServer;

public class FileServerOptionsTests
{
    [Fact]
    public void Password_round_trips_and_rejects_wrong_value()
    {
        var options = new FileServerOptions();
        Assert.False(options.HasPassword);
        Assert.False(options.VerifyPassword("secret123"));

        options.SetPassword("secret123");
        Assert.True(options.HasPassword);
        Assert.True(options.VerifyPassword("secret123"));
        Assert.False(options.VerifyPassword("secret124"));
        Assert.False(options.VerifyPassword(null));

        var clone = options.Clone();
        Assert.True(clone.VerifyPassword("secret123"));
        clone.ClearPassword();
        Assert.False(clone.HasPassword);
        Assert.True(options.HasPassword);
    }

    [Fact]
    public void Upload_requires_password_only_when_not_anonymous()
    {
        var options = new FileServerOptions { AllowUpload = false };
        Assert.False(options.UploadRequiresPassword);
        options.AllowUpload = true;
        Assert.True(options.UploadRequiresPassword);
        options.AllowAnonymousUpload = true;
        Assert.False(options.UploadRequiresPassword);
    }

    [Fact]
    public void Validate_requires_password_for_password_protected_upload()
    {
        var options = new FileServerOptions
        {
            RootDirectory = System.IO.Path.GetTempPath(),
            AllowUpload = true
        };

        var errors = options.Validate();
        Assert.Contains(errors, error => error.Contains("上传口令", StringComparison.Ordinal));

        options.SetPassword("secret123");
        Assert.DoesNotContain(options.Validate(),
            error => error.Contains("上传口令", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_rejects_unknown_folder_mode_and_bad_cidr()
    {
        var options = new FileServerOptions
        {
            RootDirectory = System.IO.Path.GetTempPath(),
            FolderDownloadMode = "magic",
            AllowedClientCidrs = new List<string> { "not-a-cidr" }
        };
        options.Normalize();
        // Normalize 会把未知模式纠正为 zip，但非法 CIDR 仍然报错。
        Assert.Equal("zip", options.FolderDownloadMode);
        Assert.Contains(options.Validate(),
            error => error.Contains("白名单", StringComparison.Ordinal));

        options.AllowedClientCidrs = new List<string> { "192.168.1.0/24" };
        Assert.DoesNotContain(options.Validate(),
            error => error.Contains("白名单", StringComparison.Ordinal));
    }

    [Fact]
    public void Normalize_clamps_concurrency_and_upload_limit()
    {
        var options = new FileServerOptions
        {
            Port = 99_999,
            MaxConcurrentRequests = 4,
            MaxConcurrentUploads = 10,
            MaxUploadBytes = long.MaxValue,
            TemporaryEnableMinutes = 99_999
        };
        options.Normalize();
        Assert.Equal(65535, options.Port);
        Assert.Equal(4, options.MaxConcurrentUploads);
        Assert.Equal(100L * 1024 * 1024 * 1024, options.MaxUploadBytes);
        Assert.Equal(10080, options.TemporaryEnableMinutes);
    }
}
