# Codex 任务：操作记录页与设置变更上报（登录第 3 步 · 3f，第 3 步最后一个）— 2026-11-04

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。

已经有（还没 commit）：
- `client/SmartTrack.ClientCore/Api/AdminApiClient.cs` 的 `ListAuditAsync`，返回 `AuditPage`、`AuditEntry`。
- `Api/AuditReporter.cs` 的 `ReportSettingsChanged(factoryId, area, fieldNames)`。后端只接受这几个 area：`camera`、`plc`、`plc_engineering`、`image_preview`。
- `Permissions`、`UserSession`。
- `AccountsView.cs`（3e），页面写法可以照它。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端。
- **可以改的文件：**
  - 新增 `client/SmartTrack.Client/AuditLogView.cs`、`client/SmartTrack.ClientCore/Api/AuditPresentation.cs`、`tests/SmartTrack.ClientCore.Tests/AuditPresentationTests.cs`。
  - `MainForm.cs`、`Program.cs`：只做注册。
  - `Permissions.cs`：只加页面键。
  - `Production/CameraFeed.cs`：只在保存成功的路径上加上报。
  - `SystemPlcView.cs`：只在 PLC 设置保存成功的路径上加上报。
  - `ServiceCollectionExtensions.cs`：只在 DI 需要时改。
- **上报只记设置的名字，绝不记值**（主机、端口、软元件地址都不进记录）。上报失败不影响保存结果，也不改提示文字。
- 界面英文；写法照 `AccountsView.cs` 和 `ExportTemplatesView.cs`；多行写法。
- **不跑全量测试**，只跑第 5 节。

## 1. 显示文字（`Api/AuditPresentation.cs`，纯静态函数）

- `ActionText(string action)`：

| action | 显示 |
|---|---|
| `login` | Logged in |
| `logout` | Logged out |
| `login_failed` | Login failed |
| `login_locked` | Login refused (account locked) |
| `user_created` | Account created |
| `user_updated` | Account changed |
| `password_changed` | Password changed |
| `password_reset` | Password reset |
| `setting_changed` | Setting changed |
| `settings_changed` | Settings changed |
| `production_started` | Production started |
| `production_stopped` | Production stopped |
| 其他 | 原样显示 |

- `Details(AuditEntry entry)`：一行英文。
  - `production_*`：`Product P-LIVE · Batch B-1 · Session 3`，缺的部分省略。
  - `settings_changed`：`Camera: Host, Port`。area 显示为 `Camera`、`PLC`、`PLC engineering`、`Image preview`。
  - `setting_changed`，setting 为 `record_operator`：`Record the logged-in operator with scans: on`（或 `off`）。
  - `user_updated`：`Changed: display_name, active`。
  - 其他：空字符串。
  - 只读后端返回的已知键，类型不对就当作没有，不抛异常。
- `UserText(entry)`：`actor_username`，为空时显示 `—`。
- `TargetText(entry)`：`target_username`，为空时显示空字符串。
- `ChangedFields(old, new)`：两个辅助函数，分别给相机和 PLC 用，返回变化了的设置名。
  - 相机：`CameraConnectionSettings` 的 `Mode`、`Host`、`Port`。
  - PLC：`PlcFieldSettings` 的 `Mode`、`LogicalStationNumber`、`RejectDevice`、`RejectSignalBehaviour`、`RejectPulseMilliseconds`。
  - `old` 为 null 时，返回所有有值的设置名。

## 2. 操作记录页（Settings → AUDIT LOG，`AuditLogView.cs`）

- 页面键 `audit`，加在 `ACCOUNTS` 后面。`Permissions.CanOpenPage` 里加 `audit`：只有 `Super`、`FactoryAdmin` 能打开。
- 工厂用 Console 当前选中的工厂；没有选工厂时，与 `AccountsView` 显示同一句提示。
- **筛选：**
  - `Action` 下拉框：`(all)` 加第 1 节表里的 action，显示用 `ActionText`。
  - `From` / `To`：照 HistoryView 的 UTC 日期选择方式，带启用复选框。
  - 按钮：`Search`、`Refresh`。
- **列表列：** `Time (UTC)`、`Action`、`User`、`Target`、`Details`。时间格式与 History 相同（`HistoryPresentation.Time`）。
- 每页 200 条，有 `next` 时显示 `Load more`，接着往下加。
- 打开页面、切换工厂、登录用户变化时，自动查一次。
- 错误显示 `AdminResult.Message`。

## 3. 设置变更上报

- **相机：** `CameraFeed` 构造函数加可选参数 `AuditReporter? audit = null`。在 `SaveAndApply` 保存成功之后：
  - 用第 1 节的函数比较保存前和保存后的设置。
  - 有变化，并且 `_console.Factory` 不为 null 时，调用 `ReportSettingsChanged(factory, "camera", fields)`。
- **PLC：** `SystemPlcView` 在 `_field.Save(settings)` 成功之后同样处理。area 用 `plc`。
  - 取保存前设置的方法与现有代码一致，例如 `_field` 当前保存的值。
  - `AuditReporter` 用构造函数或 `Bind...` 方法传进来，选改动最小的方式。
- PLC 工程设置（时间窗、工程师确认）现在只能用管理命令改，没有界面，不用处理。

## 4. 不要做的

- 不改后端，不加新的 action。
- 不做导出操作记录。

## 5. 验证（只做这些）

- `AuditPresentationTests.cs`：最多 6 个测试，覆盖 `ActionText`、几种 `Details`、类型不对的 details 不抛异常、两个 `ChangedFields`。
- `SmartTrack.Client` 和测试项目构建 0 警告 0 错误。
- 只跑：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter "FullyQualifiedName~AuditPresentationTests|FullyQualifiedName~AdminApiTests|FullyQualifiedName~CameraSettings"`。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不打开界面。

## 6. 报告

简短回复：改了什么、构建和测试结果、PLC 保存前的值是怎么取的。
