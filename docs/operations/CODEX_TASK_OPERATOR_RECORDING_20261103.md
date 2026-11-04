# Codex 任务：扫描记录带操作员（后端，登录第 3 步 · 3a）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`。第 1、2 步已经完成并 commit（`86176ba`），其中包括：
- 账号、会话：`app/api/accounts.py`、`app/application/accounts.py`。
- `require_route_role`：生产环境的业务接口要求登录。

这一步只做后端：
- 每个工厂一个“扫描记录带操作员”开关。
- 开关打开时，History 记录里写上当时登录的人。

History 查询和导出里显示 Operator 列是下一步（3b），这一步不做。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端。
- **扫描永远不能因为登录状态被拒绝或变慢出错：**
  - 没有会话、会话无效、会话属于别的工位：扫描照常处理，只是不记操作员。
  - 查会话时出现 `AccountError`：当作没有操作员。
- 同一个事件重发（replay）时返回第一次记下的结果，不重新判断操作员。
- 风格与周围代码一致；日志用 `extra={"fields": ...}`，不写令牌。
- **不跑全量测试**，只跑第 5 节。

## 1. 数据库（迁移 `0013_operator_recording.py`，down_revision `0012`）

- `factories` 加一列：`record_operator` boolean，not null，默认 false。
- `scan_history` 加两列，都可为空：
  - `operator_user_id`：uuid，FK `user_accounts.id`，ondelete RESTRICT。
  - `operator_username`：varchar(64)，存当时的用户名快照，账号以后改名也不影响。
- 同步更新：
  - `infrastructure/models.py`，ScanHistory 的 docstring 里加一句说明。
  - `tests/test_migrations.py` 的 head 和计数。
  - `tests/test_export_templates_integration.py` 里断言迁移版本的那一行。
  - `packaging/same_machine/build.py` 里两处写死的 head：`0012` 改为 `0013`。

## 2. 开关接口（新文件 `app/api/factory_settings.py` + `app/application/factory_settings.py`）

- `GET /api/v1/factories/{factory_id}/operator-recording` → `{"enabled": bool}`。
- `PUT /api/v1/factories/{factory_id}/operator-recording`，body `{"enabled": bool}`（extra forbid）→ `{"enabled": bool}`。
- **挂载照 `main.py` 里其他业务路由器：**
  - 生产环境：`require_station_scope` + `require_route_role`。这样 GET 所有已登录用户都能调用，PUT 只有 SUPER / FACTORY_ADMIN 能调用，不用另外写规则。
  - 开发和测试环境：只限 loopback。
- 工厂不存在时返回 404，错误码照现有做法。
- **PUT 写一条操作记录（同一个事务）：**
  - action `setting_changed`，details `{"setting": "record_operator", "enabled": true|false}`。
  - 记录人取 `request.state.user`（生产环境由 `require_route_role` 设置）。开发和测试环境没有登录要求，没有用户时 actor 为空。
  - 写法复用 `app/application/accounts.py` 的 `_audit`：把它改名成公开的 `record_audit`，或者移到一个小的共用函数里，不要复制一份。
  - 值没有变化时不写记录。

## 3. 扫描时记下操作员

- **`app/api/station_api.py` 的 `POST /scan-events`：**
  - 读可选请求头 `X-SmartTrack-Session`。
  - 有请求头时，用 `accounts.current_user(database, token, station)` 取用户；出现 `AccountError` 当作没有。
  - 把结果作为新的关键字参数 `operator=(user_id, username) | None` 传给 `scan_events.process_scan_event`。
- **`app/api/internal_fake_scan_events.py` 的 `POST /scan-events`（开发和测试用）：** 同样读这个请求头，用 `station=None` 调用 `current_user`。测试版要能看到这个功能。
- **`app/application/scan_events.py`：**
  - `process_scan_event`、`process_in_transaction` 加 `operator` 关键字参数，默认 None。`_reconcile` 不需要它。
  - 写 `ScanHistory` 时，在同一个事务里读产品所属工厂的 `record_operator`。只有为 true 并且 `operator` 不为空时，才写入两列。
  - History 关闭时本来就不写 `ScanHistory`，保持不变。
  - **不要把操作员放进事件指纹（fingerprint）**：同一个事件由别人重发时，仍然是同一个事件。

## 4. 不要做的

- History 查询、导出、导出模板来源都不加 Operator（3b）。
- 不做客户端，不做操作记录查看接口。

## 5. 验证（只做这些）

- 在 `tests/test_accounts_integration.py` 新增最多 5 个测试：
  - 开关默认 false。OPERATOR 用 PUT 修改返回 403；FACTORY_ADMIN 修改成功，并且写了一条 `setting_changed` 记录。
  - 开关打开、带有效会话扫描：History 行写了用户名和用户 id。
  - 开关打开、不带会话，或者带无效令牌扫描：扫描成功（201），两列为空。
  - 开关关闭、带会话扫描：两列为空。
  - 同一个事件换一个用户的会话重发：返回 200，第一次记下的操作员不变。
- 只跑：`tests/test_accounts_integration.py`、`tests/test_migrations.py`、`tests/test_stations_integration.py`，以及第 1 节改过的 `tests/test_export_templates_integration.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 6. 报告

简短回复：改了哪些文件、测试结果、没做的部分。
