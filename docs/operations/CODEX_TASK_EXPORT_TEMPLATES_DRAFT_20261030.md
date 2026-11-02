# Codex 任务（草稿，待 Owner 确认后发出）：History Excel 导出模板 — 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。Owner 决定：不同客户要的表格不一样，Excel 导出增加**可选的导出模板**：选哪些列、什么顺序、表头叫什么、时间用本地还是 UTC。现有完整导出保留为不可修改的 `Standard` 模板。

> 发出前由 Claude 复核：与当时代码（诊断包、图片配对等任务完成后）是否冲突；迁移编号是否仍为下一个。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 数据库只用受保护测试库 `smarttrack_integration_test` 或自建临时集群；用前确认为空，用后确认清理。
- 不操作真实 PLC / 相机；不改判定逻辑；不改现有 `Standard` 导出的内容和格式（现有导出测试必须保持通过）。
- 代码风格与仓库一致；界面英文；只跑相关测试。

## 1. 现状

- Excel 由后端生成：`backend/app/application/history_export.py`（`CORE_HEADERS`、按 Batch 视图的字段列、`About` 工作表、公式注入防护 `excel_text`、单元格上限、10 万行上限、时间为 UTC 文本）。
- 客户端：`client/SmartTrack.Client/HistoryView.cs` 的 `Export Excel…`，`client/SmartTrack.ClientCore/Api/HistoryExportClient.cs`。

## 2. 模板模型

- 新表（迁移 `00xx_export_templates`，接在当时 head 之后）：按 **Factory** 归属；字段：id、factory_id、name（1–64 字符，同一工厂内唯一，不区分大小写比较 ASCII）、time_zone（`local` / `utc`；`local` 使用导出电脑传来的 IANA 或 Windows 时区标识，后端校验）、columns（有序列表）、version、created/updated 时间。修改时保存为新版本或乐观并发（与项目现有固定字段的做法一致）。
- 列定义：`source` + `header`：
  - `source` 取值：现有每个核心列的稳定键（`recorded_at`、`captured_at`、`factory`、`product`、`product_name`、`batch`、`barcode`、`camera_score`、`camera_count`、`score_threshold`、`expected_count`、`profile_version`、`result`、`reasons`、`reject_status`、`event_id`）；固定字段 `fixed:<name_key>`；相机字段 `camera:<name_key>`；
  - `header`：1–128 个字符，允许空格、`/`、`.`、括号、中文等任意可打印字符；仍经过 `excel_text` 防公式注入；同一模板内表头不重复；
  - 至少 1 列、最多 64 列。
- `Standard` 不存库，是代码内置、不可编辑的模板（即现有导出）。

## 3. 导出

- 导出 API 增加可选参数 `template_id`；不传 = `Standard`（行为与现在完全一致）。
- 用模板时：
  - 只输出模板里的列，按模板顺序，第一行是模板表头；
  - 时间按模板时区输出，格式 `yyyy-MM-dd HH:mm:ss`（本地时区时 About 页注明时区）；
  - 固定字段/相机字段列：该扫描没有这个字段时留空（不是 `—`）；
  - 不输出 `Fields (CAMERA / FIXED)` 汇总列和 Event ID，除非模板里选了 `event_id`；
  - `About` 工作表保留，增加"模板名称和版本"；
  - 过滤条件、行数上限、公式注入防护、单元格长度上限与现在一致。

## 4. 客户端

- History 页 `Export Excel…` 旁增加 `Template` 下拉框（`Standard` + 当前工厂的模板），记住上次选择（每台电脑本地）。
- 模板管理：Settings 下新增子页 `EXPORT TEMPLATES`（或放在 History 页的 `Manage templates…`，二选一并说明理由）：
  - 列表：新建、复制、改名、删除（删除需确认）；
  - 编辑：可用列清单（核心列 + 当前工厂已出现过的 FIXED / CAMERA 字段名）→ 勾选、上移下移、填写表头；时区选择；`Preview headers` 显示第一行效果；
  - 保存失败 / 版本冲突给出明确提示；
  - 生产运行中允许编辑模板（只影响导出，不影响扫描）。

## 5. 测试

- 后端：模板 CRUD 与校验（名称、表头、列数、未知 source、重复表头）；导出列顺序与表头、时区换算（含跨日）、缺失字段留空、公式注入防护仍生效、`Standard` 输出与改动前逐字节/逐单元格一致（用现有测试）。
- 迁移：upgrade / downgrade 在测试库验证，结束清理。
- 客户端：模板编辑器逻辑（排序、校验）单元测试；构建 0 警告 0 错误。

## 6. 报告

改动文件、迁移内容、测试结果、未验证项（例如真实客户表头的确认）。
