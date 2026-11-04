# Codex 任务：到期时间只从签名数据算出，改数据库也延不了期（第 4 步 · 4c）— 2026-11-04

工作目录：`C:\Dev\SmartTrackV2`。先读 `backend/app/domain/license.py`、`backend/app/application/license.py`、`backend/migrations/versions/0014_license.py`。4a、4b、第 5 步都还没 commit。

## 问题

现在到期时间存在 `license_state.expires_at`。工厂里能连上本机 PostgreSQL 的人（例如 Windows 管理员）执行一句 `UPDATE`，就能把到期时间改大。

## 改法：到期时间不再存储，每次都从签过名的授权码重新算

- `license_keys` 每一行另外存一列 64 字节的签名。载荷可以由这一行的字段还原出来（`version=1`、`key_id`、`machine`、`issued_day`、`duration_days`）。
- **计算到期时间：**
  1. 读出所有行，**逐行用公钥验证签名**，并且检查 `machine` 等于本机。验证不通过的行忽略，记一条警告（不写授权码内容）。
  2. 按 `key_id` 去重。
  3. 按 `(issued_day, key_id)` 排序。
  4. 依次计算：`到期 = max(上一个到期, 生成日 00:00 UTC) + duration_days`。
- **只用签过名的字段**，不用 `applied_at`：`applied_at` 没有签名，可以被改。
- **效果：**
  - 只有私钥持有人发出的、本机的码才算数。改哪一列都不能让到期时间超过这些码合起来给的时间。
  - 删掉某一行只会让时间变短。
  - 伪造一行需要私钥，做不到。
- **规则变化：** 续费改成从码的生成日起算，原来是从输入那天起算。
  - 已经过期的情况：从生成日起算，最多比原来少几天，因为码必须在生成后 14 天内输入。
  - 没过期的情况：接着原到期日往后加，与原来相同。
- **时钟的硬下限：**
  - 现在的时间早于“已应用的码里最晚的生成日 − 1 天”时，判为 `clock_problem`。
  - 这个下限来自签名数据，改数据库也去不掉。
  - 现有的 `last_seen_at` 检查保留，作为第二道检查。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端、工具（`tools/`）。
- **迁移 0014 还没发布到任何地方，直接改 0014，不要新建 0015。**
- 接口返回的字段不变：`machine_id`、`state`、`expires_at`、`days_left`、`enforced`。客户端不用改。
- 风格与周围代码一致。
- **不跑全量测试**，只跑第 3 节。

## 1. 数据库（改 `0014_license.py` 和 `models.py`）

- `license_keys` 加 `signature` bytea，not null，check `octet_length(signature) = 64`。
- `license_keys` 删掉 `expires_before`、`expires_after`。到期时间不再存储，存着反而让人误以为它算数。
- `license_state` 删掉 `expires_at`，只保留 `last_seen_at`、`updated_at`。
- 同步更新 `tests/test_migrations.py` 里相关的计数。

## 2. 应用层（`app/application/license.py`）

- 新增纯函数 `effective_expiry(rows, public_key, machine) -> (expires_at | None, newest_issued_day | None)`，实现上面的计算。放在 `app/domain/license.py` 里，方便单元测试。
- `status()` 和 `apply_key()` 都用这个函数算到期时间。
  - `apply_key` 写入新的一行（带签名）之后，在同一个事务里重新计算，返回新状态。
- `clock_problem` 的判断加上硬下限。
- 操作记录 `license_applied` 不变。

## 3. 验证（只做这些）

- **`tests/test_license.py`** 新增最多 5 个测试，测 `effective_expiry`：
  - 7 天码 + 30 天码，生成日相同或相近时，正确累加。
  - 过期以后的新码，从它的生成日起算。
  - 签名被改的行、别的机器的行、重复的 `key_id`：都被忽略。
  - 硬下限：现在的时间早于最晚生成日 − 1 天时，判为 `clock_problem`。
- **`tests/test_license_integration.py`** 按新规则调整现有的期望值，并新增 2 个测试：
  - 应用码以后，直接用 SQL 把某一行的 `duration_days` 改成 365、`issued_day` 改大：状态里的到期时间**不变**（这一行签名不通过，被忽略），并且有一条警告日志。
  - 直接插入一行随机签名的记录：到期时间不变。
- 只跑：`tests/test_license.py`、`tests/test_license_integration.py`、`tests/test_migrations.py`。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 4. 报告

简短回复：改了哪些文件、测试结果、`effective_expiry` 放在哪里。
