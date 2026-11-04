# Smart Track V2 — 工程审计报告（只读、基于代码证据）

- 审计日期：2026-11-03
- 审计对象：`C:\Dev\SmartTrackV2`（Git 分支 `feature/plc-mx-component`，HEAD `86176ba`），以及同级目录中的现场测试产物 `SmartTrackV2-RealPlcTest/`、`SmartTrackV2-PlcBench-v4/`（只读查看日志与记录）
- 审计方式：只读阅读源码、迁移、测试、配置、文档、Git 历史和现有运行日志。**没有**执行构建、测试、迁移，没有连接数据库、PLC 或相机，没有修改任何文件（本报告除外）。
- 证据标注：`路径:行号`。行号对应审计时的工作区（包括未提交修改）。“未验证”表示本次审计无法通过只读方式确认。
- 敏感信息：本报告不包含密码、Token、哈希值、凭据、设备 IP 或客户数据。

> **审计时工作区状态（重要）**：工作区有 **46 个未提交的文件**（28 个已修改、18 个未跟踪），包括迁移 `0013_operator_recording.py`、审计（audit）API、工厂设置 API、内置 SUPER、客户端账号页。最新安装包 0.9.5 的迁移版本停在 `0011`（提交 `80dca6d`），**不包含登录功能**。下文涉及登录、审计、操作员记录的结论，针对的是**未提交、未发布**的代码。

---

## 1. Executive Summary

Smart Track V2 是一套工业条码/OCR 追踪与剔除系统，采用 **C# .NET 10 WinForms 客户端 + Python FastAPI 后端 + PostgreSQL**，面向“相机识别 → 后端判定（PASS / RED / NO_READ）→ PLC 剔除信号 → 历史追溯与 Excel 导出”的流程。

**总体判断：**

1. **规模和复杂度**：约 57,000 行源码，包括后端约 10,000 行 Python、客户端约 26,000 行 C#、约 16,000 行 Python 测试和约 20,000 行 C# 测试；共 13 个 Alembic 迁移、729 个 pytest 测试函数、619 个 xUnit `[Fact]/[Theory]`。按应届生作品衡量，规模和工程深度明显超出一般水平。
2. **软件核心质量高**：判定规则、全局去重、幂等、提交结果未知时的对账、Reject 派发状态机、PLC 写入互锁，都有严谨实现，并有并发集成测试覆盖。设计倾向“fail-closed”，即出错时不冒险写设备。
3. **真实设备只完成了零散验证**：
   - 正式客户端曾通过 MX Component 向真实 FX5U 写入测试位 **M1**，共 10 次（扫描来自 FakeCamera）。
   - 正式客户端曾连接真实 SICK 相机，每次只收到 1 条结果。
   - **真实相机 + 真实 PLC + 生产剔除位（如 M420）+ 产线节拍**从未在同一次运行中联调。
   - “剔除信号对应哪一个物理产品”的机制（P-07 / P-33 / P-34）尚未定义。
4. **生产就绪度**：属于 **B. Functional MVP**。软件链路接近 C 阶段，但硬件链路和现场流程没有达到 C。
5. **开发方式**：仓库中有 30 份 `CODEX_TASK_*.md` 任务说明和一份给 Claude Code 的同步说明（`docs/operations/CC_SYNC_20261029.md`）。约 25 天内，单一 Git 作者提交了约 10 万行插入。证据显示，大量代码由 AI 编码代理按开发者编写的任务说明生成。**不能据此认定代码是由开发者逐行手写的**，但需求拆解、约束设计、审核、现场调试和集成决策，有充分证据由开发者承担（见第 9 节）。

---

## 2. Technology Stack

| 层 | 技术 | 证据 |
|---|---|---|
| 客户端 | C# / .NET 10（`net10.0-windows`）WinForms；依赖 Microsoft.Extensions.Hosting / Http / Options；WebView2（相机 Live View） | `client/*/*.csproj`；`global.json`；`Directory.Build.props`（`TreatWarningsAsErrors=true`） |
| 客户端核心库 | `SmartTrack.ClientCore`（与 UI 无关，`net10.0`） | `client/SmartTrack.ClientCore/` |
| 后端 | Python 3.12；FastAPI 0.142、Pydantic 2、pydantic-settings、Uvicorn | `backend/requirements.txt` |
| 数据访问 | SQLAlchemy 2.0 + psycopg 3；Alembic 迁移 | `backend/app/infrastructure/database.py`；`backend/migrations/versions/0001…0013` |
| 数据库 | PostgreSQL（本机 127.0.0.1）；无 SQLite 回退 | `backend/app/config.py:100-111`；README “Database” 节 |
| 导出 | openpyxl（write-only 流式写入）+ CSV | `backend/app/application/history_export.py:46,190,216`；`template_export.py:94-103` |
| 设备 | SICK 相机：TCP 文本流；三菱 PLC：MX Component（ActUtlType COM，专用 STA 线程） | `client/SmartTrack.ClientCore/Scanning/SickCameraTcpAdapter.cs`；`Dispatch/MxComponentCom.cs:136-210` |
| 测试 | pytest（PostgreSQL 集成测试由环境变量控制）、xUnit | `backend/tests/`；`tests/SmartTrack.ClientCore.Tests/` |
| 打包 | Python 构建脚本 + Inno Setup 安装器 + PowerShell 部署/管理/诊断脚本；Windows DPAPI 保存凭据 | `packaging/`；`deploy/same-machine/`；`backend/app/ops/dpapi.py` |
| CI/CD | **无**（仓库中没有 `.github`、流水线或 Docker 文件） | `git ls-files` 检索结果为空 |
| Lint / 类型检查 / 覆盖率 | **未配置**（`pyproject.toml` 只有 pytest 配置；没有 ruff、mypy、coverage 配置） | `backend/pyproject.toml` |

---

## 3. Architecture Overview

```
[SICK 相机] --TCP 文本帧--> ┐
[FakeCamera / 扫码枪]  -----> │  WinForms Client (SmartTrack.Client)
                             │    └─ ClientCore: CameraFeed / ScanProcessor / RejectDispatcher
                             │         │ HTTP JSON（仅 loopback，Bearer 工位凭据）
                             │         ▼
                             │  FastAPI Backend ── Application ── Domain（纯函数规则）
                             │         │                └─ Infrastructure（SQLAlchemy / PostgreSQL）
                             │         ▼
                             │  返回 PASS/RED/NO_READ + RejectRequest(PENDING)
                             │         │
                             └─ RejectDispatcher → dispatch-start（后端授权）→ MxComponentRejectDriver
                                         → MX Component SetDevice(M4xx, 1) → [三菱 PLC]
                                         → dispatch-result（DISPATCHED / FAILED / UNCERTAIN）回写后端
```

**关键设计要点（均有代码证据）：**

- **业务规则只在后端**：判定是纯函数 `evaluate()`（`backend/app/domain/scan_event.py:141-172`）。客户端 `ScanProcessor` 明确不重复实现规则（`client/SmartTrack.ClientCore/Scanning/ScanProcessor.cs:43-45`）。
- **单事务记录**：一次扫描的回执、全局条码占位、判定、RejectRequest、History 快照和字段目录，在同一事务中写入（`backend/app/application/scan_events.py:1-25,170-277`）。
- **设备调用在客户端，状态在后端**：后端从不调用设备（`backend/app/application/reject_dispatch.py:1-27`）。客户端必须先拿到后端授权（`start_dispatch`，`reject_dispatch.py:295-323`），才能写 PLC。
- **分层**：`api/ → application/ → domain/`，`infrastructure/` 位于 application 之后。实际代码基本遵守这一分层，Domain 中没有 SQL 或 HTTP（`scan_event.py:1`、`scan_observation.py` 文件头）。
- **部署模型**：单机模式。后端只能绑定 loopback（`backend/app/config.py:145-152`），因此**客户端、后端和数据库必须在同一台 PC 上**。配置中的 `deployment_model` 只允许 `single_instance_prototype`（`config.py:78`）。
- **多工厂 / 多工位**：数据模型支持多 Factory，工位凭据绑定 Factory。生产环境下，路径和查询参数中的所有 ID 都会做 Factory 归属检查（`backend/app/api/station_auth.py:86-117`）。请求体中的 ID 由 application 层自行校验，例如 `application/custom_fields.py:273-291`。
- **多设备**：每个客户端对应一台相机、一个 PLC 逻辑站，每个状态目录只允许一个客户端（`Production/StateDirectoryLock.cs`）。一台 PC 多条产线、多台 PC 共享一个数据库，**均不支持**。
- **耦合**：后端模块耦合低，Domain 是纯函数。客户端 UI 层有超大类：`ProductionConsoleView.cs` 2,366 行、`MainForm.cs` 1,142 行，是主要的耦合和维护热点。

---

## 4. Feature Implementation Matrix

图例：✅ 已实现且有测试　🟡 部分实现或仅模拟验证　❌ 未实现　🔒 仅在未提交代码中

| 功能 | 状态 | 实现证据 | 测试证据 | 备注 |
|---|---|---|---|---|
| OCR/相机数据接收（SICK TCP） | 🟡 | `Scanning/SickCameraTcpAdapter.cs`（自动重连，指数退避 179-193；断线截断的帧记为 `FRAME_NOT_TERMINATED`，263-267）；`Scanning/CameraLine.cs` 严格解析 | `SickCameraTcpAdapterTests.cs`、`CameraLineParserTests.cs`；Python 与 C# 共用 `tests/shared/camera_field_vectors.json` | 真实相机只收到过个位数结果（见第 5 节）。线路协议的若干项仍待确认（P-02/P-03/P-05） |
| DUPLICATE 检测 | ✅ | 全局条码表使用 `INSERT … ON CONFLICT DO NOTHING RETURNING`，由一条语句决定首次还是重复（`application/scan_observations.py:181-196`）；条码逐字节比较，不做规范化（`domain/scan_observation.py` 中的 `validate_barcode`） | `test_scan_observations_integration.py:916`（并发首次提交只产生一个 FIRST_OCCURRENCE，使用 `threading.Barrier`）、`:1183`（HTTP 并发）、`test_scan_events_integration.py:520`（跨产品/批次/工厂重复） | 条码全局唯一、永久占位，没有释放机制（P-31） |
| LOW_SCORE | ✅ | `domain/scan_event.py:167-168`（严格小于；阈值来自产品 Profile 版本，没有默认值，155-158 fail-closed） | `test_scan_event.py:93` | Score 的取值范围未定（P-04） |
| COUNT_TOO_SHORT | ✅ | `domain/scan_event.py:170-171`（使用相机给出的 Count，而不是条码长度） | `test_scan_event.py:106` | — |
| NO_READ | ✅（判定）/ 🟡（处置） | 空 OCR 判为 NO_READ，且不再判断 Score/Count（`scan_event.py:160-162`），不占用条码 key | `test_scan_event.py:143`、`test_scan_events_integration.py:457` | **NO_READ 不产生 RejectRequest、不剔除**（`ScanProcessor.cs:107-133` 只对 RED 派发）。全空白文本直接拒收（422），不记录（P-09）。这一业务策略需要业主确认 |
| 多原因并存 | ✅ | `reasons` 按固定顺序累积（`scan_event.py:164-172`） | 同上 | — |
| PLC Reject 信号 | 🟡 | `Dispatch/MxComponentRejectDriver.cs`：多重写入门槛（`PlcOptions.cs:106-130`）；write-ahead 在途记录（`:274`）；结果不确定时锁住联锁（`:714`，`RejectInterlock.cs:13-25`，持久化到状态目录）；at-most-once（`RejectDispatcher.cs:21-30,196`）；deadline 在设备线程上最后检查一次（`:283-284`）；支持 OnOnly 和 Pulse 两种方式（`:352`） | `MxComponentTimingAndRecoveryTests.cs`、`PlcRejectDriverTests.cs`、`RejectDispatcherTests.cs`、`MxComponentRealBindingTests.cs` 等 | 真实 FX5U 只验证过测试位 M1，生产位 M420 的语义未确认（`docs/operations/MAINTENANCE_AND_FIELD_TEST.md:7,58`） |
| Reject 派发状态机（后端） | ✅ | PENDING→DISPATCHING→DISPATCHED/FAILED/UNCERTAIN；行锁（`reject_dispatch.py:146-153`）；每个请求只接受一个 attempt；结果不可覆盖（`:326-351`）；告警分页使用 keyset 游标（`:217-292`） | `test_scan_events_integration.py`（含 `:1788` 分页一致性） | 后端不自动重发，也不过期（P-07 未定） |
| 产品通过事件 / 相机结果与 PLC 关联（ORANGE） | ❌ | `Plc/PlcProductEvents.cs:5-21` 只有接口和模拟源；代码中检索不到 `ORANGE` | — | 架构修订 1.4 要求，但**未实现** |
| 幂等处理 | ✅ | `source_event_id` 加内容指纹（SHA-256，带版本号，`scan_event.py:103-127`）；同 ID 不同内容返回 409（`scan_observations.py:225-234`）；重放返回首次提交的结果，不重新判定（`scan_events.py:188-192`） | `test_scan_observations_integration.py:946,966` | 设计成熟 |
| 提交结果未知时对账 | ✅ | `DatabaseCommitOutcomeUnknownError` 发生后按 ID 查回一次，查不到就要求客户端用同一 ID 重发（`scan_events.py:139-147,400-416`）；客户端 HTTP 重试复用同一事件 ID（`Api/FakeScanApiClient.cs:296-300`） | `test_scan_events_integration.py:1125`；`test_database.py` | — |
| 并发安全 | ✅ | 依靠数据库约束和 ON CONFLICT；Batch 字段目录在需要时才加 `FOR NO KEY UPDATE` 锁（`scan_events.py:289-330`） | 多个 Barrier 并发测试（`test_batches_integration.py:250-296`、`test_camera_fields_integration.py:545,592`、`test_custom_fields_integration.py:374-414`、`test_product_configuration_integration.py:226-243`） | 这些测试需要 PostgreSQL，本次未运行 |
| History 记录 | ✅ | History 开关在事务内只读一次（`scan_events.py:203`）；相机附加字段和固定字段以不可变快照保存（`:226-260`） | `test_history*.py`、`HistoryTests.cs`、`HistoryIntegrationTests.cs` | — |
| Excel / CSV 导出 | ✅ | 流式查询 + write-only 工作簿；上限 100,000 行（`history_export.py:46,190,216`）；防公式注入；导出模板带乐观锁（`expected_version`） | `test_history_export*.py`、`test_export_templates*.py`、`HistoryExportTests.cs`、`ExportTemplateTests.cs` | — |
| 工位认证 | ✅ | 随机 32 字节凭据，只保存 SHA-256 摘要（`application/stations.py:79-108`）；401 不透露具体原因；客户端用 DPAPI 保存 | `test_stations_integration.py`、`StationApiClientTests.cs` | — |
| 用户登录 / 会话 / 角色 | 🔒🟡 | 登录基础部分已在 `86176ba` 提交；路由按角色限制、审计、内置 SUPER 未提交。PBKDF2-SHA256，60 万次迭代（`domain/accounts.py:9,27-46`）；常量时间比较；用户不存在时也做等量哈希，防止枚举（`application/accounts.py:32-34,116`）；连续 5 次失败锁定 5 分钟；会话 token 只存 SHA-256，24 小时滑动过期（`:125-127,135-154`）；路由策略默认拒绝写操作（`api/accounts.py:66-88`） | `test_accounts.py`、`test_accounts_integration.py`、`test_audit_integration.py`（未跟踪）、`UserSessionTests.cs`、`AdminApiTests.cs`（未跟踪） | 未发布；当前工作区的测试结果**未验证** |
| 配置管理 | ✅ | 配置 fail-closed：环境名必填，未知 `SMARTTRACK_*` 变量直接报错（`config.py:113-129`），生产环境禁止 Fake 端点（`:140-144`），报错信息不回显输入（`:54-57`） | `test_config.py`、`test_database_config.py` | — |
| 产品 Profile 版本化 | ✅ | 只追加，不修改；扫描时固定使用当时的版本（`scan_observations.py:213-222`） | `test_product_configuration*.py`、`ProfileFreshnessTests.cs` | — |
| 备份 / 恢复 | 🟡 | 基于 `pg_dump` / `pg_restore`，带实例元数据和 SHA-256（`backend/app/ops/backup.py`） | `test_ops_backup.py`、`test_ops_backup_postgres.py` | 只覆盖数据库，不包含 DPAPI 密钥、工位凭据、客户端状态（`CC_SYNC_20261029.md`“认可与修正”节） |
| 诊断包导出（脱敏） | ✅ | `Logging/DiagnosticsCollector.cs`、`DiagnosticsRedactor.cs` | `DiagnosticsExportTests.cs` | — |
| License / 授权 | ❌ | 配置只允许 `local_admin`（`config.py:79`）；`PLAN_LOGIN_AND_LICENSE_20261103.md` 只是计划 | — | — |

---

## 5. Hardware Integration Assessment

### 5.1 MX Component / 三菱 PLC

**实现（强项）：**

- COM 对象由一条专用 STA 线程创建、调用和释放（`Dispatch/MxComponentCom.cs:136-210`）。代码通过注册表区分“未安装”和“已安装但位数不匹配”（`:79-129`）。
- 每次写入前要求同时满足全部条件，任何一项不满足都会拒绝写入：
  - 使用 MxComponent 模式；
  - 业主对本次启动的写入授权；
  - PLC 工程师的就绪确认；
  - 已设置 Reject 时间窗。

  见 `Configuration/PlcOptions.cs:106-130`。
- 对“结果不确定”的处理很细：超时、非 0 返回码和异常都按 UNCERTAIN 处理，不重发，同时持久化锁住联锁，必须人工复位（`MxComponentRejectDriver.cs:301-347`）。尚在排队、未开始的写入可以确定地放弃（`:304-313`）。厂商调用一旦开始，即使迟迟不返回，后续清理也不会与新写入并发（`:316-322,340-345`）。

**真实设备证据：**

| 日期 | 内容 | 证据 | 结论 |
|---|---|---|---|
| 2026-10-28/29 | 独立 x86 工具（不是正式客户端）对 FX5U 做 Open / 读 D 寄存器 / 写 M1、Y5，并在现场观察到指示灯亮；排查出梯形图中计数逻辑没有使用上升沿 | `SmartTrackV2-PlcBench-v4/FIELD_RESULTS_ZH.txt`；README 顶部更新说明 | 证明开发者有真实 PLC 调试能力。**不是**正式软件的验证 |
| 2026-10-29 | **正式客户端** `MxComponentRejectDriver`：11 次扫描（1 PASS / 10 RED），10 次“Reject signal M1 set（1，500 ms 后写 0）”，MX Component 均返回成功 | `SmartTrackV2-RealPlcTest/runs/20261029-170211-fullchain/`（backend.log、client log）；扫描来自 `FakeScanApiClient`（FakeCamera） | 正式写入路径已在真实 PLC 测试位上走通。**相机是假的，剔除位不是生产位，也没有确认物理剔除** |
| 2026-10-30 | 打开逻辑站超时，6 次 RED 全部 DispatchFailed，没有写入 | `runs/20261030-160440-fullchain/` 客户端日志 | 失败处理按设计 fail-closed（**对设备安全，但对质量而言是放行**） |

**未验证 / 未实现：**

- 生产剔除位（如 M420）的语义：PLC 是否自行复位，OnOnly 和 Pulse 哪个正确（`MAINTENANCE_AND_FIELD_TEST.md:7`）。
- 连续 RED 时的节拍、失联后恢复（`:58`）。
- PLC 产品通过事件与相机结果的关联（`Plc/PlcProductEvents.cs` 只有接口）。
- 从扫描到剔除的时间预算（P-07、P-27）：每次剔除都要经过“HTTP 提交扫描 → 数据库事务 → HTTP dispatch-start → MX 写入”，整条路径在产线负载下的延迟**未测量**。

### 5.2 SICK 相机

- 实现：TCP 客户端、自动重连（指数退避，有上限）、严格的分帧和解析、断线不会产生扫描、帧内容不进日志（`SickCameraTcpAdapter.cs:62-80,179-193`）。还有 FTP 图片按编号配对、Nova Live View 等辅助功能。
- 现场证据：`runs/20261030-180904-camera`、`20261030-181351-camera`、`20261102-154938-camera-new` 各记录了 1 次 PASS 扫描，客户端日志中有连接成功记录。其余 6 次相机运行，后端没有记录任何扫描（原因**未验证**，可能是没有触发拍照）。
- 结论：**真实相机链路只是“能连上、能解析”**，没有持续运行、断线恢复、高频触发或 NO_READ 线路格式（P-03）的现场证据。

### 5.3 综合

真实相机和真实 PLC **从未在同一次运行中联调**。所有“完整链路”测试要么使用 FakeCamera，要么使用模拟 PLC。项目自己的文档也坦诚说明了这一点（`packaging/same_machine/README_ZH.md` 状态表：“真实设备待现场验收；不是上线通过版本”）。

---

## 6. Testing and Reliability

| 项目 | 数据 / 证据 |
|---|---|
| Python 测试 | 43 个测试模块，729 个 `test_` 函数，约 16,000 行；集成测试只在设置 `STV2_TEST_DATABASE_URL` 时运行，否则 skip（如 `test_accounts_integration.py:16`）；有防误连保护，拒绝连接非测试库（`backend/tests/conftest.py:95-118`，`test_integration_guard.py`） |
| C# 测试 | 61 个测试类，619 个 `[Fact]/[Theory]`，约 20,000 行；需要数据库的测试未配置时会明确 skip（`BackendProcess.cs:20`） |
| 测试/代码比 | Python 约 1.6 : 1；C# 约 0.76 : 1 |
| 并发测试 | 使用 `threading.Barrier` 和 `ThreadPoolExecutor` 对真实 PostgreSQL 做并发测试（见第 4 节） |
| 故障注入 | 提交时断连、提交结果未知、写入超时、迟到的返回、状态文件写入失败（`StateRecordFaultTests.cs`）、日志写入失败（`FileLoggerReliabilityTests.cs`） |
| 跨语言一致性 | `tests/shared/camera_field_vectors.json` 同时被 Python 和 C# 测试使用 |
| 迁移测试 | `test_migrations.py` 检查每个迁移只改动它声明的对象 |
| 最近一次测试记录 | `backend/.pytest_cache/v/cache/lastfailed`（2026-11-03 17:57）列出 4 个上次失败的测试：`test_database.py` 中 3 个，`test_scan_observations_integration.py` 中 1 个关于数据库角色权限的测试。**目前是否仍然失败：未验证**（pytest 在这些测试通过之前会一直保留记录，它们也可能只是没有被重新运行） |
| 覆盖率 | 没有配置覆盖率工具，**未知** |
| CI | **无**。测试完全依赖人工在本机运行；没有 PostgreSQL 环境变量时，大部分关键集成测试会被静默跳过 |
| 当前工作区构建/测试状态 | **未验证**（审计要求不运行构建和测试）。`CC_SYNC_20261029.md` 记录了某一轮的局部结果：“客户端构建 0 警告；相关测试 107 项通过；没有运行全量” |

**可靠性结论**：单元测试、集成测试和故障注入测试的设计水平高，在同类个人项目中少见。但**测试通过只能证明软件按合同运行，不能证明工业现场联调成功**。CI 缺失和集成测试可被跳过，是可靠性方面的主要短板。

---

## 7. Security and Production Risks

**强项：**

- 后端强制只绑定 loopback，并检查 TCP 两端地址，不信任 `Host` 或 `X-Forwarded-For` 等转发头（`config.py:145-152`；`api/dependencies.py:34-64`；`main.py:160` `proxy_headers=False`）。
- 工位凭据和会话 token 只存摘要；密码使用 PBKDF2，60 万次迭代；用户名不可枚举；错误信息和日志不回显输入（`config.py:57`；`api/accounts.py:19`；日志安全测试 `test_log_safety.py`）。
- 生产环境不提供 OpenAPI 和 docs，Fake 端点不挂载（`main.py:84-86,106-121`）。
- 导出防 CSV/Excel 公式注入。仓库中没有提交任何密钥（`.gitignore` 覆盖 `.env`、`*.pfx`、`*.key`；`.env.example` 只有非敏感项）。

**风险：**

| 风险 | 证据 | 说明 |
|---|---|---|
| 内置 SUPER 的密码哈希编译进发布包 | `backend/app/domain/builtin_super.py:3-4`（目前值为 `None`）；`tools/make_super_hash.py`；`main.py:64-72` | 一旦配置，所有安装共用同一个 SUPER。哈希随包分发，可以被离线暴力破解。启动检查用 `except Exception` 吞掉了错误（`main.py:71`） |
| 后端到客户端是明文 HTTP | `config.py:65-69` | 只走 loopback，风险可接受；但 README 第 7 行写的是“HTTPS JSON API”，**文档与实现不一致** |
| 账号锁定可被恶意触发 | `domain/accounts.py:10-11,58-60` | 本机任何程序都能把管理员锁住 5 分钟（仅限 loopback，影响较小） |
| 扫描不要求用户登录 | `api/station_api.py:85`（操作员只是“尽力记录”） | 这是为无人值守设计的有意取舍；扫描的可追责性依赖工位凭据 |
| 恢复备份会回退全局去重 key | `CC_SYNC_20261029.md` | 恢复后，之前已扫描的条码可能不再被判为 DUPLICATE |
| 生产代码中用 `assert` 保证不变量 | `backend/app` 中共 16 处，例如 `scan_events.py:191,233` | 以 `python -O` 运行时这些检查会消失（影响较小） |

---

## 8. Production Readiness Assessment

**当前等级：B. Functional MVP**

**为什么不是 A**：完整的业务流程已实现，有持久化、认证、导出、打包、安装器、运维 CLI 和诊断包，并已在 Fake 设备的 Production 配置下验收（`packaging/same_machine/README_ZH.md` 状态表）。

**为什么不是 C（Deployment-ready candidate）**：

1. 真实相机和真实 PLC 没有同时联调；生产剔除位的语义未确认。
2. 剔除信号与物理产品的对应关系没有设计和实现（P-07 / P-33 / P-34）；ORANGE（没有相机数据的产品事件）未实现。
3. 质量层面是 fail-open：后端不可用（Unconfirmed）、相机帧故障（Fault）、NO_READ、超出时间窗、Open 失败，都**不会剔除**（`ScanProcessor.cs:18-22,107-133`；`RejectDispatcher.cs:71`）。对 PLC 写入来说这是安全的，但对“不良品不能流出”这一目标来说，需要现场停线策略配合（P-18 未定）。
4. 最新功能（登录、审计、操作员记录）未提交、未打包；没有 CI 和发布门禁。
5. 项目自己声明“不是上线通过版本，不得用于真实产品追踪或真实 Reject”。

**进入 C 必须完成：**

- 定义并实现剔除与产品的关联策略（时间窗 + PLC 事件或计数器）。
- 现场确认 M420 的复位方式和节拍。
- 真实相机 + 真实 PLC 端到端连续运行（建议至少 1 个班次或 N 千件），并测量延迟分布。
- 业主定义 NO_READ、Fault、Unconfirmed 的处置方式（剔除、停线还是报警）。
- 提交并冻结登录相关代码，执行全量测试并留存测试报告。
- 建立最小 CI（构建 + pytest + PostgreSQL 服务容器 + xUnit）。

**进入 D / E 还需要**：现场试运行数据、故障恢复演练（断网、断电、数据库重启、PLC 失联）、整机灾难恢复、版本升级和回退流程验证、运维 SOP 与培训。

---

## 9. Developer Skill Assessment

> **关于作者身份**：Git 中只有一个作者，共 25 个提交（2026-10-09 至 11-03）。提交规模很大，例如 `8f2f6c6` 一次改动 202 个文件、插入 26,152 行；`ca602fe` 插入 11,348 行。`docs/operations/` 下有 30 份 `CODEX_TASK_*.md`，内容是给 AI 代理的详细任务规格，包括约束、权限表、测试范围、“不要提交”等要求，例如 `CODEX_TASK_ROUTE_ROLES_20261103.md`。还有一份写给 Claude Code 的交接说明。
>
> **因此，下面评价的是开发者作为“技术负责人 / 需求与约束设计者 / 审核者 / 集成与现场调试者”的能力，而不是手写代码量。** 个别近期模块与周边风格明显不同：`application/accounts.py` 使用密集的单行写法，而对应任务说明明确要求多行写法，说明审核没有拦住所有风格偏差。

| 维度 | 强项（证据） | 薄弱项（证据） | 评价 |
|---|---|---|---|
| Backend Engineering | 事务边界清晰；幂等、提交结果未知时的对账、keyset 分页、错误码体系完整（`scan_events.py`、`reject_dispatch.py`、`api/errors.py`） | 生产代码用 assert 保证不变量；近期模块风格不一致 | 强（就设计和审核而言） |
| Database Design | 约束下沉到数据库（`models.py` 中约 96 处 Check/Unique/Index/FK）；只追加的 Profile 版本；`"C"` collation 逐字节比较；迁移单向说明清楚，并有专门测试 | 全局 key 永不释放（业务层面的取舍）；备份恢复会回退去重状态 | 强 |
| Industrial System Integration | MX Component 的 COM / STA 和 32/64 位问题；写入门槛、在途记录、联锁、at-most-once；亲自在现场排查 FX5U 梯形图计数缺陷和网卡问题（`FIELD_RESULTS_ZH.txt`） | 尚未完成真实产线联调；剔除与产品的关联策略缺失 | 中上（意识和防护设计强，现场闭环未完成） |
| Software Architecture | 分层清晰；规则集中在后端；Fake / Real 适配器可替换；以 ADR 式“P-xx 待定项”管理不确定性（MVP 需求文档中约 139 处 P 编号） | 单机架构，扩展到多 PC 需要重构；客户端 UI 有超大类 | 强（相对其阶段） |
| Testing and Reliability | 大量并发测试、故障注入测试、跨语言测试向量；有防误连测试库的保护 | 无 CI，无覆盖率；集成测试可被静默跳过；最近有失败记录（未验证） | 强（测试设计）/ 弱（测试自动化流程） |
| Security | 凭据摘要化、loopback 强制、不回显输入、PBKDF2、防枚举、DPAPI | 内置 SUPER 哈希随包分发的设计；文档写 HTTPS 而实际是 HTTP | 中上 |
| Deployment and Operations | 安装器（SCM 服务停止轮询）、同机部署脚本、备份/恢复/迁移 CLI、带实例锁的运维、脱敏诊断包 | 无 CI/CD；发布产物与源码分支脱节（0.9.5 停在 0011，工作区已到 0013）；提交卫生差（巨型提交、长期大量未提交修改） | 中 |

**总体能力画像**：开发者擅长**把模糊的工业需求拆成可验证的合同**（P-xx 待定项、Owner 决策 Dxx），擅长设计 fail-closed 的安全约束，并能指挥 AI 编码代理产出高质量代码。同时，开发者有真实 PLC 现场调试的亲身经验。最需要补强的是**版本管理和工程化流程**（CI、提交粒度、发布纪律），以及**在不依赖 AI 的情况下展示独立编码能力的证据**。

---

## 10. Career Value

| 岗位 | 匹配度 | 理由 |
|---|---|---|
| Industrial Software Engineer | ★★★★★ | 有 MX Component、PLC 剔除、相机 TCP 集成，以及真实 FX5U 调试记录。安全互锁和“已确认 ≠ 已物理剔除”的语义设计，非常贴合工业软件岗位 |
| Software Integration Engineer | ★★★★★ | 设备协议、COM 互操作、安装部署、诊断包、现场排障，是这类岗位的核心技能 |
| Junior Backend Engineer | ★★★★☆ | FastAPI、PostgreSQL、事务、幂等、并发、迁移、认证都有。需要准备好在面试中现场讲解并手写核心逻辑 |
| Full-stack Engineer | ★★★☆☆ | 前端是 WinForms 桌面端，不是 Web 前端；对 Web 全栈岗位只能部分迁移 |
| AI Backend Engineer | ★★☆☆☆ | 项目本身没有 AI 或 LLM 功能（`feature_ai_enabled` 被强制为 false，`config.py:133-137`）。但“用结构化任务规格驱动 AI 编码代理、并审核产出”的工作流，可以作为 AI 工程实践经验来讲 |

**2027 届本科校招最值得展示的成果：**

1. **扫描事件的单事务 + 幂等 + 提交结果未知时的对账**（`scan_events.py`、`scan_observations.py`）及其并发测试。
2. **PLC 剔除安全链**：后端授权 → at-most-once → write-ahead → UNCERTAIN 联锁 → 人工复位（`MxComponentRejectDriver.cs`、`RejectInterlock.cs`、`reject_dispatch.py`）。
3. **真实 FX5U 现场调试记录**，包括发现梯形图计数器缺少上升沿（`FIELD_RESULTS_ZH.txt`）。这类经历很能体现工程判断力。
4. **以待定项（P-xx）和决策（Dxx）驱动开发**的需求管理方式，以及项目对自身成熟度的诚实标注。
5. 打包、安装、备份、诊断等交付能力。

**展示建议**：

- 主动、诚实地说明 AI 辅助开发的方式，并准备好脱离 AI 手写 `evaluate()`、`start_dispatch()` 以及至少一个并发测试的能力。面试官看到约 10 万行、25 天、单作者的数据时，一定会追问这一点。
- 把成果表述为“设计、约束、审核、集成、现场调试”，不要表述为“独立编写 5.7 万行代码”。

---

## 11. Top 10 Engineering Risks

| # | 等级 | 风险 | 证据 | 建议 |
|---|---|---|---|---|
| 1 | **P0** | 剔除信号与物理产品没有关联机制（只靠时间窗），ORANGE 和 PLC 产品事件未实现 | `Plc/PlcProductEvents.cs:5-21`；需求文档 P-07/P-33/P-34；仓库中检索不到 ORANGE | 与 PLC 工程师确定关联键（计数器、序号或编码器位置），实现后做现场验证 |
| 2 | **P0** | 生产剔除位（M420）的复位语义和连续 RED 行为未确认。若选 OnOnly 而 PLC 不自行复位，后续剔除可能**没有上升沿，静默失效** | `MAINTENANCE_AND_FIELD_TEST.md:7,58`；台架实测 M2–M4 不会自行复位（`FIELD_RESULTS_ZH.txt`） | 现场在 GX Works3 中监视确认；必要时增加 PLC 侧握手或回读 |
| 3 | **P0** | 真实相机 + 真实 PLC 端到端从未联调；相机现场只有个位数的扫描 | 第 5 节运行日志统计 | 制定现场验收计划（件数、时长、注入故障），留存日志和统计 |
| 4 | **P1** | 质量层面 fail-open：Unconfirmed、Fault、NO_READ、超时、PLC 不可用时都不剔除，也没有停线策略 | `ScanProcessor.cs:18-22,107-133`；`RejectDispatcher.cs:71`；P-18 | 由业主定义处置矩阵；可考虑 PLC 侧“默认剔除、确认后放行”的模式 |
| 5 | **P1** | 剔除路径依赖后端往返，延迟未测量 | `scan_events.py`、`reject_dispatch.py:295-323`；P-27 | 在负载下测量 P50/P99；评估把判定放在本地、后端异步记录的方案 |
| 6 | **P1** | 工作区 46 个文件未提交（含迁移 0013 和权限代码）；发布包与源码不同步；最近有测试失败记录 | `git status`；`80dca6d`（迁移版本 0011）；`.pytest_cache/v/cache/lastfailed` | 小步提交；全量测试通过后打标签；发布包可追溯到具体 commit |
| 7 | **P1** | 无 CI、无 lint、无类型检查、无覆盖率；PostgreSQL 集成测试可被静默跳过 | 仓库中没有 CI 文件；`pyproject.toml`；`pytestmark skipif` | 加入 GitHub Actions：PostgreSQL 服务容器、`dotnet test`、ruff/mypy；在 CI 中禁止跳过集成测试 |
| 8 | **P1** | 内置 SUPER 的哈希随包分发，所有安装共用一个凭据 | `domain/builtin_super.py`；`tools/make_super_hash.py`；`main.py:64-72` | 改为每个站点初始化时生成，或安装时一次性设置并强制修改 |
| 9 | **P2** | 单机架构（只允许 loopback，凭据按 Windows 用户 DPAPI 保存），不支持多 PC 或多产线共享数据库；灾难恢复只覆盖数据库 | `config.py:78,145-152`；`CC_SYNC_20261029.md` | 在 P-30 中明确部署边界；补充整机恢复 SOP |
| 10 | **P2** | 客户端 UI 有超大类；近期 AI 生成模块风格不一致；巨型提交降低了可审查性 | `ProductionConsoleView.cs`（2,366 行）；`application/accounts.py`；提交 `8f2f6c6` | 拆分 View 和 Presenter；统一代码风格并引入格式化工具；每个功能一个提交 |

---

## 12. Final Verdict

Smart Track V2 是一个**设计严谨、测试密度高、对自身成熟度标注诚实的工业追踪 MVP**。核心软件链路（判定、去重、幂等、派发状态机、PLC 写入防护）达到了很多商业项目都达不到的严谨程度。

但它**尚未完成工业现场闭环**：剔除与产品的关联、生产剔除位语义、真实相机 + PLC 联调、异常品处置策略都还没有落地。工程流程方面也缺少 CI 和发布纪律。项目目前**不应用于真实产品的剔除决策**，这与项目自己的声明一致。

作为求职作品，它的技术含金量**很高**，前提是诚实说明 AI 辅助开发的方式，并能在面试中证明对核心设计的理解和独立实现能力。

---

## 中文总结

### 整体工程成熟度评分：**66 / 100**

评分标准（按“距离可在工厂生产使用”衡量，不是按“作为学生作品”衡量）：

| 维度 | 权重 | 得分 | 依据 |
|---|---|---|---|
| 功能完整度 | 20 | 15 | 主流程完整；ORANGE、产品关联、License 缺失 |
| 架构设计 | 15 | 12 | 分层清晰，规则集中；单机架构，UI 有超大类 |
| 代码质量 | 15 | 11 | 核心模块质量很高；近期模块风格不一致，有 assert 依赖 |
| 测试 | 15 | 11 | 测试数量多、并发和故障注入强；无 CI 和覆盖率，有失败记录待核实 |
| 安全 | 10 | 7 | 凭据和日志处理得当；内置 SUPER 设计有缺陷，文档与实现不一致 |
| 硬件联调验证 | 15 | 4 | 只有 PLC 测试位和单次相机结果；没有端到端联调 |
| 部署与运维 | 10 | 6 | 安装器、备份、诊断齐全；无 CI/CD，发布与源码脱节 |
| **合计** | 100 | **66** | |

（若按“2027 届本科求职作品”的标准衡量，属于**前 5% 级别**的工程深度。但这一判断以开发者能证明自己对设计的掌握为前提。）

### 当前生产部署等级：**B. Functional MVP**

软件链路接近 C；硬件链路、剔除与产品关联、异常品处置策略未完成，因此不能评为 C。

### 最值得肯定的 5 个工程设计

1. **单事务扫描处理 + 幂等 + 提交结果未知时的对账**：同一事件重放返回原结果，同 ID 不同内容返回 409，提交结果未知时查回一次，绝不把未知结果报成 PASS（`scan_events.py:122-147,400-416`；`scan_observations.py:123-197`）。
2. **全局去重由数据库约束和 ON CONFLICT 原子决定**，并有基于 Barrier 的真实 PostgreSQL 并发测试（`scan_observations.py:181-196`；`test_scan_observations_integration.py:916`）。
3. **PLC 剔除安全链**：后端单次授权 → 进程内 at-most-once → write-ahead 在途记录 → UNCERTAIN 时持久化锁住联锁 → 人工复位且不重发；deadline 在设备线程上最后检查（`reject_dispatch.py:295-351`；`RejectDispatcher.cs:21-30`；`MxComponentRejectDriver.cs:201-381`；`RejectInterlock.cs`）。
4. **fail-closed 配置与安全边界**：环境名必填，拒绝未知变量；强制只绑定 loopback 且校验两端地址；凭据和 token 只存摘要；错误和日志不回显输入（`config.py:113-152`；`api/dependencies.py:34-64`）。
5. **以待定项和 Owner 决策管理不确定性**：未确认的规则（空白 OCR、M420 语义、时间预算）一律拒绝或禁用，不擅自假设；文档对成熟度的标注诚实（MVP 需求文档 P-xx 表；`scan_observation.py` 中的空白文本拒收；`PlcOptions.WriteBlockReason`）。

### 最需要改进的 5 个问题

1. **剔除与物理产品的关联机制缺失**（P-07/P-33/P-34，ORANGE 未实现），这是上线的头号阻碍。
2. **真实相机 + 真实 PLC（生产位）端到端联调没有做**，M420 复位语义未确认。
3. **质量层面 fail-open**：NO_READ、Fault、Unconfirmed、超时都不剔除，也没有停线策略，需要业主定义处置矩阵。
4. **工程流程**：无 CI、lint 和覆盖率；46 个文件未提交；发布包与源码不同步；巨型提交；最近有测试失败记录待核实。
5. **内置 SUPER 哈希随包分发**的安全设计，以及 README 写 HTTPS 而实际是 HTTP 的文档不一致。

### 对主要开发者能力的客观评价

现有证据显示，主要开发者能独立推进一个工业系统从需求到交付的全过程，具体包括：

- 把业主的业务语言转写成精确、可测试的合同（P-xx / Dxx、阶段合同文档）；
- 为 AI 编码代理编写高质量、带约束的任务规格，并审核其产出；
- 亲自做真实 PLC 现场调试（独立工具验证 FX5U 读写，发现梯形图计数缺陷，排查网络问题）；
- 用正式客户端在真实 PLC 测试位上完成剔除写入；
- 完成打包、安装和运维脚本的交付。

其**工程判断力和安全意识明显高于一般应届生**，尤其体现在对“已确认 ≠ 已物理剔除”“结果未知时绝不重发”这类工业语义的把握上。

不足之处：

- **大部分代码很可能由 AI 代理生成**（30 份 Codex 任务说明，约 25 天约 10 万行插入），**无法从仓库判断其独立编码能力**。
- 版本管理和 CI 纪律薄弱。
- 现场闭环尚未完成。

综合来看：这是一位**具备工业软件系统设计与集成潜力的初级工程师**，最适合工业软件、系统集成或后端方向。建议在求职中如实说明 AI 协作方式，并准备好脱离 AI 讲解和手写核心模块，以证明自己对设计的掌握。

> 本报告未对薪资水平或代码作者归属做任何推断性结论；所有“未验证”项需要通过运行全量测试和现场验收才能确认。
