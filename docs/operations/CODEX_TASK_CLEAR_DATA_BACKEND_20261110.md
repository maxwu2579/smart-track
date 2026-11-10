# Codex 任务：SUPER 清空生产数据（后端）— 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。背景见 `docs/operations/REQ_LESCHACO_SAP_DN_SFTP_20261106.md` 第 10 节第 2 条。

**为什么要做：** 调试时扫过的真实产品，正式生产时会被判成 DUPLICATE，所以上线前要能清空。V2 现在只有 `backup` 和 `restore`。

这次只做后端：一个只有 SUPER 能调用的接口。它先自动备份，再在一个事务里删除这个工厂的全部扫描数据。客户端页面是下一个任务。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端。
- **这是"扫描数据只增不删"的唯一例外。**
  - 只有这个接口可以删。
  - `models.py` 里写着 *never updated or deleted* 的 docstring 要补一句：例外是 `app/application/production_data.py`。
  - 不要放宽任何约束，也不要改外键的 `ondelete`。
- **操作记录（`audit_events`）、产品、Barcode Profile、设置、账号、授权、导出模板、`history_setting_changes` 一律不删。**
- 新迁移只在确实需要时才加。预计不需要。
- 风格与 `app/api/accounts.py`、`app/application/accounts.py` 一致，加上类型标注和 docstring。
- **不跑全量测试**，只跑第 5 节。

## 1. 接口 `POST /api/v1/factories/{factory_id}/production-data/clear`

- 新文件：`app/api/production_data.py`、`app/application/production_data.py`。挂载方式与其他业务路由器相同（生产环境：`require_station_scope` + `require_route_role`）。
- **只有 SUPER：** 在路由上加 `require_user("SUPER")`。FACTORY_ADMIN 和 OPERATOR 返回 403，没登录返回 401。
- 请求体，extra forbid：
  - `confirm_factory_code`：必须等于这个工厂的 code（大小写完全一致），否则返回 422 `confirmation_mismatch`，什么都不做；
  - `include_batches`：bool，默认 false。
- 生产环境里工厂必须是工位所在的工厂，否则返回 404，和 `audit` 的做法相同。

## 2. 先备份

- 用 `app/ops/backup.py` 的 `create_backup`，备份到 `<instance root>/backups/<UTC 时间>-before-clear`。
- **`serve` 已经持有 `operation_lock`**，`create_backup` 本身不加锁，所以服务进程可以直接调用。不要再加一次锁。
- 服务进程现在拿不到 `Instance`。要在 `cmd_serve` 创建 app 时把它传进去，例如放在 `app.state`。`pg_bin` 和 `cmd_backup` 一样，用默认的 `tools_directory(None)`。
- **备份失败就不删**，返回 503 `backup_failed`，不写操作记录以外的东西。
- 开发和测试环境里没有 Instance。允许通过依赖注入换一个假的备份函数；测试里用假的。默认没有备份函数时返回 503，**不能悄悄跳过备份**。
- 备份是同步的，可能要几十秒，这可以接受。在 docstring 里写明这一点。

## 3. 删除（一个事务）

先检查。这个工厂只要有一个 Reject Request 处于 `PENDING` 或 `DISPATCHING`，就返回 409 `reject_in_progress`，什么都不删（这时 Console 可能还在生产）。

选出这个工厂的全部事件：`event_receipts.product_id → products.factory_id`。然后按外键顺序删除：
1. `global_barcodes`：`first_source_event_id` 在这批事件里的。
2. `reject_requests`、`scan_history`。
3. `batch_field_catalog`：这个工厂所有批次的行（它引用 `event_receipts`）。
4. `scan_decisions`，再删 `event_receipts`。
5. 只有 `include_batches` 为 true 时：
   - 删 `batch_products`，再删 `batches`；
   - 如果有 BATCH 范围的 `custom_fields` 引用这些批次，返回 409 `batch_fields_exist`，整个事务回滚。界面上本来就不能建这种字段。

**别的工厂的数据一行都不能动。** `global_barcodes` 没有工厂列，只能按事件筛选。

成功后，在同一个事务里写一条操作记录：
- 用 `record_audit`，action 是 `production_data_cleared`；
- details 写各表删除的行数（整数）、`include_batches`，以及备份文件夹的名字（只写名字，不写完整路径）。

返回 200：`{"deleted": {<表名>: <行数>, ...}, "backup": "<文件夹名>"}`。

## 4. 客户端以后会用到的

- 操作记录的显示文字等客户端任务再加，这次不做。
- 后端的 `_SCHEMAS` 不用改：这条记录是服务端自己写的，不是客户端报告的。

## 5. 验证（只做这些）

新增 `tests/test_production_data_integration.py`，最多 7 个测试，用生产模式的 app 和假的备份函数，参照 `test_audit_integration.py`：
- FACTORY_ADMIN 返回 403；`confirm_factory_code` 不对返回 422；两种情况都没有删任何东西。
- 两个工厂都有扫描，清空工厂 A 以后：A 的扫描表都是空的，B 一行不少，`audit_events` 一行不少，还多了一条 `production_data_cleared`。
- 清空后，同一个条码在 A 再扫一次，结果**不是** DUPLICATE。
- 有 `PENDING` 的 Reject Request 时返回 409，没有删任何东西。
- 备份函数抛异常时返回 503，没有删任何东西。
- `include_batches=true` 时批次被删，产品还在；为 false 时批次还在。

只跑这个测试文件，以及 `tests/test_audit_integration.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，用后端 `.venv` 的 Python，和之前相同。

## 6. 报告

简短回复：
- 改了哪些文件、测试结果；
- Instance 是怎样传进服务进程的；
- 有没有我漏掉的、引用扫描表或批次的表。
