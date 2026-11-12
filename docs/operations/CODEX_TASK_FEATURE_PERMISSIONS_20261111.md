# Codex 任务：按功能开放权限（SUPER → ADMIN → OP）— 2026-11-11

工作目录：`C:\Dev\SmartTrackV2`。需求和 Owner 的决定见 `docs/operations/REQ_FEATURE_PERMISSIONS_20261111.md`，先读一遍。

## 背景

现在只有三个固定角色（`client/SmartTrack.ClientCore/Api/Permissions.cs`、`backend/app/api/accounts.py` 的 `require_user` / `require_route_role`）：

- FACTORY_ADMIN 能用所有设置；
- OPERATOR 只能用 Console 和 History，导出 History 要按人勾选 `can_export_history`；
- 清空生产数据只有 SUPER。

改成：**每个工厂、每个角色**有一组功能开关。SUPER 决定这个工厂的 ADMIN 能用哪些功能；ADMIN 在自己有的范围里，决定这个工厂的 OP 能用哪些功能。

## 0. 硬性限制

- 不要 commit、push 或打包；保留所有未提交的修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`%LOCALAPPDATA%\SmartTrackV2-Acceptance` 和已有的测试实例，不要运行 `setup`。
- 不连真实 PLC 或相机，只用 Fake。
- **不改**生产、扫描、剔除、批次锁定、导出的任何逻辑。station 接口（`station_api.py`，凭 station 凭据，不要求登录）不受影响：没人登录时生产照常进行。
- 测试数据库里如果已经有表，**不要手动删**，停下来报告。

## 1. 功能清单

功能键放在后端一处定义（例如 `app/domain/permissions.py`），客户端用同样的键。

| 键 | 界面文字 | 可以开给 ADMIN | 可以开给 OP |
|---|---|---|---|
| `history_export` | Export History | ✅ | ✅ |
| `profiles` | Products and profiles | ✅ | ✅ |
| `batches` | Batches | ✅ | ✅ |
| `sap_mappings` | SAP mappings | ✅ | ✅ |
| `export_templates` | Export templates | ✅ | ✅ |
| `fixed_fields` | Fixed fields | ✅ | ✅ |
| `diagnostics` | Diagnostics | ✅ | ✅ |
| `camera` | Camera settings | ✅ | ❌ 永远不行 |
| `plc` | PLC settings | ✅ | ❌ 永远不行 |
| `accounts` | Accounts | ✅ | ❌ 永远不行 |
| `audit` | Audit log | ✅ | ❌ 永远不行 |
| `license` | License | ✅ | ❌ 永远不行 |

不是开关、规则固定的：

- Console 生产和 History 查看：所有登录的人都可以。
- 清空生产数据：只有 SUPER，和现在一样。
- 新建 ADMIN 账号：只有 SUPER，和现在一样。
- 切换工厂（顶部 FACTORY 菜单）：保持现在的规则。
- 测试台（`--test-bench` 入口里的 TEST BENCH）：跟 `diagnostics` 走，但 OP 永远不行。
- **PERMISSIONS 页面本身**：SUPER 和 ADMIN 永远能打开，OP 永远不行。

## 2. 规则

- SUPER：所有功能都有。
- ADMIN：只有这个工厂 ADMIN 那一列开着的功能。
- OP：只有这个工厂 OP 那一列开着、**并且** ADMIN 那一列也开着、**并且**在"可以开给 OP"范围里的功能。
- 修改：
  - ADMIN 那一列只有 SUPER 能改；
  - OP 那一列 SUPER 和这个工厂的 ADMIN 都能改，只能勾 ADMIN 那一列开着、并且可以开给 OP 的功能，否则返回 422；
  - ADMIN 不能改别的工厂；
  - SUPER 关掉 ADMIN 的某个功能时，同一个功能在 OP 那一列也一起关掉。不要只靠计算时取交集，否则 SUPER 重新打开 ADMIN 时，OP 会不声不响地重新得到这个功能。
- 每次修改写一条操作记录：工厂、角色、打开了哪些、关掉了哪些、谁改的。连带关掉的 OP 功能也写进这一条。
- 修改立即生效：后端下一次请求就按新开关检查。

## 3. 数据和升级（迁移 `0019`）

- 新表，例如 `factory_role_features (factory_id, role, feature)`，有这一行就表示开着。`role` 只能是 `FACTORY_ADMIN` 或 `OPERATOR`，`feature` 只能是第 1 节的键；OP 那一列的行受"可以开给 OP"约束。
- **已经装好的工厂升级时**（迁移里处理所有已有工厂）：
  - ADMIN 那一列全部打开，保持和现在一样；
  - 这个工厂只要有一个 OP 的 `can_export_history` 是 true，就打开 OP 的 `history_export`。
- **以后新建的工厂**没有任何行，全部关闭，由 SUPER 打开。
- **按人勾选的 `can_export_history` 不再使用：** 从接口、账号页面、`rules.can_export` 里拿掉，迁移里删掉这一列。`downgrade` 把列加回来：有 OP `history_export` 的工厂，它的 OP 都设为 true，其余设为 false。

## 4. 后端检查

- 写一个函数算出一个用户的有效功能，例如 `effective_features(session, user) -> frozenset[str]`。
- `/auth/me` 的结果加上 `features`（有效功能的列表），去掉 `can_export_history`。
- 把现在"非 GET 要 SUPER 或 ADMIN"的检查（`require_route_role`），以及账号、操作记录接口里写死的角色检查，改成按功能检查。按路由模板列一张表，**每个**写操作都对应一个功能键，例如：

  | 路由 | 功能 |
  |---|---|
  | `POST/PUT` 产品、`POST` barcode-profile-versions | `profiles` |
  | `POST /factories/{id}/batches` | `batches` |
  | `PUT/DELETE` sap-mappings | `sap_mappings` |
  | `POST/PUT/DELETE` export-templates | `export_templates` |
  | `POST` custom-fields 和它的 versions | `fixed_fields` |
  | `GET` history export.xlsx / export.csv | `history_export` |
  | users 的 `GET/POST/PATCH`、password-reset、`PUT` operator-recording | `accounts` |
  | `GET` audit-events | `audit` |
  | `POST /license/keys` | `license` |

  表里没列到的写操作，你按它所在的页面归类，在报告里列出来。现在标成 `signed_in` 的几个（Console 选批次、扫纸箱建批次、Unlock 后的导出请求）保持所有登录的人都能用。
- **读操作：** Console 和 History 要用的读接口（产品、批次、字段、模板、SAP 对照表、license 状态等）保持所有登录的人都能读。账号列表和操作记录这两个读接口按功能检查。
- 一个写操作没有对应的功能键时，默认拒绝，不要默认放行。
- 新接口：
  - `GET /factories/{id}/role-features`：返回两列的当前值，以及每个功能能不能开给 OP。SUPER 和这个工厂的 ADMIN 能读。
  - `PUT /factories/{id}/role-features/{role}`：整列替换，带版本号或 ETag，防止两个人同时改时互相覆盖。权限按第 2 节。
- 开发和测试模式下这些路由不检查登录，和现在一样，不要改。按功能检查的测试用生产模式的 app 来测，参考 `tests/test_accounts_integration.py`。

## 5. 客户端

- `Permissions.cs` 改成按 `CurrentUser.Features` 判断，例如 `Has(user, "profiles")`。SUPER 全部有。把每一处 `CanEditConfiguration` 换成对应的功能：
  - `ProductionConsoleView` 里扫到不认识的产品时提示"去建产品"：`profiles`；
  - `SapMappingsView`、`AccountsView`、`AuditLogView`、`LicenseView`、`HistoryView` 的导出按钮；
  - `MainForm` 的页面和 Settings 页签（`CanOpenPage`）：camera → `camera`，system（PLC）→ `plc`，fixed → `fixed_fields`，diagnostics → `diagnostics`，export-templates → `export_templates`，accounts → `accounts`，audit → `audit`，license → `license`，sap-mappings → `sap_mappings`，profiles → `profiles`，batches → `batches`。
- **Camera 和 PLC 的设置存在客户端本机的文件里，后端管不到**，只能由客户端挡住：没有功能时不显示页签，保存按钮也不能用。在报告里写明这个限制。
- 一个功能关掉后，它的页签和顶部按钮都不显示。Settings 里一个页签都没有时，Settings 按钮也不显示。
- **新页签 Settings › PERMISSIONS：**
  - 一张表：行是第 1 节的 12 个功能，列是 ADMIN 和 OP，打勾就改；
  - SUPER 两列都能改；ADMIN 只能改 OP 那一列，ADMIN 那一列只显示不能改；
  - OP 不能开的行，OP 那一格显示为不可选，并写明 *Never available to operators*；
  - ADMIN 那一列没开的功能，OP 那一格也不可选；
  - 有 **Save** 按钮，一次保存一列；保存失败时显示原因，不要静默；
  - 页面上一句说明：*Changes apply at the next action; signed-in users get the new menus when they switch pages.*
- **刷新：** 每次切换页面时重新读一次 `/auth/me`。读到功能变了，就刷新菜单和页签；当前页面已经不允许时，回到 Console。读取失败时沿用上一次的结果，不要把人踢出登录。
- 账号页面去掉 *can export history* 的勾选框。
- 界面文字用英文。

## 6. 测试

后端（新文件，例如 `tests/test_role_features_integration.py`，用生产模式）：

- SUPER 打开 ADMIN 的 `profiles` 后，ADMIN 能建产品；关掉后返回 403。
- ADMIN 给 OP 打开 `profiles`，OP 能建产品；ADMIN 自己没有的功能，给 OP 打开时返回 422。
- `camera`、`plc`、`accounts`、`audit`、`license` 不能开给 OP。
- ADMIN 改 ADMIN 那一列返回 403；ADMIN 改别的工厂返回 403；OP 读或改开关都返回 403。
- SUPER 关掉 ADMIN 的 `sap_mappings`，OP 的 `sap_mappings` 一起关掉，操作记录里写着连带关掉的；SUPER 再打开 ADMIN 时，OP 仍然是关的。
- 新建的工厂：ADMIN 什么设置都不能改。
- 迁移：已有工厂升级后 ADMIN 全开；有一个 OP 勾了导出的工厂，OP 的 `history_export` 是开的；`downgrade` 后 `can_export_history` 回来。`tests/test_migrations.py` 加上 `0019`。
- 现有测试里用到 `can_export_history` 或写死角色检查的，改成新的做法。
- 没登录时 station 接口照常工作（现有测试保持通过）。

客户端（`tests/SmartTrack.ClientCore.Tests`）：`Permissions` 的判断，以及 PERMISSIONS 页面哪些格可以勾的逻辑（放在 ClientCore 以便测试）。

## 7. 验证

- 环境变量只在当前会话里设：`STV2_TEST_DATABASE_URL=postgresql+psycopg://smarttrack_test_user@127.0.0.1:5432/smarttrack_integration_test`、`SMARTTRACK_ENVIRONMENT=test`。用 `backend\.venv\Scripts\python.exe`，在 PowerShell 里运行。
- 这次改到每个接口的权限检查，**后端全量跑一次**：`python -m pytest -q`，大约 23 分钟。有失败就修正，然后只重跑失败的文件。
- 客户端：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj`，以及 `dotnet build client\SmartTrack.Client\SmartTrack.Client.csproj`，0 警告。
- 界面只看 PERMISSIONS 页面：用测试后端和 Fake 设备，分别用 SUPER、ADMIN、OP 登录各截一张图。测完用测试后端自己的 `stop` 命令停掉，确认测试库没有剩下的表。

## 8. 文档

- `docs/operations/CUSTOMER_MANUAL_20261105.html` 第 3 节（登录、账号与权限）：改成按功能开放，写明 SUPER、ADMIN、OP 各自能改什么，哪些功能 OP 永远不能有；去掉按人勾选导出的说法。
- `docs/operations/REQ_FEATURE_PERMISSIONS_20261111.md` 第 6 节：写上已按本任务开发，列出最后的路由和功能对照表。

## 9. 报告

简短回复：

- 改了哪些文件；
- 路由和功能的对照表，特别是第 4 节没列到、由你归类的接口；
- 测试和编译结果，失败要贴出输出；
- 三张截图；
- 测试库是不是空的；
- 你发现的、需要 Owner 决定的问题。
