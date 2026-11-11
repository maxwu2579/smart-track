# Codex 任务：自动导出默认用 History 的格式，模板可选 — 2026-11-11

工作目录：`C:\Dev\SmartTrackV2`。

## 背景

自动导出到 `outgoing`（`backend/app/application/sap_export.py`）现在**必须**选一个 CSV 导出模板：`sap-export --template <名称>`，列由模板决定。

**Owner 2026-11-11 决定：** 默认按 History 的格式导出，不用先建模板。要自定义时仍然可以用模板。

## 0. 硬性限制

- 不要 commit、push 或打包；保留所有未提交的修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`%LOCALAPPDATA%\SmartTrackV2-Acceptance` 和已有的测试实例，不要运行 `setup`。
- 不改导出的其他行为：
  - 只导出 CSV；
  - 文件名固定；
  - 先写暂存文件夹，再整个移进 `outgoing`；
  - 每条记录只导出一次（方案 A）；
  - 导出失败不影响生产；
  - 不删除 `outgoing` 里的文件。
- **不改** History 页面和 History 手动导出（.xlsx）。
- 测试数据库里如果已经有表，**不要手动删**，停下来报告。Owner 可能还开着一个手动测试用的测试后端，这时先问 Owner。

## 1. 要做成

| `sap-export` 的写法 | 列 |
|---|---|
| 不带 `--template` | **History 格式**（第 2 节） |
| 带 `--template <名称>` | 和现在一样，用这个 CSV 模板 |

- 已经设成模板的工厂，再运行一次不带 `--template` 的 `sap-export`，就改回 History 格式。
- 用模板时，模板后来被删掉或改成 Excel：和现在一样报 `template_missing` / `template_not_csv`，不导出。**不要**悄悄改用 History 格式，否则发给客户的列会不声不响地变掉。
- 所以要另外记住"用哪种列"，不能只靠 `template_id` 是不是空的（删除模板时 `template_id` 会被 `SET NULL`）。在 `sap_export_settings` 加一列，例如 `columns_from`，取值 `history` 或 `template`。新建迁移 `0018`，不要改 `0017`。

## 2. History 格式的定义

和 History 手动导出（`backend/app/application/history_export.py`）的列**一样**，但是写成 CSV：

- 表头和每个值的写法照 `header_row`、`core_values`、`scan_row`；相机字段和固定字段的列按这个批次固定下来的列（`history._columns`）；最后是汇总列和 Event ID。
- **时间用本地时间，不用 UTC（Owner 2026-11-11）。** Recorded 和 Captured 两列按导出设置的时差换算，格式仍是 `yyyy-MM-dd HH:mm:ss.fff`。表头写明时差，例如 `Recorded (UTC+08:00)`、`Captured (UTC+08:00)`。History 手动导出（.xlsx）**保持 UTC 不变**。
- **另外加上 SAP、DN、Customer、Carton extra 四列。** History 的 .xlsx 导出里没有这四列，但 History 页面有，这里要有。位置跟 History 页面的列顺序一致（`client/SmartTrack.ClientCore/History/HistoryColumnLayout.cs`）。
- 除了上面两列时间的表头，其余表头文字和 History 导出一样。
- 写 CSV 用 `template_export.csv_text` 防公式注入，编码和换行跟现在的模板导出一样。
- 尽量复用 `history_export.py` 里的函数，不要复制一份；需要的话把"一行有哪些值"抽成一个不依赖 openpyxl 的函数，两边共用。

## 3. 其他要改的地方

- `cli.py`：`--template` 改成可选，帮助文字写明不带时用 History 格式。`sap-export-status` 显示 `columns history UTC+08:00` 或 `template <名称>`。
- **时差设置：** `sap-export` 加 `--utc-offset-minutes N`，只在 History 格式下使用，默认 `480`（UTC+8，马来西亚），和导出模板的默认值一样，范围也照模板的校验。存进 `sap_export_settings`（同一个 `0018` 迁移）。History 格式时，**文件名里的时间**也用这个时差；用模板时照旧，用模板自己的时差。
- 状态接口和客户端 **SETTINGS › SAP MAPPINGS** 的导出状态：用 History 格式时显示 `History format`。只改显示文字，`client/SmartTrack.Client/SapMappingsView.cs` 约第 334 行。
- `sap_export.py` 开头的 docstring 写明两种列。

## 4. 测试（`backend/tests/test_sap_export_integration.py`）

- 不带模板设置导出：Unlock 后的文件表头 = History 导出的表头加四列 SAP 列（两列时间的表头带时差），值和 History 导出同一条记录的值一致，四列 SAP 有值。
- 时间：默认时差下，UTC `08:00` 的记录在文件里是 `16:00`，文件名里的时间也是本地时间；用 `--utc-offset-minutes 0` 时和 History 导出完全一样。
- 有相机或固定字段的批次：这些列出现在文件里，和 History 导出一致。
- 从模板改回 History 格式，再从 History 格式改成模板，都生效。
- 用模板时把模板删掉：报 `template_missing`，不导出，**不会**改用 History 格式。
- 迁移测试（`tests/test_migrations.py`）里加上 `0018`。

## 5. 文档

- `docs/operations/GUIDE_SAP_SFTP_INSTALL_20261110.md` 第 6 节：默认不用建模板，直接 `sap-export --factory-code F01 --folder ...\outgoing`；要自定义列再建 CSV 模板，加 `--template`。第 3 节脚本最后打印的命令也一起改（`deploy/sftp/Setup-SapFolders.ps1` 第 7 步）。
- `docs/operations/REQ_LESCHACO_SAP_DN_SFTP_20261106.md` 第 8 节"有哪些列"一行：默认 History 格式，可选模板。
- `docs/operations/CUSTOMER_MANUAL_20261105.html` 第 11.4 节：导出文件默认和 History 导出的列一样，另外加 SAP、DN、Customer、Carton extra；时间是本地时间（默认 UTC+8），History 手动导出仍是 UTC。
- 安装说明第 6 节也写上 `--utc-offset-minutes`，默认 480。

## 6. 验证（只跑这些）

- 环境变量只在当前会话里设：`STV2_TEST_DATABASE_URL=postgresql+psycopg://smarttrack_test_user@127.0.0.1:5432/smarttrack_integration_test`、`SMARTTRACK_ENVIRONMENT=test`。用 `backend\.venv\Scripts\python.exe`，在 PowerShell 里运行。
- `python -m pytest -q tests/test_sap_export_integration.py tests/test_history_export.py tests/test_migrations.py tests/test_production_data_integration.py`
- 客户端只改了一行显示：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe build client\SmartTrack.Client\SmartTrack.Client.csproj`，0 警告。不用截图。

## 7. 报告

简短回复：

- 改了哪些文件；
- 测试和编译结果，失败要贴出输出；
- 一个 History 格式导出文件的表头（一行）；
- 测试库是不是空的。
