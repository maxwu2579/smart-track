# Codex 任务：客户端管理接口与操作上报（ClientCore，登录第 3 步 · 3d）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。

后端已经有这些接口（3a–3c 还没 commit，代码在工作区）：

| 接口 | 用途 |
|---|---|
| `GET/POST /api/v1/factories/{factory_id}/users`、`PATCH /api/v1/users/{user_id}`、`POST /api/v1/users/{user_id}/password-reset` | 账号管理，见 `backend/app/api/accounts.py` |
| `GET/PUT /api/v1/factories/{factory_id}/operator-recording` | “扫描记录带操作员”开关，见 `backend/app/api/factory_settings.py` |
| `POST /api/v1/audit-events` | 客户端上报操作，不需要登录 |
| `GET /api/v1/factories/{factory_id}/audit-events` | 管理员查看操作记录 |
| History 行 | 多了 `operator` 字段 |

上报接口只接受固定字段，见 `backend/app/application/audit.py` 的 `_SCHEMAS`：
- `production_started`、`production_stopped`：`product_code`、`batch_code`、`session`。
- `settings_changed`：`area`（`camera`、`plc`、`plc_engineering`、`image_preview`）和 `fields`（逗号分隔的设置名，不含值）。

这一步**只做 ClientCore 和单元测试，不做界面**。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端、`SmartTrack.Client`（WinForms）。
- **上报绝不能影响生产：**
  - `Start` 和 `Stop` 不等上报结果。
  - 上报失败不重试到卡住，不抛异常，不改变 Console 状态。
  - 后端连不上时也一样。
- 密码只出现在调用参数里，不进日志、不进 `ToString()`、不进异常信息。
- 风格与 `Api/AccountsApiClient.cs`、`Api/FakeScanApiClient.cs` 一致。
- **不跑全量测试**，只跑第 5 节。

## 1. 管理接口客户端（`Api/AdminApiClient.cs`）

- 新的类型化 HttpClient，注册方式与 `AccountsApiClient` 相同：`Configure`、`StationCredentialHandler`、`UserSessionHandler`、`RedactLoggedHeaders`。
- **写操作只发一次，不重试。** 读操作可以照 `FakeScanApiClient` 对“结果未知”的有限重试，也可以不重试，选简单的那种。
- 方法：
  - `ListUsersAsync(factoryId)`
  - `CreateUserAsync(factoryId, username, displayName, role, password, canExportHistory)`
  - `UpdateUserAsync(userId, expectedVersion, displayName?, active?, canExportHistory?)`：只发送不为 null 的字段。
  - `ResetPasswordAsync(userId, password)`
  - `GetOperatorRecordingAsync(factoryId)`、`SetOperatorRecordingAsync(factoryId, enabled)`
  - `ListAuditAsync(factoryId, occurredFrom?, occurredTo?, action?, limit, before?)`
- 返回 `AdminResult<T>(bool Ok, T? Value, string? ErrorCode, string Message)`。`Message` 是可以直接显示的英文：
  - `duplicate_username`：`This username is already in use.`
  - `invalid_account`：`Check the username (a letter first, then letters, digits, _ . -) and the password (8–128 characters).`
  - `role_required`：`Your account cannot do this.`
  - `stale_version`：`This account was changed elsewhere. Reload the list and try again.`
  - `not_found`：`Not found. Reload the list.`
  - `session_required`：`Your session has ended. Log in again.`
  - 连不上后端：与 `AccountsApiClient` 同一句。
  - 其他情况：通用的一句。
- DTO：
  - `ManagedUser(Id, Username, DisplayName, UserRole Role, Guid? FactoryId, bool CanExportHistory, bool Active, int VersionNumber)`。
  - `AuditEntry(Id, OccurredAt, Action, ActorUsername?, TargetType?, TargetId?, TargetUsername?, IReadOnlyDictionary<string, JsonElement> Details)`。
  - `AuditPage(IReadOnlyList<AuditEntry> Items, string? Next)`。
  - 角色解析复用 `AccountsApiClient` 现有的写法，不要复制一份：把它提出来做成 `internal static`。

## 2. 操作上报（`Api/AuditReporter.cs`）

- DI 单例，有自己的类型化 HttpClient（注册方式同上）。
- 公开方法：
  - `ReportProductionStarted(Guid factoryId, string? productCode, string? batchCode, int session)`
  - `ReportProductionStopped(...)`：参数同上。
  - `ReportSettingsChanged(Guid factoryId, string area, IEnumerable<string> fieldNames)`
  - 都立即返回 `void`。
- 内部：
  - 有界队列，最多 100 条，满了丢弃新的并记一条警告。
  - 一个后台发送循环，按顺序发送。
  - 每条只发一次；失败记一条警告日志（只写 action 和状态码，不写 details）。
- **发送前在本地按后端的规则检查一次：**
  - `area` 不在白名单里，或字段名不符合 `[A-Za-z][A-Za-z0-9_.]{0,63}`：直接丢弃，并记警告。
  - 产品码、批次码为空时不放进 details。
- 实现 `IAsyncDisposable` 或 `IDisposable`：程序退出时停止循环，最多等 2 秒把队列里剩下的发完。
- `BusinessApiEnabled` 为 false 时什么都不做。

## 3. 接到 Console（`Production/ProductionConsole.cs`）

- 构造函数加可选参数 `AuditReporter? audit = null`。现有测试用的两处 `new ProductionConsole(...)` 不用改。
- **`StartAsync`：** 只有真的开始了才上报 `ReportProductionStarted`，也就是 `_running = true` 之后、返回 `Done` 的那条路径。在锁外调用。
- **`Stop()`：** 只有真的停了才上报 `ReportProductionStopped`。在锁里取值，在锁外调用。
- 工厂、产品码、批次码、`_session` 取当时的值。

## 4. History DTO

- `Api/HistoryDtos.cs` 的 `HistoryScanView` 加 `public string? Operator { get; init; }`。界面在 3e 再用。

## 5. 验证（只做这些）

- 新增 `tests/SmartTrack.ClientCore.Tests/AdminApiTests.cs`，最多 8 个测试，用假的 `HttpMessageHandler`：
  - `UpdateUserAsync` 只发送不为 null 的字段，并且带上 `expected_version`。
  - `duplicate_username` 和 `stale_version` 的提示文字。
  - `ListAuditAsync` 能解析 `items` 和 `next`，查询参数编码正确。
  - `AuditReporter`：
    - 上报立即返回。后端一直不回应时，Console 的 `Stop()` 不会被卡住（直接测 reporter 的方法耗时即可）。
    - 失败不抛异常。
    - 不合法的 `area` 或字段名不发送。
    - 发出去的 JSON 只有规定的键。
  - 日志里没有密码（`CreateUserAsync` 和 `ResetPasswordAsync` 各检查一次）。
- 构建：`SmartTrack.Client` 和测试项目都 0 警告 0 错误。
- 只跑：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter "FullyQualifiedName~AdminApiTests|FullyQualifiedName~UserSessionTests"`。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。

## 6. 报告

简短回复：新增和修改了哪些文件、测试和构建结果、没做的部分。
