# Codex 任务：客户端登录会话（ClientCore，登录第 2 步 · 2b）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。

后端已经有这些接口（`backend/app/api/accounts.py`）：
- `POST /api/v1/auth/login`
- `POST /api/v1/auth/logout`
- `GET /api/v1/auth/me`
- `POST /api/v1/auth/password`

会话令牌放在请求头 `X-SmartTrack-Session`。这一步**只做 ClientCore 和单元测试，不做界面**（界面是 2c）。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端、`SmartTrack.Client`（WinForms）。
- **令牌和密码只放在内存里**：不写文件、不写日志、不进诊断导出、不进 `ToString()` 或异常信息。
- 现有请求的行为不变：没有登录时，请求和现在完全一样。
- 风格与 `Api/` 下现有代码一致：多行写法、有大括号、有 XML 注释。
- **不跑全量测试**，只跑第 5 节。

## 1. 当前用户与会话（`Api/UserSession.cs`）

- `enum UserRole { Super, FactoryAdmin, Operator }`。解析后端返回的 `SUPER`、`FACTORY_ADMIN`、`OPERATOR`；遇到未知的角色值，按登录失败处理。
- `sealed record CurrentUser(Guid Id, string Username, string DisplayName, UserRole Role, Guid? FactoryId, bool CanExportHistory)`。
- `sealed class UserSession`，DI 注册为单例：
  - `CurrentUser? User`，`bool IsLoggedIn`。
  - `event EventHandler? Changed`：可能在后台线程触发，注释里写明界面要自己切回 UI 线程。
  - `SignedOutReason LastSignOut`：`None`、`LoggedOut`、`Expired`。界面在会话过期时显示 “Your session has ended. Log in again.”。
  - `internal` 方法：
    - `Start(token, user)`：开始会话。
    - `Clear(reason)`：结束会话。
    - `ExpireIf(token)`：只有当前令牌就是这一个时才清除，这样晚到的 401 不会把刚换上的新用户登出。
  - 加锁，参照 `BackendLink` 的写法。

## 2. 请求头（`Api/UserSessionHandler.cs`）

- `DelegatingHandler`：有令牌时加 `X-SmartTrack-Session` 头。
- 响应为 401，并且 JSON 的 `error_code` 是 `session_required`，并且这次请求确实带了令牌时，调用 `ExpireIf(那个令牌)`。读响应体之前先 `LoadIntoBufferAsync`，保证调用方还能再读。
- **其他 401 不清除会话**（例如工位凭据被拒）；403（`role_required`、`export_not_permitted`、`wrong_password`）也不清除。
- 在 `ServiceCollectionExtensions.cs` 里，把它加到 `FakeScanApiClient` 和 `HistoryExportClient` 上，放在 `StationCredentialHandler` 之后。`BackendHealthClient` 不加。

## 3. 账号接口客户端（`Api/AccountsApiClient.cs`）

新的类型化 HttpClient，用与 `FakeScanApiClient` 相同的 `Configure`，加 `StationCredentialHandler` 和 `UserSessionHandler`。JSON 用 snake_case，与 `FakeScanApiClient` 一样。

- **`LoginAsync(username, password, ct)`**
  - 返回 `LoginResult(bool Ok, string? ErrorCode, int? RetryAfterSeconds, string Message)`。
  - **只发一次，不重试。**
  - 成功时调用 `UserSession.Start`。如果之前已经有别的用户登录，就是切换用户：新用户登录成功以后，再尽力注销旧令牌。注销失败也没关系，界面上已经是新用户。
  - `Message` 是可以直接显示的英文：
    - `invalid_login`：`Wrong username or password.`
    - `account_locked`：`Too many failed attempts. Try again in N minutes.`。N 用 `Retry-After` 向上取整到分钟。
    - 连不上后端：`Cannot reach the backend. Check that Smart Track is running.`
    - 其他情况：通用的一句。
- **`LogoutAsync(ct)`**：先清除本地会话（`LoggedOut`），再尽力通知后端。界面不用等后端回应。
- **`ChangePasswordAsync(current, new, ct)`**：返回 `(Ok, ErrorCode, Message)`。
  - `wrong_password`：`The current password is incorrect.`
  - `invalid_account`：`The new password must be 8–128 characters.`
  - 改密码不会结束当前会话。
- **`RefreshAsync(ct)`**：调用 `GET /auth/me`，更新 `User`，例如管理员刚改了导出开关。返回 401 时由 handler 清除会话。
- 每个请求照常报告给 `BackendLink`，与 `FakeScanApiClient` 相同。日志只写路由和状态码。

## 4. 权限（`Api/Permissions.cs`，纯静态函数）

按计划文档的权限表：

- `CanOpenPage(CurrentUser? user, string pageKey)`：页面键用 `MainForm` 现有的那些。
  - `console`：任何人都能打开。没有登录时只能看。
  - `history`：已登录用户。
  - `profiles`、`batches`、`settings`，以及 Settings 里的 `camera`、`system`、`fixed`、`diagnostics`、`export-templates`，还有 `bench`：只有 `Super` 和 `FactoryAdmin`。
  - 未知的页面键返回 false。
- `CanOperateConsole(user)`：选择产品和批次、LOCK、START/STOP，已登录用户都可以。
- `CanExportHistory(user)`：`Super`、`FactoryAdmin`，或者 `Operator` 并且 `CanExportHistory` 为真。
- `CanEditConfiguration(user)`：`Super`、`FactoryAdmin`。

## 5. 日志脱敏与测试（只做这些）

- 检查 `Logging/LogRedactor.cs` 和 `DiagnosticsRedactor.cs`：`X-SmartTrack-Session: xxx`、`session_token` 的值，以及 `password` 和 `current_password` / `new_password` 的值，都要被遮住。缺哪个就补哪个。
- 新增 `tests/SmartTrack.ClientCore.Tests/UserSessionTests.cs`，最多 8 个测试，用假的 `HttpMessageHandler`，不连后端：
  - 有令牌时加请求头，没有令牌时不加。
  - 401 + `session_required` 清除会话；401 + 其他错误码不清除；403 `wrong_password` 不清除。
  - 旧令牌晚到的 401 不清除新会话。
  - 登录成功后 `User` 字段正确；`account_locked` + `Retry-After: 240` 的提示是 4 分钟。
  - `Permissions` 的权限表（一个测试，用 `[Theory]` 覆盖三个角色和未登录）。
  - 日志脱敏能遮住令牌头和 `new_password`。
- 构建：`SmartTrack.Client` 和测试项目都 0 警告 0 错误（`ServiceCollectionExtensions` 改了，客户端也要能编译）。
- 只跑：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter "FullyQualifiedName~UserSessionTests"`。脱敏测试写在 `UserSessionTests.cs` 里，不改现有测试文件。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。

## 6. 报告

简短回复：
- 新增和修改了哪些文件。
- 测试和构建结果。
- 生产运行中（扫描、剔除、警告列表）有没有调用业务接口（product、batch、custom-fields、history、export-templates）。如果有，列出来：退出登录以后这些调用会得到 401，2c 需要处理。
