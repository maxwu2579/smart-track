# Codex 任务：操作记录接口（后端，登录第 3 步 · 3c）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md` 的“管理操作一直记录”一条。

已有：
- `audit_events` 表（迁移 0012）。
- `app/application/accounts.py` 的 `record_audit`（登录、账号变更、开关变更已经在写）。
- `require_route_role`。
- `optional_scan_operator`：可选会话，查不到不报错。

3a、3b 还没 commit。这一步只做后端：
- 客户端报告的操作要能写进记录：开始生产、停止生产、相机和 PLC 等本地设置变更。
- 管理员要能查看记录。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端、迁移文件（不用新迁移）。
- `audit_events` 只插入，不更新、不删除。
- **报告接口不能要求登录：** 没登录时也能按 STOP，这一条也要记下来，记录人为空。
- 记录里绝不出现密码、令牌、工位凭据。
- 风格与 `app/api/accounts.py`、`app/application/accounts.py` 一致，加上类型标注和 docstring。
- **不跑全量测试**，只跑第 4 节。

## 1. 报告接口 `POST /api/v1/audit-events`

- 新文件：`app/api/audit.py`、`app/application/audit.py`。
- 请求体，extra forbid：
  - `action`：只接受 `production_started`、`production_stopped`、`settings_changed`，其他值返回 422 `invalid_audit_event`。
  - `factory_id`：uuid。
  - `details`：对象，最多 10 个键；键名符合 `^[a-z][a-z0-9_]{0,31}$`；值只能是字符串（≤ 200 字符，NFC，不含控制字符）、整数、布尔或 null。超出范围返回 422。
- **记录人：** 用 `optional_scan_operator` 的同一种做法读可选请求头 `X-SmartTrack-Session`。有效就记成那个人，否则为空。为空时 `actor_username` 也是空，不要写成 `management-command`。
- **工厂：**
  - 生产环境里，`factory_id` 必须等于工位所在的工厂，否则返回 404。
  - 开发和测试环境里，工厂必须存在，否则返回 404。
- 成功返回 204。
- **挂载：** 生产环境和 `accounts.router` 一样，只加 `require_station_scope`，不加 `require_route_role`；开发和测试环境只限 loopback。
  - 这个路由和下面的查看路由分成两个 `APIRouter`。

## 2. 查看接口 `GET /api/v1/factories/{factory_id}/audit-events`

- 放在另一个路由器里，挂载方式与其他业务路由器相同（生产环境：`require_station_scope` + `require_route_role`）。
- **只有 SUPER 和 FACTORY_ADMIN 能看。** `require_route_role` 对 GET 默认是所有已登录用户都能看，所以在路由上再加 `require_user("SUPER", "FACTORY_ADMIN")`，或者在 `_ROUTE_RULES` 里加一条 `admin` 规则。选一种，在报告里说明。
- 查询参数（全部可选）：`occurred_from`、`occurred_to`、`action`、`limit`（1–500，默认 200）、`before`（翻页游标，上一页最后一条的 `occurred_at` + `id`，格式自己定，要能防篡改或至少严格校验）。
- 只返回这个工厂的记录（`factory_id` 等于这个工厂），按 `occurred_at` 降序、`id` 降序排列。
- 每条返回：`id`、`occurred_at`、`action`、`actor_username`、`target_type`、`target_id`、`target_username`（`target_type == "user"` 时联表取当前用户名，否则为 null）、`details`。
- 响应：`{"items": [...], "next": <游标或 null>}`。
- **SUPER 账号本身的变更**（工厂为空）不出现在工厂列表里。这是对的，工厂不应该看到。

## 3. 不要做的

- 不给现有的产品、批次、Fixed Fields、导出模板的修改加记录（它们已经有版本历史，以后再考虑）。
- 不做客户端。

## 4. 验证（只做这些）

- 新增 `tests/test_audit_integration.py`，最多 6 个测试（生产模式 app，参照 `test_accounts_integration.py` 的辅助函数）：
  - 不带会话 `POST production_stopped`：返回 204，记录人为空。
  - 带操作员会话 `POST production_started`：记录人是这个操作员。
  - 不在白名单里的 action、`details` 太大或含不允许的值：返回 422，没有写入。
  - `factory_id` 和工位不符：返回 404。
  - OPERATOR `GET` 返回 403；FACTORY_ADMIN 能看到本工厂的登录、开关变更、报告的记录，并且翻页正确（limit=2）。
  - 返回的任何一条记录里都没有密码或令牌（用 3a、第 1 步测试里同样的检查方法）。
- 只跑：`tests/test_audit_integration.py`、`tests/test_accounts_integration.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 5. 报告

简短回复：改了哪些文件、测试结果、第 2 节的权限选了哪种做法、游标格式。
