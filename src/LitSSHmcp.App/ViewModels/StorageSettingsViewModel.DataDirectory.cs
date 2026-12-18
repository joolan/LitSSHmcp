namespace LitSSHmcp.App.ViewModels;

public partial class StorageSettingsViewModel
{
    private DataDirectorySettingsViewModel? _dataDirectorySettings;

    /// <summary>数据目录设置（修改待迁移、重启提示、旧目录清理/切回）；拆到独立文件避免主 VM 膨胀。</summary>
    public DataDirectorySettingsViewModel DataDirectorySettings =>
        _dataDirectorySettings ??= new DataDirectorySettingsViewModel(_configService, _dataDir);

    public Task RefreshAllAsync() => Task.WhenAll(RefreshAsync(), DataDirectorySettings.RefreshAsync());
}
