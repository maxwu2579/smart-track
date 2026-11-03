# Codex 任务：Console 和 History 的按钮按登录与角色启用（登录第 2 步 · 2d）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。

2b 和 2c 已经完成：
- `UserSession`、`AccountsApiClient`、`Permissions` 在 `client/SmartTrack.ClientCore/Api/`。
- MainForm 已经有登录对话框、用户按钮、按角色隐藏页面；没登录时扫码枪输入也已经挡住了。

这一步只处理页面里面的按钮。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、后端、ClientCore。
- 只改：`client/SmartTrack.Client/ProductionConsoleView.cs`、`client/SmartTrack.Client/HistoryView.cs`、`client/SmartTrack.Client/MainForm.cs`（只删第 1 节那一行）。
- **STOP 永远可以按，不管有没有登录。** 停机是安全操作。
- 登录状态变化不能影响生产：不调用 Stop、不解锁、不改选择。
- 风格与周围代码一致；界面英文。
- **不跑测试**，只做第 4 节的构建。

## 1. MainForm

- 删掉 `RenderUser()` 里的 `_consoleView.Enabled = ...` 这一行。整个 Console 被禁用以后，STOP 也按不了。改由第 2 节逐个按钮控制。

## 2. ProductionConsoleView

- 构造函数加可选参数 `UserSession? userSession = null`。DI 会自动传入；为 null 时不做任何限制，保持现在的行为。
- 订阅 `UserSession.Changed`：在界面线程上调用 `Render()`，照这个文件里其他事件的做法切换线程。在 `OnClosing` 里取消订阅。
- 加一个判断 `var canOperate = _userSession is null || !_enabled || Permissions.CanOperateConsole(_userSession.User);`，在 `Render()` 里把它加到下面这些控件现有的 `Enabled` 条件上（用 `&&` 加上，不要改原来的条件）：
  - `_productBox`
  - `_batchBox`
  - `_refreshLimitsButton`
  - `_lockButton`（LOCK 和 Unlock 都算）
  - `_startButton`
  - `_resumeButton`
  - Fake 输入那几个按钮（`_scanButton`、`_lineButton`、`_disconnectButton`、`_malformedButton`）
- **`_stopButton` 不加。**
- 没登录时，在 Console 现有的提示位置显示一行：`Log in to operate the Console. STOP is always available.`。用这个文件现有的提示方式，不要新开对话框。
- **扫到未知产品码时**（`ScannerProductSelectionKind.UnknownProduct` 分支）：
  - 只有 `Permissions.CanEditConfiguration(user)` 为真（或 `_userSession` 为 null）时，才弹出现在那个 “Open Product Profiles to create it?” 对话框。
  - 否则不弹窗，用 `Say(...)` 显示：`Unknown product code: {code}. Ask a factory admin to add it in Product Profiles.`

## 3. HistoryView

- 构造函数加可选参数 `UserSession? userSession = null, AccountsApiClient? accounts = null`。
- `_exportButton.Enabled` 的现有条件上再加 `&& (_userSession is null || Permissions.CanExportHistory(_userSession.User))`。
- 不能导出时，按钮旁边或提示文字里显示 `History export is not enabled for this account.`，用这个文件现有的提示方式。
- **打开 History 页面时**（现有的 `OnVisibleChanged`）：如果有 `accounts`，先在后台调用一次 `RefreshAsync`，回来后重新判断导出按钮。这样管理员刚打开的导出开关，操作员不用重新登录就能用。`RefreshAsync` 失败就忽略。
- 订阅 `UserSession.Changed`，在界面线程上刷新导出按钮；关闭时取消订阅。
- 导出请求被后端拒绝、错误码是 `export_not_permitted` 时，显示同一句 `History export is not enabled for this account.`，不要显示通用错误。先看 `HistoryExportClient` 现在怎么把错误码交给界面。

## 4. 验证（只做这些）

- `SmartTrack.Client` 构建 0 警告 0 错误。SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不跑测试，不打开界面。

## 5. 报告

简短回复：
- 改了什么、构建结果。
- 有没有别的会改变数据的 Console 控件，本文件没有列出、你也没有限制。只列出来，不要改。
