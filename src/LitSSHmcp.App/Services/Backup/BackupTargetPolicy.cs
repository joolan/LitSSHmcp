using System.IO;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.Services.Backup;

/// <summary>备份目标目录与统一数据目录互斥校验（P1）：备份不得写入数据目录内部，目标也不得包含数据目录。</summary>
public static class BackupTargetPolicy
{
    public static bool TryValidate(string dataDir, string targetDirectory, out string error)
    {
        error = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(dataDir) || string.IsNullOrWhiteSpace(targetDirectory))
            {
                error = "请选择本地备份目录。";
                return false;
            }
            var data = Path.GetFullPath(dataDir.Trim());
            var target = Path.GetFullPath(targetDirectory.Trim());
            if (DataRootPathPolicy.PathEquals(data, target))
            {
                error = $"备份目录不能与数据目录相同：{target}";
                return false;
            }
            if (DataRootPathPolicy.IsSameOrUnder(target, data))
            {
                error = $"备份目录不能位于数据目录内部：{target}（数据目录：{data}）。请选择数据目录之外的专门备份目录。";
                return false;
            }
            if (DataRootPathPolicy.IsSameOrUnder(data, target))
            {
                error = $"备份目录不能包含当前数据目录：{target}（数据目录：{data}）。请选择专门的独立备份目录。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "备份目录路径无效：" + ex.Message;
            return false;
        }
    }
}
