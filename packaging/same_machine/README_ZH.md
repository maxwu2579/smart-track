# Smart Track V2 同机安装包 使用说明

## 版本状态（请先阅读）

| 项目 | 状态 |
|---|---|
| 软件链路（客户端 ↔ 后端 ↔ PostgreSQL，工位认证、扫描判定、Reject 派发记录、History 导出） | **已验收**（Fake 设备、Production 配置、正式工位 API） |
| 真实设备（SICK 相机、三菱 PLC / MX Component） | **待现场验收**；未在设置页选择真实设备时保持模拟模式 |
| 上线 | **不是上线通过版本**，不得用于真实产品追踪或真实 Reject |

- 相机与 PLC 默认均为 Fake。正式实例（production）启动时自动带启动授权，不需要另加参数；是否真的连接相机、写入 PLC，由 SETTINGS 中保存的设置决定，PLC 写入的其他条件（工程师就绪确认、Reject 时间窗、联锁）全部保留。
- 本包不含源码、数据库、PostgreSQL 安装程序、任何实例配置、密码或工位凭据。每台电脑都必须在本机初始化。

## 前提

- Windows 10/11 x64。
- PostgreSQL 已安装并在本机 `127.0.0.1:5432` 运行；初始化时需要一次 PostgreSQL 管理员账号密码（只用于创建本系统的专用账号和数据库，不保存）。
- 解压到普通本地目录（例如 `C:\SmartTrackV2`）。不要放在 OneDrive 同步目录；**不要在 Codex 等“打包应用”内部运行脚本**（Windows 会把实例文件重定向到该应用的私有目录，脚本会拒绝运行），请使用普通的 PowerShell 或双击 `.cmd`。

## 第一步：初始化（每台电脑、每个 Windows 账户一次）

在安装目录打开 PowerShell：

```powershell
.\Setup-SmartTrack.cmd -Kind production -FactoryCode F01 -FactoryName "一号工厂" -StationCode ST-01 -StationName "1号线工位"
```

按提示输入 PostgreSQL 管理员密码（默认账号 `postgres`，可用 `-AdminUser` 指定）。初始化会：

1. 创建专用普通账号 `smarttrack_v2_app` 和数据库 `smarttrack_v2`（随机密码，用当前 Windows 账户 DPAPI 加密保存）；
2. 执行数据库迁移（到 0014）；
3. 创建工厂和第一个工位，并把工位凭据用 DPAPI 保存给本机客户端。

已存在的同名数据库只会在确认是本系统创建的情况下复用，任何数据都不会被删除。

初始化后，由供应商用内置 SUPER 账号登录，在 Settings › ACCOUNTS 创建第一个 Factory admin，并在 Settings › LICENSE 输入授权码（见下文“登录、账号与授权”）。

## 第二步：日常启动与关闭

日常使用可直接**双击 `Start-Production.cmd`**（固定启动正式实例；关闭客户端后后端自动正常退出），或在 PowerShell 中运行：

```powershell
.\Start-SmartTrack.cmd -Kind production
```

`Start-Acceptance.cmd` / `Stop-Acceptance.cmd` 对应 Fake 验收实例。正式实例的入口自动带启动授权；验收实例仍需显式加 `-ApproveReal*` 参数。

启动器依次：执行迁移（无变化时不做任何事）→ 启动后端（仅监听 127.0.0.1）→ 等待健康检查与数据库就绪 → 打开客户端。
**关闭客户端窗口后，启动器会通知后端正常退出**（完成进行中的请求、关闭数据库连接）。

如启动器窗口被意外关闭，可运行：

```powershell
.\Stop-SmartTrack.cmd -Kind production
```

## PLC 现场配置（SETTINGS › PLC 页）

客户端导航为 Console / Profiles / Batches / History / Settings。Settings 内含：

- Camera
- PLC
- Fixed Fields
- Accounts
- Audit Log
- License
- Diagnostics
- Export Templates
- SAP Mappings
- Permissions（SUPER 另有 Production Data）

每个页面是否可用由 Settings › Permissions 的功能开关决定：供应商（SUPER）为 ADMIN 打开，ADMIN 再为 OP 打开。只显示有权限的页面。

在 **SETTINGS › PLC** 页保存本实例的 PLC 参数（正式界面不提供 FakePLC 选项）：

| 项目 | 说明 | 本工位已确认值 |
|---|---|---|
| Communication | 固定为 MX Component（文字显示，无选择项）；保存即保存为 MX Component | MX Component |
| Logical Station Number | MX Component 通信设置工具中的逻辑站号（0–1023） | 1 |
| Reject Device Address | 一个 M 位 | M420 |
| Reject signal | OnOnly（只写 1，由 PLC 复位）或 Pulse（写 1，保持设定毫秒后写 0）；未选择时不写 | 待现场测试决定 |

- 只能在**停止生产**时编辑；保存后**须重启客户端才生效**，页面显示当前实际生效值及来源。
- 配置按实例保存（`instance\client-state\plc-settings.json`），正式实例与验收实例互不影响。
- 保存**不会**连接 PLC、写入设备或开启任何授权。
- 现有配置仍为 FakePLC 时，页面明确显示“CURRENTLY IN SIMULATION MODE — THE REAL PLC IS NOT ENABLED”（当前为模拟模式，尚未启用真实 PLC），Console 上 FakePLC 的派发结果标为 `· SIMULATED`。模式只在保存并重启后改变，不会因移除选项而自动切换。
- FakePLC 仍保留在底层，供测试和独立测试入口（`-TestBench`）使用。
- **选择 MX Component 后始终是 MX Component**：任一写入条件缺失时页面显示阻断原因，RED 结果为 `DISPATCH_FAILED`，**不会**改用 FakePLC，也不会产生模拟的派发成功。FakePLC 只在配置仍为 Fake（启动配置或旧的保存值）时使用。

### 三件不同的事（不要混淆）

| 项目 | 当前状态 | 含义 |
|---|---|---|
| 接口约定 | **部分确认**：地址 M420 已确认；M420 是否由 PLC 自行复位尚未确认 | 每个已授权的 RED 向 M420 写入一次（OnOnly 或 Pulse，按现场测试结果选择） |
| 工程师就绪确认（`Plc:FieldInterfaceConfirmed`） | 未设置（默认） | PLC 工程师确认：本机 PLC 程序已按约定实现，PLC 侧已准备好进行**受控**的真实写入。是工程确认，**不是**验收结果 |
| 真实设备验收 | **未通过 / 未进行** | 由 Owner 在受控现场测试后决定；软件中**没有任何设置**会把它标记为通过 |

### 工程师配置（受控途径，仅限安装此系统的 Windows 账户）

```powershell
.\Manage-SmartTrack.cmd -Kind production plc-engineering --show
.\Manage-SmartTrack.cmd -Kind production plc-engineering --field-interface-confirmed yes --reject-window-ms <工厂提供的毫秒数> --engineer "<工程师姓名>"
```

| 字段 | 含义 |
|---|---|
| `--field-interface-confirmed yes/no` | 写入 `Plc:FieldInterfaceConfirmed`：上表中的工程师就绪确认 |
| `--reject-window-ms` | 写入 `Plc:RejectTimeWindowMilliseconds`：从扫描采集到 Reject 写入允许的最长时间（毫秒，1–600000），**必须使用工厂提供的值**；`unset` 表示未提供。没有默认值或示例值，超时的 Reject 一律不写 |
| `--engineer` | 设置人姓名，与设置时间一起显示在 SETTINGS › PLC 页的“DETAILS”中 |

- 记录保存在 `instance\client-state\plc-engineering.json`，客户端**重启后生效**，页面只读显示。
- 该命令**不会**给出写入授权，也不会连接 PLC。缺少任一值时写入继续被阻断。

### 首次受控现场测试的条件与设置

真实写入只在以下条件**全部**满足时发生（SETTINGS › PLC 页 DETAILS 中的 “Write conditions” 会列出第一个缺失项）：

1. 工厂电脑已安装 MX Component（x86），通信设置工具中逻辑站 1 指向正确的 FX5U 路由，并通过其连接测试。
2. SETTINGS › PLC 页保存：MX Component、逻辑站 1、M420，以及现场测试确定的 Reject signal（OnOnly 或 Pulse）。
3. PLC 工程师执行 `plc-engineering`：就绪确认 `yes`，并填入工厂提供的 Reject 时间窗。
4. 以正式实例启动（桌面图标、开机自启或 `Start-Production.cmd`），启动授权自动带上。
5. Reject 联锁未锁定；本机只运行一个带真实写入的客户端。

测试本身（单次 RED、连续 RED、PASS/NO_READ 不写、断线处理）按 PLC 设计文档 Stage C 执行；结果由 Owner 判定，软件不记录“验收通过”。

### 真实设备启动授权

- 正式实例（production）每次启动都自动带相机和 PLC 的启动授权，不需要任何参数，也不保存到文件。
- 相机：在 SETTINGS › Camera 保存一次 SICK TCP 地址和端口；按 START 时才连接相机。配置仍为 Fake 时页面显示模拟模式。
- PLC：真实写入仍需满足上面全部条件，缺一项就不写。
- 验收实例（acceptance）仍需显式给出：`.\Start-SmartTrack.cmd -Kind acceptance -ApproveRealCameraConnection` / `-ApproveRealPlcWrite`。
- 实际生效的授权记录在 `instance\logs\launcher.log`。

## 管理命令（管理权限，仅限安装此系统的 Windows 账户）

```powershell
.\Manage-SmartTrack.cmd -Kind production station-list
.\Manage-SmartTrack.cmd -Kind production station-rekey  --factory-code F01 --code ST-01
.\Manage-SmartTrack.cmd -Kind production station-revoke --factory-code F01 --code ST-01 --disable
.\Manage-SmartTrack.cmd -Kind production station-add    --factory-code F01 --code ST-02 --name "2号线" --credential-file C:\SmartTrack\st02\station.credential
.\Manage-SmartTrack.cmd -Kind production factory-add    --code F02 --name "二号工厂"
.\Manage-SmartTrack.cmd -Kind production history-setting --enabled off
```

```powershell
.\Manage-SmartTrack.cmd -Kind production account-list
.\Manage-SmartTrack.cmd -Kind production account-unlock --username <用户名>
.\Manage-SmartTrack.cmd -Kind production account-add --factory-code F01 --role FACTORY_ADMIN   # 或 --role OPERATOR；提示输入用户名、显示名和密码
.\Manage-SmartTrack.cmd -Kind production license-status
.\Manage-SmartTrack.cmd -Kind production license-clock-reset
```

- 重新签发（rekey）后旧凭据立即失效；撤销（revoke）后该工位所有请求被拒绝。
- `account-unlock` 立即解除输错密码造成的锁定；`account-add` 的密码不回显，也不写进命令行或日志。
- `license-status` 显示 Machine ID、授权状态和到期时间。
- `license-clock-reset` 用于电脑时钟被调乱、又改正之后，让软件接受当前时间；到期时间不变。
- 工位只能看到和修改本工厂的数据；Profile、Batch、Fixed Fields 编辑保留在客户端；创建工厂、工位管理、History 开关只能用管理命令。

## 登录、账号与授权

**账号**
- Factory admin（ADMIN）：使用 SUPER 为本工厂打开的功能（如管理 Operator 账号、输入授权码）。
- Operator（OP）：在 Console 生产（选产品和批次、START、STOP）、查看 History；导出等其他功能由 ADMIN 在 *Settings › Permissions* 按工厂打开（不能超过 ADMIN 自己的范围）。
- 不登录只能查看 Console；STOP 始终可用。没有工位凭据时任何人都不能登录，只开放 Console 和 Settings › Diagnostics。
- 点右上角的用户按钮登录。登录后同一个按钮可以：
  - Switch user…：换人登录，生产不停；
  - Change password…：改自己的密码；
  - Log out：退出。
- 密码 8–128 位。连续输错 5 次锁定 5 分钟。24 小时无操作自动退出。
- Settings › ACCOUNTS 管理账号：
  - New account…：新建；
  - Active：取消勾选即停用；
  - Reset password…：重置密码；
  - *Record the logged-in operator with each scan*：勾选后，扫描记录、History 和导出文件都会带上当时登录的操作员。默认关闭。
- Settings › AUDIT LOG 记录以下事件，只能追加：
  - 登录、退出；
  - 账号变更；
  - 开始和停止生产；
  - 设置修改（只记录字段名，不记录值）；
  - 授权变更。

**授权**
- 正式实例需要供应商的授权码才能 START。没有授权或授权过期时只拦 START；生产中途到期不停，STOP 始终可用。
- 授权码绑定本机 Machine ID。开通步骤：
  1. Settings › LICENSE → Copy Machine ID，发给供应商。
  2. 收到授权码后，粘贴到 *Enter a license key* → Apply key。
- 剩余不到 3 天时，顶部出现黄色提醒。续费时输入新码，时长接着原到期日往后加。
- 每个码只能用一次，须在生成后 14 天内输入。
- 电脑时间往回调超过 24 小时会拦住 START，改回正确时间即恢复。
- 换电脑或重装 Windows 需要新码。

## Fake 验收实例（可选）

```powershell
.\Setup-SmartTrack.cmd -Kind acceptance -FactoryCode F-ACC -FactoryName "验收工厂" -StationCode ST-01 -StationName "验收工位"
.\Start-SmartTrack.cmd -Kind acceptance
.\Start-SmartTrack.cmd -Kind acceptance -TestBench   # 独立测试入口：窗口带 TEST BENCH（FakeCamera / FakePLC 操作）
```

验收实例使用独立数据库 `smarttrack_v2_acceptance`、独立目录和端口 18091，只用于 Fake 设备验收，允许合成扫描。
**正式实例（production）始终拒绝合成扫描**（FakeCamera / 测试台），正式库不会写入合成数据。
正式界面不显示 TEST BENCH；只有带 `-TestBench`（或 `SmartTrack.Client.exe --test-bench`）启动的独立测试入口才显示，设备模式和授权不变。
需要多套验收环境时加 `-InstanceName <小写字母或数字>` 和 `-BackendPort <端口>`，所有命令都要带相同的 `-InstanceName`。

## 文件位置

| 内容 | 位置（production） |
|---|---|
| 实例目录 | `%LOCALAPPDATA%\SmartTrackV2\instance` |
| 后端日志（按 5 MB 滚动，保留 10 份） | `instance\logs\backend.log` |
| 启动器日志 | `instance\logs\launcher.log` |
| 客户端状态与日志 | `instance\client-state\`、`instance\client-state\logs\` |

验收实例在 `%LOCALAPPDATA%\SmartTrackV2-Acceptance\instance`。

## 安全说明

- 数据库密码与工位凭据只以 DPAPI（当前 Windows 账户）加密形式保存，不出现在日志、命令行或配置文件中；换 Windows 账户需在新账户下重新初始化或重新签发凭据。
- 后端只监听 `127.0.0.1`，不接受其他电脑访问；客户端只允许以 HTTP 连接本机回环地址。

## 已知限制

- 不含 PostgreSQL 安装、备份与恢复工具；升级新版本前请先由数据库管理员备份。启动器会自动执行新版本迁移。
- 不注册 Windows 服务；后端随启动器启动和关闭。
- 本包未做防反编译处理；交付要求为“不交付源码”。
