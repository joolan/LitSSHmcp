# LitSSHmcp

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-8.0-purple.svg)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows-blue.svg)](https://windows.com/)
[![MCP](https://img.shields.io/badge/MCP-Model%20Context%20Protocol-6E56CF.svg)](https://modelcontextprotocol.io/)
[![AI Assistant](https://img.shields.io/badge/AI%20Assistant-Opencode-blue.svg)](https://opencode.ai/)

> **让 AI 安全地运维你的服务器。** Windows 下的 SSH / 数据库运维 MCP 服务器与 WPF 桌面管理端：统一 SSH、MySQL / PostgreSQL / SQL Server / SQLite / Redis、资产拓扑、远程桌面、Jenkins、Kubernetes 与 AI 运维助手。

<p align="center">
  <img src="docs/images/readme/01-home.png" alt="LitSSHmcp 桌面端 · 首页看板" width="960">
</p>

> 🤖 本项目使用 [Opencode](https://opencode.ai/) AI 助手开发。

## 为什么选择 LitSSHmcp

- 🔒 **安全默认**：命令 / SQL 过滤、敏感操作审批、路径白名单、TOFU 主机密钥、按目标限流、HMAC-SHA256 哈希链审计。
- 🔑 **凭据隔离**：SSH / 数据库密码仅在本机 DPAPI 加密保存，工具入参与出参不包含密码。
- 🧭 **全链路排障**：应用 → 服务器 → 数据库 → Redis 的资产拓扑、快照、体检与影响面分析。
- 🤖 **内置 AI 运维助手**：App 内配置 OpenAI 兼容模型，通过内嵌 MCP 客户端调用本机工具，安全策略与第三方客户端一致。
- 🖥️ **桌面与 Web 双端**：WPF 管理端负责配置与可视化，Web 助手支持浏览器流式聊天、审批与文件浏览。
- 🧩 **可裁剪工具集**：按部署选择工具分组，降低上下文占用与误调用。

## 界面预览

<table>
<tr>
<td width="50%"><img src="docs/images/readme/02-servers.png" alt="SSH 服务器管理"><br><b>SSH 服务器管理</b></td>
<td width="50%"><img src="docs/images/readme/03-terminal.png" alt="SSH 会话与 SFTP"><br><b>SSH 会话与 SFTP</b></td>
</tr>
<tr>
<td><img src="docs/images/readme/04-topology.png" alt="资产拓扑"><br><b>资产拓扑与影响面</b></td>
<td><img src="docs/images/readme/05-agent.png" alt="AI 运维助手"><br><b>AI 运维助手</b></td>
</tr>
<tr>
<td><img src="docs/images/readme/06-datasource.png" alt="数据源工作台"><br><b>数据源工作台</b></td>
<td><img src="docs/images/readme/07-remote-desktop.png" alt="远程桌面"><br><b>远程桌面 RDP / VNC</b></td>
</tr>
<tr>
<td><img src="docs/images/readme/08-jenkins.png" alt="Jenkins"><br><b>Jenkins 多连接</b></td>
<td><img src="docs/images/readme/09-pet-editor.png" alt="桌面宠物素材编辑器"><br><b>桌面宠物素材编辑器</b></td>
</tr>
<tr>
<td><img src="docs/images/readme/10-backup.png" alt="存储维护与定时备份"><br><b>存储维护与定时备份</b></td>
<td><img src="docs/images/readme/11-audit.png" alt="审计日志"><br><b>审计日志</b></td>
</tr>
<tr>
<td><img src="docs/images/readme/12-web-agent.png" alt="Web 助手"><br><b>Web 运维助手</b></td>
<td><img src="docs/images/readme/13-password-vault.png" alt="密码保管箱"><br><b>密码保管箱</b></td>
</tr>
</table>

## 三种使用方式

| 组成 | 项目 | 说明 |
|------|------|------|
| **MCP 服务** | `LitSSHmcp.McpServer` | stdio MCP 服务器，向 Claude Desktop / Cursor / Cline / CodeBuddy / opencode 等客户端暴露运维工具。 |
| **桌面 App** | `LitSSHmcp.App` | WPF 管理端（单实例）：服务器、文件传输（FTP / FTPS / SFTP）、数据源、应用、拓扑、远程桌面、Jenkins、Kubernetes、审计、在线文件编辑、桌面宠物、托盘常驻和内置 AI 助手（含 AI 定时任务）。 |
| **Web 助手** | `LitSSHmcp.Web` | 浏览器 AI 运维助手：独立账号、每会话独立子进程、流式聊天、Web 审批与文件下载。 |

## 核心能力

| 能力域 | 说明 |
|--------|------|
| SSH 运维 | 命令执行、sudo、连接测试、文件上传下载、目录浏览、整机快照；会话管理支持标签/目录树、悬浮操作栏与平铺布局，终端支持宽度重排、软换行还原、按缓冲区绝对行锚定的跨屏选区/边缘自动滚动与「复制全部」；交互式终端启用 keepalive 与存活看门狗，静默断线自动重连并明确提示 |
| 文件传输 | FTP / FTPS / SFTP 站点管理、双栏浏览、上传下载、传输队列（暂停/继续、取消单项或全部）；FTPS 支持自定义 CA、证书指纹固定、客户端证书、TLS 版本、SOCKS/HTTP 代理；支持并发、续传、暂停、限速和覆盖/跳过/重命名策略 |
| 远程文件 | SFTP 浏览与远程回收站；列目录全程走纯 SFTP，不依赖 shell，适配 `/sbin/nologin` 账号；属性显示符号链接指向、目录大小按需计算、下载文件名自动清洗；在线编辑器支持多 Tab、编码/换行转换、查找替换、冲突检测、Diff、备份历史（查看/比较/恢复/删除）与文件权限保留 |
| 远程桌面 | 内嵌 RDP（ActiveX）/ VNC（WebView2 + noVNC）多标签窗口，可经 SSH 隧道访问内网桌面；标签支持拖出分离 / 收回、双击或右键「进入全屏」（铺满显示器，mstsc 式顶部浮现操作栏可最小化 / 退出 / 发送 Ctrl+Alt+Del，Esc / F11 切换）；VNC 兼容 macOS 屏幕共享的 ARD 用户名 + 密码认证，也可用外部 mstsc / VNC 查看器打开 |
| 长任务 | `job_start` 后台执行、逐台进度、结构化结果、事件断点续读、取消与任务列表；停滞检测对「进度不变但日志仍在写」与「迟迟无结束信号」的任务提前返回并给指引（不自动取消），常驻服务改用后台化 + 端口探测验证 |
| AI 运维助手 | Ops 专注 profile、统一意图路由、`ops_record` 知识沉淀、事件/资产画像、可信脚本哈希；本地 Harness 原语（`ops_glob` / `ops_grep` 工作区检索、`ops_edit` 带精确匹配校验与 diff 预览的原子编辑、外置版本化 Hooks 确定性拦截、证据账本与幂等键、会话级 `tool_catalog` 按需查工具参数）；长期记忆按资产隔离（工具调用级归属、跨服务器召回防串味、资产名/主机可读标签），支持设置界面配置召回阈值、旧数据资产归属回填、事件自动蒸馏经验草稿、召回遥测与 golden set 回归门禁；SSH 终端内 AI 侧栏限定当前服务器与命令/提权工具，并支持按服务器开关/清空终端记忆 |
| 批量变更 | 多机并发执行，计划 / 预检 / 金丝雀 / 回滚 |
| 数据源 | MySQL / PostgreSQL / SQL Server 查询、诊断、写操作审批；SQLite 本机或远程 SSH 文件（远程第一期只读，需目标机 sqlite3 3.33+，可指定 sqlite3 路径；远程元数据 30 秒缓存；MCP 不开放写）；Redis 只读、写入与诊断；工作台支持表/视图/存储过程浏览、DDL 查看与分页（SQL Server 2008 兼容） |
| 数据源 AI | 数据库工作台内按数据源隔离的 AI 侧栏：schema / 表结构检索、只读查询、执行计划与结果回传；写操作执行前 SQL 确认；支持 MySQL / PostgreSQL / SQL Server / SQLite |
| 容器与服务 | Docker 容器 / 镜像 / 日志 / inspect / stats；systemd 状态与日志 |
| 日志与 Java | 日志检索、文件发现；Java 进程、线程栈、堆内存、JVM 信息 |
| 拓扑与体检 | 资产拓扑、上下游依赖、影响面、URL 落地、应用聚合体检 |
| 自动化 | 文件同步、触发事件、定时备份、AI 定时任务、Jenkins 构建与日志 |
| 本地工具箱 | 程序/文件/脚本启动（可按工具注入环境变量）、Hosts、密码与加密保管、证书/TLS 批量检测、文本/编码转换、SSH 密钥、本地端口/进程检查、网络唤醒 (Wake-on-LAN，SecureOn/CSV/批量/每日定时)、局域网 HTTP/SOCKS5 代理（活动连接/热更新/上游链/域名策略）、轻量 DNS 转发与缓存（本地记录/客户端 ACL/临时到期/并发合并/连接复用/RRL）、简易 HTTP 文件服务器（局域网浏览/下载/文件夹 ZIP/上传、单口令、临时到期）、用户/系统环境变量管理与备份；快速启动覆盖全部 13 个内置工具，监听类服务显示运行态徽章与汇总条 |
| 配置管理 | 常规配置支持 DPAPI 密文导出（仅本机当前用户）与脱敏导出；「明文配置」导出需连续运行 24 小时进入 30 分钟窗口、每次重新校验解锁密码，明文文件不含应用锁哈希/盐；明文导入保留本机解锁密码，可选先备份并明确展示备份路径 |
| 安全审计 | 命令 / SQL 审计、审批链、哈希链完整性校验、Web 授权矩阵 |
| 性能诊断 | 设置页查看进程 / GC / MCP 宿主池 / 启动与刷新耗时，支持一键复制诊断；提供 `perf-baseline.ps1` 与 `check-perf.ps1` 发布性能门禁 |

详细桌面端能力见 [docs/APP_GUIDE.md](docs/APP_GUIDE.md)，Web 端见 [docs/WEB_GUIDE.md](docs/WEB_GUIDE.md)。

## MCP 工具

MCP 服务默认暴露 **43 个外部工具 + 1 个宿主内部审批工具**，覆盖 SSH、数据源、Docker、systemd、日志、Java、拓扑、应用体检、长任务和自检。完整参数、返回结构与“用户意图 → 工具”路由见 **[docs/TOOLS.md](docs/TOOLS.md)**。

可在 App 的“设置 → 工具分组”或 `config.json` 的 `tools.enabledGroups` 中裁剪工具分组：

```json
{
  "tools": {
    "enabledGroups": ["ssh", "command", "fileTransfer", "datasource", "mysql", "postgres", "redis", "docker", "service", "log", "java", "topology", "app", "jobs", "guide"]
  }
}
```

留空 / 不写 = 全部，`["all"]` = 全部，`["none"]` = 全部停用。SQL Server 使用 `datasource` 组的通用 `sql_query` / `sql_execute`；SQLite 使用 `sql_query`（只读），不需要额外分组。

## 快速开始

### 环境要求

- Windows 10 / 11 x64
- .NET 10 SDK（仓库使用 `.slnx` 解决方案；CLI 目标 `net10.0`，App / MCP / Web 目标 `net8.0`）

### 编译与测试

```bash
git clone https://github.com/joolan/LitSSHmcp.git
cd LitSSHmcp
dotnet build LitSSHmcp.slnx
dotnet test LitSSHmcp.slnx
```

启动性能基准（需先关闭已运行的 App）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\perf-baseline.ps1 -Runs 3
# 发布门禁：中位启动超过 1500ms / 空闲内存超过 350MB 时失败
powershell -ExecutionPolicy Bypass -File scripts\perf-baseline.ps1 -Runs 5 -StartupBudgetMs 1500 -MemoryBudgetMB 350

# 发布前门禁：自动 publish 到 artifacts\perf-gate-app，再跑启动/内存预算
powershell -ExecutionPolicy Bypass -File scripts\check-perf.ps1 -Runs 3 -StartupBudgetMs 1600 -MemoryBudgetMB 400
# 或直接对已有发布产物执行
powershell -ExecutionPolicy Bypass -File scripts\check-perf.ps1 -Exe release\v1.8.1\App\LitSSHmcp.App.exe -Runs 3
```

### 发布

```bash
# MCP 服务器
dotnet publish src/LitSSHmcp.McpServer -c Release -r win-x64 --self-contained -o publish

# 桌面 App（单独 publish 不含 mcp/；发布脚本会复制 MCP Server）
dotnet publish src/LitSSHmcp.App -c Release -r win-x64 --self-contained -o publish-app

# CLI
dotnet publish src/LitSSHmcp.Cli -c Release -r win-x64 --self-contained -o publish-cli

# Web 助手
dotnet publish src/LitSSHmcp.Web -c Release -r win-x64 --self-contained -o publish-web
```

也可以使用 `scripts\build-release.ps1` 一次产出四类发布物，并把 MCP Server 复制到 `App\mcp`（App 的 AI 助手会自动探测）。

### 配置服务器

推荐启动桌面端：

```bash
dotnet run --project src/LitSSHmcp.App
```

在“SSH 服务器管理”页添加服务器（主机 / 端口 / 账号 / 密码或密钥 / 提权方式），在“数据源”页添加 MySQL / PostgreSQL / SQL Server / SQLite / Redis，随后可以连接终端、采集快照、查看拓扑、打开数据库工作台，或把 MCP 服务接入 AI 客户端。

配置位置：默认 `%APPDATA%\LitSSH\config.json`，可在 App「设置 → 存储维护 → 存储统计」修改**数据目录**（默认 `%APPDATA%\LitSSH`，支持相对程序目录的路径），保存后重启生效并自动迁移数据、重写配置与会话路径；工作区 / 技能 / spill / 工作日志 / Web jobs 留空时统一位于数据目录下（`workspace`、`skills`、`spills`、`workspace\worklogs`、`jobs`），旧默认 `我的文档\LitSSH` 与历史显式覆盖目录在首次升级时自动复制迁入并清空覆盖字段（失败或选「暂不迁移」时保留旧工作区）。**目标目录已有内容时**可在保存时选择「覆盖迁移」（目标现有内容先移到同级备份目录再复制）或「仅切换指针」（保留目标现有文件，只切换指针并重写目标 `config.json` / `agent.db` 中的旧绝对路径，适合从其他电脑拷来的完整数据目录或不同目录来回切）；「AI 助手设置」与「安全设置」中的目录项为只读展示实际生效路径，不再手工覆盖。MCP / Web / CLI 通过共享锚点 `%APPDATA%\LitSSH\data-root.json` 自动跟随，详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。完整字段见 [docs/CONFIGURATION.md](docs/CONFIGURATION.md) 和 [`config/config.example.json`](config/config.example.json)。

### 接入 AI 客户端

先发布得到 `LitSSHmcp.McpServer.exe`，再配置 MCP 客户端。以 Claude Desktop 为例：

```json
{
  "mcpServers": {
    "litssh": {
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```

Claude Desktop / Cursor / Cline / CodeBuddy / 开发模式配置见 [docs/MCP_CLIENT_SETUP.md](docs/MCP_CLIENT_SETUP.md)。

## 安全模型

- **应用锁**：启动密码 / Windows Hello，跟随 Windows 锁屏。
- **明文配置闸门**：明文导出需先设置解锁密码，连续运行满 24 小时才进入 30 分钟窗口，每次导出重新校验密码；连续 5 次错误或退出程序即重置。状态仅存内存，改系统时间无效；明文导入保留本机解锁密码并可选自动备份。
- **命令与 SQL 过滤**：危险命令 / SQL 直接拒绝；敏感操作进入审批。
- **审批通道**：桌面弹窗、CLI 带外审批，默认 45 秒超时拒绝。
- **凭据隔离**：SSH / 数据库密码仅本机 DPAPI 加密保存，不进入 AI 工具参数。
- **脚本安全**：脚本内容扫描命中危险模式默认硬拦截；可按完整 SHA-256 维护可信脚本，跳过内容硬拦截但仍强制人工审批。
- **文件传输**：本地 / 远程路径白名单、大小上限、上传下载审批。
- **主机密钥**：TOFU 首次记录指纹，变化即拒绝。
- **限流与连接复用**：按目标限制并发与调用频率，复用 SSH 连接避免触发登录告警。
- **审计**：命令 / SQL / 审批 / Web 拒绝写入审计库，HMAC-SHA256 哈希链可校验完整性。

详细安全模型、审批范围、Web 安全与 sudo 提权见 [docs/SECURITY.md](docs/SECURITY.md)，Web 端使用见 [docs/WEB_GUIDE.md](docs/WEB_GUIDE.md)。

## 使用示例

```text
在 Web 服务器上执行 df -h 查看磁盘空间
```

```text
订单服务报错了，帮我排查一下
```

```text
把本地的 config.yml 上传到服务器的 /etc/nginx/ 目录
```

更多排障链路、审批示例和 CLI 用法见 [docs/USAGE.md](docs/USAGE.md)。

## 命令行工具

```bash
litssh list                        # 列出所有服务器
litssh connect web-server          # 交互式连接
litssh run web-server "df -h"      # 执行单条命令
litssh approvals                   # 查看待审批
litssh approve <审批ID>            # 批准
litssh deny <审批ID>               # 拒绝
```

## 文档

| 文档 | 内容 |
|------|------|
| [docs/APP_GUIDE.md](docs/APP_GUIDE.md) | 桌面 App 使用指南：页面、终端、文件传输、远程文件在线编辑、数据源（MySQL / PostgreSQL / SQL Server / SQLite / Redis）、拓扑、AI 助手、设置 |
| [docs/HELP.md](docs/HELP.md) | 应用内「帮助」窗口说明的唯一事实来源：快速上手与功能速查 |
| [docs/WEB_GUIDE.md](docs/WEB_GUIDE.md) | Web 助手：启动、账号、安全边界 |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 架构设计：分层、模块、安全、拓扑、线程模型、扩展点 |
| [docs/TOOLS.md](docs/TOOLS.md) | 43 个常规工具 + 1 个宿主内部工具完整参考 |
| [docs/CONFIGURATION.md](docs/CONFIGURATION.md) | `config.json` 配置字段与示例 |
| [docs/MCP_CLIENT_SETUP.md](docs/MCP_CLIENT_SETUP.md) | Claude Desktop / Cursor / Cline / CodeBuddy / 开发模式配置 |
| [docs/SECURITY.md](docs/SECURITY.md) | 安全模型、审批、Web 安全与 sudo 提权 |
| [docs/USAGE.md](docs/USAGE.md) | AI 使用示例、审批示例与 CLI 用法 |
| [docs/PET_ASSET_PACK.md](docs/PET_ASSET_PACK.md) | 桌面宠物素材包规范、制作、导入导出与备份 |
| [samples/pet-assets/README.md](samples/pet-assets/README.md) | 可直接导入的桌面宠物示例素材包（CC0-1.0） |
| [docs/CHANGELOG.md](docs/CHANGELOG.md) | 迭代历史 |
| [docs/NAMING.md](docs/NAMING.md) | 命名规范：官方名 `LitSSHmcp` 的大小写 / 空格 / 组件称呼与技术标识豁免 |
| [docs/UPGRADE_PLAN.md](docs/UPGRADE_PLAN.md) | 升级方案与 Roadmap |
| [docs/litssh-mcp-ops-skill/SKILL.md](docs/litssh-mcp-ops-skill/SKILL.md) | AI 排障 Skill |
| [docs/AGENT_HARNESS_REVIEW.md](docs/AGENT_HARNESS_REVIEW.md) | AI 运维助手设计评审 |

## 贡献

欢迎提交 Issue 或 Pull Request。架构与开发约定见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 许可证

本项目采用 **MIT 许可证**，见 [LICENSE](LICENSE)。

## 相关链接

- [Model Context Protocol](https://modelcontextprotocol.io/)
- [WPF-UI (Fluent)](https://github.com/lepoco/wpfui)
- [SSH.NET](https://github.com/sshnet/SSH.NET)
- [.NET 8](https://dotnet.microsoft.com/)

## 致谢

- 感谢 [Opencode](https://opencode.ai/) 作为开发助手参与本项目。
- 感谢所有开源依赖的维护者。
- 内嵌 VNC 使用 [noVNC](https://github.com/novnc/noVNC)（MPL-2.0），由 [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) 承载。

> 如有问题或建议，欢迎提交 [Issue](https://github.com/joolan/LitSSHmcp/issues)。
