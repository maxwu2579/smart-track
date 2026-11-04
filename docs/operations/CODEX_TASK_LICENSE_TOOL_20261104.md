# Codex 任务：授权码生成工具（Owner 电脑专用，第 5 步）— 2026-11-04

工作目录：`C:\Dev\SmartTrackV2`。先读 `docs/operations/PLAN_LOGIN_AND_LICENSE_20261103.md` 的“授权”部分，再读 `backend/app/domain/license.py`。授权码格式已经由 4a 定好，工具只能用那里的函数，不要另写一套。

工具只在 Owner 的电脑上用：
- 生成 Ed25519 密钥对：私钥加密保存在仓库外，公钥写进软件。
- 按 Machine ID 和时长生成授权码。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、客户端。
- **私钥绝不进仓库、绝不出现在输出里。**
  - 私钥保存在 `%USERPROFILE%\SmartTrackLicense\license_private_key.pem`，用 PKCS8 加密（`BestAvailableEncryption`），口令由 Owner 输入（`getpass`，不回显，至少 12 个字符，输两次）。
  - 仓库的 `.gitignore` 加上 `*.pem`、`license_private_key*` 作为保险。
- **不运行 `init`、不生成真的密钥对、不改 `license_public_key.py` 的值。** 那一步由 Owner 自己做。测试只用临时目录。
- 风格与 `tools/make_super_hash.py` 一致：
  - 只用标准库和 `cryptography`。
  - 复用 `backend/app/domain/license.py` 的 `format_key`、`machine_hash` 等函数。
  - 改写文件的逻辑做成纯函数，方便测试。
- **不跑全量测试**，只跑第 4 节。

## 1. 工具 `tools/license_tool.py`

**`init`**
- 私钥文件已经存在时**拒绝**，并说明原因：重新生成会让以前发出的所有授权码、以及已经装好的电脑全部失效。
- 生成密钥对，按第 0 节保存私钥。
- 把公钥（32 字节原始格式的 Base64）写进 `backend/app/domain/license_public_key.py`：
  - 写入前确认文件就是 4a 定的格式。
  - 原来不是 None 时也拒绝，除非加 `--replace-public-key`。
- 最后提示，提示用中文，这是 Owner 自己的工具：
  - 备份 `%USERPROFILE%\SmartTrackLicense\` 整个文件夹到安全的地方（例如加密 U 盘），并记住口令。私钥或口令丢了，就不能再给已经装好的电脑发授权码。
  - 重新打包后，新装的电脑才认这个公钥。

**`issue --machine <Machine ID> --duration 3d|1w|1m|1y [--note 文字]`**
- Machine ID 接受 `A1B2-C3D4-E5F6-0718`，也接受去掉横线、小写的写法；格式不对就拒绝。
- 时长对应：3d=3、1w=7、1m=30、1y=365 天。
- 输入口令，加载私钥。
- 检查私钥对应的公钥，和仓库里 `license_public_key.py` 的值是否相同：不同就警告，并要求输入 `yes` 才继续。
- 生成载荷：`version=1`、随机 `key_id`、`machine`、`issued_day=今天(UTC)`、`duration_days`。签名后用 `format_key` 输出授权码。
- 屏幕上显示：授权码、Machine ID、时长、“须在 YYYY-MM-DD 之前输入”（生成日 + 14 天）。
- 追加一行到 `%USERPROFILE%\SmartTrackLicense\issued.csv`：时间(UTC)、Machine ID、时长天数、key_id 十六进制、note。**授权码本身不写进去。**

**没有参数时：交互模式**
- 依次问：Machine ID、时长（1–4 选一个）、备注。
- 然后照 `issue` 做。
- 方便 Owner 双击使用。

**`verify <授权码> [--machine ...]`**
- 用仓库里的公钥检查签名，显示授权码里的内容：Machine ID、时长、生成日期、key_id。
- 不需要私钥。
- 用来排查“工厂说码不能用”。

## 2. 双击入口

- 新文件 `tools/生成授权码.cmd`：用 `C:\Dev\SmartTrackV2\backend\.venv\Scripts\python.exe` 运行 `tools\license_tool.py`，不带参数，进入交互模式。结束后暂停，让 Owner 能复制授权码。

## 3. 打包前检查（`packaging/same_machine/build.py`）

- 开头先检查：`backend/app/domain/license_public_key.py` 的 `LICENSE_PUBLIC_KEY` 为 None，或者 `backend/app/domain/builtin_super.py` 的 `BUILTIN_SUPER_PASSWORD_HASH` 为 None，就拒绝打包。
  - 提示要说清楚该运行哪个工具：`license_tool.py init` 或 `make_super_hash.py`。
- 只改检查，不运行打包。

## 4. 验证（只做这些）

- 新增 `backend/tests/test_license_tool.py`，最多 8 个测试，全部用临时目录和临时密钥：
  - `init` 用到的改写函数：替换公钥值；拒绝格式不对的目标文件；原来已有值、又没有 `--replace-public-key` 时拒绝。
  - 私钥文件已经存在时，`init` 拒绝。
  - `issue` 生成的授权码能被 `app.domain.license.parse_key` 和 `verify_key` 通过，并且机器、时长、生成日正确。
  - Machine ID 输入的各种写法都能解析；写错就拒绝。
  - `issued.csv` 里没有授权码文本和私钥内容。
  - `build.py` 的检查函数：公钥或 SUPER 哈希为 None 时拒绝。为了能测，把它做成一个纯函数。
- 只跑：`tests/test_license_tool.py`、`tests/test_license.py`（在 `backend` 目录下）。
- 用后端 `.venv` 的 Python。

## 5. 报告

简短回复：
- 改了哪些文件、测试结果。
- Owner 第一次使用时要做的步骤，按顺序写成 3–5 条。
