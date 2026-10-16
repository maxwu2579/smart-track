# Owner 人工验证清单（冻结 / 打标签前必做）

**INTERNAL FAKE DEMO — CANDIDATE — NOT PRODUCTION READY**

逐项执行并记录 通过 / 失败 / 备注。任何一项失败：不得打稳定标签。请保留 `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\run\logs\` 与 `%LOCALAPPDATA%\SmartTrackV2\logs\`。

## A. 包与安装

1. 双击 `Verify-DEMO.cmd`：显示包名、源提交（与 `RELEASE_MANIFEST.json` 及 Git 提交一致），`Package files verified`、`SHA256SUMS.txt matches`。
2. 双击 `Setup-DEMO.cmd`，输入 PostgreSQL 管理员账号密码：出现 `created role` / `created database`、迁移、`loaded approved synthetic data: {...PASS: 2, RED: 4, NO_READ: 1}`、`Setup complete`。
3. 再次运行 `Setup-DEMO.cmd`：显示 `re-keyed existing Demo role`、`reusing existing Demo database`、`existing Demo data kept`，无错误。
4. 在 psql / pgAdmin 中（管理员）确认：`smarttrack_fakedemo_user` 的 `rolsuper/rolcreatedb/rolcreaterole` 均为 false；其他数据库（开发库、`smarttrack_integration_test`）未被改动。
5. 运行 `Verify-DEMO.cmd -CheckDatabase`（在 cmd 中：`Verify-DEMO.cmd -CheckDatabase`）：`OK database=smarttrack_fakedemo ... schema=0008 tables=14`。

## B. 启动与安全拒绝

6. 双击 `Start-DEMO.cmd`：依次出现包校验、身份与结构校验 `[OK]`、`Backend healthy, database ready, Fake endpoints mounted`、`Client started`；客户端窗口显示 FAKE MODE，后端状态 REACHABLE。
7. 演示运行中再次双击 `Start-DEMO.cmd`：被拒绝（already running），原客户端不受影响。
8. 演示运行中双击 `Reset-DEMO.cmd` 与 `Setup-DEMO.cmd`：均被拒绝。
9. 直接双击 `client\SmartTrack.Client.exe`：显示配置无效并退出（不会连接任何后端）。
10. （可选）停止 PostgreSQL 服务后运行 `Start-DEMO.cmd`：显示 `REFUSED ... cannot be reached`，未启动后端与客户端；之后恢复服务。

## C. 演示功能（按 README_ZH.md 第 5 节）

11. Product Profiles / Batches / Fixed Fields 页可看到合成数据。
12. Production Console：选择 `DEMO-P100` + `DEMO-B2026-001` → Lock Batch → Start Production。
13. 依次扫描：PASS、LOW_SCORE、COUNT_TOO_SHORT、DUPLICATE、NO_READ、Camera line；结果颜色与原因正确，RED 有剔除请求状态。
14. FakePLC 选择 Failure / Timeout 后扫描一个 RED：状态为 DISPATCH_FAILED / UNCERTAIN，出现在 Reject Warnings，且不会重发。
15. History：过滤 Batch / Product / Result、Search、Load more；CAMERA: / FIXED: 列可见。
16. Export Excel...：保存文件，用 Excel 打开，行数与查询一致，均为文本单元格。
17. 连续操作至少 15 分钟（多次切换页签、重复 Search/Export），**观察是否出现 0xC0000005 崩溃**；如出现，按 KNOWN_LIMITATIONS.md 记录。

## D. 停止与重置

18. 关闭客户端窗口：Start 窗口显示 `client was closed normally`、`Demo backend stopped`；`127.0.0.1:18080` 不再监听。
19. 再次 Start，然后从另一个窗口双击 `Stop-DEMO.cmd`：客户端关闭、后端停止、`No database was changed`。数据仍在（再次 Start 后 History 可见刚才的扫描）。
20. 停止后双击 `Reset-DEMO.cmd`，输入错误短语：显示 `Cancelled. Nothing was changed.`
21. 再次 `Reset-DEMO.cmd`，输入 `RESET smarttrack_fakedemo`：`Demo tables emptied`、`approved synthetic data restored`；Start 后 History 只剩 7 条种子扫描。
22. 确认重置前的客户端状态已移至 `reset-backups\`。

## E. 结论

23. 记录：Windows 版本、PostgreSQL 版本、Python 版本、包名（RELEASE_MANIFEST.json 的 package）、每项结果、是否发生崩溃。
24. 全部通过且无崩溃 → 由 Owner 决定是否批准冻结 / 打标签。**本包不是生产版本。**
