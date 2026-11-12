# 需求记录：按功能开放权限（SUPER → ADMIN → OP）— 2026-11-11

状态：已按 `CODEX_TASK_FEATURE_PERMISSIONS_20261111.md` 开发，验证结果见本次任务回复。

## 1. 现在的做法

三个固定角色（`client/SmartTrack.ClientCore/Api/Permissions.cs`、`backend/app/api/accounts.py`）：

| | SUPER | FACTORY_ADMIN | OPERATOR |
|---|---|---|---|
| Console 生产、History 查看 | ✅ | ✅ | ✅ |
| History 导出 | ✅ | ✅ | 按人勾选 *can export history* |
| 所有设置页面和修改 | ✅ | ✅ 全部 | ❌ |
| 清空生产数据 | ✅ | ❌ | ❌ |

## 2. 已定（Owner 2026-11-11）

1. **SUPER 只有我们自己**（安装和售后）。ADMIN 是客户的主管，OP 是产线操作员。
2. **按工厂、按角色设置**，不按人：
   - SUPER 勾选"这个工厂的 ADMIN 能用哪些功能"；
   - ADMIN 在这个范围内，勾选"这个工厂的 OP 能用哪些功能"。
3. **OP 最终能用的 = ADMIN 给 OP 勾的，并且 SUPER 也给了 ADMIN 的。** SUPER 收回 ADMIN 的功能时，OP 的同一功能也随之失效。
4. **危险功能 OP 永远拿不到**：Camera、PLC、账号管理、操作记录、授权。
5. **清空生产数据只给 SUPER**，不能开给 ADMIN。新建 ADMIN 账号、设置 ADMIN 的权限也只有 SUPER 能做。
6. **默认没有**：开关默认是关的，要 SUPER 打开。
7. 后端每个接口都按开关检查，不只是在界面上隐藏。

## 3. 功能清单（草案）

| 功能 | 可以开给 ADMIN | 可以开给 OP |
|---|---|---|
| Console 生产（扫码、START/STOP、解锁批次） | 永远有 | 永远有 |
| History 查看 | 永远有 | 永远有 |
| History 导出 | 可开 | 可开 |
| Profiles（产品、判定门槛） | 可开 | 可开 |
| Batches 页面（手动建批次） | 可开 | 可开 |
| SAP 对照表修改 | 可开 | 可开 |
| 导出模板 | 可开 | 可开 |
| 固定字段 | 可开 | 可开 |
| Diagnostics（只看状态） | 可开 | 可开 |
| Camera 设置 | 可开 | ❌ |
| PLC 设置 | 可开 | ❌ |
| 账号管理（管理 OP） | 可开 | ❌ |
| 操作记录（Audit） | 可开 | ❌ |
| 授权（License） | 可开 | ❌ |
| 清空生产数据 | ❌ | ❌ |

## 4. 升级、旧开关和设置界面（Owner 2026-11-11 同意）

1. **升级和新装不同：**
   - 已经装好的工厂升级时，把 ADMIN 的开关全部打开，保持和现在一样；
   - 新装的工厂所有开关默认关闭，由 SUPER 打开。
2. **按人勾选的 *can export history* 不再使用。** 升级时，一个工厂只要有一个 OP 勾了导出，就打开这个工厂"OP 可以导出"。代价：原来没勾的 OP 也会得到导出权限。
3. **设置界面：** Settings 里新加一页 **PERMISSIONS**，表格的列是 ADMIN 和 OP，行是各个功能，打勾就生效。
   - SUPER 改 ADMIN 那一列，也能直接改 OP 那一列（例如装机时工厂还没有 ADMIN）。OP 那一列同样只能勾 ADMIN 那一列有的功能；
   - ADMIN 只能改 OP 那一列，而且只能勾自己有的功能；
   - OP 永远拿不到的行显示为不可选；
   - 每次修改都记操作记录。

## 5. 以后再说

- **只看不改**（例如 Profiles 只能看不能改）先不做（Owner 2026-11-11）。第一版：一个功能开了就能看也能改，关了就看不到。

## 6. 已实现的接口和功能对应关系

已按 `CODEX_TASK_FEATURE_PERMISSIONS_20261111.md` 开发。迁移 0019 增加 `factory_role_features` 和工厂权限版本号，迁移旧的导出勾选后删除 `can_export_history`。新建工厂没有权限行。

下表路径统一省略 `/api/v1`。生产模式按当前数据库开关检查，开发和测试模式保持原挂载方式。

| 路由 | 功能或固定规则 |
|---|---|
| `POST /factories/{factory_id}/products`、`POST /products/{product_id}/barcode-profile-versions` | `profiles` |
| `POST /factories/{factory_id}/batches` | `batches` |
| `PUT/DELETE /factories/{factory_id}/sap-mappings/{sap_code}` | `sap_mappings` |
| `POST /factories/{factory_id}/export-templates`、`PUT/DELETE /export-templates/{template_id}` | `export_templates` |
| `POST /factories/{factory_id}/custom-fields`、`POST /custom-fields/{field_id}/versions` | `fixed_fields`，包括 PRODUCT 资料字段 |
| `GET /history/scans/export.xlsx`、`GET /history/scans/export.csv` | `history_export` |
| `GET/POST /factories/{factory_id}/users`、`PATCH /users/{user_id}`、`POST /users/{user_id}/password-reset`、`PUT /factories/{factory_id}/operator-recording` | `accounts`；创建和修改 ADMIN 仍仅 SUPER |
| `GET /factories/{factory_id}/audit-events` | `audit` |
| `POST /license/keys` | `license` |
| `PUT /batches/{batch_id}/products/{product_id}`、`POST /products/{product_id}/carton-batch`、`POST /factories/{factory_id}/sap-export/requests` | 所有登录用户 |
| `GET /factories/{factory_id}/production-data/summary`、`POST /factories/{factory_id}/production-data/clear` | SUPER |
| `POST /factories` | 管理命令专用，保持 station 拒绝规则 |
| `GET /factories/{factory_id}/role-features` | SUPER 或本工厂 ADMIN |
| `PUT /factories/{factory_id}/role-features/FACTORY_ADMIN` | SUPER |
| `PUT /factories/{factory_id}/role-features/OPERATOR` | SUPER 或本工厂 ADMIN，要求 OP 功能在 ADMIN 已开放范围内 |
| `POST /auth/login` | 登录入口 |
| `POST /auth/logout`、`POST /auth/password` | 当前登录用户管理自己的会话和密码 |
| `POST /audit-events` | 原有追加上报入口，凭 station，不要求登录 |
| `/station/*`、station 的 History setting 和剔除接口 | 原有 station 凭据，独立于用户权限 |
| 其余业务 GET | 所有登录用户可读，保留 station 工厂范围 |
| 未归类的业务写路由 | 默认拒绝，包括 SUPER |

`camera`、`plc` 在客户端控制本机设置入口和保存，后端没有对应的设置写接口。`diagnostics` 控制 Diagnostics 页面，测试台还要求用户不是 OP。工厂切换保留原 SUPER/ADMIN 规则。

没有 station 凭据时（客户端没有业务连接，谁都无法登录），只开放 Console 和 Settings › DIAGNOSTICS，方便现场查看状态、导出诊断包给我们；Camera、PLC 等其他设置页都关闭（Owner 2026-11-12）。

角色功能按整列替换，携带工厂当前权限版本。两列共享版本，以覆盖 ADMIN 修改连带影响 OP 的情况；冲突返回 409。工厂行锁保证并发保存只有一个成功。SUPER 撤销 ADMIN 功能时，在同一事务中实际删除对应 OP 行，并在同一条 `role_features_changed` 中记录角色、开启、关闭及连带关闭的 OP 功能。

权限管理接口允许 SUPER 管理任意工厂，ADMIN 只能管理自己的工厂。生产模式仍需要有效 station 凭据。客户端每次切页刷新 `/auth/me`，刷新失败保留现有会话和上一次功能列表。
