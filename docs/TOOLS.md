# LitSSHmcp 工具参考

MCP 服务器代码注册 **44 个工具**，按用途分为 15 组；其中 `mcp_approval_round` 是宿主内部工具（仅宿主可见）。外部 MCP 客户端看到 **43 个常规工具**，宿主会话看到 **44 个**。通用 `sql_query` / `sql_execute` 按数据源类型派发，`mysql_*` / `postgres_*` 保留为兼容别名，其余旧名兼容别名已删除。本文档说明每个工具的用途、参数、返回结构与选择路由；各工具 `[Description]` 只保留 1~2 句能力与关键互斥提示，完整的"意图→工具"路由由 `mcp_usage_guide` 提供（见下方路由表）。

> **App 主助手差异**：桌面 App 主助手会话已把 `mcp_usage_guide` 升级为会话级 `tool_catalog`——按本次会话**真实注册且对模型可见**的工具生成目录（含本地工具；未启用的 `local_shell` 不会出现），支持 `detail=schema` 查看单个工具完整参数。对模型隐藏旧 guide，但宿主与外部 MCP 客户端仍照常使用 `mcp_usage_guide`；本文件的 MCP 工具说明保持不变。

> **目标 ID 规范化**：服务器/数据源/应用参数优先按裸 ID 精确匹配（也支持名称或主机名），并兼容 `ssh:` / `ssh://`、`ds:`、`app:` 资产前缀；工具会自动去除前缀，同时保留歧义与禁用校验。

> **⚠ 同步约定（唯一事实来源）**：本文件是 MCP 工具说明的**唯一事实来源**。以下三处必须与本文件**双向同步**，工具发生任何变动（新增/改名/删除、参数变化、描述与路由变化）时缺一不可：
> 1. **MCP 服务器端** — `src/LitSSHmcp.McpServer/Tools/*.cs` 中 `[McpServerTool]` / `[Description]` 注解、`Program.cs` 的 `WithTools<T>()` 注册（`mcp_usage_guide` 的内置工具清单由这些注解**反射生成**，无需手改）；
> 2. **本仓库文档** — `docs/TOOLS.md`（本文件，含 README/CHANGELOG 中的工具列表与数量）；
> 3. **桌面 App 端** — `src/LitSSHmcp.App/Views/McpToolsWindow`（菜单 **配置 → MCP工具说明**，本文件以 `EmbeddedResource` 嵌入后在窗口中展示，文案数量来自本文件）。
>
> 任一处遗漏都会导致 AI 客户端拿到的工具说明与实际能力不一致；一致性由 `tests/LitSSHmcp.McpServer.Tests` 自动校验（已注册工具 ↔ 本文件 ↔ `mcp_usage_guide` 清单）。
>
> **文档结构约定**：本文档的 `##` 标题即「工具分组」，格式 `## <中文分组名>（<分组键>）`，其中分组键与 `config.json` 的 `tools.enabledGroups`（及 App「工具分组设置」）严格一致；每个工具用 `### \`工具名\`` 表示；其它 `###` 子标题（不带反引号）只是章节内的说明小标题，不计入工具。
>
> **描述精简约定**：各工具 `[Description]` 只保留 1~2 句（做什么 + 关键互斥提示，单条 ≤120 字符、总长随工具数线性受限），长篇的"何时用 / 不要用"统一放在本文件的「意图 → 工具路由表」与各分组说明中，避免工具清单过长挤占 AI 上下文。
>
> **JSON 编码约定**：工具入参/出参统一用 `McpJsonOptions.Relaxed`（基于 SDK 默认选项、仅替换为 `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`）序列化，中文、引号、时间偏移原样输出，不再变成 `\uXXXX` / `\u0022`；`Program.cs` 每个 `WithTools<T>()` 都传入该选项，由 `McpJsonOptionsTests` 守门。

## 概览与接入

### 传输方式与客户端配置

**传输方式**：stdio（AI 客户端启动 MCP 服务器进程，通过标准输入输出通信）。服务器可执行文件由 `dotnet publish` 产出：`publish/LitSSHmcp.McpServer.exe`。

**通用配置模板**（Claude Desktop / Cursor / Windsurf / Cline / CodeBuddy 等）：

```json
{
  "mcpServers": {
    "litssh": {
      "command": "C:\\path\\to\\publish\\LitSSHmcp.McpServer.exe"
    }
  }
}
```

开发模式（未发布时）：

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

**Server Instructions**：服务器在 `initialize` 返回中携带会话级指令（按意图选组、ID 获取约定、写操作需桌面确认、不含密码等），AI 客户端会自动纳入上下文；完整的"意图→工具"路由仍由 `mcp_usage_guide` 提供。

**给 AI 的指令建议**（让工具用得更准）：
- 直接把本文档的"意图 → 工具路由表"贴进系统提示词，或告诉模型"先调用 `mcp_usage_guide` 再决定用哪个工具"；
- 强调 ID 约定：服务器 `serverId` 来自 `ssh_list_servers`，数据库 `datasourceId` 来自 `datasource_list`；
- 强调易混点：`ssh_test_connection`=SSH 连通性，`datasource_test_connection`=数据库/Redis 连通性；`ssh_execute_command`=Shell，`sql_query/sql_execute`=通用数据库 SQL（`mysql_*` / `postgres_*` 为兼容别名），`redis_read/redis_execute`=Redis 命令（写操作需桌面审批）；
- 敏感命令/SQL 会弹确认（桌面 + CLI 双通道），超时（默认 45s）返回 `status: "approval_timeout"`、拒绝返回 `"rejected"`、通道不可用返回 `"approval_unavailable"`；都不要重试轰炸。

**运行前提**：配置文件 `config.json`（本 App 中维护的服务器/数据源/安全策略）、审计库 `audit.db` 与 `logs` 均位于当前**数据目录**（默认 `%APPDATA%\LitSSH`，例如默认 `%APPDATA%\LitSSH\config.json` / `audit.db` / `logs`；若在 App「设置 → 存储维护 → 存储统计」修改过数据目录，则整体跟随 `<数据目录>`，锚点 `%APPDATA%\LitSSH\data-root.json` 自动定位）。

### 工具分组（按部署裁剪）

`config.json` 的 `tools.enabledGroups` 可只暴露部分工具，降低 AI 上下文占用与误选。留空 / 不写 = 全部启用；写 `["all"]` = 全部；写 `["none"]` = 全部停用（AI 将看不到任何工具）；分组名大小写不敏感，未知分组会被忽略并在启动日志告警。桌面 App 菜单 **配置 → 工具分组设置** 可图形化勾选。

```json
{ "tools": { "enabledGroups": ["ssh", "command", "datasource", "mysql", "guide"] } }
```

| 分组键 | 中文名 | 包含的工具 |
|--------|--------|-----------|
| `ssh` | SSH 服务器 | `ssh_list_servers`、`ssh_test_connection`、`ssh_snapshot_get`、`ssh_snapshot_refresh` |
| `command` | 命令执行 | `ssh_execute_command`、`ssh_execute_fleet`、`ssh_execute_sudo`、`ssh_get_sudo_status` |
| `fileTransfer` | 文件传输 | `ssh_upload`、`ssh_download`、`ssh_list_files` |
| `datasource` | 数据源 | `datasource_list`、`datasource_test_connection`、`sql_query`、`sql_execute` |
| `mysql` | MySQL 执行（兼容别名） | `mysql_query`、`mysql_execute` |
| `postgres` | PostgreSQL 执行（兼容别名） | `postgres_query`、`postgres_execute` |
| `redis` | Redis | `redis_read`、`redis_execute`、`redis_diagnostics` |
| `docker` | Docker 容器 | `docker_query`、`docker_restart`、`docker_exec` |
| `service` | systemd 服务 | `service_query`、`service_restart` |
| `log` | 日志文件 | `log_query` |
| `java` | JVM 诊断 | `java_processes`、`java_diagnostics` |
| `topology` | 拓扑 | `topology_query`、`topology_history`、`topology_discover` |
| `app` | 应用体检 | `app_health_snapshot` |
| `jobs` | 长任务 | `job_start`、`job_status`、`job_result`、`job_events`、`job_cancel`、`job_list` |
| `guide` | 指南/自检 | `mcp_usage_guide`、`mcp_self_check` |

> 注意：只启用 `mysql`/`redis` 而不启用 `datasource` 时，AI 将没有 `datasource_list` 来获取 `datasourceId`（启动日志会给出告警）。

### 工具命名约定

所有工具名遵循 **`<域>_<动作>[_<对象>]`** 的小写 snake_case。域前缀让工具在 `tools/list` 中按域聚类，便于 AI 路由与人工查找：

| 域 | 前缀 | 覆盖范围 |
|----|------|---------|
| SSH 服务器 | `ssh_` | 服务器列表 / 状态 / 连通性 / 整机快照 / 命令执行（含 sudo）/ 文件传输 / 命令历史 |
| 数据源 | `datasource_` | 数据源列表 / 连通性 / SQL 与 Redis 审计历史 |
| MySQL | `mysql_` | 只读查询 / 写执行 / 执行计划 / 整体诊断 |
| PostgreSQL | `postgres_` | 只读查询 / 写执行 / 执行计划 / 整体诊断 |
| Redis | `redis_` | 只读命令 / 写命令 / 整体诊断 |
| Docker | `docker_` | 容器列表 / 日志 / 详情 / 资源 / 镜像 / 重启 / exec |
| systemd | `service_` | 服务状态 / 列表 / 重启 / journalctl 日志 |
| 日志文件 | `log_` | 读取尾部 / 关键字检索（受白名单约束） |
| JVM | `java_` | 进程列表 / 线程栈 / 堆与GC / JVM信息 |
| 拓扑 | `topology_` | 拓扑总览 / 资产依赖 / 自动发现 / 搜索 / 邻域 / 链路 / 影响面 / 证据解释 / 时间线 / 快照 Diff |
| 应用 | `app_` | 跨服务器+数据源的一键体检快照 |
| 长任务 | `job_` | 启动 / 状态 / 结果 / 事件续读 / 取消 / 列表 |
| MCP 自身 | `mcp_` | 使用指南 / 自检 |

- 规范动词：`list` / `get` / `test` / `execute` / `read` / `query` / `explain` / `upload` / `download` / `discover` / `diagnostics`。
- **禁止无域通用名**（如 `health_check`、`test_connection`），一律带域前缀。
- 新增工具必须遵循本约定，并同步本文件顶部列出的三处。

### 意图 → 工具路由表

选工具的第一原则：**按用户意图路由，并注意 SSH 侧与数据库侧的易混工具**。

| 用户问法 | 使用工具 | 不要用 |
|---------|---------|--------|
| 有哪些服务器 / SSH服务器列表 / 连了哪些机器 | `ssh_list_servers` | ~~datasource_list~~（那是数据库） |
| 某台服务器的状态 / SSH能不能连上 / 测试服务器连接 | `ssh_test_connection` | ~~datasource_test_connection~~（那是数据库） |
| 服务器整体态势 / 资源占用(CPU/内存/磁盘/负载) / 端口进程服务 / Docker 容器 / 证书到期 / systemd健康 / 安全巡检 | `ssh_snapshot_get`（先查已存快照）; 需最新数据用 `ssh_snapshot_refresh` | 不要为看态势反复拼 `ssh_execute_command` |
| 在服务器上执行命令 | `ssh_execute_command` | |
| 权限不足 / 需要root执行 | `ssh_execute_sudo` | 不要等失败再提权，主动判断 |
| 服务器上有哪些文件 / 看目录 | `ssh_list_files` | |
| 这台机器能不能sudo / 有没有配置提权 | `ssh_get_sudo_status` | |
| 上传/下载文件 | `ssh_upload` / `ssh_download` | |
| **有哪些数据库 / 数据库列表 / 数据库配置信息** | `datasource_list` | ~~ssh_list_servers~~（那是SSH） |
| **数据库能不能连上 / 测试数据库连接 / 数据库连不上** | `datasource_test_connection` | ~~ssh_test_connection~~（那是SSH） |
| 通用数据库查数据 / 看表结构 / 执行计划（不限类型） | `sql_query`（action=query / explain） | |
| 通用数据库体检（不限类型，不支持的类型返回 `unsupported`） | `sql_query`（action=diagnostics） | |
| 远程 SQLite 只读分析（本机或 SSH 文件） | `sql_query` | `sql_execute` 返回 `unsupported_type` |
| 通用数据库改数据 / 建表（MySQL / PostgreSQL / SQL Server） | `sql_execute` | SQLite 本期只读，返回 `unsupported_type` |
| MySQL服务正不正常 / 数据库为什么慢 / 连接数暴涨 | `mysql_query`（action=diagnostics，先做整体诊断） | |
| 查数据 / 看表结构 / 建表语句 / 查processlist | `mysql_query`（action=query） | |
| 改数据 / 建表 / 加字段 / 清数据 | `mysql_execute` | |
| 这条SQL为什么慢 / 执行计划 | `mysql_query`（action=explain） | |
| PostgreSQL正不正常 / PG为什么慢 / 连接数暴涨 | `postgres_query`（action=diagnostics，先做整体诊断） | |
| PG查数据 / 看表结构 | `postgres_query`（action=query） | |
| PG改数据 / 建表 / 加字段 | `postgres_execute` | |
| PG这条SQL为什么慢 / 执行计划 | `postgres_query`（action=explain） | |
| Redis正不正常 / 缓存为什么慢 / 内存涨 / 命中率低 / 卡 | `redis_diagnostics`（先做整体诊断） | |
| 查缓存 / 读key / 看集合内容 / 慢日志 | `redis_read` | ~~redis_execute~~（那是写） |
| 写缓存 / 删key / 设过期时间 / 改Redis配置 / 踢客户端 | `redis_execute`（弹桌面确认） | ~~redis_read~~（只读，非白名单会拒绝） |
| 清库/关服/换主从/阻塞类Redis命令 | 任何工具都返回 `blocked`（不会执行） | 不要改写绕过 |
| 有哪些容器 / 容器状态 / 容器端口 | `docker_query`（action=ps） | |
| 看某容器日志 / 容器起不来 | `docker_query`（action=logs） | |
| 容器配置 / 环境变量 / 挂载 / 网络 | `docker_query`（action=inspect） | |
| 容器占CPU/内存 | `docker_query`（action=stats） | |
| 镜像列表 / 版本 / 磁盘占用 | `docker_query`（action=images） | |
| 重启容器 / 容器内执行命令 | `docker_restart` / `docker_exec`（需人工确认） | |
| 服务状态 / 服务起没起 / 服务退出码 | `service_query`（action=status） | |
| 有哪些服务 / 找服务名 | `service_query`（action=list） | |
| 重启服务 | `service_restart`（需人工确认） | ~~docker_restart~~（那是容器） |
| 服务日志 / journalctl | `service_query`（action=logs） | ~~docker_query(action=logs)~~（那是容器） |
| 看日志文件尾部 | `log_query`（action=tail） | ~~ssh_execute_command~~（不要自己拼 tail） |
| 日志里搜错误/关键字 | `log_query`（action=grep） | |
| 不知道日志路径 / 找最近日志文件 | `log_query`（action=find，先发现再读） | |
| 有哪些Java进程 / 应用pid | `java_processes`（可传 appId 过滤） | |
| 线程栈 / 死锁 / CPU飙高 / 线程池满 | `java_diagnostics`（action=threads） | |
| 堆内存 / 频繁GC / OOM | `java_diagnostics`（action=heap） | |
| JVM版本 / 运行时长 | `java_diagnostics`（action=info） | |
| 某应用整体体检(跨服务器+数据库) | `app_health_snapshot` | 先看它再下钻 |
| 系统架构 / 拓扑 / 应用部署在哪 / 依赖关系 | `topology_query`（action=overview） | 一次返回人工主图 |
| 某资产的上下游依赖 | `topology_query`（action=dependencies） | 返回所在服务器与依赖数据源 |
| 不知道资产 ID / 按名称或端口找资产 | `topology_query`（action=search） | 先拿到精确 ID 再用其它图工具 |
| 看某资产周围连了谁 | `topology_query`（action=neighbors） | 入边+出边，可多跳 |
| 两个资产之间怎么走（应用→数据源/服务器） | `topology_query`（action=path） | 有向路径；无路径会说明原因 |
| 机器/数据库变更影响谁 | `topology_query`（action=impact） | 反向多跳影响面（爆炸半径） |
| 为什么认为 A 依赖 B / 证据是否过期 | `topology_query`（action=explain） | 来源/证据/末次发现/冲突原因 |
| 某台机器最近新增或消失了哪些服务/端口 | `topology_history`（action=timeline） | 按快照历史重放并标出增量 |
| 两次快照之间具体变了什么 | `topology_history`（action=diff） | 默认比较最近两次快照 |
| 用户只给 URL，定位应用/服务器/日志 | `topology_query`（action=resolve_url, url=...）或 `log_query(url=...)` | 按人工应用 URL 解析入口/后端/运行环境 |
| 拓扑缺失或过期 | `topology_discover`；多机全量扫描建议 `job_start(operation=topology_discover)` | 长任务可逐个服务器看进度 |
| 多机在线状态 / 端口↔进程 / Docker / Jenkins | `job_start(operation=fleet_inventory)` | `refresh=true` 会先重采快照 |
| 多机扫描/长任务不想阻塞等待 | `job_start` → `job_status` / `job_result` / `job_events` | 断连后可用 `fromSeq` 续读事件 |
| 停止后台长任务 / 看任务是否在跑 | `job_cancel` / `job_list` | 取消后已产生的事件与证据保留 |
| 不确定用哪个 | `mcp_usage_guide`（返回内置使用指南） | |
| MCP是否正常 / 工具用不了 / 自检 | `mcp_self_check` | |

### ID 获取约定

- 数据库类工具的 `datasourceId` → 用 `datasource_list` 获取（也接受数据源名称）；
- SSH 类工具的 `serverId` → 用 `ssh_list_servers` 获取（也接受服务器名称/主机名）；
- 拓扑工具的 `assetId` → `ssh:xx` / `ds:xx` / `app:xx` 前缀格式，也接受纯 ID 或名称。

> **多服务器防呆**：`serverId`/`datasourceId` 支持 ID、名称、主机名，但**若名称或主机名匹配到多台目标，工具会返回 `server_ambiguous` / `datasource_ambiguous` 并拒绝执行**（精确 ID 优先），绝不静默猜测——避免在错误的机器上执行命令。各工具返回都回显 `serverId`/`serverName`/`host`（数据源为 `datasourceId`/`name`/`host`），人工审批弹窗/CLI 待决文件显示 `名称(用户@主机:端口)`，便于核对真实目标。

### 通用约定

- 所有返回均为 JSON；**除 `mcp_usage_guide`（使用指南文档）外，全部工具均提供结构化输出**（MCP `structuredContent` + `outputSchema`），并同时保留等价的 text(JSON)（向后兼容）。注意：`ssh_list_servers`/`datasource_list`/`*_history` 等由裸数组改为 `{ success, count, ... }` 包裹；`ssh_execute_command` 等命令类返回 `output`/`error`（非 stdout/stderr）；字段统一 camelCase；
- 成功/失败统一以 `success` 字段为主，配合 `status` 细分错误类型。常见 `status`：`blocked`（命中禁止规则，**不要重试**）、`rejected`（用户拒绝）、`approval_timeout`（审批超时）、`approval_unavailable`（审批通道不可用，如无桌面且未启用 CLI）、`path_not_allowed`、`file_transfer_disabled`、`file_not_found`、`file_too_large`、`*_not_found`（ID 不存在，错误里会回显可用 ID）、`readonly_statement`（只读语句用错写工具）、`not_readonly_statement`（写语句用错只读工具）、`not_readonly`（Redis 非只读命令用错 `redis_read`）、`job_not_found`（任务不存在或不属于当前用户）、`unknown_operation`（job_start 的 operation 未注册）、`sudo_not_configured`、`auth_failed`、`host_key_mismatch`（主机密钥变化，可能是安全事件，先人工核对指纹）、`timeout`、`rate_limited`（被限流，应退避重试）、`connection_error`；
- `serverId` / `datasourceId` 支持 **ID / 名称 / 主机名**（忽略大小写）三种写法；传错时错误信息回显可用 ID；
- 命令输出超过 2 万字符会被截断并置 `truncated: true`、`outputChars` 记录原始长度；审计库中单条结果截断到 4000 字符；
- 敏感操作（敏感命令、敏感 SQL、Redis 写命令、文件传输）需人工确认，默认同时启用**桌面弹窗 + CLI 带外审批**两条通道（`security.approval.channels`，默认 `["desktop","cli"]`，超时默认 45 秒）；AI 侧表现为 `status: "rejected"` / `"approval_timeout"` / `"approval_unavailable"`；桌面弹窗可勾选放行范围（默认仅本次；「本轮次内放行该工具」到下一条用户消息自动失效、恢复正常审批；「整个会话放行该工具（不建议）」到连接断开为止）；第一期 Redis 写命令**一律**确认（不按敏感度分级）；**审批模式**（`security.approval.mode`）：`manual`（默认，所有触发审批的操作都需人工确认）、`auto-approve`（危险：所有触发审批的操作自动放行）、`auto-reject`（触发审批时直接拒绝），可在桌面 App「安全设置 → 审批模式」切换；三种模式都**不影响**被命令过滤器硬拒绝（`blocked`）的操作；
- 每个工具带 MCP 注解 `ReadOnly` / `Destructive` / `Idempotent` / `OpenWorld`，只读工具与破坏性工具易于在客户端区分；
- **只读模式**（`agent.readOnly`）除 `ReadOnly=true` 的工具外，额外放行 `ssh_snapshot_refresh` / `topology_discover` 这类**只写本地缓存、远端仅执行固定只读命令**的安全探测；任意命令（`ssh_execute_*`）、服务/Docker 变更、上传下载等仍被隐藏；
- 工具名遵循「工具命名约定」（`<域>_<动作>[_<对象>]`）；
- 任何工具的入参、出参都**不包含密码**；
- 所有操作都会写入本机审计库 `<数据目录>\audit.db`（默认 `%APPDATA%\LitSSH\audit.db`；既是**操作日志**也是**审计日志**）：命令/SQL 执行、审批与拦截、只读探测（连接测试/列目录）、列表元数据（列服务器/数据源/拓扑）、文件传输。每条记录带 `sessionId`（哪个客户端/哪次连接）、`tool`（哪个 MCP 工具产生）、`category`（`exec`/`gate`/`probe`/`meta`/`transfer`）与 `decision`（Gate 类的审批决策：`manual-approved`/`manual-rejected`/`auto-approve`/`auto-reject`/`timeout`/`unavailable`/`blocked`），这些字段都**参与哈希链防篡改**（改动会导致完整性校验失败）；当前会话 ID 可用 `mcp_self_check` 查看，历史工具支持 `sessionId` / `tool` / `category` 过滤；MCP 运行日志在 `%APPDATA%\LitSSH\logs`。

## SSH 服务器组（ssh）

### `ssh_list_servers`
- **参数**：无
- **返回**：`{ success, count, servers: [...] }`，每项含 `id/name/host/port/internalHost/internalPort/proxyJumpServerId/username/authType/description/tags/lastConnectedAt/canExec`（**无密码**）；`internalHost`/`internalPort` 是服务器配置中可选的内网访问地址与端口（未配置时为 null），可用于关联“公网 SSH 入口 → 内网数据库/应用”；`canExec` 为当前调用者是否具备该目标的 exec 权限（供批量变更 plan 预检，不执行命令）
- **说明**：**已禁用的服务器不会出现在本列表中**。服务器一旦禁用：① 不出现在 `ssh_list_servers`；② 任何按服务器标识解析的工具（`ssh_*` / `docker_*` / `service_*` / `log_*` / `java_*` / 应用与文件等）都返回 `server_disabled` 并拒绝执行；③ 资产拓扑中该服务器不可建链/连接；④ 拓扑自动发现跳过它。需在桌面 App 的「服务器编辑」里取消勾选“禁用”并保存后恢复。Web 强制模式下还只返回当前用户命中 `read` 白名单的 `ssh:<id>`；桌面未启用强制时保持全量。

### `ssh_test_connection`
- **参数**：`serverId` — 服务器标识（ID/名称/主机名）
- **返回**：`{ success, status, errorKind, serverId, name, durationMs, error }`
- **说明**：只测 SSH 连通性并区分失败根因（`auth_failed`/`host_key_mismatch`/`timeout`/`connection_error`）；测数据库请用 `datasource_test_connection`

### `ssh_snapshot_get`

> 新增 `accounts` 维度：账号、密码状态、authorized_keys 指纹、最近登录、失败登录与风险发现。`nginx_tls` 新增 `serverType`/`version`/`configHash`/`configFallback`。
>
> `section="accounts"` 默认返回 `summary` + `riskyUsers`/`privilegedUsers`/`loginUsers`/`keyUsers` + 风险 findings；完整 `users`/`authorizedKeys` 用 `detail="full"`。大结果落盘后 JSON 会自动 pretty-print；可用 `spill(action="json", path="data.sections.resource")` 结构化读取，或 `spill(action="grep")` 搜索。
- **参数**：`serverId`（服务器标识）、`snapshotId`（可选，取某一份历史快照；不传取该服务器**最新一份**）、`section`（可选，只取某维度完整数据：`resource`/`portmap`/`docker`/`nginx_tls`/`systemd`/`accounts`/`security`；不传返回概览）、`key`（可选，配合 `section` 下钻到具体指标，点路径支持数组下标且忽略大小写，如 `userManager.summary` / `disks.0.usedPercent` / `sudoGrants`；未命中时返回 `error` 与该层可用键列表 `availableKeys`）、`detail`（可选，`summary` 默认 / `full` 取全部完整数据）
- **返回**：`{ success, status, hint, serverId, serverName, host, snapshotId, state, createdAt, completedAt, durationMs, escalation, collectorVersion, data, events, recent }`
  - **视图（重要）**：`data.view` = `summary`（默认）/`section`/`key`/`full`。**默认 `summary` 不返回各维度完整 `data`**，只给每个 section 的 `status`/`durationMs`/`error`/`note`/`dataChars` 与 `headline`（关键指标，如 resource 的负载/内存/磁盘/top 进程/告警、portmap 的计数、docker/nginx/systemd/security 的概要），并附 `hint` 提示按需拉取——这样避免把 >15 万字符一次性塞进上下文。**需要某维度完整数据用 `section="portmap"` 等**（含该维度完整 `data`，超长数组/字符串仍会压缩并提示）；**只关心单个指标用 `section` + `key` 下钻**（`view=key`，只回 `{ section, key, value }`，输出最小，如查用户级服务 `section="systemd", key="userManager"`、查 sudo 授权 `section="security", key="sudoGrants"`）；**`detail="full"` 才返回全部完整数据**（较大）。
  - `data`：`{ view, collectorVersion, elevated, sections }`，`sections` 按采集维度分组：`resource`（资源态势：负载/内存/磁盘/CPU/OS/内核/主机名/IP + **阈值告警 `warnings`/`riskLevel`**（内存/swap/磁盘/负载）+ **`topByCpu`/`topByMemory`** top 进程 含 pid/用户/CPU%/内存%/RSS/命令行）、`portmap`（端口↔进程↔用户↔服务三元组 + **程序路径 `exe`** + **完整启动命令行 `cmdline`**，含 TCP/UDP、双栈；Unix socket 分 `unixSockets`(系统级) 与 `unixSocketsDesktop`(桌面/用户会话，默认折叠)）、`docker`（守护进程概览：版本/容器与镜像数/存储驱动 + 容器清单 名称/镜像/状态/端口 + 运行容器资源 CPU/内存/网络/块IO/PIDs；未装 docker 为 `skipped`）、`nginx_tls`（**完整有效配置 `effectiveConfig`（`nginx -T` 展开 include）+ 域名列表 `domains`（每个域名是否 `ssl`、监听端口、关联证书到期/SAN）+ 站点/证书明细**）、`systemd`（单元健康聚合/失败清单 + **`userManager`**：登录用户 `systemctl --user` 的用户级 service（active/enabled）、`Linger` 开机自启、crontab `@reboot` 兜底；无 user manager 时 `available=false`）、`accounts`（账号/密码状态/特权组/authorized_keys 指纹/最近登录/失败登录/风险发现；默认摘要，`detail="full"` 取完整用户与公钥清单）、`security`（安全巡检：`ssh` 有效配置、`firewall`（ufw/firewalld/iptables）、`fail2ban`、`mysql` 匿名账户/远程 root/**可远程登录的高权账户（`SHOW GRANTS` 判定）**、`exposedHighRiskPorts`、系统空口令账户、sudoers NOPASSWD、**结构化 `sudoGrants`（`sudo -n -l` 枚举当前用户免密授权，含主体/目标用户/命令/类别/风险/是否限定实例）**，并汇总为 `findings[]`（severity/id/title/detail/evidence）与 `summary` 计数。**MySQL 账户核查优先用"与该服务器匹配的已配置 MySQL 数据源凭据"查询 `mysql.user`**（匹配规则：数据源 Host 为回环且其 SSH 隧道服务器 == 本服务器，或数据源 Host == 本服务器 host/本机 IP）；该账号需拥有 `mysql.*` 的 SELECT 权限（不要求是 root），否则 `mysql.checked=false` 并在 `reason` 说明（不会误判为安全）；无匹配数据源时回退到免密 best-effort）；每个 section 含 `status`（`ok`/`degraded`/`skipped`/`failed`）、`durationMs`、`error`、`note`、`data`
  - `events`：该份快照的采集事件流水（`started`/`collector_started`/`collector_completed`/`collector_failed`/`collector_skipped`/`completed`/`failed`，含每步耗时与失败原因）
  - `recent`：该服务器最近 10 份快照的轻量摘要（`id`/`state`/`createdAt`/`durationMs`/`error`），用于一眼看历史与后续趋势
- **说明**：快照持久化在本机独立库 `<数据目录>\snapshots.db`（默认 `%APPDATA%\LitSSH\snapshots.db`，与审计库分离，便于独立备份/清理）。**默认只读本地已存快照，不连服务器**；从未生成过返回 `status=snapshot_not_found` 并提示用 `ssh_snapshot_refresh` 生成首份。**降级采集**（section `status=degraded` 并给 `note`）：未提权或缺权限时 `portmap` 的属主/服务归属、`security` 的系统空口令/MySQL 账户可能缺失；`docker`/`nginx_tls`/`systemd` 环境不具备时对应 section `status=skipped`。**排查服务器问题优先用本工具**（一次拿全整机态势，比逐条拼命令全面稳定）。

### `ssh_snapshot_refresh`
- **参数**：`serverId` — 服务器标识；`section` / `key` / `detail`（可选，同 `ssh_snapshot_get`，默认返回概览）；`force`（可选，默认 false）；`profile`（可选，`quick` = resource+portmap+systemd+security，`full` = 全部，默认 full）；`sections`（可选，逗号分隔，显式指定采集维度并覆盖 profile）
- **返回**：同 `ssh_snapshot_get` 的结构（默认 `data.view=summary` 概览，可用 `section` 取单维度、`section`+`key` 下钻单指标、`detail="full"` 取完整）；成功 `status=succeeded`，失败 `status=failed`（并保留已采集到的部分 section 与失败事件，便于排障）；**节流**：距上次**成功**快照小于 `snapshot.minRefreshIntervalSeconds`（默认 60s）且未传 `force=true` 时，**直接返回已有快照**并置 `status=fresh`（`hint` 说明剩余间隔），不重新采集——避免同一任务内反复全量刷新。
- **说明**：**重新采集**整机快照（与 `ssh_snapshot_get` 同一套 data 结构）。**耗时较长**（典型 10~30 秒，弱网更久），工具描述已明确提示。**单飞限流**：同一服务器同时只允许一个快照在采集中，重复调用立即返回 `status=snapshot_in_progress`（含进行中的 `snapshotId`），不会排队或重复采集——此时应改用 `ssh_snapshot_get` 稍后查询。**失败也落库**：连接失败/超时/取消都会把该份快照记为 `failed` 并写入 `error` 与事件；`security` 兼容性上，采集命令均为**内置固定只读命令**，但仍受命令过滤器 `Blocked` 规则约束。 **授权级别**：登记为 **read**（远端仅固定只读采集命令、仅写本地快照缓存，与 Agent 只读模式放行语义一致），Web 强制授权模式下 read 用户可刷新快照，且不占目标写锁。
- **提权**：由 `config.json` 的 `snapshot.useSudo`（默认 `true`）与该服务器 `SudoType` 共同决定；开启且已配置提权时自动以 sudo/su 执行（`portmap` 可见 root 进程属主与 systemd 服务名、`nginx_tls` 可读 root-only 证书目录），**不逐次弹审批**；提权失败（未授权/密码错误）自动回退普通账号，快照标记 degraded 而非失败。设置 `snapshot.useSudo=false` 可完全禁止快照提权。例外：`systemd.userManager`（`systemctl --user`）与 `security.sudoGrants`（`sudo -n -l`）**固定以登录用户执行、不受 useSudo 影响**——提权后会查到 root 的 user manager / 列出 root 权限，结果失真。
- **长任务**：单台后台采集用 `job_start(operation="ssh_snapshot_refresh", argumentsObject={"serverId":"...","force":true})`；多台批量刷新用 `job_start(operation="fleet_snapshot_refresh", argumentsObject={"serverIds":"...","force":true})`；结果用 `job_result` 取，事件用 `job_events` 断点续读。
- **保留**：每台服务器保留最近 `snapshot.retentionPerServer` 份（默认 30，`0`=不限），超出时按时间裁剪并级联清理其事件。
- **accounts 隐私**：`snapshot.collectAccounts` / `snapshot.collectAuthorizedKeys` / `snapshot.collectLoginHistory` 默认均 `true`；关闭公钥或登录历史可减少敏感数据与快照体积。
- **按需取配置**：`section="nginx_tls"` 默认省略完整 `effectiveConfig`，保留 `configHash`/`configPreview`/sites/domains/certificates；完整配置用 `detail="full"`。
- **nginx 配置外置**：`snapshot.storeEffectiveConfig` 默认 `false`，完整 `nginx -T` 写入 `snapshots.db` 的 `NginxConfigs` 表（按 `serverId` + `configHash` 去重）；`detail="full"` 时按 hash 自动回填，不再重复占用每份快照的 DataJson。

### `ssh_snapshot_diff`
- **参数**：`serverId`、`fromSnapshotId`（可选，起始快照）、`toSnapshotId`（可选，目标快照）；都不传时自动取最近两条成功快照。
- **返回**：`{ success, status, error, serverId, serverName, fromSnapshotId, toSnapshotId, fromCreatedAt, toCreatedAt, changes }`
- **changes**：
  - `accounts`：`addedUsers` / `removedUsers` / `passwordStatusChanged` / `riskChanged` / `addedAuthorizedKeys` / `removedAuthorizedKeys`
  - `ports`：`added` / `removed`
  - `services`：`newlyFailed` / `recovered`
  - `docker`：`added` / `removed` / `stateChanged`
  - `nginx`：`configChanged` / `fromConfigHash` / `toConfigHash` / `addedDomains` / `removedDomains`
- **说明**：只读；用于“对比上次巡检/发布前后有什么变化”，不重新采集。

## 命令执行组（command）

### `ssh_execute_command`
- **参数**：`serverId`（服务器标识）、`command`（Shell命令）、`timeoutSeconds`（可选，命令超时秒数，1-3600，默认 60；超时返回 `status=timeout`）、`riskNote`（可选，助手对该操作的风险评估摘要，展示在审批弹窗并标注「助手评估(仅供参考)」；服务端扫描才是权威）
- **领域路由**：Docker/服务/日志文件/Java 诊断场景优先用领域工具（`docker_query`/`service_query`/`log_query`/`java_diagnostics` 等），它们内置安全链路与结构化输出，不要用本工具绕行拼命令。
- **返回**：`{ success, status, reason, error, command, output, truncated, outputChars, exitCode, durationMs }`（`output` 为命令输出，超 2 万字符截断并置 `truncated: true`；被拒绝/禁止时 `status` 为 `rejected`/`blocked`/`approval_timeout`/`approval_unavailable`；脚本扫描硬拒时 `status=blocked`、`reason=blocked_script`）
- **防挂起**：会持续输出/需交互的命令（`tail -f`、`docker logs -f`、`journalctl -f`、`vi/vim/less/top/watch`、普通通道的 `sudo/su`、`ping` 不带 `-c`、`nc/telnet`、`docker exec -it`、`docker attach` 等）**不会执行**，直接返回 `status=blocking_command` 并给出替代写法（如 `tail -n`/`--tail`/`--no-pager`/用 `ssh_execute_sudo`）。启动常驻进程请用 `nohup ... &`/`setsid`/`systemctl`/`docker -d`，不要前台跑。
- **脚本安全门**：识别"执行脚本文件"形态（`bash x.sh`、`python3 /opt/a.py`、`powershell -File a.ps1`、`./x.sh`；`bash -c "…"` 内联形态不走此门）时，执行前先 `cat` 预读远端内容做**服务端规则扫描**（命令过滤规则 + 脚本专用规则：fork炸弹/`curl|sh`/写裸盘/反弹shell/SSH凭据/清历史/crontab等）：命中危险模式**直接 `status=blocked` 不进审批**；扫描报告（结论/命中行/sha256/助手评估）附在审批弹窗，**脚本形态一律需人工同意**（即使命令行本身无敏感词）。探测读取本身写审计（`category=probe`）。脚本专用内置规则可在 `security.scriptRules` 按标签禁用单条或整体关闭，并可追加自定义危险/可疑正则；`trustedScriptHashes` 可按完整 SHA-256 精确内容放行脚本硬拦截，但**仍强制人工审批**。安全设置页可编辑可信脚本哈希，保存后热生效。被硬拦截的返回会附带完整 `full` SHA-256 与“人工核对后在 设置 → 安全设置 → 脚本风险规则 → 可信脚本哈希 添加”的处理提示。
- **安全链路**：挂起/交互拦截 → 黑名单直接拒绝 → 脚本内容扫描(危险硬拒) → 敏感命令/脚本人工确认 → 执行 → 写审计（sudo 提权命令用 `ssh_execute_sudo`）

### `ssh_execute_fleet`
- **参数**：`serverIds`（逗号/空格分隔，最多 maxTargets 台）、`command`（单条非脚本命令）、`concurrency`（1-8，默认 4）、`maxTargets`（1-100，默认 20）、`timeoutSeconds`（单台命令超时 1-3600，默认 60）、`riskNote`（可选，展示在审批弹窗）
- **返回**：`{ success, status, error, command, summary, total, succeeded, failed, items: [{ serverId, serverName, host, success, status, error, output, truncated, exitCode, durationMs }] }`
- **说明**：一次人工审批后在多台服务器执行同一条命令；命令过滤/审批/审计/写互斥仍生效；**不支持脚本文件**（`bash x.sh`/`python3 x.py`/`./x.sh`）和交互/常驻命令；建议先做只读预检并先用 1 台 canary。执行中通过 MCP progress 通知逐台报告 `progress/total` 与 `serverId/serverName/success/error`，供 Agent/桌面面板展示实时进度（Web 入口暂时隐藏）。
- **内置 AI 助手可见性**：桌面/Web 内置 AI 助手默认**隐藏**该工具，批量写请走 `fleet_change`（plan → dry_run → canary → apply → rollback）；外部 MCP 客户端（Claude Desktop / Cursor / Cline 等）仍可直接调用本工具。

### `ssh_execute_sudo`
- **参数**：`serverId`、`command`
- **返回**：同 `ssh_execute_command`，并额外带 `escalation` —— 本次实际提权机制：`direct`（未提权/已是目标用户）、`sudo`、`su`、`auto:sudo`、`auto:su`、`auto:failed`（用于排障与向用户说明“到底用了 sudo 还是 su”）；未配置提权时返回 `status: "sudo_not_configured"`
- **说明**：判断需要 root 权限时**直接用本工具**（无需预检），不要先 `ssh_execute_command` 失败再提权；总是需要人工确认。具体走 `sudo` 还是 `su` 由服务器配置（`SudoType`）决定，工具会自动选择（含 `Auto` 先 sudo 失败回退 su），客户端无需也不应预先判断。
- **脚本安全门**：提权执行脚本文件同样先预读内容做服务端规则扫描，危险模式返回 `status=blocked`，扫描报告附审批弹窗。
- **安全**：返回给客户端的 `output`/`error` 一律把服务器口令（SSH 密码 / 密钥口令 / 提权密码）脱敏为 `******`；任何路径（含异常）都不会把密码暴露给 AI。

### `ssh_get_sudo_status`
- **参数**：`serverId`
- **返回**：`{ success, serverId, serverName, sudoType, sudoUsername, isConfigured, description }`
- **说明**：仅在需要向用户解释"为什么不能提权"时使用

**命令类错误约定**：`{ success: false, error, status, errorKind }`，`status` 可能值：`blocked`、`blocking_command`、`rejected`、`approval_timeout`、`approval_unavailable`、`server_not_found`、`server_disabled`、`sudo_not_configured`、`file_not_found`、`auth_failed`、`host_key_mismatch`、`timeout`、`rate_limited`、`connection_error`、`failed`；`blocked_script`：脚本内容扫描命中危险模式（`ssh_upload_*` 上传扫描为 `status=blocked_script`；`ssh_execute_command`/`ssh_execute_sudo` 执行侧为 `status=blocked` + `reason=blocked_script`）。

## 文件传输组（fileTransfer）

上传/下载受 `fileTransfer.enabled` 开关与 `allowedLocalPaths` / `allowedRemotePaths` 白名单约束（越界返回 `path_not_allowed`，禁用返回 `file_transfer_disabled`），路径会做规范化并拦截 `..` 穿越。**上传源对称约束**（需求 D6）：宿主注入了会话工作目录（`LITSSH_SESSION_WORKSPACE_DIR`）时，上传源还须位于该会话目录之内（与"下载落点限会话目录"对称，`PathGuard` 物理解析防链接逃逸），否则 `path_not_allowed`；共享工作区文件请先复制到会话目录再上传。上传/下载过程中会通过 MCP `notifications/progress` 推送进度（字节数/百分比）。

### `ssh_upload`
- **进度**：多文件时通过 MCP progress notification 逐文件上报（`progress`=已完成文件数、`total`=总文件数、`message`=含 file/remotePath/success/error/bytes/totalBytes 的 JSON），环境搭建大文件传输不再盲等。
- **参数**：`serverId`、`localPaths`（每行一个：文件或目录）、`remoteDirectory`（远程目标目录，须在 `allowedRemotePaths` 内）、`recursive`（默认 false，目录递归子目录）、`maxFiles`（默认 200，1~5000）、`riskNote`（可选，助手风险评估摘要，展示在审批弹窗并标注「助手评估(仅供参考)」）
- **返回**：`{ success, status, error, remoteDirectory, total, succeeded, failed, truncated, files: [...] }`
- **说明**：统一上传入口，单文件/多文件/目录均可用；**用一条 SFTP 连接**批量上传，目录按 `recursive` 展开并保留相对子目录结构；**整批一次人工确认**。

### `ssh_download`
- **进度**：多文件时通过 MCP progress notification 逐文件上报（同 `ssh_upload` 的 JSON 格式）。
- **参数**：`serverId`、`remotePaths`（每行一个：文件或目录）、`localDirectory`（可选，本地目标目录；省略 = 会话工作目录）、`recursive`（默认 false，目录递归，软链接跳过）、`maxFiles`（默认 200，1~5000）
- **返回**：`{ success, status, error, localDirectory, total, succeeded, failed, truncated, totalBytes, durationMs, files: [{ remotePath, localPath, success, size, error }] }`
- **说明**：统一下载入口，单文件/多文件/目录均可用；**用一条 SFTP 连接**批量下载，目录按 `recursive` 展开并跳过软链接；**整批一次人工确认**。

### `ssh_list_files`
- **参数**：`serverId`、`remotePath`（远程目录）
- **返回**：`{ success, status, error, path, count, truncated, files: [{ name, fullName, size, lastModified, isDirectory, isSymbolicLink }] }`
- **说明**：`size` 为可读字符串（如 `"1.5 MB"`）；路径不存在/无权限会返回失败状态而非空列表；条目过多时 `truncated: true`

## 数据源组（datasource）

### `datasource_list`
- **参数**：无
- **返回**：`{ success, count, dataSources: [...] }`，每项含 `id/name/type/host/port/username/defaultDatabase/accessMode/tunnelServerId/tunnelServer/sqliteLocation/remoteServerId/remoteServer/remotePath/description/tags/accessibleFromSshServers/connectedApplications`
- **说明**：**密码永不出现在返回中**；`type` 为 `mysql` / `postgres` / `redis` / `sqlite` / `sqlserver`（按类型使用对应组的工具）；`host/port/username` 可直接用于与应用日志中的连接串比对。远程 SQLite 额外返回 `sqliteLocation=RemoteSsh`、`remoteServerId/remoteServer/remotePath`（远程只读；未授权服务器会隐藏该数据源）。Web 强制模式下只返回命中 `read` 白名单的 `ds:<id>`，并隐藏未授权隧道服务器（`tunnelServerId`/`tunnelServer` 置空）及未授权 `accessibleFromSshServers` 引用；桌面未启用强制时保持全量。

### `datasource_test_connection`
- **参数**：`datasourceId` — 数据源标识（ID/名称，可用 `datasource_list` 列出）
- **返回**：`{ success, status, datasourceId, name, host, port, accessMode, viaTunnelServer, version, durationMs, error }` —— 自动选择直连、SSH 隧道或远程只读 SQLite

## 通用 SQL 工具（datasource）

`sql_query` / `sql_execute` 按数据源 `type` 从驱动注册表自动派发——MySQL / PostgreSQL / SQLite / SQL Server 接入后立即可用，不再按库增加工具。`mysql_*` / `postgres_*` 保留为兼容别名（工具名、参数、返回不变，内部与通用工具共用同一套安全闸门、审批、超时与审计链路）。

**SQLite 远程只读（第一期）**：SQLite 数据源可以是本机文件或远程 SSH 文件。远程模式通过 SSH 在目标机执行 `sqlite3`（要求 3.33+），只读 URI + `query_only`，不下载整库；`sql_query` 可用，`sql_execute` 仍返回 `unsupported_type`。远程库需目标机可读该文件，WAL 活跃写入时可能返回 `database is locked`。表/视图/列/索引/外键元数据有 **30 秒进程内缓存**，外部改表后对象树/数据源 AI 可能短暂滞后；App 工作台「刷新对象」会清空 App 进程缓存，MCP 进程的缓存 30 秒后自然过期。

### `sql_query`（只读）
- **参数**：`datasourceId`（ID/名称）、`action`（`query` / `explain` / `diagnostics`）、`sql`（query/explain 必填）、`maxRows`（query 默认 100，上限 1000）
- **返回**：与 `mysql_query` 相同的 `QueryResultDto`：`{ success, status, datasourceId, name, action, columns, rows, rowCount, truncated, summary, data, durationMs, error }`
- **action**：`query` 执行只读 SQL；`explain` 分析执行计划（方言由驱动处理：MySQL/PG 用 `EXPLAIN`、SQLite 用 `EXPLAIN QUERY PLAN`、SQL Server 用 `SET SHOWPLAN_XML ON` 并在 finally 复位）；`diagnostics` 返回驱动诊断结果，**无诊断实现时返回 `status: "unsupported"`** 而不是空成功
- **限制**：单条语句；写语句、数据修改型 CTE、`EXPLAIN ANALYZE <DML>` 分别返回 `blocked` / `not_readonly_statement`

### `sql_execute`（写操作）
- **参数**：`datasourceId`（ID/名称）、`sql`（单条写 SQL）
- **返回**：与 `mysql_execute` 相同的 `ExecuteResultDto`
- **范围**：MySQL / PostgreSQL / SQL Server 可用（SQL Server 仅 SQL 账号认证）；**SQLite 本期只读（本机或远程 SSH 文件），`sql_execute` 返回 `status: "unsupported_type"`**，需要修改本机文件时请到数据库工作台显式开启写入模式
- **安全链路**：与 `mysql_execute` / `postgres_execute` 完全一致——数据源只读拒绝 → 首关键字只读语句拒绝 → `CheckWrite` 硬拦截 → 敏感语句审批 → 执行 → 全量审计

## MySQL 执行组（mysql）

所有 MySQL 工具都要求先有数据源配置（WPF 界面或 `config.json` 录入），且入参只有 `datasourceId`，**不含账号密码**。工具名与行为保持不变，实现转调通用核心。

### `mysql_query`（只读）
- **参数**：`datasourceId`（ID/名称）、`action`（`query` / `explain` / `diagnostics`）、`sql`（query/explain 必填）、`maxRows`（query 默认 100，上限 1000）
- **返回**：`{ success, status, datasourceId, name, action, columns, rows, rowCount, truncated, summary, data, durationMs, error }`
- **action**：`query` 执行 SELECT/SHOW/EXPLAIN/DESC/WITH；`explain` 分析执行计划；`diagnostics` 返回连接数/慢查询/锁等待/复制/进程列表等整体诊断（`summary` + `data`）
- **限制**：单条语句；非只读语句返回 `status: "blocked"`；**数据修改型 CTE（`WITH ... DELETE/UPDATE/INSERT`）与 `EXPLAIN ANALYZE <DML>`** 会被识别为写操作返回 `status: "not_readonly_statement"`，均提示改用 `mysql_execute`

### `mysql_execute`（写操作）
- **参数**：`datasourceId`（ID/名称）、`sql`（单条 INSERT/UPDATE/DELETE/DDL）
- **返回**：`{ success, status, datasourceId, name, rowsAffected, durationMs, error }`
- **安全链路**：危险语句（DROP/无WHERE的DELETE等）直接拒绝 → 敏感语句人工确认 → 执行 → 全部写审计
- **提示**：只读语句传入会返回 `status: "readonly_statement"`，提示改用 `mysql_query`；数据源只读时返回 `status: "readonly_datasource"`

**MySQL 错误约定**：`{ success: false, status, error }`，`status` 可能值：`datasource_not_found`、`unsupported_type`、`blocked`、`readonly_statement`、`not_readonly_statement`、`readonly_datasource`、`rejected`、`approval_timeout`、`approval_unavailable`、`execute_error`、`query_error`。

## PostgreSQL 执行组（postgres）

所有 PostgreSQL 工具都要求数据源 `type = postgres`（桌面 App"添加数据源"→类型选 PostgreSQL，端口默认 5432），入参只有 `datasourceId`，**不含账号密码**。连接自动选择直连或经 SSH 隧道（复用同一套隧道/限流/密钥校验链路）。仅读/写/敏感过滤与 MySQL 共用同一套 SQL 安全策略。`postgres_*` 为通用 `sql_query` / `sql_execute` 的兼容别名（工具名/参数/返回不变，内部转调通用核心）。

### `postgres_query`（只读）
- **参数**：`datasourceId`（ID/名称）、`action`（`query` / `explain` / `diagnostics`）、`sql`（query/explain 必填）、`maxRows`（query 默认 100，上限 1000）
- **返回**：`{ success, status, datasourceId, name, action, columns, rows, rowCount, truncated, summary, data, durationMs, error }`
- **action**：`query` 执行 SELECT/SHOW/EXPLAIN/WITH；`explain` 分析执行计划；`diagnostics` 返回连接/活动会话/等待锁/复制/缓存命中/死锁等整体诊断（`summary` + `data`）
- **限制**：单条语句；非只读语句返回 `status: "blocked"`；数据修改型 CTE 与 `EXPLAIN ANALYZE <DML>` 返回 `status: "not_readonly_statement"`，提示改用 `postgres_execute`

### `postgres_execute`（写操作）
- **参数**：`datasourceId`（ID/名称）、`sql`（单条 INSERT/UPDATE/DELETE/DDL）
- **返回**：`{ success, status, datasourceId, name, rowsAffected, durationMs, error }`
- **安全链路**：危险语句（DROP/无WHERE的DELETE等）直接拒绝 → 敏感语句人工确认（或按数据源 `WriteApproval=AutoApprove` 放行）→ 执行 → 全部写审计
- **提示**：只读语句传入会返回 `status: "readonly_statement"`；数据源只读时返回 `status: "readonly_datasource"`

**PostgreSQL 错误约定**：`{ success: false, status, error }`，`status` 可能值：`datasource_not_found`、`unsupported_type`、`blocked`、`readonly_statement`、`not_readonly_statement`、`readonly_datasource`、`rejected`、`approval_timeout`、`approval_unavailable`、`execute_error`、`query_error`。

## Redis 组（redis）

所有 Redis 工具都要求数据源 `type = redis`（桌面 App"添加数据源"→类型选 Redis，端口默认 6379），入参只有 `datasourceId`，**不含密码**。连接自动选择直连或经 SSH 隧道（复用 MySQL 的隧道/限流/密钥校验链路），Redis 6+ ACL 用户名填在"用户名"字段，无 ACL 留空（只发 AUTH 密码，密码不会落到跳板机）。命令按内置策略 `RedisCommandPolicy` 分三档：只读白名单 / 写（需审批）/ 禁止（直接拒绝）。

**连接复用与切库**：三个 Redis 工具共用连接缓存（同一「数据源+DB」复用一条连接与 SSH 隧道，空闲 30s 释放），不再每次调用新建连接/隧道。**切库请用 `db` 参数**（0..15，不传用数据源默认库），返回里的 `db` 字段回显实际生效的库；在命令里发 `SELECT` 不可靠（跨调用不保证同一连接）。

### `redis_read`（只读）
- **参数**：`datasourceId`、`command`（只读命令，如 `GET key` / `HGETALL user:1` / `SLOWLOG GET 10`）、`db`（可选，Redis DB 索引 0..15）、`maxItems`（数组返回最大元素数，默认 200，上限 1000）
- **返回**：`{ success, datasourceId, name, command, db, result, truncated, durationMs, accessMode, viaTunnelServer }`；`result` 为**命令结果的 JSON 文本**（标量如 `"hello"`/`42`，数组为 JSON 数组），超长字符串/超大数组会截断（`truncated: true`）
- **限制**：不在只读白名单内的命令返回 `status: "not_readonly"` 并提示改用 `redis_execute`；禁止类命令返回 `status: "blocked"`；`db` 越界返回 `status: "invalid_db"`
- **审计**：只读命令同样写 SQL 审计（`operation = Query`，SQL 列记录命令原文）

### `redis_execute`（写/管理）
- **参数**：`datasourceId`、`command`（如 `SET session:1 'abc' EX 60` / `DEL k` / `HSET user:1 name tom` / `CONFIG SET maxmemory 1gb`；含空格的值用引号包裹）、`db`（可选，Redis DB 索引 0..15）
- **返回**：`{ success, datasourceId, name, command, db, result, durationMs }`（`result` 为命令结果的 JSON 文本）
- **安全链路**：禁止类命令（`SHUTDOWN`/`FLUSHALL`/`FLUSHDB`/`DEBUG`/`SWAPDB`/`REPLICAOF`/`SUBSCRIBE`/`BLPOP`/`MODULE LOAD` 等）直接拒绝 → **其余写操作一律弹桌面确认**（第一期不做敏感度分级，全部要求审批）→ 执行 → 写审计
- **提示**：只读命令传入会返回 `status: "readonly_statement"`，提示改用 `redis_read`

### `redis_diagnostics`
- **参数**：`datasourceId`、`db`（可选，Redis DB 索引 0..15；影响 `DBSIZE` 与 keyspace 摘要所在库）
- **返回**：`{ success, datasourceId, name, summary, data, durationMs, error }` —— 内含 `INFO`（server/memory/clients/stats/keyspace）、`DBSIZE`、`CLIENT LIST`、`SLOWLOG GET`、`CONFIG` 关键项与 keyspace 摘要
- **场景**：用户问"Redis 正不正常 / 缓存为什么慢 / 内存涨 / 命中率低 / 有没有卡"时**优先用它**做整体诊断，再按需下钻

**Redis 错误约定**：`{ success: false, status, error }`，`status` 可能值：`datasource_not_found`、`unsupported_type`、`blocked`、`not_readonly`、`readonly_statement`、`rejected`、`approval_timeout`、`approval_unavailable`、`invalid_command`、`invalid_db`（db 参数越界）、`redis_error`（Redis 返回的错误）、`connection_error`。

## Docker 容器组（docker）

容器工具在目标服务器上执行 `docker` 命令，统一走命令过滤 + 审计；`docker_restart` / `docker_exec` 属敏感操作，需人工确认。容器名会做字符校验（`[A-Za-z0-9][A-Za-z0-9_.-]*`）并单引号转义，避免注入。`docker_exec` 的 `command` 先按 POSIX argv 拆分（支持引号/反斜杠），再逐参数单引号转义，不展开变量、通配符、管道或命令替换；需要 shell 语法时请显式写 `sh -c '...'`，由容器内 shell 执行。

### `docker_query`
- **参数**：`serverId`、`action`（`ps` / `logs` / `inspect` / `stats` / `images`）、`container`（logs/inspect 必填）、`all`（ps，默认 false=仅运行中）、`tail`（logs 默认 200，上限 5000）、`since`（logs 可选，如 `10m` / `2h` / ISO 时间）
- **返回**：`{ success, status, error, serverId, serverName, host, action, count, truncated, containers, output, outputChars, exitCode, durationMs }`
- **action**：`ps` 返回结构化容器列表（`containers`）；`logs`/`inspect`/`stats`/`images` 返回对应 Docker 命令文本（`output`）
- **场景**：容器状态/日志/配置/资源/镜像统一从这里进；重启或容器内执行用 `docker_restart` / `docker_exec`

### `docker_restart`
- **参数**：`serverId`、`container`
- **返回**：同上；**需人工确认**（短暂中断服务）

### `docker_exec`
- **参数**：`serverId`、`container`、`command`（容器内命令，如 `ps -ef`；按 POSIX argv 拆分并逐参数转义，不展开变量/通配符/管道，需要 shell 语法用 `sh -c '...'`）
- **返回**：同上；**需人工确认**
- **错误约定**：`{ success: false, status, error }`，`status` 可能值：`invalid_container`、`invalid_argument`（命令为空/引号未闭合/含换行）、`blocked`、`rejected`、`approval_timeout`、`approval_unavailable`、`server_not_found`、`server_disabled`、`connection_error`、`failed`

## systemd 服务组（service）

`service_*` 封装 `systemctl` / `journalctl`，服务名会做字符校验并单引号转义。`service_restart` 需人工确认。

### `service_query`
- **参数**：`serverId`、`action`（`list` / `status` / `logs`）、`service`（status/logs 必填）、`pattern`（list 可选）、`lines`（logs 默认 200，上限 5000）、`since`（logs 可选）
- **返回**：`{ success, status, error, output, truncated, outputChars, exitCode, durationMs }`
- **说明**：统一 systemd 只读查询入口；`list` 列出服务单元，`status` 查看状态，`logs` 读取 journal。

### `service_restart`
- **参数**：`serverId`、`service`
- **返回**：同上；**需人工确认**

## 日志文件组（log）

读取远端日志文件，**路径必须在 `security.logs.allowedPaths` 白名单内**（防止读取 `/etc/shadow` 等敏感文件），越界返回 `path_not_allowed`。单次行数受 `security.logs.maxLines` 限制。`tail`/`grep` 的路径可**直接传 `path`**，也可**传 `appId`**（用应用管理里配置的日志路径，须同时在该应用填「日志路径」）；两者都不确定时先用 `find` 发现。

### `log_query`
- **参数**：`serverId`（可选；提供 `url` 时可省略）、`action`（`tail` / `grep` / `find`）、`path`（日志绝对路径；tail/grep 与 `appId` 二选一；find 时可选搜索目录）、`appId`（tail/grep 用其配置的日志路径）、`url`（可选；按访问 URL 自动解析应用/服务器，与 `serverId` 二选一，多个后端时需同时传 `appId`）、`pattern`（grep 关键字/正则）、`lines`（tail 默认 200）、`ignoreCase`（grep 默认 true）、`maxMatches`（grep 默认 200，上限 2000）、`minutes`（find 默认 1440）、`maxResults`（find 默认 100，上限 500）
- **返回**：`{ success, status, error, serverId, serverName, host, action, path, pattern, count, truncated, lines: [...], files: [{ path, modifiedAt }] }`
- **说明**：`tail` 返回尾部行，`grep` 返回带行号的匹配行（无匹配 `success: true, count: 0`），`find` 返回按修改时间倒序的候选文件。传 `url` 时先用人工应用 URL 解析到落地应用和服务器；多个后端命中时返回 `url_ambiguous`，需再传 `appId`。
- **错误约定**：`path_required`（未给 path/appId）、`log_path_not_configured`（应用没配日志路径）、`log_path_ambiguous`（应用配了多个可用路径，请用 `path` 指定）、`path_not_allowed`、`url_not_found`、`url_ambiguous`、`runtime_not_resolved`、`server_required`

## JVM 诊断组（java）

`java_*` 通过 `ps` / `jstack` / `jcmd` / `jstat` 读取 JVM 状态，均为只读；`pid` 会做数字校验。需目标机安装 JDK（`jstack`/`jcmd`/`jstat`）。`java_diagnostics` 可传 `pid`，也可传 `appId` 自动解析该应用的 Java 进程（按应用名/容器名匹配；0 个返回 `pid_not_found`，多个返回 `pid_ambiguous`，不静默猜）。

### `java_processes`
- **参数**：`serverId`、`appId`（可选，只看某应用的 Java 进程）
- **返回**：`{ success, status, error, serverId, serverName, host, count, processes: [{ pid, elapsed, cpu, mem, command }] }`
- **场景**：先拿到应用 pid，再做线程/堆分析

### `java_diagnostics`
- **参数**：`serverId`、`action`（`threads` / `heap` / `info`）、`pid` 或 `appId`（二选一）
- **返回**：文本结果（`threads`=`jstack -l <pid>`；`heap`=`jcmd <pid> GC.heap_info` + `jstat -gcutil`；`info`=`jcmd <pid> VM.version` / `VM.uptime`）
- **说明**：统一 Java 诊断入口。

## 拓扑组（topology）

> Web 强制模式：无目标的全局拓扑查询 `topology_query`（含 overview/resolve_url）仅管理员可用，普通成员调用返回 `authorization_denied`；`topology_discover` / `topology_history` 按其 `serverId` 做目标授权校验。桌面未启用强制时不受影响。

### `topology_discover`
- **参数**：`serverIds`（可选，逗号分隔，留空扫描全部）、`searchPaths`（可选，空格分隔；仅允许 `security.discovery.allowedSearchPaths` 内的路径，留空时使用该白名单）
- **返回**：`{ success, result: { scannedServers, newEdges, javaProcesses, dockerContainers, unmatchedMysqlClients, unmatchedEndpoints, duplicateCandidates, identityCount, identityConflicts, errors, notes } }` —— 采集服务器发现证据与配置建议；**不修改人工配置拓扑主图**。`newEdges` 为发现草稿/证据边，不是已写入的图边。越界路径返回 `{ success: false, status: "path_not_allowed", error }`；已有发现在执行时返回 `{ success: false, status: "discovery_in_progress", error }`（自动发现做了节流，同一时间只跑一个）
- **发现手段**：java 进程 / 通用服务进程(nginx/mysql/redis/postgres 等, 按进程名精准匹配, 不依赖 systemd, 带监听端口) / ESTAB 网络连接 / 配置文件 JDBC(`mysql`/`postgresql`)、Redis、RabbitMQ(`amqp://`)、Kafka(`bootstrap.servers`)、Nginx(`upstream`/`proxy_pass`) / `docker ps` 容器 / MySQL `SHOW PROCESSLIST` 反查客户端
- **证据与建议**：未登记的应用/容器、未配置的数据库端点、未登记的 DB 客户端会进入发现报告/配置建议/配置体检，**不再作为主图待确认节点**。可在“配置建议”里逐条应用，或到服务器详情查看发现证据。
- **端口信息**：解析 `ss -ltnp` 得到监听端口（可见 root 服务进程名时精确；否则用常见端口兜底），显示在服务器发现证据里。可开启 `security.discovery.useSudo`（安全设置）让端口/配置扫描走提权以识别 root 服务。
- **快照证据**：发现/快照完成后读取每台服务器最近一次快照，把 `systemd`、`docker`、`portmap`、`nginx_tls` 作为服务器证据（端口、进程、容器、站点、证书）展示；不进入主图。

### `topology_query`
- **参数**：`action`（`overview` / `search` / `neighbors` / `path` / `impact` / `explain` / `dependencies` / `resolve_url`）、`query`（search 搜索词）、`assetId`（neighbors/impact/explain/dependencies）、`from` / `to`（path 起终点）、`url`（resolve_url 访问 URL）、`kinds`（search 类型过滤，如 `ssh,datasource,application,domain`）、`relationTypes`（neighbors 关系过滤，如 `runsOn,runsIn,connectsTo,canAccess,upstreamOf,accessedVia,relatedTo`）、`relationType` / `targetAssetId`（explain 可选过滤）、`limit`（search 默认 20，最大 50）、`depth`（neighbors 默认 1，最大 6）、`maxHops`（path 默认 6）、`maxDepth`（impact 默认 6）
- **返回**：`{ action, success, status, error, summary, result }`；`result` 为对应动作的结构化结果（完整主图/搜索项/邻域/路径/影响面/边解释/上下游依赖/URL 解析）。
- **说明**：`overview` 返回完整人工主图（服务器/应用/数据源/域名及关系）；`search` 先找到精确 ID；`neighbors` 看入边+出边；`path` 按有向边查链路；`impact` 反向查爆炸半径；`explain` 核实依赖边来源与是否过期；`dependencies` 返回资产所在服务器与上下游依赖；`resolve_url` 按应用 URL 解析入口、后端、落地应用、运行环境链和服务器。主图只含人工配置资产与 7 种主图关系，不包含自动发现节点/边；`detail`/`evidence` 不返回密码或凭据。
- **主图关系**：`runsOn`（应用/数据源→服务器）、`runsIn`（应用/数据源→Docker 应用）、`connectsTo`（应用→数据源/应用）、`canAccess`（服务器→数据源）、`upstreamOf`（应用→应用）、`accessedVia`（服务器/数据源→跳板服务器）、`relatedTo`（通用占位）。
- **典型用法**：`topology_query(action="dependencies", assetId="app:order-service")` 得到它跑在哪台服务器、连了哪些数据库；`topology_query(action="resolve_url", url="https://shop.example.com/api/order")` 从 URL 定位应用、服务器和日志路径。
- **冲突检测**：运行环境字段与人工关系冲突时由 `AssetRuntimeValidator` 在保存/配置体检中提示；主图不读取自动发现边。

### `topology_history`
- **参数**：`action`（`timeline` / `diff`）、`serverId`（服务器 ID/名称）、`limit`（timeline 最近快照数，默认 10，最大 20）、`fromSnapshotId` / `toSnapshotId`（diff 起始/结束快照；留空比较最近两次）
- **返回**：`{ action, success, status, error, summary, result }`；`timeline` 的 `result` 含 `points[]`（每份快照的节点/边与相对上一次的增删），`diff` 的 `result` 含 `addedNodes/removedNodes/addedEdges/removedEdges`。
- **说明**：对每份快照重放 `systemd` / `docker` / `portmap` / `nginx_tls`，只读分析快照历史，不读取也不修改人工配置主图。回答“这台机器最近多了/少了哪些服务、容器、端口、域名或证书”以及“两次快照之间具体变了什么”。

## 应用体检组（app）

### `app_health_snapshot`
- **参数**：`appId`（应用 ID 或名称）、`includeDiagnostics`（默认 false；true 时对依赖数据源额外做整体诊断，更慢更全）
- **返回**：`{ success, status, error, application: { id, name, type, containerName, port }, servers: [{ serverId, serverName, host, reachable, status, error, output, truncated }], datasources: [{ datasourceId, name, type, reachable, status, version, accessMode, viaTunnelServer, summary, error }], notes: [...] }`
- **说明**：应用→服务器取自 `runsOn` 关系（缺失时用应用的 `host` 兜底），应用→数据源取自 `connectsTo` 关系。服务器探测命令一次聚合 **Java 进程 + Docker 容器 + 监听端口**，并**按应用过滤**：java 段按应用名 `grep`、docker 段按 `containerName` `--filter name=`、端口段按应用的 `port` 过滤（缺失则相应段列全部）。`success` 表示"快照已产出"，具体健康看每个 server/datasource 的 `reachable`；`notes` 里会说明本次的过滤范围。
- **场景**：跨机排查某应用时**先用它**拿到全局画像，再按需下钻到 `docker_query`（action=logs） / `service_query`（action=logs） / `log_query`（action=grep） / `java_diagnostics` / `mysql_query`（action=diagnostics） 等。

## 长任务组（jobs）

> 适用于 10 秒以上、多目标或需要断点续查的任务。当前内置 operation：`topology_discover`（多机全量拓扑扫描）、`ssh_snapshot_refresh`（单台整机快照重采，逐采集器上报进度）、`fleet_inventory`（多机在线/端口/Docker/Jenkins 巡检）、`fleet_snapshot_refresh`（多机快照刷新）。审批、路径策略、授权与写锁在 `job_start` 时同步完成，后台执行阶段不再弹审批；任务状态与事件写入跨进程共享的 `jobs.db`。

> `fleet_inventory` / `fleet_snapshot_refresh` 为 **job-only operation**：不新增 MCP 工具，只能通过 `job_start` 调用；`fleet_inventory` 支持 `serverIds`、`refresh`、`maxAgeMinutes`，`fleet_snapshot_refresh` 支持 `serverIds`、`force`、`profile`、`sections`。未启用 `ssh` 分组时这两个 operation 不注册。完整参数定义见 `mcp_usage_guide` 的 `job_operations[].argumentsSchema`。

> **等待与停滞判定（MCP job 与终端 `terminal_job` 通用）**：内置 operation 都是会自行结束的任务，`job_start` 启动后 harness 代为退避轮询，最长等待 `agent.jobWaitTimeoutSeconds`（默认 900s）。等待期间若出现两类信号会**提前返回 `partial + jobId`（任务仍在后台，不自动取消）**：①进度与日志/事件连续 `agent.jobStallPolls`（默认 8）次轮询均无变化=疑似卡死；②轮询达 `agent.jobPatientPolls`（默认 60）次仍未进入终态=迟迟无结束信号。收到提前返回后，用 `job_status`/`job_events` 判断：**日志/事件仍在写=慢但活着，继续观察；完全无新输出=疑似卡死，应停止等待并向用户说明**。注意：启动 web/数据库/守护进程等**常驻服务**时它们不会自行结束、也不输出完成信号，不要用 job 等待退出码，应让命令后台化后立即返回、改用端口/HTTP 探测验证；这类服务**不要 `job_cancel`**（会连同服务进程一起结束）。终端 AI 的 `terminal_job` 工具说明中另有同样指引。

### `job_start`
- **参数**：`operation`（见 `mcp_usage_guide` 的 `job_operations`）、`argumentsObject`（推荐，结构化对象，如 `{"serverIds":"web-1,db-1"}` 或 `{"serverId":"web-1","force":true}`；参数名与同步工具一致）、`arguments`（旧版 JSON 字符串，兼容保留）、`wait`（默认 false=后台执行立即返回 jobId；true=同步等待终态）
- **返回**：`{ success, status, error, jobId, operation, state, result }`；后台模式返回 `state=running`，`wait=true` 完成时直接带终态与结构化 `result`
- **说明**：授权按 `operation` 路由到底层工具的真实安全描述符（未注册 operation fail-closed）；`wait=true` 时通过 MCP progress notification 实时上报

### `job_status`
- **参数**：`jobId`、`includeEvents`（默认 5，0=不返回事件）
- **返回**：`{ success, status, error, jobId, operation, state, progress, progressDone, progressTotal, cancelRequested, partial, errorStatus, errorText, createdAt, finishedAt, recentEvents }`；`recentEvents` 与 `job_events` 同构，结构化消息在 `data`
- **可见性**：当前按 **OwnerUser** 隔离（同一用户跨进程/跨 MCP 会话可查，以支持 G2 跨进程查询）；管理员可跨用户查看；不按 SessionId 隔离，避免破坏跨进程可见性。

### `job_result`
- **参数**：`jobId`、`summary`（默认 false；true 只返回数量/失败数/顶层字段与 `resultChars`，不返回完整 payload）
- **返回**：`{ success, status, error, jobId, operation, state, partial, result?, summary?, resultChars?, resultHint? }`；非终态返回 `status=running`，终态 `result` 与同步工具的结构化输出等价

### `job_events`
- **参数**：`jobId`、`fromSeq`（首次 0，续读传上次最大 Seq）、`limit`（默认 100，1~500）
- **返回**：`{ success, status, error, jobId, fromSeq, events: [{ seq, kind, message?, data?, server?, phase?, done?, total?, status?, createdAt }] }`；`kind` 为 `log` / `progress` / `phase` / `result`；进度事件同时提供结构化列与 `data`，普通文本事件在 `message`

### `job_cancel`
- **参数**：`jobId`
- **返回**：`{ success, status, error, jobId, state }`；本进程任务立即取消，其他进程任务写入共享取消标记后由执行进程在检查点停止
- **说明**：取消后已产生的部分事件与证据保留，`job_result` 可查看 `partial=true`

### `job_list`
- **参数**：`operation`（可选）、`state`（可选）、`limit`（默认 20，1~100）
- **返回**：`{ success, status, error, jobs: [{ jobId, operation, state, progress, createdAt, errorStatus }], availableOperations }`
- **说明**：仅列出本人近期任务；不带 `operation` 时同时返回可用 operation 清单

## 指南组（guide）

### `mcp_usage_guide`
- **参数**：`detail`（可选，`summary` 默认 / `full`）——`summary` 只返回意图路由、取 ID、错误处理等关键约定（不含工具清单，较少 token）；`full` 额外返回完整工具清单（含各工具描述）
- **返回**：内置使用指南 JSON（服务器/数据源意图路由、提权使用法、拓扑排查工作流、安全注意事项；`full` 含 `tools`）
- **场景**：AI 不确定工具用法时的第一站；先看 `summary`，需要完整清单再传 `detail=full`
- **App 裁剪**：内置 AI 运维助手会按当前会话 profile/只读/分组进一步裁剪返回的路由行与工具行，避免推荐本次不可用的工具；服务端仍按 `tools.enabledGroups` 做第一层裁剪。

### `mcp_self_check`
- **参数**：`serverId`（可选，ID/名称/主机名）、`datasourceId`（可选，ID/名称）
- **返回**：`{ success, sessionId, clientName, clientVersion, checks: [{ name, status, detail }] }` —— `sessionId` 是当前 MCP 会话 ID（每次启动服务生成）、`clientName`/`clientVersion` 为当前 AI 客户端（`initialize` 握手后获取，首次工具调用前可能为空）；检查配置可读、审计库可写、已知主机库可读；带参数时额外做连通性测试（服务器失败会给出 `auth_failed`/`host_key_mismatch`/`timeout`/`connection_error` 分类）
- **场景**：排查"MCP 自己是否正常"、主机密钥校验不通过、配置损坏等

### `mcp_approval_round`
- **参数**：`roundId`（本轮次标识，由助手生成的随机串）
- **返回**：`ok` —— 标记新的对话轮次开始
- **场景**：内部工具，由 LitSSHmcp 桌面端/Web 助手在每条用户消息开始时自动调用，作为审批弹窗「本轮次内放行该工具」授权的失效边界（下一条消息即恢复审批）；仅宿主注入 `LITSSH_INTERNAL_TOOLS=1` 时暴露，其它 MCP 客户端不会看到该工具，也无需调用
