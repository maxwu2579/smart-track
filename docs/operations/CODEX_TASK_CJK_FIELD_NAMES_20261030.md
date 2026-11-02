# Codex 任务：固定字段（Fixed Fields）标题允许中文 — 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。Owner 已确认下面的规则（第 2 节），按它实现，不要自行放宽或收紧。

## 0. 硬性限制

- 不要 commit / push / 打包 / 改版本号；保留所有已有的未提交修改和未跟踪文件。
- 不要操作真实 PLC，不要启动带 `Plc__Mode=MxComponent` 的客户端，不要运行 `SmartTrackV2-PlcBench*` 工具。
- 数据库：**只允许**使用受保护的一次性测试库 `smarttrack_integration_test`（角色 `smarttrack_test_user`，密码在 pgpass，不得写入任何文件或输出），或你自己用 `initdb` 新建、用完删除的临时集群。**禁止**使用 `.env` 中配置的库、演示库、`SmartTrackV2-PostgreSQL` 服务里的任何库。运行集成测试前确认测试库为空；测试结束后确认已清理（不要留下表）。
- 只改实现本任务所必需的代码；发现其它问题先报告，不要顺手重构。
- **不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`**（Owner 的 demo 测试版本，含 `app-20261029`、启动脚本和 `runs\`、`state\`）。也不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`（demo 的全链路测试在引用它）。

## 1. 现状（已核实）

固定字段名和相机字段名共用同一条规则：ASCII 字母开头，只含 `A-Za-z0-9_.-`，1–64 个字符。

- 后端规则：`backend/app/domain/camera_fields.py`（`_NAME`、`is_valid_name`、`name_key`），被 `backend/app/domain/custom_fields.py` 和 `backend/app/application/custom_fields.py` 使用。
- **数据库约束也强制 ASCII**：
  - `backend/migrations/versions/0007_custom_fixed_fields.py`：`_NAME_CHECKS` 中的 `name_syntax`（`(name COLLATE "C") ~ '^[A-Za-z][A-Za-z0-9_.-]{0,63}$'`），以及 `name_key = lower(name COLLATE "C")`、保留名检查等，用在 `_checks(table)` 涉及的每张表上（请逐一核对是哪些表，包括扫描时保存的固定字段快照表）。
  - `backend/migrations/versions/0006_camera_fields_batch_catalogue.py`：`batch_field_catalog.display_name` 的同类 CHECK（该表按 `source` 区分 CAMERA / FIXED）。
- 客户端：`client/SmartTrack.Client/FixedFieldsView.cs`（界面提示文字），`client/SmartTrack.ClientCore/Production/FixedFieldEditor.cs`（如有本地校验）。
- History 列（`backend/app/application/history.py`，按 `(source, name_key)` 分列）和 Excel 导出会显示字段名。

## 2. 新规则（只针对固定字段名；相机字段名完全不变）

1. 输入先做 Unicode **NFC** 规范化，存储和比较都用规范化后的值。
2. 允许的字符：
   - 中文汉字：U+4E00–U+9FFF（CJK 统一汉字）和 U+3400–U+4DBF（扩展 A）；
   - ASCII 字母 `A-Z a-z`、数字 `0-9`、`_`、`-`、`.`。
3. **第一个字符**必须是 ASCII 字母或汉字（不能以数字或 `_ - .` 开头）。
4. 长度 1–32 个字符（按 Unicode 码点计）。
5. **不允许**：任何空白（含全角空格 U+3000）、控制字符、全角 ASCII（U+FF01–U+FF5E，例如 `Ｃｕｓｔｏｍｅｒ`、`１２３`）、中文标点（`，。：；` 等）、表情符号及其他任何字符。
6. 唯一性：`name_key` 仍只把 ASCII `A-Z` 折叠为 `a-z`，汉字原样比较（`Customer` = `customer`；`客户` ≠ `客戶`）。同一目标、已启用字段中名字唯一（沿用现有部分唯一索引）。
7. 保留名不变：现有的保留名（`OCR`、`Score`、`Count` 及 0007 中 `name_key NOT IN (...)` 列出的名字）仍然不能用作固定字段名。
8. 相机字段（CAMERA）名称规则、长度、所有相机相关 CHECK **一律不改**。

## 3. 需要做的事

1. **后端领域规则**：为固定字段新增独立的名字校验（例如 `custom_fields.py` 中的 `is_valid_fixed_field_name` 与 `normalise_fixed_field_name`），按第 2 节实现；`application/custom_fields.py` 添加和改名时使用它；错误消息不重复输入值（与现有风格一致），并说明允许的字符。
2. **数据库迁移 `0010`**（新文件，接在当前 head `0009` 之后）：
   - 把固定字段相关表的 `name_syntax` CHECK 换成与第 2 节等价的规则（PostgreSQL 正则；注意 `COLLATE "C"` 下按码点比较；长度 1–32）；
   - `batch_field_catalog.display_name`：`source = 'CAMERA'` 保持原 ASCII 规则，`source = 'FIXED'` 使用新规则；
   - `name_key = lower(name COLLATE "C")` 的一致性约束保留，并确认对汉字成立（C 排序规则下 `lower` 只影响 ASCII）；
   - **downgrade**：若存在任何不符合旧 ASCII 规则的固定字段名，拒绝降级并给出明确信息；否则恢复旧约束。
3. **History / Excel**：确认中文字段名作为列标题正确显示和导出（Excel 中仍为文本单元格），按 `name_key` 分列逻辑对中文名正确。
4. **客户端**：更新 Fixed Fields 页的提示文字（英文界面），例如 `Name: Chinese characters, letters, digits, _ - . (1–32, starting with a letter or Chinese character; no spaces)`；客户端如有本地名字校验，按新规则同步，不要比后端更严或更松。
5. **文档**：README 与 `docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md` 中关于字段名的段落补充"固定字段名允许中文（Owner 决定 2026-10-30），相机字段名不变"，并注明迁移 0010。

## 4. 测试（只跑相关的）

- 后端单元测试：
  - 接受：`客户`、`Customer`、`订单号_1`、`客户.名称`、`A`、32 个字符的名字；
  - 拒绝：空、`1客户`、`_x`、`客 户`（空格）、`客户\u3000`、`Ｃustomer`（全角）、`客户，名`、表情、33 个字符、保留名（大小写不同也拒绝）、控制字符；
  - NFC：组合形式输入被规范化后存储，和预组合形式算同一个名字；
  - 唯一性：`Customer` 与 `customer` 冲突；`客户` 重复冲突；
  - 相机字段名：中文仍被拒绝（回归）。
- 迁移测试（在受保护测试库或临时集群上）：`upgrade head` 成功；插入中文名成功；有中文名时 `downgrade` 到 0009 被拒绝；无中文名时降级成功并恢复旧约束；结束后清理。
- 相关现有测试：`backend` 中 custom fields / history / export / migrations 相关测试；客户端 `FixedFieldsTests`、`FixedFieldAddRulesTests`、`HistoryTests`、`HistoryExportTests`。
- 客户端 `SmartTrack.Client` 构建 0 警告 0 错误。

命令参考：后端 `cd backend; .\.venv\Scripts\python.exe -m pytest <相关测试>`（集成测试需要 `SMARTTRACK_ENVIRONMENT=test` 和 `STV2_TEST_DATABASE_URL` 指向受保护测试库）；客户端 `.\.dotnet\dotnet.exe test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj --filter ...`。

## 5. 报告

1. 改动的文件清单和每处改动的目的；
2. 迁移 0010 的完整约束内容（upgrade / downgrade）；
3. 各组测试通过 / 失败 / 跳过数，失败附输出；
4. 使用了哪个数据库（测试库或临时集群），以及结束后确认已清理；
5. 未验证项（例如：已安装电脑的实际升级、界面目视检查）。
