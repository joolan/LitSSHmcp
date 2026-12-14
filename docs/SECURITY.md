# 安全模型与提权

本文档汇总应用锁、审批、命令 / SQL 过滤、凭据隔离、Web 助手安全和 sudo 提权配置。

## 安全模型

- **应用锁（启动密码门卫）**：可为本程序设置启动密码（设置 → 安全设置 → 应用锁），每次打开需输入密码或用 **Windows Hello**（指纹/PIN）解锁才能进入主界面；跟随 **Windows 锁屏**（Win+L 离开后回来重新上锁）；密码经 **PBKDF2-SHA256** 校验、哈希经 DPAPI 加密落盘（明文不落盘），解锁/设置结果写入审计日志。定位是**防他人随手拿到电脑直接操作的门卫，不是凭据金库**（凭据本身仍由 DPAPI 保护；忘记密码可删除 `config.json` 中 `appLock` 节点重置）
- **明文配置导出闸门**：设置 → 导入/导出 →「导出明文配置…」用于跨机迁移，导出的是 DPAPI 解密后的全部密码与密钥。前置条件：已设置解锁密码（用严格配置读取判断，配置损坏时拒绝而非 fail-open）；点击后须保持本程序**连续运行 24 小时**（计时以 `Environment.TickCount64` 单调时钟为准，改系统时间无效，睡眠期间继续累计）；满足后进入 **30 分钟窗口期**，每次导出都要重新输入并校验解锁密码，连续 **5 次错误**或退出程序即重置，需重新点击并再等 24 小时。闸门状态**只存内存**，不写磁盘，重启进程自然归零。明文导出**不包含**应用锁哈希/盐；明文导入不校验密码但保留本机解锁密码，并可选一键备份当前配置。注意：这是提高临时接触门槛，内存闸门防不了管理员权限下的进程内存篡改；明文文件本身不受 DPAPI 保护，导出后应妥善保管并及时删除。
- **全局开关**：安全设置中的「启用 MCP 服务」关闭后**拒绝所有工具调用**（`security.enabled`，按配置热生效、无需重启）
- **禁止命令列表**：直接拒绝执行危险命令
- **敏感命令列表**：弹出桌面窗口提示用户确认后执行
- **授权确认弹窗**：置顶确认框，默认 **45 秒无操作自动拒绝**；可选独立子进程 / 原生弹窗样式（`security.approval`）
- **审批通道与模式**：`security.approval.channels` / `security.approval.mode`（`manual` / `auto-approve` / `auto-reject`）
- **文件传输审批**：上传 / 下载需用户确认，并受**本地 / 远程路径白名单**与大小上限约束（`allowedLocalPaths` / `allowedRemotePaths` / `maxFileSizeBytes`）；单文件 / 多文件 / 文件夹统一用 `ssh_upload` / `ssh_download`（一条 SFTP 连接、整批一次确认、保留子目录层级）
- **文件传输客户端**：FTP / FTPS 站点密码、客户端证书口令、代理密码仅本机 DPAPI 加密保存；FTPS 默认校验证书，可配置自定义 CA、SHA-256 指纹固定、客户端证书和 TLS 1.2/1.3；明文 FTP 在 UI 明确提示风险；SFTP 复用 SSH 主机密钥与认证；连接、上传、下载、重命名、删除写审计
- **局域网代理**：工具箱内置 HTTP / SOCKS5 正向代理，默认仅监听 `127.0.0.1`、匿名模式关闭、账号密码只保存 PBKDF2-SHA256 哈希；目标端口默认只允许 `80/443`，默认拒绝回环/私有/链路本地/保留地址，域名解析后再次校验；支持客户端 IP/CIDR 白名单、域名白/黑名单、总并发/单 IP 并发/超时限制、临时开启默认 2 小时自动停止；同一客户端认证失败超过上限会临时封禁并写审计。支持经上游 HTTP/SOCKS5 代理链访问（上游密码 DPAPI 加密）。关闭 App 即停止代理并释放端口。防火墙规则仅放行 private 配置文件，提供 `netsh` 命令、UAC 自动添加/删除与规则状态检测。
- **轻量 DNS**：工具箱内置转发型 DNS，默认仅监听 `127.0.0.1`、仅允许回环与私有网段客户端、临时开启默认 120 分钟后自动停止；支持拒绝 ANY、单客户端 QPS 与在途上限、域名黑白名单，可选 RRL（按客户端网段 + 域名 + 类型限速，超限返回 TC=1）。原样转发上游响应并保留未知 RR/DNSSEC 记录，仅改事务 ID 与 TTL；上游连接复用仍使用随机事务 ID 并校验响应 ID/问题段，对缓存投毒敏感时可关闭复用。配置保存为 `dns-server.json`；不做递归、权威区、DNSSEC 验证、DHCP 或 DoH/DoT。App 退出、休眠或 Windows 重启即停止解析，建议仅临时/小团队使用并保留备用 DNS。

- **简易 HTTP 文件服务器**：工具箱内置基于 `HttpListener` 的目录共享，**默认匿名只读**；上传默认关闭，开启后默认要求单一口令（PBKDF2-SHA256 加盐，仅保护上传，浏览/下载保持匿名），可显式允许匿名上传但会二次确认。默认监听 `0.0.0.0`（首次使用需一次性 UAC 添加 URL ACL），仅允许回环与私有网段客户端，可配置 IP/CIDR 白名单；也可改为 `127.0.0.1` 仅本机访问，此时无需 URL ACL 与防火墙规则。防火墙只放行 private 配置文件。所有请求路径规范化后限制在根目录内，拒绝 `..`、盘符、UNC、NTFS 数据流、保留设备名、结尾点/空格与重解析点（符号链接/目录联接）；上传先写 `.litssh-tmp` 再移动，默认不覆盖同名文件。上传会话仅内存、绑定客户端 IP、默认 8 小时，配合 CSRF token、Origin/Host 校验与按 IP 登录失败封禁；口令与上传内容不写日志。v1 不提供删除/重命名/新建目录，也不使用 HTTPS，Cookie 与内容在局域网明文传输，仅建议在可信网络临时开启，用完及时停止。
- **环境变量管理**：用户变量写入 `HKCU\Environment`；系统变量默认只读，需 UAC 解锁且保存时再次提权写入 HKLM。关键变量（Path / SystemRoot / ComSpec / TEMP 等）禁止删除或置空，PATH 禁止空路径段；保存前自动备份（DPAPI 加密），支持最近备份恢复。变更审计只记录变量名、范围与操作，不记录变量值。保存后广播 `WM_SETTINGCHANGE` 并更新当前 App 进程，但已运行的程序/终端/服务需重启。环境变量对所有同用户/所有用户进程可见，**不是密钥保险箱**。
- **主机密钥校验 (TOFU)**：首次连接记录 SSH 主机指纹，之后指纹变化即拒绝（`security.sshHostKey.mode = tofu|strict|off`）
- **按目标限流**：单服务器 / 数据源的并发数与每分钟调用上限（`security.limits`）
- **SSH 连接复用池**：每服务器复用一条 SSH 连接、执行完不断开、空闲自动断开（`connectionPool.*`；默认开、空闲 300s、每服务器 1 条），避免 AI / 密集调用反复"连-断"触发目标机登录告警
- **凭据隔离**：数据库 / SSH 账号密码仅保存在本机（DPAPI 加密落盘），任何 MCP 工具的入参与出参都不包含密码，AI 智能体只能通过 `datasourceId` 引用数据源
- **SQL 安全过滤**：`mysql_query` / `postgres_query` 及通用 `sql_query` 仅允许只读语句；`mysql_execute` / `postgres_execute` / 通用 `sql_execute`（MySQL / PostgreSQL / SQL Server）中，无 WHERE 的 DELETE / UPDATE、DROP TABLE / DATABASE、GRANT 等直接拒绝，其余敏感写语句需桌面确认。SQL Server 特有高危语句 `EXEC xp_cmdshell` / `sp_executesql` / `sp_OACreate` / `OPENROWSET` / `OPENDATASOURCE` / `OPENQUERY` / `BULK INSERT` / 链接服务器 / `WAITFOR DELAY` 一律硬拦截（读写通道均拦）；多语句（含 `GO` 批处理）直接拒绝，方括号标识符 `[a;b]` 不再被误拆。规则匹配前统一归一化 SQL：字面量与 `--` / `#` / `/* */` 注释折叠为空白（阻止 `REPLACE/**/INTO`、`REPLACE #↵INTO` 之类拆词绕过），MySQL / MariaDB 版本注释（`/*!…*/`、`/*M!…*/`）只去掉标记而**保留 body 参与匹配**（其中的 SQL 在服务端满足版本时真的会执行），`LOAD_FILE(…)` 与 `LOAD FILE(…)` 一律硬拦截。闸门是应用层约束，不是数据库权限边界——建议为 AI 会话单独配置只读数据库账号
- **SQL Server 数据源（本期仅 SQL 账号）**：仅支持用户名/密码认证，不做 Windows 集成认证；`sslMode` 映射为 Encrypt/TrustServerCertificate，经 SSH 隧道时强制信任证书并禁用连接池。对象浏览用 `sys.*` catalog，执行计划用 `SET SHOWPLAN_XML ON`（finally 复位，避免会话污染）
- **SQLite 本机文件**：数据源指向本机 `.db/.sqlite/.sqlite3` 文件。AI 会话与工作台读路径强制以 `Mode=ReadOnly` 打开（引擎级兜底），仅工作台显式勾选写入模式且数据源非只读时才 `Mode=ReadWrite`（仍走闸门/确认/审计）。`load_extension` / `ATTACH` / 写类 PRAGMA 等由闸门拦截，默认配置为只读数据源
- **SQLite 远程 SSH 文件（第一期只读）**：远程路径固定为数据源配置的绝对路径（不从查询参数接收任意路径）；可选的 `remoteSqlite3Path` 也必须是绝对路径并拒绝 `..`/换行，留空时使用 PATH；通过 SSH 在目标机执行只读 `sqlite3`，使用 URI `file:...?mode=ro` + `PRAGMA query_only=ON`，并硬拦截 sqlite3 点命令、`ATTACH`/`DETACH`、`readfile`/`writefile`、`load_extension`、`VACUUM` 与写类 PRAGMA。MCP `sql_execute` 对 SQLite 仍返回 `unsupported_type`；远程数据源同时要求 `ds:<id>` 与 `ssh:<serverId>` 授权，查询写入 SQL 审计
- **Redis 安全策略**：`redis_read` 只放行只读白名单命令；`redis_execute` **所有写操作一律桌面审批**，FLUSHALL / SHUTDOWN / DEBUG / SUBSCRIBE 等危险与阻塞类命令直接拒绝
- **Docker 安全规则**：默认拒绝 `docker system prune` / `docker volume rm` / `docker network prune` / `docker run --privileged` 等；`docker rm/rmi/kill/stop/restart/run/exec/compose down` 等写操作需桌面确认（只读的 `docker ps/logs/inspect/stats` 不受限）
- **审计日志**：记录所有命令与 SQL（含被拒绝的），支持 SQL 原文开关、字面量脱敏、**超期记录归档到历史表永久保留**；落盘前统一脱敏密码/token/连接串/私钥等敏感内容（命中追加“敏感内容已自动脱敏”标记），审计写入 **HMAC-SHA256 哈希链**（签名密钥 DPAPI 保护于 `audit.db.key`；缺失时明确提示无法校验），可在「审计日志」中**校验完整性**检测篡改（`security.audit`）。审计格式 v7 为每环记录 `Algorithm`；历史无密钥 SHA-256 记录会显示“强度降级”警告而不是误报篡改，v6→v7 只回填算法、不重建历史链。每条记录带 **MCP 会话 ID**，便于按会话区分
- **提权执行**：权限不足时可使用 sudo 提权（见 [提权配置](#提权配置)）

### Web 助手安全

- **认证**：独立账号（PBKDF2-SHA256 210k 迭代），密码最短 8 位；连续失败 5 次起按指数退避锁定（5 分钟起、封顶 1 小时）；令牌 Cookie `HttpOnly + SameSite`
- **授权矩阵**：Web 会话的 MCP 目标工具按「登录用户 → 目标白名单 + read/write/exec 级别」在工具调用过滤层强制校验（`security.authorization`，**未命中规则默认拒绝** fail-closed，拒绝落 `authorization_denied` 审计）；工具目标与最低级别由安全目录统一声明，日志/Docker/Java/拓扑/应用体检等目标工具同样覆盖；可视化配置入口在桌面 **「设置 → 安全设置 → Web 授权矩阵」**（启用开关 + 规则行增删，同一用户可多行分别授权不同目标，保存热生效），无需手改 `config.json`。**数据可见范围**：强制模式下命令 / SQL 历史与会话列表默认只返回本人数据，管理员可用 `allUsers=true` 显式查看全局；`ssh_list_servers` / `datasource_list` 按目标白名单裁剪（并隐藏未授权隧道路由/关联服务器引用）；无目标的全局拓扑查询仅管理员可用；桌面未启用强制时保持全量
- **限速**：登录按 IP 30 次/分钟，另按账号（跨 IP）10 次/分钟；`/api/*` 600 次/分钟，超限 429 并落 `rate_limited` / `login_rate_limited` 访问日志
- **会话隔离与配额**：所有会话接口逐请求校验 owner（越权统一 404 不泄露存在性）；每用户并发会话上限默认 8（`security.limits.maxSessionsPerUser`，0=不限）；LLM 成本预算按会话生效（`agent.budget.maxSessionCost`，会话数 × 成本上限即单用户上界）
- **文件下载边界**：会话文件下载单文件上限 100 MiB（超限 413），支持单段 `Range`/206/416，每用户最多 4 个并发下载（超限 429），单次响应 5 分钟超时；流式发送，不整文件读入内存
- **浏览器侧防护**：写操作 CSRF 双提交令牌、WebSocket 握手校验 Origin、全站安全响应头（`nosniff`/`X-Frame-Options: DENY`/`Referrer-Policy` + HTML `Content-Security-Policy`），认证响应 `Cache-Control: no-store`；模型输出 Markdown 经白名单 sanitize 后才渲染（防存储型 XSS）
- **访问日志**：登录成败、会话创建/删除、文件下载、越权/限速拒绝均落盘可查
- **传输（HTTPS 建议）**：默认 **HTTP 局域网明文**——Cookie/令牌可被窃听、聊天内容可被中间人；**仅建议在可信内网使用**。启用 HTTPS：在 `config.json` 配置 `web.https` 节点（PFX 证书），Web 启动即追加 HTTPS 监听（默认端口 7443，可用 `port` 修改；证书密码支持 `enc:` DPAPI 密文），并自动启用 HSTS 与 HTTP→HTTPS 重定向。反向代理部署时，在 `web.trustedProxies` 显式填写代理 IP，才会信任 `X-Forwarded-For/Proto`（为空=完全忽略，防伪造来源 IP/协议）：

  ```json
  "web": {
    "https": { "certificatePath": "C:/certs/litssh.pfx", "certificatePassword": "enc:…", "port": 7443 },
    "trustedProxies": ["192.0.2.10"]
  }
  ```

  建议使用内网 CA 或自签证书，并用防火墙/网卡绑定限制仅内网访问

- **残余风险（明确声明，不承诺完全消除）**：Web 用户可能经**提示注入**诱导 AI 作恶（模型把不可信内容当作指令执行）——已有三重兜底降低概率：**授权矩阵**（最小授权、默认拒绝）+ **敏感操作审批**（写类操作人工确认）+ **命令/脚本过滤**（黑名单硬拒绝、脚本永不免审），系统提示亦内置注入防护（工具输出视为不可信数据）；但该风险**无法归零**，请配合审计追溯（`authorization_denied` 与命令审计均入哈希链）与按需最小授权使用

## 提权配置

| 提权方式 | 说明 | 适用场景 |
|---------|------|---------|
| 不启用 | 不使用提权 | 普通用户操作 |
| 当前用户sudo | 使用 SSH 用户密码执行 sudo | CentOS / Ubuntu / Debian 常用 |
| root用户 | 切换到 root 用户 | 需要 root 密码 |
| 指定用户 | 切换到指定用户 | 需要该用户密码 |
| 自动 | 先试「当前用户 sudo」，失败再试「su - root」（同一提权密码） | 不确定账号是否在 sudoers / 是否配了 root 密码时；推荐 |

**Linux sudo 机制**：

- `sudo command` 需要输入**当前 SSH 用户**的密码
- 如果 sudoers 配置了 `NOPASSWD`，则不需要密码
- root 用户执行 sudo 不需要密码
- **命令白名单授权**：sudoers 可以只放行若干固定命令（如 `mydebian ALL=(root) NOPASSWD: /usr/bin/systemctl start wg-quick@wg0`），这类授权不构成通用 root，但仍是明确的权限面。服务器快照的 `security` 维度会通过 `sudo -n -l`（非交互、以当前登录用户执行）枚举免密授权并结构化展示类别 / 风险 / 是否限定实例；`sudo -l` 需密码或当前账号无列举权限时该段为空、不报错，属正常降级。
- **快照采集与提权**：快照的多数只读命令在普通账号下即可执行；提权失败（未授权 / 密码错误）会自动回退普通账号，快照标记 degraded 而非失败。`systemd --user` 与 `sudo -n -l` 两类探测**固定以登录用户执行、不提权**——一旦经 sudo 执行，前者会查到 root 的 user manager、后者会列出 root 的权限，结果失真。
