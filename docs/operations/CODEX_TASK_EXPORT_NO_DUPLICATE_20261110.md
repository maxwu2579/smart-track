# Codex 任务：自动导出中断后不重复导出（方案 A）— 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。

你在上一轮验收里复现了一个问题：文件已经移进 `outgoing`，并且被 Seeburger 取走了，但还没来得及记为 DELIVERED，程序就中断了。恢复时，暂存文件夹和 `outgoing` 里都找不到这个文件，现在的代码会把这些记录重新导出一次，于是 Seeburger 收到重复的数据。

**Owner 决定用方案 A：** 暂存文件夹里已经没有这个文件，就当作已送达，不再重新导出。

依据：暂存文件只会因为后端自己把它移进 `outgoing` 而离开暂存文件夹。暂存文件夹在实例目录里，平时没有人会动它。代价是：如果有人手动删了暂存文件，这批记录会漏导出。这个代价 Owner 已经接受。

## 0. 硬性限制

- 不要 commit、push 或打包；保留所有未提交的修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`%LOCALAPPDATA%\SmartTrackV2-Acceptance` 和已有的测试实例。
- 只改下面列出的地方，不改别的导出行为：
  - 只导出 CSV；
  - 文件名固定；
  - 写入暂存文件夹后整个移进 `outgoing`；
  - 导出失败不影响生产；
  - 不删除 `outgoing` 里的文件。
- 测试数据库里如果已经有表，不要手动删，停下来报告。

## 1. 先停掉上一轮的测试后端

你上一轮开的 `tests.fake_backend_server` 和测试客户端（`SmartTrack.Client.exe --test-bench`）**还在运行**，测试后端占着测试库，pytest 会拒绝启动。

- **先问 Owner：** 前台的界面检查做完了没有。Owner 确认做完以后再停。
- 测试后端用它自己的 `stop` 命令停（往 stdin 写 `stop`，它会自己清理建过的表），不要直接杀进程。
- 测试客户端正常关闭。

## 2. 改动（`backend/app/application/sap_export.py`）

`_settle_staged` 处理 STAGED 记录时：

| 情况 | 处理 |
|---|---|
| 暂存文件夹里**还有**这个文件 | 照现在的做法：移进 `outgoing`，记为 DELIVERED |
| 暂存文件夹里**没有**这个文件（不管 `outgoing` 里有没有） | 直接记为 DELIVERED，**不移动，不重新导出**。写一条 warning 日志，只写文件名：`Staged SAP export file is no longer in staging; treated as delivered` |

另外两处：

- 删掉"两处都没有就忘掉记录、重新导出"的分支。
- 改模块开头 docstring 里描述恢复的那一段，写明新规则和代价（手动删除暂存文件时会漏导出）。

## 3. 测试（`backend/tests/test_sap_export_integration.py`）

- 把 `test_a_lost_staged_file_is_exported_again_and_a_present_one_is_delivered` 改成新的规则：暂存文件不见了，结果是 DELIVERED，`outgoing` 里不会出现第二个文件，`sap_exported_scans` 里的行还在。
- 新增一个测试，复现上一轮的场景：
  1. 文件移进 `outgoing` 后，在记为 DELIVERED 之前模拟中断；
  2. 把 `outgoing` 里的文件删掉，模拟 Seeburger 已经取走；
  3. 再跑一轮，确认没有重新导出，状态变为 DELIVERED。
- 保留并跑通 `test_the_fake_scan_endpoint_records_the_carton_digits`。这个测试是 Claude 刚加的，因为 Fake 扫描接口现在也接收 `carton_extra`，还没跑过。

## 4. 文档

`docs/operations/GUIDE_SAP_SFTP_INSTALL_20261110.md` 第 4 节里"后台在写入和移动之间停掉，下次启动会补上，不会重复也不会漏"这一句改成：

> 不会重复导出。只有在有人手动删掉暂存文件夹里的文件时，那一批记录才会漏导出，所以不要动暂存文件夹。

## 5. 验证（只跑这些）

- `backend\.venv\Scripts\python.exe -m pytest -q tests/test_sap_export_integration.py tests/test_production_data_integration.py`
- 环境变量和之前一样：`STV2_TEST_DATABASE_URL=postgresql+psycopg://smarttrack_test_user@127.0.0.1:5432/smarttrack_integration_test`、`SMARTTRACK_ENVIRONMENT=test`，只在当前会话里设。
- 不用跑全量。客户端不受这次改动影响，不用编译也不用测。

## 6. 报告

简短回复：

- 改了哪些文件；
- 测试结果，失败要贴出输出；
- 测试后端和测试客户端是不是已经正常停掉、测试库是不是空的。
