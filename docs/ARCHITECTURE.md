# LitSSH MCP 架构设计

本文描述项目的分层结构、核心模块、安全模型与开发约定，供后续迭代或他人接手时参考。

## 1. 总览

LitSSH MCP 是一个运行在 Windows 本机的 MCP(Model Context Protocol) 服务器，通过 stdio 传输为 AI 客户端提供三类能力：

1. **SSH 侧**：在远程 Linux 服务器上执行命令（含 sudo 提权）、上传/下载文件、浏览目录
2. **数据库侧**：连接配置好的 MySQL / Redis（直连或经 SSH 隧道），执行只读查询/写操作/诊断
3. **拓扑侧**：维护"服务器 / Java应用 / 数据库"资产拓扑，支撑跨机全链路故障排查

四个独立入口共享同一套 Core：

```
┌─────────────────────┐  ┌─────────────────────┐  ┌─────────────────────┐  ┌─────────────────────┐
│ LitSSHmcp.McpServer │  │   LitSSHmcp.App     │  │   LitSSHmcp.Cli     │  │   LitSSHmcp.Web     │
│ LitSSHmcp.McpServer │  │ LitSSHmcp.App       │  │ LitSSHmcp.Cli       │  │ LitSSHmcp.Web       │
│ 35外部+1内部         │  │ 服务器/数据源/拓扑配置 │  │ list/connect/run    │  │ 登录/会话/聊天/审批  │
└──────────┬──────────┘  └──────────┬──────────┘  └──────────┬──────────┘  └──────────┬──────────┘
           │                        │                        │                        │
           └────────────────────────┼────────────────────────┼────────────────────────┘
                                                 ▼
               ┌───────────────────────────────────────────────────────────────────┐
               │                       LitSSHmcp.Core                              │
               │  Models: AppConfig/SshServerConfig/DataSourceConfig/TopologyModels│
               │  Services: SSH | Datasource | Topology | Jenkins | Security | Storage│
               └───────────────────────────────────────────────────────────────────┘
                                                 │
                                 ┌───────────────┼───────────────┐
                                 ▼               ▼               ▼
                         %APPDATA%\LitSSH   SQLite(audit.db)  远程资产
                         config.json        审计/拓扑/快照       SSH服务器/MySQL/PostgreSQL/SQL Server/Redis（+ 本机 SQLite）
```

## 2. 解决方案结构

| 项目 | 目标框架 | 职责 | 关键依赖 |
|------|---------|------|---------|
| `LitSSHmcp.Core` | net8.0 | 数据模型 + 全部业务服务（不含任何入口逻辑） | SSH.NET 2026.0.0、MySqlConnector 2.6.1、Npgsql 8.0.5、Microsoft.Data.SqlClient 7.1.1、Microsoft.Data.Sqlite 10.0.11、System.Security.Cryptography.ProtectedData 9.0.18 |
| `LitSSHmcp.McpServer` | net8.0-windows | MCP 服务器入口（stdio 传输）、43 个常规工具 + 1 个宿主内部工具、授权确认弹窗（WinForms） | ModelContextProtocol 2.2.0、Microsoft.Extensions.Hosting、WinForms |
| `LitSSHmcp.App` | net8.0-windows | WPF 管理界面（服务器/数据源/应用/资产拓扑可视化编辑/Jenkins CI/安全设置/审计/工具说明/工具分组） | WPF、Core |
| `LitSSHmcp.Cli` | net10.0 | 终端 SSH 工具（`litssh list/connect/run`） | Core |
| `LitSSHmcp.Web` | net8.0 | 浏览器 Web 助手入口（Kestrel/静态 SPA/WebSocket 流式聊天：登录、每会话子进程宿主、审批桥、文件浏览） | ASP.NET Core、Core、Agent |
| `LitSSHmcp.Tests` | net8.0 | Core 单元测试（安全过滤/路径策略/配置迁移/加密/驱动协议等） | Core、xunit |
| `LitSSHmcp.McpServer.Tests` | net8.0-windows | MCP 服务器层测试：工具清单一致性（注册 ↔ `docs/TOOLS.md` ↔ 指南）+ **stdio 全链路集成测试**（initialize/tools/list/tools/call） | McpServer、xunit |
| `LitSSHmcp.Agent.Tests` | net8.0 | Agent 会话/技能/上下文/运行状态机/审计归因测试 | Agent、xunit |
| `LitSSHmcp.App.Tests` | net8.0-windows | App 画布测试：拓扑路由引擎（Z 形/避障/快慢一致/过桥/简化）、布局几何与四边缩放、导出渲染（STA） | App、xunit |
| `LitSSHmcp.Web.Tests` | net8.0 | Web 层测试：登录/会话配额/审批桥/WS 协议/限速/安全头/静态资源与前端守卫 | Web、xunit |

- 依赖方向：`McpServer`/`App`/`Cli` 只依赖 `Core`，`Web` 依赖 `Core` + `Agent`（每会话装配 `AgentRuntime`）；`Core` 不反向依赖任何入口项目；`tests` 项目依赖对应被测项目 + `Core`。
- 构建环境：`.NET SDK 10.0.x` 可构建全部项目（入口运行时目标仍为 .NET 8，CLI 为 .NET 10）。
- 代码约定：**接口与实现放在同一文件**（如 `IConfigService.cs` 内含 `ConfigService`），接口以 `I` 前缀命名。

仓库目录：

```
LitSSHmcp/
├── LitSSHmcp.slnx
├── README.md                     # 项目门面
├── docs/                         # 文档（本目录）
│   ├── ARCHITECTURE.md           # 架构设计
│   ├── TOOLS.md                  # 工具参考与意图路由
│   ├── CHANGELOG.md              # 迭代历史
│   └── UPGRADE_PLAN.md           # 升级方案（Roadmap）
├── config/
│   └── config.example.json       # 配置文件示例
├── src/
│   ├── LitSSHmcp.Core/           # 模型 + 业务服务（SSH/Datasource/Topology/Security/Storage）
│   ├── LitSSHmcp.McpServer/      # MCP 服务器（Program.cs + Tools/ 22 个工具类）
│   ├── LitSSHmcp.Agent/          # AI 运维助手（MCP 客户端 + 大模型对话循环 + 技能）
│   ├── LitSSHmcp.App/            # WPF 管理界面（Views/ + ViewModels/）
│   ├── LitSSHmcp.Cli/            # CLI
│   └── LitSSHmcp.Web/            # 浏览器 Web 助手（Kestrel + wwwroot 静态 SPA）
└── tests/
    ├── LitSSHmcp.Tests/           # Core xUnit 单元测试
    ├── LitSSHmcp.McpServer.Tests/ # MCP 服务器层一致性测试
    ├── LitSSHmcp.Agent.Tests/     # Agent 会话/技能/上下文测试
    ├── LitSSHmcp.App.Tests/       # App 画布/路由引擎/几何测试
    └── LitSSHmcp.Web.Tests/       # Web 登录/会话/审批/静态资源测试
```

## 3. MCP 服务器层（LitSSHmcp.McpServer）

- `Program.cs` 用 `Host.CreateApplicationBuilder` 组装依赖注入，然后：
  - `.WithStdioServerTransport()` —— JSON-RPC 走 stdin/stdout；
  - `.WithTools<T>()` 注册 22 个工具类，共 44 个工具（43 个常规 + 1 个宿主内部，详见 [TOOLS.md](TOOLS.md)）；内部工具按宿主条件注册；每个工具带 `ReadOnly`/`Destructive`/`Idempotent`/`OpenWorld` 注解；
  - **工具分组**：启动时读取 `config.json` 的 `tools.enabledGroups`（`AppConfig.Tools` + `ToolGroups.ResolveEnabled`，留空=全部），按分组**条件注册** `WithTools<T>()`，可只暴露部分工具以降低 AI 上下文占用与误选；未知分组忽略并启动告警（见 [TOOLS.md](TOOLS.md)「工具分组」）；
  - **工具清单单一来源**：`mcp_usage_guide` 的工具清单由 `[McpServerTool]`/`[Description]` 反射生成（不手写）；`tests/LitSSHmcp.McpServer.Tests` 校验"已注册工具 ↔ `docs/TOOLS.md` ↔ 指南"一致；
  - **MCP 协议增强**：`initialize` 返回 **Server Instructions**（会话级行为约定，见 `Services/McpServerInstructions.cs`）；文件上传/下载通过注入的 `IProgress<ProgressNotificationValue>` 向前端推送 `notifications/progress`；
  - 日志通过 `LogToStandardErrorThreshold` 全部导向 **stderr**，同时经 `FileLoggerProvider` 写入 `%APPDATA%\LitSSH\logs\mcp-YYYYMMDD.log`（保留 7 天），stdout 严格保留给 MCP 协议（否则会污染协议流）。
- 启动时执行：配置加载（触发 `schemaVersion` 迁移）→ 拓扑库初始化 → 审计库初始化。
- DI 注册的关键服务：

| 服务 | 实现 | 说明 |
|------|------|------|
| `IConfigService` | `ConfigService` | 配置读写 + DPAPI 加密迁移 |
| `ISshService` | `SshService` | 命令执行/文件传输/连接测试（经 `ISshConnectionPool` 复用连接） |
| `IAuditLogService` | `AuditLogService` | SQLite 审计（命令 + SQL） |
| `IApprovalService` | `ApprovalService`（桌面通道 `DesktopApprovalService`） | 多通道审批分发（`security.approval.channels`：`desktop`/`cli`），并发等待、首个决定者生效、超时/弃权→拒绝（fail-closed）；`security.approval.mode`：`manual`(默认)/`auto-approve`(危险,全放行)/`auto-reject`(全拒绝) |
| `ICommandFilterService` | `CommandFilterService` | 命令黑名单/敏感规则（经 `ISecurityOptionsProvider` 按文件 mtime 热更新）；命令语法解析统一由 `CommandLineSyntax` 提供 |
| `CommandLineSyntax` | 静态解析器 | Windows 单命令语法边界、首命令/参数拆分、POSIX argv 拆分；策略层（白名单/危险规则/审批/脚本扫描）只消费解析结果 |
| `ISqlFilterService` | `SqlFilterService` | SQL 只读/危险/敏感过滤（同上，热更新） |
| `ISecurityOptionsProvider` | `SecurityOptionsProvider` | 按 `config.json` 最后写入时间缓存安全配置，改规则无需重启 |
| `ISshKnownHostsStore` | `FileSshKnownHostsStore` | SSH 主机密钥指纹存储（TOFU） |
| `ITargetLimiter` | `TargetLimiter` | 按目标（服务器/数据源）限制并发与每分钟调用数 |
| `ISshConnectionPool` | `SshConnectionPool` | 每服务器复用最多 `maxPerServer` 条 SSH 连接、空闲自动断开（`connectionPool`，热读取） |
| `IMySqlConnectionProvider` | `MySqlConnectionProvider` | 建立直连或隧道连接，返回 `IDatasourceSession` |
| `IPostgresConnectionProvider` | `PostgresConnectionProvider` | 建立 PostgreSQL 直连或隧道连接，返回 `IPostgresSession` |
| `IRedisConnectionProvider` | `RedisConnectionProvider` | Redis 直连/隧道会话（RESP2 + AUTH/SELECT），返回 `IRedisSession` |
| `IDatasourceDriverRegistry` | `DatasourceDriverRegistry` | 按 `datasource.type` 分发驱动（当前登记 mysql、postgres、sqlserver、sqlite、redis） |
| `ISqlServerConnectionProvider` | `SqlServerConnectionProvider` | SQL Server 直连 / SSH 隧道会话，SslMode→Encrypt/TrustServerCertificate，命名实例校验 |
| `ISqliteConnectionProvider` | `SqliteConnectionProvider` | 本机 SQLite 文件会话，按只读意图选 `Mode=ReadOnly` / `ReadWrite` |
| `ITopologyService` | `TopologyService` | 人工配置资产主图、运行环境关系推导、发现证据与配置建议查询 |
| `IAssetIdentityStore` | SQLite 身份存储 | 资产强/弱身份（主机名、容器、域名等）持久化与冲突检测 |
| `ITopologyLayoutStore` | `TopologyLayoutStore` | 手动布局（节点位置/尺寸、端点锚点）JSON 持久化（`%APPDATA%\LitSSH\topology-layout.json`，与语义配置 `config.Relations` 分离） |

## 4. 核心服务（LitSSHmcp.Core）

### 4.1 SSH（`Services/SSH`）

- `SshClientFactory`：按 `SshServerConfig` 构造 SSH.NET `SshClient`/`SftpClient`（密码认证）。
- `SshService`：执行命令（含超时[`ExecuteCommandAsync` 支持 `timeoutSeconds`]、sudo 包装）、文件上传/下载（进度回调）、目录列举、连接测试。命令/文件传输经 `ISshConnectionPool` 获取连接：**命令与 SFTP 通道各自**每服务器复用最多 `connectionPool.maxPerServer` 条（执行完不断开、放回池；每条连接各自串行化，并发调用分配到不同连接），空闲 `connectionPool.idleTimeoutSeconds` 自动断开，`keepAliveSeconds` 防静默掉线，`connectTimeoutSeconds` 设连接超时；连接池禁用时退回"每次新建→执行→断开"。命令通道打开失败/异常时会丢弃当前池化连接；明确的 channel-open 失败安全重试一次，避免 `echo ok` 类命令持续复用坏连接；sudo 路径异常也会丢弃连接。`ssh_test_connection` 仍用独立新连接做真实探测。批量下载 `DownloadBatchAsync` 复用**同一条 SFTP 连接**下载多文件/目录（一次审批）。
- 所有命令执行前先过 `ICommandFilterService`：`Blocked` 直接拒绝、`Sensitive` 交 `IApprovalService` 弹窗确认，结果无论成败写入审计。用户直传命令还会先过“防挂起”检查（`tail -f`/交互式/`sudo` 等直接返回 `blocking_command`）。
- 命令语法解析统一走 `CommandLineSyntax`：本机终端使用 Windows 单命令档案（拒绝拼接/重定向/子表达式/嵌套 shell），远端 argv 工具（如 `docker_exec`）使用 POSIX 拆分；`McpWriteGateFilter` 对 SQL/Redis 的只读判定属于语句语义分类，不自行解析 shell。
- `ExecuteStreamingAsync`：执行命令并**实时回调 stdout / stderr 行**（`SshCommand.OutputStream`/`ExtendedOutputStream` 流式读取），用于解析传输进度；可选 `stdinText`（经 `CreateInputStream` 写入并关闭，用于把密码安全传给 `sshpass` 而**不进命令行**）。
- `CopyRemoteToRemoteAsync`：**跨机文件复制**（源→目标，数据走服务器间通道，不经本机磁盘）。流程：源机探测免密/`rsync`/`tar`/`sshpass`/`pv` → 认证决策（源机免密优先，否则 `sshpass -f` + 经 stdin 写入的 0600 临时文件）→ 由源机执行 `rsync -a -s --partial --info=progress2 [-z]`（退化 `tar | ssh`，可选 `pv` 进度）→ 解析百分比回传进度。直连不可用且允许时回退 **`RelayCopyAsync`**（SFTP 读源→写目标，内存中转、不落盘）。命令构建/进度解析抽在 `RemoteCopyCommandBuilder`（纯函数、可单测）。`SshServerConfig.InternalHost`/`InternalPort` 为可选内网地址/端口，复制时在「主机地址 / 内网地址」间选择。源机到目标的 SSH **不再关闭主机密钥校验**：优先 `StrictHostKeyChecking=accept-new`（首次 TOFU、后续指纹变化拒绝），探测到旧版 OpenSSH 不支持时回退 `yes` 并提示需预置 known_hosts；所有 rsync/tar/探测命令统一走该策略。

### 4.2 数据源（`Services/Datasource`）

- `IDatasourceDriver`：数据源驱动抽象（TestConnection/Query/Execute/Explain/Diagnostics），配套 `DatasourceTestResult` 等结果模型。
- `IDatabaseExplorer`：**可选能力接口**，供"数据库工作台"做对象浏览（`ListDatabases` / `ListTables` / `ListColumns`）。`MySqlDriver` / `PostgresDriver` / `SqlServerDriver` / `SqliteDriver` 实现；`ISchemaObjectExplorer` 扩展视图/存储过程/索引/外键浏览，`ISchemaObjectDefinitionProvider` 读取视图/存储过程定义（DDL）。`IRedisKeyExplorer`：Redis 键浏览（`ScanKeys` / `GetKeyValue`），`RedisDriver` 实现。均不影响 `IDatasourceDriver`。
- `DatasourceDriverRegistry`：以 `IEnumerable<IDatasourceDriver>` 注入，按驱动自报的 `Type` 建索引；新增数据源类型只需实现驱动并注册到 DI（`Program.cs` / App 工厂），无需改动注册表构造函数。
- `MySqlDriver`：基于 MySqlConnector 的 MySQL 实现，只读校验/诊断采集在驱动内完成。
- `PostgresDriver`：基于 Npgsql 的 PostgreSQL 实现；诊断走 `pg_stat_activity` / `pg_stat_database` / `pg_stat_replication`（连接、活动会话、等待锁、缓存命中、死锁）。
- `SqlServerDriver`：基于 Microsoft.Data.SqlClient 的 SQL Server 实现（仅 SQL 账号认证）；对象浏览走 `sys.*` catalog，执行计划用 `SET SHOWPLAN_XML ON`（finally 复位），诊断走 DMV；按 `SERVERPROPERTY('ProductVersion')` 缓存主版本，2008 及更早的后续页用 `TOP` + 客户端跳过，2012+ 用 `OFFSET…FETCH`。
- `SqliteDriver`：本机文件 + 远程 SSH 文件（第一期只读）双模式，`sqlite_master` + PRAGMA 元数据、`EXPLAIN QUERY PLAN`、轻量诊断；本机读路径强制 `Mode=ReadOnly`，仅工作台显式写入模式且数据源非只读时才 `ReadWrite`；远程分支转调 `IRemoteSqliteExecutor`，`ExecuteAsync` 直接拒绝写；远程表/视图/列/索引/外键/定义按数据源+路径缓存 30 秒，`IRemoteSqliteMetadataCache.InvalidateMetadata` 供「刷新对象」清空。
- `RemoteSqliteExecutor`：通过 `ISshService` 在目标机执行 `sqlite3`（要求 3.33+），SQL 作为 `sqlite3` 参数直接执行（与手工命令一致），使用 URI `file:...?mode=ro` + `PRAGMA query_only=ON`，每次查询一条 SSH 命令；`RemoteSqlite3Path` 可选，留空使用 PATH，多版本环境可指向独立高版本（如 `/home/user/opt/sqlite-3.54.1/bin/sqlite3`）；额外拦截 sqlite3 点命令、`ATTACH`/`DETACH`、`readfile`/`writefile`、`load_extension`、`VACUUM` 与写类 PRAGMA；不下载整库。
- `RedisDriver`：自研极简 RESP2 客户端（`RedisProtocol.cs`，无第三方 Redis SDK）的 Redis 实现；Test/Diagnostics 走 INFO/DBSIZE/CLIENT LIST/SLOWLOG/CONFIG，Query 只允许只读白名单命令，Execute 先过 `RedisCommandPolicy` 硬拒绝再交审批。
- `MySqlConnectionProvider`：**统一连接入口**，按 `accessMode` 决定连接方式，返回会话对象：
  - `direct`：MCP 部署机可直达数据库 → 直接建连；
  - `sshTunnel`：数据库仅内网可达 → 经 `tunnelServerId` 指定的 SSH 服务器做**本地端口转发**（见下）。
- `PostgresConnectionProvider`：PostgreSQL 版统一入口，复用同一套隧道/限流/密钥校验链路；连接默认库（未配置时用 `postgres`）。
- `SqlServerConnectionProvider`：SQL Server 版统一入口，复用隧道/限流/密钥校验链路；仅 SQL 账号认证，经隧道时强制信任证书并禁用连接池。
- `SqliteConnectionProvider`：本机文件入口，按只读意图选择 `Mode=ReadOnly` / `ReadWrite`，不经隧道。
- SQLite 位置：`DataSourceConfig.SqliteLocation` 为 `LocalFile`（默认，`FilePath`）或 `RemoteSsh`（`RemoteServerId` + `RemotePath`）；远程 SQLite 的 MCP 授权目标同时包含 `ds:<id>` 与 `ssh:<serverId>`。
- `RedisConnectionProvider`：Redis 版统一入口，复用同一条隧道/限流/密钥校验链路（`TunnelServerResolver` 从 MySQL 侧抽出共用），连接后按需 `AUTH`（密码/ACL 用户名只发给 Redis，不落跳板机）与 `SELECT` 默认 DB。
- `SshTunnel`：SSH.NET `ForwardedPortLocal` 封装，`IDisposable`；隧道建立后连接指向 `127.0.0.1:随机端口`，**数据库密码只发给对应数据库，不落在跳板机**。若 `tunnelServerId` 为空，则按拓扑关系 `ssh:xx --canAccess--> ds:xx` 自动推导跳板。
- 凭据边界：`DataSourceConfig`/`SshServerConfig` 的密码由 `ConfigService` 在持久化时用 DPAPI 加密（`enc:` 前缀），仅 Windows 当前用户可解密；MCP 工具入参只接受 `datasourceId`，出参结构中**从不包含 password 字段**（host/port/username 暴露给 AI，用于与应用日志中的连接串比对）。

### 4.3 SQL 安全与审计（`Services/Security` + `Services/Storage`）

- `SqlFilterService`（`ISqlFilterService.cs`）：
  - `CheckReadOnly`：只允许 `SELECT/SHOW/EXPLAIN/DESC/WITH`，多语句/命中黑名单 → `Blocked`；
  - 写语句分类：`DROP DATABASE/TABLE`、无 WHERE 的 `DELETE/UPDATE`、`TRUNCATE`、`GRANT` 等 → `Blocked`；`INSERT/UPDATE/DELETE/DDL` → `Sensitive`（需桌面确认）。
- `RedisCommandPolicy`（`RedisCommandPolicy.cs`）：Redis 命令三档分类 —— 只读白名单（GET/INFO/SLOWLOG GET/CONFIG GET 等）→ `redis_read` 直接执行；危险与阻塞类（`SHUTDOWN`/`FLUSHALL`/`FLUSHDB`/`DEBUG`/`SWAPDB`/`REPLICAOF`/`SUBSCRIBE`/`BLPOP`/`MODULE LOAD` 等）→ 硬拒绝；其余写命令 → `redis_execute` **一律桌面审批**（第一期不分级）。
- `AuditLogService`：SQLite `%APPDATA%\LitSSH\audit.db`（WAL 模式 + `busy_timeout`，按时间/服务器/数据源建索引）：
  - `AuditLogs`：SSH 命令/操作审计（既是操作日志也是审计日志）：命令执行、审批拦截、只读探测、列表元数据、文件传输；每条带 `SessionId`（每次启动服务生成）、`Tool`、`Category`（`exec`/`gate`/`probe`/`meta`/`transfer`）与 `Decision`（Gate 类审批决策）；
  - `SqlAuditLogs`：SQL 操作（query/execute/explain，含 blocked/rejected）；Redis 命令审计也写入本表（`operation` 同 query/execute/diagnostics，SQL 列记录命令原文）；同样带 `SessionId`/`Tool`/`Category`/`Decision`；
  - `Sessions`：MCP 会话表（会话ID → 客户端名称/版本、首末活动），由 `McpSessionFilter` 从 `initialize` 后的客户端信息回填；
  - 拓扑主图不再使用 SQLite 自动发现边/节点表；自动发现结果只进入发现报告、配置建议与配置体检。服务器快照仍存于独立 `snapshots.db`。
- **审计防篡改与永久归档**：`AuditChain`（默认 HMAC-SHA256 哈希链，密钥 DPAPI 保护于 `audit.db.key`；密钥不可用时退化为 SHA-256）+ 历史归档表 `AuditLogsHistory`/`SqlAuditLogsHistory`——超过 `security.audit.retentionDays` 的活动记录**移动**到历史表（永久保留，链不删除、Id 不变）；`LogCommandAsync`/`LogSqlAsync`/`VerifyChainAsync` 等入口会**自动初始化**，签名不再取决于调用方是否提前 await 过 `InitializeAsync`。`AuditChain.Algorithm` 记录每环算法（`hmac-sha256`/`sha256`）；`IAuditLogService.VerifyChainAsync()` 按行算法校验，历史无密钥记录以“强度降级”警告返回、`audit.db.key` 缺失时明确提示无法校验而不是误报篡改。`Category`/`Decision`/`UserId` 一并纳入哈希链（审计格式版本 **v7**；v6→v7 只补列并回填算法，**不重建链**；更老版本仍保留记录并按当前 payload 重建链，历史记录/归档不丢）。App「审计日志」提供“校验完整性/含归档”，结果以模态弹窗展示。
- **带外审批**：`ApprovalService` 按 `security.approval.channels` 启用 `desktop`（`DesktopApprovalService` 弹窗）与 `cli`（写 `%APPDATA%\LitSSH\approvals\pending-<id>.json` 等待决策文件，操作员用 `litssh approve/deny <id>` 决定）；共享 `ApprovalFileStore` 文件格式。审批前先看 `security.approval.mode`：`auto-approve`/`auto-reject` 直接放行/拒绝（不弹窗、不等 CLI）。
- `PathPolicy`：文件传输路径白名单校验（本地 `GetFullPath` 规范化 + 前缀匹配；远程 POSIX 规范化并拒绝 `..` 穿越）。
- `AppLockService`（`AppLockService.cs`）：**应用锁（启动密码门卫）**——设置/修改/关闭密码、**PBKDF2-SHA256（210k 迭代）常数时间校验**（`CryptographicOperations.FixedTimeEquals`）；哈希与盐存 `config.json` 的 `appLock` 节点并纳入 DPAPI `enc:` 加密通道（`ConfigService.EncryptSecrets/DecryptSecrets`），明文密码绝不落盘。定位是**防他人随手操作的门卫**（不是凭据金库，凭据仍由 DPAPI(CurrentUser) 保护）。

### 4.4 拓扑（`Services/Topology` + `Models/TopologyModels.cs`）

- 资产节点统一格式（`AssetNode` 辅助类）：`ssh:服务器ID` / `ds:数据源ID` / `app:应用ID` / `service:<服务器ID>:<unit>` / `container:<服务器ID>:<name>` / `deploy:<应用ID>@<版本>` / `system:<业务系统ID>` / `domain:<域名>` / `port:<服务器ID>:<proto>-<端口>` / `cert:<证书路径哈希前12位>`。人工配置主图通常只出现 `ssh/ds/app/domain`；低层节点仅用于快照时间线等只读分析。
- **人工配置主图**：`TopologyService.GetCuratedGraphAsync` / `GetGraphAsync` 以 `config.json` 的服务器、应用、数据源、域名为节点，合并人工 `relations`、由运行环境字段（`RuntimeKind` / SSH 目标 / Docker 目标）推导的 `runsOn`/`runsIn`，以及由 ProxyJump / SSH 隧道推导的 `accessedVia`。`TopologyService.Curated.cs` 负责组装，`AssetCanonicalizer` 负责别名与身份归一，`TopologyIds` 负责稳定 ID。
- 关系类型（`RelationConfig`）：主图常用 `runsOn`（应用/数据源→服务器）、`runsIn`（应用/数据源→Docker 应用）、`connectsTo`（应用→数据源/应用）、`canAccess`（服务器→数据源）、`upstreamOf`（应用→应用）、`accessedVia`（服务器/数据源→跳板服务器）、`relatedTo`（通用占位）；旧低层类型仍保留在 `RelationRules` 供快照/历史数据校验。旧版画布下拉只展示上述 7 种并显示中文，保存仍写英文原值。
- **自动发现（证据模式）**：`TopologyService.DiscoverAsync`（节流：同时只跑一个）扫描 java / 通用服务进程 / 监听端口 / ESTAB / 配置文件 JDBC、Redis、RabbitMQ、Kafka、Nginx / `docker ps` / MySQL `PROCESSLIST` / 最近快照，返回发现草稿、证据、未匹配端点和 notes；**不写 `TopologyEdges/TopologyNodes`、不生成 `*:disc:*` 待确认节点、不修改主图**。未登记资产进入发现报告、配置建议与配置体检。
- **配置质量与身份**：`AssetRuntimeValidator` 校验运行环境字段（SSH/Docker 目标、AssetKey、容器/Compose 等）；`DuplicateAssetDetector` + `IAssetIdentityStore` / `AssetIdentityProbeService` 维护强/弱身份并检测重复；`UrlResolutionService` 按应用 URL 的 Role/优先级解析入口、后端和落地应用；`AssetConfigurationSuggestionService` / `AssetConfigurationConsistencyService` 生成建议与体检结果，供新版结构化拓扑的「配置建议」页应用。
- **图查询与留痕分析**：`IAssetGraphQueryService` 提供搜索、邻域、路径、影响面和证据解释；`topology_query` / `topology_history` 归入 `topology` 工具组。时间线/Diff 仍用 `ISnapshotStore` + `SnapshotTopologyBuilder` 重放快照，属于只读历史分析，不是主图数据源。
- 删除服务器/数据源/应用时只级联清理人工关系；不再调用拓扑存储清理自动发现边。关系校验仍由 `RelationRules.TryValidate` 在创建/保存时执行。

### 4.5 配置与加密（`Services/Storage` + `Services/Security`）

- `ConfigService`：读写数据目录下的 `config.json`（默认 `%APPDATA%\LitSSH\config.json`，可用统一数据目录修改）；**读写双向迁移**——发现明文密码即加密为 `enc:` 形式，保证磁盘无明文。默认构造在加载/保存前调用数据目录门卫，锚点损坏、缺配置或待迁移时直接报错，不静默新建空配置。
- `ConfigMigrator`：按 `AppConfig.schemaVersion` 迁移旧结构（当前版本 9：历史迁移补齐 `syncTasks` 与 `agent`/`snapshot`/`connectionPool` 默认值；v7 将旧默认 `agent.retentionMaxMessages=200` 提升到 2000，避免单轮大量工具轨迹挤掉 user 提示词；v8 新增 `fileTransferSites` 空数组；v9 把 `agent.memory.recallThreshold` 旧默认 0.15 升级为 0.45、并把旧默认 `contextTokenLimit=24000` 升级为 96000）；缺失版本号的旧文件自动补写。**默认值刷新类迁移一律带 `SchemaVersion < N` 门控**，保证只在旧版本配置上做一次并写回文件；否则 UI 可配的可变项（如 `contextTokenLimit`）会被「按值替换」在每次加载时永久覆盖用户的设置。
- `ConfigPaths` / `AppConfigJson`：统一数据目录下的路径（`config.json`/`http-socks-proxy.json`/`dns-server.json`/`file-server.json`/`audit.db`/`snapshots.db`/`known_hosts.json`/`logs`）与 JSON 序列化选项；派生默认布局 `WorkspaceDir`（`<数据目录>\workspace`）/ `SkillsDir`（`skills`）/ `SpillsDir`（`spills`）/ `JobsDir`（`jobs`）及 `LegacyWorkspaceDir`（旧默认「我的文档\LitSSH」），工作区工具、技能、spill、工作日志、Web jobs 均统一引用。
- **统一数据目录（`Services/Storage`）**：`%APPDATA%\LitSSH\data-root.json` 作为指针锚点（`DataRootStore`，只存解析结果 `Raw`/`AppBase`、版本、待迁移与已清理记录，不含业务数据）；`DataRootResolver` 按 `LITSSH_DATA_DIR` 环境变量 > 锚点 > 默认 `%APPDATA%\LitSSH` 解析。`DataRootStartupGuard` 为 MCP / Web / CLI / App 提供 fail-closed 启动门卫（无头任务遇待迁移跳过、错误返回退出码）；`DataRootPathPolicy` 校验输入/目录安全性（相对路径按程序目录解析、同/子/父目录拒绝、非空拒绝、可写探测、磁盘空间、系统/网络/程序目录与备份目标警告）；`DataRootMigrationService` 执行重启生效的数据迁移（检测并硬阻断运行中的 Web/MCP 进程、锁文件互斥、staging 复制与校验、`ConfigPathRewriter` 仅重写命中旧前缀的 5 个配置字段与 `agent.db` 的 `agent_sessions.WorkspaceDir`、原子切换目录与锚点、失败清理与回滚）；`DataRootMaintenanceService` 管理旧目录列表、手动清理与切回旧目录。`PathPrefixMap` 为路径前缀映射（长前缀优先、路径段边界、大小写不敏感）。**P1 旧布局升级**：`ConfigOverrideCollector` 分析旧默认工作区与 5 个旧显式覆盖字段（`skillsDir/workspaceDir/spillDir/workLog.dir/web.jobsRoot`）的收编源→目标映射与冲突；`LegacyWorkspaceUpgradeService` 在 App 启动（数据目录门卫之后）执行同目录升级：staging 复制 + 校验 + 原子改名，清空 5 个覆盖字段并重写 `agent.db` 的 `agent_sessions.WorkspaceDir` 旧前缀，登记迁移记录（`Overrides` / `ClearedOverrideFields`），失败/取消回滚配置；「暂不迁移」把 `agent.workspaceDir` 显式指回旧工作区并置锚点 `LegacyUpgradeDeferred=true`。`DataRootMigrationService` 在跨目录迁移时同样收编外部覆盖源、清空 5 字段并在迁移记录中保留明细。目标目录非空时按 `PendingDataRootMigration.Mode`（`DataRootMigrationMode`：`Copy` 默认 / `Overwrite` / `Relink`）处理：`Overwrite` 先把目标目录移到同级 `.litssh-replaced-*` 备份（记录 `ReplacedTargetBackupDir`，失败回滚移回）再替换；`Relink` 不复制只切换锚点，经 `ConfigPathRewriter.NormalizeConfigForRelink` 与 `RewriteAgentDbForRelinkAsync` 重写目标 `config.json` 覆盖字段与 `agent_sessions.WorkspaceDir`（支持 `old→target` 前缀与 `\workspace\jobs\` 跨机器路径重定位），失败/取消恢复目标原文件。
- `DpapiSecretProtector`（`ISecretProtector.cs`）：`ProtectedData`，`LocalMachine`/`CurrentUser` 范围，前缀 `enc:` 标识。DPAPI 密文与当前 Windows 用户配置文件绑定，跨电脑恢复后需重新填写对应密钥。
- `PasswordVaultService` / `PasswordVaultViewModel`：独立主密码密码保管箱，加密索引与附件，支持 TOTP/HOTP、密码历史、自动锁定和加密包备份；与文件柜互不共用主密码。
- `BackupService` / `BackupScheduler`：存储维护定时备份，按计划多选存储项目，SQLite 使用 `BackupDatabase` 一致性备份，zip 可选 `.lsbak` 加密（PBKDF2-SHA256 + 分块 AES-GCM），本地完成后可上传阿里云 OSS；支持启动兜底、Windows 计划任务、历史、完整性校验与恢复向导。`http-socks-proxy.json`、`dns-server.json` 与 `file-server.json` 作为独立备份项目。备份项 `workspace-root` 覆盖共享工作区根（排除独立备份的 `jobs` / `worklogs` / `ops-changes` 子树，旧 `workspace` 项仍指 `<workspace>\jobs`）；`BackupTargetPolicy` 拒绝与数据目录相同、位于数据目录内部或包含数据目录的备份目标（保存计划与运行时双校验）；`BackupRestoreService` 恢复到数据目录且含 `config` 项时会清空旧配置的 5 个目录覆盖字段（跟随当前数据目录默认布局）。
- `ProxyServerHost` / `ProxyHostService`：局域网 HTTP + SOCKS5 正向代理（Core `Services/Proxy`）。HTTP 支持 CONNECT 与绝对 URI 转发，SOCKS5 支持 RFC 1929 和 CONNECT；两者共享 PBKDF2 账号、客户端 CIDR、域名白/黑名单、目标端口、私有地址策略、并发/空闲超时、流量统计和 500 条环形日志。支持活动连接快照/断开、账号与策略热更新（监听地址/端口变更需重启）、按客户端 IP 的认证失败限速与审计、经上游 HTTP/SOCKS5 代理链访问目标。临时到期自动停止；App 通过进程级 `ProxyHostService` 单例启动/停止，工具箱窗口负责配置、状态、防火墙规则检测与网卡地址选择。配置独立保存为 `http-socks-proxy.json`（原子写入 + `.bak` 回退），上游密码 DPAPI 加密，不进入 `config.json` 的合并/冲突流程。
- `DnsServerHost` / `DnsHostService`：局域网轻量转发型 DNS（Core `Services/DnsServer`）。UDP/TCP 监听、多上游顺序重试、UDP 截断回退 TCP、正/负向缓存与 serve-stale、本地 A/AAAA/CNAME/PTR 记录（`*.lab` 通配）、客户端 IP/CIDR ACL、域名黑白名单、ANY 拒绝、QPS/在途上限、最近 2000 条内存日志；可选 single-flight、上游 UDP/TCP 连接复用与 RRL（仅 UDP，超限返回 TC=1）。`DnsServerHost` 为原样转发器：保留未知 RR 与 DNSSEC 记录，仅改事务 ID 与 TTL；配置独立保存为 `dns-server.json`（原子写入 + `.bak` 回退），临时到期自动停止；App 通过进程级 `DnsHostService` 单例启停，工具箱窗口负责配置、状态、规则测试、缓存/日志、上游探测与防火墙规则检测。

- `FileServerHost` / `FileServerHostService`：简易 HTTP 文件服务器（Core `Services/FileServer`）。基于 `System.Net.HttpListener`，内置嵌入式单页前端（`EmbeddedResource`，无 CDN）；提供 `GET /`、`/assets/*`、`/api/session|list|download|zip`、`POST /api/login|logout|zip-ticket`、`PUT /api/upload`。`FileServerPathPolicy` 负责规范化并限制在根目录内（拒绝 `..`、盘符、UNC、ADS、保留设备名、结尾点/空格与重解析点）；`FileServerClientPolicy` 负责回环/私有网段与 IP/CIDR 白名单；`FileServerSessions` 保存仅内存、绑定客户端 IP 的 PBKDF2 登录会话，配合 CSRF token 与 Origin/Host 校验；`FileServerRange` 处理单段 Range/ETag/Content-Disposition；`FileServerZip` 用 `ZipArchive` 流式打包并跳过重解析点与 `.litssh-tmp`；`FileServerRequestLog` 保存 500 条内存请求日志。上传按文件流式 `PUT`，先写 `<root>/.litssh-tmp` 再移动，同名默认自动重命名。配置独立保存为 `file-server.json`（原子写入 + `.bak` 回退），临时到期自动停止；App 通过进程级 `FileServerHostService` 单例启停，工具箱窗口负责配置、状态、口令、会话注销与 URL ACL/防火墙检测。v1 不含删除/重命名/新建目录与 HTTPS。
- `EnvironmentVariableService` / `EnvironmentVariablesWindow`：工具箱环境变量管理。用户变量读写 `HKCU\Environment`；系统变量默认只读，经 UAC 探测解锁后，保存时把加密变更载荷交给 App 的提权助手（`--apply-environment`）写 `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment`。支持字符串/可展开字符串、PATH 逐行编辑与空段校验、关键变量删除/置空保护、DPAPI 加密备份/恢复、`WM_SETTINGCHANGE` 广播和当前进程环境同步；每次变更按变量名/范围写审计，不记录值。提权助手只返回状态，不写审计，避免重复。
- `RemoteTrashService`：远程文件可视删除移动到 `~/.litssh-trash`，保留原始路径清单，支持恢复、彻底删除和清空；不修改终端 `rm` 等底层命令。
- `RemoteTextFileService` / `RemoteFileEditorWindow` / `RemoteFileEditorViewModel`：远程文本在线编辑。读取按 UTF-8/BOM、UTF-16 LE、GB18030、GBK、Latin1 解码并识别 LF/CRLF/CR；保存前用大小、mtime 与 SHA-256 校验版本，冲突时提供本地/远端 Diff；自动备份到 `~/.litssh-backups/` 并支持历史查看、比较、恢复与删除（删除命令在服务端校验备份路径必须位于当前文件的备份目录）；写入后 best-effort 恢复权限、属主、ACL、xattr、SELinux。软限制 2 MiB、硬限制 10 MiB，拒绝二进制与符号链接；保存操作写审计。窗口按服务器复用，支持多 Tab、查找替换、外部变更检测和 Tab 状态持久化。
- `FtpFileService` / `FtpSession` / `FtpManagerViewModel`：FTP / FTPS 文件传输，使用 MIT 许可的 FluentFTP；支持显式/隐式 TLS、自定义 CA、SHA-256 证书固定、客户端证书、TLS 版本、被动/主动数据连接及失败回退、Keep-alive、自动重连、HTTP/SOCKS 代理、并发传输、断点续传、暂停/继续、限速、覆盖/跳过/自动重命名策略、目录递归上传下载和进度回调；目录同步仍暂未纳入第一版。`FileTransferSiteConfig` 保存 FTP/FTPS 站点，密码、客户端证书口令和代理密码经 ConfigService DPAPI 加密；SFTP 不新建协议实现，直接复用 SSH 服务器与现有 `SftpManagerWindow`，其传输队列支持暂停/继续、取消全部和逐项取消。第一版不含目录同步、站点导入和 FTP 在线编辑。
- `PetService` / `PetWindow` / `PetAssetService`：独立透明置顶桌面宠物，占位动画与 PNG / GIF 素材包，支持自动移动、拖动、托盘显示/隐藏/重置、AI 工作动画与审批提醒、全屏/锁屏隐藏、低电量/远程桌面降帧、减少动态效果、多显示器位置恢复和按显示器 DPI 校准；动画 tick 按帧延迟动态调整；审批气泡可携带会话 Id 直达对应 AI 会话；`PetAssetService` 支持编辑已有素材、撤销/重做、复制/重命名、精灵图切分、逐帧延迟、来源/许可证和 ZIP 导入导出，并提供异步素材索引、弱引用缓存、解码像素预算和缓存命中/内存统计；主窗口最小化时跳过宠物窗口，点击宠物复用应用锁恢复流程并打开 AI 运维助手。
- 配置结构：`schemaVersion`、`servers[]`、`fileTransferSites[]`、`dataSources[]`、`applications[]`、`relations[]`、`syncTasks[]`、`backup{plans[], oss{...}}`、`tools{enabledGroups}`、`snapshot{}`、`connectionPool{}`、`ui{theme, accent}`、`agent{...}`、`security{commandFilter, sqlFilter, fileTransfer, sshHostKey, discovery, logs, limits, audit, masking, approval}`（完整示例见 `config/config.example.json` 与 README 快速开始）。

### 4.6 服务器快照（`Services/Snapshot`）

- **工具**：`ssh_snapshot_get`（读本地最新/历史快照）、`ssh_snapshot_refresh`（同步采集；同机单飞 + 库内 `Running` 唯一部分索引跨进程互斥；失败也落库并保留部分数据）、`ssh_snapshot_diff`（对比两份快照的账号/端口/服务/容器/域名变化）。归 `ssh` 分组。**默认返回各维度概览**（`status`/`dataChars`/`headline` 关键指标 + `hint`）而非全量 `data`，用 `section=` 取单维度完整数据、`detail="full"` 取全部；`SnapshotTools.BuildDataView` 负责视图与硬上限压缩（截断超长字符串/数组），避免一次性把 >15 万字符塞进模型上下文。**刷新节流**：`snapshot.minRefreshIntervalSeconds`（默认 60s）内未 `force` 的 `ssh_snapshot_refresh` 直接返回已有快照（`status=fresh`）。
- **存储**：独立 SQLite `%APPDATA%\LitSSH\snapshots.db`（`Snapshots` 记录 + `SnapshotEvents` 事件流水；格式版本 v4，版本不一致直接重建）。`SnapshotStore` **惰性建表**（各进程安全），启动 `InitializeAsync` 重置遗留 `running` 孤儿。
- **账号安全采集器（`accounts`）**：账号/密码状态/特权组/authorized_keys 指纹/最近登录/失败登录/风险发现；复用 `portmap` 与 `security` 的共享缓存，root 直接采集、非 root 有 sudo 提权、无 sudo 标记 degraded。
- **健康评分**：`ServerHealthService` 从快照 resource/systemd/security/accounts/nginx_tls 计算 0-100 分与 findings；快照历史展示健康评分，快照完成后低于阈值或存在 high findings 时写通知中心。
- **Tengine / 用户级 nginx 站点**：`nginx_tls` 识别 nginx/tengine/openresty；优先读取运行进程 `/proc/<pid>/exe` 与 `cmdline` 的 `-c/-p`，按真实实例执行 `-T`；没有进程时查 PATH、`$HOME` 常见安装目录与有限深度扫描，支持多实例合并；`-T` 失败或截断时按 `--conf-path`/`--prefix`/vhost 读取配置兜底，输出 `serverType`/`version`/`configHash`/`configFallback`/`instances`。
- **可插拔采集维度**（`ISnapshotCollector`，DI 注册、按 `Order` 顺序执行）：`resource`（资源态势）、`portmap`（端口↔进程↔用户↔服务三元组 + 程序路径 `exe`/完整启动命令 `cmdline`；无标记解析，兼容 su 交互式 PTY 回显）、`docker`（容器与资源）、`nginx_tls`（与 HTTP 站点探测共用 `NginxConfigProbe`；支持运行实例 `-c/-p`、用户级安装、多实例与权限降级提示）、`systemd`（单元健康 + 全量 service 列表，供图谱生成 `service:` 节点）、`accounts`（账号/密码状态/特权组/authorized_keys 指纹/最近登录/失败登录/风险发现；默认摘要，完整清单需 `detail=full`）、`security`（安全巡检：SSH/防火墙/fail2ban/MySQL 账户/高危端口；`mysql.user` 优先用"匹配该服务器的已配置数据源凭据"核查）。
- **提权**：`snapshot.useSudo`（默认 `true`）+ 服务器 `SudoType` 决定是否以 sudo/su 执行**内置固定只读命令**；未配置/关闭则降级（section `degraded`），命令仍受命令过滤器约束。
- **扩展**：新增维度 = 实现 `ISnapshotCollector` 并在 `Program.cs` 注册；`snapshot.retentionPerServer` 控制每机保留份数（级联清理事件）。

### 4.7 AI 运维助手（`LitSSHmcp.Agent`）

- **定位**：App 内置的大模型运维智能体，让用户"配置模型即可用自然语言运维"，无需依赖第三方 AI 客户端配置 MCP。
- **技术栈**：`Microsoft.Extensions.AI`（`IChatClient` 抽象）+ 官方 `ModelContextProtocol`（**客户端**）+ OpenAI 兼容端点连接器（`Microsoft.Extensions.AI.OpenAI`，覆盖 DeepSeek/Qwen/Kimi/GLM/硅基流动/Ollama）。
- **通道（多 MCP 宿主）**：`McpToolHost` 持有一个 `McpClient`，两类来源——① **内置** LitSSH MCP：`ForBuiltin(launch)` 以 **stdio 子进程**启动本机 `LitSSHmcp.McpServer`（发布包内置 `mcp/LitSSHmcp.McpServer.exe`，`AgentPaths` 自动探测/可配置），**可在 `agent.mcpServers` 中停用**（停用则跳过 exe 解析，缺 exe 不再阻断助手启动）；② **外部 MCP**（`agent.mcpServers` 中 `builtin=false` 且 `enabled=true` 的条目）：`McpToolHost.Create(cfg)` 按 `transport` 走 **stdio**（`command`/`args`/`env`）或 **http**（`HttpClientTransport`，SSE / Streamable HTTP 自动探测，`url`/`headers`）。`AgentRuntime.StartAsync` **并行连接**内置与外部 MCP（外部服务器之间也并行，单台 10 秒超时，失败只降级为 `McpWarnings`，不阻断会话）；桌面端内置宿主由 `McpBuiltinHostPool` 按「身份 + 会话工作目录 + 配置代际」复用，App 启动 3s 后后台预热最可能打开的会话，全部宿主由 `AgentRuntime.Hosts` 持有并在 Dispose 时一并关停。工具装配：内置工具**原名保留**，外部工具**仅在与既有工具重名时**加服务器前缀（`<serverId>_<tool>`，冲突再加序号）并把映射写入系统提示；`availableGroups`（能力边界段）只统计**内置**工具，外部工具不计入。`McpServerValidator.ValidateAsync` 提供**启用前连接校验**（`initialize` + `tools/list`，15 秒超时，返回工具数 / 错误）。**所有内置操作经 MCP 工具**，故审批/过滤器/审计哈希链/工具分组开关原样生效；**外部工具不经本程序审批/过滤**，仅按其自报 `annotations.readOnlyHint` 参与只读过滤（系统提示写明该安全边界）。
- **对话循环**：`AgentSession` 手动驱动"模型→工具调用→结果回灌"循环（`FunctionCallContent`/`FunctionResultContent`），可约束最大轮数、裁剪上下文、推送工具轨迹事件。本地工具不计入远程工具轮数，但对**连续相同本地工具入参**（10 轮提示、40 轮停止）和**同一 spill action+handle**（10 轮提示、24 轮停止）做循环保护，避免同一落盘结果被无限 grep/read。MCP `CallToolResult` 进入模型前经 `McpToolResultNormalizer` 归一化（structuredContent 优先、content 回退），避免两份同构 JSON 占用上下文；工具运行中通过 `ToolProgress` 心跳/MCP progress 上报已耗时与阶段。
- **AI 定时任务**：`LitSSHmcp.Agent/Scheduling` 提供 `AiTaskConfig`/`AiTaskStore`/`AiTaskSchedule`/`AiTaskTemplates`（6 个只读巡检模板）；`AiTaskReportStore` 生成 Markdown 运行报告，任务窗口可打开；（一次性/间隔/每日/每周/每月、下次运行计算、租约与运行历史）；桌面 `AiTaskScheduler` 在 App 运行期调度并支持启动补跑，`HeadlessAgentRunner` 以只读/轮数/超时/token 预算装配独立 `AgentRuntime`；`WindowsAiTaskService` 可注册 `schtasks`，以 `LitSSHmcp.App.exe --run-ai-task <id>` 在 App 未运行时无界面执行。
- **本机多终端（v1）**：宿主向 `AgentRuntime.StartAsync(extraTools:)` 注入 `LocalShellOpenTool` 与 `LocalShellManageTool`/`LocalShellStopTool`；`AiTerminalBroker` 按 AI 会话隔离 `LocalTerminalSessionViewModel`，单个会话最多 4 个 `term-N` 长驻终端，满额优先回收已完成终端。`local_shell_open` 走本机命令策略与逐次审批后以 `captureOutput:false` 启动（最长 8 小时），命令脚本同步写入后立即返回，不阻塞模型；`local_shell_manage(action=read)` 从 `TerminalOutputBuffer`（256KB ring）按 `cursor` 分批增量读取并清理 ANSI/内部标记，`local_shell_stop` 依次取消、Ctrl+C、5s 宽限后终止 Job Object 进程树并移除终端标签。`local_shell` 支持可选 `terminalId`：省略时使用会话默认共享终端，传入空闲的 `term-N` 时经 `AiTerminalBroker.RunAsync` 注入一次性命令（原长驻任务未结束时拒绝）；命令完成后终端仍保留，便于继续注入或读取输出。v1 不提供任意 stdin 写入；命令须为**单条简单命令**：引号外的 `;`、`&&`、`||`、`|`、`&`、重定向、反引号、`$()`/`@()`、脚本块、括号/方括号表达式、换行与未闭合引号一律拒绝，`cmd`/`powershell`/`pwsh`/`bash` 等嵌套 shell 直接拒绝（引号内普通文本与行首 `&` 调用运算符放行）；裸 shell/REPL、`Start-Process`/`Start-Job` 等后台化写法同样拒绝，`tail -f`/dev server/构建/下载等长驻命令放行。「总是允许」按完整命令行精确匹配，不做前缀放行；默认白名单不含解释器/脚本运行时（python/node/java 等），需要时由用户显式添加。终端复用现有 `Sessions` 标签实时展示，标题带 `[AI-进程Id]`；关闭标签、删除 AI 会话或关闭会话窗口分别经 `CloseTerminal`/`CloseSession`/`CloseAll` 回收。Web 端仍不注入本机终端工具。
- **技能**：`SkillRegistry` 加载 markdown 技能（子目录 `SKILL.md` + 可选 `references/`，兼容根级 `*.md`）；解析顺序 `ResolveDir`（显式 `agent.skillsDir` → 稳定目录 `<数据目录>\skills`（默认 `%APPDATA%\LitSSH\skills`） → 随包 `skills/`）。首次使用复制随包技能；稳定目录已存在时只补装**新的内置技能目录**（技能级清单 `.litssh-bundle.json` v2），**不覆盖**已有文件/目录、删除不复活。模型侧统一 `skill(action=match|list|read)` 工具（索引模式只注入索引，激活技能注入正文/核心章节；参考文件只列当前激活技能）。系统提示还包含工作区 `ops_doc_read(action=list|read)` / `ops_doc_write(mode=overwrite|append|patch)`、`update_plan` 等。
- **大结果落盘**：`SpillStore` 把超过 `toolResultMaxChars` 的工具结果写入 `spillDir`（默认 `<数据目录>\spills`，即 `%APPDATA%\LitSSH\spills`；按 `spillRetentionDays` 清理），上下文只保留预览 + `spill://<handle>`；`SpillTools` 提供 `spill(action=list|read|grep|json)`（JSON 落盘自动 pretty-print，`json` 可按 `data.sections.resource` 等路径读取）。`AgentSession.BuildToolResultContextText` 负责落盘或退回截断。按工具类型预算（快照/日志/批量/拓扑）先在 `ToolResultSummaryBuilder` 生成紧凑摘要，再落盘完整原始结果。Web 会话以 `scopeSpillByOwner:true` 装配，文件落到 `spills/<用户Id>/`，列举/读取/搜索只能看到当前用户句柄；桌面默认仍使用根目录（单用户进程）。
- **子代理隔离**：`SubAgents`（`run_subagent`）把独立只读取证任务交给一个**隔离的 `AgentSession`**（MCP/技能/落盘只读工具，另含 `fleet_query`；无工作区写与递归），只把结论摘要作为工具结果返回主上下文；受 `agent.enableSubAgent` 控制，轮数由 `agent.subAgentMaxIterations`（默认 8，1-20）控制，超时由 `agent.subAgentTimeoutSeconds`（默认 240，30-3600）控制，摘要上限 `agent.subAgentSummaryMaxChars`（默认 2000，500-8000）并在返回前截断。系统提示按“预计 3 个以上只读工具/大日志先委派”路由；`agent.autoSubAgentRouting`（默认开）在用户请求命中“全面巡检/多台/大日志/影响面”等复杂只读特征时，由主会话先自动调用 `run_subagent` 预取证，摘要以临时 System 消息注入，失败静默回退主会话。子代理继承父会话 `ToolPolicy` 与 `PlanMode`（每次调用实时读取，运行期切换立即生效），`Deny` 工具/计划模式写操作在子代理内同样拒绝；子代理 token 在结束、失败或取消时回传父会话；父子/并行子代理共用 `SessionCostBudget` 账本，每次模型响应原子累加增量 token，预算检查读取全局总量后判断 `MaxSessionCost`。
- **批量只读查询（fleet_query）**：`FleetTools` 把内置只读目标工具（`ssh_snapshot_get` / `log_query` / `docker_query` / `service_query` / `java_diagnostics` / `mysql_query` / `redis_read` / `app_health_snapshot` 等）并发扇出到多台服务器/数据源/应用，聚合成功/失败与每台摘要；仅允许只读目标工具，写操作/未知工具拒绝，目标工具仍受会话 `ToolPolicy` 约束；默认并发 4、最多 100 目标、结果按 18k 字符预算截断。用于 100 台规模的同构巡检，避免逐台调用爆上下文。
- **批量变更（fleet_change + ssh_execute_fleet）**：MCP `ssh_execute_fleet` 一次人工审批 + 命令过滤/审计/全局写锁，在最多 100 台上执行同一条**非脚本、非交互**命令，逐台返回结果；Agent `FleetChangeTools` 强制 `plan → dry_run（ssh_test_connection 连通性）→ canary（1 台）→ apply（其余目标）→ rollback（已变更目标）`，canary/apply/rollback 必须 `confirm=true`，apply 前必须 canary 成功且计划含 `rollbackCommand`；脚本文件仍走单目标审批。系统提示同步批量变更安全流程。计划持久化到 `agent.db`（`agent_fleet_plans`，owner/会话作用域、2 小时 TTL，支持最近计划恢复）；`ssh_execute_fleet` 通过 MCP progress 通知逐台上报，桌面面板轮询展示阶段与逐台状态并支持取消（不自动回滚已成功目标；Web 入口暂时隐藏，保留实现）；`fleet_targets` 只读工具按 `ssh_list_servers` 可见范围提供目标选择，plan 阶段拒绝未知/无权/无 exec 目标；删除会话同步清理计划，桌面支持手动删除计划（Web 入口暂时隐藏）。
- **Prompt Caching 指引**：系统提示（含技能/资产清单）与工具定义为**每轮不变的稳定前缀**，可变内容（用户消息/工具结果/摘要）在后，利于 OpenAI/DeepSeek 等 **provider 端前缀缓存**（前缀 ≥1024 tokens 才生效）；保持系统提示、技能、工具分组稳定即可持续命中；修改后首轮会重建缓存。**OpenAI 官方端点额外注入 `prompt_cache_key`**（`ResilientChatClient.ApplyCacheKey`，`ChatCompletionOptions.Patch`：key=`litssh-`+SHA256(providerId+Model) 短哈希；仅空 endpoint/api.openai.com 及其子域，非官方端点与调用方自带 factory 时不动）——同模型跨会话/跨用户也稳定命中自动前缀缓存。
- **提示词组装**：`SystemPromptContext` + `PromptComposer` 将提示词拆为核心行为、模式、能力包、动态工具路由、技能索引与尾部智能体段；`Build` 仅作为兼容包装。短路由按 `availableGroups` 动态生成，资产清单/技能索引有字符上限，详细内容通过 `mcp_usage_guide`/`skill(action="read")` 按需读取。
- **输出风格**：`SystemPromptBuilder.AppendResponseStyle` 按 `agent.responseStyle`（concise/standard/detailed）注入"结论先行、只讲重点、控制篇幅"的运维风格要求，配合各模型 `maxTokens` 控制输出 token。
- **智能体（Agent）**：`agent.agents` 预置 3 个（chat/ops/db，可编辑/删除/新增）+ `agent.activeAgentId`；智能体 = 系统提示附加段 + 可选回答风格覆盖。附加段渲染为**提示词最末尾**的 `## 当前智能体` 段（`SystemPromptBuilder.AppendAgentSection`），切换经 `AgentRuntime.SetActiveAgent` → `AgentSession.SetSystemPrompt` **就地热更新**（不重连 MCP、不改工具集）——因智能体段在尾部，切换只使**尾部前缀缓存**失效，其前的稳定前缀（基础约定/技能/MCP 说明）持续命中；**风格覆盖（方案 A）**：全局 `## 回答风格` 段保持原位恒用 `agent.responseStyle`，智能体的 `responseStyle` 覆盖值写在尾部智能体段并声明"覆盖上方篇幅规定"（零一次性缓存成本）。**按会话记忆**：`agent_sessions.AgentId` 列（`ContextStore.Get/SetSessionAgentIdAsync`），打开会话恢复、切换持久化并更新 `agent.activeAgentId`；回退链 = 会话 Id → 全局默认 → 第一个 → 无智能体。UI：主窗口输入区与临时聊天头部的智能体下拉（末项直达设置 Tab），忙时拦截；临时聊天选择不持久化（默认 chat，可由调用方传 `initialAgentId`，MySQL 工作台「AI 分析此 SQL」传 `db` 并只预填 SQL 代码块）。系统提示安全段含**软件变更护栏**（不擅自安装/升级/卸载软件包、改系统级配置，需用户同意）。
- **长期记忆 / RAG**：`EmbeddingClientFactory`（OpenAI 兼容 embeddings，**向量化走远程 API，向量存储/余弦检索在本地** SQLite）+ `AgentMemoryStore`（`agent.db` 的 `agent_memory` 表存向量；结构化列 kind/key/assetIds/tags/freq/updatedAt/status；Web 隔离模式新增 ownerUserId/scope(team|private)/version，成员读团队+自己私有、写自己私有，管理员维护团队，旧库自动迁移为团队记忆）+ `AgentMemoryService`（索引/召回 + 结构化记忆 Save/Update/List/Delete + **质量门**：敏感词拒绝/过短拒绝/近重复(余弦>0.92)合并，同资产且根因/处置明显不同的近重复不自动合并；raw 片段仅成功轮入库、日志型压缩≤200字、按会话分桶（默认 50 条/会话，`agent.memory.rawKeepPerSource`）、入库前统一脱敏；召回**结构化/raw 分开检索**（结构化可占满 topK；raw 已降级为「问题+证据路径+结论摘要」的线索，仅在结构化不足时补位≤2 条，`[volatile]` 快照事实降权）、时间衰减（`recencyHalfLifeDays` 默认 30 天）+ 频次微调、注入预算（`maxRecallChars` 默认 1500）、FTS5 词法索引（BM25 排名，带中英文运维同义词查询改写与精确短语轻量重排，中文额外 LIKE 子串兜底）与向量分数轻量混合，可选 `memory.rerankProviderId` 独立模型对 top 候选重排（失败回退规则排序）、查询向量缓存 + embeddings 超时（`embeddingTimeoutSeconds` 默认 5s）、阈值 `agent.memory.recallThreshold` 默认 0.45（按 qwen3 向量分布重校准；旧配置恰为旧默认 0.15 的由 `ConfigMigrator` v8→v9 一次性迁移并写回，运行时只读不改写；设置界面「长期记忆」区可在 `topK` 同行直接修改，保存时归一化到 `(0,1]` 并回显，用户可自由设回任意有效值），结构化与 raw 均用「绝对下限 + 本类 top1 相对阈值」（raw margin 0.8、结构化 0.5 以免误杀同主题经验），FTS 词法加分 0.08 / 短语 0.02 不足以让余弦≈0 的噪声独立越阈；结构化召回标签带时间（>30 天时 mo/y）与资产，失败教训用 `tags=pitfall`；短追问召回查询由 `MemoryRecallQueryBuilder` 拼接最近 1–2 轮用户文本与已解析资产（不调用模型）；存储层按 Kind/Status/资产预过滤并限制扫描行数 5000）；`AgentRuntime` 经 `DocumentIndexer` 增量索引工作区文档（按文件 hash + embeddings 模型判断是否重建，`DocumentChunker` 分块并原子替换旧 chunk；`agent_doc_state` 记录文档状态，换模型自动重建）、成功轮对话落库，`AgentSession` 在发送前**自动召回相关记忆**，与 Graph-RAG 合并为一条**临时** System 上下文（回合结束即移除）；召回前用本轮 Graph-RAG 命中的种子资产 + 本轮工具参数实际触达的资产（`serverId`/`assetId`/`dataSourceId` 等，按资产清单解析成规范 ID）过滤记忆：其他资产已归属的 raw 片段排除，未标注资产的通用经验保留；召回标签显示“名称 (主机) [ssh:xxx | serverId=xxx]”（ID 双形：`ssh:` 为图谱 ID、`serverId=xxx` 才是可直传 MCP 的裸 ID；资产清单服务器行同样补 `| serverId=`）或“通用/资产未标注”。启动后每进程后台执行一次幂等维护：`MemoryAssetBackfiller` 从会话工具参数与内容文本回填历史 raw 的资产归属（attributed/multi/unknown，后两者降权），`ExperienceDistiller` 把 resolved 事件蒸馏成 `agent_consolidation_candidate` 待确认草稿（不进召回，经 `ops_memory_write action=drafts/confirm_draft/reject_draft` 确认），`agent_recall_log` 记录每轮召回命中/阈值并在回合收尾回填 Referenced/Corrected，`MemoryRecallGoldenSetTests` 用真实会话语料做 Recall/MRR 回归门禁。写入门禁禁止不同资产、内容不同的经验复用同一 key 覆盖，近重复内容仅在资产有交集或内容相同时合并；终端 AI 复用同一记忆服务，作用域固定为当前 `ssh:<serverId>`，可在抽屉中关闭或清空本服务器终端片段。模型侧经 `ops_record(action=memory_save|memory_update|memory_delete)`/`ops_memory_list` 工具主动写入（`kind=task|script|asset`，同 key 合并=频次+1、旧路径 `superseded` 退役），系统提示固化「先查后做/成功后记」+ 内容质量规则（不记一次性问答、日志只记路径+关键行、assetIds 必填、凭据绝不入库）；受 `agent.memory.enabled` 开关（关闭=不注册工具、不注入提示段；embeddings 配置不全时静默禁用）。**版本与回滚**：更新/删除/归档前把当前行快照写入 `agent_memory_history`（含向量、owner/scope、状态/频次）；桌面「记忆管理」通过右键菜单查看历史/归档/删除，右键历史版本回滚；管理员 Web API（`/api/admin/memory` 列表/历史/回滚/归档，非管理员 403）与 Web SPA 顶栏「记忆库」入口（仅 admin 可见，弹层支持筛选/查看历史/回滚/归档）提供同等能力，回滚本身也会先归档当前状态；`ClearAsync` 同时清理历史（更换 Embeddings 模型后旧向量不可复用）。历史保留：每个 MemoryId 仅保留最近 40 版（更新/归档/回滚后自动裁剪），已删除记忆的孤儿快照保留 30 天后由全局清理删除；桌面「清理历史」与 `POST /api/admin/memory/history/prune`（Web 仅管理员）可手动清理。**事件/事故记忆**：`agent_incident` 表记录一次排障的 现象→证据→根因→处置→结果/置信度/状态（`open|resolved|superseded`），`ops_incident_write(mode=save|supersede)` 写入/取代、`ops_incident_list` 按资产/状态检索；`memory_asset` 关系表在结构化记忆与事件写入/更新/删除时同步维护资产关联（OwnerKind=memory|incident），团队/私有作用域隔离，供后续图谱遍历使用。可复用脚本经工作区 `scripts/`（`ops_script_register` 登记 MANIFEST 台账并同步 kind=script 记忆）。**资产图谱注入**：`AssetGraphPromptFormatter`（Core/Services/Topology，纯函数、≤2000 字符、只含人工配置、无时间戳/发现细节以保前缀缓存）把服务器/数据源/应用/关系渲染为稳定摘要，超长时**先丢关系、再按行截断**并提示改用 `topology_*` 查完整细节，以 `## 资产清单(拓扑快照)` 段注入系统提示（插在 MCP 服务器约定之前，仅 topology 工具组启用时）。**Graph-RAG（P2）**：`AssetGraphContextProvider` 在每轮发送前匹配问题中的已知资产 ID/名称或显式写出的资产 ID（ssh:/ds:/app:/service:/container:/domain:/cert:），未命中时直接跳过（不再对普通词做 search）；命中后用 `topology_query(action="neighbors")` 拉 1 跳邻域，与记忆召回**并行**合并为单条临时 System 上下文注入（图谱 3s / 召回 5s 超时，失败发 `Warning` 事件；回合结束移除，不改变工具集）；App 以「资产图谱」步骤展示，Web 推送 `asset_graph_context`。记忆召回/资产图谱作为 `IsInfo` 步骤随轮次落库，桌面自动刷新/重启与 Web 历史均可回看；`AgentTranscript.BuildTrace` 仍排除 `IsInfo`，不会把注入内容伪装成模型工具轨迹。`ToolFilter` 按 `allowedToolGroups` + 只读模式裁剪工具。
- **Graph-RAG 门控/并行**：Graph-RAG 只用本地资产清单命中或问题中显式写出的资产 ID（`ssh:`/`ds:`/`app:`/`service:`/`container:`/`domain:`/`cert:`）作为种子，不再对普通词调用 `topology_query(action="search")`；无种子直接跳过。图谱 1 跳邻域与记忆召回**并行**，记忆先用已知/显式种子过滤，图谱的 RelatedAssetIds 不再串行回填；超时/失败只发 Warning。子代理复用主代理 BasePrompt + 只读/不可信数据安全约束；技能参考文件只注入当前激活技能目录，索引模式不注入。
- **诊断/变更报告契约**：`OpsRecordTools`（`ops_record(action=diagnosis|change)`）把一次排障/变更固定为 现象/证据/根因/处置/验证/影响面/回滚/置信度，返回报告文本供最终回答直接使用；有记忆时同时写入 `agent_incident`（验证/影响面/回滚并入处置轨迹），`mode=change` 强制 verification+rollback；无记忆/只读模式降级为只生成报告的只读工具。系统提示增加契约段，与事件时间线/复盘共享同一结构。
- **事件/资产画像洞察**：`TimelineTools` / `AssetProfileTools` 经 `InsightTools` 合并为只读 `ops_insight(action=timeline|asset_profile)`；timeline 支持 incidentId/sessionId，asset_profile 按资产返回图谱 1 跳邻域/影响面/记忆事实/历史事件/脚本经验。**仅在记忆启用时注册**，无记忆时不占默认工具面。
- **健壮性**：`ResilientChatClient`（`DelegatingChatClient`）为每模型提供**并发上限 + 单次超时 + 瞬时错误重试**（流式仅在首包前重试）；`ChatErrorClassifier` 把异常分类为 `auth/rate_limit/timeout/network/server/bad_request` 供 UI 提示；`ContextStore.PruneAsync` 按保留策略裁剪会话/消息；系统提示内置提示注入防护。
- **上下文管理**：`AgentSession.ManageContextAsync` 每轮发送前按 **user 轮边界**丢弃最旧整轮（保证 `tool_calls↔tool` 配对），并同时受条数与 token 双阈值约束；被裁旧轮经 `SummarizeAsync` 压缩为**滚动摘要**（`autoSummarize`，结构化字段：目标/状态/主机端口/操作/错误/待办/必须保留）后作为一条 System 消息注入。`ReplaceHistory`（编辑/重发）会清空摘要。工具结果注入上下文前按 `toolResultMaxChars` 截断；`CompactIfNeededAsync` 在每步工具后复查，超限时 `CompactToolResults` 将本轮较早的工具结果替换为占位符（保持 `CallId` 配对）。
- **发送前修复 + 用量观测**：`AgentSession.RepairOrphanToolCalls` 在构造/`ReplaceHistory`/每轮发送前扫描历史，为缺失结果的 `tool_calls` 补合成结果（与轮内 catch 构成双层防护，避免严格端点报 400）；`RecordUsage` 除真实输入/输出外还读取 `UsageDetails.CachedInputTokenCount`（`SessionCachedInputTokens`/`LastRequestCachedInputTokens`），供顶部显示**缓存命中率**（见 `docs/AGENT_HARNESS_REVIEW.md`）。
- **工具执行策略**：同一轮多个 `tool_calls` 时，**只读且非破坏性**的并行执行、其余串行；结果/事件/历史按**原始调用顺序**回填（`AgentEvent.CallId` ↔ `AgentStep.CallId` 精确映射）；工具结果按 `toolResultMaxChars` **类型感知截断**——日志类（`log_query`/`*_logs`）保留尾部最新内容、其余保留头部；同一轮连续失败（含审批被拒）达 4 次即**熔断停止**，避免空转。
- **图片处理**：发送前经 `AttachmentService.DownscaleImage` 按最长边 ≤1536px 等比缩放（JPEG→JPEG q85、其余→PNG，仅在确实变小或超尺寸时重编码）；`TokenEstimator.EstimateData` 解析 PNG/JPEG/GIF/BMP 尺寸并按分块公式估算图像 token（此前对图片计 0）。
- **会话工具 profile**：`agent.profile` = `auto` / `diagnose` / `change` / `assets` / `chat`；`AgentRuntime.StartAsync` 在 `tools.enabledGroups` + `allowedToolGroups` + `readOnly` 之后按 profile 再裁剪远程/本地工具（diagnose=只读远程 + 非变更探测（ssh_snapshot_refresh/topology_discover）+ 本地记忆/事件写入/plan/subagent/fleet；assets=资产/拓扑/数据源清单 + 拓扑发现 + doc/script；chat=技能/文档/记忆检索 + guide；change/auto=全量），系统提示写入“当前会话模式”，会话内工具集恒定不破坏前缀缓存；桌面「AI 助手设置 → 助手设置」可直接选择 profile（新会话生效）；设置页按最近会话首个用户诉求给出建议，可一键采用但不静默切换。
- **指南按会话裁剪**：`mcp_usage_guide` 默认返回 `summary`（路由优先、不含工具清单）；App 的 `GuideFilterTool` 再按本次会话实际暴露的内置工具名裁剪返回的路由行/工具行（`GuideResultFilter`），避免 profile/只读/分组裁剪后仍向模型推荐不可用工具。
- **斜杠命令与临时聊天**：`AgentViewModel` 解析输入框的 `/命令`（`SlashCommand` 面板悬浮于输入框上方）；`/临时聊天` 打开独立的 `TemporaryChatWindow`/`TemporaryChatViewModel`（纯聊天：不注入技能与 MCP 工具、仅内存、可切模型、关闭即清空，与主任务互不影响）；`/压缩会话` 调 `AgentSession.CompactNowAsync`；`/清空屏幕`（仅清显示）；`/清空上下文`（仅重置模型上下文）。**已移除会话级 `/只读`、`/工具`**：它们会重建 tools 数组导致整段缓存失效；只读/分组改由全局配置（`agent.readOnly`/`agent.allowedToolGroups`）在**运行时启动时一次性**过滤（含本地写工具）+ 写入系统提示，会话期内工具集恒定（缓存前缀稳定）。
- **会话记录与重启恢复**：`agent_messages` 除 `user`/`assistant` 外新增 `role="tool"` 行（紧凑 JSON：tool/args/result/ok/ms）。`AgentViewModel.BuildTranscriptAsync` 是**唯一解析入口**（加载会话、切模型、编辑/重发共用同一历史重建）：UI 还原工具步骤（可展开/重试），模型在该轮 user 之后得到一条文本轨迹（不伪造 function_call 配对）；视觉模型下从最新往回**最多重建 3 张历史图片**，其余只留文本标记。`agent_sessions` 新增 `Plan` 列持久化任务计划。`PersistTranscriptAsync` 按 user→tool…→assistant 顺序落库（结果截断 20000 字符）。`AgentWorkingMemory` 维护当前目标、计划、已确认事实与未完成项，作为临时 System 块每轮注入，回合结束移除；快照目标/事实会导出到 `agent_sessions.WorkingMemory`（v8），启动/切换会话时恢复。`ContextStore.PruneAsync` 按整轮边界裁剪，避免把 user 提示词单独裁掉；被裁消息与会话先归档到 `agent_messages_deleted` / `agent_sessions_deleted`（含 `DeletedAt`/`Reason`），`ReplaceMessagesAsync` 对保留行原地更新、只归档被移除的尾部消息。桌面端首开按**用户轮次**分页读取（`GetMessagePageAsync`，默认最近 `max(10, ColdStartRecentTurns)` 轮），`加载更早` 按页向数据库翻页；分页状态下 `PersistTranscriptAsync` 改用 `ReplaceMessagesFromAsync` 从已加载窗口的起始 `user` 消息 Id 起替换，保留未加载的更早历史。
- **技能加载（两段式）**：`SkillRegistry` 对 ≤800 字符的小技能全文内联；大技能**内联 preamble + 前置 `##` 完整章节（累计 ≤4000 字符）**，其余章节只列标题 + `skill(action="read")` 提示（首个章节即超预算时退回纯索引）；`references/` 与 `*.template.md` 不注入。
- **上下文**：独立 SQLite `%APPDATA%\LitSSH\agent.db`（`agent_sessions`/`agent_messages`/`agent_memory`）。
- **配置**：`AppConfig.Agent`（多 provider、active、systemPrompt、skillsDir、workspaceDir、contextLimit、readOnly、allowedToolGroups、profile、memory、**budget**（单轮墙钟 `maxTurnSeconds` / 会话成本 `maxSessionCost`，0=不限；墙钟在 `AgentSession` 工具循环每轮前检查、成本在父子会话每轮 usage 后按模型价格检查，App/Web 发送前再拦截）、mcpServerPath、**mcpServers**、agents/activeAgentId、maxToolIterations）；API Key 与 **MCP 外部服务器的 `env` / `headers` 值**纳入 DPAPI `enc:` 加密（`ConfigService.EncryptSecrets/DecryptSecrets` 按 `KEY=VALUE` / `Name: Value` 的分隔符后取值处理）。`mcpServers` 首条固定为内置 `litssh`（`Builtin=true`，`Normalize` 负责回填/置顶），其余为外部条目（`transport`=stdio|http，含 `enabled`/`lastError`/`lastValidatedAt`/`lastToolCount` 校验记录）。
- **UI**：`Views/AgentWindow`（按"用户指令(时间)/工具过程/回答(时间与耗时)"的轮次展示 + `Controls/MarkdownBox` Markdown 渲染 + 工具过程可折叠 + 任务计划面板；输入区「计划/执行模式」旁有**「连接器」按钮**——弹出 MCP 清单可勾选启停，勾选即 `AgentViewModel.ToggleConnectorAsync` 保存配置并重建运行时，状态来自 `AgentRuntime.McpHostStatuses`）+ `Views/AgentSettingsWindow`（六个 Tab：**助手设置 / 大模型设置 / 归档记录 / 智能体 / MCP 服务器 / 提示词模板**；**非模态单实例**——`AgentWindow.OpenSettings` 用 `Show()` 打开、已打开时 `SelectTab` + `Activate`，Owner 为 AI 助手窗口、关闭后重载 provider/会话/模板；MCP 页左侧服务器列表 + 右侧编辑表单，含「校验连接」「启用/停用」「删除」，Tab 定位按 Header 文本）；主窗口左侧「AI」导航打开常驻 `AgentView` 页面，可弹出为独立 `AgentWindow`（共享同一 ViewModel，切换页面/收回不中断任务）；主菜单仍可打开独立窗口。

## 5. WPF 管理界面（LitSSHmcp.App）

- MVVM：`Views/`（窗口）+ `ViewModels/`（`INotifyPropertyChanged` + `RelayCommand`）。
- **ViewModel 的 UI 边界**：交互统一走 `Services/IUserDialogService`（默认 `UserDialogService` 包 `MessageBox`），ViewModel 不再直接弹窗；构造函数可选注入，未注入时用默认实现，便于测试替换。已迁移：主界面、服务器/数据源/应用/远程桌面管理、端口转发、同步、触发、拓扑关系、批量执行、数据库工作台、配置导入导出、远程复制、远程文件浏览器；ViewModel 已无直接 `MessageBox`，剩余仅视图层。结构门禁冻结 `MessageBox.Show` 基线（79→75），只降不升。
- **AI 助手 ViewModel 拆分**：`AgentViewModel` 只保留会话/对话编排；侧栏分组与折叠偏好归 `AgentSessionSidebar`（`Groups`/`SidebarItems` 仍由 VM 转发给 XAML）、附件收集解析归 `AgentAttachmentManager`、拖拽排序纯计算归 `AgentSessionOrder`、技能目录/激活 chip 与按会话持久化归 `AgentSkillState`（均可单测）。拓扑图元（`GraphItemVm`/`GraphEdgeVm`/`GraphHandleVm` 等）独立到 `TopologyGraphItems.cs`；影响面/端口/缩放手柄/缩放几何等纯计算归 `TopologyGeometry.cs`，手动布局撤销/重做与持久化归 `TopologyLayoutHistory`。
- **数据库工作台拆分**：Redis 键浏览（SCAN 分页/类型与 TTL 补全/本地过滤/键值读取）归 `RedisKeyBrowser`，宿主状态经委托注入；结果集转 `DataView` 归 `WorkbenchResultView`；对象树/表视图存储过程加载与过滤归 `WorkbenchObjectBrowser`，视图/存储过程定义与 SQL Server 版本分页拆到 `DbWorkbenchViewModel.ObjectDefinition.cs` / `DbWorkbenchViewModel.SqlServer.cs`；CSV/JSON/XLSX 导出归 `WorkbenchExporter`。`DbWorkbenchViewModel` 保留 SQL/列索引/分页等编排，行数控制在 1920 预算内。
- **App 最小组合根**：`Services/IAppServices` + `AppServices` 集中持有 Config/Dialogs/Windows/PortForward 等共享服务并提供 SSH/审计/快照/拓扑/Agent 上下文工厂；`MainViewModel`、Topology/DbWorkbench/Datasource 管理页、设置/同步/触发/远程复制等窗口使用组合根或其工厂，配置实例在宿主内复用；配置冲突后可统一重新加载实现 `IConfigReloadable` 的已打开窗口。
- **窗口创建边界**：`Services/IWindowService` + `WpfWindowService` 作为唯一窗口构造出口（会话/监控/转发/SFTP/互传/设置/AI 助手/快照/编辑对话框/数据库工作台/远程桌面等）；`MainViewModel`、`DatasourceManageViewModel`、`ApplicationManageViewModel`、`RemoteDesktopManageViewModel`、`TopologyViewModel` 不再直接 `new *Window()`，只负责显示、激活与关闭。结构门禁新增“ViewModel 禁止直接创建窗口”。
- **启动门卫（应用锁）**：`App.xaml` **不再使用 `StartupUri`**——`App.OnStartup` 经 `ShowMainWindowThroughLockAsync` 创建主窗口：未配置 `appLock` 先弹 `Views/AppLockWindow`（SetPassword 模式，可「暂不启用」跳过、下次启动仍提示）；已配置则**必须解锁（密码 / `Services/WindowsHelloService`（`UserConsentVerifier`，Hello 不可用自动隐藏））后才 `new MainWindow()`**——未解锁不实例化任何会话/凭据 UI，直接关闭锁窗口=退出。`Services/AppLockMonitor` 订阅 `SystemEvents.SessionSwitch`：Windows 锁屏（Win+L）回来时**模态重锁**（relock 模式，拦截关闭、只能解锁或显式退出）。设置/修改/验证密码走 `Views/AppLockPasswordDialog`（设置 → 安全设置 → 应用锁；修改/关闭前先验证旧密码，失败递进延迟 1s~5s）；解锁/设置结果写审计（`app_lock_set`/`app_lock_unlock`，Gate 类，`Tool=app_lock`）。**托盘常驻**：`MainWindow.Loaded` 后在首帧的 `DispatcherPriority.Background` 调用 `EnsureTray()` 创建 WinForms `NotifyIcon`（避免首次加载 WinForms 阻塞首帧；进程级单例 + 锁，避免重复窗口或重复初始化叠加图标），无需先关闭主窗口；**托盘恢复也过门卫**：`MainWindow.RestoreFromTray`（双击托盘 / 菜单「显示主界面」）在已配置 `appLock` 时先弹模态解锁窗口（relock 模式），解锁后才 `Show()` 主窗口（主界面本就可见时只激活、不解锁）；**最小化到托盘时快照式隐藏所有可见的独立顶层窗口**（`_trayHiddenWindows`，恢复时按快照逐个 `Show`、已关闭的跳过；托盘期间新弹出的窗口如审批弹窗不进快照、照常显示）。**配置读取 fail-closed**：启动门卫与托盘恢复使用 `IStrictConfigService.LoadStrictAsync`，配置文件存在但损坏/无法解析/迁移失败时抛 `ConfigLoadException` 并退出或保持隐藏，绝不以默认配置继续进入；首次启动缺少配置文件时仍正常创建默认配置。
- 窗口清单：
  - `MainWindow` / `MainViewModel`：主界面壳层。左侧图标导航栏 + 右侧**主区域页面宿主**（按 `MainPage` 切换）：**主页**（服务器列表 + 会话标签）、**SSH 服务器管理**（`ServerManageView`）、**数据源管理**（`DatasourceManageView`）、**应用管理**（`ApplicationManageView`）、**远程桌面**（`RemoteDesktopManageView`，RDP / VNC 连接管理，连接在 `RemoteDesktopSessionWindow` 内嵌多标签窗口打开）。内嵌 VNC 由 `VncWebHost` 在 `127.0.0.1` 临时端口托管 noVNC；桥接 token 与 VNC 密码只放 URL fragment 并由页面读取后清除，`/websockify` 同时校验 token、`Origin`、`Host`，静态资源经 `PathGuard` 解析链接后限定在 novnc 根内。资产拓扑/审计日志仍为独立窗口；**关闭主窗口**时弹「最小化到托盘 / 退出程序」（关闭弹窗/取消 = 不退出；WinForms `NotifyIcon` 启动即常驻，后台继续运行、双击托盘图标恢复，已启用应用锁时恢复前先解锁）；**「退出程序」= 整个应用退出**：`ShutdownMode.OnMainWindowClose` + `Services/AppShutdown.IsShuttingDown` 标记——主窗口关闭即 `Application.Shutdown` 连同所有独立窗口一起退出，各窗口 `OnClosing`（`SshSessionWindow`/`RemoteDesktopSessionWindow` 的「还有活动会话」确认、分离窗口的「收回主窗口」）见标记后跳过，保证退出不被中断；
  - `ServerEditWindow` / `ServerEditViewModel`：服务器新增/编辑；  - `DatasourceManageView` / `DatasourceManageViewModel`：数据源增删改、连通性测试与**打开数据库工作台**（主区域页面，不再弹窗）；工作台为独立窗口 `DbWorkbenchWindow` / `DbWorkbenchViewModel`（SQL 数据源：对象浏览 / SQL 查询 / 分页；Redis：键浏览 `IRedisKeyExplorer` + 命令输入；两者：**片段**（按「数据源·库」收藏与追加，`Services/DbSqlSnippetStore`）/ 结果复制 / 导出 CSV，复用 `IDatabaseExplorer`、`IRedisKeyExplorer` 与驱动 `QueryAsync`），顶部**只读/写入模式**开关（默认只读，强视觉区分）；写操作经 `SqlFilterService.CheckWrite` 拦截 + 敏感语句确认 + `AuditLogService` 审计，只读数据源禁写；
  - （原「拓扑关系管理」窗口已并入下方「资产拓扑」可视化编辑器，不再单独提供）
  - `ApplicationManageView` / `ApplicationManageViewModel`：应用(`app:`)节点维护（含 Docker 容器名 `ContainerName`；主区域页面，不再弹窗）；
  - `AuditWindow` / `AuditViewModel`：命令/SQL 审计查看、CSV 导出、**含归档**（永久保留的历史表）、**校验完整性**（哈希链；按钮忙碌态 + 可复制结果弹窗，弱签名/缺少密钥分别提示）；**非模态独立窗口**（不置顶，可与主界面同时操作）；
  - `AppSettingsWindow`（底部 **设置** 入口，多 Tab）：`AppearanceSettingsView` / `AppearanceSettingsViewModel`（全局 **界面主题/强调色**，写入 `ui.theme`/`ui.accent`）；`TerminalSettingsView`（终端记录 / 本机终端等）、`SnippetEditorView`（命令片段）；`SecuritySettingsView` / `SecuritySettingsViewModel`（**应用锁**设置入口：状态展示 + 设置/修改密码 + 关闭应用锁，Hello 可用性提示；以及 **MCP 全局开关**、命令/SQL 过滤、文件传输、主机密钥、发现路径、限流、审计策略、**审批通道**、**审批模式**、**查询结果脱敏**）；`ToolGroupsView` / `ToolGroupsViewModel`（勾选 `tools.enabledGroups`）；`ConfigTransferView` / `ConfigTransferViewModel`（配置导入/导出）、`StorageSettingsView` / `StorageSettingsViewModel`（本机数据目录占用统计；展示配置/库迁移状态；清理 Memory 历史、过期 spill、孤儿会话目录、审计归档（清理后重建剩余记录哈希链））；`PerformanceDiagnosticsView` / `PerformanceDiagnosticsViewModel`（**性能诊断**：进程/GC、MCP 宿主池、最近启动/AI/刷新耗时与 `PerfLog` 尾部，支持复制诊断；托盘菜单可直达）；`AboutView`（**关于**：简介、最近更新亮点、开源许可、MCP 核心能力、桌面 App 核心功能与技术栈，版本号取自程序集）；
  - `TopologyWindow` / `TopologyViewModel`：资产拓扑可视化 + 自动发现入口；**非模态独立窗口**（不置顶，可与主界面同时操作）。`runsOn` 的应用**与数据库**都内嵌在所属服务器区块内（一眼看出服务器上运行了哪些服务/库），节点标题附带端口（如 `订单库 :3306`），`connectsTo`/`canAccess` 以带类型标注的连线绘制，数据库运行在所连服务器上时省略冗余 `canAccess`，自动发现结果只作为证据、不绘制在主图；鼠标悬浮任一节点显示详情（主机/端口/账号/类型/描述/标签，密码等敏感信息不展示）。连线绘制在**服务器区块之上、叶子节点之下**，采用**避障正交路由**（Hanan 栅格 + A*，不直穿其它节点；端点从四边中点择优；源/目标所在服务器区块对其子节点透明，可进入 `runsOn` 嵌套区块；回退 Z 形），拐角圆角化，起点圆点、终点箭头；交叉处过桥。**可交互编辑**：拖动/缩放节点（拖服务器带动子节点；位置按「起点 + 总位移」绝对推导、往返不漂移；**四角手柄 + 四边内侧直接拉伸**，最小尺寸 80×36）、选中节点从边中点端口**拖拽建边**（自动推断类型并做逻辑校验，含 `runsOn` 每节点唯一）、**点选连线删除**（仅删除手动关系 `config.Relations`）、拖动连线**端点锚点**指定接边位置、**网格吸附**、**Ctrl+Z/Y 撤销重做**、「重新自动布局」；手动布局存 `%APPDATA%\LitSSH\topology-layout.json`。画布支持**无限平移/缩放**（滚轮缩放、适应窗口、`Ctrl+0` 重置；右上角**「更多操作 ▾」**下拉含 ＋/－/适应/100%/刷新/**导出图片…**）；关系属性面板可拖动；拖动节点进出服务器时按**几何落点**修改运行环境字段（完全落入=设置 SSH 运行目标、拖出=确认清除、部分重叠=禁止回退），落点判定见 `TopologyViewModel.EndNodeDragAsync`。`runsOn` 托管的子节点用**点线边框**渲染；画布有**网格背景**且移动/缩放吸附 10px；调整大小与其它节点接触时就地停住、被挡后以当前几何**重锚**（反向拖动无死区），服务器缩小时托管子节点自动收紧、**不参与** `ServerOverlapInvalid` 校验；手动锚点通过 `FixedFromSide/ToSide` 固定侧向、移动/拖动过程（快路由）也不漂移；拖动过程跳过过桥计算并跳过吸附后未位移的重算以降低卡顿。画布网格用独立 `GridLayer`（`DrawingBrush.Transform` 跟随缩放/平移，任何缩放/平移后边缘都有网格）；空白处**左键按住即可平移**（不再用中/右键）；指针悬停节点四边/四角切换缩放光标（**四边按下即可拉伸该侧**）、节点上切换移动光标；节点**右键菜单**打开 `NodeRelationsWindow` 列出该节点相关关系并可编辑（`RelationRules` 校验）/删除（列表用节点名、当前节点红色加粗、悬浮显示 ID）。解除运行环境后由 `RelocateOrphanedStandalone` 将残留的独立节点移到就近空白处；同走廊连线不再分道错位（`LaneGap=0`，连接点可重叠）。旧版画布已移除服务/容器/部署/域名/端口/证书图层与过滤，也不再生成待确认节点；关系类型下拉只保留人工主图适用的 7 种并显示中文。Docker `runsIn` 成员以缩进表达两级归属。
  - `AssetTopologyExplorerWindow` / `AssetTopologyExplorerViewModel`：新版**只读结构化拓扑**，从 `GetCuratedGraphAsync` 读取人工主图；四个标签页为服务器泳道、应用链路、依赖矩阵、配置建议。支持搜索、跨服务器依赖筛选、多跳链路、服务器间关系矩阵，并可扫描配置建议、运行配置体检、批量应用高置信度建议；选中服务器时可查看快照发现证据，但证据不写入主图。
  - `McpToolsView`（设置窗口 Tab「MCP 工具说明」）：展示 MCP 接入配置 + 意图路由表 + 全部工具的参数/用法。内容来自 `docs/TOOLS.md`（以 `EmbeddedResource` 嵌入 `LitSSHmcp.App.csproj`），因此**与 MCP 服务器端工具注解共享唯一事实来源**：工具变动时须同步 ① `src/LitSSHmcp.McpServer/Tools/*.cs` 的 `[McpServerTool]`/`[Description]` 注解（`mcp_usage_guide` 清单由其反射生成，无需手改）② `docs/TOOLS.md` ③ `Program.cs` 的 `WithTools<T>()`；三者一致性由 `tests/LitSSHmcp.McpServer.Tests` 守门。左侧按 **`概览与接入` + 15 个工具分组**展示，分组标题为 `## <中文名>（<分组键>）`，分组键与「工具分组设置」的 `tools.enabledGroups`（`ToolGroups.All`）保持一致；`### \`工具名\`` 计为工具，其它 `###` 子标题并入章节内容。
  - `SyncWindow` / `SyncViewModel`：文件/文件夹**单向同步**任务编辑（方向联动、调度三选一、`SyncFileFilter` 文件过滤 glob、远程↔远程「使用内网地址」）。本地↔远程走 Core `SyncService`（SFTP 按 `size+mtime` 比对、临时文件 + rename 原子落盘）；远程↔远程走**服务器端 `rsync` 直连**（`RemoteCopyCommandBuilder.BuildRsyncSyncCommand`，`SyncService.CheckRemoteRemote` 校验两端 rsync 与认证：源机免密优先，否则 `sshpass`+目标密码，失败时给出源机免密配置命令）。`App/Services/SyncScheduler`（轮询 + 指数退避重试，仅 App 运行期执行）；`Core/Services/Sync/SyncStateStore` 落盘上次运行时间/结果（`sync-state.json`）；结果经 `Views/ResultDialog` 模态展示（正文可复制）。配置 `syncTasks`（schemaVersion 2）。
  - `TriggerWindow` / `TriggerViewModel`：**触发事件**编辑（目标=本机/远程服务器；触发源=手动/定时/被同步任务「事件触发」；**动作流水线**=git 提交推送 / webhook / 目录备份 / 数据库备份，可增删上移下移）。执行在 Core `Services/Trigger`：`TriggerRunner` 负责校验→目标解析→逐动作执行（失败按 `ContinueOnError` 中断/续跑）→`TriggerLog`/`TriggerStateStore`（`trigger-state.json`，含最近 20 次）→git/备份写审计；动作实现 `GitAction`（本机 `LocalProcessRunner` 或远程 `ISshService`；无变更跳过）、`WebhookSender`（通用/钉钉/企业微信/飞书载荷 + 钉钉·飞书 HMAC 加签，`TriggerTemplate` 渲染 `{{变量}}`）、`BackupAction`（本机 Zip / 远程 tar，缺失回退 zip；保留 N 份）、`DatabaseBackupAction`（MySQL / PostgreSQL 整库或指定表；**输出目录随执行目标**：目标=本机时本机执行（优先 `mysqldump`/`pg_dump`，经 SSH 隧道的数据源自动建隧道，密码经环境变量传入，探测不到工具退化为 `SHOW CREATE TABLE`/`information_schema` 生成 DDL + 流式 INSERT 的托管导出），目标=远程服务器时经 `ISshService` 在服务器上执行并落盘到服务器目录，产物 `.sql[.gz]`；`BackupConcurrency` 全局并发闸 = `security.limits.maxConcurrentBackups`）。`App/Services/TriggerScheduler` 复用 `SyncSchedule.ComputeNextRun` 参数化重载做定时，并订阅 `SyncScheduler.TaskCompleted`：按**同步任务**上配置的 `eventHooks`（`SyncEventHook{triggerId, onlyOnSuccess}`）触发对应触发事件（要求触发事件启用且 `AllowEventTrigger`）。`SyncWindow` 末尾提供「触发事件配置」（选择可触发的触发事件 + 无条件/仅成功）。`TriggerWindow` 的「立即执行」走同一 `TriggerRunner`。webhook `secret` 经 DPAPI 加密（`ConfigService`），配置 `triggers` 与同步任务的 `eventHooks`。
- 主界面 `MainWindow` 采用**左侧图标导航栏 + 右侧主区域页面宿主**：顶部导航为 主页 / SSH 服务器管理 / 文件传输 / 数据源管理 / 应用管理 / 远程桌面（高亮当前页）；分割线下为 资产拓扑 / 审计日志（独立窗口）；**最下方为 设置**（外观 / 终端 / 命令片段 / 安全设置 / 工具分组 / 导入导出 / 存储维护 / 桌面宠物 / 性能诊断 / 关于 多 Tab 窗口）。SSH 服务器管理页顶部仅 添加/刷新，其余操作（连接/编辑/采集快照/快照历史/删除）走条目右键菜单，双击行打开编辑窗口。**主页为看板**：快捷入口（打开会话管理/资产拓扑/审计日志/AI 助手；数据源/应用等从下方数据看板卡片进入）、数据看板（服务器总数·禁用数、数据源数、应用数、端口转发规则、远程桌面、同步任务、触发事件；点卡片跳转对应管理页）、AI 快捷提问（输入问题或附件后发送，填入助手输入区）。**「打开终端」打开独立的 `SshSessionWindow`（SSH 会话管理，多标签、非模态/不置顶，同一服务器最多 4 个终端标签）。会话标签/卡片支持拖出窗口（或右键「分离为独立窗口」）弹出独立、紧凑、可缩放的 `SshSessionFloatWindow`（位置/尺寸按会话记忆，标题栏含「收回」/「关闭会话」）；主窗口只显示未分离的会话（`MainViewModel.DockedSessions`），连接状态由会话 VM 持有、分离/收回不重连。** 服务器右键 **「打开终端（交互式）」** 打开 **PTY shell 标签**：`SshShellSession`（Core，封装 SSH.NET `CreateShellStream`/`ChangeWindowSize`；客户端启用 15s keepalive）→ `TerminalSessionViewModel`（10s 存活看门狗 + 写失败检测，断线自动重连并在终端/横幅提示） 读取字节喂给 `Controls/TerminalModel`（自包含 VT100/ANSI 缓冲与解析）→ `Controls/TerminalView` 自绘渲染 + 键盘/滚轮回看 + 尺寸自适应。终端标签内**左侧分栏**为 SFTP 文件浏览器（`RemoteFileBrowserViewModel` + `Controls/RemoteFileBrowserView`：默认 home、导航/上传（含拖拽文件夹，`UploadBatchAsync`）/下载/新建/重命名/删除/权限属主列，编辑改动自动回传，独立 SFTP 连接，结构操作经 `ssh_execute`；文件右键 **「终端操作」** 经 `LogTerminalCommandBuilder` 生成单行、shell 转义的日志检索 / `tail -f` / `less` / 切片命令，由 `RemoteFileBrowserViewModel.SendTerminalCommand` 交给 `TerminalSessionViewModel.TrySendCommandToTerminal` 注入，仅在已连接、非全屏且疑似空闲时发送；成功后 `TerminalCommandSent` 让 `TerminalTabView` 把焦点移回终端）；分栏宽度记忆于 `%APPDATA%\LitSSH\ui-prefs.json`（`Services/UiPrefs`）。会话日志查看经 `SessionLogReader` 以 `FileShare.ReadWrite | FileShare.Delete` 读取，录制中可查看 `.log` / `.cast`。
- **SSH 终端 AI 助手**：`TerminalTabView` 右侧 AI 侧栏由 `TerminalAiViewModel` 驱动，实例保存在 `TerminalSessionViewModel` 上（按终端隔离，关闭终端释放）。工具为 `terminal_exec` / `terminal_sudo` / `terminal_job`（另加本地只读 `spill`）：前两者通过 `TerminalCommandRunner` 注入当前 PTY，复用命令过滤、审批、审计；sudo 支持配置密码/手动输入并在认证失败时回退配置提权通道；`terminal_job` 用 `nohup setsid` 后台执行并返回 jobId，支持 status/log/cancel/list。终端工具结果 12k 内直接进入上下文，超出时保留命令/退出码 + 输出头尾摘要并落盘为 `spill://` 句柄，模型可用 `spill(read|grep|list)` 按需取回，避免 4k 截断后反复重跑。终端主屏与滚动历史在 resize 时按逻辑行重排（`TerminalModel` 记录 wrap 标记），备用屏由程序自身重绘且主屏后台同步重排；终端与 AI 之间为可拖动分隔条。AI 上下文默认最近 50 行、可编辑/附加选中文本，结果支持选择复制；会话内存态，显示 token/缓存/成本。终端工具结果会压成单行事实（命令/退出码/首行输出）进入 `AgentWorkingMemory`，每轮临时回灌并在终端会话内跨目标保留，降低长对话裁剪后的失忆。
- 配置导入/导出：整合进底部 **设置 → 导入/导出** Tab（导出可选脱敏，不含任何密码；导入覆盖当前配置）；同窗口 **工具分组** Tab 用于裁剪暴露给 AI 的工具分组。

### 线程模型（重要约定）

WPF 只有 UI 线程（Dispatcher）可访问界面元素，**严禁在 UI 线程上同步等待异步操作**（sync-over-async），否则会造成死锁：

```
UI线程: LoadConfigAsync().GetAwaiter().GetResult()   ← 阻塞
                │
LoadConfigAsync 内部 await 的续延 ──投递回 Dispatcher──> 永远排不上队 → 死锁
```

- 2026-09-30 曾因此导致"数据源管理 → 添加"按钮点击后整个界面卡死，修复方式：`DatasourceEditViewModel` 构造函数改为接收服务器列表参数，由调用方 `Add()/Edit()` 先 `await LoadConfigAsync()` 再构造窗口（见 `DatasourceManageViewModel.cs`）。
- **约定**：ViewModel 中与 I/O 相关的入口（构造后的初始化、命令回调）一律用 `async` 方法 `await`，不使用 `.Result`/`.GetAwaiter().GetResult()`。控制台程序（`McpServer/Program.cs` 启动期）没有 Dispatcher 上下文，启动期的同步等待不适用此限制，但也不要扩大使用范围。

## 6. CLI（LitSSHmcp.Cli）

单文件 `Program.cs`：`litssh list` / `litssh connect <server>`（交互式会话）/ `litssh run <server> <cmd>`，复用 Core 的 `ConfigService` 与 `SshService`。

## 7. 关键数据流

### 7.1 AI 执行一条命令

```
AI客户端 ──stdio──> ssh_execute_command
  → CommandFilterService 过滤 (Blocked? 直接返回 / Sensitive? ApprovalService 审批: desktop 弹窗或 cli 带外)
  → SshService 执行 (SSH.NET)
  → AuditLogService 写 CommandAuditLogs
  → JSON 返回 {success, stdout, stderr, exitCode, durationMs}
```

### 7.2 AI 查询 MySQL（隧道模式）

```
AI客户端 ──> mysql_query(datasourceId, sql)
  → SqlFilterService.CheckReadOnly (非只读 → Blocked + 审计)
  → MySqlConnectionProvider.GetSessionAsync:
       accessMode=sshTunnel → SshTunnel 建立本地端口转发 → 连 127.0.0.1:随机端口
       accessMode=direct    → 直连 host:port
  → MySqlDriver.QueryAsync → 截断到 maxRows
  → AuditLogService 写 SqlAuditLogs
  → JSON 返回 {columns, rows, rowCount, truncated, durationMs}
```

### 7.3 AI 执行 Redis 命令（隧道模式）

```
AI客户端 ──> redis_read(datasourceId, command)
  → RedisCommandParser.Split 解析(支持引号/转义)
  → RedisCommandPolicy.Classify: Blocked→拒绝 + 审计; Write→提示改用 redis_execute
  → RedisConnectionProvider.OpenAsync:
       accessMode=sshTunnel → SshTunnel 本地转发 → 连 127.0.0.1:随机端口
       连接后 AUTH(密码/ACL用户名只发给Redis) + SELECT 默认DB
  → RedisClient 执行 RESP2 命令 → RedisValueFormatter JSON化+截断
  → AuditLogService 写 SqlAuditLogs(SQL列记录命令原文)
  → JSON 返回 {result, truncated, durationMs, accessMode, viaTunnelServer}

AI客户端 ──> redis_execute(datasourceId, command)
  → 同上解析与分类: Blocked→拒绝; ReadOnly→提示改用 redis_read
  → IApprovalService 弹桌面确认(第一期写操作一律需确认) → 执行 → 审计
```

### 7.4 全链路故障排查（AI 的典型路径）

```
topology_query(action=overview) (全局拓扑) → topology_query(action=dependencies, assetId=app:xx) (定位依赖)
  → SSH侧: ssh_execute_command 看进程/端口/应用日志
  → 数据库侧: mysql_query(action=diagnostics) → mysql_query(action=query)(processlist/慢日志) → mysql_query(action=explain)(问题SQL)
  → 缓存侧: redis_diagnostics(内存/命中率/慢日志) → redis_read(具体key)
  → 跨机关联: 应用日志中的数据库IP ↔ datasource_list 的 host/port
  → 拓扑缺失时 topology_discover 补全
```

## 8. 安全模型汇总

| 层 | 机制 | 实现位置 |
|----|------|---------|
| 全局开关 | `security.enabled=false` 时拒绝所有工具调用（call-tool 请求中间件，热生效） | `McpGlobalSwitch` + `McpServerOptions.Filters` |
| 命令执行 | 黑名单直接拒绝 / 敏感命令确认 | `CommandFilterService` + `ApprovalService` |
| 脚本安全门 | **脚本永不免审**：执行脚本文件（`bash x.sh`/`python3 a.py`/`./x.sh`，`bash -c` 内联不走此门）前 `cat` 预读远端内容做服务端规则扫描（命令过滤规则 + 脚本专用规则：fork炸弹/`curl\|sh`/写裸盘/反弹shell/SSH凭据/清历史/crontab 等），命中危险模式直接 `blocked`（`reason=blocked_script`）不进审批，报告（命中行/sha256/助手评估）附审批弹窗、脚本形态强制人工同意；上传脚本（单文件/批量聚合）同样本地内容扫描，任一危险整批 `blocked_script`；工具可附 `riskNote` 助手评估（标注仅供参考）。脚本专用规则可在 `security.scriptRules` 禁用内置条目/整体关闭/追加自定义正则；`trustedScriptHashes` 可按完整 SHA-256 精确放行内容扫描，但仍强制人工审批（按配置文件 mtime 热生效） | `ScriptRiskAnalyzer` + `ScriptExecForm` + `CommandTools`/`SudoTools`/`FileTransferTools` + 审批接口 `riskReport` 展示 |
| 防挂起 | `ssh_execute_command` 先拦“会挂起/需交互”的命令（`tail -f`/`docker logs -f`/`journalctl -f`/`vi`/`top`/`sudo`/`ping`无`-c` 等）返回 `blocking_command` 并给替代写法；`timeoutSeconds` 可调(默认60) | `ToolSupport.BlockingCommandHint` + `CommandTools`/`SudoTools` |
| 授权确认 | 多通道（`security.approval.channels`，默认 `["desktop","cli"]`）任一通道给出结论即生效；超时返回 `approval_timeout`、全体弃权返回 `approval_unavailable`、任一通道拒绝即 `rejected`（fail-closed）；desktop 通道支持 `style=process`（独立子进程弹窗，规避宿主隐藏窗口，原生带超时的消息框）/`dialog`/`native`，cli 通道写待决文件由 `litssh approve/deny` 决定；弹窗支持三档**放行范围**（仅本次 / 本轮次内 / 整个会话，勾选互斥）：`ApprovalExemptionRegistry` 按 **工具 + 目标 + 完整命令/操作 + 文件路径** × 轮次/会话 登记（跨目标、跨命令不复用），`ApprovalService` **预检命中即自动放行**（工具调用点零改动）；轮次边界由 Agent 每条用户消息开始时经内部工具 `mcp_approval_round` 通报（模型不可见，信号缺失只多弹窗不误放行）；`process` 样式退出码 0/3/4 回传 仅本次/本轮次/会话 范围 | `ApprovalService` + `DesktopApprovalService` / `ApprovalDialog` / `ApprovalRequestHost` / `CliApprovalChannel` / `ApprovalExemptionRegistry` / `ApprovalRoundTracker` / `ApprovalRoundTools` |
| 文件传输 | 开关 + 本地/远程路径白名单（`..` 穿越拦截）+ 大小上限 + 人工确认 | `FileTransferTools` + `PathPolicy` + `SshService` |
| 远端文件落盘 | 远端文件名只接受单段安全名称，拒绝分隔符、盘符/ADS、`..`、控制字符、保留设备名与尾随点/空格；同步的相对路径按 POSIX 段校验，最终本地路径经 `PathGuard` 物理包含校验；下载内容不再交给系统默认方式执行 | `RemotePathGuard` + `RemoteFileBrowserViewModel` + `SyncService` + `SshService.DownloadBatchAsync` |
| SQL | 只读工具只放行真正只读的语句（数据修改型 CTE、`EXPLAIN ANALYZE <DML>` 会被判为写操作）；写工具拦截危险语句、敏感语句用户确认 | `SqlFilterService` |
| Redis | 只读白名单放行；危险/阻塞命令硬拒绝；其余写命令一律用户确认（第一期） | `RedisCommandPolicy` + `RedisTools` |
| 凭据 | DPAPI 加密落盘（`enc:`）；工具入参只用 `datasourceId`；出参永不含密码 | `ConfigService` + `DpapiSecretProtector` |
| 隧道 | MySQL/PostgreSQL/SQL Server/Redis 密码只发给对应数据库，不经过跳板机配置；SQLite 为本机文件，不走隧道 | `SshTunnel` |
| 局域网代理 | 默认仅监听 `127.0.0.1`、匿名关闭、PBKDF2 账号、客户端 CIDR、域名白/黑名单、目标端口默认 `80/443`、默认禁止私有/回环/保留地址、临时默认 2 小时、关闭 App 即停止；认证失败按客户端 IP 限速/封禁并写审计；上游代理密码 DPAPI 加密 | `ProxyServerHost` + `ProxyPolicy` + `ProxyAuthFailureTracker` + `ProxyHostService` |
| 主机密钥 | TOFU 校验 SSH 指纹，变化即拒绝（`security.sshHostKey.mode`）；桌面主界面/终端/远程文件夹选择/同步与数据源、端口转发、拓扑发现统一经 `SshClientFactory`，无绕过路径；「测试连接」返回 `auth`/`host_key`/`timeout`/`network` 根因 | `SshClientFactory` + `FileSshKnownHostsStore` + `AppServiceFactory` |
| 限流 | 按目标限制并发/每分钟调用（`security.limits`） | `TargetLimiter` |
| 拓扑发现 | 扫描路径受白名单约束（`security.discovery.allowedSearchPaths`） | `TopologyTools` + `PathPolicy` |
| 审计 | 命令、SQL（含被拒绝/被驳回）全部落 SQLite（WAL + 索引）；落盘前 `SecretRedactor` 不可逆脱敏密码/token/连接串/私钥等，命中追加标记；原文开关/字面量脱敏/超期清理见 `security.audit` | `AuditLogService` + `SqlRedactor` + `SecretRedactor` |
| 会话日志/自动放行 | 终端 `.log/.cast` 落盘前脱敏；AlwaysAllow 只存命令 SHA-256 + 脱敏展示文本，旧明文规则加载时迁移 | `SessionLogger` + `AutoApprovedCommandRule` |
| 工作区清理 | 会话删除即清理会话目录；**孤儿会话目录**（删除失败/会话被保留策略剪除后残留）按 `agent.orphanSessionDirRetentionDays`（默认 30，0=关闭）在启动/裁剪后清扫——仅删 `jobs/<用户>/s<id>`、跳过重解析点、保护未超期目录（§8.2） | `WorkspaceLayout.SweepOrphanSessionDirs` |
| 配置热更新 | **安全类配置**（`security.enabled`、commandFilter/sqlFilter/fileTransfer/scriptRules、审批设置、授权矩阵等 `security.*`）按文件 mtime **即时生效**（无需重启，对运行中会话同样生效）；**其余配置**（服务器/数据源/模型/技能等）**会话启动时快照**——改动对运行中会话不生效、**下个会话生效**；技能可在会话内热切换（仅重算技能段提示前缀），连接器子集仍保持启动后锁定；Web 不提供配置写路径（D2），一切修改仅限桌面 | `SecurityOptionsProvider` + 会话装配快照 |
| 配置并发写入 | 进程内串行 + 跨进程 `config.json.lock`；以加载快照为基线三路合并磁盘最新配置，同字段/数组冲突抛 `ConfigConflictException`，禁止静默覆盖；App 订阅 `ConfigConflictNotifier` 统一弹窗列出冲突字段并提示重新加载；临时文件原子替换 | `ConfigService` + `ConfigMerge` + `App.OnConfigConflict` |
| 日志 | MCP 日志走 stderr（不污染 stdout 协议流）+ 本机文件 | `Program.cs` + `FileLoggerProvider` |
| 工具风险提示 | 44 个注册工具标注 `ReadOnly`/`Destructive`/`Idempotent`/`OpenWorld`（常规 43 + 内部审批工具 1 条件注册） | `[McpServerTool(...)]` |
| Web 助手 | 独立账号库 `web.db`（PBKDF2-SHA256 210k、密码最短 8 位、连续失败指数锁定）；令牌 Cookie `HttpOnly+SameSite=Strict` + CSRF 双提交（`/api/login` 例外）；登录/API/WS 握手按 IP 固定窗口限速（30/600/120 每分钟），登录另按账号 10 次/分钟；认证响应 `Cache-Control: no-store`；配置 HTTPS 时启用 HSTS 与 HTTP→HTTPS 重定向；`web.trustedProxies` 非空时只信任列表内代理的 `X-Forwarded-For/Proto`；WS 还要求 Origin 的 scheme/host/port 与请求完全一致，并按用户 8、每 IP 64 限制并发连接，会话帧队列有界背压且单帧发送 10s 超时；审批推送 128 帧有界（慢客户端丢弃最旧帧）且单帧发送 10s 超时；全站安全响应头 + HTML CSP；会话 owner 逐操作校验（越权统一 404）、每用户并发会话上限与 LLM 成本预算；**授权矩阵强制**（`security.authorization`：登录用户 → 目标白名单 + read/write/exec，未命中默认拒绝；工具目标由 `ToolSecurityCatalog` 统一声明，覆盖日志/Docker/Java/拓扑/应用体检；仅 Web 宿主注入 `LITSSH_AUTHZ_MODE=enforce` 生效，桌面会话仅归因不限权；可视化编辑在桌面「设置 → 安全设置 → Web 授权矩阵」；**历史/会话按用户隔离**：审计历史与会话列表在 Web UI 按用户隔离，`Sessions.OwnerUserId` 由宿主注入的角色/归属落库；MCP 不再暴露历史/会话查询工具；**清单/拓扑收口**：`ssh_list_servers` / `datasource_list` 按目标白名单裁剪并隐藏未授权隧道路由/关联服务器，无目标的全局拓扑查询非管理员 fail-closed）；账号管理 CLI `--create-user/--list-users`（密码仅走 `LITSSH_NEW_PASSWORD` 环境变量）；会话目录固定根 `web.jobsRoot`（空=默认 `%APPDATA%\LitSSH\jobs`，绝对路径，重启生效；旧版 `jobs/jobs` 布局启动自动迁移；桌面安全设置可视化编辑）；**图片附件**（会话 `attachments/`，仅 PNG/JPEG/GIF/WebP，按文件头识别并解析宽高；≤10MB/张、每条 ≤5 张、宽高 ≤8192 且总像素 ≤4000 万，发送前复检，多模态发给模型）；**文件下载**（单文件 ≤100MiB，超限 413；单段 `Range`/206/416；每用户 4 并发，超限 429；5 分钟响应超时；流式发送不整文件入内存）；**会话级模型切换**（`PUT /api/sessions/{id}/provider`，落库 `ProviderId`，下一轮重建运行时）；**消息分页**（`limit/beforeId`，首屏最近 120 条 + 懒加载）；**冷启动上下文与桌面共用** `SessionContextBuilder`/`ToolTraceFormatter`（冷启动窗口、工具轨迹、智能体/技能/计划模式/资产图谱、视觉图片；Web 不含本机终端工具）；审批卡固定悬浮 + REST 对账（5s/决策后/重连）与聊天 WS 重连重放/回合后台执行（断线自愈、stop 即时）；**告警接入**（`POST /api/alerts/alertmanager`，环境变量 `LITSSH_ALERT_WEBHOOK_TOKEN` 固定时间校验；按 hostname/instance/serverId 映射 SSH 资产，firing 创建团队事件、resolved 取代 open 事件，重复 firing 幂等）；**响应式 UI**（≤820px 抽屉侧栏/底部输入栏/底部审批弹层） | `WebAuthMiddleware`/`WebCsrfMiddleware`/`WebRateLimitMiddleware`/`WebSecurityHeadersMiddleware`/`WebForwardedHeaders`/`WebBudgetGuard`/`WebSessionManager`/`WebSocketConnectionLimiter`/`WebDownloadPolicy`/`WebDownloadLimiter`/`WebBootstrap` + `McpAuthorizationFilter` |
| 桌面归因 | **桌面可选登录**（评估报告 D1 收尾）：复用 `web.db` 校验（失败计数/锁定与 Web 共享），登录态 DPAPI 落盘跨重启保持；登录后新会话 owner 与审计 `UserId` = 登录用户名，未登录 = `local`——**仅归因不限权**（桌面不注入 `LITSSH_AUTHZ_MODE`）；桌面仅在 AI 页面可见且无本地会话运行/编辑时对账 `agent.db`（Web 等独立进程写入）自动刷新会话列表/选中会话：有变化时 5s、空闲 20s，重新可见立即补一次（仅已落库整轮结果，非实时流式） | `DesktopLoginService` + `SessionAutoRefresh` + `AuditContext.CurrentUserId` |

## 9. 扩展点

### 9.1 新增数据源类型

1. 实现 `IDatasourceDriver`（`Services/Datasource/IDatasourceDriver.cs`）；
2. 实现对应的连接提供者（直连/隧道），并在 `Program.cs` 注册 `IDatasourceDriver` 实现（App 端在 `AppServiceFactory` 同步）；
3. 新增专用 MCP 工具类并在 `Program.cs` 用 `.WithTools<T>()` 注册（按 `datasource.type` 校验入参数据源类型）；
4. 同步 `docs/TOOLS.md`（唯一事实来源）与 App 内嵌的 MCP工具说明。
   参考已完成的 Redis：`RedisDriver` + `RedisConnectionProvider` + `Tools/RedisTools`（redis_read/redis_execute/redis_diagnostics）。

### 9.2 新增 MCP 工具

1. 在 `McpServer/Tools/` 的某个工具类（或新类）上加 `[McpServerTool(ReadOnly = true/false, Destructive = ...)]` + `[Description]`；
2. 新工具类需在 `Program.cs` 用 `.WithTools<T>()` 注册；
3. 工具说明采用"当用户问…时使用"的意图句式，并给相邻工具加反向提示（用户意图 → 工具的路由质量直接影响 AI 选工具的准确率）；
4. 涉及数据源的入参，`datasourceId` 描述统一写"可用 datasource_list 列出"；
5. 为工具补 `ReadOnly`/`Destructive`/`Idempotent`/`OpenWorld` 注解，便于客户端提示风险。

## 10. 开发与调试

### 构建与发布

```bash
dotnet build LitSSHmcp.slnx                      # 全量构建（应 0 警告 0 错误）
dotnet test LitSSHmcp.slnx                     # 全部测试(Core + Agent + McpServer + App + Web，1944 用例)
dotnet publish src/LitSSHmcp.McpServer -c Release -r win-x64 --self-contained -o publish
dotnet publish src/LitSSHmcp.Cli -c Release -r win-x64 --self-contained -o publish
```

### 拓扑画布性能诊断

设置环境变量 `LITSSH_PERF=1` 后启动 App，拓扑画布会把 `CommitLayout` / `RebuildEdges(fast|full)` 耗时、拖动会话汇总（`DragSession`，VM 每帧耗时）、`Zoom`/`Load` Scope 与帧率探针（`FrameProbe`，拖动/缩放期间挂 `CompositionTarget.Rendering`，含 `tier=0` 软件渲染/RDP 标记）写入 `%APPDATA%\LitSSH\topology-perf.log`——`DragSession` 与 `FrameProbe` 对照即可区分瓶颈在 VM 还是渲染层。默认关闭、零开销（代码内 `PerfLog.Enabled` 判断）。

### MCP stdio 冒烟测试要点

直接调试 stdio 服务器时有三个坑，必须注意：

1. **保持 stdin 打开**：客户端 stdin 一关，SDK 会提前退出且 `BufferedStream(Console.OpenStandardOutput())` 的响应不会刷出，表现为"请求无响应"；
2. **stdout 是协议流**：`initialize` → `notifications/initialized` → `tools/list` / `tools/call` 按 JSON-RPC 换行分帧；日志只应出现在 stderr；
3. **中文请求体要以 UTF-8 字节写入 stdin**：PowerShell 字符串直接写管道可能按本地代码页编码，导致服务端解析失败。建议向 `$p.StandardInput.BaseStream.Write(UTF8 bytes)`。

验收基线：`initialize` 成功、外部客户端 `tools/list` 返回 43 个常规工具（宿主注入 `LITSSH_INTERNAL_TOOLS=1` 时 44 个）、`mcp_usage_guide`/`datasource_list` 响应正常、`sql_query`/`mysql_query`/`redis_read` 等错误路径返回结构化 `error`。上述 stdio 冒烟现已固化为 `tests/LitSSHmcp.McpServer.Tests` 的集成测试（真实启动服务器进程，用 `LITSSH_DATA_DIR` 指向临时目录隔离）。

### Windows 编码注意

- **不要用 PowerShell 的 `Set-Content -Raw`/`-replace` 批量改写源码文件**：PS 5.1 默认按本地代码页读写，会把 UTF-8 无 BOM 源文件写坏（曾导致 CS1513）。修改源码请用编辑器工具逐处编辑。
- 验证含中文的输出时，先落盘为 UTF-8 文件再用文本工具检查，避免控制台显示乱码造成的误判。
