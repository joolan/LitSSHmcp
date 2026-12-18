# 配置参考

配置文件位置：`%APPDATA%\LitSSH\config.json`（默认数据目录）。若在 App「设置 → 存储维护 → 存储统计」修改过数据目录，则位于 `<数据目录>\config.json`；数据目录按 `LITSSH_DATA_DIR` 环境变量 > `%APPDATA%\LitSSH\data-root.json` 锚点 > 默认 `%APPDATA%\LitSSH` 解析，下文所有 `%APPDATA%\LitSSH\...` 路径同理跟随数据目录（迁移时仅重写命中旧目录前缀的 `agent.skillsDir/workspaceDir/spillDir/workLog.dir` 与 `web.jobsRoot`，并**清空这 5 个旧覆盖字段**，使其跟随新数据目录默认布局；外部非覆盖字段保持不变）。

**目录类字段默认布局（留空即跟随数据目录）**：

| 字段 | 留空默认 | 说明 |
|---|---|---|
| `agent.workspaceDir` | `<数据目录>\workspace` | 共享工作区根（旧默认 `我的文档\LitSSH`，升级时自动复制迁入并保留旧目录） |
| `agent.skillsDir` | `<数据目录>\skills` | 技能根目录（首次自动复制随包 `skills/`） |
| `agent.spillDir` | `<数据目录>\spills` | 大工具结果落盘目录 |
| `agent.workLog.dir` | `<工作区>\worklogs` | 桌面工作日志目录 |
| `web.jobsRoot` | `<数据目录>\jobs` | Web 会话工作区根（仅接受绝对路径） |

- **设置页只读展示**：上述 5 个字段在 App 设置页不再提供编辑框——「AI 助手设置」与「安全设置」直接只读显示实际生效路径（字段为空显示 `<数据目录>` 默认布局；旧配置保留覆盖值或「暂不迁移」时显示该覆盖值），保存设置不会回写这些字段。需要整体外置/迁移数据时请修改数据目录（`LITSSH_DATA_DIR` 可临时覆盖），不要手工在 `config.json` 填这 5 个字段。
- **旧显式覆盖收编**：历史上的非空 5 字段在首次升级（或数据目录迁移）时被复制到新数据目录对应位置并清空字段；源为文件/不可读、目标已存在非空、多源同目标或嵌套目标冲突会阻断升级且不改配置。若选择「暂不迁移」，会把 `agent.workspaceDir` 显式指回旧工作区。
- **旧备份恢复归一化**：恢复到数据目录且备份含 `config` 项时，自动清空恢复出的 5 个覆盖字段（跟随当前数据目录）；恢复到其他指定目录不受影响。
- **备份目标限制**：定时备份的目标目录不能与数据目录相同、位于数据目录内部或包含数据目录；保存计划与运行前都会校验。
- **目标目录非空时的迁移模式（`pending.mode`）**：默认 `Copy`（目标必须为空/不存在）；`Overwrite` 先将目标现有内容移到同级 `<目标>.litssh-replaced-<id>` 备份目录再完整复制；`Relink` 不复制旧数据、保留目标现有文件，只切换数据目录指针并用 `old→target` 映射及 `\workspace\jobs\` 结构重定位目标 `config.json` 覆盖字段与 `agent.db` 的 `agent_sessions.WorkspaceDir`（要求目标含 `config.json`；指向目标外的旧目录覆盖字段会清空）。设置页保存非空目标时选择，启动迁移失败时也可切换模式重试。

> 局域网 HTTP / SOCKS5 代理使用独立文件 `%APPDATA%\LitSSH\http-socks-proxy.json`（监听、账号 PBKDF2 哈希、客户端/IP 与域名白黑名单、目标策略、认证失败限速、上游代理；上游密码以 DPAPI 保护），不参与 `config.json` 的合并/冲突流程；该文件已纳入存储维护统计和定时备份项目。
>
> 工具箱「轻量 DNS」使用独立文件 `%APPDATA%\LitSSH\dns-server.json`（监听地址/端口、上游、缓存、本地记录、客户端 ACL、域名黑白名单、QPS/RRL 等），同样不参与 `config.json`，并纳入存储维护统计和定时备份项目。
>
> 工具箱「简易 HTTP 文件服务器」使用独立文件 `%APPDATA%\LitSSH\file-server.json`（监听地址/端口、共享根目录、客户端 ACL、下载/文件夹 ZIP/上传、上传口令 PBKDF2 哈希、单文件/并发/ZIP 提示阈值、会话与登录失败限制等），同样不参与 `config.json`，并纳入存储维护统计和定时备份项目；上传口令哈希不保存明文。
>
> 工具箱「环境变量」直接管理 Windows 用户/系统环境变量注册表，不属于 `config.json`；变更审计写入 `audit.db`，自动备份以 DPAPI 加密保存到 `%APPDATA%\LitSSH\env-var-backups`。

```json
{
  "servers": [
    {
      "id": "my-server",
      "name": "我的服务器",
      "host": "192.0.2.10",
      "port": 22,
      "username": "root",
      "authType": "Password",
      "password": "your-password",
      "sudoType": "CurrentUser",
      "sudoPassword": "your-sudo-password"
    }
  ],
  "dataSources": [
    {
      "id": "mysql-order-01",
      "name": "订单库",
      "type": "mysql",
      "host": "192.0.2.11",
      "port": 3306,
      "username": "order_app",
      "password": "your-db-password",
      "defaultDatabase": "orders",
      "accessMode": "sshTunnel",
      "tunnelServerId": "my-server",
      "sslMode": "Preferred"
    },
    {
      "id": "redis-cache-01",
      "name": "缓存",
      "type": "redis",
      "host": "192.0.2.11",
      "port": 6379,
      "username": "",
      "password": "your-redis-password",
      "defaultDatabase": "0",
      "accessMode": "sshTunnel",
      "tunnelServerId": "my-server"
    },
    {
      "id": "pg-report-01",
      "name": "报表库",
      "type": "postgres",
      "host": "192.0.2.11",
      "port": 5432,
      "username": "report_app",
      "password": "your-pg-password",
      "defaultDatabase": "report",
      "accessMode": "sshTunnel",
      "tunnelServerId": "my-server",
      "readOnly": true,
      "maxRows": 500,
      "timeoutSeconds": 30,
      "writeApproval": "Always"
    },
    {
      "id": "sqlserver-erp-01",
      "name": "ERP 库",
      "type": "sqlserver",
      "host": "192.0.2.12",
      "port": 1433,
      "instanceName": "",
      "username": "erp_app",
      "password": "your-sqlserver-password",
      "defaultDatabase": "erp",
      "accessMode": "direct",
      "sslMode": "Required"
    },
    {
      "id": "sqlite-local-01",
      "name": "本地分析库",
      "type": "sqlite",
      "sqliteLocation": "LocalFile",
      "filePath": "C:\\data\\sample.db",
      "readOnly": true
    },
    {
      "id": "sqlite-remote-01",
      "name": "远程分析库",
      "type": "sqlite",
      "sqliteLocation": "RemoteSsh",
      "remoteServerId": "my-server",
      "remotePath": "/var/lib/app/app.db",
      "remoteSqlite3Path": "/home/joolan/opt/sqlite-3.54.1/bin/sqlite3",
      "readOnly": true
    }
  ],
  "applications": [
    { "id": "order-service", "name": "订单服务", "type": "java", "port": 8080, "host": "192.0.2.10" },
    { "id": "order-worker", "name": "订单Worker", "type": "docker", "containerName": "order-worker", "host": "192.0.2.10" }
  ],
  "relations": [
    { "from": "app:order-service", "to": "ssh:my-server", "type": "runsOn" },
    { "from": "app:order-worker", "to": "ssh:my-server", "type": "runsOn" },
    { "from": "app:order-service", "to": "ds:mysql-order-01", "type": "connectsTo" },
    { "from": "ssh:my-server", "to": "ds:mysql-order-01", "type": "canAccess" }
  ],
  "tools": {
    "enabledGroups": ["ssh", "command", "fileTransfer", "datasource", "mysql", "postgres", "redis", "docker", "service", "log", "java", "topology", "app", "jobs", "guide"]
  },
  "security": {
    "enabled": true,
    "commandFilter": {
      "blockedCommands": ["rm -rf /", "mkfs", "dd if=/dev/zero"],
      "sensitiveCommands": ["rm ", "chmod", "reboot", "shutdown"],
      "sensitivePatterns": ["\\brm\\b", "\\bchmod\\b"]
    },
    "scriptRules": {
      "enabled": true,
      "disabledBuiltinRuleLabels": [],
      "extraBlockedPatterns": [],
      "extraSensitivePatterns": [],
      "trustedScriptHashes": [
        {
          "sha256": "REPLACE_WITH_FULL_64_HEX",
          "label": "已审核官方安装脚本",
          "note": "内容变更后需重新审核",
          "addedAt": "2026-11-14T10:00:00+08:00"
        }
      ]
    },
    "sqlFilter": {
      "blockedPatterns": ["\\btruncate\\b", "\\bgrant\\b"],
      "sensitivePatterns": ["\\binsert\\b", "\\bupdate\\b", "\\bdelete\\b"]
    },
    "fileTransfer": {
      "enabled": true,
      "requireApproval": true,
      "maxFileSizeBytes": 104857600,
      "allowedLocalPaths": ["C:\\Users\\you\\Desktop"],
      "allowedRemotePaths": ["/home", "/tmp", "/var/log"]
    },
    "sshHostKey": { "mode": "tofu" },
    "discovery": { "allowedSearchPaths": ["/opt", "/home", "/srv", "/app", "/data", "/etc/nginx"], "useSudo": false },
    "jobs": { "orphanHeartbeatSeconds": 180, "retentionHours": 24, "maxFinishedPerUser": 100 },
    "limits": { "maxConcurrentPerTarget": 3, "maxCallsPerMinutePerTarget": 60 },
    "audit": { "storeSqlText": true, "maskLiterals": false, "retentionDays": 90 },
    "masking": { "rules": [ { "column": "phone|mobile", "mode": "phone" } ] },
    "approval": { "style": "process", "mode": "manual", "channels": ["desktop", "cli"], "timeoutSeconds": 45, "topMost": true }
  },
  "connectionPool": { "enabled": true, "idleTimeoutSeconds": 300, "keepAliveSeconds": 30, "connectTimeoutSeconds": 20, "maxPerServer": 1 },
  "ui": { "theme": "system", "accent": "" }
}
```

> `security.jobs` 控制长任务 Job 模型：`orphanHeartbeatSeconds` 为 running 心跳超时判 orphaned 的秒数（默认 180），`retentionHours` 为终态 job 保留小时数（默认 24），`maxFinishedPerUser` 为单用户保留的终态 job 上限（默认 100）。Job 状态与事件存放在 `%APPDATA%\LitSSH\jobs.db`，启动和 `job_start` 时滚动清理。
>
> 所有明文密码在保存 / 加载时会自动迁移为 **DPAPI 密文**（`enc:` 前缀），仅当前 Windows 用户可解密。访问模式、拓扑关系类型、审批弹窗样式等含义详见 [ARCHITECTURE.md](ARCHITECTURE.md)。

## 近期新增字段

```json
{
  "schemaVersion": 9,
  "fileTransferSites": [
    {
      "id": "ftp-example",
      "name": "Example FTP",
      "protocol": "Ftps",
      "host": "ftp.example.com",
      "port": 21,
      "username": "deploy",
      "authType": "Password",
      "password": "enc:...",
      "ftpsMode": "Explicit",
      "validateCertificate": true,
      "tlsVersion": "auto",
      "caCertificatePath": "",
      "certificatePins": [],
      "clientCertificatePath": "",
      "clientCertificateKeyPath": "",
      "clientCertificatePassword": null,
      "passive": true,
      "passiveFallback": true,
      "keepAliveSeconds": 30,
      "autoReconnect": true,
      "encoding": "utf-8",
      "initialPath": "/",
      "timeoutSeconds": 30,
      "maxConcurrentTransfers": 2,
      "speedLimitKBps": 0,
      "conflictPolicy": "Ask",
      "proxyType": "None",
      "proxyHost": null,
      "proxyPort": 0,
      "proxyUsername": null,
      "proxyPassword": null,
      "group": "Example",
      "tags": ["ftp"],
      "description": "FTP / FTPS 站点；SFTP 直接复用 servers 中的 SSH 配置"
    }
  ],
  "snapshot": {
    "useSudo": true,
    "retentionPerServer": 30,
    "timeoutSeconds": 180,
    "minRefreshIntervalSeconds": 60,
    "collectAccounts": true,
    "collectAuthorizedKeys": true,
    "collectLoginHistory": true,
    "storeEffectiveConfig": false
  },
  "agent": {
    "retentionMaxMessages": 2000,
    "autoSubAgentRouting": true,
    "jobWaitTimeoutSeconds": 900,
    "jobPollMinSeconds": 2,
    "jobPollMaxSeconds": 5
  }
}
```

### `agent.memory.recallThreshold`（可自由配置）

长期记忆召回的相似度绝对下限（余弦 `(0,1]`，越高越严格），默认 `0.45`。这是**可变配置项**：可在设置界面「助手设置 → 长期记忆」的「召回阈值」输入框修改，也可直接编辑 `%APPDATA%\LitSSH\config.json`，运行时只读不改写。

- 有效范围 `0 < v <= 1`；填 `0`、负数、大于 1 或非数字会回退为默认 `0.45`（界面保存时即归一化并回显，保证所见即所用）。**`0` 不表示「关闭过滤」**。
- 设置界面「长期记忆」区同行的还有 `topK`（召回条数）；阈值保存后需重新打开「AI 运维助手」生效。
- `schemaVersion` v8→v9 会做**一次性**升级：仅当配置版本 `< 9` 且值恰为旧默认 `0.15` 时改为 `0.45` 并写回文件。升级完成后再手动设回 `0.15` 不会被覆盖。
- 同类默认值刷新（`contextTokenLimit` 旧默认 `24000 → 96000`）同样带版本门控，且该字段在设置界面可直接修改。

- `snapshot.collectAccounts` / `collectAuthorizedKeys` / `collectLoginHistory`：账号安全维度与公钥/登录历史采集开关。
- `snapshot.storeEffectiveConfig`：默认 `false`，完整 `nginx -T` 存入 `snapshots.db` 的 `NginxConfigs` 表，`detail="full"` 时回填。
- `agent.retentionMaxMessages`：默认 2000；按整轮裁剪，被裁消息归档到 `agent_messages_deleted`，不会单独丢掉 user 提示词。
- `agent.autoSubAgentRouting`：默认 `true`；命中“全面/巡检/多台/大日志”等复杂只读取证请求时，先自动交给 `run_subagent`，主上下文只接收摘要。
- `agent.jobWaitTimeoutSeconds` / `jobPollMinSeconds` / `jobPollMaxSeconds`：Agent 等待 `job_start` 的最长同步等待与状态轮询退避；超时后任务仍在后台执行，可稍后 `job_result` 收割。

## 通知中心

`notifications.channels` 定义通知渠道，`notifications.routes` 定义“消息类型 → 渠道”的路由、最低级别、限频和去重。

```json
{
  "notifications": {
    "channels": [
      { "id": "app", "name": "应用内", "type": "app", "enabled": true },
      {
        "id": "dingtalk-ops",
        "name": "运维钉钉群",
        "type": "dingtalk",
        "enabled": true,
        "url": "https://oapi.dingtalk.com/robot/send?access_token=...",
        "secret": "enc:...",
        "template": "dingtalk"
      }
    ],
    "routes": [
      {
        "id": "critical-alerts",
        "name": "高风险告警",
        "types": ["health.critical", "security.alert", "snapshot.failed", "ai_task.failed", "backup.failed", "sync.failed", "web.login_failed"],
        "channels": ["app", "dingtalk-ops"],
        "minSeverity": "warning",
        "rateLimitCount": 5,
        "rateLimitWindowSeconds": 300,
        "dedupeSeconds": 600
      }
    ]
  }
}
```

- `types` 支持通配符：`ai_task.*`、`snapshot.*`。
- `channels` 为空时默认投递应用内渠道。
- `rateLimitCount` / `rateLimitWindowSeconds`：同一路由+渠道的限频；0=不限。
- `dedupeSeconds`：相同 `DedupeKey` 时间窗内去重；0=不去重。
- 渠道 `secret` 会按当前 Windows 用户 DPAPI 加密。

## 数据源类型说明

`dataSources[].type` 支持五种，字段因类型而异：

| 类型 | 端口默认 | 特有字段 | 认证 | 说明 |
|---|---|---|---|---|
| `mysql` | 3306 | — | 用户名/密码 | 完整读写、执行计划、诊断 |
| `postgres` | 5432 | — | 用户名/密码 | 完整读写、执行计划、诊断 |
| `redis` | 6379 | — | 密码（可选 ACL 用户名） | 命令模型，不走 SQL 闸门 |
| `sqlite` | 0 | `sqliteLocation`=`LocalFile`/`RemoteSsh`；本机填 `filePath`，远程填 `remoteServerId`+`remotePath`，可选 `remoteSqlite3Path` | 无（远程使用 SSH 账号） | 本机文件或远程 SSH 文件；默认只读；远程第一期只读，需服务器 `sqlite3` 3.33+；`remoteSqlite3Path` 留空使用 PATH |
| `sqlserver` | 1433 | `instanceName`（命名实例，留空=默认实例） | **仅 SQL 账号**（用户名/密码，不做 Windows 集成认证） | 完整读写、SHOWPLAN_XML 执行计划、DMV 诊断 |

**远程 SQLite（第一期只读）**：

- `sqliteLocation` 省略时按 `LocalFile` 处理，兼容旧配置。
- `RemoteSsh` 时 `remoteServerId` 指向 `servers[].id`，`remotePath` 必须是绝对 POSIX 路径（如 `/var/lib/app/app.db`），扩展名限 `.db/.sqlite/.sqlite3`。
- 远程通过 SSH 在目标机执行 `sqlite3`，不下载整库；要求目标机已安装 **sqlite3 3.33+**（`-json` 输出）。不支持 Windows 远程 `sqlite3.exe`。
- `remoteSqlite3Path` 可选：多版本环境可指定独立安装的高版本绝对路径（如 `/home/joolan/opt/sqlite-3.54.1/bin/sqlite3`）；留空时使用远端 `PATH` 中的 `sqlite3`。路径必须是绝对路径，不能包含 `..` 或换行。
- 只读保护：URI `file:...?mode=ro` + `PRAGMA query_only=ON`，并硬拦截 sqlite3 点命令、`ATTACH`/`DETACH`、`readfile`/`writefile`、`load_extension`、`VACUUM` 和写类 `PRAGMA`。
- MCP 的 `sql_execute` 对 SQLite 仍返回 `unsupported_type`；需要写请使用服务器端工具或本地文件模式。
- 远程表/视图/列/索引/外键/视图定义按数据源缓存 30 秒，减少 SSH 调用与目标限流；工作台「刷新对象」会立即清空缓存，外部改表后不刷新最多滞后 30 秒。
- WAL 模式下只读连接可能需要 `-wal`/`-shm` 权限；活跃写入时可能出现 `database is locked`，远程只读查询应避开写入高峰。

**SQL Server TLS 映射**（`sslMode` 与 Encrypt/TrustServerCertificate 语义独立于 MySQL/PG）：

| sslMode | Encrypt | TrustServerCertificate |
|---|---|---|
| `None` | false | false |
| `Preferred`（默认） | true | true |
| `Required` | true | true |
| `VerifyCA` / `VerifyFull` | true | false（依赖系统受信任根证书链；SqlClient 无"仅校验链不校验主机名"开关，VerifyCA 退化为完整校验） |

经 SSH 隧道时强制 `TrustServerCertificate=true` 且禁用连接池——隧道已加密，且本地回环地址无法通过证书主机名校验。
`instanceName` 只允许字母、数字、下划线、连字符和句点（1–128 字符）；填写时连接串为 `host\instance`（非默认端口附 `,port`），留空时为 `host,port`。