# Codex 任务：History 和导出加 Operator（后端，登录第 3 步 · 3b）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。3a 已经完成（还没 commit）：
- 迁移 `0013` 给 `scan_history` 加了 `operator_user_id`、`operator_username`。
- 给 `factories` 加了 `record_operator` 开关。
- 开关打开时，扫描会写入当时登录的用户名。

这一步只做后端：让 History 查询、标准导出、导出模板都能读出这个值。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端、迁移文件。
- 不改扫描、判定、剔除的逻辑。
- 现有导出文件的格式，在开关没有打开时**完全不变**：列、顺序、表头都一样。
- 风格与周围代码一致（`app/application/history.py`、`history_export.py`、`template_export.py`、`domain/export_templates.py`）。
- **不跑全量测试**，只跑第 4 节。

## 1. History 查询

- `app/application/history.py` 的行数据加一个字段 `operator: str | None`，取 `ScanHistory.operator_username`。
- `app/api/history.py` 的响应模型加 `operator: str | None`。
- 用来检查返回字段集合的现有测试，把 `operator` 加进去。

## 2. 标准导出（xlsx 和 csv，`app/application/history_export.py`）

- **只有在本次导出涉及的工厂里，至少有一个 `record_operator` 为 true 时**，才加一列 `Operator`。
  - 涉及的工厂：查询的 `factory_id`，也就是工位所在的工厂。
  - 开发和测试环境没有工厂范围，导出可能跨多个工厂：只要其中任意一个打开了开关就加这一列。
- 位置：紧跟在 `Reject Request Status` 后面，在动态字段列之前。
- 没有值的单元格用现有的缺失标记 `MISSING`（`—`）。
- 这一列也要走现有的公式和特殊字符转义，与其他文本列相同。
- 开关在导出开始时读一次。导出过程中改了开关，不影响这次导出。

## 3. 导出模板（`domain/export_templates.py`、`application/export_templates.py`、`application/template_export.py`）

- `CORE_SOURCES` 加 `"operator"`。它不是数字列，所以不加进 `NUMERIC_SOURCES`。
- `GET /factories/{id}/export-template-sources` 会多列出 `operator`，显示名称为 `Operator`。显示名称照现有核心来源的写法来定：如果现有来源的显示名就是键名，这里也保持一致，并在报告里说明。
- 模板导出时 `operator` 列的值：
  - 有值时就是用户名。
  - 没有值时是空字符串，与其他可选来源一样。
  - 不受工厂开关影响：模板里放了这一列，就一直输出。
- `standard.core_values(scan)` 里加 `operator`，让模板导出能取到它。

## 4. 验证（只做这些）

- 新增最多 5 个测试，放在现有的 History 和导出测试文件里，用测试库：
  - History 查询行里有 `operator`：有值的行是用户名，没有值的行是 `null`。
  - 开关关闭时，标准 xlsx 的表头与改动前完全一样，没有 `Operator`。
  - 开关打开时，标准 csv 的表头在 `Reject Request Status` 后面有 `Operator`；有值的行是用户名，没有值的行是 `—`。
  - 模板来源里有 `operator`。模板导出里带 `operator` 列时，有值输出用户名，没有值输出空。
- 只跑实际改过的测试文件，再加 `tests/test_history_export.py`、`tests/test_export_templates_integration.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 5. 报告

简短回复：
- 改了哪些文件、测试结果。
- `Operator` 这一列的显示名称最后怎么定的。
- 客户端解析 History 行的地方会不会因为多了 `operator` 字段出错（只检查、不改）。
