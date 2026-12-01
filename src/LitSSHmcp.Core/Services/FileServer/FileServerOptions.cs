using System.Security.Cryptography;
using LitSSHmcp.Core.Services.Proxy;

namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>
/// 简易 HTTP 文件服务器：局域网浏览器浏览、下载、ZIP 与上传。
/// 默认只读、上传关闭；开启上传后默认要求单一口令；临时开启默认 120 分钟。
/// </summary>
public sealed class FileServerOptions
{
    public const int DefaultPasswordIterations = 210_000;
    public const int PasswordSaltBytes = 16;
    public const int PasswordHashBytes = 32;

    public bool Enabled { get; set; }

    /// <summary>127.0.0.1 只允许本机；其他值使用 Windows HTTP.sys 全地址监听，再由代码按客户端过滤。</summary>
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 8088;

    public string RootDirectory { get; set; } = string.Empty;

    /// <summary>临时开启分钟数；0 表示不自动关闭。默认 120 分钟。</summary>
    public int TemporaryEnableMinutes { get; set; } = 120;

    /// <summary>允许公网客户端。默认关闭；关闭时白名单为空仅允许回环与私有网段。</summary>
    public bool AllowPublicClients { get; set; }

    /// <summary>客户端白名单，支持 IP / CIDR；非空时优先于 <see cref="AllowPublicClients"/>。</summary>
    public List<string> AllowedClientCidrs { get; set; } = new();

    public bool AllowDownload { get; set; } = true;
    public bool AllowFolderZip { get; set; } = true;

    /// <summary>文件夹默认下载方式：zip（流式压缩包）或 files（逐文件触发，仅当前层文件）。</summary>
    public string FolderDownloadMode { get; set; } = "zip";

    public bool AllowUpload { get; set; }
    public bool AllowAnonymousUpload { get; set; }

    public string PasswordSalt { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public int PasswordIterations { get; set; } = DefaultPasswordIterations;

    public bool AllowOverwrite { get; set; }

    /// <summary>单文件上传上限，默认 2 GB。</summary>
    public long MaxUploadBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>ZIP 条目提示阈值；仅提示，不阻断。0 表示不提示。</summary>
    public long ZipWarnEntries { get; set; } = 20_000;

    /// <summary>ZIP 原始大小提示阈值；仅提示，不阻断。0 表示不提示。</summary>
    public long ZipWarnBytes { get; set; } = 20L * 1024 * 1024 * 1024;

    public bool ShowHiddenFiles { get; set; }

    public int SessionMinutes { get; set; } = 480;
    public int MaxConcurrentRequests { get; set; } = 64;
    public int MaxConcurrentUploads { get; set; } = 3;

    public int AuthFailureLimit { get; set; } = 5;
    public int AuthFailureWindowSeconds { get; set; } = 600;
    public int AuthFailureBlockSeconds { get; set; } = 600;

    public bool LogRequests { get; set; } = true;

    public bool HasPassword =>
        !string.IsNullOrWhiteSpace(PasswordSalt) && !string.IsNullOrWhiteSpace(PasswordHash);

    /// <summary>开启上传、且未允许匿名上传时必须先登录。</summary>
    public bool UploadRequiresPassword => AllowUpload && !AllowAnonymousUpload;

    public void SetPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("口令不能为空。", nameof(password));

        var salt = RandomNumberGenerator.GetBytes(PasswordSaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, DefaultPasswordIterations,
            HashAlgorithmName.SHA256, PasswordHashBytes);
        PasswordSalt = Convert.ToBase64String(salt);
        PasswordHash = Convert.ToBase64String(hash);
        PasswordIterations = DefaultPasswordIterations;
    }

    public bool VerifyPassword(string? password)
    {
        if (!HasPassword || string.IsNullOrEmpty(password))
            return false;

        try
        {
            var salt = Convert.FromBase64String(PasswordSalt);
            var expected = Convert.FromBase64String(PasswordHash);
            if (expected.Length == 0)
                return false;
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt,
                Math.Max(1000, PasswordIterations), HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public void ClearPassword()
    {
        PasswordSalt = string.Empty;
        PasswordHash = string.Empty;
        PasswordIterations = DefaultPasswordIterations;
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(BindAddress))
            errors.Add("监听地址不能为空。");
        if (Port is < 1 or > 65535)
            errors.Add("端口应在 1~65535 之间。");
        if (string.IsNullOrWhiteSpace(RootDirectory))
            errors.Add("根目录不能为空。");
        else if (!Directory.Exists(RootDirectory))
            errors.Add("根目录不存在：" + RootDirectory);
        if (TemporaryEnableMinutes is < 0 or > 10080)
            errors.Add("临时开启时长应在 0~10080 分钟之间（0 表示不自动关闭）。");
        if (FolderDownloadMode is not ("zip" or "files"))
            errors.Add("文件夹下载方式必须是 zip 或 files。");
        if (SessionMinutes is < 5 or > 10080)
            errors.Add("登录会话时长应在 5~10080 分钟之间。");
        if (MaxConcurrentRequests is < 1 or > 1024)
            errors.Add("最大并发请求数应在 1~1024 之间。");
        if (MaxConcurrentUploads is < 1 or > 64)
            errors.Add("最大并发上传数应在 1~64 之间。");
        if (MaxConcurrentUploads > MaxConcurrentRequests)
            errors.Add("最大并发上传数不能大于最大并发请求数。");
        if (MaxUploadBytes is < 1024 or > 100L * 1024 * 1024 * 1024)
            errors.Add("单文件上传上限应在 1 KB~100 GB 之间。");
        if (ZipWarnEntries is < 0 or > 10_000_000)
            errors.Add("ZIP 条目提示阈值应在 0~10000000 之间。");
        if (ZipWarnBytes is < 0 or > 10L * 1024 * 1024 * 1024 * 1024)
            errors.Add("ZIP 大小提示阈值应在 0~10 TB 之间。");
        if (AuthFailureLimit is < 0 or > 1000)
            errors.Add("认证失败次数上限应在 0~1000 之间（0 表示关闭限速）。");
        if (AuthFailureWindowSeconds is < 30 or > 86400)
            errors.Add("认证失败统计窗口应在 30~86400 秒之间。");
        if (AuthFailureBlockSeconds is < 30 or > 86400)
            errors.Add("认证失败封禁时长应在 30~86400 秒之间。");

        foreach (var value in AllowedClientCidrs ?? new List<string>())
        {
            if (!ProxyCidr.TryParse(value, out _))
                errors.Add($"客户端白名单“{value}”不是合法的 IP/CIDR。");
        }

        if (UploadRequiresPassword && !HasPassword)
            errors.Add("已开启上传且未允许匿名上传，请先设置上传口令。");

        return errors;
    }

    public void Normalize()
    {
        BindAddress = string.IsNullOrWhiteSpace(BindAddress) ? "0.0.0.0" : BindAddress.Trim();
        Port = Math.Clamp(Port, 1, 65535);
        RootDirectory = (RootDirectory ?? string.Empty).Trim();
        TemporaryEnableMinutes = Math.Clamp(TemporaryEnableMinutes, 0, 10080);
        FolderDownloadMode = (FolderDownloadMode ?? "zip").Trim().ToLowerInvariant();
        if (FolderDownloadMode is not ("zip" or "files"))
            FolderDownloadMode = "zip";
        SessionMinutes = Math.Clamp(SessionMinutes, 5, 10080);
        MaxConcurrentRequests = Math.Clamp(MaxConcurrentRequests, 1, 1024);
        MaxConcurrentUploads = Math.Clamp(MaxConcurrentUploads, 1, 64);
        if (MaxConcurrentUploads > MaxConcurrentRequests)
            MaxConcurrentUploads = MaxConcurrentRequests;
        MaxUploadBytes = Math.Clamp(MaxUploadBytes, 1024, 100L * 1024 * 1024 * 1024);
        ZipWarnEntries = Math.Clamp(ZipWarnEntries, 0, 10_000_000);
        ZipWarnBytes = Math.Clamp(ZipWarnBytes, 0, 10L * 1024 * 1024 * 1024 * 1024);
        PasswordIterations = Math.Clamp(PasswordIterations, 1000, 10_000_000);
        PasswordSalt ??= string.Empty;
        PasswordHash ??= string.Empty;
        AuthFailureLimit = Math.Clamp(AuthFailureLimit, 0, 1000);
        AuthFailureWindowSeconds = Math.Clamp(AuthFailureWindowSeconds, 30, 86400);
        AuthFailureBlockSeconds = Math.Clamp(AuthFailureBlockSeconds, 30, 86400);

        AllowedClientCidrs = (AllowedClientCidrs ?? new List<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public FileServerOptions Clone() => new()
    {
        Enabled = Enabled,
        BindAddress = BindAddress,
        Port = Port,
        RootDirectory = RootDirectory,
        TemporaryEnableMinutes = TemporaryEnableMinutes,
        AllowPublicClients = AllowPublicClients,
        AllowedClientCidrs = new List<string>(AllowedClientCidrs ?? new List<string>()),
        AllowDownload = AllowDownload,
        AllowFolderZip = AllowFolderZip,
        FolderDownloadMode = FolderDownloadMode,
        AllowUpload = AllowUpload,
        AllowAnonymousUpload = AllowAnonymousUpload,
        PasswordSalt = PasswordSalt,
        PasswordHash = PasswordHash,
        PasswordIterations = PasswordIterations,
        AllowOverwrite = AllowOverwrite,
        MaxUploadBytes = MaxUploadBytes,
        ZipWarnEntries = ZipWarnEntries,
        ZipWarnBytes = ZipWarnBytes,
        ShowHiddenFiles = ShowHiddenFiles,
        SessionMinutes = SessionMinutes,
        MaxConcurrentRequests = MaxConcurrentRequests,
        MaxConcurrentUploads = MaxConcurrentUploads,
        AuthFailureLimit = AuthFailureLimit,
        AuthFailureWindowSeconds = AuthFailureWindowSeconds,
        AuthFailureBlockSeconds = AuthFailureBlockSeconds,
        LogRequests = LogRequests
    };
}
