# Codex 任务：相机原始数据面板 + 相机测试连接 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核，和 `CODEX_TASK_SCANNER_PRODUCT_SELECT_20261102.md` 一起取代 `CODEX_TASK_SCANNER_AND_CAMERA_TOOLS_DRAFT_20261030.md`。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest` 和 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机 192.168.3.100、不操作真实 PLC、不改后端和数据库、不改判定逻辑。
- 代码风格与仓库一致；界面英文。
- **不跑全量测试**，只跑第 3 节写明的内容。

## 1. 相机原始数据面板（Settings → DIAGNOSTICS）

现场排查用：看相机到底发了什么。

**背景：** 现有规则 D13 是“相机原始行不保留”（`FakeCamera.EmitFrame` 的注释）。Owner 同意这个例外：只放内存、本次运行有效。**不写盘、不进日志、不进 History、不进诊断包**，把这条写进新类的注释。

- 新增单例 `CameraLineLog`（ClientCore）：环形缓冲，最多 200 行，每行存时间、原始内容（最多 512 字节，超出标记已截断）、解析结果（`OK` 或 `FAULT: <原因>`）。加锁只覆盖入队和复制。
- 接入两处：`CameraLine.cs` 约 496 行分帧器调用 `CameraLineParser.Parse` 之后（SICK TCP），以及 `FakeCamera.EmitFrame`。`CameraFeed` 的构造在 `ServiceCollectionExtensions.cs`，`SickCameraTcpAdapter` 在 `CameraFeed` 里创建，按现有方式把单例传进去。
- 这里在读取线路上：入队时只存字节，不做格式化。控制字符转义（`\r`、`\n`、`\xNN`）在显示时才做。
- `DiagnosticsView` 新区块 `CAMERA LINES (THIS SESSION)`：显示本地时间、内容、解析结果。`DiagnosticsView` 现在由 MainForm `new` 出来，沿用 `ConfigureExport` 的做法把数据源配置进去。
- 页面可见时用 1 秒定时器刷新，不要每来一行就刷新界面，不可见时不刷新。生产中不能给界面增加负担。
- 按钮 `Copy`、`Clear`（只清面板和缓冲区）。

## 2. 相机测试连接（Settings → Camera）

`CameraSettingsView` 增加按钮 `Test connection`：

- 地址用当前输入框的值，经 `CameraConnectionSettings.Validate` 校验，这样可以保存前先测。无效时按钮不执行并显示校验信息。
- 禁用条件：`_feed.CanApply` 为 false（运行中、启动中或连接占用中），避免干扰正在使用的连接。同一时间只跑一次测试。
- 第一步 ping（ICMP，2 秒超时，用异步方法，不卡界面）：显示 `Ping reply (x ms)` 或 `No ping reply`。**不要写 `Not reachable`**：有些设备不回 ping，这不代表连不上。
- 第二步 TCP：只有 `CameraOptions.RealDeviceConnectionApproved` 为 true 时才做。连上后**立即断开，不读取、不发送任何数据**，超时用 `ConnectTimeoutSeconds`。显示 `TCP port open` 或 `TCP port closed or filtered`。未授权时显示 `TCP test needs the camera start approval`。
- 结果显示在现有的 `_result`。不改任何设置，不影响 Start 的连接逻辑，不写诊断包。
- 把判断逻辑放 ClientCore，便于测试。

## 3. 验证（只做这些）

- 新增 ClientCore 单元测试，控制在 8 个以内：环形缓冲（上限、截断、Clear）、转义显示、TCP 结果分类（用 `127.0.0.1` 临时端口模拟开放和关闭）、未授权时不发起 TCP。
- 只跑这些新测试和 `SmartTrack.Client` 构建（0 警告 0 错误）。

## 4. 报告

简短回复即可，不用写报告文件：改了什么、测试结果、未验证项（真实相机上的表现）。
