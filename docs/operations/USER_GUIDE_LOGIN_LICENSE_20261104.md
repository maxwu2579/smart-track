# Smart Track V2 使用文档：登录、账号、授权（Owner 版）— 2026-11-04

本文给 Owner（我们公司）用，包含私钥和 SUPER 的内容，**不随安装包发给工厂**。工厂看到的说明在安装目录的 `使用说明.txt` 和 `README_ZH.md`。

软件界面是英文，下文中的按钮和页面名称照界面原样写。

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

## 2. 三种角色

| 能做什么 | SUPER（只在我们公司） | Factory admin（工厂管理员） | Operator（操作员） | 未登录 |
|---|---|---|---|---|
| 看 Console | ✓ | ✓ | ✓ | ✓ |
| 生产：选产品/批次、START、STOP | ✓ | ✓ | ✓ | — |
| 看 History | ✓ | ✓ | ✓ | — |
| 导出 History | ✓ | ✓ | 需勾选 *Allow History export* | — |
| Profiles、Batches、Settings 下所有页面（Camera、PLC、Fixed Fields、Diagnostics、Export Templates、Accounts、Audit Log、License） | ✓ | ✓ | — | — |
| 新建账号 | Operator、Factory admin | 只能 Operator | — | — |
| 修改账号（停用、重置密码、导出权限） | 所有工厂账号 | 只能改 Operator | — | — |

- **SUPER 内置在软件里**，用户名 `super`，密码由 Owner 打包前设置（第 7 节）。工厂没有 SUPER，最多是 Factory admin。
- 新装的电脑上只有 SUPER 一个账号。第一个 Factory admin 由我们用 SUPER 创建。
- STOP 永远可以按，不受登录或授权影响。

---

## 3. 登录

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

**新建账号**
1. 用 SUPER 或 Factory admin 登录。
2. 顶部栏先选好 Factory。
3. 打开 **Settings › ACCOUNTS** → **New account…**。
4. 填写以下几项，然后点 **Save**：
   - *Username*、*Display name*；
   - *Role*：Operator 或 Factory admin。只有 SUPER 能看到 Factory admin 选项。
   - *Password*、*Confirm password*；
   - Operator 要能导出，就勾选 *Allow History export*。

**修改账号**
- 在 *Accounts* 列表里选中一个账号，右边 *Selected account* 可以改：
  - *Display name*；
  - *Active*：取消勾选即停用，这个账号马上不能再登录；
  - *Allow History export*。
- 改完点 **Save changes**。
- 忘记密码：选中账号 → **Reset password…**，设一个新密码。

**记录扫描操作员**
- 同一页的 *Scan records* 里有一个勾选项：*Record the logged-in operator with each scan*。
- 勾上以后，每条扫描记录都会带上当时登录的人。History 里会多一列 Operator，导出文件里也会有这一列。
- 默认不勾选。按工厂的要求决定开不开。

---

## 5. 操作记录（Settings › AUDIT LOG）

自动记录以下事件，记录只能追加，界面里不能删除，也不能修改：

- 登录、登录失败、因输错被锁定、退出；
- 新建账号、修改账号、改密码、重置密码；
- 开始生产、停止生产（带产品、批次和生产场次编号）；
- 改设置：只记录改了哪个页面和哪些字段名，不记录值；
- 输入授权码、管理命令重置授权时钟。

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
3. 打开 **Settings › LICENSE** → **Copy Machine ID**（格式 `XXXX-XXXX-XXXX-XXXX`）→ 发给 Owner。
4. Owner 生成授权码（6.3），发回现场。
5. 在 *Enter a license key* 里粘贴授权码 → **Apply key**。页面会显示 *License updated. It now expires on …*，以及 *Time remaining*。

续费时只做第 3–5 步。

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

---

## 9. 打包前清单

| 项目 | 状态 |
|---|---|
| 授权密钥对（`license_tool.py init`） | 已完成（测试口令，正式前换口令） |
| 内置 SUPER 密码（`make_super_hash.py`） | **待 Owner 运行** |
| 管理脚本加入账号、授权命令 | 已完成 |
| 安装包内 `使用说明.txt`、`安装前说明.txt`、`README_ZH.md` 更新 | 已完成 |
| 版本号 `0.10.0-sm`，迁移 0014 | 已完成 |
| 打包环境安装 `cryptography==44.0.3` | 已完成 |
| 全量测试跑一次 | 打包前做 |
| 备用电脑安装测试 | 打包后做 |

---

## 10. 本机测试版

- 双击 `C:\Dev\SmartTrackV2-RealPlcTest\启动相机测试-完整版2.cmd`。
- 测试账号是 `super`、`admin`、`op1`（不能导出）、`op2`（能导出），密码都是 `test1234`。
- 每次启动都是全新的测试数据库：授权、新建的账号和扫描记录关掉后都会清空。
- 测完先关软件窗口，再在命令行窗口按回车。
