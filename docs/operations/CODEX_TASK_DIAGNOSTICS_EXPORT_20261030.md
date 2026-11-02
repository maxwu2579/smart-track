# Codex 任务：一键导出诊断包（日志打包发给开发方）— 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。Owner 要求：上线后现场出问题时，工厂人员能**一键把日志打包**发给我们。日志本身已存在，本任务做"检查关键事件是否都记录"和"导出诊断包"。

## 0. 硬性限制

- 不要 commit / push / 打包安装包；保留所有已有未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机、不操作真实 PLC、不改数据库结构、不改判定逻辑。
- **任何密码、凭据、令牌、连接串中的密码、`.env` 内容、pgpass、数据库内容（备份、导出）都不得进入诊断包**。
- 代码风格与仓库一致（一行一条语句、花括号换行、注释密度与周边相同）。界面英文；只跑相关测试。

## 1. 现有日志（先核实，报告中列出实际路径）

- 客户端：`client-*.log`（`client/SmartTrack.ClientCore/Logging/FileLoggerProvider.cs`，滚动 10 × 5 MB），目录来自状态目录配置。
- 启动脚本：`<安装根>\logs\launcher.log`（`deploy/same-machine/SmartTrack.Common.ps1` 的 `Write-LauncherLog`）。
- 后端：`backend.log` 及 `backend.log.1…N`（`backend/app/ops/cli.py`）。
- PLC 手动测试：`<状态目录>\plc-manual-test.log`（`PlcManualTest.LogFileName`）。
- 安装：`machine-setup.log`、`pgsql-setup.log`（`backend/app/ops/machine.py`）。

## 2. 关键事件记录检查（只补缺，不改行为）

逐项核对以下事件是否已写入客户端日志（级别合适、带时间、**不含条码以外的敏感内容、不含任何密码**）；缺的补上：

- 程序启动/退出（版本号、32/64 位、状态目录、相机与 PLC 模式、启动授权 camera/plcWrite 的布尔值）；未处理异常（全局异常处理已存在则确认会落盘）。
- 生产 Start / Stop（会话号、Product/Batch 代码）；Start 被拒的原因。
- 相机：连接、断开、重连、BLOCKED 原因、输入 FAULT（类型，不含整行原文）。
- PLC：站打开结果与返回码、每次剔除写入结果（Acknowledged / Failed / Uncertain / Blocked + 返回码）、Pulse 回 0 失败、互锁锁定与恢复（Resume）。
- 后端调用失败（状态码、错误码，不含请求体）。
- 图片预览 / 配对 / Live view 的错误（只记原因，不记图片内容）。

## 3. 导出诊断包

### 3.1 客户端按钮
- Settings → **DIAGNOSTICS** 页增加 `Export diagnostics…` 按钮；后台执行，不阻塞界面；完成后显示 zip 路径和 `Open folder` 按钮。
- 默认保存到**桌面**：`SmartTrack-diagnostics-<电脑名>-<yyyyMMdd-HHmmss>.zip`；桌面不可写时退回状态目录下 `diagnostics\`。

### 3.2 程序打不开时
- 新增 `deploy/same-machine/Collect-SmartTrackDiagnostics.ps1`（及同名 `.cmd` 包装，双击可运行），产出同样格式的 zip；或作为 `Manage-SmartTrack.ps1` 的新命令 `diagnostics`，二者选其一并在报告中说明。不需要管理员权限即可运行（读不到的文件跳过并记在摘要里）。

### 3.3 包内容
- 上面第 1 节的日志：**最近 7 天**内修改过的文件；总大小上限 **50 MB**（超出时优先保留最新的，摘要中注明被省略的文件）。
- `summary.txt`（英文即可）：
  - 生成时间（本地与 UTC）、电脑名、Windows 版本、Smart Track 版本、进程位数；
  - 相机：模式、Host/Port、启动授权、Live view 地址、图片预览文件夹与模式；
  - PLC：模式、逻辑站号、剔除地址、信号方式与脉冲时间、启动授权、工程记录是否存在（时间窗数值）、互锁当前状态；
  - 后端地址与最近一次连通检查结果（不含凭据）；
  - 最近 50 条 LAST FAULT / 故障记录（如有内存中的列表）；
  - 网卡列表：名称、IPv4、子网掩码（不含 MAC 以外的个人信息；MAC 可省略）；
  - 被跳过/省略的文件及原因。
- 不包含：`.env`、pgpass、任何含 `password` / `secret` / `token` / `credential` / `apikey` 字样的配置值、数据库文件或备份、图片。

### 3.4 脱敏
- 打包前对文本内容做脱敏扫描：`password=…`、`Password=…`、`"password": "…"`、连接串中的 `:secret@`、`Authorization: …`、看起来像凭据的长随机串（站点密钥格式请按项目实际凭据格式识别）→ 替换为 `***`。
- 单元测试覆盖脱敏规则。

## 4. 测试（只跑相关的）

- 单元测试：文件筛选（7 天、50 MB、优先最新）、脱敏规则、摘要生成（不含任何秘密字段）。
- 手动：用测试状态目录生成一次诊断包，解压检查内容；用一个故意含 `password=abc` 的假日志验证被替换为 `***`。
- `SmartTrack.Client` 构建 0 警告 0 错误；PowerShell 脚本解析无错误。

## 5. 文档

- `docs/operations/` 下新增一页中文说明《现场出问题时如何发送诊断包》：按钮位置、程序打不开时双击哪个文件、zip 在哪里、发给谁；
- README 加一行指向该说明。

## 6. 报告

1. 改动文件和目的；
2. 第 2 节每类事件"已有/新增"的对照表；
3. 诊断包的实际内容清单（一次实际生成的文件列表和大小）；
4. 测试结果（通过 / 失败 / 跳过，失败附输出）；
5. 未完成或未验证的项。
