# 给 Codex 的测试与复查说明 — 2026-10-29（第二轮）

工作目录：`C:\Dev\SmartTrackV2`。请先读本文件，再读 `docs/operations/CC_SYNC_20261029.md`（上一轮同步）和
`docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md` 第 1.2、1.3 节。

## 0. 硬性限制（必须遵守）

- **不要** commit / push / 打包 / 改版本号。仓库里有大量此前就存在的未提交修改和未跟踪文件，保留原样，不要整理、不要还原。
- **不要操作真实 PLC**：这台电脑装有 MX Component（32 位），并且可能通过网线连着一台测试 FX5U（逻辑站号 1 → 192.168.3.250）。
  - 不要用 `Plc__Mode=MxComponent` + `Plc__RealDeviceWriteApproved=true` 启动客户端；
  - 不要运行 `C:\Dev\SmartTrackV2-PlcBench*` 里的工具（`--self-test` 除外，它只用模拟驱动）；
  - 测试只用模拟会话（`SimulatedMxComponentFactory`、测试里的 `ScriptedSession` 等）。
- **不要碰真实或开发数据库**：不要设置 `STV2_TEST_DATABASE_URL`，不要启动连着 `.env` 数据库的后端。依赖数据库的集成测试会自动跳过，这是预期的。
- 不要删除或改动 `%LOCALAPPDATA%\SmartTrack-PlcBench\write-unresolved.txt`、任何 `plc-reject-interlock.json`、现有安装目录。
- 发现问题：**先报告，不要大范围重构**。小的、明确的缺陷可以修，但要在报告里逐条列出改了什么。

## 1. 本轮改了什么（需要验证的范围）

### A. 界面精简（只改表现层，ClientCore 逻辑不变）
- 全部界面文字改为英文（客户端源码中不应再有中文字符）。
- `ProductionConsoleView.cs`：左栏改为顶部一行运行条（状态 · Product · LIMITS · Batch · Start 阻断原因 · LOCK BATCH · START/STOP）；
  Camera 卡片（OCR 链路、图像预览占位、最后 OCR 文本）保留在 Latest result 右侧；提示框宽度跟随中间列；
  下拉框放在固定高度容器里（`Holder`），避免被自动尺寸截断。
- `MainForm.cs`：底栏 6 项（BACKEND / CAMERA / PLC / HISTORY / LOG / LAST FAULT），联锁并入 PLC 项；
  顶栏只在使用模拟设备时显示一个黄色 `SIMULATION · …` 徽标；窗口提示（如 "The Factories could not be read"）放在顶栏右侧；
  时钟和 LAST FAULT 用本地时间（记录类时间仍为 UTC 并标注）。
- `SystemPlcView.cs`、`CameraSettingsView.cs`：一行状态 + 表单，技术细节放进 DETAILS。

### B. 剔除信号："1" / "10"、M/Y/D 地址、PLC Test 1/0/10（Owner 决定）
- `Configuration/PlcOptions.cs`：
  - `IsValidRejectDevice` 接受 `M<十进制>`、`Y<八进制>`（不允许 Y8/Y9）、`D<十进制>`；
  - 新增 `SignalPulse`、`RejectPulseMilliseconds`（20–5000）、`UsesPulse`；`RejectSignalConfirmed` 对 OnOnly 或"Pulse + 合法脉冲时间"为真；
  - 校验器消息相应更新。
- `Configuration/PlcFieldSettings.cs`：`PlcFieldSettings` 增加 `RejectSignalBehaviour`、`RejectPulseMilliseconds`；
  `plc-settings.json` 只在 Pulse 时写 `RejectPulseMilliseconds`（OnOnly 文件与旧格式完全一致）；`Apply` 一并应用。
- `Dispatch/MxComponentRejectDriver.cs`：
  - 生产 `SendRejectAsync`：Pulse 模式在 1 被确认后，等待脉冲时间，在同一会话、仍持有设备 gate 的情况下写一次 0（`ReleasePulseAsync`）；
    in-flight 记录直到 0 被确认才结束；0 未确认 → `LatchStuck`（持久联锁，提示 "may still be 1"），本次 Reject 仍返回 Acknowledged，不重试；
  - `SendManualTestAsync`：支持 `PlcTestKind.On / Off / Pulse`。
- `Dispatch/PlcManualTest.cs`：`PlcTestKind`、`PlcManualTestRequest.Kind / PulseMilliseconds / Value / Describe`；本地日志新增 `signal` 字段。
- `Presentation/PlcStatusView.cs`、`Presentation/PlcTestText.cs`：文字更新（英文）。
- `SystemPlcView.cs`：Reject signal 选择（1 / 10）+ 脉冲时间；PLC Test 三个按钮 1 / 0 / 10 + 测试地址 + 脉冲时间。

### C. 测试改动
- 新增：`PlcManualTestTests` 中 "1/0/10" 相关 6 组；`PlcFieldSettingsTests.A_10_signal_with_its_pulse_time_is_saved_loaded_and_applied_at_the_next_start`。
- 按新规则修改：`PlcRejectDriverTests`（M/Y/D 地址）、`MxComponentBindingTests`（信号行为与脉冲校验）、
  `PlcFieldSettingsTests` / `PlcManualTestTests`（无效地址样例）、`PlcPreparationResultTests`（英文文字）。

## 2. 请执行的验证

项目自带 SDK，不在 PATH 上，用 `.\.dotnet\dotnet.exe`。

```powershell
cd C:\Dev\SmartTrackV2
.\.dotnet\dotnet.exe build client\SmartTrack.Client\SmartTrack.Client.csproj -nologo
.\.dotnet\dotnet.exe build tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj -nologo

# 必跑：PLC 相关（Claude 本轮结果：176 通过，0 失败）
.\.dotnet\dotnet.exe test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj -nologo --filter "FullyQualifiedName~PlcManualTestTests|FullyQualifiedName~PlcFieldSettingsTests|FullyQualifiedName~PlcRejectDriverTests|FullyQualifiedName~MxComponentRealBindingTests|FullyQualifiedName~MxComponentTimingAndRecoveryTests|FullyQualifiedName~PlcStatusViewTests|FullyQualifiedName~PlcPreparationResultTests|FullyQualifiedName~MxComponentBindingTests|FullyQualifiedName~ServiceRegistrationTests"

# 建议：Console / 调度 / 相机相关（布局改动不影响 ClientCore，但 ProductionConsole 此前改过）
.\.dotnet\dotnet.exe test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj -nologo --filter "FullyQualifiedName~ProductionConsoleTests|FullyQualifiedName~RejectDispatcherTests|FullyQualifiedName~CameraFeedTests|FullyQualifiedName~ReplayDispatchTests|FullyQualifiedName~ScanProcessorTests|FullyQualifiedName~ConsoleOutcomeTextTests"

# 可选：整套 ClientCore 测试（未设数据库变量时集成测试自动跳过，请报告跳过数量）
.\.dotnet\dotnet.exe test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj -nologo
```

检查客户端源码中没有中文字符（只看 `client\`，排除 bin/obj）。

## 3. 请重点复查的逻辑（代码审读）

1. **"10" 的 0**：`ReleasePulseAsync` 在 gate 内执行；超时时调用方保持 gate，直到那次调用结束才释放；不会与 `Dispose` / `ResetSession` 并发释放会话。
2. **in-flight 记录**：Pulse 模式下 `BeginWrite` → 1 → 0 → `EndWrite`；0 失败走 `LatchStuck`（`Latch` 会清 in-flight）；进程在 1 与 0 之间结束 → 下次启动为联锁状态。
3. **"1" 模式**：生产路径绝不写 0（`PlcManualTestTests.Production_1_never_writes_0`）。
4. **不自动重试**：0 失败后不再写；联锁后生产 Reject 返回 Failed、不调用设备。
5. **地址正则**：`^(M(0|[1-9][0-9]{0,5})|Y(0|[1-7][0-7]{0,3})|D(0|[1-9][0-9]{0,4}))$`——确认 Y8、Y18、Y05、D01000、X0、小写原样（由界面统一转大写）都被拒绝。
6. **旧设置文件兼容**：旧 `plc-settings.json`（OnOnly、无 `RejectPulseMilliseconds`）仍能读取；OnOnly 文件若带脉冲字段 → 视为不可读。
7. **PLC Test**：确认框与实际写入使用同一个 `PlcManualTestRequest` 快照；锁住时（interlock latched）三个按钮都不可用，需先在 Console 恢复；测试期间禁用重复点击、保存和 Start。
8. **界面**：PLC 页 1/10 切换时脉冲框启用状态正确；生产运行中输入与按钮只读；Console 顶部运行条在窄窗口（例如 1280×720 逻辑像素）下不溢出、START/STOP 始终可见。

## 4. 可选：界面目视检查（只用模拟模式）

```powershell
$env:DOTNET_ENVIRONMENT = "Development"
$env:DOTNET_ROOT = "C:\Dev\SmartTrackV2\.dotnet"
$env:SmartTrack__StateDirectory = "<一个新的临时空目录>"   # 不要用 %LOCALAPPDATA%\SmartTrackV2\state 或安装目录
.\client\SmartTrack.Client\bin\Debug\net10.0-windows\SmartTrack.Client.exe
```

不需要后端；没有后端时会显示 "Backend not reachable"，属正常。查看：Console、Settings → PLC（含下方 PLC Test 区）、Settings → Camera、底栏、顶栏。
**不要**在这个模式下给 PLC 相关环境变量。

## 5. 报告格式

1. 构建结果（警告/错误数）。
2. 每组测试的通过 / 失败 / 跳过数；失败附完整输出。
3. 复查发现：按严重程度排序，每条给出 `文件:行号`、问题、实际影响、最小修复建议；推测和已证实分开写。
4. 如果改了代码：逐条列出改动和对应的验证。
5. 未验证项（真机、x86 发布、安装升级等）。

## 6. 已知未验证（不需要 Codex 处理）

- 正式客户端在真实 FX5U 上的 MX 路径、PLC Test、"10" 脉冲时序、M420 是否由 PLC 自行复位（待工程师确认）。
- x86 发布包、安装/升级、备份恢复的实际运行。
- 独立测试工具 `C:\Dev\SmartTrackV2-PlcBench-v4`（与本仓库无关，现场测试记录见其中 `FIELD_RESULTS_ZH.txt`）。
