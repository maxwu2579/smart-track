# Codex 任务：SAP → DN 对照表和 CSV 导入（后端）— 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/REQ_LESCHACO_SAP_DN_SFTP_20261106.md` 的第 2、5、6 节。

**背景：** 客户的 EDI 系统用 SFTP 把拣货单 CSV 传到工控机上的一个文件夹。V2 和 SFTP 服务器在同一台电脑上，所以**后端直接读本机文件夹**：不做 SFTP 客户端，也不存 SFTP 密码。

这次只做后端：
- 对照表；
- 定时导入；
- 管理命令；
- 一个只读的查询接口。

页面、手动修改、扫纸箱、导出都是以后的任务。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端。
- 新迁移 `0015`，接在 `0014_license.py` 后面，要能 downgrade。
- **文件夹路径只能用管理命令设置**，接口不能设置或修改路径。
- **导入失败不能影响生产：** 导入线程里的任何异常都只记日志和状态，不能让 `serve` 退出。
- 日志里不写 CSV 的内容（客户名称属于业务数据），只写文件名、行数和错误类型。
- 风格与现有的 `app/application/*.py`、`app/ops/cli.py` 一致，加上类型标注和 docstring。
- **不跑全量测试**，只跑第 6 节。

## 1. 数据表（迁移 0015）

`sap_mappings`：
- 字段：`factory_id`（FK factories, RESTRICT）、`sap_code`、`dn_number`、`customer`、`source`（`IMPORT` 或 `MANUAL`，这次只写 `IMPORT`）、`source_file`（文件名，可以为空）、`updated_at`；
- 主键是 (`factory_id`, `sap_code`)；
- `sap_code` 必须是 `^[0-9]{6}$`，用 CHECK 约束。纸箱条码的前 6 位就是 SAP，Product code 也直接填 SAP。

`sap_import_settings`，每个工厂最多一行：
- 设置：`factory_id`（主键）、`enabled`、`incoming_folder`、`processed_folder`、`failed_folder`；
- 状态：`last_poll_at`、`last_success_at`、`last_error`（固定的错误代码，不写文件内容）、`last_file`。

再更新 `tests/test_database_integration.py` 里的迁移表名单和 head，参照 0014 的做法。

## 2. 读 CSV 的规则（`app/domain/sap_mapping.py`，纯函数，要有单元测试）

- **编码：** UTF-8，可以带 BOM，不是 UTF-8 就拒绝。文件最大 5 MB，最多 10 000 行数据。
- **表头：** 去掉两端空白后不区分大小写，必须正好是 `SAP`、`DN NUMBER`、`CUSTOMER` 三列，顺序也一样。
- **每一行：**
  - SAP：去掉两端空白后是 6 位数字；
  - DN：1–64 个字符；
  - Customer：1–200 个字符；
  - 三项都不能含控制字符，都要 NFC；
  - 空行跳过。
- **同一个文件里同一个 SAP 出现多次：** 值完全相同就算一行；DN 或客户不同就**整个文件不收**。
- **结果：** 要么是全部合法的行，要么是一个错误。错误包括固定的错误代码，以及第几行出错。

## 3. 定时导入（`app/application/sap_import.py`）

- `serve` 启动后开一个后台线程（daemon），每 60 秒检查一次所有 `enabled` 的工厂。
  - 退出时，在 `lifespan` 的 finally 里通知线程停止。
  - 开发和测试环境默认不启动线程；测试直接调用"扫一次"的函数。
- **只处理 `incoming_folder` 第一层的 `*.csv`**，不区分大小写，按修改时间从旧到新处理。别的文件不碰。
- **防止读到还没传完的文件：** 同一个文件要在**连续两次检查**里大小和修改时间都没变，才去读。
  - 把上一次看到的大小和修改时间记在内存里就够了。
  - 重启后要多等一轮，这可以接受。
- **一个文件放在一个事务里：**
  - 每一行按 (`factory_id`, `sap_code`) upsert，新值覆盖旧值；
  - 写一条操作记录：`record_audit`，action 是 `sap_mappings_imported`，details 是 `{"file": 文件名, "rows": 行数}`，记录人为空。
- **移动文件：**
  - 事务提交后，把文件移到 `processed_folder`。同名文件已经存在时，在文件名后面加 `-<UTC 时间>`，不覆盖。
  - 文件不合格时，移到 `failed_folder`，并在旁边写一个 `<文件名>.error.txt`，内容是错误代码和行号，不写原文。
  - 写一条操作记录 `sap_mappings_rejected`，details 是 `{"file": 文件名, "error": 错误代码, "line": 行号}`。
- **文件夹不存在或没有权限时：** 只更新 `last_error`，下一轮再试，不抛出去。
- **移动失败时**（例如文件被别的程序占用）：数据已经导入了，记下 `last_error`，下一轮再试移动。不能因为重新读一遍就重复写操作记录：要记住已经导入过的文件，用文件名、大小和修改时间来判断。

## 4. 管理命令（`app/ops/cli.py`）

- `sap-import --factory-code F01 --folder <incoming 的绝对路径> [--processed <路径>] [--failed <路径>]`
  - 默认的 processed 和 failed 是 incoming 旁边的同级文件夹 `processed`、`failed`；
  - 三个文件夹都必须已经存在，不自动创建；
  - 设置好后 `enabled=true`，打印 `OK`。
- `sap-import --factory-code F01 --off`：关掉导入，保留路径。
- `sap-import-status`：每个工厂打印一行，包括开关、三个路径、最后检查时间、最后成功时间、最后错误、对照表行数。
- 在文件开头的命令列表里加上这两条。
- `deploy/same-machine/Manage-SmartTrack.ps1` 的 ValidateSet 也加上这两条，参照 `account-list` 的写法。

## 5. 查询接口 `GET /api/v1/factories/{factory_id}/sap-mappings`

- 挂载方式与其他业务路由器相同；所有已登录的用户都能看（GET 的默认规则）。
- 查询参数：
  - `q`：可选。SAP 按前缀匹配，DN 和客户不区分大小写、包含即可；
  - `limit`：1–500，默认 200；
  - `offset`：≥ 0。
- 按 `sap_code` 排序。
- 返回 `{"items": [{sap_code, dn_number, customer, source, source_file, updated_at}], "total": n}`。
- 再加一个 `GET /api/v1/factories/{factory_id}/sap-import-status`，返回第 1 节的状态字段，但**不返回文件夹路径**。

## 6. 验证（只做这些）

- `tests/test_sap_mapping.py`（纯函数，不用数据库）：
  - 合法文件；
  - 带 BOM；
  - 表头不对；
  - SAP 不是 6 位；
  - 同一个 SAP 对应不同 DN 时整个文件不收；
  - 完全相同的重复行算一行；
  - 空行；
  - 超过行数上限。
- `tests/test_sap_import_integration.py`，最多 6 个测试，用 `tmp_path` 建三个文件夹：
  - 文件第一次检查不读，第二次才读；
  - 读完移到 `processed`，对照表有数据，有一条操作记录；
  - 第二个文件覆盖同一个 SAP；
  - 不合格的文件移到 `failed`，有 `.error.txt`，对照表不变；
  - 文件夹不存在时只记 `last_error`；
  - 查询接口的 `q` 能用，不同工厂互相看不到。
- `tests/test_database_integration.py` 里与迁移有关的测试。
- 只跑这三个文件。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，用后端 `.venv` 的 Python，和之前相同。

## 7. 报告

简短回复：
- 改了哪些文件、测试结果；
- 后台线程怎样启动、怎样停止；
- Windows 上移动文件时遇到文件被占用怎么处理。
