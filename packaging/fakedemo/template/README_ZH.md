# Smart Track V2 — 内部 Fake 演示包

> **INTERNAL FAKE DEMO — CANDIDATE — NOT PRODUCTION READY**
> 仅供内部演示。只使用 FakeCamera / FakePLC 和合成数据，**不会连接任何真实相机或 PLC**。
> 仅限内部演示，**不是生产版本**。版本、源提交与渠道（CANDIDATE / RELEASE）见 `RELEASE_MANIFEST.json`；冻结前须完成 Owner 人工验证（`OWNER_VERIFICATION_ZH.md`）。
> 已知未解决风险：客户端曾在 UI 自动化中发生 `0xC0000005` 崩溃，根因未知，**未修复**（见 `KNOWN_LIMITATIONS.md`）。

## 1. 包内容

| 路径 | 内容 |
|---|---|
| `Setup-DEMO.cmd` | 首次安装（每个 Windows 账户一次） |
| `Start-DEMO.cmd` | 一键启动演示 |
| `Stop-DEMO.cmd` | 停止演示（不改动任何数据库） |
| `Reset-DEMO.cmd` | 受保护的重置：恢复为批准的合成演示数据 |
| `Verify-DEMO.cmd` | 只读检查包文件完整性（加 `-CheckDatabase` 同时检查演示数据库） |
| `client\` | 已发布的 Windows 客户端（自包含 win-x64，无需安装 .NET） |
| `backend\` | FastAPI 后端、Alembic 迁移 0001–0008、锁定的依赖清单 |
| `wheels\` | 后端依赖的离线安装包（带哈希校验） |
| `demo\` | 演示专用工具：数据库身份校验、启动器、重置、合成数据 `seed_data.json` |
| `scripts\` | 上述 .cmd 调用的 PowerShell 脚本 |
| `RELEASE_MANIFEST.json`、`SHA256SUMS.txt` | 发布清单、源提交、所有文件的 SHA-256 |
| `RELEASE_NOTES.md` | 版本说明：已通过项、未验证项、已知风险 |

包内**不含**：密码、真实设备连接设置、生产配置、现有数据库、客户数据、测试用的破坏性启动脚本。

## 2. 运行前提

- Windows 10/11 64 位，Windows PowerShell 5.1（系统自带）
- **Python 3.12（64 位）**，仅 Setup 需要用它创建演示专用环境（安装包离线，无需联网）
- **PostgreSQL**（本机，`127.0.0.1:5432`，服务已启动），以及一次性使用的 PostgreSQL 管理员账户（通常为 `postgres`）
- 本机端口 `18080` 空闲（演示后端专用；开发后端的 8000 端口不受影响）

演示的所有可变状态都放在包外：`%LOCALAPPDATA%\SmartTrackV2-FakeDemo\`
（Python 环境、DPAPI 加密的演示数据库密码、运行记录与日志、客户端状态、重置备份）。

## 3. 首次 Setup（每个 Windows 账户一次）

1. 将整个演示包目录（或解压后的 ZIP）放在本地磁盘（不要放在 OneDrive 等同步目录）。
   - 同一 Windows 账户已为旧版演示包完成过 Setup 时，新版可直接使用已有 Setup（数据库、密码与 Python 环境都在包外）；若不确定，重新运行 Setup-DEMO 即可，它不会删除任何数据。
2. 双击 **`Setup-DEMO.cmd`**。
3. 按提示输入 PostgreSQL 管理员账户（直接回车 = `postgres`）和其密码。
   - 该密码**只用这一次**，不会被保存。
   - Setup 只创建：普通登录角色 `smarttrack_fakedemo_user`（非超级用户、不能建库/建角色）和数据库 `smarttrack_fakedemo`。
   - 若同名角色或数据库已存在但**不是**由演示 Setup 创建的，Setup 会拒绝，绝不接管或删除。
4. Setup 会自动：校验包文件 → 创建演示 Python 环境 → 离线安装依赖 → 建库 → 执行迁移 0001–0008 → 写入批准的合成数据并逐条核对判定结果。
5. 看到 `[OK] Setup complete.` 即完成。可重复运行 Setup（不会删除任何东西，已有演示数据会保留）。

## 4. 一键启动

双击 **`Start-DEMO.cmd`**。脚本依次：

1. 校验包文件（SHA-256）；
2. 防止重复启动；确认 18080 端口未被占用；
3. **核对演示数据库的精确身份**（库名、角色、非超级用户、无角色成员关系、本机回环地址、数据库 OID、实例标记）和结构（迁移版本 0008、恰好 14 张业务表）——任何一项无法确认即停止，不会连接其他数据库；
4. 启动仅限 Fake 模式的后端（`127.0.0.1:18080`），等待 health / ready，并确认 Fake 接口已挂载；
5. 启动客户端窗口 “Smart Track V2”（全程显示 FAKE MODE）。

**请保持这个黑色窗口打开。** 关闭 Smart Track 窗口即结束演示，脚本会自动优雅地停止后端。

## 5. 演示内容（合成数据）

Setup / Reset 后已有：工厂 `DEMO-F01`；产品 `DEMO-P100`（最低分 80，期望计数 10）、`DEMO-P200`（最低分 70，期望计数 8）；批次 `DEMO-B2026-001`、`DEMO-B2026-002`；固定字段 `Line` / `Spec` / `Shift`；7 条已记录的扫描（PASS、LOW_SCORE、COUNT_TOO_SHORT、DUPLICATE、NO_READ 等）。

建议演示流程：

1. **Production Console**：选择 Product `DEMO-P100` 与 Batch `DEMO-B2026-001` → **Lock Batch** → **Start Production**。
2. **扫描与判定**（FakeCamera）：
   - PASS：Barcode `DEMO-0001`，Score `90`，Count `10`
   - LOW_SCORE：`DEMO-0002`，Score `70`，Count `10`
   - COUNT_TOO_SHORT：`DEMO-0003`，Score `90`，Count `5`
   - DUPLICATE：再次使用 `DEMO-0001`（或种子条码 `SEED-0001`）
   - NO_READ：Barcode 留空
   - Camera line：`OCR=DEMO-0004;Score=88;Count=10;SAP=00114503;Model=100 Plus`
   - FakePLC：可选择下一次调用的结果（Success / Failure / Timeout），演示 RED 的剔除请求状态。
3. **History** 页：按 Batch、Product、Result 过滤，Search / Load more。
4. **Export Excel...**：导出当前查询的工作簿并保存到本地。

注意：条码在数据库中**全局唯一且永久占用**；同一条码第二次出现总是 DUPLICATE。想重新演示请执行 Reset。

## 6. 停止

- 正常：关闭 Smart Track 窗口（Start 窗口会自动停止后端）。
- 其他情况：双击 **`Stop-DEMO.cmd`**。它只停止由 Start-DEMO 记录的客户端和后端进程：先请求客户端关闭窗口，再优雅停止后端（超时后才强制结束**该**后端进程）。
  - 若客户端 20 秒内未关闭（可能有对话框），Stop 会提示并保留后端；处理后再运行，或使用 `Stop-DEMO.cmd -Force`。
- Stop **从不**清空或删除任何表或数据库。

## 7. 重置（受保护）

1. 先停止演示。
2. 双击 **`Reset-DEMO.cmd`**，阅读红色提示，**精确输入** `RESET smarttrack_fakedemo` 才会继续（输入其他内容即取消）。
3. 重置工具再次核对精确身份、角色权限、表的所有者与结构，并确认没有其他会话连接；随后在一个事务中**仅清空演示库的 14 张业务表**，再写入 `seed_data.json` 中批准的合成数据。迁移记录与身份标记保留，不删除任何表或数据库。
4. 演示客户端的本地状态目录会被**移动**到 `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\reset-backups\`，不会被删除。

## 8. 日志与故障排查

| 位置 | 内容 |
|---|---|
| `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\run\logs\start-*.log` | Start 窗口记录 |
| `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\run\logs\backend-*.log` | 后端 JSON 日志 |
| `%LOCALAPPDATA%\SmartTrackV2\logs\client-*.log` | 客户端日志（与开发版共用此目录） |

- `REFUSED ...`：安全检查未通过，脚本没有继续。按提示处理（多数情况：PostgreSQL 未启动，或需要重新运行 Setup）。
- 客户端若以 `-1073741819 (0xC0000005)` 退出，Start 窗口会明确提示 ACCESS VIOLATION。请记录时间、最后操作、屏幕内容，保留上述日志，并查看“事件查看器 → Windows 日志 → 应用程序”（Application Error / .NET Runtime）。
- 直接双击 `client\SmartTrack.Client.exe` 不会进入演示：它会以 Production 环境启动并因缺少配置而拒绝运行（设计如此）。请始终使用 `Start-DEMO.cmd`。

## 9. 卸载

1. 运行 `Stop-DEMO.cmd`。
2. 删除演示包目录与 `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\`。
3. 如需移除演示数据库，由 DBA **手动**执行（脚本从不删除数据库）：
   `DROP DATABASE smarttrack_fakedemo;` 然后 `DROP ROLE smarttrack_fakedemo_user;`
