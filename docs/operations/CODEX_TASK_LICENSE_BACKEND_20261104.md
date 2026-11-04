# Codex 任务：许可授权（后端，第 4 步 · 4a）— 2026-11-04

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md` 的“授权”部分。第 1–3 步已经 commit（`0ba4761`）。

这一步只做后端：
- Machine ID。
- 授权码的格式和验证。
- 授权状态。
- 输入授权码的接口。

客户端（License 页、START 限制、到期提示）是 4b；授权码生成工具是第 5 步。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端。
- **私钥绝不进仓库**：测试里的密钥对在测试运行时临时生成。
- **授权状态只影响 START（4b 由客户端检查）**：
  - 后端绝不因为授权拒绝扫描、剔除或其他工位接口。
  - 正在运行的生产永远不受影响。
- 风格与 `app/domain/accounts.py`、`app/application/accounts.py`、`app/api/accounts.py` 一致，加上类型标注和 docstring。
- **不跑全量测试**，只跑第 7 节。

## 1. 依赖

- 用 `cryptography` 的 Ed25519 验证签名。
- 加到 `backend/requirements.txt`，钉死一个具体版本：选一个有 Python 3.12 Windows wheel、至少发布两周的版本。
- 装进 `backend\.venv`。
- 打包用的 venv（`C:\Dev\SmartTrackV2-LocalPackageBuild`）**不要动**，在报告里提醒一句：打包前需要装。
- `packaging/same_machine/build.py` 的 PyInstaller 参数如果需要额外收集 `cryptography`，就加上。只改参数，不运行打包。

## 2. Machine ID（`app/domain/license.py` + `app/infrastructure/machine_id.py`）

- **来源：** Windows 注册表 `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid`，用 `winreg` 只读。
- **计算：** `SHA-256("SmartTrackV2.Machine.v1\n" + MachineGuid.lower())` 的前 8 个字节。
- **显示：** 16 位大写十六进制，每 4 位一组，例如 `A1B2-C3D4-E5F6-0718`。
- 读不到时（不是 Windows、注册表没有）返回 None。授权状态为 `machine_id_unavailable`。
- 读取函数可以注入，测试不碰真实注册表。

## 3. 授权码格式（`app/domain/license.py`，纯函数）

- **载荷：** 21 字节，大端序。
  - `version`：1 字节，值为 1。
  - `key_id`：8 字节，随机。
  - `machine`：8 字节，即第 2 节的哈希。
  - `issued_day`：2 字节，从 2026-01-01（UTC）起的天数。
  - `duration_days`：2 字节。只接受 3、7、30、365，其他值都是无效码。
- **签名：** Ed25519，对“域分隔串 `SmartTrackV2.License.v1\n` + 载荷”签名，得到 64 字节。
- **授权码文本：**
  - 前缀 `STV2-`，后面是 `载荷 + 签名`（85 字节）的 Base32（RFC 4648，大写，不带 `=`），每 5 个字符一组，用 `-` 连接。
  - 输入时容忍：大小写、空格、换行、多余或缺少的 `-`。先去掉这些再解码。
- **公钥：** 新文件 `app/domain/license_public_key.py`，内容为：
  ```python
  # Written only by the Owner's license tool (step 5); do not edit by hand.
  LICENSE_PUBLIC_KEY: str | None = None
  ```
  - 值是 32 字节原始公钥的 Base64。
  - 为 None 时，授权状态为 `not_configured`。
- **函数：**
  - `parse_key(text) -> LicenseKey`：格式不对抛出 `InvalidLicenseKey`。
  - `verify_key(key, public_key) -> bool`
  - `format_machine_id(bytes)`
  - `format_key(payload, signature)`：给测试和第 5 步的工具用。

## 4. 数据库（迁移 `0014_license.py`，down_revision `0013`）

- **`license_keys`**（只增不改）：
  - 字段：`key_id`（bytea(8)，主键）、`machine`（bytea(8)）、`issued_day` int、`duration_days` int、`applied_at` timestamptz、`applied_by_user_id`（可空，FK user_accounts）、`applied_by_username` varchar(64)、`expires_before`（可空）、`expires_after` timestamptz。
- **`license_state`**（最多一行，用固定主键，例如 `id = 1` 并加 check 约束）：
  - 字段：`expires_at` timestamptz（可空）、`last_seen_at` timestamptz（可空）、`updated_at`。
- 同步更新：
  - `models.py`。
  - `tests/test_migrations.py` 的 head 和计数。
  - `tests/test_export_templates_integration.py` 里断言迁移版本的那一行。
  - `tests/database_support.py` 的 `APPLICATION_TABLES`。
  - `build.py` 的两处 head：`0013` 改为 `0014`。

## 5. 应用层（`app/application/license.py`）

- **`status(database, now, machine)` 返回：**
  - `machine_id`：显示格式，没有时为 None。
  - `state`：`not_configured` / `machine_id_unavailable` / `none` / `active` / `expiring` / `expired` / `clock_problem`。
  - `expires_at`、`days_left`（向下取整，不小于 0）。
  - `enforced`：只有生产环境为 true。开发和测试环境为 false，这样测试版不会被挡住。
- **状态判断：**
  - `expiring`：离到期不足 3 天。
  - `clock_problem`：`now < last_seen_at - 24 小时`。系统时间被往回调很多，这时按过期处理。
  - 每次查询都把 `last_seen_at` 更新为 `max(last_seen_at, now)`，在同一个事务里，锁住那一行。
- **`apply_key(database, text, actor, station, now, machine)`**，在一个事务里依次检查：
  1. 公钥没有配置、读不到 Machine ID：返回对应的错误。
  2. 解析和签名：失败返回 `invalid_license_key`。
  3. 机器不符：`license_wrong_machine`。
  4. `issued_day` 晚于今天 + 1 天，或者今天已经超过 `issued_day + 14`：`license_key_stale`（要在生成后 14 天内输入）。
  5. `key_id` 已经用过：`license_key_used`。
  6. 当前是 `clock_problem`：`license_clock_problem`，不接受新码。
  7. **新的到期时间** = `max(当前到期时间, now) + duration_days`。已经过期的从现在开始算，没过期的接着原到期日往后加。
  8. 写一行 `license_keys`，更新 `license_state`。
  9. 写操作记录 `license_applied`，details 为 `{"duration_days": n}`，不写授权码本身。
- 错误用新的 `LicenseError(code, status)`，照 `AccountError` 的做法：消息表用英文，加错误处理器。

## 6. API（`app/api/license.py`）

- `GET /api/v1/license`：返回第 5 节的状态。
- `POST /api/v1/license/keys`，body `{"key": str}`（extra forbid，`hide_input_in_errors`，长度上限 400）：成功返回新的状态。
- **挂载照其他业务路由器**（生产环境：`require_station_scope` + `require_route_role`）：
  - GET：所有已登录用户都能调用。
  - POST：只有 SUPER / FACTORY_ADMIN。这是 `require_route_role` 对写操作的默认规则，不用另外写。
- 授权码文本不进日志、不进错误信息。

## 7. 验证（只做这些）

- **单元测试 `tests/test_license.py`**，最多 10 个，测试时临时生成 Ed25519 密钥对：
  - 授权码文本往返：`format_key` → `parse_key`，并且容忍大小写、空格、横线。
  - 签名不对、载荷改了一个字节、时长不在白名单里：都无效。
  - Machine ID 的格式和计算是固定的（用一个固定的 MachineGuid 做已知值测试）。
  - 状态判断：`none`、`active`、`expiring`（剩不到 3 天）、`expired`、`clock_problem`。
- **集成测试 `tests/test_license_integration.py`**，最多 8 个，用测试库：
  - 第一次输入 7 天码：`expires_at = now + 7 天`。
  - 再输入 30 天码：在原到期日上加 30 天。
  - 过期后再输入：从现在开始算。
  - 同一个码输入第二次：`license_key_used`。别的机器的码：`license_wrong_machine`。超过 14 天的码：`license_key_stale`。
  - 时间往回调超过 24 小时：状态为 `clock_problem`，不接受新码。
  - 生产模式下，OPERATOR 用 POST 返回 403，GET 正常。
  - 写了 `license_applied` 记录，记录里和日志里都没有授权码文本。
- 只跑：`tests/test_license.py`、`tests/test_license_integration.py`、`tests/test_migrations.py`、`tests/test_export_templates_integration.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 8. 报告

简短回复：
- 改了哪些文件、测试结果。
- 选了哪个 `cryptography` 版本。
- `build.py` 的 PyInstaller 参数有没有改。
