# History 导出模板实施报告 — 2026-11-02

依据：完整阅读并执行 `CODEX_TASK_EXPORT_TEMPLATES_20261102.md`。已作废的 DRAFT 未作为实现依据。

## 1. 结果与操作边界

已完成模板配置、迁移 0011、按模板导出 Excel / CSV、History 模板选择与空白提醒、Settings 模板编辑器及相关测试。

- 没有 commit、push、发布或打包；旧安装包未更新。
- 保留开始时已有的未提交修改和未跟踪文件；没有 reset、stash 或批量覆盖。
- 没有访问 `C:\Dev\SmartTrackV2-RealPlcTest`，没有修改 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 没有操作真实 PLC、相机或生产数据库；没有启动真实设备驱动。
- 没有改扫描判定、剔除、计数、图片预览或 Live view 的业务逻辑。
- 没有新增依赖，`requirements.txt` 未改；不使用 `zoneinfo`。
- 本轮未编辑已有的 History 导出测试以迎合实现。那些文件在任务开始时已有的修改保留原样。

## 2. 使用与行为

### Settings → EXPORT TEMPLATES

跟随所选 Factory，提供 Standard 只读项，以及 New、Duplicate、Rename、Delete、Refresh。

- 编辑模板名称、固定 UTC 偏移、Excel / CSV 格式。
- 勾选已有核心列、固定字段或相机字段加入模板，也能提前按字段名添加。
- 同一来源能添加多次，表头不可重复；支持修改表头、上下移动、移除和预览。
- 默认 UTC+08:00、xlsx；保存带版本号，冲突提示后重新读取，不覆盖别人的修改。
- 生产运行期间允许编辑模板；这些配置不进入扫描过程。
- 页面使用仓库现有 PageSplit / PageColumn / Section；列表和表格配色随深色主题。

### History → Template → Export...

- Standard 继续走原导出路径，内容、工作表和格式不增加模板信息。
- 每个 Factory 的选择独立记在本机状态目录；无法读取偏好时用 Standard。
- 所选模板、版本、固定时区与格式显示在导出过滤说明中。
- 保存对话框跟随模板格式。CSV 的 Excel 数字显示风险有专门提示。
- 模板删除或格式变化：提示并刷新列表，不保存文件，不自动导出 Standard。重新读取时发现原选项被删，也维持未选择状态。
- 下载仍只请求一次，检查媒体类型、长度、文件签名，完整文件才移动到目标位置；失败保留原文件。
- 空白提醒解析失败不影响已成功保存的文件；有效提醒用警告色显示。

### 后端

- 新增工厂范围的模板增删改查与来源列表；生产、开发两种路由均挂载。
- `template_id` 同时纳入生产工位范围校验，其他工厂的读取、改动、删除及两种导出都被拒绝。
- Excel 可选 `template_id`；CSV 必须有 `template_id`；格式不符返回 422。History 列表继续拒绝该查询参数。
- 模板、记录数和扫描行在同一个 REPEATABLE READ / READ ONLY 事务里读取。开发环境未指定工厂时也按模板工厂过滤。
- Standard 与模板共用核心取值函数；模板字段按来源和折叠后的 name_key 取扫描快照，不读取字段当前值。
- Excel 保留数值列类型和文字安全处理；模板时间按固定偏移输出到秒。
- CSV 使用标准库、UTF-8 BOM、QUOTE_ALL 和 CRLF；公式样式文字及表头加前导单引号，不应用 OOXML 转义。
- 两种格式都完整生成到 SpooledTemporaryFile 后再返回，仍限制 100000 行。
- 空白统计仅覆盖固定字段、相机字段和 Batch；响应头列非零前十项，Excel 的 Export 表列出全部这类列的计数（包括零）及不完整追溯扫描数。

## 3. 迁移 0011

新增 `export_templates`，不改变已有扫描表。

- Factory 外键 RESTRICT；每个 Factory 的 name_key 唯一。
- 名称 NFC、长度、控制字符和首尾空白校验；保留 standard。
- 固定 UTC 偏移范围及 15 分钟步长约束。
- xlsx / csv 格式约束、版本号正数约束、有序 JSONB 列配置及列数约束。
- 新增和修改均经领域校验；修改和删除使用 expected_version。
- downgrade 只删除模板表，不修改 History；模板本身不保留历史版本。

已在本轮自建临时 PostgreSQL 集群验证 upgrade 到 0011、downgrade 到 0010、再次 upgrade 到 0011。

## 4. 本轮改动文件

| 范围 | 文件（相对仓库根目录） |
|---|---|
| 模板领域与用例，新建 | `backend/app/domain/export_templates.py`、`backend/app/application/export_templates.py`、`backend/app/application/template_export.py` |
| API，新建 | `backend/app/api/export_templates.py` |
| API 接线与范围 | `backend/app/api/history.py`、`backend/app/api/station_auth.py`、`backend/app/main.py` |
| 共用导出取值 | `backend/app/application/history_export.py` |
| 数据模型与迁移 | `backend/app/infrastructure/models.py`、新建 `backend/migrations/versions/0011_export_templates.py` |
| 后端测试 | 新建 `backend/tests/test_export_templates.py`、`backend/tests/test_export_templates_integration.py`；更新 `backend/tests/test_migrations.py` 的 head / 表 / 默认值断言，`backend/tests/database_support.py` 加入清理表清单 |
| 客户端领域，新建 | `client/SmartTrack.ClientCore/History/ExportTemplates.cs`、`ExportBlankNotice.cs` |
| 客户端 API 与下载 | `client/SmartTrack.ClientCore/Api/FakeScanApiClient.cs`、`HistoryExportClient.cs`；`client/SmartTrack.ClientCore/History/HistoryQuery.cs` |
| 界面 | 新建 `client/SmartTrack.Client/ExportTemplatesView.cs`；修改 `HistoryView.cs`、`MainForm.cs`、`Program.cs` |
| 客户端测试，新建 | `tests/SmartTrack.ClientCore.Tests/ExportTemplateTests.cs` |
| 文档 | `README.md`、本报告、同目录 `export_templates_evidence_20261102/` 的验证日志与截图 |

以上是本轮触及文件，不代表 git status 中所有已有改动均由本轮产生。

## 5. 验证结果

| 组别 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| 后端模板单元 / 集成 + History 单元 + 迁移检查 | 239 | 0 | 0 |
| 原有 `test_history_export_integration.py`，未改测试 | 17 | 0 | 0 |
| 客户端模板 / History / StationApiClient 相关测试 | 138 | 0 | 17 |
| 离线 UI 冒烟断言 | 11 | 0 | 0 |

客户端正式项目构建：**0 警告、0 错误**。

后端两组共 256 个不同测试通过；原有导出集成组含 100000 行测试，耗时约 6 分钟。FastAPI 测试客户端有一条现有 Starlette/httpx 弃用警告，未新增依赖处理它。

收尾将 Standard 的 Event ID 单元格也改为读取已抽出的共用取值（值不变），整理路由缩进及迁移断言注释后，额外重跑模板领域 / 原有 Excel 单元 / 迁移离线组：116 通过、0 失败。该组与上表重复，不累加计数。

客户端新增 24 个用例，覆盖校验、排序、重复来源 / 表头、Unicode、工厂偏好隔离、CRUD JSON / 204 删除、下载路径、CSV 媒体类型与 BOM、不落盘、删除 / 格式变化不重试，以及空白提醒。17 个跳过项是相关 History / Console 接受测试中的数据库条件测试；本轮没有给客户端配置数据库或启动测试后端。

后端补充覆盖 SIRIM 九列表头、序列号与 OCR 重复取 barcode、中文 / 逗号 / 引号 / 换行、CSV 表头和值公式防护、Excel / CSV 逐格一致、偏移跨日、数值单元格、缺失字段、不完整追溯计数、禁用字段与目录来源隔离、空白排序 / 编码 / more、生产范围和迁移回退。

主要命令：

```powershell
# 工作目录 backend；仅此命令进程配置本轮临时集群 URL，并设置 environment=test
.\.venv\Scripts\python.exe -m pytest tests/test_export_templates.py tests/test_export_templates_integration.py tests/test_history_export.py tests/test_history.py tests/test_migrations.py -q --tb=short
.\.venv\Scripts\python.exe -m pytest tests/test_history_export_integration.py -q --tb=short

# 工作目录仓库根；没有给客户端设置数据库 URL
.\.dotnet\dotnet.exe test tests/SmartTrack.ClientCore.Tests/SmartTrack.ClientCore.Tests.csproj --no-restore --filter "FullyQualifiedName~ExportTemplateTests|FullyQualifiedName~History|FullyQualifiedName~StationApiClientTests" -nologo -v:q
.\.dotnet\dotnet.exe build client/SmartTrack.Client/SmartTrack.Client.csproj --no-restore -nologo -v:q -p:BaseOutputPath="<本轮临时目录>\build\" -p:NuGetAudit=false
```

UI 验证使用仓库外临时 WinForms 检查程序直接构造这两页；所有 API 均为内存 HttpMessageHandler，没有 Socket、设备驱动或数据库。验证复制 Standard 核心列、调整顺序、预览、保存一次、响应反序列化、History 选项、时区说明、没有查询时不能导出、模板删除不回退、删除提示及无 UI 线程异常。截图已实际打开检查。

证据目录：`docs/operations/export_templates_evidence_20261102/`。`templates-editor.png` 和 `history-templates.png` 是本轮离线页面截图，不是客户现场数据。

## 6. 数据库边界与清理

- 自建临时集群：`C:\Users\25795\AppData\Local\Temp\stv2-templates-20261102-9f82\pgdata`，仅监听 127.0.0.1 的临时端口。
- 测试库：`smarttrack_templates_test`；测试角色：非超级用户 `smarttrack_test_user`。
- 使用前确认数据库和角色，public 表数为 0；所有集成测试仍经过仓库的受保护 fixture。
- 使用后再次确认 `current_database() = smarttrack_templates_test`、`current_user = smarttrack_test_user`、`current_schema() = public`，表清单为空、表数为 0，alembic_version 同样不存在。
- 临时集群已用 pg_ctl 正常停止，未保留运行中的测试数据库服务。
- 自动审批策略拦截了随后删除本轮临时集群目录的命令，未返回更具体原因；没有改用其他方式绕过。已清空应用表、已停止的临时集群目录仍保留。正式服务和任何正式库均未碰。

## 7. 复查修正与差异说明

已修正 History 刷新覆盖模板说明 / 按钮状态、重复模板仍显示选中 Standard、异步保存期间列表切换、已删除模板重新读取后静默回退，以及新页列表深色配色等问题。

补充测试最初有一处夹具 SQL 把 JSON 中的冒号误识别为绑定参数；改用参数化 JSON 后重跑通过。该问题属于测试夹具，不是导出数据处理。

没有未处理的功能偏离。两个细节明确如下：

1. 复制 Standard 时复制其 16 个核心来源，不复制动态 Batch 列或 Fields 汇总列。界面明确提示；Standard 原项本身仍只读且走旧路径，模板按任务要求不带 Fields 汇总。
2. Excel 的空白计数只对规定的 fixed / camera / batch 列逐项列出，包括零；响应头仍只报有空白的前十项。

## 8. 未验证项与交接

- 尚未由客户确认真实 SIRIM 表头、列顺序及实际字段映射；示例只验证文档给定表头和合成值。
- 尚未在已安装的客户软件中手动操作保存对话框、确认删除和并发编辑提示，或用实际 Microsoft Excel 打开客户导出文件。工作簿内容用 openpyxl 读取验证，CSV 用标准库读取验证。
- UI 冒烟未覆盖所有分辨率 / 缩放组合；页面超出可见高度的编辑内容使用现有滚动容器。
- 没有跑全量回归，没有重新制作或安装 exe；旧安装包仍不含本轮功能。
- 真实 PLC / 相机、现场扫描链和正式数据库迁移均未验证，也不在本任务操作范围。

下一步先由 Owner 手动检查 Settings → EXPORT TEMPLATES 和 History 导出，确认客户表格要求；打包另行授权后进行。
