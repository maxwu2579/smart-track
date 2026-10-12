# Smart Track V2 Architecture

> 文档版本：1.1 · 编写日期：2026-10-08（Asia/Shanghai） · 修订：2026-10-09、2026-10-12<br>
> **2026-10-09 修订（MVP）**：现场确认的需求与 MVP 优先路线记录在 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md)，与本文冲突处以该文为准；被覆盖的章节在章首有同样的修订提示，其余内容及第 2–3 章 V1 审查保持 1.0 原文。本文其余各处的“本轮”仍指 2026-10-08 的规划轮次。凡未单独标注的段落，如写到“Phase 1 需要登录/Operator Session”“CSV 导出”或“M1/M2”，均为 1.0 的历史表述，不是内部 MVP 的实现契约：Phase 1 是仅使用 Fake 设备和合成数据的内部 MVP，不含登录、角色、权限与 License；这些在 Phase 2 实现，且仍是任何客户生产部署前的强制条件。Phase 1 的历史导出为 Excel `.xlsx`，原 CSV 要求为历史记录或延后事项。<br>
> **2026-10-12 修订（MVP 1.1）**：[MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 已更新为 1.1，记录负责人新确认的三项决定：Score 阈值、Expected Count 与 Barcode 格式规则按 **Product** 的版本化 Barcode Profile 配置（阈值不再固定为 30，Profile 不再按 Factory）；一个 Batch 可包含多个 Product；非空 Barcode 在同一客户的权威数据库内**全局唯一**（跨 Product、Batch、Factory），不再以 Factory + Batch 为范围；key 占用的适用条件（具备可用 Product 上下文的完整有效扫描）及 P-29 例外以该文第 5.1 节为准。本文及 2026-10-09 修订提示中凡写“当前 Factory + Batch 判重”“Batch Duplicate store”“Factory Barcode Profile”“阈值 30”或“不设全局 barcode 唯一约束”之处，均为历史表述，以该文第 4–6、8、14、17 节为准。<br>
> 状态：架构规划完成，供下一轮实施评审；不代表已实现、已测试或获准生产部署。  
> 唯一源码审查对象：`C:\Users\25795\OneDrive\Desktop\v1.0.0.2 - test`。  
> **Current V1 test-copy implementation ≠ Current production version on-site。**  
> 本轮只读源码、配置、既有文档与留存日志；只新增本文档。不运行 V1、不联系设备、不建库、不生成 migration、不创建 V2 工程、不 commit/push。

## 1. Executive Summary

> **2026-10-09 修订（MVP）**：下列摘要是 1.0 的结论。判重范围、四类扫描异常、PLC Reject 请求、History 开关、Excel 导出和交付顺序已变更，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 4–11 节；认证/权限/License 顺延到新路线的 Phase 2，仍是客户生产部署前的强制门槛。
>
> **2026-10-12 修订（MVP 1.1）**：判重范围再次变更为客户权威数据库内全局唯一；下文“不设 `UNIQUE(barcode)`”是范围未定时的结论，现仅指扫描记录与 Scan History 不加 Barcode 唯一约束，全局 Duplicate key store 必须有数据库级唯一性保证。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5 节。

推荐把 V2 重新设计为 **Scan-first、后端集中业务判断、SQL 永久留存** 的 Barcode Tracking System：

**C# / .NET 10 LTS / WinForms → HTTPS JSON API → Python / FastAPI → PostgreSQL 18**。

采用一个桌面客户端、一个模块化单体后端、一个主数据库。客户端保留 UI、设备适配器与请求编排；后端统一执行认证、权限、客户隔离、Normalization、Validation、Duplicate Policy、事务写入、历史和 CSV。不要在 C# 和 Python 各实现一份业务规则。

Phase 1 使用 `IScanSource → FakeScanSource`，与未来真实 Adapter 共用完全相同的 API 和后端处理链。真实 Port、Payload、Sender、Framing、Reconnect、ACK 都不作为 Phase 1 实现前提。Print 是未来可关闭的 Optional Module，不把 V1 Printed/No Print 延用为 V2 扫描成功状态。

保留两个概念：`scan_events` 保存扫描行为与处理结果；`barcode_records` 保存经策略认可的追踪记录。重复扫描也保留事件。**不设 `UNIQUE(barcode)`，也不偷偷改为 `UNIQUE(customer_id, barcode)` 来替业务定案。** API 重试幂等属于另一件事，可以独立使用事件标识唯一约束。

关键决策与限制：

| 决策 | 推荐结论 | 限制 / 重新评估条件 |
|---|---|---|
| 客户端 | modern .NET 10 LTS + WinForms，简单 Presenter 分离 | 现场 Windows、位数、运行时安装权限待核实；旧 SDK 兼容性不绑架 Phase 1 |
| 后端 | FastAPI 模块化单体，SQLAlchemy 2 + Psycopg 3 | 不采用微服务、队列中间件或双数据库业务写入 |
| 主数据库 | PostgreSQL 18 受支持补丁版 | 开始实施时锁定并复核补丁；不追逐预览版本 |
| 判重 | 独立 Policy + 事务内查询及并发保护 | ~~真实 scope、时间窗、批次和重复后的动作均 TBC~~ ~~**已确认（2026-10-09）**：当前 Factory + Batch~~ **2026-10-12 变更**：客户权威数据库内全局唯一（跨 Product、Batch、Factory），见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5 节 |
| 账号 | 公司建号；Role 默认权限 + 单用户 Allow/Deny | 客户用户不能获得公司级管理能力 |
| 离线 | Phase 1 在线原型；服务不可用时暂停 Fake 输入、明确未入库 | 不承诺断网/断电零丢失；若现场必须不停线，先评审持久化待上传队列 |
| 历史 | SQL 永久保存；备份、恢复验证和容量监测 | 永久不等于无限容量；无自动清空历史任务。**2026-10-09**：新增 History ON/OFF 开关，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 8 节 |

本文技术选择为工程推荐，不是已发生的 V1 事实。第 3 章 A/B/C/D 用于证据分类；第 4 章是本轮用户确认的 V2 需求，不能反向当作 V1 的实现证据。

## 2. Existing V1 Repository Review

### 2.1 目录与审查覆盖

全目录（含隐藏目录）共盘点 **135 个既有文件**，其中一个 `.sln`、一个 `.csproj`、一个既有 `.md`、8 个 `.txt`、5 个 `.csv`；另有源文件、资源、`.vs`、`bin`、`obj`。29 个 `.cs` 中，26 个是项目列出的编译项，全部存在；另外 3 个为 `obj` 中生成的 Framework 属性文件。未发现 Git 仓库、自动化测试工程或 Fake Client 脚本。`KeyenceTest` 是诊断窗体，不是自动化测试套件。

本文源码位置除另注外均相对该根目录；`Form1.cs` 等短名均位于 `Forever Living/`。重要方法已逐段阅读，Designer 检查控件与事件绑定，配置检查定义与输出副本，TXT/CSV 检查留存内容。图片及二进制只做资源/文件清点和必要版本、哈希核对，未反编译 EXE/DLL，未把 UI 图片当作现场协议证据。

| 审查对象 | 核查内容与结果 |
|---|---|
| `Forever Living.sln:6-23` | 只有 `Forever Living` 项目，Debug/Release、Any CPU/x86 配置 |
| `Forever Living/Forever Living.csproj:8-11,54-96,99-250` | WinExe，程序集 Smart Track，.NET Framework 4.7.2；x86 配置指定 C# 7.3；WinForms；Keyence DLL HintPath 指向项目外；不是可证明可重复构建的依赖配置 |
| `Program.cs:11-16`、`Splash.cs:8-26` | STA 入口 → Splash 的 500ms Timer → Form1；没有登录入口 |
| `Form1.cs:18-1112` | 主窗口集中包含监听、文件、解析、比对、UI、配置、邮件；共享静态状态 |
| `Form1.Designer.cs` | 三个数据表、状态面板、设置/诊断菜单、Reconnect；Finish 默认隐藏；控件名称不是硬件运行证据 |
| `App.config:8-59`、`Properties/Settings.settings`、`Settings.Designer.cs` | 15 个用户级设置；端口默认 0，DefaultPrintLog=True；启动代码再覆盖；EmailPassword 是普通字符串 |
| `IPSettingForm.cs`、`FilePathSettingForm.cs`、`EmailSettingForm.cs` 及 Designer | 设置保存、验证、路径及密码处理；未修改 |
| `KeyenceTest.cs` 及 Designer | 搜索/连接 ReaderAccessor、LON 诊断；未接入主 Scan 文件处理链 |
| `Classes/ScanItem.cs`、`QdotItem.cs`、`CompareItem.cs`、`Email.cs` | 简单数据容器；无 Domain/Repository 分层，时间为字符串 |
| `About.cs`、`UserManual.cs`、`EmailSendingProgressForm.cs`、对应 Designer/资源 | 版本显示、嵌入手册说明、邮件进度 UI；不是权限/审计模块 |
| `Properties/AssemblyInfo.cs:35-36` | 源码程序集与文件版本均为 1.0.0.2，不证明现场 EXE 一致 |
| `bin/Debug` 与 `bin/x86/Debug` | 两个 EXE 均显示 1.0.0.2，但哈希不同，配置结构不同；不能只靠版本字符串对应源码 |
| 8 个 TXT / 5 个 CSV | 包括 2023 旧样本、2026-09-29 Scan/Print/Status 留存，以及构建绝对路径清单；构建清单不是运行验证报告 |
| `Smart_Track_V2_项目规划与待确认事项.md` 全文 | 2026-09-28 草案，原审查路径是另一个 V1 目录；内容按当前源码重验，不整体采信 |
| 指定参考文档搜索 | 本目录未找到 `SMART_TRACK_INTERFACE_ANALYSIS.md`、`question.md` 或其他独立架构文档；不越界假定文件存在 |

### 2.2 当前源码的实际数据路径

```text
Program → Splash → Form1
                    ├─ InitDefaultSetting 覆盖 IP / Port / 部分路径
                    ├─ TCP Server / Scan → ASCII Receive chunk → Scan TXT + Clone TXT
                    ├─ TCP Server / QDot → ASCII Receive chunk → PrintFilePath + Clone TXT
                    └─ UI Timer → 重读 TXT → GetCompareData → 表格 / CSV / 邮件
```

| 编号 | 重要发现（仅限当前 test copy） | 直接证据 |
|---|---|---|
| A01 | 正常启动 Scan=9004、Print=8888，覆盖用户设置后启动两个监听线程 | `Form1.cs:48-49,74,100-109,128-159` |
| A02 | 两路是 TCP Server，绑定 IPAddress.Any；发送方身份未验证 | `StartListenToKeyencePort:167-200`、`StartListenToQDotPort:202-246` |
| A03 | 一次 AcceptSocket 后循环 Receive；无应用层完整帧累积、分隔或多消息分发，也无重新 Accept 外循环、ACK 发送 | 同上；RemoteEndPoint 仅为注释 |
| A04 | 两个线程共用同一 4096 字节 bufferReceive；没有同步保护，存在覆盖风险 | `Form1.cs:57,184-187,220-223`；风险由源码推导，未在本轮复现 |
| A05 | 接收块用 ASCII 解码，PC 加本地秒级时间戳再写文件；这些日志不是原始 wire payload | `Form1.cs:187-191,223-229` |
| A06 | QDot 空值过滤和 Scan ERROR 过滤使用互斥条件的 OR，不能有效过滤；按固定 split 下标取值；遇坏行可能提前返回部分列表 | `Form1.cs:225,452-523` |
| A07 | 匹配要求条码字符串相等、日期相等、Print−Scan 在 0–15 秒内；取首个满足项，不消耗 Print，重复 Scan 可共用同一 Print | `GetCompareData:526-596`、`WithinTime:599-618` |
| A08 | Printed/No Print 是上述匹配结果；没有物理打印成功或质量反馈判定 | `Form1.cs:579-591,312-317`；未发现主路径 Printer 命令发送/视觉结果处理 |
| A09 | `CheckPrintDuplication` 仅按数据相同给打印表行标红，不是 Scan Duplicate Validation | `Form1.cs:434-449` |
| A10 | Ping 作为连接显示；Reconnect 打开 IP 设置后重新显示 Ping 结果，不重启监听 | `Form1.cs:721-764,775-832,959-965` |
| A11 | 100ms/20s WinForms Timer 多次整文件读取和双循环比对；监听线程直接改 UI；listener.Start 与最初 UI 写入位于 try 外 | `Form1.cs:79-84,169-176,204-212,626-683,882-955` |
| A12 | PrintFilePath 可改为 UNC 共享文件；两条监听线程仍启动，QDot 接收仍追加同一配置路径；不能把该模式当作严格只读 | `Form1.cs:120-121,152,107-109,228,1095-1108` |
| A13 | CSV 写当前工作目录 Records，直接逗号拼接无字段转义，随后复制到 Clone 目录 | `compileDataToCSV:294-325`、`CloneCompareData:398-402` |
| A14 | 窗口关闭时强制补齐邮件配置，生成 CSV，邮件发送成功后删除 Scan/Print 路径；UNC 模式也受此路径逻辑影响 | `OnFormClosing:248-290` |
| A15 | Clone 路径硬编码 G 盘，目录创建/文件错误可能影响启动或接收；普通技术日志含条码和异常消息 | `Form1.cs:33,154-164,190-198,640-653,660-664` |
| A16 | IPSetting 保存 QDotPort 时误读 Scan 端口文本框；端口验证还接受 65536，Escape 保存路径绕过 ValidateInput | `IPSettingForm.cs:32-42,85-95,114-121,153-164` |
| A17 | 密码以用户设置字符串保存；源码注释有疑似凭据，本文不复述；有效性、撤销状态未知 | `EmailSettingForm.cs:32-41`、`Settings.settings:11-13`、`Form1.cs:367-368` |
| A18 | Keyence SDK 可连接和发送 LON，但只在诊断窗体；不能推导现场 Sender 或主程序 Printer 控制 | `KeyenceTest.cs:53-100`、`Form1.cs:1088-1091` |
| A19 | 当前业务源码和配置未发现 SQL 访问、登录、权限、正式审计、Camera/Print Quality 判定链 | 全部项目编译项及配置检索；System.Data 引用不等于使用 SQL |

### 2.3 测试痕迹与二进制漂移

`bin/Debug/Keyence/Scan_log.txt` 有 6 条 2026-09-29 Scan，`Q Dot Printer/Print_log.txt` 有 5 条 Print；`Temp/Status_log.txt:65-75` 有相应 scanned/printed 文本。另保留两份 `_2023_backup.txt`。这些内容能佐证历史测试/运行痕迹，但没有 Fake Client 脚本、端口抓取、结果截图或执行 manifest 来完整关联。

`Form1.cs:231-235` 有被注释掉的 Testing purpose 文件写入块。不能凭这个注释或文件日期认定“某次测试修改了哪些源码”。目录无 Git 历史、无可信原版对照，因此 **Existing test modifications 的准确 diff、谁修改、何时修改均 TBC**。本轮未清理、恢复或修补这些痕迹。

| 留存 EXE | 文件版本 | SHA-256 |
|---|---|---|
| `Forever Living/bin/Debug/Smart Track.exe` | 1.0.0.2 | `60BD175289FF689699F2BA18E2FA9EF2E7D72A3B60EB69AAC230E892E91F3819` |
| `Forever Living/bin/x86/Debug/Smart Track.exe` | 1.0.0.2 | `7E08E0EB64A1786B4198513F54061BD704A8E7C651108486B7448EA1153E28C8` |

前者配置有 KeyencePort/QDotPort；后者仍有 ServerPort/UVPrinterIPAddress。旧配置的 ServerPort 默认也是 0，不能证明 9100。没有启动任何 EXE，不能把两个二进制分别指认为某个监听端口。`obj` 的旧 v4.6.1 属性文件也不覆盖当前 csproj 的 v4.7.2 目标。

## 3. Evidence Classification

### 3.1 A — Confirmed by Source Code / Source-confirmed

第 2 章 A01–A19 为当前源码所支持的实现描述。源码可以确认控制流、默认值、保存逻辑；无法证明某条异常已真实发生、现场部署了同一源码、某个 IP 对应何种物理设备。无发送路径的结论限于已审查的主程序源码，不覆盖未知外部程序及设备固件。

### 3.2 B — Confirmed by Local Runtime Test / Runtime-confirmed

本轮没有新增运行测试。以下只列**留存日志可佐证的历史观察及证据限度**，不宣称完整 Fake Client 测试已经独立复验：

| 事项 | 可核对的留存证据 | 可认定 / 不可认定 |
|---|---|---|
| Scan / Print 条目曾出现在软件状态记录 | Debug 的 Scan/Print TXT 与 Status TXT:65-75 时间及值对应 | 可认定存在相互对应的运行记录；不能确认原始发送端、TCP 帧或具体 EXE |
| 2023 CSV 为 No Print | Debug 四份 CSV、x86 一份 CSV | 可确认文件中保存了这些结果；不能作为 2026 测试结果 |
| 2026 五组情景 | 相同码 +1秒、不同码、两次 Scan 对一次 Print、+17秒、−2秒 | 输入留存存在；没有对应 2026 比对结果导出，不能列为实测通过 |
| “旧 EXE 曾监听 9100” | 本轮用户提供的历史报告；当前目录无 PID/端口证据 | 记录为 reported observation，独立证明不足，归 C/D，不升级为 B |

按当前源码静态推演，上述五组应分别为：Printed、No Print、两条 Printed、No Print、No Print。**这是 A 类控制流推演，不是 B 类本轮运行结果。** 严格意义上，具备程序哈希、输入、执行环境、结果完整链路的 Fake Client 验证，在本次目录中未找到。

### 3.3 C — Previous Analysis / Assumption 与 Evidence Conflict

| 既有文档说法 / 旧建议 | 当前处理 |
|---|---|
| 旧规划第 1.2/2/4.1 节把 Keyence 读码器直接认作 TCP Client，并称为生产主通道 | **Evidence Conflict（证据等级）**：源码只证明 Server 接收；Sender 和生产一致性为 D |
| “打印机完成喷印 → 记录 → Printed” 的流程图 | **Evidence Conflict（语义）**：只能称“Print Record 匹配”，没有物理或质量闭环 |
| 本地 SQLite、C# Compare Engine、后期才增加服务器/登录、复刻 QDot 的阶段路线 | 旧 V2 提案，已被本轮 Scan-first、Backend-first、SQL 为正式数据源的需求取代 |
| 旧样本时间字符串被判断为测试数据、空行被解释为单独 TCP 包 | 只是 C；文本日志无法证明数据来源和 TCP 分包 |
| 旧文档说外部 DLL 路径必然导致另一电脑编译失败 | 可确认依赖不可移植风险；本轮未构建，不能断言必失败 |
| “离线继续运行”作为既定能力 | 旧草案自身标为待确认；本轮仅提出第 20 章在线原型边界，不暗中扩充离线架构 |

旧文档保留原样。冲突不触发 V1 修改，也不妨碍其余规划。

### 3.4 D — TBC / On-site Verification Required

现场最新版、实际 EXE/配置、Port、9100 是否使用、Sender、原始字节、连接生命周期、ACK、Keyence/QDot/Printer 流程全部为 D。详见第 5、32、34 章。用户已经确认的 V2 产品方向另列第 4 章，不与历史事实混用。

## 4. Confirmed V2 Requirements

> **2026-10-09 修订（MVP）**：下表是 2026-10-08 的确认基线。其中“核心流程”“判重”“存储”“Phase 1”四行已被更新：导出改为 Excel，判重范围已确认，History 可开关，Phase 1 范围重排。现行需求见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md)；未被该文覆盖的行继续有效。
>
> **2026-10-12 修订（MVP 1.1）**：“判重”一行的范围已改为客户权威数据库内全局唯一；Score 阈值与 Expected Count 改为按 Product 配置。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5、6 节。

| 需求组 | 本轮确定的基线 |
|---|---|
| 核心流程 | Scan → Validation → Duplicate Detection → SQL → History → CSV；不生成业务 Barcode |
| Print | Optional Module；Phase 1 不实现；不同 Printer/Template 以后通过独立 Adapter/Module 扩展 |
| 判重 | 必須支持；最终业务规则未确定；不能固定任何 barcode 唯一业务约束 |
| 存储 | SQL 是 Source of Truth；永久历史；CSV 只作为导出/兼容/报表/分享输出 |
| 设备维度 | 当前一 PC 一 Scanner；数据模型可容纳多 Scanner、Machine、Line、Customer |
| 账号 | 无 Customer Self Registration；公司创建发放；Super Admin 为内部人员 |
| 权限 | Role 默认权限 + Individual Override；Active/Suspended/Expiry；Hash Password、Audit、Last Login、Created By/At、Updated At |
| 边界 | C# Desktop → FastAPI → SQL；客户端无远程 SQL 凭据和直连能力 |
| 数据位置 | 生产数据 On-Premise 为主，不依赖 Public Cloud；未来可经现有 Tailscale 访问 API |
| 初期服务器 | 可以与未来 AI 共用 RTX 3090 PC；当前 AI 不实现 |
| Phase 1 | A–N：骨架、数据库、认证、权限、用户管理、Fake、处理链、存储、判重框架、历史、CSV、技术日志、审计、测试 |

永久保留明确针对业务历史，技术日志可滚动清理；审计建议长期保留。账号到期不会触发历史删除。长期用户个人资料处理另行确认，不把“永久保存条码”解释成永远保存明文密码或 Token。

## 5. TBC / On-site Dependencies

> **2026-10-09 修订（MVP）**：现场已澄清扫描数据来自 SICK Camera 的数据流（OCR/Barcode、Camera Score、Camera Count，TCP `192.168.3.100:8500`）。T05–T11 中与 Keyence 有关的假设不再是 V2 的接入前提；连接方向、分帧、空 OCR 表示等未决细节改列为 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 的 P-01 至 P-05。T01–T04、T12–T13 不变。

所有项目状态均为 **TBC / On-site Verification Required**；取证须在之后获准的现场工作中进行，本轮不执行。

| ID | 未确认事项 | 所需证据 | 阻塞阶段 |
|---|---|---|---|
| T01 | Actual latest Smart Track version | 部署清单、About 与文件版本、发布日期 | Phase 2 |
| T02 | Actual EXE 与源码/配置对应 | 完整路径、SHA-256、启动方式、PID、user.config、版本归属 | Phase 2 |
| T03 | Actual Scan Port | 运行 EXE/PID 与 listener、配置的对应记录 | Phase 2 |
| T04 | Whether 9100 is used | 同上；不能按工业惯例判断 | Phase 2 |
| T05 | Who sends TCP Scan Data | 网络拓扑、连接端点、发送程序/设备配置、负责人确认 | Phase 2 |
| T06 | Real raw Scan Payload | 授权取得的原始 bytes/hex + 编码；不是加工后的 Scan_log | Phase 2 |
| T07 | CR/LF/CRLF、Prefix/Header/Suffix、多字段 | 多条正常/失败/边界 payload 与协议说明 | Phase 2 |
| T08 | 长连接或每次扫描建连 | 连续扫描连接轨迹及空闲表现 | Phase 2 |
| T09 | Reconnect 行为 | 断连、设备重启、服务重启后的双方行为 | Phase 2 |
| T10 | ACK 行为 | 谁发、内容、时机、超时、重发、事件序列号 | Phase 2 |
| T11 | Actual Keyence configuration | 型号、固件、输出设置、SDK/直连模式与位数限制 | Phase 2 |
| T12 | Actual QDot / Print data source | TCP/共享文件/其他软件、样本语义 | 未来 Print |
| T13 | Actual Printer communication flow | 谁生成码、谁下发打印、谁报告完成/质量 | 未来 Print |

独立于设备的业务待确认：~~Duplicate scope/动作~~（**已于 2026-10-09 确认**，范围于 **2026-10-12** 改为客户数据库内全局唯一，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5、7 节）、Normalization 规则、BarcodeRecord 业务身份、峰值扫描量、联网可用性、Windows 版本、账号期限时区、是否需要无人值守、RPO/RTO、CSV 兼容格式、旧历史迁移。它们不阻塞 Fake 原型架构；其中实际判重和断网策略必须在真实生产使用前签字确认。

## 6. Recommended Technology Stack

| 部分 | 推荐 | 原因 |
|---|---|---|
| Windows Client | C#、.NET 10 LTS、WinForms；框架内 DI/Configuration/Logging，复用 HttpClient | 贴近现有 WinForms 经验；异步 HTTP 与 Cancellation；减少 UI 技术切换 |
| Backend | Python 3.13 作为实施候选基线，FastAPI、Pydantic、Uvicorn | 类型化 API、OpenAPI、与后续 Python 报表生态衔接；依赖版本在实施时统一验证锁定 |
| Database access | SQLAlchemy 2.x + Psycopg 3；每请求独立 Session/事务 | 支持 PostgreSQL，不做多 DB 通用平台；初期可使用同步 DB 用例与 FastAPI 同步 handler，避免在 async handler 直接阻塞 |
| Schema 管理 | Alembic 作为未来唯一 schema 变更路径 | 可审查、可版本化；本轮不生成或执行 migration，应用启动不自动改 schema |
| 主数据库 | PostgreSQL 18 受支持补丁版 | 事务、索引、备份恢复、跨 Windows/Linux；不引入第二个正式数据库 |
| 认证 | Argon2id 密码哈希；服务端可撤销 opaque bearer session | 简化权限/账号即时变更；不需要为 JWT 再加复杂撤销缓存 |
| 测试 | C# xUnit；Python pytest；独立 PostgreSQL 测试库 | 判重并发、索引与事务行为必须用真实 PostgreSQL 验证，SQLite 不能替代这些验收 |

截至本次检索，.NET 10 为 LTS，支持至 2028-11-14；因此不选择临近支持结束的 .NET 8/9 作为新项目基线。实际补丁及 OS 兼容性在实施前再次核验。[Microsoft .NET 支持政策](https://dotnet.microsoft.com/en-us/platform/support/policy)

PostgreSQL 18 是本次可核实的受支持主版本，官方主版本支持周期为五年；本文不固定某个易变的补丁号。[PostgreSQL 版本政策](https://www.postgresql.org/support/versioning/)

Python/FastAPI 的精确组合、安装包签名和依赖锁文件属于下一轮实施验证，不宣称本机已经安装或组合已经跑通。[FastAPI 安全组件示例](https://fastapi.tiangolo.com/tutorial/security/oauth2-jwt/)、[SQLAlchemy PostgreSQL/Psycopg 支持](https://docs.sqlalchemy.org/en/20/dialects/postgresql.html)仅作为选型依据，不直接把教程示例当成完整生产安全设计。

## 7. Client Technology Decision

| 候选 | 工业现场 / 开发现实 | 决策 |
|---|---|---|
| .NET Framework 4.7.2 + WinForms | 贴近 V1，可能兼容旧 SDK，但新系统将继续受旧依赖与 API 边界影响 | 留作 V1 维护，不作为 V2 默认 |
| modern .NET + WinForms | 现有控件与开发思路熟悉，表格/登录/设置工作量合适，容易先交付稳定业务原型 | **推荐 .NET 10 LTS** |
| modern .NET + WPF | 复杂样式、数据绑定、DPI/布局更灵活；新增 XAML/MVVM 学习和验证成本 | 暂不采用；只有明确复杂 UI 需求或团队成熟经验时再评审 |

WinForms、WPF 都是 Windows 桌面方案；选择 WPF 并不能解决旧 Windows 或不兼容 SDK 问题。[WinForms 概览](https://learn.microsoft.com/en-us/dotnet/desktop/winforms/overview/)、[WPF 概览](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview/)

客户端初期以 x64 开发环境验证，实际发布位数以现场 OS/驱动验证决定。Self-contained 发布可减少预装运行时依赖，但不能使不受支持的 Windows 自动受支持，并且需要随安全补丁重新发布。必须在真实 OS、DPI、账户权限、显示器和连续班次负载下验收。[.NET Windows 安装与支持范围](https://learn.microsoft.com/en-us/dotnet/core/install/windows)

无需移植 V1 全部 Designer。新 UI 的业务边界是 Login、Scan、History、User Management、必要设置；用 Presenter 调用 ClientCore。不要复制 V1 静态 Form1 状态和 Timer 文件轮询。旧 Keyence SDK 若仅支持 Framework/x86，Phase 2 优先评估已确认协议的 Adapter；确需独立设备进程时再做局部桥接评审，当前不创建桥接项目。

## 8. Database Decision

| 维度 | PostgreSQL | MySQL / InnoDB | SQL Server |
|---|---|---|---|
| FastAPI/Python | SQLAlchemy + Psycopg 配合直接 | SQLAlchemy + MySQL 驱动可用 | SQLAlchemy + ODBC 驱动可用，需维护驱动配置 |
| 历史 / 索引 | B-tree、复合/部分索引、事务及后续分区选择充足 | InnoDB 事务及常规复合索引足够本项目 | 成熟事务、索引及运维工具，适合已有微软 DBA 环境 |
| Windows / Linux | 两者可部署，单实例即可 | 两者可部署 | 支持 Windows/Linux，但具体功能及版本能力不同 |
| 备份 | pg_dump/restore，后续可选 base backup + WAL/PITR | 逻辑备份及 InnoDB 恢复工具 | 原生备份恢复与微软运维体系 |
| 维护复杂度 | 小团队只维护一种库与一种 schema 路径，合适 | 已有 MySQL 经验时同样合理 | 若没有既有运维优势，驱动/版本/许可评估增加工作 |
| 长期成本 | 不需要商业数据库授权才能使用核心功能 | 社区能力足够，但需区分工具版本 | 不能默认 Developer 可生产使用；免费/付费版本容量及功能须确认 |
| Future Report / AI | 普通 SQL/只读 API 即可，当前不装向量扩展 | 同样可提供结构化数据 | 同样可提供结构化数据 |

**推荐 PostgreSQL。** 这是基于本项目 Python 后端、长期历史和小团队的工程判断，不是认为另外两种数据库不能胜任。只维护 PostgreSQL Repository，不为三种数据库各写 Provider。AI 不决定当前主库，不把 GPU 或向量数据库作为条码事务的前提。

官方参考：[PostgreSQL 备份恢复](https://www.postgresql.org/docs/18/backup.html)、[MySQL InnoDB](https://dev.mysql.com/doc/refman/8.4/en/innodb-introduction.html)、[SQL Server Linux 版本与功能边界](https://learn.microsoft.com/en-us/sql/linux/sql-server-linux-editions-and-components-2025?view=sql-server-ver17)。SQL Server 的具体限制可能随版本变化，本文不以固定容量数字作为淘汰理由。

## 9. Proposed System Architecture

> **2026-10-09 修订（MVP）**：分层与单一业务写入口不变。图中的 CSV export 在 MVP 中改为 Excel 导出；认证/授权节点属于新路线的 Phase 2；另增 Camera 输入与 PLC Reject 请求两条设备边界，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 2 节。

```mermaid
flowchart LR
    Fake[FakeScanSource - Phase 1] --> Contract[IScanSource]
    Real[Real adapters - future] -.-> Contract
    Contract --> Core[ClientCore - submit and status]
    UI[WinForms UI] <--> Core
    Core <-->|HTTPS JSON| API[FastAPI - authentication and authorization]
    API --> App[Application services]
    App --> Rules[Validation and Duplicate Policy]
    App --> Repo[PostgreSQL repositories]
    Repo <--> DB[(On-premise SQL)]
    DB --> Query[Authorized history query]
    Query --> CSV[CSV export]
    App --> Audit[Business audit in SQL]
    Print[Optional Print module - future] -.-> App
    AI[Report and AI - future] -.-> Query
```

所有业务写入由后端单一入口完成。客户端无数据库网络入口、无数据库账号。未来 AI 使用单独授权的只读 API/查询身份，不给 AI 任意 SQL 写入或管理凭据。

初期 FastAPI 与 PostgreSQL 可在 RTX 3090 PC 上各自独立进程运行，开发环境按团队已有 OS 选择 Windows 或 Linux；不在本轮安装服务。GPU 对当前条码服务没有依赖。未来 AI 加入前为 DB/API 预留 CPU、RAM、磁盘 I/O 并实测竞争，必要时再拆主机。LAN/未来 Tailscale 是访问路径，不取代 API 的 TLS、账号和客户隔离。

## 10. Project Folder Structure

以下是未来结构提案，**本轮未创建任何目录或工程**：

```text
SmartTrackV2/
  SmartTrackV2.sln
  client/
    SmartTrack.Client/           # WinForms、Presenter、组合根
    SmartTrack.ClientCore/       # UI 无关的扫描契约、HTTP Client、提交编排
      Scanning/                 # IScanSource、事件 DTO、FakeScanSource
      Api/                      # 与 OpenAPI 对齐的 DTO/HTTP 访问
      Sessions/                 # 内存 Token、会话/权限 UI 状态
      Configuration/
  backend/
    app/
      main.py                   # 组合根、错误映射与 API 挂载
      api/                      # routers / 请求响应 schemas / dependencies
      application/              # auth、users、scan、history、export、audit 用例
      domain/                   # barcode 值规则、validation、duplicate policy
      infrastructure/           # SQLAlchemy models、repositories、security、logging
      config.py
    tests/                      # unit、api、integration、security
  tests/
    SmartTrack.ClientCore.Tests/
    acceptance/                 # 跨 C# / HTTP / PostgreSQL 的验收说明与未来测试
  docs/
    contracts/                  # OpenAPI 与合成场景样例
```

客户端只需要两个生产项目和一个测试项目；Fake 初期放 ClientCore 的独立命名空间。Domain 在 Python 后端，不再创建一套 C# `SmartTrack.Domain` 判重逻辑。未来多个复杂 Adapter 出现时，再把 DeviceAdapters 提取为程序集，而不是现在建立五个空 C# 层。

按用例命名文件，只有需要替换外部边界（ScanSource、Clock、DuplicatePolicy、具体数据查询）时引入接口。不要建立通用 `IRepository<T>`、Mediator 全覆盖或跨层实体映射框架。

## 11. Module Responsibilities

> **2026-10-09 修订（MVP）**：分层规则不变。下表中的 User 管理、Session Token、密码哈希属于 Phase 2；“CSV”“CSV 编码器”在 Phase 1 读作 Excel `.xlsx` 导出。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

采用轻量 Clean Architecture 的依赖规则，使用普通文件夹实现，避免把每层都拆成独立项目。

| 层 / 模块 | 职责 | 不能承担 |
|---|---|---|
| UI | 登录、扫描反馈、设备状态、History、权限可见性、用户管理表单 | SQL、最终判重、认证决策、设备协议 |
| Client Application | Start/Stop、会话、取消、有限队列、HTTP、处理结果回 UI | 把 UI 成功提示当作已入库、独立复算业务规则 |
| Device Adapters | 接收完整设备消息、转换为 ScanEnvelope、状态/错误事件 | DB、客户授权、Duplicate、History |
| Backend API | 请求格式/大小验证、认证上下文、权限、HTTP 错误映射 | 在路由中堆叠所有业务规则 |
| Backend Application | 事务编排、Scan 用例、User 管理、History、CSV、Audit | 依赖 WinForms 或真实 TCP SDK |
| Backend Domain | Normalization/Validation、Duplicate Policy 契约和决策对象 | HTTP、SQL Session、窗体、Scanner Port |
| Infrastructure | PostgreSQL、事务/锁、密码哈希、Session Token、日志输出、CSV 编码器 | 自行决定客户 scope 或业务放行规则 |

Domain 不引用 Infrastructure；Application 接收明确依赖，组合根注入实现。ORM 模型不直接返回客户端。审计记录经应用用例写入同一 SQL 事务，不通过后台 Event Bus。

## 12. Client / Backend / Database Boundary

> **2026-10-09 修订（MVP）**：下表为 1.0 的概念契约。认证、用户、角色、审计查询类接口顺延到 Phase 2；扫描响应的状态字段改按四类异常与 Reject 请求状态表达，导出为 `.xlsx`。具体 API 契约在 Phase 1 各增量评审时确定，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 4、7、10 节。

API 使用 `/api/v1` 作为契约版本（与产品 V2 命名不同）。下表为概念契约，不是本轮代码：

| Endpoint / 用例 | 主要契约 | 必须检查 |
|---|---|---|
| `POST /auth/login` | username/password → bearer token、到期、用户摘要 | 凭据、状态、账号期限；限制尝试频率 |
| `GET /auth/me`、`POST /auth/logout`、`POST /auth/change-password` | 当前有效权限；撤销会话；本人改密 | 每次读当前账号/会话；初始密码只能先改密 |
| `GET/POST /users`、`PATCH /users/{id}`、`POST /users/{id}/reset-password` | 公司账户管理；显式允许的字段 | 内部 Super Admin、租户、禁止客户端 mass assignment |
| `GET/POST/PATCH /customers` 与设备目录 | 客户/Line/Machine/Scanner 的最小管理 | 公司管理能力；设备归属不能跨客户 |
| `GET /roles`、`GET /permissions` | 固定角色模板与权限字典；用户 override 随用户用例处理 | 可见范围；Phase 1 无自助编辑系统角色模板 |
| `POST /scan-events` | source_event_id、scanner_id、raw_value、captured_at、可选合成测试标记 | scan.submit、来源登记、身份上下文、幂等、API 限额 |
| `GET /scan-events`、`GET /scan-events/{id}` | 筛选、cursor、limit，返回事件和决策 | history.read、强制 customer scope、对象级鉴权 |
| `GET /barcode-records/{id}` | 追踪记录及关联事件 | 同上，不按 barcode 字符串做全局裸查询 |
| `POST /exports/scan-events` | 相同筛选、列契约 → CSV 内容 | history.read + history.export、相同隔离和限额 |
| `GET /audit-logs` | 受限审计查询 | audit.read；不暴露其他客户或敏感值 |

普通客户请求的 Customer 来自服务器身份上下文，不能由 body 自报；Scanner 关联的 Machine/Line 由后端目录校验并快照。Super Admin 操作必须显式选择目标 Customer 并留下审计；普通客户传入他人 Customer/Scanner/Event ID 不能改变 scope。

Scan 响应至少含 `event_id, source_event_id, persisted, validation_status, duplicate_status, processing_status, barcode_record_id?, policy_version?, error_code?, correlation_id`。首次保存返回 201；同一合法请求重试返回 200 和既有结果。Duplicate/Invalid 在可识别且获授权的扫描事件中作为正常业务结果落库，不用 HTTP 异常代替留存。

不存在的跨客户对象统一返回不泄漏存在性的结果（推荐 404）。接口字段名统一 snake_case、UUID 为字符串、时间为带 UTC 偏移的 ISO 8601。Barcode 永远作为字符串保存，不转整数，保留前导零。

## 13. Authentication Architecture

> **2026-10-09 修订（MVP）**：第 13–15 章的设计保留为 Phase 2 的参考设计，不在内部 MVP（Phase 1）实现。认证、权限和客户 License 仍是任何客户生产部署前的强制条件，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 11 节。文中的“Phase 1”指 1.0 的阶段划分。

明确分开三个概念：

| 概念 | 判断内容 | 数据 / 执行位置 |
|---|---|---|
| Login / Authentication | 你是谁、凭据是否正确、会话是否有效 | users、auth_sessions；Backend |
| Permission / Authorization | 你能否在这个 Customer 对这个对象做此动作 | roles + overrides + 对象归属；每个 API |
| License / Expiry | 账号是否仍在服务期、某功能是否购买/启用 | Phase 1 的 account status / expires_at；未来独立许可策略 |

Phase 1 不构建在线授权服务器、硬件绑定、付款或独立 License 平台。`users.expires_at` 实现账号期限；Feature Flag 表示功能启用，不等于权限。客户许可若以后到期，可拦截操作但不得删除历史；历史只读、导出宽限期是否保留须业务确认。

密码采用成熟库的 Argon2id、自带随机 salt、带参数的哈希格式；参数以目标机器测量调整，不能自制加密或存可逆密码。登录错误统一响应，限速不依赖 Redis（Phase 1 单实例内限速 + 数据库失败计数/退避即可），避免无限期锁死被攻击者利用。密码不进入技术日志或审计 diff。[FastAPI 密码哈希说明](https://fastapi.tiangolo.com/tutorial/security/oauth2-jwt/)

推荐随机高熵 opaque bearer token：客户端只持有原 token，数据库保存 token 的安全摘要；每次请求查询会话并检查账号状态、期限、有效权限。无长期离线权限缓存，因而 Suspend、Password Reset、Permission Change 可在下一请求生效。TLS 上发送 Authorization Header，不把 Token 放 URL。

Phase 1 Token 只保存在客户端内存；不提供 Remember Me，关闭后重新登录；不自建 Refresh Token 流程。会话应有 idle expiry 与 absolute expiry，原型候选分别为 30 分钟 / 8 小时，均为可调整技术提案，需结合班次确认；持续扫描不能越过 absolute expiry。账号 expires_at 优先于会话期限；到期瞬间按服务器 UTC 的 `now >= expires_at` 拒绝。日期型 UI 必须说明客户时区和有效至哪一刻，不能假设所有客户都是 Asia/Shanghai。

公司首次建立 Super Admin 走未来受控的一次性本机 bootstrap，凭据由操作者输入，不硬编码默认密码；创建后关闭 bootstrap。普通 API 不能提交 `account_kind=internal` 来提权。新账号/重置密码必须首次改密：可签发仅限改密和登出的受限会话；修改完成再建立普通会话。改密/重置撤销旧会话。

```mermaid
flowchart TD
    L[Login UI] --> C[Validate credentials and rate limit]
    C --> A{Active and not expired?}
    A -->|No| X[Deny with safe response]
    A -->|Yes| M{Must change password?}
    M -->|Yes| P[Restricted password-change session]
    P --> N[Change password and revoke old sessions]
    M -->|No| R[Load role and individual overrides]
    N --> R
    R --> E[Calculate effective permissions]
    E --> T[Issue revocable bearer session]
    T --> U[Permission-aware UI]
    U --> Q[Every API request]
    Q --> V[Check session status expiry permission and customer]
    V --> Y[Execute allowed action]
```

## 14. Role & Permission Model

> **2026-10-09 修订（MVP）**：本章是 Phase 2 的参考设计，不是内部 MVP 的实现契约；文中的“Phase 1”指 1.0 的阶段划分。Phase 1 是仅使用 Fake 设备和合成数据的内部 MVP，不含登录、角色、权限与 License；这些在 Phase 2 实现，且仍是任何客户生产部署前的强制条件。表中的“CSV Export”权限列在 Phase 2 对应 Excel 导出。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

Phase 1 使用一个 User 一个主 Role，避免一开始引入多角色优先级。Role 是系统管理的默认权限集合；`user_permissions` 每个 User/Permission 最多一个 Override：Allow 或 Deny；不存在行即 Inherit。

有效权限计算：

```text
candidate = (role default grants UNION individual allows) MINUS individual denies
effective = candidate INTERSECT allowed permissions for account kind and customer scope
request allowed = authenticated AND active AND unexpired
                  AND required permission AND object belongs to authorized customer
                  AND feature enabled
```

**Explicit Deny 优先，默认拒绝。** Company-only 权限不能通过普通用户 Allow override 获得。权限判断使用稳定 code，不靠 UI 菜单名、Role 显示名或前端 checkbox。UI 隐藏/禁用入口，同时 Presenter 拒绝打开页面，后端仍必须拦截手工请求。

| Role（建议模板） | Scan | History | CSV Export | Report / Print | Settings | User Management |
|---|---|---|---|---|---|---|
| Super Admin（internal） | 选定客户后可用 | 选定客户后可用 | 可用 | 仅未来模块启用后 | 全局与客户配置 | 公司建号/重置/状态/期限/角色/override |
| Customer Admin | 默认可用 | 本客户 | 本客户 | 预留，Phase 1 关闭 | 本客户非安全设置，可按 override 收紧 | Phase 1 默认无建号/重置/授权能力 |
| Supervisor | 默认可用 | 本客户 | 默认可用 | 同上 | 默认只读 | 无 |
| Operator | 可用 | 本客户（可单独禁用） | 默认关闭 | 同上 | 无 | 无 |
| Viewer | 无 | 本客户 | 默认关闭 | Report 可预留；Print 无 | 无 | 无 |

建议权限字典：`scan.submit`、`history.read`、`history.export`、`report.read`、`print.execute`、`settings.read`、`settings.write`、`audit.read`；公司专属 `users.read/create/reset_password/change_status/change_expiry/assign_role/override_permissions`、`customers.manage`、`devices.manage`、`roles.manage`。未来 Print/Report 权限只记录语义，Phase 1 不挂载实现端点。

公司建号是已确认要求，因此不因角色叫 Customer Admin 就默认授权客户创建账号。未来若允许客户代管部分用户，需要额外批准的 delegation ceiling、限定客户、限定可授予角色/权限，并禁止修改自己、公司账号、期限/公司权限。本轮不实现该授权扩张。

User 的 `account_kind`（internal/customer）与 Role 分开约束：customer 账号必须绑定一个 customer_id，不能绑定 Super Admin Role；internal 账号客户为空，后台只通过专属流程创建。Role 模板变化和用户权限变化均需审计；撤销会话或即时重载，不能等 Token 自然失效。保护最后一个可登录内部 Super Admin，避免误操作使系统无人可管理。

## 15. User Management Workflow

> **2026-10-09 修订（MVP）**：本章是 Phase 2 的参考设计，内部 MVP（Phase 1）不实现用户管理。Phase 1 是仅使用 Fake 设备和合成数据的内部 MVP，不含登录、角色、权限与 License；这些在 Phase 2 实现，且仍是任何客户生产部署前的强制条件。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

```text
Super Admin Login
 → 选择客户上下文
 → Create Account（username、临时 password）
 → Select Customer / Role
 → 配置 Individual Allow / Deny / Inherit
 → Active 或 Suspended / Expiry
 → Server Validation
 → SQL transaction：User + Overrides + Audit
 → 公司通过受控渠道发放（本系统 Phase 1 不发邮件）
 → 用户首次登录改密
 → 普通会话可使用已授权功能
```

验证包括 username 规范化后的唯一性、角色与账号类型匹配、Customer 存在且启用、expiry 的时区/时间有效性、override 不越权、只有允许的请求字段可写、操作者仍具备授权。管理员修改表单采用版本号防止并发覆盖，冲突返回明确提示而不是最后写入者静默覆盖。

Reset Password 不回显旧密码；写新哈希并设置 must_change_password、撤销会话、记录 password reset 事实，不记录密码值。Suspend/Activate/Set Expiry 与审计同事务，所有活动请求在下一次授权检查受新状态约束。账号停用不删除该用户历史 Scan/Audit 关联。

推荐同一 username 在整个安装实例唯一以简化登录；这是账号规则，不是 Barcode Duplicate scope。客户用户初期只归属一个 Customer；跨客户协作以后才增加 membership，不把当前用户随意改到新 Customer 破坏历史归属。

## 16. Proposed Database Schema

> **2026-10-09 修订（MVP）**：16.1 的身份、客户与权限表属于 Phase 2，内部 MVP 不创建；Phase 1 的存储按 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 8.1 节的逻辑存储划分，具体 schema 在 Phase 1 评审时确定。

这是概念数据字典，不是 DDL 或 migration。主数据 ID 推荐 UUID，事件内部可用 BIGINT identity 做索引排序，但对外 event_id 为 UUID。所有业务时间用 `timestamptz` 存 UTC；Barcode/Raw 均为字符串。`PK` 主键，`FK` 外键，`UQ` 技术唯一，`IDX` 普通索引。字段可按后续契约验证微调，不冻结 TBC 业务规则。

### 16.1 身份、客户和权限

| Table Name | Purpose | Important Fields | Primary Key | Important Foreign Keys | Important Indexes / Constraints |
|---|---|---|---|---|---|
| `customers` | 客户隔离根 | code, name, status, timezone, created_by, created_at, updated_at, version | customer_id | created_by → users（内部操作者，可空仅 bootstrap） | UQ(code)；IDX(status) 按需求 |
| `users` | 账号与生命周期 | username, username_key, password_hash, account_kind, customer_id?, role_id, status, expires_at?, must_change_password, last_login_at?, failed_login_count, locked_until?, auth_version, created_by?, created_at, updated_at, version | user_id | customer_id → customers；role_id → roles；created_by → users | UQ(username_key)；IDX(customer_id,status)；UQ(customer_id,user_id) 供租户复合 FK；customer 账号 customer_id 必填 |
| `roles` | 默认角色模板 | code, name, allowed_account_kind, is_system, created_at, updated_at | role_id | 无 | UQ(code)；Super Admin 模板不可授予 customer 账号 |
| `permissions` | 权限字典 | code, module, company_only, description | permission_id | 无 | UQ(code) |
| `role_permissions` | 角色默认 grants | role_id, permission_id | (role_id,permission_id) | roles、permissions | 联合 PK；不把默认 deny 再存成行 |
| `user_permissions` | 个人 override | user_id, permission_id, effect=allow/deny, updated_by, updated_at | (user_id,permission_id) | users、permissions；updated_by → users | 联合 PK；effect CHECK；override 仍受 account_kind 限制 |
| `auth_sessions` | 可撤销 bearer 会话 | token_hash, user_id, issued_at, last_used_at, idle_expires_at, absolute_expires_at, revoked_at?, restricted_to_password_change, auth_version | session_id | user_id → users | UQ(token_hash)；IDX(user_id,revoked_at)；IDX(absolute_expires_at) |

账号哈希与 token_hash 不能从普通 User DTO 返回。Session 清理属于认证运维，不是条码历史清理。Role/权限关联表应保留，不能用逗号字符串或每个用户复制一份 Role 列表代替。初期固定 Role 模板与有界 override，暂无 Role 自定义 UI。

### 16.2 现场目录

| Table Name | Purpose | Important Fields | Primary Key | Important Foreign Keys | Important Indexes / Constraints |
|---|---|---|---|---|---|
| `lines` | 客户产线 | customer_id, code, name, active, created_at, updated_at | line_id | customer_id → customers | UQ(customer_id,code)；UQ(customer_id,line_id) |
| `machines` | 设备/工作机台 | customer_id, line_id?, code, name, active, created_at, updated_at | machine_id | customer_id → customers；(customer_id,line_id) → lines | UQ(customer_id,code)；UQ(customer_id,machine_id)；IDX(customer_id,line_id) |
| `scanners` | 注册扫描来源 | customer_id, machine_id, code, name, source_kind, active, config_version, created_at, updated_at | scanner_id | customer_id → customers；(customer_id,machine_id) → machines | UQ(customer_id,code)；UQ(customer_id,scanner_id)；IDX(customer_id,machine_id) |

Line 可空是为了“尚未登记/没有产线层级”，不是允许跨客户 Machine。当前一 PC 一 Scanner 只是初始配置，不在 schema 写死 1:1。`scanner_id` 即业务 SourceId；PC 安装 ID 可作为诊断元数据，不与 Scanner 身份混为一谈。Phase 1 source_kind 只允许 Fake，真实参数不设假默认。

客户归属不可原地更改；跨客户转移创建新目录记录。Line/Machine/Scanner 停用而非删除。事件保存当时的 machine_id、line_id、scanner_id，之后机台换线不能改写旧事件。目录关系更新需审计；新事件用当次事务中经过一致性校验的目录快照。

### 16.3 条码、扫描和审计

> **2026-10-09 修订（MVP）**：本节的状态取值（Valid/Invalid、Undetermined、PendingPolicy）、可空 `batch_reference` 以及“暂不需要独立 History 表”的结论已不适用：状态按四类异常表达，Batch 成为一等实体，Batch Duplicate store 与可选的 Scan History 逻辑分离。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 4、8 节；具体 schema 留待 Phase 1 schema 评审，本修订不定义表结构。
>
> **2026-10-12 修订（MVP 1.1）**：上述“Batch Duplicate store”现为**全局 Duplicate key store**（每个数据库内每个按该文第 5.1 节占用的 key 一条）；Factory、Product、Batch 均为一等实体，每次扫描记录其 Product 与 Profile 版本。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5、6、8 节；本修订同样不定义表结构。

| Table Name | Purpose | Important Fields | Primary Key | Important Foreign Keys | Important Indexes / Constraints |
|---|---|---|---|---|---|
| `duplicate_policy_versions` | 保存判断依据版本，不做通用规则引擎 | code, version, mode=test/unconfigured/approved, scope_kind?, parameters_json, normalization_version, created_by, created_at | policy_version_id | created_by → users | UQ(code,version)；版本不可原地改，scope 未确认可空 |
| `scan_events` | 每次扫描及结果的永久事实 | event_id, source_event_id, request_fingerprint, customer_id, scanner_id, machine_id, line_id?, actor_user_id, raw_value, normalized_value?, source_kind, captured_at, received_at, processed_at, normalization_version, validation_status, duplicate_status, processing_status, policy_version_id?, barcode_record_id?, matched_event_id?, error_code?, batch_reference?, correlation_id | event_id | customer/device 复合 FK；actor_user_id → users；policy → duplicate_policy_versions；(customer_id,barcode_record_id) → barcode_records；(customer_id,matched_event_id) → scan_events | UQ(customer_id,scanner_id,source_event_id)；UQ(customer_id,event_id)；IDX 见第 23 章；**无 barcode 业务唯一约束** |
| `barcode_records` | 经策略认可的追踪记录/归组 | barcode, customer_id, first_seen_at, last_seen_at, current_status, origin_event_id, created_policy_version_id?, production_reference?, created_at, updated_at, version | barcode_record_id | customer_id → customers；policy → duplicate_policy_versions；(customer_id,origin_event_id) → scan_events | UQ(customer_id,barcode_record_id)；UQ(origin_event_id) 仅防同一接受事件重复建档；IDX(customer_id,barcode) 非唯一 |
| `audit_logs` | 业务/管理/安全行为审计 | customer_id?, actor_user_id?, actor_kind, action, target_type, target_id?, outcome, occurred_at, correlation_id, reason_code?, change_summary_json | audit_id | customer_id → customers；actor_user_id → users；关联 Scan ID 可选 | IDX(customer_id,occurred_at DESC,audit_id DESC)；IDX(actor_user_id,occurred_at)；禁止普通应用账号 UPDATE/DELETE |

`scan_events` 与 `barcode_records` 有双向关联，但不要求循环插入：先插入未关联 record 的事件，创建 record（origin_event_id 指向该事件），再在同一事务中填事件 barcode_record_id；提交后返回结果。这个事务内关联步骤不等于后续允许修改历史条码事实。Duplicate 若指向已有 record，直接关联；Invalid/Unconfigured 无 record。

`actor_user_id` 单独 FK 是因为内部 Super Admin 可在选择的客户范围提交测试事件；后端校验 customer 用户同租户或 internal 显式上下文，不能简单用可空 customer_id 的 FK 绕过授权。事件的 scanner、machine、line、record、matched_event 必须同一 Customer；为需要的表增加 `(customer_id,id)` 候选键并使用复合 FK。FK 只能约束目录关联，不替代权限。

数据状态提案：

| 字段 | 推荐值 | 含义 |
|---|---|---|
| validation_status | Valid / Invalid | 依据明确版本规则的格式判断 |
| duplicate_status | NotEvaluated / NotDuplicate / Duplicate / Undetermined | Invalid=NotEvaluated；策略未配置=Undetermined；不伪造“未重复” |
| processing_status | Accepted / RejectedValidation / DuplicateDetected / PendingPolicy | 与物理产线放行无等价关系；Phase 1 不发设备放行命令 |
| barcode_records.current_status | Recorded（初期） | 后续状态由明确工作流扩展，不使用 Printed 表达扫描记录成功 |

DB/网络异常不是一个已入库事件的“成功状态”。事务失败则无成功承诺；不能假装错误已在同一个不可用数据库留存。批次仅保留可空外部 reference，不生成 Barcode，也不提前创建批次 ERP 子系统。具体批次 FK 及规则确认后再加。

暂不需要独立 History 表（History 查询 scan_events/records）、CSV 表、Print 表、AI 表或 License 平台表。增加 `auth_sessions` 和 `duplicate_policy_versions` 是为可撤销登录及可解释判断，不是过度抽象。配置初期由有版本的文件/受控配置及必要目录字段组成，不建万能 EAV 设置库。

## 17. Main Table Relationships

```mermaid
erDiagram
    customers o|--o{ users : scopes
    roles ||--o{ users : defaults
    roles ||--o{ role_permissions : grants
    permissions ||--o{ role_permissions : included
    users ||--o{ user_permissions : overrides
    permissions ||--o{ user_permissions : targeted
    users ||--o{ auth_sessions : signs_in
    customers ||--o{ lines : owns
    customers ||--o{ machines : owns
    lines o|--o{ machines : groups
    machines ||--o{ scanners : has
    scanners ||--o{ scan_events : captures
    customers ||--o{ scan_events : isolates
    customers ||--o{ barcode_records : owns
    barcode_records o|--o{ scan_events : groups
    duplicate_policy_versions o|--o{ scan_events : evaluates
    users o|--o{ audit_logs : acts
    customers o|--o{ audit_logs : scopes
```

图省略部分复合 FK 以保持可读。Internal User 的 customer_id 为空，是 users 客户关联的例外；业务表不可为空。一个 BarcodeRecord 可关联零到多条事件是图示宽松基数，实际新记录至少有一个 origin event，事务保证。所有历史关联采用 RESTRICT/停用策略，不 cascade 删除历史。关联代码、租户与 actor 校验同时存在；不能只画 ER 图而遗漏服务端对象鉴权。

## 18. Scanner Abstraction

> **2026-10-09 修订（MVP）**：`IScanSource` 契约保留。ScanEnvelope 需另带原始 Camera Score 与 Camera Count；Phase 1 的来源为 FakeCamera。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 3 节。

`IScanSource` 定义在 UI 无关的 C# ClientCore，不引用 Python、ORM 或 WinForms。业务语义是“产生一次扫描观察”，不承诺 Scanner 就是真实 TCP Client。

| 成员 | 约定 |
|---|---|
| `SourceId` | 对应后端登记 scanner_id；生命周期中稳定，不由条码推导 |
| `StartAsync(CancellationToken)` | 对应 Start；可取消，不阻塞 UI；重复启动不产生双订阅 |
| `StopAsync(CancellationToken)` | 对应 Stop；停止生产事件并等待关闭，允许重复调用 |
| `ScanReceived` | 发布不可变 ScanEnvelope；不在回调做 DB 或业务判断 |
| `ConnectionStatus` / `StatusChanged` | Stopped / Starting / Ready / Disconnected / Faulted；FakeReady 不显示为真实设备已连通 |
| `ErrorOccurred` | typed code、recoverable、safe message、correlation；不把异常原样抛进 UI |
| `DisposeAsync` | 释放订阅、计时器、句柄；关闭后不再回调已释放窗体 |

ScanEnvelope：`source_event_id`（新扫描生成，重试复用）、`source_id`、`raw_value`、`captured_at`、`source_kind`、`adapter_version`。未来可附协议消息 ID、raw bytes 的受控引用或可空外部 batch；不提前猜测字段。Fake 的 raw_value 是合成文本，不宣称为真实 wire 数据。

协议解码/分帧由未来 Adapter 完成，后端 Normalization 只处理提取出的业务值：不能把 CRLF 删除规则偷偷当作已知通信协议。Adapter 回调并发需要由 Client Submission Coordinator 收敛到有界队列；UI 更新在 UI 线程，后端请求异步可取消。

```mermaid
flowchart TD
    I[IScanSource contract]
    F[FakeScanSource - implement in Phase 1] --> I
    T[TcpScanSource - future] -.-> I
    K[KeyenceSdkScanSource - future] -.-> I
    S[SerialScanSource - future] -.-> I
    O[OtherScanSource - future] -.-> I
    I --> C[Same submission coordinator]
    C --> A[Same Scan API]
    A --> B[Same backend business pipeline]
```

Phase 1 不为未来适配器创建空实现或默认端口。未来 Reconnect 位于 Adapter 内，与会话、业务判重、API 重试彼此独立。

## 19. Fake Scanner Design

> **2026-10-09 修订（MVP）**：Phase 1 的 Fake 来源为 FakeCamera（另有 FakePLC），不建立任何真实连接；本章关于登录会话的前提不适用于内部 MVP，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 3、11 节。如何在配置上表达“无登录的内部测试模式”是单独的实现门槛（P-25）。

Fake 是结构化事件源，不建立 TCP listener，不模拟未经确认的真实 Payload。只能在 Development/Test 环境与标记为 Fake 的 Scanner 使用；测试数据库/Customer 与未来生产数据隔离，禁止把 Fake 当作生产采集成功。

| 能力 | 设计 | 验收结果 |
|---|---|---|
| Manual barcode input | 输入后调用 FakeScanSource 的同一个事件出口 | 走正常认证、后端和 SQL；不直接修改表格 |
| Predefined sequence | 配置合成值、间隔、时钟、seed | 可重复得到固定顺序与可比对的 Event ID 集合 |
| Duplicate simulation | 相同业务值生成不同 source_event_id，注入 test-only policy | 多条 ScanEvent，标识 Duplicate，原数据不丢 |
| Invalid simulation | 空值、受测长度边界、禁用字符等合成案例 | 获授权、可识别且满足 envelope 限额的 Invalid 事件落库 |
| Repeated scan | 每次新观察有新 ID；另有重发原 ID 模式 | 明确区分“重复条码”与“网络重试” |
| High-frequency | 可调速、burst、暂停、队列上限、取消 | UI 不冻结；accepted/pending/failed 计数可核对 |
| UI / Fault testing | Fake 状态、可恢复错误、API 超时、Stop/Start | 单源异常不杀死应用，停止后不继续发事件 |

原型样例均使用 synthetic 值。`source_event_id` 是技术事件编号，不是系统在生成业务 Barcode。用于固定 Duplicate/NotDuplicate 结果的 Test Double 必须带策略版本和 test mode 标记，不允许普通客户通过请求字段指定结果。

## 20. Barcode Processing Pipeline

> **2026-10-09 修订（MVP）**：幂等、事务边界和“commit 成功才算已保存”的规则保留。变更：空 Barcode 是 `NO_READ` 而不是 Invalid；校验为 Camera Score / Camera Count / Duplicate；RED 结果在同一事务内生成唯一一条逻辑 Reject 请求；导出为 Excel；History OFF 时不写完整历史。**Reject 请求必须先随事务成功 commit 到本地数据库，之后才允许调用 FakePLC 或真实 PLC 适配器；事务失败则不得调用。**下文流程中的登录/Session 步骤属于 Phase 2。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 4–8 节（提交屏障见第 7.4 节）。

```mermaid
flowchart TD
    S[IScanSource emits new ScanEnvelope] --> Q[Bounded client queue]
    Q --> API[Submit via authenticated API]
    API --> G{Envelope and authorization valid?}
    G -->|No| E[Safe HTTP error and audit where available]
    G -->|Yes| TB[Begin SQL transaction and acquire event guard]
    TB --> I{Same source event already committed?}
    I -->|Yes same content| R[Return stored result]
    I -->|Yes different content| C[409 identity conflict]
    I -->|No| N[Normalize and validate]
    N --> D[Acquire policy guard and evaluate if valid]
    D --> SE[Save ScanEvent including invalid or duplicate]
    SE --> BR[Create or link BarcodeRecord only when policy permits]
    BR --> AU[Write required business audit]
    AU --> CM{Commit succeeds?}
    CM -->|No| F[No success claim - retry same event ID]
    CM -->|Yes| UI[Return result and update UI]
    UI -.-> EX[Optional explicit history CSV export]
```

### 20.1 处理顺序与事务边界

1. Client Source 每次新观察分配新 source_event_id，记录 captured_at 与 source_id；传输重试沿用原 ID 和原内容。
2. Backend 验证登录、账号有效期、scan.submit、customer scope、Scanner 归属/启用状态。验证 body 大小及必需 envelope 字段，防止任意大输入耗尽资源。
3. 在事务内以 `(customer_id,scanner_id,source_event_id)` 确认幂等；已存在且 fingerprint 相同则返回既有结果；同 ID 内容不同返回 409，不覆盖旧事件。鉴权必须先于查询/返回。fingerprint 对契约定义的原始输入做稳定序列化摘要，包含来源、raw_value、captured_at 等业务输入，不包含重试次数、当前 Token、correlation_id 或服务器接收时间；网络重试不得被这些传输元数据误判为内容冲突。
4. 后端分配 received_at。默认以它作为 History 查询时间，captured_at 保留但不能盲信客户端时钟或用它绕过账号期限。
5. Normalization 使用版本化规则。当前不做无条件 Trim、大小写折叠、去前导零、删除 CRLF；原型可采用 identity normalization 与清楚标记的测试规则。业务字符集/长度/大小写最终由业务确认，API envelope 安全长度上限单独定义。
6. 合法值调用 Duplicate Policy；Invalid 保存 Validation 失败，Duplicate=NotEvaluated；未批准策略保存 PendingPolicy/Undetermined，不伪装成 Accepted。
7. 同一事务中保存事件、按判重结果创建/关联 record、写业务审计。只有 commit 成功才返回 persisted=true。判重查询与建档必须被同一个跨进程并发机制保护（第 21 章）。
8. UI 同时显示“已保存”和业务结果。DuplicateDetected 已保存不等于允许生产放行；PendingPolicy 不显示成功绿灯。CSV 从历史查询独立执行，导出失败不回滚已提交事件。

对可识别的合法 envelope，即使 raw_value 空或业务格式非法，也作为 Invalid 事件保存；对缺少 source_event_id、非法身份、跨客户来源、超出安全限额的请求，返回 API Error 并在可用时写拒绝审计，不承诺它们是合法扫描事件。这样既保留业务坏码，也避免将匿名恶意流量当永久生产数据。

### 20.2 超时、断网与容量

Phase 1 仅保证**SQL 已提交的业务历史永久保留**，不承诺尚未到达 SQL 的事件跨客户端崩溃保存。客户端为原型采用有界内存待提交队列，队列数量/等待时间可见，达到上限暂停 Fake，禁止 silent drop。API 不可达或数据库错误时停止新增模拟输入，保留当前进程内 pending 项；恢复后用相同 ID 重试。关闭前提醒待提交数量，不能显示“全部保存”。

超时可能发生在服务器 commit 之后：重试同一 event ID 查询/取得同一结果；不得给重试生成新 ID。5xx/网络错误才进行有限、带退避的重试；401/403/业务 Invalid 不盲目重试。Stop 阶段停止源，再等待有界时间处理 pending，明确显示未确认项。

真实 Scanner 可能无法暂停；届时若业务要求断网不停线/进程重启不丢，必须先设计受保护的持久化待上传队列、恢复幂等、容量耗尽和 ACK 时机。该队列只是待传输数据，不成为第二个正式业务数据库。**此需求会改变 Phase 2 接入计划，不能用 Phase 1 内存队列宣称生产可靠。**

## 21. Duplicate Detection Strategy

> **2026-10-09 修订（MVP）**：**本章的 scope TBC 已被覆盖。** 已确认策略：当前 Factory + Batch 内，每个非空 Barcode 都参与判重，包括此前因 `LOW_SCORE` 或 `COUNT_TOO_SHORT` 被拒的 Barcode；`NO_READ` 不占用 key；传输重试不算新扫描。下表四种候选范围及 `UnconfiguredPolicy` / `TestDuplicatePolicy` 仅作历史记录。范围确认后可在 Batch 范围内使用唯一性保护，但仍不设全局 barcode 唯一约束。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5 节及回归用例 `STV2-SITE-BUG-001`。
>
> **2026-10-12 修订（MVP 1.1）**：**上一条提示中的“当前 Factory + Batch”范围及“仍不设全局 barcode 唯一约束”已被取代。** 现行策略：同一客户权威数据库内，非空 Barcode 跨 Product、Batch、Factory 全局唯一；对于具备可用 Product 上下文的完整有效扫描，非空 Barcode 首次出现即占用全局 key（即使该次为 `LOW_SCORE` 或 `COUNT_TOO_SHORT`），之后同样条件下的独立扫描均为 `DUPLICATE`；完整的 Camera 结果若没有可用的 Product 上下文，绝不静默 PASS，其是否占用 key、最终状态、Reject 行为与恢复均待定（P-29）；权威表述以该文第 5.1 节为准；同一 source event ID 的重试不是新扫描；`NO_READ` 不占用 key；MVP 不自动删除 key、不复用 Barcode；唯一性由数据库以原子、并发安全的方式保证。MVP 的 key 比较规则已确认为精确字符串（保留大小写与前导零），未来是否引入归一化仍待定（P-09）；Product 的格式规则不得改变 key。Camera 断线、不完整帧或无法解析的消息是通信/输入故障，不是有效扫描事件，不占用 key，也不产生 PASS 或 `NO_READ`。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5 节与第 14.1 节。

独立 `IDuplicatePolicy`（或 `IDuplicateCheckService`）返回 Decision，而不是抛出 Duplicate Exception。概念输入：CustomerContext、NormalizedValue、业务上下文、选定策略版本、候选历史查询接口；输出：status、reason_code、matched_event_id?、matched_record_id?、policy_version_id。策略选择来自服务器受控配置，客户端不能覆盖。

| 可能策略 | 待确认内容 | 当前行为 |
|---|---|---|
| Global | Global 是安装实例、客户全部场地还是跨 Customer？跨客户是否允许比较？ | 不启用；尤其不能静默跨租户读码或泄漏匹配对象 |
| Per Customer | 同一客户跨机台、跨产线/站点如何算？ | 不定案 |
| Per Batch | 批次来自谁、换批、空批次、返工如何处理？ | 不定案，不编造 batch |
| Time Window | 窗口长度、基于 received_at 还是 captured_at、乱序/迟到、边界包含规则 | 不定案 |

Phase 1 提供两种明确模式：

- `UnconfiguredPolicy`：Valid 事件保存为 PendingPolicy + Undetermined，不建立“已接受”BarcodeRecord，不得投入生产放行。
- `TestDuplicatePolicy`：只在隔离测试客户/数据库运行，以受控 fixture/合成案例决定首次/重复及匹配记录。可验证完整 Accepted/Duplicate 流程，但不是默认 Per Customer 或 Global 产品规则，配置中显式标记 TEST_ONLY。

不把唯一索引当判重服务，不因 scope TBC 就省略并发安全设计。建议事务内使用 PostgreSQL transaction-scoped advisory lock：先锁幂等事件 key，再锁由 Policy 给出的候选比较域 key，锁后重新查已提交候选，写事件/记录/审计再 commit。所有写入口遵守相同顺序；使用稳定 key 编码/散列，不用随进程随机变化的 hash。散列碰撞只增加串行等待，判断仍比较完整业务值；不是数据库唯一规则。[PostgreSQL 并发锁机制](https://www.postgresql.org/docs/18/explicit-locking.html)

测试 Policy 的锁域由 fixture 明确；生产 scope 未确认前不设计最终 lock key。Time Window 策略不能仅锁时间桶，否则跨桶重叠会竞态；建议先按比较域 + barcode 串行再判断窗口。业务 scope 越大并发越受限，必须以实际峰值测试。不要用进程内 mutex 冒充多 worker 并发保障。

事件幂等 UQ 作为最终技术防线：相同事件并发提交仅保留一条；发生 UQ 冲突需要完整回滚/重读或正确 savepoint，不能在已失败事务上继续操作。并发两个**不同** Event ID 的相同条码，应按测试 Policy 得到一条 Accepted、一条 Duplicate，且两条事件都在库；后续真实策略验收重新定义期望。

策略版本不可原地改；历史保留判定时版本，查询不悄悄用新规则重算。未来需要重评时新增有来源的评估记录/审计，不覆盖原始事实。Global 跨 Customer 的规则若获批准，也只能在特权后端内部判断；返回客户的结果不能带别人的 Customer、Event ID 或 BarcodeRecord ID，需扩展隐私安全的引用方案。

## 22. Scan Event vs Barcode Record Design

> **2026-10-09 修订（MVP）**：判重现由独立的 Batch Duplicate store 承担。`barcode_records` 是否仍需保留，列为 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 的 P-26，在 Phase 1 schema 评审时决定。
>
> **2026-10-12 修订（MVP 1.1）**：该存储现为全局 Duplicate key store，不再按 Batch 划分。P-26 仍待 Phase 1 schema 评审。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5、8.1 节。

拆分合理，但 **BarcodeRecord 不能预先被定义为“全局一个条码一条记录”**。它是一次获认可的追踪实例/策略归组，同一 barcode 字符串可以在不同 Customer、Batch 或将来允许的场景里有多条 record。

| 场景 | ScanEvent | BarcodeRecord |
|---|---|---|
| 测试 Policy 认可首次有效观察 | 新事件，Valid/NotDuplicate/Accepted | 创建记录，origin_event 指向本事件 |
| 新 Event ID 的重复条码 | 新事件，DuplicateDetected，保存匹配依据 | 关联策略确定的同客户已有 record；不新增“第二次成功”记录 |
| Invalid | 新事件，RejectedValidation | 不创建，不强行关联 |
| 策略未配置 | 新事件，PendingPolicy/Undetermined | 不创建；待业务决定后按明确重评流程处理 |
| 同一 Event ID / 同内容重试 | 返回既有事件 | 不创建或更新第二次 |
| 不同业务实例允许重用同字符串 | 新事件，按获批策略判定 | 可以创建另一 record，无 barcode 唯一约束阻挡 |

record 的 first_seen_at 是该追踪实例首次被认可观察的服务器时间；last_seen_at 可在关联新事件时更新，是摘要字段，不覆盖事件时间。duplicate 是否更新 record 的业务状态需由 Policy 结果决定；初期不因重复而自动撤销原 Accepted。计数和完整历史从 scan_events 查询，避免多份计数不一致。

ScanEvent 提交后原始值、Customer、设备快照、时间和原始判断不可普通修改；错误纠正以后走带审计的补充机制。该设计是普通关系数据模型，不是 Event Sourcing：没有要求从事件重放重建所有账户或系统状态。

## 23. History & Permanent Retention Design

> **2026-10-09 修订（MVP）**：新增 History ON/OFF 开关：OFF 时停止写入完整、可查询的扫描历史，但继续保存当前 Batch 判重所需的最小数据、Reject 请求状态和必要的运行安全记录；切换不删除已有历史，也不清空当前 Batch。“永久保存”现指**已记录的历史不被删除**。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 8 节。本章的分页、索引与备份原则继续适用。
>
> **2026-10-12 修订（MVP 1.1）**：History OFF 时继续保存的是**全局**判重 key（不限当前 Batch），且 MVP 中不自动删除；Scan History 允许同一 Barcode 的多次观察记录。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 8 节。

History 默认查 scan_events，BarcodeRecord 详情通过 ID 关联。支持 Barcode（exact 优先）、日期范围、Customer、Machine、Line、Scanner、Validation/Processing Status、Duplicate Status 组合查询。授权 customer predicate 必须进入所有列表、详情、计数、聚合和导出查询，不允许靠 UI 过滤结果。

初期索引集：

| 索引 | 用途 |
|---|---|
| `scan_events(customer_id, received_at DESC, event_id DESC)` | 默认客户时间轴、日期过滤、稳定分页 |
| `scan_events(customer_id, normalized_value, received_at DESC, event_id DESC)` | 条码精确检索及策略候选；普通非唯一索引 |
| `scan_events(customer_id, scanner_id, received_at DESC, event_id DESC)` | 常用来源过滤 |
| `barcode_records(customer_id, barcode)` | 追踪记录检索，允许同字符串多条记录 |
| 设备目录 customer/code 与关联索引 | 快速授权、目录选择及关系校验 |

Machine/Line/Status/Duplicate 条件首先由基础索引缩小日期/客户再过滤；基于真实 EXPLAIN/负载测试再增加 `(customer_id,machine_id,received_at)`、Line 或低频状态的部分索引，避免给每个组合都建索引。查 invalid raw 值应走带时间/客户限额的明确筛选，不为所有 raw 大字段建全文索引。

推荐 cursor/keyset 分页，排序固定为 received_at + event_id；默认 100、上限 500 为可调整原型参数，禁止一次把全部历史加载 WinForms。Cursor 必须验证/签名并绑定客户与筛选，不接受任意 SQL/order_by。日期使用 `[start,end)`，明确 UI 客户时区转 UTC；跨午夜不再依赖日期字符串相等。无日期条件也允许查询历史，但仍分页且限执行资源。

滚动列表在并发新写入下不承诺数据库快照；客户端可刷新看到新到达记录。需要一致导出时使用第 24 章短期只读快照，不把最大 event_id 当成天然提交顺序。保存 received_at/captured_at 双时间，客户端时间偏差单独呈现。

永久保存策略：

- 不提供清空扫描记录/发邮件后删除的操作，不为客户/用户停用配置 cascade delete。
- 先用单库普通表。按“每天事件数 × 平均每事件（含索引/审计）字节 × 年数”估算磁盘，额外计入备份、WAL 和维护空间；未知峰值不编造容量承诺。
- 原型设置容量/备份失败告警与测试；生产备份周期按最终 RPO/RTO 定案。建议评审每日逻辑备份起点、独立介质副本及恢复演练；若不能容忍一天丢失，增加 base backup + WAL/PITR，而不是把每日导出称作零丢失备份。
- 数据增长证明有必要时再按时间分区/归档到受控 On-Premise 存储。归档仍需索引目录、校验、查询或受控恢复路径，不能简单删除在线数据而声称历史永久可查。
- 永久保存需要明确磁盘和恢复责任人；不引入 distributed DB、sharding、Kafka。

上述备份方式依据 [PostgreSQL Backup and Restore](https://www.postgresql.org/docs/18/backup.html)。本轮没有备份或恢复操作；未来数据库跨主版本升级同样需要迁移及恢复验证。

## 24. CSV Export Design

> **2026-10-09 修订（MVP）**：MVP 的导出格式改为 Excel（`.xlsx`），带红/橙/常规配色与文字状态，CSV 不在 MVP 范围。本章的原则（后端生成、同一授权查询、一致快照、行数上限不静默截断、公式注入防护、不改动来源数据）全部沿用。列契约与筛选见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 10 节。

CSV 属于 **Backend Application 的 Export 用例**；Infrastructure 提供格式编码/流式写出。客户端仅发出获授权的筛选与保存文件请求。路径是 `SQL → authorized History Query → CSV encoder → Client download`，不经过 Scanner→CSV→Database。

默认导出字段建议：EventId、Barcode/NormalizedValue、RawValue（需明确授权与导出目的）、CapturedAtUtc、ReceivedAtUtc、Customer、Machine、Line、Scanner、ValidationStatus、DuplicateStatus、ProcessingStatus、PolicyVersion、ErrorCode。字段契约需版本化，不把 Print 列或 Printed 状态作为默认字段。

CSV 使用成熟 writer 正确处理逗号、引号、CR/LF，UTF-8（面向 Excel 可带 BOM），时间明确 UTC 或带偏移。条码保持文本语义；Excel 自动转数字/科学计数法是兼容风险，导出说明应指导按文本导入，不能使用 `="barcode"` 公式包装来“修复”显示。

默认共享导出应防公式注入：对可能被表格软件解释为公式的起始字符（含前导空白/控制字符后出现的 =、+、-、@ 等）使用经测试的文本防护策略；单纯 CSV 引号不构成防护。防护后的 CSV 值可能增加文本前缀，必须说明 SQL 原值未变，且该格式不是无损 round-trip 协议；兼容性原样导出若将来确需提供，应独立权限和契约评审，不自动开放。

History 与 Export 复用同一授权 Query Specification。导出在一个短期只读一致快照中读取，并限制范围、行数、时间；初期建议最多 100,000 行作为可调整原型限额，超过时要求缩小筛选，不悄悄截断。避免一个多年流式下载长期占用数据库快照。大型异步报表任务不是 Phase 1。

技术实现允许受控临时文件或有界流，不能接收客户端指定的服务器路径；下载失败/取消要清理临时资源。审计区分 ExportRequested、ExportGenerated/Failed，不把服务器生成成功声称为用户已经成功保存文件。导出绝不删除来源记录，失败不影响已入库扫描。

## 25. Logging Design

Technical Log 用来排查连接、API、设备、数据库和客户端故障，不是 Barcode History。Client 通过统一 Logging 接口写受控本地滚动文件；Backend 通过统一结构化日志输出到受控目录/进程日志。不要再到处手写 File.AppendAllText，更不能以 log 文本作为线程通信或正式数据源。

推荐字段：timestamp_utc、level、component、event_code、correlation_id、source_id、event_id（如有）、latency_ms、retry_count、safe_exception_type。默认不要记录 raw barcode、请求 body、Authorization、password、token、connection string、未清洗的异常消息。数据库错误、HTTP client 异常、反向代理/ASGI access log 也必须覆盖脱敏，不能只改应用日志 formatter。

History 查询可能包含条码筛选；默认 access log 只保留路由模板与响应状态，不保留 query string。生产日志不输出 SQL bind 参数。日志文本过滤 CR/LF，避免 Log Injection。必要诊断数据需明确期限和授权，不能成为默认完整 payload 复制通道。

开发 Debug 与运行 Info 分离；按大小/天滚动，磁盘上限及保留期可配置。技术日志可以清理，永久业务历史仍保存在 SQL。UI 仅显示有界最近消息列表，详细错误通过 correlation_id 联系到受控日志。日志写失败不得递归记录并使 UI 崩溃；提示一次明确的日志故障。

## 26. Audit Design

> **2026-10-09 修订（MVP）**：内部 MVP 没有登录，记录无法具名到个人，归属于安装实例；具名归因随 Phase 2 的认证引入，是客户生产部署前的强制条件。表中的 Login/User/Permission 类事件属于 Phase 2；Export 事件在 Phase 1 指 Excel 导出。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 8.4 节。

Audit Log 表示“谁在何时、对哪个客户/对象、进行了什么操作、结果如何”。不能用自由文本技术日志代替，也不把每次普通读取都复制一份全量条码。

| 动作 | 记录内容 | 事务/失败语义 |
|---|---|---|
| UserCreated / PasswordReset | actor、target user、customer、时间、结果 | 与用户变更同事务；不记录密码/哈希 |
| UserActivated / UserSuspended / ExpiryChanged | 旧/新非敏感状态、理由、操作者 | 与状态更新、会话撤销同事务 |
| RoleAssigned / PermissionChanged | 角色/权限 code、旧/新 effect | 同事务；不允许无审计授权成功 |
| Customer/Device/SettingsModified | 修改键、允许公开的前后值、版本 | Secret 只写“已更换”，不写值 |
| DuplicateDetected | Event ID、策略版本、reason、同客户匹配引用 | 与 ScanEvent 同事务；重试不能增加第二条同动作审计 |
| LoginSuccess / LoginDenied / Logout | user ID（若可识别）、结果、原因 code、来源摘要 | 拒绝事件独立安全审计；DB 不可用时不能声称已持久化 |
| ExportRequested / Generated / Failed | scope、允许记录的筛选摘要、数量、结果 | 不存完整 CSV；记录生成与下载的不同阶段 |

应用正常写身份对 audit_logs 仅允许 INSERT/必要 SELECT，禁止 UPDATE/DELETE；维护身份另行保管。此设计降低误修改风险，**不等于能抵抗具有数据库管理员权限的篡改**。需要更高取证等级时另评审签名或不可变备份，不在 Phase 1 引入链式账本。

审计查询本身具备权限和 customer scope；公司全局审计只能内部读取。业务写入需要审计时，审计 insert 失败使业务事务回滚，UI 不报告成功。DB 故障期间只能提供脱敏技术故障记录，恢复前不能声称审计完整；相关异常必须暴露为可操作状态。

## 27. Configuration Strategy

> **2026-10-09 修订（MVP）**：下表的“Phase 1 决策”是 1.0 的划分。认证相关配置属于 Phase 2；“CSV 上限”在 Phase 1 读作 Excel 导出行数上限。M0 仅接受 `SMARTTRACK_SCAN_AUTH_MODE=operator_session`，而内部 MVP 没有登录：这一点列为 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 的 P-25，须在第一次端到端扫描提交前单独决定，不在本次文档修订中改动配置。

| 配置域 | 位置与所有者 | Phase 1 决策 |
|---|---|---|
| Environment | Client/Backend 明确 Development、Test、Production | 默认开发配置不能自动落到生产 |
| API URL / Timeout | Client 非敏感配置，部署者设定 | 示例 URL 使用无效示例域名；不 hard-code 生产 IP |
| Scanner Mode | Client + Backend scanner registry 双重验证 | 只允许 Fake；production mode 不接收 test-only 数据/策略 |
| Scanner Config | 来源 ID、Fake 序列、速率、取消/队列设置 | 无真实 Port/Payload/Protocol 默认值 |
| DB Config | Backend 专属 secret/config | Client 配置无 connection string |
| Logging | Client/Backend 各自目录、level、大小与期限 | 非云同步默认目录；路径须有最小写权限 |
| Feature Flags | Backend 管理的功能可用性，UI 读取 | Print=false、AI=false、Report=false；Flag 不能授予权限 |
| Duplicate / Normalization | Backend 受控版本配置 | test-only 或 Unconfigured；未获批不启用 production accept |
| Session / limits | Backend 策略配置 | Token 期限、请求限额、导出限额版本化与测试 |

加载顺序建议：非敏感默认值 → 环境值 → 受控本地值 → 环境变量；敏感键从 OS 保护的 secret 文件/服务账户安全存储单独加载。环境变量也不是加密容器，不能输出全量环境。启动只读取和验证，不用默认值覆盖用户/现场设置。未知键/无效值给明确错误，不静默回退到某个生产 IP/Port。

数据库凭据、密码、Token、未来厂商 secret 禁止写源代码/普通 appsettings/截图/异常响应。Client Token Phase 1 在内存；将来确需保存时使用 Windows Credential Manager/DPAPI，不能把用户密码缓存到 user.config。Backend secret 由服务账户最小权限读取，备份也需保护。

候选技术限额（仅原型参数）：单请求 64 KiB、raw_value 最多 8 KiB UTF-8、Client pending 队列 1,000 条、History page 上限 500、CSV 上限 100,000 行。它们用于内存/安全边界，不代表真实 Barcode 长度规则。实施时统一配置并用边界测试；现场 payload 更大时经评审调整，不能截断后假装完整保存。

数据库主配置、客户归属和权限由后端决定。Client source_id 可配置但必须匹配已授权客户的注册来源；客户端声明 source_kind=real 不能将 Fake 数据升级为生产证据。未来配置的 secret 修改审计只记录键和版本，不记录值。

## 28. Error Handling Strategy

> **2026-10-09 修订（MVP）**：“Phase 1 没有停线/放行协议”已更新：RED 结果由 Windows 生成一条逻辑 Reject 请求（M420），Phase 1 仅对 FakePLC。驱动调用成功不代表机械剔除完成；不确定或过期的请求不自动重发；软件仍不承诺自动停线。TCP 断开、缺帧、解析失败属于设备/输入故障，不是 `NO_READ`。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 3、7 节。

| 类别 | 后端/客户端行为 | 留存与恢复 |
|---|---|---|
| Barcode Validation Error | 有效 envelope 返回已保存的 Invalid 业务结果 | ScanEvent 保存原值与 error_code；下条继续 |
| Duplicate | 正常保存后返回 DuplicateDetected | 不丢扫描行为；不得因 HTTP retry 又生成一条 |
| Policy 未配置 | 返回已保存的 PendingPolicy/Undetermined | 禁止当作“未重复且通过” |
| Scanner Error | Source 标记 Faulted/Disconnected，抛 typed Error Event 给 Coordinator | UI 保持运行；Phase 2 Adapter 可独立重连，Phase 1 只 Fake 故障模拟 |
| API 超时/不可达 | 状态为未确认或等待重试，暂停 Fake 输入 | 相同事件 ID、有限退避、队列上限；不得重复点亮成功 |
| Database Error | 回滚，返回安全 503 或对应 5xx + correlation_id | 没有 SQL 持久化保证；恢复后同 ID 重试 |
| Permission Error | 已认证但不具能力为 403；跨客户对象推荐 404 | 禁止只隐藏 UI；拒绝动作在可用时审计 |
| Expired / Suspended | 登录不发普通 Token；已有会话的后续请求拒绝 | Client 停止自动提交/源，提示重新登录或联系管理员；历史不删除 |
| Invalid API Envelope | 400/422；超安全大小 413 | 不承诺是 ScanEvent；安全审计不存恶意大 body |
| Idempotency conflict | 同事件 ID 不同请求 fingerprint 返回 409 | 不覆盖旧值；显示身份冲突等待排查 |
| CSV Error | 显示导出失败，可缩小范围或重试 | 不改变扫描事务或清空历史 |

全局异常边界产生稳定 error_code 和 correlation_id；用户提示不包含堆栈、SQL、路径/凭据。Backend 捕获后必须显式回滚；Client 异步任务有统一错误观察，禁止 fire-and-forget 异常逃逸。UI 线程安全更新，Stop/Dispose 取消订阅，错误设备不拖垮其他模块。

区分“软件故障保护”和“物理产线安全控制”：Phase 1 没有停线/放行协议，不承诺发生错误会自动停止传送带。真实现场的安全响应须在 Phase 2 与设备负责人确定。

## 29. Security Considerations

> **2026-10-09 修订（MVP）**：本章的认证、授权与租户隔离要求在 Phase 2 实现，仍是客户生产部署前的强制条件，不因顺延而放宽。Phase 1 是仅限内部、仅 Fake 设备、不接触真实设备与生产数据的 MVP，不得用于客户生产。“CSV 导出”相关条目在 Phase 1 适用于 Excel 导出。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

1. **Authentication 与 Authorization 双边界**：每次 API 检查 session、status、expiry、权限和资源 Customer；权限变更后下一请求生效。UI 只提供体验提示，不作为安全边界。
2. **租户隔离**：所有业务 repository 方法必须显式带 TenantContext；禁止默认“无 customer 参数查全部”。内部跨客户能力采用显式管理入口。复合 FK 防数据关联串租户；API 测试防列表、详情、统计、导出及 ID 枚举泄漏。Phase 1 不叠加未经测试的 RLS；以后如加 RLS，需验证连接池上下文归零，不能认为 RLS 自动正确。
3. **网络与凭据**：仅 API 面向客户网络；DB 绑定受控接口，只有 backend/维护身份访问，不直接暴露给 Client。LAN/Tailscale 仍需认证/TLS；本轮不配置防火墙、证书或 Tailscale ACL。
4. **最小权限**：应用 DB 身份不是 owner/superuser，不执行 schema 变更；migration 与备份维护身份分离。客户无法给自己或别人设 internal/Super Admin，Cannot Set Expiry/Override 越过公司控制。
5. **输入安全**：长度、格式、类型、UUID、设备归属、分页/排序白名单；ORM 参数化查询；不拼接条码 SQL，不执行上传脚本/动态规则表达式。限制登录、写入和导出请求频率。
6. **敏感信息控制**：密码 hash，Token 摘要，备份访问控制，日志脱敏。扫码 raw 与客户信息留在受控 SQL，不发送到云端 LLM/遥测。
7. **审计与可恢复性**：账户与权限变更有责任人；数据库/备份凭据不同；Restore Drill 才能证明备份可用，CSV 导出不是完整恢复方案。
8. **既有问题**：源码有疑似凭据残留，后续由公司负责人确认与撤销；本轮只报告位置，不验证凭据、不发邮件、不修改 V1。也不沿用硬编码云同步备份路径。

Phase 1 使用内部受控管理账号；生产远程管理前评估 Super Admin MFA、受管终端、会话策略。这是上线前安全评审项，不在本轮假装已经实现，也不扩展为当前独立身份平台项目。

## 30. Test Strategy

> **2026-10-09 修订（MVP）**：MVP 必须新增的验收用例（含现场回归 `STV2-SITE-BUG-001` 及其变体）见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 14 节。A–D 类认证/权限测试随对应功能顺延到 Phase 2。“J CSV”在 Phase 1 改为针对 Excel `.xlsx` 导出的同类测试；“M Integration”及 30.1 中以 Login 开头、以 CSV 结尾的链路是 1.0 的历史表述，Phase 1 的链路为 FakeCamera → 校验/判重 → 本地数据库 → Reject 请求（FakePLC）→ History → Excel，不含登录。

所有下列测试均为**未来实施验收计划**；本轮未构建、运行或新建测试。测试从第一个模块开始写，不排到最后集中补。只用合成条码/假账号/隔离测试数据库，不用现场凭据或真实 Scanner。

| 类别 | 主要测试 | 成功标准 / 失败信号 |
|---|---|---|
| A Authentication | 正确/错误密码、hash 验证、Token 随机性/摘要、登出、首次改密、限速 | 密码不落明文；受限会话只能改密；撤销后请求失败 |
| B Role/Permission | Role grants、Allow、Deny、默认拒绝、company-only、UI 页面与 API 双拒绝 | Deny 胜出；customer 即使伪造 Role/override 也不能成为 Super Admin |
| C Account Status | Suspended 登录、已有会话被停用、重新激活 | Suspended 不发有效会话；下一请求拒绝，重激活不复活已撤销 Token |
| D Expiry | 临界前/刚好到期/到期后，时区换算、服务器/客户端时钟差 | 服务端 now>=expires_at 拒绝；Token 期限不能绕过账号期限 |
| E Fake Scanner | manual/sequence/burst、Start 两次、Stop/Dispose、Error Event、队列满 | 无双订阅/泄漏、UI 不冻结；产生数量与 pending/committed/明确失败可对账 |
| F Validation | 空值、前导零、大小写、Unicode、空白、边界长度、API 超限与业务 Invalid 区分 | 原值保留；测试规则带版本；坏码事件不阻断下一条 |
| G Duplicate | TestDouble 首次/重复、两 Scanner 并发、多进程并发、策略未配置 | 受测试策略约束的一次首次接受 + 其余 Duplicate；全部新观察留事件；Undetermined 不绿灯 |
| H Database | FK/跨租户引用、事务原子性、audit 失败、record 失败、连接失败、真实 PG UQ/锁 | 无半条业务状态；失败无成功回包；同事件并发只一条 |
| I History | 所有筛选、空结果、老年份、跨午夜、分页同时间戳、并发写入 | 无跨客户记录；稳定排序不因相同时间漏条；重启后老数据可查 |
| J CSV | 逗号/引号/换行/中文/前导零/公式注入、权限、行数上限、取消、一致快照 | 列数正确；危险内容无公式执行；不静默截断；文件失败不删数据 |
| K Audit | 用户创建/改密/权限/停用/期限/配置/Duplicate/Export | actor/customer/版本/结果完整；无 secret；成功业务与审计同事务 |
| L API | schema、枚举、非法来源、IDOR、mass assignment、413、409、错误响应 | 后端独立拒绝越权；错误无 raw/SQL/secret，契约与 C# 一致 |
| M Integration | Login → Fake → Validation → Duplicate → SQL → History → CSV | 全链合成事件可逐 ID 对账；无 TCP/真实端口依赖 |
| N Logging / reliability | 收集 Client、API、ASGI access、DB 错误日志；慢响应、断网、commit 后断响应 | 日志无 Token/password/raw/query；重试不重复建档；未入库状态可见 |

### 30.1 必须通过的端到端案例

- 公司创建 Customer A 的 Operator，设置 Role + Deny(history.export) → 首次改密 → 可扫描 → UI 与手工 API 均不可导出。
- Customer Admin 试图 Create Super Admin、变更 account_kind、修改自己权限或越过本客户 → 全部拒绝；直接 body 注入保留字段也失败。
- 先登录，再 Suspend / Expire / Remove scan.submit → 后续 Scan 不被接受；不只测试登录入口。
- 两个不同 source_event_id 的相同合成条码，在明确 Test Policy 下得到 2 条 ScanEvent、1 条 BarcodeRecord、1 条 Duplicate 审计。
- 同一 event ID 同内容并发/超时重发 → 只有 1 条事件；同 ID 改条码 → 409；状态持久化结果不被覆盖。
- 数据写入成功但 HTTP 响应丢失 → Client 显示未确认，重试后取得原结果，不把业务重复等同网络重发。
- 注入事务中 record/audit 保存失败 → Event/Record/Audit 全部回滚；UI 不显示保存成功。
- Customer B 利用 A 的 Scanner/Event/Record ID、Cursor 或 Export filters → 不能访问或推断 A 的条码内容。
- FakeScanSource 换成第二个仅在测试中的 IScanSource Test Double → 后端 Domain 文件和用例测试不变；真实 Adapter 仍留 Phase 2。
- 在 SQL 中植入老年份合成历史，服务/客户端重启后按条件搜索与导出 → 可访问且不受账号生命周期删除影响。

### 30.2 性能假设与验证

没有现场吞吐证据，不能承诺性能数字。原型先以 **单来源 10 scans/s、短时 100 scans/s burst** 做合成基准（只是测试负载，不是现场需求），记录硬件、DB 大小、P50/P95 延迟、pending 峰值、错误和内存。通过要求：无静默丢事件、UI 可操作、停止后所有已提交请求可对账；建议原型 LAN P95 保存反馈目标 <1s，超标需测量瓶颈而不是盲目加缓存/消息队列。

真实上线验收以现场峰值至少相应裕度重新定义；History/CSV 与 Scan 同时运行，验证查询不会长时间阻塞写入。现有 V1 程序本轮未做性能测试，源码上的 O(Scan×Print) 风险不是性能测量值。

## 31. Phase 1 Implementation Order

> **2026-10-09 修订（MVP）**：**本章顺序已被取代。** 现行路线为 Phase 0（M0，已完成）→ Phase 1 Internal MVP Core → Phase 2 Production Readiness → Phase 3 AI and Mobile；原 Step 4–6（认证、权限、用户管理）移到 Phase 2。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 11–12 节。原 Step 11 的 CSV Export 在 Phase 1 改为 Excel `.xlsx` 导出，Step 13 的“Login→…→CSV”演示链路不再适用。本章其余内容（含“Duplicate 最终业务规则可仍 TBC”的完成定义）保留作历史记录，不是 Phase 1 的实施顺序。

**这是下一轮获得实施任务后的顺序，本轮到文档停止。** 所有步骤只接入 Fake，任何真实设备/端口工作不得借用“集成测试”名义提前执行。

| Step | 工作 | 可评审输出 / 完成门槛 |
|---|---|---|
| 1 | 评审本架构、确认 prototype-only 假设；创建最小 Client/Backend 骨架 | 明确 OS 候选、独立测试 DB；未批准的业务规则标 TBC |
| 2 | API 契约、统一错误、配置校验、correlation、基础日志与测试框架 | Client/Backend 合成契约一致；最早加入敏感日志负测 |
| 3 | PostgreSQL 概念 schema 细化、未来 Alembic 基线、租户 FK、基础 repositories | 隔离 DB 建立与事务测试；正式实施阶段才生成 migration |
| 4 | 认证、受控初始内部管理员、Session、改密/撤销 | Hash、Suspended/Expiry、restricted session 测试通过 |
| 5 | Role/Permission 与客户隔离 | 后端拒绝 + UI 拒绝 + 跨客户攻击用例通过 |
| 6 | User Management、Customer/设备最小目录、Audit 原子写 | 公司建号、重置/停用/期限/override 全链与审计可核对 |
| 7 | IScanSource + Fake + Client Coordinator | 手动/序列/重复/非法/burst/停止可演示，无 TCP |
| 8 | 后端 Normalize/Validate/Policy 契约、幂等与事务 Scan 用例 | Test Policy 与 Unconfigured 分离；并发事件保留、commit 后才成功 |
| 9 | BarcodeRecord 关联及 Duplicate 测试加固 | 同事件重试 vs 新重复事件明确；无固定 barcode 唯一业务规则 |
| 10 | History、稳定分页、所有过滤、索引测量 | 旧数据、跨客户、时间边界测试通过 |
| 11 | CSV Export 与权限、格式、防公式注入、大小限制 | SQL 来源一致；失败不改原数据 |
| 12 | 故障、连续运行、恢复、日志/审计与性能联合验证 | 队列/失败可见、无秘密泄漏；原型备份恢复用合成数据验证 |
| 13 | End-to-End Prototype 评审与范围检查 | Login→Fake→Validation→Duplicate→SQL→History→CSV 全程可演示；交付测试证据，不称生产上线 |

调整理由：安全、日志、审计与测试横贯每步；不能先写业务再补租户隔离。Duplicate Framework 在 Scan 事务设计时一起引入，不能先用唯一条码或“先查再写”简化实现后再补并发。历史/导出基于已稳定的事件语义。

Phase 1 完成定义：上述合成测试通过、API/Schema 文档与实现一致、真实适配器/Print/AI 均未启用、Unconfigured 不放行、已明确离线限制。Duplicate 最终业务规则可仍 TBC，因此完成原型不等于允许现场运行。

## 32. Phase 2 On-site Integration Plan

> **2026-10-09 修订（MVP）**：本章的取证与联调方法继续适用，对象改为 SICK Camera 数据流和 Mitsubishi MX Component PLC 适配器，归入新路线的 Phase 2，需单独批准和受控测试。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 3、7、11 节。

1. **现场基线取证**：获得授权后登记 T01–T13；保存 EXE hash、配置、PID/监听、网络方向、原始字节样例和操作者/时间。先观察，避免运行两个抢占同端口的程序。
2. **接口契约定稿**：明确 Sender、Server/Client 方向、Port、编码、完整帧定义、无效读码、长短连接、Reconnect、ACK、设备消息 ID 及流控。当前没有任何默认协议结论。
3. **业务/可靠性门槛**：确定 Duplicate scope、Normalization、记录身份、重复后动作、峰值和断网要求。若 ACK 只在 SQL 提交后发送，评估延迟；若要求提前 ACK，必须先定义持久化保障。没有设备消息 ID 时跨重连重发识别可能无法保证，不能用条码去重冒充 transport exactly-once。
4. **新增 Adapter**：选 Tcp/Keyence SDK/Serial/Other 中确有依据的一种，仅实现 framing/解析/状态/reconnect，输出相同 ScanEnvelope。不得把 Validate/Duplicate 放 listener 中；Port 变化只改配置。
5. **协议回放与故障测试**：用已获授权样本构建拆包、粘包、多字段、多消息、编码异常、连接关闭、重启、ACK 重发测试。若接口变化只需要 Adapter/映射调整，核心测试应保持通过。
6. **隔离联调与试点**：测试台优先；现场 shadow/小范围验证前定义不干扰 V1 的接入方式和回退。不能默认设备支持一对多广播或同端口双 Server。
7. **上线前单独审批/验收**：目标 Windows、TLS、网络、Tailscale ACL、备份恢复、RPO/RTO、运维、安装包、权限、真实负载、数据保留全部验证后才进入生产部署。此阶段不自动包含 Print。

目标是现场即便确认“Port 不是 9004、Sender 不是 Scanner、Payload 完全不同”，仍保留 Client UI/认证、Backend Domain/Application、SQL、History/CSV 和绝大部分测试。允许变化的是设备协议与到 ScanEnvelope 的映射；业务本身发生变化时不能伪称无需改 Domain。

未来 Print 独立建 Print Request/Record/Feedback 模型及 `IPrintAdapter`（具体接口待需时设计），通过稳定 Event/BarcodeRecord ID 关联。客户级功能关闭时不启动任何打印通信。不同 Printer/Template 可分别扩展；发送命令、收到控制器报告、物理打印完成、质量合格必须是不同状态，不能继续用一个 Printed 布尔值混合表示。

## 33. Risks

| 风险 | 证据 / 假设 | 失败信号 | 缓解 / 下一步 |
|---|---|---|---|
| Test copy 与现场不一致 | 相同文件版本的两个 EXE hash 不同，输出配置不同 | 现场端口/行为与文档不符 | T01–T04 基线取证；不直接部署现有 EXE |
| 文档结论超出源码 | 旧规划把 Sender/生产通道当事实 | 依据变量名实现错误 Adapter | 第 3 章降级证据，保留原文不修改 |
| Duplicate 规则错误或不确定 | ~~用户明确 scope TBC~~ **2026-10-09**：scope 已确认为当前 Factory + Batch；**2026-10-12**：scope 改为客户权威数据库内全局唯一；MVP 的 key 规则已确认为精确字符串，未来归一化待定（P-09）；客户数据库边界待定（P-30） | 合法重扫被拦、跨客户信息泄漏；同 Batch 重复未被发现（`STV2-SITE-BUG-001`） | 按 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5、14 节实现并保留回归用例 |
| 并发判重竞态 | 多 Scanner / 多请求未来需要支持 | 同一测试比较域同时出现多个首次接受 | PG 事务锁 + 重查 + 真 DB 并发测试，非进程锁 |
| 服务/网络单点 | Backend/SQL 初期同机、无持久化客户端队列 | 断网时真实设备不停发送，pending 耗尽 | Phase 1 仅暂停 Fake；生产前决定耐久队列/流控，不夸大保障 |
| 长期增长与恢复 | 永久保留已确认，量/RPO 未确认 | 磁盘满、备份不可恢复、多年查询超时 | 容量估算、监测、索引测量、restore drill，再考虑分区 |
| 旧 OS / SDK | V1 Framework + 项目外 SDK HintPath | modern .NET/驱动不能在现场运行 | Phase 2 环境矩阵；设备兼容问题局部解决 |
| 权限或租户越界 | Role + Override、内部 Super Admin | 客户能写 internal、越权 export 或利用别人的 ID | company-only ceiling、服务器上下文、复合 FK、攻击用例 |
| 已登录账号仍可操作 | UI/Token 缓存易掩盖状态变化 | Suspend 后 Scan 仍成功 | opaque session 每请求查状态/权限；测试活跃会话失效 |
| AI 同机抢资源 | RTX 3090 PC 未来可能共享 | 推理时 SQL 延迟/内存/磁盘竞争明显 | AI 当前不运行；加入前限额和混合负载评审 |
| V1 凭据与日志泄漏 | 源码注释疑似 secret、技术日志含条码 | 数据进入公开仓库/普通诊断日志 | 仅记录位置；公司后续处置；V2 日志实采负测 |
| Fake 验收被误当生产通过 | Fake 无真实协议/ACK | “原型通过”被用作生产放行 | 明确 test-only 标识和 Phase 2 独立门槛 |

### 33.1 架构假设可测试化

| 假设 | 成功标准 | 失败信号 | 决策后果 |
|---|---|---|---|
| WinForms 足够 Phase 1 UI | Login/Scan/History/User 管理可操作且连续测试不卡顿 | 复杂可视化需求显著超出控件能力 | 先测具体 UI，再决定 WPF，不重写后端 |
| 集中 Backend 能满足在线扫描 | 合成及现场峰值下延迟、队列、权限检查均满足目标 | API 延迟影响现场节拍 | 优先定位索引/事务；必要时重新评审部署或离线边界 |
| 单 PostgreSQL 可承担历史 | 代表性年数据查询/导出与实时 Scan 共存 | 索引/存储维护成本超出预算 | 增量索引、分区/归档；不直接转分布式 |
| IScanSource 能隔离真实协议 | 替换源后 Domain 用例无需修改 | 接收协议字段泄露进入 Domain 或 UI | 修正 Adapter/DTO 边界；若业务语义新增则显式评审 |
| 不必 Phase 1 建离线持久化 | Fake 可暂停，故障后数量可核对 | 要求断网连续生产、客户端崩溃零损失 | 将耐久提交设计提前为接入前置项，不能隐瞒缺口 |

## 34. Open Questions

不要求在本轮回答全部问题；以下作为下一轮任务的决策清单，默认没有自动获批。

| 优先级 / 负责人 | 问题 | 决策影响 |
|---|---|---|
| ~~P0 业务负责人~~ **已确认 2026-10-09** | Duplicate 的比较范围是什么？是否允许跨 Customer？重扫/返工/重工/同码不同批次怎么办？ | ~~当前 Factory + Batch；新 Batch 为独立范围。~~ **2026-10-12 变更**：同一客户权威数据库内全局唯一，跨 Product、Batch、Factory；不同批次的同码为 `DUPLICATE`。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 5 节 |
| ~~P0 业务负责人~~ **已确认 2026-10-09** | 重复应只告警、拒收、继续记录还是触发设备动作？ | 显示红色并生成一条 M420 Reject 请求。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 4、7 节 |
| P0 业务负责人 | 大小写、空格、控制字符、前导零、长度、编码规则是什么？ | Normalization/Validation 版本；不能默认去尾符 |
| P0 设备工程师 | T01–T13 的完整现场证据能否提供，尤其 Sender/Payload/ACK？ | Phase 2 Adapter 与可靠性 |
| P0 现场运营 / IT | 网络断开、服务器停止时是否必须继续；允许丢失多少、恢复多久？ | 离线队列、ACK、RPO/RTO、部署边界 |
| P1 IT / 客户 | Windows 具体版本/补丁/位数、DPI、管理员安装权限、SDK/驱动限制？ | .NET 发布及真实设备兼容 |
| P1 公司管理员 | 账号 expiry 的日期含义、客户时区、班次、无人值守、多久重新登录？ | Session 时限及到期体验；无人值守机器身份另行设计 |
| P1 公司管理员 | Customer Admin 是否以后需要代管用户，允许哪些动作？ | 若变更公司建号基线，需单独委派权限设计 |
| P1 业务 / IT | 一分钟/秒峰值、每日事件量、历史年限估计、磁盘/备份责任？ | 容量和吞吐验收，索引与归档时机 |
| P1 业务负责人 | 是否需导入 V1 TXT/CSV；怎样记录缺失字段及旧状态语义？ | 未来单独 Import 项目；不得把 Printed 变为质量合格 |
| P1 使用方 | CSV 列/编码/时区/前导零/防公式前缀是否接受，是否有下游固定格式？ | 版本化兼容导出，不影响 SQL 原值。**2026-10-09**：MVP 导出为 Excel `.xlsx`，CSV 为延后事项，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) P-21–P-23 |
| P1 项目负责人 | 目标仓库、验收负责人、实施分工、依赖更新责任？ | 下一轮创建工程与交付流程 |
| P2 未来模块负责人 | Print 模板、Printer Adapter、质量反馈、Report/AI 的具体需求？ | 独立范围，不阻塞当前 Fake 核心 |

已确认项不重复列为待决：Scan 核心、Print 可选、Barcode 外部生成、SQL 正式数据源、永久历史、无自助注册、Customer 隔离和 On-Premise 方向。

## 35. Explicit Out-of-Scope Items

### 35.1 Phase 1 不实现

> **2026-10-09 修订（MVP）**：按新路线，Phase 1 仍不接入任何真实设备，但包含 FakeCamera 与 FakePLC 的逻辑流程。Camera 的**数据流**现为扫描来源；由 Smart Track 自行做视觉质量判定仍不在范围内。云端连接为 Phase 2 可选项，不得成为本地实时判重的依赖。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 11 节。

- Real Scanner Integration、Fixed Real Port、Real Payload Parser、Real TCP framing、Production reconnect、ACK protocol。
- QDot、Printer、Physical Print Confirmation、Print Quality Detection、Camera/Vision 质量闭环。
- AI/LLM、RAG、向量数据库、Email Report、完整 Report 平台。
- Production Deployment、Tailscale ACL、Cloud Production Database、客户直连 SQL。
- Docker Swarm、Kubernetes、Nomad、Consul、Kafka、RabbitMQ、Redis（当前没有明确需求）、Microservices、Service Mesh、Distributed Cache、CQRS、Event Sourcing、sharding。

以上复杂基础设施：**Not required for Phase 1.** Repository/Service 与 SQL 事务已经足以表达当前边界，不为了“未来也许需要”搭建平台。

### 35.2 本轮比 Phase 1 更严格：只做 Architecture Planning

本轮未修改 V1 production logic、TCP、Settings、WinForms 或测试代码；未删除/改名/重构既有文件；未创建 V2 production project、boilerplate、migration；未建立或修改数据库；未运行 V1/SDK/设备/邮件；未 commit/push。

本次唯一新增文件：

`C:\Users\25795\OneDrive\Desktop\v1.0.0.2 - test\SMART_TRACK_V2_ARCHITECTURE.md`

### 35.3 审查快照与交付核验

审查开始对目录下 135 个既有文件计算 SHA-256 并保存在本轮工具内存中；写完文档后再次计算，结果为 **135 个既有文件内容全部一致，0 修改、0 删除；仅新增本文档，目录文件总数为 136**。该检查证明本轮内容未变，不证明 V1 与现场生产版本一致。关键输入指纹：

| 文件 | SHA-256 |
|---|---|
| `Forever Living.sln` | `3DE39F858D300068E632484C7AFADA9DD43112D8C5DF897B1AFAD9E7E7478870` |
| `Forever Living/Forever Living.csproj` | `0C763A4D3F6034EE3E476D64867649087C1F3C2CB6901719A61215AA030D0A66` |
| `Forever Living/Form1.cs` | `466F67CDDAC6294BC1BBBEFCFFC9339E16F33E199E7B79F9BD3F320D18710F7F` |
| `Smart_Track_V2_项目规划与待确认事项.md` | `66810D80FEBC33D6A113E4BE31863C9AC0835A91E24E5CBD1D1891B7473B1551` |

文档检查覆盖 35 个必需章节、5 个架构/流程/关系 Mermaid 图、数据库字段/键/索引、证据冲突、TBC 和阶段范围。图以 Mermaid 源码交付；不以图示代表系统已实现。没有做编译、运行、性能或现场验证。

Architecture planning complete.  
No production implementation started.
