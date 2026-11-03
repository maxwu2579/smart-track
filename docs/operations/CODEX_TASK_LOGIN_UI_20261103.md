# Codex 任务：登录画面、用户菜单、页面按角色显示（登录第 2 步 · 2c）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。

2b 已经做好了，都在 `client/SmartTrack.ClientCore/Api/`：
- `UserSession`：当前用户和 `Changed` 事件。
- `AccountsApiClient`：`LoginAsync`、`LogoutAsync`、`ChangePasswordAsync`、`RefreshAsync`。
- `Permissions`：`CanOpenPage`、`CanOperateConsole`、`CanExportHistory`、`CanEditConfiguration`。

**这一步只做界面：登录对话框、改密码对话框、MainForm。** 页面里面的按钮（Console、History、Profiles）留到 2d。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端、ClientCore。
- 只改 `client/SmartTrack.Client/MainForm.cs`（以及确实需要时的 `MainForm.Designer.cs`）。新增 `client/SmartTrack.Client/Ui/LoginDialog.cs`、`client/SmartTrack.Client/Ui/ChangePasswordDialog.cs`。
- **登录、退出、换人都不能影响生产：** 不调用 Stop、不解锁批次、不改 Factory 选择、不断开相机或 PLC。
- 密码只在输入框和调用参数里出现：不进日志、不进提示文字、不进诊断导出。对话框关闭后清空密码框。
- 界面英文；风格与 `Ui/ProductTitleDialog.cs`、`MainForm.cs` 一致：多行写法、有大括号，用 `Theme`、`DarkButton`、`PageKit`。
- **不跑测试**，只做第 5 节的构建。

## 1. 登录对话框（`Ui/LoginDialog.cs`）

- 照 `ProductTitleDialog` 的做法：
  - `AutoScaleMode.Font`，背景 `Theme.Panel`。
  - 输入框 `Theme.Well` 底、`Theme.Ink` 字。
  - 用 `FitHeight()` 让高度跟着内容走。
- 内容：
  - 标题 `Log in to Smart Track`。
  - `Username` 输入框。
  - `Password` 输入框（`UseSystemPasswordChar = true`）。
  - 一行红字（`Theme.BadText`）显示 `LoginResult.Message`。
  - 按钮 `Log in`（Primary）、`Cancel`（Neutral）。Enter 等于 Log in，Esc 等于 Cancel。
- 发送请求时禁用输入和按钮，回来后恢复。失败时保留用户名，清空并聚焦密码框。成功时 `DialogResult.OK`。
- 构造参数可以带一行说明，用于“会话已结束”“切换用户”等场合（见第 3 节）。

## 2. 改密码对话框（`Ui/ChangePasswordDialog.cs`）

- 同样的样式。三个密码框：`Current password`、`New password`、`Confirm new password`。
- 本地先检查：
  - 两次新密码不同：`The new passwords do not match.`
  - 长度不在 8–128：`The new password must be 8–128 characters.`
- 然后调用 `ChangePasswordAsync`，失败时显示它返回的 `Message`。成功后关闭，主窗口显示 `Password changed.`（用现有的 `ShowNotice`，Good 色调）。

## 3. MainForm

**用户按钮**
- 在顶栏 `_factoryButton` 和 `_clock` 之间加一个用户按钮（`_top` 加一列，`LayoutNav` 计算宽度时把它也算进去）。
- 没登录时显示 `LOG IN`，点击打开登录对话框。
- 登录后显示 `DisplayName ▾`，提示文字是角色（`Super`、`Factory admin`、`Operator`）。点击弹出菜单，样式照 `_factoryMenu`：
  - 第一行：不可点击的角色行，例如 `Signed in as Factory admin`。
  - `Switch user…`：打开登录对话框，说明行写 `Log in as another user. Production keeps running.`。成功后就是新用户；取消就保持原来的用户。
  - `Change password…`
  - `Log out`：直接调用 `LogoutAsync`，不用确认。
- `BusinessApiEnabled` 为 false 时（没有后端业务连接）隐藏用户按钮，页面也不做限制，保持现在的行为。

**启动**
- `OnShown` 里，后端检查之后，如果 `BusinessApiEnabled`：
  - 先 `await _consoleView.StartAsync()`。这个只读工位状态，不需要登录。
  - 再打开登录对话框。
  - **登录成功后**才 `LoadFactoriesAsync`。现在它在登录之前，正式环境里会得到 401。
- 取消登录：留在 Console，只能看，顶栏显示 `LOG IN`。

**用户变化**
- 订阅 `UserSession.Changed`。这个事件可能从后台线程来，用现有的 `OnUi(...)` 切回界面线程。窗口关闭时取消订阅。
- 每次变化时：
  1. 刷新用户按钮。
  2. 重新判断每个页面按钮能不能显示：`Permissions.CanOpenPage(user, key)` 为 false 的页面按钮隐藏，也不会出现在 MORE 菜单里。然后调用 `LayoutNav()`。
  3. 当前页面不允许时，切回 `console`。
  4. 换了一个新用户（`Id` 和上一次不同）时，重新读取列表：照 “Reload lists” 的做法，`_console.CanChangeFactory` 为真时 `LoadFactoriesAsync`，否则 `ReloadListsAsync`。这样锁定的批次和正在运行的生产都不受影响。
  5. `LastSignOut == Expired` 时，`ShowNotice("Your session has ended. Log in again.", Tone.Warn)`。不要自动弹出对话框。
- `ShowPage(key)` 开头加检查：Settings 的分区键和 `settings` 本身都要用 `Permissions.CanOpenPage` 判断，不允许就直接返回。底部状态栏点击跳转到 diagnostics、camera、system 时也会经过这里，被挡住的时候显示 `Log in as a factory admin to open this page.`。

**Factory 菜单**
- 选择别的 Factory 那几项，只有 `Permissions.CanEditConfiguration(user)` 时可以点。
- `Reload lists` 只要已登录就可以点。

## 4. 不要做的

- 不改 Console、History、Profiles 等页面内部（2d 再做）。
- 不做账号管理页、操作记录查看、首次设置向导（第 3 步）。
- 不加自动锁屏、不记住用户名或密码。

## 5. 验证（只做这些）

- `SmartTrack.Client` 构建 0 警告 0 错误。SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不跑测试，不打开界面。

## 6. 报告

简短回复：
- 改了什么、构建结果。
- 有没有哪一步按本文件做不了，原因是什么。
