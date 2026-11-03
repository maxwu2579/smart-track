# Codex 任务：后端接口按角色限制（登录第 2 步 · 2a）— 2026-11-03

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md`（权限表）。第 1 步（账号、会话，`app/api/accounts.py`、`app/application/accounts.py`）已完成并经审核，还没有 commit。这一步只改后端。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改（包括第 1 步的全部文件）。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`C:\Dev\SmartTrackV2-packages`、客户端。
- **只在生产环境挂载时生效。** 开发和测试环境的挂载方式不变（loopback、不登录），所以现有开发和测试的测试不用改。
- **工位接口 `station_api.router`（扫描、剔除、history-setting）不加登录要求。** 生产运行时不依赖有人登录：退出登录或换人，生产不停。
- `accounts.router` 不加这个新依赖：它的路由自己用 `require_user`，登录接口必须不登录也能调用。
- 风格与周围代码一致：有类型标注和 docstring，多行写法，不要把多个条件压成一行。
- **不跑全量测试**，只跑第 3 节。

## 1. 新依赖 `require_route_role`（放在 `app/api/accounts.py`，紧挨 `require_user`）

- 先像 `require_user()` 一样取当前用户：没有会话或会话无效时返回 401 `session_required`。
- 然后按**方法和路由模板**判断（模板取法参照 `app/api/middleware.py` 的 `_route_template`，不要用实际路径做字符串匹配）：

| 路由 | 允许 |
|---|---|
| `GET /history/scans/export.xlsx`、`GET /history/scans/export.csv` | `rules.can_export(user)` 为真；否则 403，错误码 `export_not_permitted` |
| 其他所有 `GET`（产品、批次、Fixed Fields、History、导出模板等） | 所有已登录用户 |
| `PUT /batches/{batch_id}/products/{product_id}` | 所有已登录用户（Console 的 LOCK 会调用它） |
| `POST /factories` | 只有 `SUPER` |
| 其他所有写操作（POST / PUT / PATCH / DELETE） | `SUPER`、`FACTORY_ADMIN`；否则 403 `role_required` |

- 规则写成一张小表加一个函数，不要散落在各个路由里。表里找不到的写操作一律按“仅管理员”处理（默认拒绝）。
- 把 `request.state.user` 设为当前用户，第 3 步写操作记录时会用到。
- `export_not_permitted` 加进 `AccountError` 的消息表：`"History export is not enabled for this account."`。

## 2. 挂载（`app/main.py`）

- 生产分支里，`product_configuration`、`batches`、`custom_fields`、`history`、`export_templates` 五个路由器的依赖改为 `[require_station_scope, require_route_role]`，顺序就是这样：先确认工位，再确认用户。
- `accounts.router` 仍然只有 `require_station_scope`。
- 更新那里的注释，说明业务接口在生产环境需要登录，而工位接口不需要。

## 3. 测试（只做这些）

- 现有用工位凭据调用生产业务接口的测试（应该只有 `tests/test_stations_integration.py`，如果别的文件也有就一起处理）现在会得到 401。给它们加一个辅助函数：建一个 FACTORY_ADMIN、登录、在请求头里带上 `X-SmartTrack-Session`。**只改到能通过为止**，不要改变这些测试原本要验证的内容。
- 在 `tests/test_accounts_integration.py` 里新增最多 5 个测试（生产模式的 app）：
  - 带工位凭据、不带会话调用 `GET /factories/{id}/products`，返回 401 `session_required`。
  - OPERATOR 可以 `GET` 产品，也可以调用 `PUT /batches/{batch_id}/products/{product_id}`；`POST` 新建产品返回 403 `role_required`。
  - `can_export_history` 为 false 的 OPERATOR 导出 csv 返回 403 `export_not_permitted`；打开开关以后就能导出。
  - FACTORY_ADMIN 调用 `POST /factories` 返回 403。
  - 不带会话调用工位接口 `GET /history-setting`，照常成功。
- 只跑：`tests/test_accounts_integration.py`、`tests/test_stations_integration.py`，再加上第一条里实际改过的其他测试文件。需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，与之前相同。
- 用后端 `.venv` 的 Python。

## 4. 报告

简短回复：改了哪些文件、测试结果、还有哪些测试文件用了生产业务接口但没有改。
