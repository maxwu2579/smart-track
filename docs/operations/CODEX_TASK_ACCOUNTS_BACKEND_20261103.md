# Codex 任务：后端账号与登录（登录第 1 步）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`，这里只做其中第 1 步。本文件由 Claude 按 2026-11-03 的代码复核（迁移 head 为 `0011`）。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`C:\Dev\SmartTrackV2-packages`。
- **这一步不改客户端，不给现有路由加登录要求**（第 2 步再做）。现有接口和测试的行为必须不变。
- 风格与现有后端一致：分层为 `domain` / `application` / `api` / `infrastructure/models.py` / 迁移；错误码和 `error_response` 的用法照现有模块；日志用 `extra={"fields": ...}`。
- **密码、会话令牌、密码哈希绝不写进日志、错误信息、响应（登录响应里的令牌除外）或操作记录。**
- 只用标准库做密码哈希，不加新依赖。
- **不跑全量测试**，只跑第 6 节。

## 1. 数据库（迁移 `0012_user_accounts.py`，down_revision `0011`）

**`user_accounts`**
- 字段：`id` uuid；`factory_id` uuid，FK factories，可空；`username` varchar(64)；`username_key` varchar(64, collation "C")，等于 `lower(username)`，**全局唯一**；`display_name` varchar(64)；`role` varchar(16)，check 为 `SUPER`、`FACTORY_ADMIN`、`OPERATOR`；`password_hash` text；`can_export_history` bool，默认 false；`active` bool，默认 true；`failed_attempts` int，默认 0；`locked_until` timestamptz，可空；`password_changed_at`、`created_at`、`updated_at` timestamptz；`version_number` int，默认 1。
- 约束：
  - `role = 'SUPER'` 时 `factory_id` 为空，其他角色不为空。
  - 部分唯一索引，保证 `role = 'SUPER'` 最多一行。
  - `username` 为 1–64 字符，与 btrim 后相同、NFC、无控制字符（写法参照 0011 的 name 约束）。
- 不删除账号，只停用。

**`user_sessions`**
- 字段：`id`；`user_id` FK；`station_id`，FK stations，可空，开发和测试模式下没有 station；`token_sha256` char(64)，唯一，十六进制；`created_at`、`last_seen_at`、`expires_at`、`ended_at`（可空）；`end_reason` varchar(16)，可空。

**`audit_events`**（只增不改）
- 字段：`id`；`occurred_at`，默认 now()；`factory_id`，可空；`station_id`，可空；`actor_user_id`，可空；`actor_username` varchar(64)，可空（快照，账号以后改名也不影响）；`action` varchar(48)；`target_type` varchar(32)，可空；`target_id` uuid，可空；`details` JSONB，默认 `{}`。
- 应用代码只插入，不更新、不删除。

同步更新 `infrastructure/models.py`、`tests/test_migrations.py` 里的 head 断言（改为 `0012`），以及 `packaging/same_machine/build.py` 里写死的迁移 head（112 行和 167 行附近，`0011` 改为 `0012`）。

## 2. 领域规则（`app/domain/accounts.py`，纯函数）

- **密码规则：** 8–128 个字符，不能全是空白。不再加其他复杂度要求。
- **密码哈希：** `hashlib.pbkdf2_hmac("sha256", ...)`，16 字节随机盐，600000 次迭代。
  - 存储格式：`pbkdf2_sha256$<迭代次数>$<盐 b64>$<哈希 b64>`。
  - 验证时用 `hmac.compare_digest`。
  - 迭代次数从存储值读取，以后提高次数也能验证旧哈希。
- **用户名：** 1–64 字符，字母、数字、`_ . -`，首字符为字母；比较时忽略大小写。
- **权限判断函数：** “谁能管理谁”，规则见计划文档的权限表。
  - SUPER 能管理 FACTORY_ADMIN 和 OPERATOR。
  - FACTORY_ADMIN 只能管理**自己工厂**的 OPERATOR。
  - 任何人都不能通过 API 创建、修改、停用 SUPER；SUPER 只能改自己的密码。
  - 不能停用自己。
  - `can_export_history` 只对 OPERATOR 有意义；FACTORY_ADMIN 和 SUPER 永远可以导出。

## 3. 应用层（`app/application/accounts.py`）

- **`login(username, password, station)`：**
  - 用户名不存在、密码错误、账号停用：返回**同一个**拒绝，错误码 `invalid_login`。
  - 账号锁定中：返回 `account_locked`，带剩余秒数。
  - 连续错误达到 5 次：`locked_until = now + 5 分钟`。登录成功时清零。
  - OPERATOR 和 FACTORY_ADMIN 只能在**自己工厂的工位**登录，否则按 `invalid_login` 处理。SUPER 可以在任何工位登录。开发和测试模式下没有 station 时不检查工厂。
  - 成功后生成 32 字节随机令牌，只存 SHA-256。会话 24 小时滑动过期：每次使用刷新 `last_seen_at` 和 `expires_at`。
  - 成功和失败都写操作记录：`login`、`login_failed`、`login_locked`。失败的记录只存提交的用户名，并截断到 64 个字符。
- **其他操作：**
  - `logout`：结束会话。
  - `current_user(token, station)`：会话有效、账号启用，而且会话的 station 等于这次请求的 station，否则无效。
  - `change_own_password(current, new)`：成功后结束此用户的**其他**会话。
  - `create_user`、`update_user`（`display_name`、`active`、`can_export_history`，带 `expected_version`）、`reset_password`：都检查第 2 节的权限。停用账号和重设密码时，结束被操作账号的全部会话。
  - `list_users(factory)`：SUPER 看到这个工厂的全部账号（不含 SUPER 自己）；FACTORY_ADMIN 只看到本工厂的 OPERATOR 和自己。
- **以上每个变更都写操作记录：** `user_created`、`user_updated`（details 里只写改了哪些字段名，不写值）、`password_changed`、`password_reset`、`logout`。

## 4. API（`app/api/accounts.py`）

- **会话令牌放在请求头 `X-SmartTrack-Session`。** 工位凭据仍然放在 `Authorization`，两者互不影响。
- 路由：
  - `POST /api/v1/auth/login`，body 为 `{username, password}`，返回 `{session_token, user: {id, username, display_name, role, factory_id, can_export_history}}`。
  - `POST /api/v1/auth/logout`。
  - `GET /api/v1/auth/me`。
  - `POST /api/v1/auth/password`，body 为 `{current_password, new_password}`。
  - `GET /api/v1/factories/{factory_id}/users`、`POST /api/v1/factories/{factory_id}/users`、`PATCH /api/v1/users/{user_id}`、`POST /api/v1/users/{user_id}/password-reset`。
- **新增依赖 `require_user(*roles)`：** 返回当前用户。没有会话或会话无效时返回 401 `session_required`；角色不够时返回 403 `role_required`。这一步只用在新路由上。
- **挂载方式照 `main.py` 现有做法：** 生产环境加 `require_station_scope`，开发和测试环境只允许 loopback。工厂范围检查要能识别新路由里的 `user_id`，参照 `station_auth.py` 的写法；其他工厂的账号返回 404。
- 请求模型里的密码字段不能出现在验证错误的回显中（检查现有错误处理器是否会回显输入值）。

## 5. 管理命令（`app/ops/cli.py`，供 `Manage-SmartTrack` 使用）

- 新增：
  - `account-super-set`：没有 SUPER 时创建，已有时重设密码。用户名和密码从 **stdin 的一行 JSON** 读入，绝不放在命令行参数里（参照 `cmd_setup` 的做法）。
  - `account-add --factory-code <code> --role FACTORY_ADMIN|OPERATOR`：用户名、显示名、密码同样从 stdin JSON 读入。
  - `account-list`：不输出密码哈希。
  - `account-unlock --username <name>`。
- 管理命令也写操作记录，`actor_username` 记为 `management-command`。
- 更新 `cli.py` 顶部的用法说明。

## 6. 验证（只做这些）

- 新增单元测试 `tests/test_accounts.py`，最多 10 个：哈希与验证、旧迭代次数仍能验证、密码规则、用户名规则、权限判断（FACTORY_ADMIN 不能管 FACTORY_ADMIN、不能管别的工厂、谁都不能管 SUPER、不能停用自己）、锁定计算。
- 新增集成测试 `tests/test_accounts_integration.py`，最多 8 个：
  - 迁移后 SUPER 唯一约束生效。
  - 登录成功和失败返回的错误码相同。
  - 5 次失败后锁定。
  - 会话 station 不匹配时无效。
  - 改密码后其他会话结束。
  - 停用账号后会话结束。
  - FACTORY_ADMIN 看不到别的工厂的账号。
  - 日志、响应和操作记录里都没有密码和令牌。
- 只跑：`tests/test_accounts.py`、`tests/test_accounts_integration.py`、`tests/test_migrations.py`（需要 `STV2_TEST_DATABASE_URL`，与现有集成测试相同）。
- 用后端 `.venv` 的 Python。

## 7. 报告

简短回复：改了哪些文件、测试结果、没做的部分。
