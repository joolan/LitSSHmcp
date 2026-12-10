using System.Windows;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.Views.Tools;

namespace LitSSHmcp.App.Services.Toolbox;

/// <summary>
/// 内置工具窗口的统一分发器。工具箱主界面与快速启动共用同一实例，
/// 新增内置工具只需在 <see cref="ToolboxBuiltinIds"/> 注册并在此登记窗口工厂，不会再漏掉某一入口。
/// 同一工具重复打开时激活已有窗口；窗口关闭后自动清除引用。
/// </summary>
public sealed class ToolboxBuiltinWindowLauncher
{
    private readonly Dictionary<string, Func<Window?, Window>> _factories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Window> _windows = new(StringComparer.OrdinalIgnoreCase);

    public ToolboxBuiltinWindowLauncher()
    {
        Register(ToolboxBuiltinIds.Hosts, owner => new HostsEditorWindow { Owner = owner });
        Register(ToolboxBuiltinIds.Password, owner => new PasswordGeneratorWindow { Owner = owner });
        Register(ToolboxBuiltinIds.Vault, owner => new EncryptedVaultWindow { Owner = owner });
        Register(ToolboxBuiltinIds.PasswordVault, owner => new PasswordVaultWindow { Owner = owner });
        Register(ToolboxBuiltinIds.Certificate, owner => new CertificateToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.TextCodec, owner => new TextCodecToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.SshKey, owner => new SshKeyToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.LocalPort, owner => new LocalPortToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.WakeOnLan, owner => new WakeOnLanToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.HttpProxy, owner => new ProxyToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.DnsServer, owner => new DnsToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.FileServer, owner => new FileServerToolWindow { Owner = owner });
        Register(ToolboxBuiltinIds.EnvironmentVariables, owner => new EnvironmentVariablesWindow { Owner = owner });
    }

    /// <summary>已登记窗口工厂的内置工具 ID；守门测试用它比对注册表，防止新增工具漏接。</summary>
    public IReadOnlyCollection<string> SupportedIds => _factories.Keys;

    /// <summary>
    /// 打开指定内置工具。<paramref name="owner"/> 传主窗口；
    /// 快速启动这类"打开后自身即关闭"的入口必须传 null，否则子窗口会随 Owner 一起关闭。
    /// 返回 false 表示 ID 未登记（调用方应给出提示），已登记但打开失败仍返回 true（已识别）。
    /// </summary>
    public bool Open(string id, Window? owner)
    {
        if (string.IsNullOrWhiteSpace(id) || !_factories.TryGetValue(id, out var factory))
            return false;

        if (_windows.TryGetValue(id, out var existing) && existing.IsLoaded)
        {
            existing.Activate();
            return true;
        }

        try
        {
            var window = factory(owner);
            _windows[id] = window;
            window.Closed += (_, _) =>
            {
                if (_windows.TryGetValue(id, out var current) && ReferenceEquals(current, window))
                    _windows.Remove(id);
            };
            window.Show();
            window.Activate();
            return true;
        }
        catch (Exception ex)
        {
            _windows.Remove(id);
            new UserDialogService().Error($"打开内置工具“{id}”失败：{ex.Message}", "工具箱");
            return true;
        }
    }

    private void Register(string id, Func<Window?, Window> factory) => _factories[id] = factory;
}
