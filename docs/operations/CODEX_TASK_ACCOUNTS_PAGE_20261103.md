# Codex 任务：账号管理页、操作员开关、History 的 Operator 列（界面，登录第 3 步 · 3e）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md` 的权限表。

3d 已经做好（还没 commit）：
- `client/SmartTrack.ClientCore/Api/AdminApiClient.cs`：`ListUsersAsync`、`CreateUserAsync`、`UpdateUserAsync`、`ResetPasswordAsync`、`Get/SetOperatorRecordingAsync`。
- `Permissions`、`UserSession`。
- `HistoryScanView.Operator`。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端。
- **可以改的文件：**
  - 新增 `client/SmartTrack.Client/AccountsView.cs`。
  - `MainForm.cs`：只做注册页面这一处。
  - `Program.cs`：只做 DI 注册。
  - `client/SmartTrack.ClientCore/Api/Permissions.cs`：只加页面键。
  - `HistoryPresentation.cs`、`HistoryColumnLayout.cs`：第 3 节。
  - `HistoryView.cs`：只在需要时改。
  - 对应的现有测试：只改到能通过为止。
- 密码只在输入框和调用参数里，不进日志、不进提示文字；对话框关闭后清空。
- 界面英文；照 `ExportTemplatesView.cs` 的写法：
  - `OperatorView`、`PageHeader`、`PageSplit`、`PageColumn`、`Section`。
  - `GuardedAsync`、`OnUi`、`RenderNow`、`UseDesignScale`。
  - `DarkButton`、`DarkCombo`。
  - 输入框和列表用 `Theme.Well` 底色。
- 多行写法，有大括号，不要把多条语句压成一行。
- **不跑全量测试**，只跑第 5 节。

## 1. 账号页（Settings → ACCOUNTS，`AccountsView.cs`）

- **页面键 `accounts`**，加到 Settings 的分区里，放在 `DIAGNOSTICS` 前面。
- `Permissions.CanOpenPage` 里加 `accounts`：只有 `Super`、`FactoryAdmin` 能打开。
- **工厂：** 用 Console 当前选中的工厂（`ProductionConsole.Factory`）。没有选工厂时显示 `Select a Factory in the top bar first.`，其他控件都禁用。
- **上面一块：`Scan records`**
  - 一个复选框 `Record the logged-in operator with each scan`。
  - 说明一行：`When on, History and the standard export show who was logged in for each scan.`
  - 打开页面和切换工厂时读取开关。勾选时保存；失败就恢复原值，并显示 `AdminResult.Message`。
- **左边：账号列表**
  - 列：Username、Display name、Role、Active、History export。
  - 打开页面、切换工厂、登录用户变化时，重新读取。
  - 按钮 `Refresh`。
- **右边：选中的账号**
  - `Display name` 输入框。
  - `Active` 复选框。
  - `Allow History export` 复选框：只对 Operator 显示，其他角色隐藏。
  - `Save changes`：用 `UpdateUserAsync`，带上 `VersionNumber`，只发改过的字段。
  - `Reset password…`：打开一个小对话框，输入两次新密码，长度 8–128，然后用 `ResetPasswordAsync`。
  - **能不能编辑：**
    - 当前用户是 `FactoryAdmin` 时，只能编辑 Operator。选中别的管理员或自己时，右边只读，并显示 `Only operators can be changed here.`。
    - 不能停用自己：选中自己时 `Active` 禁用。
    - 用户名不能改。
- **新建账号：`New account…` 对话框**
  - 字段：Username、Display name、Role、Password、Confirm password、Allow History export（仅 Operator）。
  - Role 下拉框：`Super` 可以选 `Factory admin` 或 `Operator`；`FactoryAdmin` 只能选 `Operator`。
  - 用户名和密码先在本地检查，规则与后端相同。错误显示在对话框里的一行红字，然后再调用 `CreateUserAsync`。
  - 成功后刷新列表并选中新账号。
- 两个对话框照 `Ui/LoginDialog.cs` 的样式写，放在 `Ui/` 下。
- 所有错误都显示 `AdminResult.Message`。`stale_version` 时自动刷新列表。

## 2. MainForm / Program

- `Program.cs` 注册 `AccountsView`，与其他 View 一样用 `AddTransient`。
- `MainForm` 构造函数加可选参数 `AccountsView? accountsView = null`，照 `exportTemplatesView` 的做法加进 Settings。

## 3. History 列表加 Operator 列

- `HistoryPresentation.CoreHeaders` 在 `Reject Request Status` 后面加 `Operator`。
- `HistoryColumnLayout.CoreDesignWidths` 对应加一个宽度 110。
- `Cells(...)` 输出 `scan.Operator`，没有值时用这个文件现有的缺失标记。
- 检查 HistoryView 里其他依赖列数或列序号的地方，一起调整，例如列宽保存和动态列的起始位置。
- 这是界面上的列表，一直显示这一列。导出是否有这一列由后端按工厂开关决定，这里不管。

## 4. 不要做的

- 不做操作记录查看页、设置变更上报（3f）。
- 不改后端。

## 5. 验证（只做这些）

- `SmartTrack.Client` 和测试项目构建 0 警告 0 错误。
- 只跑：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter "FullyQualifiedName~History|FullyQualifiedName~UserSessionTests"`。History 相关的测试可能因为多了一列而失败，按新的列调整这些测试的期望值。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不打开界面。

## 6. 报告

简短回复：改了什么、构建和测试结果、有哪些地方按本文件做不了。
