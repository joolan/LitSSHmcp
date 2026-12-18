# MCP 客户端配置

先发布（见 [快速开始](../README.md#快速开始)）得到 `LitSSHmcp.McpServer.exe`，再按客户端填入配置。

> **配置文件定位**：MCP 服务与 App 共用统一数据目录，按 `LITSSH_DATA_DIR` 环境变量 > `%APPDATA%\LitSSH\data-root.json` 指针 > 默认 `%APPDATA%\LitSSH` 解析 `config.json`。若在 App 中修改过数据目录，独立发布的 MCP 服务会自动跟随，无需在程序目录放置指针；若锚点损坏、目录不存在、缺少 `config.json` 或存在待重启迁移，MCP 会直接失败退出并输出明确原因（不静默新建空配置），请先启动 App 完成迁移或修复配置，也可用环境变量 `LITSSH_DATA_DIR` 临时指定。运行日志写入数据目录 `logs/data-root-migration.log`。

<details>
<summary><b>Claude Desktop</b>（编辑 <code>%APPDATA%\Claude\claude_desktop_config.json</code>）</summary>

```json
{
  "mcpServers": {
    "litssh": {
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```
</details>

<details>
<summary><b>Cursor / Windsurf</b>（编辑 <code>.cursor/mcp.json</code>）</summary>

```json
{
  "mcpServers": {
    "litssh": {
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```
</details>

<details>
<summary><b>Cline (VS Code)</b>（编辑 <code>.vscode/mcp.json</code>）</summary>

```json
{
  "servers": {
    "litssh": {
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```
</details>

<details>
<summary><b>CodeBuddy</b>（编辑 <code>~/.codebuddy/.mcp.json</code>）</summary>

```json
{
  "mcpServers": {
    "litssh": {
      "type": "stdio",
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```
</details>

<details>
<summary><b>开发模式（使用 dotnet run）</b></summary>

```json
{
  "mcpServers": {
    "litssh": {
      "command": "dotnet",
      "args": ["run", "--project", "C:\\path\\to\\LitSSHmcp\\src\\LitSSHmcp.McpServer", "--no-build"]
    }
  }
}
```
</details>
