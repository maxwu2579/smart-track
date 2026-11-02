# 诊断导出完成报告 — 2026-10-30

## 1. 改动文件和目的

| 文件（相对仓库根目录） | 目的 |
|---|---|
| `client/SmartTrack.ClientCore/Logging/DiagnosticsCollector.cs` | 固定日志白名单；最近七天、50 MiB 总预算、优先最新；后台写 ZIP，桌面失败回退，跳过不可读文件；不覆盖已有包 |
| 同目录 `DiagnosticsRedactor.cs` | 打包前脱敏，包括标记的密码、SQL PASSWORD、URL 用户信息、Authorization/Bearer、项目站点密钥（含截断片段）、长随机串、转义和多行值 |
| 同目录 `DiagnosticsSnapshot.cs` | 只允许公开设置进入摘要；运行状态、最近 50 条故障、网卡 IPv4／掩码；URL 去查询参数和片段；不序列化整个配置对象 |
| 同目录 `DiagnosticsOffline.cs` | 独立恢复入口只读取少数已知 JSON 文件的公开字段，不读取 `.env`、DPAPI、pgpass 或整个环境；离线授权保持 unknown |
| `client/SmartTrack.Client/DiagnosticsView.cs`、`MainForm.cs` | 导出按钮、后台运行、保存路径、Open folder；采集运行时设置和最近故障 |
| `client/SmartTrack.Client/Program.cs` | 启动／退出详情、进程级未处理异常；在创建应用 Host 前处理独立收集命令 |
| `client/SmartTrack.ClientCore/Production/ProductionConsole.cs`、`CameraFeed.cs` | 补 Start／Stop／拒绝原因、模拟输入故障类型及 Camera BLOCKED 记录 |
| `client/SmartTrack.ClientCore/Dispatch/MxComponentRejectDriver.cs` | 已成功的站打开和剔除写入记录显式增加成功返回码；不改通信或门控 |
| `client/SmartTrack.Client/FolderPreviewPanel.cs`、`ProductionConsoleView.cs` | 图片预览／配对错误写入既有客户端日志，不记录图片或整行相机输入 |
| `client/SmartTrack.Client/NovaLiveViewPanel.cs`、`CameraSettingsView.cs` | Live view 错误和拦截原因落盘，不记录被拦截目标地址 |
| `deploy/same-machine/Collect-SmartTrackDiagnostics.ps1`、同名 `.cmd` | 双击收集入口，默认当前账户 production 实例，支持 acceptance／命名实例 |
| `packaging/same_machine/build.py` | 将来生成安装材料时包含收集脚本和中文说明；本次没有执行打包 |
| `tests/SmartTrack.ClientCore.Tests/DiagnosticsExportTests.cs`、`DiagnosticsEventLoggingTests.cs` | 脱敏、筛选、容量、摘要、文件失败、回退、不覆盖和关键日志验证 |
| `README.md`、`docs/operations/现场出问题时如何发送诊断包.md` | 中文现场操作说明及入口链接 |

## 2. 关键事件与日志路径

| 事件 | 已有／本次补充 |
|---|---|
| 程序启动／退出 | 已有基本记录；新增版本、进程位数、状态目录、Camera／PLC 模式和两项启动授权布尔值 |
| 未处理异常 | 已有 UI ThreadException；新增 AppDomain 未处理异常与未观察后台异常记录，致命异常尝试有界排空文件日志 |
| 生产 Start／Stop、Start 拒绝 | 新增会话号、Product／Batch 代码及拒绝原因；不改变业务流程 |
| 相机连接、断开、重连 | 已有 `SickCameraTcpAdapter` 连接状态及原因；未改通信 |
| Camera BLOCKED、输入 FAULT | 已有真实相机 FaultCode；补 BLOCKED 原因和模拟输入故障类型，不记录原始行 |
| PLC 站打开 | 已有失败码／异常／超时；成功记录补 `Code=0x00000000` |
| PLC 每次剔除结果 | 已有 Dispatcher 和 MX 驱动的确认／失败／不确定／阻断记录；成功写入补返回码 |
| Pulse 回 0 失败 | 已有 `LatchStuck` 错误、失败原因及输出被阻断的记录 |
| 互锁锁定与 Resume | 已有 MX 驱动日志；不改变锁定、恢复或重发规则 |
| 后端失败 | 已有状态码、错误码、路由模板和请求关联号，不记录请求体 |
| 图片预览／配对错误 | 新增来源、读取／解码错误、缺少编号和等待超时原因；不记录图片内容 |
| Nova Live view 错误 | 新增加载失败、Runtime 不可用，以及导航／新窗口／下载／外部资源拦截原因 |

已按代码核实的实际路径规则：

- 客户端：配置了状态目录时为 `<StateDirectory>\logs\client-YYYYMMDD-NNNN.log`，默认 10 × 5 MiB 滚动；未配置状态目录时为 `%LOCALAPPDATA%\SmartTrackV2\logs\`。
- 常规 launcher 的 `StateDirectory` 为 `<InstanceRoot>\client-state`。默认 production 的 InstanceRoot 为 `%LOCALAPPDATA%\SmartTrackV2\instance`；acceptance 为 `%LOCALAPPDATA%\SmartTrackV2-Acceptance\instance`，命名实例有相应后缀。
- launcher 的实际写入位置是 **`<InstanceRoot>\logs\launcher.log`**，不是任务背景中写的安装目录。收集器同时检查安装目录的 `logs`，兼容该位置存在的旧日志。
- 后端：`<InstanceRoot>\logs\backend.log` 及 `.1…N`。
- PLC 手动测试：`<StateDirectory>\plc-manual-test.log`。
- 安装：`%PROGRAMDATA%\SmartTrackV2\logs\machine-setup.log`、`pgsql-setup.log`。

只读取指定文件名，不递归打包整个目录；链接／不可读路径跳过。诊断收集不做健康检查、相机连接、PLC 会话创建或数据库查询。

## 3. 一次实际生成并检查的诊断包

以下全部来自专用测试目录及假日志，**不是现场日志**。收集脚本实际调用编译后的独立入口生成 ZIP，随后解压检查。原假日志 `password=abc` 保持不变，ZIP 中为 `password=***`；假站点密钥也被遮盖。`.env`、站点凭据文件和图片诱饵均未进入 ZIP。

实际 ZIP：`C:\Users\25795\AppData\Local\Temp\stv2-diagnostics-20261030\fixture\desktop\SmartTrack-diagnostics-MAX-20261030-175908.zip`，**2311 bytes**。

| ZIP 内文件 | 未压缩字节 |
|---|---:|
| `logs/client/client-20261030-0000.log` | 130 |
| `logs/instance/backend.log` | 49 |
| `logs/instance/backend.log.1` | 25 |
| `logs/instance/launcher.log` | 45 |
| `logs/manual-test/plc-manual-test.log` | 29 |
| `logs/machine/machine-setup.log` | 29 |
| `logs/machine/pgsql-setup.log` | 40 |
| `summary.txt` | 1992 |

确认摘要中的离线授权为 unknown，图片模式为 ImageNumber，版本为假 manifest 的 `0.9.4-diagnostics-test`。脱敏后的后端日志仍保留 `Status=403 ErrorCode=synthetic_scan_refused`。

## 4. 验证

- 最终客户端构建：0 警告、0 错误。
- 最终相关测试：**278 通过、0 失败、0 跳过**。其中新增诊断测试 32 项；其余为现有文件日志可靠性、生产 Console、CameraFeed、PLC 准备／驱动／手动测试、图片配对／文件源和相机设置测试。PLC 测试使用模拟会话。
- UI 检查：通过实际 DiagnosticsView 的 Export 按钮验证后台导出期间禁用按钮、完成后恢复并显示 Open folder、ZIP 内容及运行时摘要，3 项通过。使用专用测试桌面目录，没有启动应用 Host、后端或真实设备。
- 恢复入口：PowerShell 脚本实际收集通过；将临时构建目录的 appsettings.json 故意改为无效 JSON 后仍可导出，随后恢复该临时文件。证明收集不依赖正常 Host 配置加载。
- PowerShell 解析：0 错误。交付配方 Python AST 检查通过，没有执行配方。
- 单元测试覆盖七天边界、50 MiB 优先最新、文件独占锁、UTF-16 日志、桌面回退、同秒重复导出、配置白名单，以及多行／转义秘密值和长随机文本。

开发过程中的失败及处理：

1. 最初 28 项新增测试中 1 项失败：`Summary_has_only_safe_settings_and_last_fifty_faults`，`Assert.DoesNotContain` 在前几行故障记录发现假值 `abc`。修正含歧义前缀的匹配规则，并保留该回归用例。
2. 一次调整使用回溯匹配后，`Station_keys_and_unlabelled_random_values_are_removed` 的长文本用例触发正则超时。改为无歧义、非回溯且有时限的扫描；导出中若脱敏超时，该文件整份省略，绝不复制原文。
3. 重复 UI 检查时临时工具报 `Sequence contains more than one element`：工具误以为输出目录永远只有一个 ZIP。软件正确保留了旧包；修正工具选取最新包后再次检查通过。

上述问题均已处理，最终没有失败测试。没有运行全量测试或数据库集成测试。

## 5. 未验证与限制

- 没有重新生成或安装 x86 安装包；没有在客户机器、真实低权限账户或真实设备环境验证。
- 没有连接相机、操作真实 PLC、查询／修改数据库，也没有修改判定逻辑、提交或推送。
- 恢复脚本需要与新版客户端一起使用；客户端二进制或必需运行库损坏时，共用的收集入口也可能无法运行。正常配置错误／凭据不可用不会阻止独立入口。
- 离线摘要只表示可读取的保存设置，无法还原当前进程的环境变量覆盖、本次授权、健康检查或内存故障列表，明确显示 unknown；不推断设备已就绪。
- 不包含自动发送功能。现场人员应把 ZIP 与发生时间／步骤交给约定的开发方／技术支持联系人。

已有未提交修改和未跟踪文件均保留；`SmartTrackV2-RealPlcTest` 和 `seed_camera_test.py` 未操作。原有图片预览、编号配对及 Nova Live view 功能保留。
