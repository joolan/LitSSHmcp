using System.Windows.Input;
using LitSSHmcp.Core.Services.Datasource;

namespace LitSSHmcp.App.ViewModels;

/// <summary>查看对象定义的结果：成功时为定义正文，失败时为可展示的提示。</summary>
public sealed record ObjectDefinitionResult(bool Success, string Title, string Message);

public sealed partial class DbWorkbenchViewModel
{
    private DbTreeNode? _selectedNode;

    /// <summary>对象树当前选中的节点（供右键「查看定义」等按节点操作）。</summary>
    public DbTreeNode? SelectedNode
    {
        get => _selectedNode;
        private set
        {
            if (!Set(ref _selectedNode, value)) return;
            RaiseCanExecute();
        }
    }

    /// <summary>查看当前选中视图 / 存储过程定义的命令（由窗口订阅事件后弹窗）。</summary>
    public ICommand ViewDefinitionCommand { get; private set; } = null!;

    /// <summary>请求展示对象定义；窗口订阅后弹出只读定义对话框。</summary>
    public event Action<DbTreeNode>? ObjectDefinitionRequested;

    /// <summary>读取选中视图 / 存储过程的定义（DDL）；失败时返回可展示的提示。</summary>
    public async Task<ObjectDefinitionResult> GetObjectDefinitionAsync(DbTreeNode? node)
    {
        var ds = SelectedDatasource;
        if (ds is null || node is null)
            return new(false, "对象定义", "请先在左侧对象树选择一个视图或存储过程。");
        if (node.Kind is not (DbTreeNodeKind.View or DbTreeNodeKind.Procedure))
            return new(false, "对象定义", "只有视图和存储过程支持查看定义。");

        var isProcedure = node.Kind == DbTreeNodeKind.Procedure;
        var label = isProcedure ? "存储过程" : "视图";
        var (schema, name) = node.Tag switch
        {
            DbObjectInfo info => (info.Schema, info.Name),
            DbTableInfo table => (table.Schema, table.Name),
            _ => (string.Empty, node.Name)
        };

        if (_registry.Get(ds.Type) is not ISchemaObjectDefinitionProvider provider)
            return new(false, $"{label}定义 · {name}", $"当前数据源类型（{ds.Type}）不支持查看{label}定义。");

        try
        {
            var kind = isProcedure ? DbObjectDefinitionKind.Procedure : DbObjectDefinitionKind.View;
            var definition = await provider.GetObjectDefinitionAsync(
                Effective(ds, SelectedDatabase), SelectedDatabase ?? string.Empty, kind, schema, name);
            return string.IsNullOrWhiteSpace(definition)
                ? new(false, $"{label}定义 · {name}",
                    "未读取到定义：对象可能已加密、当前账号无查看权限，或对象不存在。")
                : new(true, $"{label}定义 · {name}", definition.Trim());
        }
        catch (Exception ex)
        {
            return new(false, $"{label}定义 · {name}", "读取定义失败: " + ex.Message);
        }
    }
}
