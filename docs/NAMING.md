# 命名规范（NAMING）

> 本文件是**项目名 / 品牌名写法的唯一事实来源**。代码、文档、UI 文案、推广文章一律以此为准；新增文案若违反，CI 守门测试 `NamingConventionTests` 会失败。

## 1. 官方名

**`LitSSHmcp`** —— 唯一官方名，大小写固定为 `Lit` + `SSH` + `mcp`（`mcp` 三字母全小写、与前面连写，无空格、无连字符）。

- 仓库 / 项目名：`joolan/LitSSHmcp`、`LitSSHmcp.slnx`
- 命名空间 / 程序集 / 可执行文件：`LitSSHmcp.App`、`LitSSHmcp.McpServer.exe` …
- 中文语境组合：**品牌名 + 一个半角空格 + 中文组件名**，如 `LitSSHmcp 桌面端`
- `MCP` 全大写**只用于协议名** `Model Context Protocol (MCP)` 或通用技术术语（如「MCP 客户端」「MCP 工具」），不作为品牌名的一部分。

## 2. 组件称呼对照表

| 组件 | 规范写法 | 说明 |
|---|---|---|
| 整个项目 / 产品 | `LitSSHmcp` | 推广文章标题、README 标题、文档标题统一用此名 |
| WPF 桌面管理端 | `LitSSHmcp 桌面端` | 不用「桌面 App / 桌面应用 / 桌面管理端」混称 |
| MCP 服务器 | `LitSSHmcp MCP 服务器` | 技术语境可直接写程序集名 `LitSSHmcp.McpServer` |
| Web 助手 | `LitSSHmcp Web 助手` | 浏览器端页面标题也用此名 |
| CLI | `LitSSHmcp CLI` | 技术语境可写 `LitSSHmcp.Cli` |
| AI 运维助手 / 系统提示词身份 | `LitSSHmcp 运维助手` | 提示词首句「你是 LitSSHmcp 运维助手」 |
| 使用指南 / 工具说明 | `LitSSHmcp 使用指南`、`LitSSHmcp 工具说明` | 资源标题、菜单、工具返回 title 一致 |

## 3. 禁止写法

| 禁止 | 原因 |
|---|---|
| `LitSSH MCP`（中间有空格、MCP 大写） | 与仓库名 / 程序集名不一致，是历史遗留写法 |
| `LitSSH MCP Manager` | 最早期的窗口标题，**仅允许出现在 CHANGELOG 的历史说明中** |
| `LitSSH` + 中文后缀（`LitSSH 桌面端` / `LitSSH 运维助手` …） | 短名不是官方名 |
| `LitSSH App` / `LitSSH APP` / `LitSSH Desktop` | 非官方名 |
| `LITSSHMCP` / `Litsshmcp` / `litsshmcp` | 大小写错误 |

## 4. 技术标识豁免（不得按展示规则改写）

以下名称是**代码 / 配置 / 路径契约**，改动会破坏兼容性，明确豁免，不视为命名不一致：

- 命名空间、程序集名、exe/dll 名、`.slnx`、项目目录名、GitHub URL
- 环境变量：`LITSSH_DATA_DIR`、`LITSSH_PERF`、`LITSSH_INTERNAL_TOOLS`、`LITSSH_OWNER_USER_ID`
- 配置键 / MCP 客户端键：`"litssh"`、资源 scheme `litssh://`、Cookie `litssh_token` / `litssh_csrf`
- 数据目录与临时路径：`%APPDATA%\LitSSH`、`<temp>\LitSSH\worklog.lock`、`~/.litssh-trash`
- 技能与文件目录名：`litssh-mcp-ops-skill`、`http-socks-proxy.json`、`file-server.json`
- 日志分类名：`LitSSHmcp.Startup` 等技术标识

即：**「`LitSSHmcp` 用于标识，`LitSSHmcp` + 中文后缀用于称呼」，只有空格与大小写规则有约束，技术标识本身不动。**

## 5. 兼容与历史

- 旧版 `config.json` 中已保存的内置 MCP 显示名（`"LitSSH MCP（内置）"`）**不会自动改写**：默认值已改为 `LitSSHmcp（内置）`，但已有配置按原值显示属兼容行为，不算违规。
- `docs/CHANGELOG.md` 的历史版本段落保留当时的写法，不回溯修改；新增条目必须遵守本规范。
- `maybe-to/` 与 `maybe-todo/` 是内部调研 / 评估草稿，不属于对外展示内容，守门测试跳过；其中内容被整理成正式文档或推广文章时必须按本规范改写。
- 发布物目录（`release/v1.8.2/App|McpServer|Cli|Web`）、脚本参数、CLI 帮助文本中的路径一律保持技术标识原样。

## 6. 推广文章写法

- 标题 / 正文首次出现：`LitSSHmcp`，可紧跟仓库链接，例如「**LitSSHmcp**（GitHub: `joolan/LitSSHmcp`）」。
- 描述协议关系时写「LitSSHmcp 是一个 Model Context Protocol (MCP) 服务器」，不要写成「LitSSH MCP 服务器」。
- 提到桌面端时写「LitSSHmcp 桌面端」，提到浏览器端时写「LitSSHmcp Web 助手」。
- 版本号写作 `v1.8.2` / `1.8.2`，与 `docs/CHANGELOG.md` 一致。
