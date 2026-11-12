# Smart Track V2 使用文档：登录、账号、授权（Owner 版）— 2026-11-04

本文给 Owner（我们公司）用，包含私钥和 SUPER 的内容，**不随安装包发给工厂**。工厂看到的说明在安装目录的 `使用说明.txt` 和 `README_ZH.md`，以及客户使用说明 `CUSTOMER_MANUAL_20261105.html`。

软件界面是英文，下文中的按钮和页面名称照界面原样写。

> 2026-11-12 更新：权限改成按功能开关（第 2 节、第 4A 节），新装工厂的开关默认全关，装机时必须先打开（第 6.2 节第 3 步）。文中截图来自测试环境，所以顶部有黄色的 *SIMULATION · CAM + PLC* 标记、右下角有 *TEST BENCH*，正式安装没有。

---

## 1. 文件一览

| 用途 | 位置 | 在哪台电脑 |
|---|---|---|
| 主程序（安装后） | 桌面 “Smart Track V2” | 工厂电脑 |
| 生成授权码 | `C:\Dev\SmartTrackV2\tools\生成授权码.cmd`（双击） | Owner 电脑 |
| 私钥和发码记录 | `%USERPROFILE%\SmartTrackLicense\`（`license_private_key.pem`、`issued.csv`） | Owner 电脑，**不进 GitHub、不进安装包** |
| 设置内置 SUPER 密码 | `C:\Dev\SmartTrackV2\tools\make_super_hash.py` | Owner 电脑，打包前运行一次 |
| 本机测试版 | `C:\Dev\SmartTrackV2-RealPlcTest\启动相机测试-完整版2.cmd` | 只在开发电脑 |

---

## 2. 三种角色和功能开关

还是三种角色，但 Factory admin 和 Operator 能用什么，由**每个工厂的功能开关**决定（第 4A 节）：

- **SUPER**（只在我们公司）：什么都能用，开关管不到 SUPER。
- **Factory admin**（工厂管理员）：SUPER 给这个工厂的 ADMIN 打开了哪些功能，就能用哪些。
- **Operator**（操作员）：ADMIN 在自己有的功能里，再给 OP 打开哪些，就能用哪些。

**固定规则，开关改不了：**

| 能做什么 | SUPER | Factory admin | Operator | 未登录 |
|---|---|---|---|---|
| 看 Console、按 STOP | ✓ | ✓ | ✓ | ✓ |
| 生产：选产品/批次、锁定和解锁批次、START | ✓ | ✓ | ✓ | — |
| 看 History | ✓ | ✓ | ✓ | — |
| Settings › PERMISSIONS（设开关） | ✓ 两列都能改 | ✓ 只能改 OP 那一列 | — | — |
| Settings › PRODUCTION DATA（清空生产数据） | ✓ | — | — | — |
| 新建、修改 Factory admin 账号 | ✓ | — | — | — |
| 顶部切换工厂 | ✓ | ✓ | — | — |
| TEST BENCH（只在测试入口） | ✓ | 需 Diagnostics 开关 | — | — |

**按开关的功能（12 个）：**

| 功能 | 界面上的位置 | 可以开给 ADMIN | 可以开给 OP |
|---|---|---|---|
| Export History | HISTORY 页的 **Export…** | ✓ | ✓ |
| Products and profiles | PROFILES 页 | ✓ | ✓ |
| Batches | BATCHES 页 | ✓ | ✓ |
| SAP mappings | Settings › SAP MAPPINGS | ✓ | ✓ |
| Export templates | Settings › EXPORT TEMPLATES | ✓ | ✓ |
| Fixed fields | Settings › FIXED FIELDS | ✓ | ✓ |
| Diagnostics | Settings › DIAGNOSTICS | ✓ | ✓ |
| Camera settings | Settings › CAMERA | ✓ | **永远不行** |
| PLC settings | Settings › PLC | ✓ | **永远不行** |
| Accounts | Settings › ACCOUNTS（管理 Operator 账号） | ✓ | **永远不行** |
| Audit log | Settings › AUDIT LOG | ✓ | **永远不行** |
| License | Settings › LICENSE | ✓ | **永远不行** |

- 功能关掉时，对应的菜单和页签直接不显示。后端也按同样的开关检查，不只是界面上藏起来。
- Camera 和 PLC 的设置存在工厂电脑本机的文件里，后端管不到，只能在界面上挡住。懂电脑的人直接改文件还是能改。
- **SUPER 内置在软件里**，用户名 `super`，密码由 Owner 打包前设置（第 7 节）。工厂没有 SUPER，最多是 Factory admin。
- 新装的电脑上只有 SUPER 一个账号。第一个 Factory admin 由我们用 SUPER 创建。
- STOP 永远可以按，不受登录、开关或授权影响。

下图是 Operator 只有 *Export History* 和 *Diagnostics* 时看到的界面：顶部只有 CONSOLE、HISTORY、SETTINGS，Settings 里只有 DIAGNOSTICS，没有 TEST BENCH。

![Operator 登录后的界面](images/manual_20261112/op-settings.png)

---

## 3. 登录

![登录窗口](images/manual_20261112/login.png)

- 点右上角的用户按钮 → 输入 *Username* 和 *Password* → **Log in**。
- 登录后点同一个按钮，可以选：
  - **Switch user…**：换人登录，**生产不会停**。
  - **Change password…**：改自己的密码。
  - **Log out**：退出。正在进行的生产也不会停。
- 密码 8–128 位。用户名以英文字母开头，可以用字母、数字和 `_ . -`，最长 64 位，不区分大小写。
- **连续输错 5 次，锁定 5 分钟。** 等 5 分钟，或者在工厂电脑上运行管理命令 `account-unlock` 立即解锁（第 8 节）。
- 24 小时没有任何操作会自动退出，界面提示 *Your session has ended. Log in again.*

---

## 4. 账号管理（Settings › ACCOUNTS）

Factory admin 要有 *Accounts* 开关才能打开这一页，而且只能管 Operator。SUPER 永远能打开。

![ACCOUNTS 页面](images/manual_20261112/accounts.png)

**新建账号**
1. 用 SUPER 或 Factory admin 登录。
2. 顶部栏先选好 Factory。
3. 打开 **Settings › ACCOUNTS** → **New account…**。
4. 填写以下几项，然后点 **Save**：
   - *Username*、*Display name*；
   - *Role*：Operator 或 Factory admin。只有 SUPER 能看到 Factory admin 选项。
   - *Password*、*Confirm password*。

<img src="images/manual_20261112/new-account.png" alt="New account 窗口" width="240">

- 以前每个 Operator 单独勾选的 *Allow History export* **已经取消**。Operator 能不能导出，改成整个工厂一起设：PERMISSIONS 里 OP 那一列的 *Export History*（第 4A 节）。升级时，原来只要有一个 Operator 勾了导出，这个工厂的 OP 就打开导出。

**修改账号**
- 在 *Accounts* 列表里选中一个账号，右边 *Selected account* 可以改：
  - *Display name*；
  - *Active*：取消勾选即停用，这个账号马上不能再登录。
- 改完点 **Save changes**。
- 忘记密码：选中账号 → **Reset password…**，设一个新密码。

**记录扫描操作员**
- 同一页的 *Scan records* 里有一个勾选项：*Record the logged-in operator with each scan*。
- 勾上以后，每条扫描记录都会带上当时登录的人。History 里会多一列 Operator，导出文件里也会有这一列。
- 默认不勾选。按工厂的要求决定开不开。

---

## 4A. 功能开关（Settings › PERMISSIONS）

每个工厂一张表：行是 12 个功能，列是 ADMIN 和 OP。打勾、点保存，马上生效。

![SUPER 看到的 PERMISSIONS 页面](images/manual_20261112/permissions-super.png)

**SUPER 怎么用**
1. 顶部栏先选好 Factory（开关是每个工厂分开的）。
2. 打开 **Settings › PERMISSIONS**。
3. 在 *ADMIN* 列勾选这个工厂的 Factory admin 能用的功能 → **Save ADMIN**。
4. 需要的话，在 *OP* 列勾选 Operator 能用的功能 → **Save OP**。工厂还没有 Factory admin 时（例如装机时），SUPER 可以直接设好 OP。
5. 一次只保存一列。两列都改了，要分别点两个保存按钮。

**Factory admin 看到的样子**：ADMIN 列是灰色的，只能看不能改；只有 **Save OP** 按钮；OP 列只能勾 ADMIN 列已经有的功能。

![Factory admin 看到的 PERMISSIONS 页面](images/manual_20261112/permissions-admin.png)

**规则**
- OP 列只能勾 ADMIN 列已经打开的功能。最后一列 *Operator availability* 会写明：*Available*（可以开给 OP）、*Enable ADMIN first*（ADMIN 还没有）、*Never available to operators*（OP 永远不行，格子是暗的）。
- **SUPER 关掉 ADMIN 的某个功能时，OP 的同一个功能也一起被关掉。** 以后 SUPER 再给 ADMIN 打开，OP 不会自动拿回来，要 ADMIN 再勾一次。
- 已经登录的人，在下一次点菜单、切换页面时拿到新的权限，不用重新登录。正停在一个刚被关掉的页面上时，下一次操作会被后端拒绝；切换页面后，这个页面就不再显示。
- 两个人同时改同一个工厂的开关，后保存的人会被提示数据已过期，按 **Reload** 重新读取再改。
- 每次保存都记进操作记录（第 5 节），写明哪个角色开了什么、关了什么，以及连带关掉的 OP 功能。

**默认值**
- **新装的工厂：全部关闭。** Factory admin 登录后什么设置都没有，连 History 导出也没有，直到 SUPER 打开。所以装机时一定要做第 6.2 节第 3 步。
- **从旧版升级的工厂：ADMIN 全部打开**，和升级前一样；OP 只在原来有人勾过导出时打开 *Export History*。

---

## 5. 操作记录（Settings › AUDIT LOG）

自动记录以下事件，记录只能追加，界面里不能删除，也不能修改：

- 登录、登录失败、因输错被锁定、退出；
- 新建账号、修改账号、改密码、重置密码；
- 开始生产、停止生产（带产品、批次和生产场次编号）；
- 改功能开关（*Role permissions changed*）；
- SAP 拣货单导入、自动导出写出文件、清空生产数据；
- 改设置：只记录改了哪个页面和哪些字段名，不记录值；
- 输入授权码、管理命令重置授权时钟。

![AUDIT LOG 页面](images/manual_20261112/audit-log.png)

---

## 6. 授权

### 6.1 规则

- **授权只拦 START。** 没有授权或授权过期时按不了 START；生产中途到期也**不会停**，STOP 一直能按。
- 剩不到 3 天时，顶部出现黄色提醒：*The license expires in … Renew it in Settings › LICENSE.*
- 授权码有 4 种时长：3 天、1 周（7 天）、1 月（30 天）、1 年（365 天）。
- **起算时间**：从授权码生成日的**第二天 0 点（UTC，即北京时间 8:00）**起算，生成当天不计入时长。
  - 例：11-04 生成的 3 天码，到期时间是 11-08 08:00（北京时间）。
- **续费**：还没到期时，新码的时长接着现在的到期日往后加；已经过期的，从新码的起算时间开始算。
  - 例：现在 12-07 到期，再输一个 30 天码，变成 01-06 到期。
- 每个码**只能用一次**，必须在生成后 **14 天内**输入。
- 码绑定一台电脑的 Machine ID。换电脑、重装 Windows 以后，Machine ID 会变，要重新发码。
- 到期时间每次都根据签过名的授权码重新算，工厂改数据库延长不了到期时间。
- **改电脑时间**：
  - 时间往回调超过 24 小时，状态会变成 *The computer's clock was set back*，START 被拦住。把时间改回正确就恢复。
  - 如果电脑时间曾被调到很久以后、又改回来，也会被判为往回调。这种情况在工厂电脑上运行 `license-clock-reset`（第 8 节）。这个命令不改变到期时间。

### 6.2 新电脑开通流程（现场）

1. 安装，然后第一次双击桌面图标，填写工厂和工位（见 `使用说明.txt`）。
2. 用 **SUPER** 登录 → **Settings › ACCOUNTS** → 给工厂建一个 **Factory admin**，需要的话再建几个 Operator。
3. **打开功能开关**：**Settings › PERMISSIONS** → 按和客户谈好的范围勾 ADMIN 列 → **Save ADMIN**；需要的话再勾 OP 列 → **Save OP**（第 4A 节）。**不做这一步，客户的 Factory admin 什么都改不了。**
4. 打开 **Settings › LICENSE** → **Copy Machine ID**（格式 `XXXX-XXXX-XXXX-XXXX`）→ 发给 Owner。
5. Owner 生成授权码（6.3），发回现场。
6. 在 *Enter a license key* 里粘贴授权码 → **Apply key**。页面会显示 *License updated. It now expires on …*，以及 *Time remaining*。
7. 用客户的 Factory admin 账号登录一次，确认看到的菜单和谈好的一致。

续费时只做第 4–6 步。

![LICENSE 页面](images/manual_20261112/license.png)

### 6.3 生成授权码（Owner 电脑）

1. 双击 `C:\Dev\SmartTrackV2\tools\生成授权码.cmd`。
2. 依次输入：
   - **私钥口令**：不回显；
   - **Machine ID**：带不带横线、大写小写都可以；
   - **时长**：1 = 3 天，2 = 1 周，3 = 1 月，4 = 1 年；
   - **备注**：例如工厂名，可以留空。
3. 屏幕会显示授权码、Machine ID、时长，以及“须在 YYYY-MM-DD 之前输入”。复制授权码发给工厂。
4. 每次发码都会在 `issued.csv` 追加一行（时间、Machine ID、天数、key_id、备注）。授权码本身**不记录**。

其他命令，在 `C:\Dev\SmartTrackV2` 下运行：

```
backend\.venv\Scripts\python.exe tools\license_tool.py verify <授权码>
backend\.venv\Scripts\python.exe tools\license_tool.py change-passphrase
```

- `verify`：工厂说码用不了时，用它检查签名，并显示码里的 Machine ID、时长和生成日。不需要口令。
- `change-passphrase`：换私钥口令，密钥本身不变。已经发出的码和已经安装的电脑都不受影响。

### 6.4 私钥保管与交接

- **私钥文件夹**：`%USERPROFILE%\SmartTrackLicense\`。
- **备份**：整个文件夹拷到加密 U 盘，口令另外记住。
- **丢了会怎样**：私钥或口令丢了，就再也不能给已经装好的电脑发码，只能重新生成密钥、重新打包、重新安装。
- **重新生成的后果**：重新运行 `init` 生成新密钥，以前发出的码全部作废，已经装好的电脑也全部不认新码。
- **不要外传**：私钥、口令、授权码文本都不要发到聊天、邮件或 GitHub。
- **交接给公司**：
  1. 拷贝 `SmartTrackLicense` 文件夹和仓库到对方电脑。
  2. 当面告诉对方口令。
  3. 对方马上运行 `change-passphrase`，换成自己的口令。
- 现在发码工具依赖开发电脑上的 `C:\Dev\SmartTrackV2\backend\.venv`。给公司用的独立发码工具包**还没做**。
- 现在用的是测试口令。正式使用前运行 `change-passphrase` 换成正式口令即可，不用重新生成密钥。

---

## 7. 内置 SUPER 密码（打包前一次）

在 `C:\Dev\SmartTrackV2` 下运行：

```
backend\.venv\Scripts\python.exe tools\make_super_hash.py
```

- 输入两次密码，不回显，至少 16 位。软件里只保存 PBKDF2 哈希，不保存密码。
- 运行后要重新打包。之后新装的电脑，SUPER 用这个密码。
- 已经装好的电脑保留原来的 SUPER 密码，不受影响。
- 所有新装的电脑 SUPER 密码相同，务必保密。如果担心泄露，可以在每台工厂电脑上用 SUPER 登录 → **Change password…**，单独改掉。
- 没有设置 SUPER 密码或授权公钥时，`build.py` 会拒绝打包，并提示该运行哪个工具。

---

## 8. 管理命令（工厂电脑）

在安装目录（安装版为 `C:\Program Files\SmartTrackV2`）打开 PowerShell。必须使用当初完成首次设置的 Windows 账户：

```powershell
.\Manage-SmartTrack.cmd -Kind production account-list
.\Manage-SmartTrack.cmd -Kind production account-unlock --username admin
.\Manage-SmartTrack.cmd -Kind production account-add --factory-code F01 --role FACTORY_ADMIN
.\Manage-SmartTrack.cmd -Kind production license-status
.\Manage-SmartTrack.cmd -Kind production license-clock-reset
```

| 命令 | 用途 |
|---|---|
| `account-list` | 列出所有账号：用户名、角色、工厂、是否启用 |
| `account-unlock` | 立即解除输错密码造成的锁定 |
| `account-add` | 新建 Factory admin 或 Operator（`--role OPERATOR`）。会提示输入用户名、显示名和密码（密码输入两次，不回显）。用于 Factory admin 忘了密码、我们又不在现场时，先建一个新的 Factory admin |
| `license-status` | 显示 Machine ID、授权状态和到期时间（UTC） |
| `license-clock-reset` | 电脑时钟被调乱、又改正以后，让软件接受当前时间；到期时间不变 |

### 8A. 没有 station 凭据时（现场排查）

客户端启动后，顶部显示黄色的 *No backend business connection is configured (no station credential). The operator areas are inactive.*，就是这台电脑的 station 凭据文件丢了或没配好。这时：

- 登录按钮不显示，谁都不能登录；
- 只能打开 CONSOLE 和 **Settings › DIAGNOSTICS**。Camera、PLC 等其他设置页都打不开；
- 让现场在 DIAGNOSTICS 点 **Export diagnostics…**，把诊断包发给我们（步骤见 `现场出问题时如何发送诊断包.md`）。诊断包里没有数据库、密码和图片。

![没有 station 凭据时只能打开 DIAGNOSTICS](images/manual_20261112/no-credential.png)

### 8B. 清空生产数据（只有 SUPER）

上线前清掉调试时的扫描记录：**Settings › PRODUCTION DATA**。先停生产；页面显示现在有多少条扫描、批次和 SAP 对照；可以选择一起清掉批次和 SAP 对照；清之前会自动备份数据库。产品、判定门槛、设置、账号、授权、导出模板和操作记录都保留。详细说明见客户使用说明第 11.5 节。

![PRODUCTION DATA 页面](images/manual_20261112/production-data.png)

---

## 9. 打包前清单

| 项目 | 状态 |
|---|---|
| 授权密钥对（`license_tool.py init`） | 已完成（测试口令，正式前换口令） |
| 内置 SUPER 密码（`make_super_hash.py`） | **待 Owner 运行** |
| 管理脚本加入账号、授权命令 | 已完成 |
| 安装包内 `使用说明.txt`、`安装前说明.txt`、`README_ZH.md` 更新 | 已完成 |
| 版本号 `0.10.0-sm`，迁移 0014 | 已完成（0.10.0-sm 那一版） |
| 下一版：迁移到 0019（SAP 0015–0018、功能开关 0019），版本号 | **打包时定** |
| 打包环境安装 `cryptography==44.0.3` | 已完成 |
| 全量测试跑一次 | 打包前做。功能开关那一轮完整跑过一次，有 5 项失败，修好后只重跑了相关的 176 项 |
| 安装包内 `使用说明.txt` 写上"装机后先在 PERMISSIONS 打开 ADMIN 开关" | **打包时做** |
| 备用电脑安装测试 | 打包后做 |

---

## 10. 本机测试版

- 双击 `C:\Dev\SmartTrackV2-RealPlcTest\启动相机测试-完整版2.cmd`。
- 测试账号是 `super`、`admin`、`op1`（不能导出）、`op2`（能导出），密码都是 `test1234`。
- **注意：** 这是功能开关之前的测试版。按人勾选导出已经取消，这个启动脚本下次用新代码之前要先改，否则可能起不来，或者 `op1`、`op2` 的导出权限不再不同。
- 每次启动都是全新的测试数据库：授权、新建的账号和扫描记录关掉后都会清空。
- 测完先关软件窗口，再在命令行窗口按回车。
