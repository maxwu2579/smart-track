# 需求记录：按功能开放权限（SUPER → ADMIN → OP）— 2026-11-11

状态：**讨论中**，还没开始开发，也还没写任务书。不并入 Leschaco 这次打包。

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

## 6. 下一步

方案已经完整。等 Leschaco 上线以后再写 Codex 任务书。
