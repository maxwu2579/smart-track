# Codex 任务（草稿，待复核后发出）：扫码枪选产品 + 相机原始数据面板 + 相机测试连接 — 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。来源：参考旧版 Smart Tracking System（2025-09）的可取之处，Owner 已同意。

> 发出前由 Claude 复核：与当时代码（图片配对、诊断包、导出模板等任务完成后）是否冲突。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机 192.168.3.100、不操作真实 PLC、不改后端和数据库、不改判定逻辑。
- 代码风格与仓库一致（一行一条语句、花括号换行、注释密度与周边相同）；界面英文；只跑相关测试。

## 1. 扫码枪选 Product（Console）

现场设备：Zebra 台式扫码器（USB，键盘模式）。实测：扫 EAN-13 `9556135002651` 时**不带回车**；产品留在扫码器前会**重复读取**。部署约定：**Product Code = 包装上的条码号**。

- 识别"扫码输入"（键盘楔形）：主窗口按键预览；连续字符间隔 ≤ 50 ms 视为一次扫码，结束条件为回车/Tab，或 120 ms 内无新字符；长度 4–64；纯可打印字符。参数放常量，便于现场调整。
- 何时接收：只在 **Console 页面可见**，且焦点**不在可编辑文本框**里（Test Bench 的输入框、Settings 里的输入框等），且窗口为前台时。识别为扫码的字符不再传给其他控件。
- 校验：纯数字且长度为 8 / 12 / 13 时按 EAN-8 / UPC-A / EAN-13 校验位校验；不通过 → `Scan not accepted: check digit wrong (…)`，不选择。其他内容按原样使用。
- 防重复：与上一次相同的扫码内容在 2 秒内忽略。
- 选择：在当前 Factory 的 Product 列表中按 **Code 完全一致**（区分大小写、保留前导 0）查找：
  - 找到且可以更换 Product（未锁定、未运行）→ 选中，效果与在下拉框里选择相同（同样读取 Limits）；
  - 找到但已锁定或运行中 → `Product is locked: stop production and unlock to change`，不更改；已是当前 Product 时不提示；
  - 找不到 → `Unknown product code: <code>`（显示在运行条消息行，红色）。
- 不记录扫码内容到 History；日志只记"scan selected product <code>"或拒绝原因。
- 单元测试：输入节奏识别（扫码 vs 人工键入）、结束条件、校验位、防重复、各种拒绝情况。

## 2. 相机原始数据面板（Settings → DIAGNOSTICS）

- 新区块 `CAMERA LINES (THIS SESSION)`：最近 200 行相机收到的原始行（内存中，不写盘、不进 History、不进诊断包），每行：本地时间、内容（控制字符显示为 `\r` `\n` `\xNN`，过长截断并标注）、解析结果（`OK` / `FAULT: <原因>`）。
- 按钮：`Copy`（复制到剪贴板）、`Clear`（只清面板）。
- FakeCamera 与 SICK TCP 都显示；面板只读，不影响扫描处理（环形缓冲，加锁时间极短）。

## 3. 相机测试连接（Settings → Camera）

- 按钮 `Test connection`：
  - 任何时候都可做 **ping**（ICMP，2 秒超时），显示 `Reachable (x ms)` / `Not reachable`；
  - 仅当本次启动**已给相机授权**（`Camera:RealDeviceConnectionApproved`）时，再做一次 **TCP 连接测试**到 Host:Port：连上后**立即断开，不读取、不发送任何数据**，显示 `TCP port open` / `TCP port closed or filtered`；未授权时显示 `TCP test needs the camera start approval`；
  - 生产运行中禁用（避免与正在使用的连接混淆）。
- 不改变任何设置，不影响 Start 的连接逻辑。

## 4. 测试

- ClientCore 单元测试覆盖第 1 节的识别和校验逻辑；第 2 节的环形缓冲；第 3 节的结果分类（用本机临时端口模拟开放/关闭，不连真实设备）。
- `SmartTrack.Client` 构建 0 警告 0 错误。
- 手动：Test Bench 发 Camera line 后在面板中可见；用键盘快速"粘贴式"输入模拟扫码可选中产品（或有扫码器时实测）。

## 5. 报告

改动文件、测试结果、未验证项（例如真实扫码器的回车/后缀设置）。
