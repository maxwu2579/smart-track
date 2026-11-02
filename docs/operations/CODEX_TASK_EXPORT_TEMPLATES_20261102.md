# Codex 任务：History Excel 导出模板 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。Owner 决定：不同客户要的表格不一样，导出增加**可选的导出模板**：选哪些列、什么顺序、表头叫什么、时间用哪个时区、文件是 Excel 还是 CSV。导出后提示哪些列有空白。现有完整导出保留为内置、不可修改的 `Standard` 模板。

本文件由 Claude 按 2026-11-02 的代码复核，取代 `CODEX_TASK_EXPORT_TEMPLATES_DRAFT_20261030.md`（草稿不用改）。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 数据库只用受保护测试库 `smarttrack_integration_test` 或自建临时集群；用前确认为空，用后确认清理。
- 不操作真实 PLC / 相机；不改判定逻辑；不改 `Standard` 导出的内容和格式。现有导出测试不许为了通过而修改。
- 不新增依赖（`requirements.txt` 不变，不用 `zoneinfo`，见第 2 节）。
- 代码风格与仓库一致；界面英文；只跑相关测试。

## 1. 现状

- Excel 由后端生成：`backend/app/application/history_export.py`（`CORE_HEADERS`、`scan_row`、`header_row`、第二个工作表名为 `Export`、`text_cell` / `excel_text` 防公式注入、10 万行上限、时间为 UTC 文本）。
- 路由：`backend/app/api/history.py`。查询参数由 `_strict(...)` 严格校验，导出用 `_FILTER_PARAMETERS`。
- 迁移：当前 head 是 `0010`，新迁移是 `0011`。`backend/tests/test_migrations.py` 写死了 head，需要相应更新。
- 生产环境路由在 `backend/app/main.py` 里逐个挂载，并经过 `station_auth.require_station_scope`；开发环境是另一条分支。
- 客户端：`client/SmartTrack.Client/HistoryView.cs` 的 `Export Excel...`，`client/SmartTrack.ClientCore/Api/HistoryExportClient.cs`；`SettingsView` 用分页标签组织子页面；`FixedFieldsView` 是"跟随所选 Factory 的配置页"的现成写法。

## 2. 模板模型

新表 `export_templates`（迁移 `0011_export_templates`，模型放 `backend/app/infrastructure/models.py`）：

- `id`、`factory_id`（外键，RESTRICT）、`name`、`name_key`、`utc_offset_minutes`、`file_format`、`columns`（JSONB，有序列表）、`version_number`、`created_at`、`updated_at`。
- `file_format`：`xlsx` 或 `csv`，默认 `xlsx`，数据库加 CHECK 约束。`Standard` 永远是 `xlsx`。
- `name`：1–64 字符，NFC，无控制字符，首尾无空格。`name_key` 用 `app.domain.camera_fields.name_key` 折叠；`(factory_id, name_key)` 唯一。`standard` 这个 key 保留，不许使用。
- `utc_offset_minutes`：-720 到 840，且是 15 的倍数。时间不用 IANA 名称也不用导出电脑的时区：后端跑在 Windows 上时 `zoneinfo` 没有时区库，而且同一模板在不同电脑上必须导出同样的时间。马来西亚 UTC+8 没有夏令时。
- 修改用乐观并发：请求带 `expected_version`，不一致返回 409，与 `custom_fields` 的 `StaleVersionError` 一致。不保留历史版本。
- 可以硬删除（扫描记录不引用模板），删除也带 `expected_version`。

`columns` 每项 `{ "source": ..., "header": ... }`：

- `source` 取值：
  - 核心列键：`recorded_at`、`captured_at`、`factory`、`product`、`product_name`、`batch`、`barcode`、`camera_score`、`camera_count`、`score_threshold`、`expected_count`、`profile_version`、`result`、`reasons`、`reject_status`、`event_id`（前 15 个与 `CORE_HEADERS` 一一对应）。
  - `fixed:<name_key>`：必须是合法固定字段名（`is_valid_fixed_field_name`，NFC）且已折叠。
  - `camera:<name_key>`：必须符合相机字段名规则且已折叠。
- `header`：1–128 字符，NFC，无控制字符，首尾无空格；允许空格、`/`、`.`、括号、中文等。
- 同一模板内表头不能重复；**同一 `source` 可以出现多次**（SIRIM 表里序列号和 OCR 是同一个值）。
- 至少 1 列，最多 64 列。
- `Standard` 不存库，就是现有导出，代码不走模板分支。

## 3. API

新文件 `backend/app/api/export_templates.py`，用例放 `backend/app/application/export_templates.py`，写法参照 `custom_fields`：

- `GET /factories/{factory_id}/export-templates`
- `POST /factories/{factory_id}/export-templates`
- `GET /export-templates/{template_id}`
- `PUT /export-templates/{template_id}`（带 `expected_version`）
- `DELETE /export-templates/{template_id}?expected_version=n`
- `GET /factories/{factory_id}/export-template-sources`：返回核心列键，以及该工厂已知的字段名。FIXED 来自 `custom_fields`（含已停用）和 `batch_field_catalog`，CAMERA 来自 `batch_field_catalog`（经 `batches.factory_id` 限定工厂）。去重后返回 `source`、`name_key`、显示名。

**必须同时做这两件事，否则模板在生产环境用不了或跨工厂泄露：**

1. 在 `backend/app/main.py` 的生产环境路由循环和开发环境分支里都挂上新路由。
2. 在 `backend/app/api/station_auth.py` 的 `require_station_scope` 的 `checks` 里加 `("template_id", ExportTemplate)`。路径参数和查询参数统一叫 `template_id`。

## 4. 导出

`GET /history/scans/export.xlsx` 增加可选的 `template_id`（UUID）：

- 新建 `_EXPORT_PARAMETERS = _FILTER_PARAMETERS | {"template_id"}` 给导出用；`GET /history/scans` 仍然拒绝这个参数。
- 不传 = `Standard`，行为与现在完全一致，工作表内容不增不减。
- 传了 `template_id`：
  - 在同一个 REPEATABLE READ 事务里读模板。不存在，或模板的 `factory_id` 与 `filters.factory_id` 不一致，都返回 404 `export_template_not_found`。
  - `filters.factory_id` 为空时（开发环境）用模板的工厂过滤，不跨工厂导出。
  - 不用 Batch 固定列：`history._scan(row, ())`，字段值从 `scan.other_fields` 按 `(source, name_key(name))` 查。
  - 只输出模板里的列，按模板顺序，第一行是模板表头，表头经 `text_cell`。
  - 时间用 `utc_offset_minutes` 换算，格式 `yyyy-MM-dd HH:mm:ss`，不带毫秒。
  - 固定/相机字段列：该扫描没有这个字段时留空（空字符串，不是 `—`）。
  - 单元格类型与 Standard 相同：`camera_count`、`expected_count`、`profile_version` 是数字，其余是文本；`text_cell` 的防公式注入和 `excel_text` 的长度上限不变。不要复制 `scan_row` 的取值逻辑，抽一个共用的取值函数，保证 Standard 输出不变。
  - 不输出 `Fields (CAMERA / FIXED)` 汇总列。
  - `Export` 工作表保留，并且只在模板导出时增加：`Template`（名称）、`Template version`、`Time zone`（如 `UTC+08:00`）、`Scans with incomplete traceability`（`camera_field_issues` 非空的扫描数，因为模板没有汇总列，这个提示不能丢）。
- 过滤条件、10 万行上限、`export_too_large` 不变。文件名不变（不把模板名放进 HTTP 头）。
- 模板的 `file_format` 是 `csv` 时，这个 `.xlsx` 路由返回 422 `export_template_format_mismatch`。

### 4.1 CSV

新路由 `GET /history/scans/export.csv`，`template_id` 必填，参数校验、过滤条件、事务、行数上限、工厂范围都与 4 节相同。模板的 `file_format` 是 `xlsx` 时返回 422 `export_template_format_mismatch`。`Standard` 没有 CSV。

- 取值与 Excel 走同一个函数，CSV 和 Excel 只有写文件这一步不同。
- 用标准库 `csv`：全部字段加引号（`QUOTE_ALL`），换行 `\r\n`，编码 UTF-8 带 BOM（否则 Excel 打开中文会乱码）。写到 `SpooledTemporaryFile`，内存不随行数增长；写完再发送，出错时不发半个文件。
- 响应：`text/csv; charset=utf-8`，文件名 `.csv`，`Content-Length`、`Cache-Control`、`X-SmartTrack-Export-Rows` 等与 Excel 相同。
- **防公式注入要单独做**：CSV 没有 `quotePrefix`。文本以 `= + - @`、TAB、CR、LF 开头时，在前面加 `'`，表头也一样。不要用 `excel_text`：`_xHHHH_` 转义只属于 xlsx，放进 CSV 就成了乱码。超过 `EXCEL_CELL_MAX` 的值同样拒绝，不截断。
- CSV 没有第二个工作表，模板名、时区等只在客户端界面显示。

### 4.2 空白提醒

Excel 和 CSV 都统计，只统计**有值才算正常**的列：`fixed:*`、`camera:*`、`batch`。`reasons`、`reject_status`、NO_READ 的 `barcode` 空白是正常情况，不算。

- 响应头 `X-SmartTrack-Export-Blanks`：百分号编码的 JSON，`{"columns":[{"header":"BRAND","blank":120}],"more":0}`。只列有空白的列，按空白行数从多到少，最多 10 列，其余计入 `more`。没有空白时不发这个头。必须编码：表头可能是中文，HTTP 头不能直接放。
- Excel 模板导出时，`Export` 工作表再列出每一列的空白行数（不受 10 列限制）。
- 空白不阻止导出，文件照常生成。

## 5. 客户端（界面英文）

### History 页

- `Export Excel...` 旁边加 `Template` 下拉框：`Standard` + 当前工厂的模板。工厂变化、切换到本页时重新读取。
- 记住上次选择：每台电脑、每个 Factory 一份，存到 `%LOCALAPPDATA%\SmartTrackV2\state\` 下（与 `ProfileSaveGuard` 同目录）。读不到就用 `Standard`。
- 导出时带 `template_id`；`_exportFiltersLabel` 显示所选模板。
- 模板已被删除：开发环境返回 404，**生产环境 `require_station_scope` 对不存在的 id 返回范围错误**，两种都要处理：提示 `This template no longer exists`，刷新下拉框，不保存文件，不自动改用 `Standard`。收到 `export_template_format_mismatch` 时同样刷新下拉框并提示重新导出。
- 保存对话框跟随所选模板的格式：标题、`Filter`、`DefaultExt`、默认文件名都用 `.xlsx` 或 `.csv`。按钮文字改成 `Export...`（`Export Excel...` 只说得对一半）。
- `HistoryExportClient` 现在写死了 xlsx，要按格式分支：路由（`HistoryQuery.ExportPath()`）、媒体类型、文件开头检查。xlsx 仍查 ZIP 签名；CSV 查 `text/csv` 和 UTF-8 BOM（`EF BB BF`）。其余的安全行为不变：临时文件、`Content-Length` 校验、一次移动、只发一次、不自动重试。把写死 `Excel workbook` 的提示改成与格式相符。
- 空白提醒：解析 `X-SmartTrack-Export-Blanks`，保存成功后在 `_exportStateLabel` 用警告色显示，例如 `Saved 1,200 recorded scan(s). Blank cells: BRAND 120, MODEL 120.`，`more` 大于 0 时加 `and 3 more column(s)`。这个头解析失败时不影响保存结果。
- CSV 用 Excel 打开时长数字可能显示成科学计数法（如 EAN-13），开头的 0 也可能丢失，文件本身是对的。选中 CSV 模板时在下拉框旁显示一行说明。

### Settings 新增标签 `EXPORT TEMPLATES`

放 Settings 而不是 History 页：模板是配置，History 页要保持简洁。写法参照 `FixedFieldsView`，跟随所选 Factory。

- 列表：New、Duplicate、Rename、Delete（删除要确认）。
- 编辑：
  - 可用列来自 `export-template-sources`，勾选加入，Move up / Move down，填写表头；同一列可加两次。
  - `Add field by name`：手动输入 FIXED 或 CAMERA 字段名（模板要能在字段第一次出现前建好），客户端按同样规则校验。
  - 时区下拉框，显示 `UTC+08:00` 这样的文字，默认 `UTC+08:00`。
  - 文件格式下拉框：`Excel (.xlsx)`、`CSV (.csv)`，默认 Excel。
  - `Preview headers` 显示第一行效果。
- 保存失败给出明确提示；版本冲突时提示已被别处修改，并重新读取，不覆盖。
- 生产运行中允许编辑模板（只影响导出，不影响扫描），不要加上固定字段那种运行中锁定。

## 6. 测试

后端：

- 模板增删改查与校验：名称、`standard` 保留、表头、列数、未知 `source`、重复表头、同一 `source` 多次、偏移量范围、过期 `expected_version`。
- 导出：列顺序与表头、时区换算（含跨日）、缺失字段留空、数字列类型、公式注入防护仍生效、`Export` 表的新增行、`incomplete traceability` 计数。
- 一个 SIRIM 示例：表头 `DATETIME`、`SIRIM SERIAL NO. (Max 12 characters) (No space or dash)`、`BATCH NO. (Max 200 characters)`、`BRAND/TRADEMARK (Max 1024 characters) (as per licence)`、`MODEL (Max 1500 characters) (as per licence)`、`TYPE (Max 1500 characters) (as per licence)`、`RATING (Max 600 characters) (as per licence)`、`PACK SIZE (Max 1500 characters)`、`OCR`，其中序列号和 OCR 都取 `barcode`，品牌等取固定字段。
- CSV：BOM、`\r\n`、全部加引号、中文、值里有逗号 / 引号 / 换行；公式防护（值和表头都测），且不出现 `_xHHHH_`；同一模板的 CSV 和 Excel 内容逐单元格一致（公式防护的 `'` 除外）；路由与 `file_format` 不符时 422；`.csv` 路由缺 `template_id` 被拒绝。
- 空白提醒：固定字段缺失的行数正确；PASS 的 `reasons` 空白不计入；超过 10 列时 `more` 正确；中文表头编码后能还原；没有空白时没有这个头；`Standard` 导出没有这个头。
- 生产环境范围：别的工厂的模板读、改、删、导出（Excel 和 CSV）都被拒绝；`template_id` 经 `require_station_scope` 校验。
- `GET /history/scans?template_id=...` 被拒绝。
- `Standard`：现有导出测试不改动全部通过；另加一条断言不传 `template_id` 时 `Export` 表没有模板行。
- 迁移：`test_migrations.py` 更新 head 为 `0011`；upgrade / downgrade 在测试库验证，结束清理。

客户端：模板编辑器逻辑（排序、校验、重复表头）、导出 URL 带 `template_id`、CSV 的媒体类型和 BOM 检查（错的内容不落盘）、xlsx 现有检查不变、空白提醒解析和显示文字的单元测试；构建 0 警告 0 错误。

## 7. 文档与报告

- `README.md` 的 History 导出说明加上 `template_id`、`export.csv` 和 `X-SmartTrack-Export-Blanks`。
- 报告：改动文件、迁移内容、测试结果、未验证项（例如真实客户表头的确认）、与本文件不一致的地方及原因。写到 `docs/operations/CODEX_EXPORT_TEMPLATES_REPORT_20261102.md`。
