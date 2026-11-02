# Codex 任务：扫码枪选 Product — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。现场有 Zebra 台式扫码器（USB，键盘模式）。在 Console 页扫包装条码，自动选中对应 Product。部署约定：**Product Code = 包装上的条码号**。

本文件由 Claude 按 2026-11-02 的代码复核，和 `CODEX_TASK_CAMERA_TOOLS_20261102.md` 一起取代 `CODEX_TASK_SCANNER_AND_CAMERA_TOOLS_DRAFT_20261030.md`（草稿不用改）。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest` 和 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机、不操作真实 PLC、不改后端和数据库、不改判定逻辑。
- 代码风格与仓库一致；界面英文。
- **不跑全量测试**，只跑第 6 节写明的内容。

## 1. 现场事实

- 扫 EAN-13 `9556135002651` 时**不带回车**；但现场扫码器可能被改成带回车或 Tab，两种都要支持。
- 产品留在扫码器前会**重复读取**。
- 目前全项目没有 `KeyPreview` / `ProcessCmdKey`，这是第一次做全局按键处理。

## 2. 识别（ClientCore 的纯逻辑类，时间由外部传入，便于测试）

新类放 `client/SmartTrack.ClientCore/Scanning/`，建议名 `ScannerInputReader`：

- 字符间隔 ≤ 50 ms 算同一次扫码；间隔更长时丢弃已有内容，从当前字符重新开始。
- 结束条件：回车、Tab，或 120 ms 没有新字符。
- 长度 4–64，只接受可打印字符；不符合的直接丢弃，不提示。
- 防重复：与上一次内容相同且距离上一次**读到**不足 2 秒时忽略。每次读到都刷新时间，被忽略的那次也刷新，否则产品留在扫码器前时每 2 秒会冒一次提示。
- 数值都做成常量，便于现场调整。
- **不做校验位检查**：扫码器解码时已经校验过，而且 Product Code 精确匹配本身就是校验。

## 3. 按键拦截（MainForm）

**只在这些条件全部满足时生效**：MainForm 是活动窗口（弹窗打开时不生效）、当前页是 `console`、焦点不在可编辑控件（`TextBoxBase`、`NumericUpDown`）里、Console 处于可用状态。

**必须从第一个字符开始拦截**，不能等识别出是扫码才拦。原因：操作员用 Product 下拉框选完后焦点还留在框里，`DarkCombo` 有按字母跳转，第一个数字漏进去就会把 Product 改掉。满足条件时：

- 所有可打印字符都进缓冲区，不传给任何控件。人工慢速按键被丢弃，没有副作用；Console 上下拉框的按字母跳转因此失效，这可以接受。
- 空格：缓冲区为空时照常传递（键盘按按钮），不为空时拦截。
- 回车、Tab：缓冲区不为空时必须拦截并作为结束条件。**这是安全要求**：扫码器带回车后缀时，如果焦点在 START / STOP 上，回车会触发点击。回车和 Tab 在 `ProcessDialogKey` 阶段就处理了，`KeyPreview` 拦不住，要在 MainForm 重写 `ProcessCmdKey`。
- 带 Ctrl、Alt 的组合键不处理。

## 4. 选择 Product（`ProductionConsoleView`）

做成 ClientCore 里可测试的纯判断，输入是扫到的内容、`_console.Products`、当前 Product、运行状态和锁定状态，输出一种结果：

| 情况 | 处理 |
|---|---|
| 在当前 Factory 的 Products 里按 Code **完全一致**（区分大小写、保留前导 0）找不到 | `Unknown product code: <code>`，红色 |
| 就是当前 Product | **什么都不做，不调用 `SelectProductAsync`**，也不提示（它会清掉 Limits 重新读取，重复读取时界面会闪） |
| 运行中、启动中或 Batch 已锁定 | `Product is locked: stop production and unlock to change`，不更改 |
| 其他 | 调用 `SelectProductAsync`，走法与下拉框 `ProductChosenAsync` 相同，失败用 `SayIfRefused` 显示 |

**注意：`SelectProductAsync` 只拒绝运行中和启动中，不检查 `IsBatchLocked`。** 现在是靠隐藏下拉框来防止锁定时改 Product，扫码没有这层保护，必须在这里自己判断。不要改 `SelectProductAsync` 本身。

- 提示显示在运行条的 `_contextFeedback`（用现有的 `Say`）。
- 扫码内容不进 History。日志只记结果（selected / locked / unknown），不记内容。
- 确认 PROFILES 页新建 Product 后 `_console.Products` 会更新。如果不会，在报告里说明，不要自行改动。

## 5. 不做的事

不加设置项，不加界面控件，不支持其他页面扫码。

## 6. 验证（只做这些）

- 新增 ClientCore 单元测试，控制在 10 个以内：快速输入算扫码、慢速输入不算、回车 / Tab / 超时结束、长度边界、防重复（含刷新时间）、第 4 节表格的四种情况。
- 只跑这些新测试和 `SmartTrack.Client` 构建（0 警告 0 错误）。

## 7. 报告

简短回复即可，不用写报告文件：改了什么、测试结果、未验证项（真实扫码器的速度和后缀）。
