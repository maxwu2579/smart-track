# Codex 任务：许可授权（客户端，第 4 步 · 4b）— 2026-11-04

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md` 的“授权”部分。

4a 已经做好（还没 commit），后端代码在 `backend/app/api/license.py` 和 `backend/app/application/license.py`。

**`GET /api/v1/license`**
- 所有已登录用户都能调用。
- 返回 `{machine_id, state, expires_at, days_left, enforced}`。
- `state` 取以下值之一：`not_configured`、`machine_id_unavailable`、`none`、`active`、`expiring`、`expired`、`clock_problem`。
- `enforced` 只在生产环境为 true。

**`POST /api/v1/license/keys`**
- 只有 SUPER 和 FACTORY_ADMIN 能调用。
- body 为 `{key}`，成功时返回新的状态。
- 失败时的错误码：`invalid_license_key`、`license_wrong_machine`、`license_key_stale`、`license_key_used`、`license_clock_problem`、`not_configured`、`machine_id_unavailable`。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端。
- **授权只挡 START。**
  - 不停止正在运行的生产，不影响 STOP、扫描、剔除、登录、查看、导出。
  - 生产运行中授权到期或被判为过期：什么都不做，只显示提示。
- `enforced` 为 false（开发和测试环境）时，START 不受授权限制，但页面照常显示状态。
- 授权码文本不进日志、不进提示文字。输入框在应用成功后清空。
- 界面英文；写法照 `AccountsView.cs`、`AdminApiClient.cs`；多行写法。
- **不跑全量测试**，只跑第 5 节。

## 1. ClientCore

**`Api/LicenseClient.cs`**
- 类型化 HttpClient，注册方式与 `AdminApiClient` 相同。
- `GetStatusAsync`、`ApplyKeyAsync(text)`：返回 `AdminResult<LicenseStatus>` 风格的结果。写操作只发一次。
- 错误码对应的英文提示：
  - `invalid_license_key`：`This is not a valid license key. Copy the whole key and try again.`
  - `license_wrong_machine`：`This key was made for another computer. Send this computer's Machine ID to your supplier.`
  - `license_key_stale`：`This key is too old. Keys must be entered within 14 days. Ask your supplier for a new key.`
  - `license_key_used`：`This key has already been used.`
  - `license_clock_problem`：`The computer's clock was set back. Correct the date and time, then try again.`
  - `not_configured`：`License checking is not set up in this installation. Contact your supplier.`
  - `machine_id_unavailable`：`The Machine ID cannot be read on this computer. Contact your supplier.`
  - 其他错误码沿用 `AdminApiClient` 的通用提示。

**`Production/LicenseMonitor.cs`**（DI 单例）
- 保存最后一次读到的 `LicenseStatus` 和读取时间，提供 `event Changed`。
- **什么时候刷新：**
  - 登录成功、换用户之后（订阅 `UserSession.Changed`）。
  - 已登录期间，每 10 分钟刷新一次。用 `TimeProvider` 的定时器，方便测试。
  - `RefreshAsync()`：调用方主动刷新。
  - 没有登录时不请求。
- `StartBlock(LicenseStatus? status)`：纯静态函数，返回挡住 START 的原因，或者 null。
  - `status` 为 null（还没读到），或者 `enforced` 为 false：返回 null，交给下面第 2 条处理。
  - `enforced` 为 true，并且 `state` 不是 `active` 或 `expiring`：返回一句英文原因，并带上 `Open Settings › LICENSE.`。例如：
    - `none`：`No license is installed. START is blocked. Open Settings › LICENSE.`
    - `expired`：`The license has expired. START is blocked. Open Settings › LICENSE.`
    - `clock_problem`：`The computer's clock was set back. START is blocked until it is corrected.`
    - 其他状态各写一句。
- `Banner(LicenseStatus? status)`：纯静态函数，返回顶部提示文字和色调，或者 null。
  - `expiring`：`The license expires in N day(s). Renew it in Settings › LICENSE.`（Warn 色调）
  - `enforced` 并且会挡住 START：同 `StartBlock` 的那一句（Bad 色调）。
  - 其他情况：null。

**`Production/ProductionConsole.cs`**
- 构造函数加可选参数 `LicenseMonitor? license = null`。
- **`StartCoreAsync`**：在现有的锁内检查之后、联系后端核对之前，加一步：
  1. `await license.RefreshAsync()`。
  2. 拿到的状态 `enforced` 为 true 并且会挡住 START：返回 `Refused(StartBlock(...))`。
  3. 读取失败、而且上一次已知的状态是 `enforced`：也拒绝，提示 `The license could not be checked. Try again.`。
  4. 读取失败、而且从来没读到过状态：照常继续。开发环境和没有授权接口的旧后端不受影响；后端连不上时，接下来核对那一步本来也会失败。
- **`StartBlocker` 属性**：用最后一次的状态显示原因，让 START 按钮旁边能看到。不在这里发请求。

## 2. 界面

**Settings → LICENSE（新文件 `client/SmartTrack.Client/LicenseView.cs`）**
- 页面键 `license`，放在 `AUDIT LOG` 后面。`Permissions.CanOpenPage` 里加 `license`：只有 `Super`、`FactoryAdmin` 能打开。
- **`This computer`：**
  - Machine ID，用大号等宽字体。
  - 按钮 `Copy Machine ID`：复制到剪贴板，并显示 `Copied.`。
  - 一行说明：`Send this Machine ID to your supplier to get a license key.`
- **`License status`：**
  - 状态，用一句英文描述。
  - 到期时间：同时显示本地时间和 UTC。
  - 剩余天数。
  - 不是生产环境时加一行：`Not enforced in this test environment.`
- **`Enter a license key`：**
  - 多行输入框，等宽字体。
  - 按钮 `Apply key`。
  - 成功时显示 `License updated. It now expires on …`，并清空输入框。
  - 失败时显示第 1 节的提示。
- 打开页面时刷新一次。按钮 `Refresh` 也可以刷新。

**MainForm**
- 注册 `LicenseView`。`Program.cs` 用 `AddTransient` 注册。
- 订阅 `LicenseMonitor.Changed`：
  - 有 `Banner` 文字时，用现有的 `ShowNotice` 显示。
  - 不要覆盖“会话已结束”的提示。
  - 文字没有变化时不重复设置。

## 3. Console

- `ProductionConsoleView` 现有的 START 原因显示（`StartBlocker`）会自动带上授权原因，不用另外改。如果需要在授权状态变化时重新 `Render()`，就订阅 `LicenseMonitor.Changed`（构造函数可选参数）。

## 4. 不要做的

- 不做授权码生成工具（第 5 步）。
- 不改后端。

## 5. 验证（只做这些）

- 新增 `tests/SmartTrack.ClientCore.Tests/LicenseTests.cs`，最多 8 个测试：
  - `StartBlock`、`Banner` 的状态表，用 `[Theory]`：`enforced` 为 true 和 false 各覆盖一遍，`expiring` 时 N 天的写法正确。
  - `LicenseClient` 的错误码提示，用假的 handler。
  - `ProductionConsole.StartAsync`：
    - `enforced` 并且 `expired`：被拒绝。
    - `enforced` 并且 `active`：不因授权被拒绝。
  - 生产运行中，授权状态变成 `expired`：`IsRunning` 仍为 true。
  - 这些测试参照现有 `ProductionConsoleTests` 的做法，用假的后端 handler。
  - 授权码文本不出现在日志里。
- `SmartTrack.Client` 和测试项目构建 0 警告 0 错误。
- 只跑：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter "FullyQualifiedName~LicenseTests|FullyQualifiedName~ProductionConsoleTests"`。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不打开界面。

## 6. 报告

简短回复：改了什么、构建和测试结果、`StartCoreAsync` 里授权检查放在了哪一步。
