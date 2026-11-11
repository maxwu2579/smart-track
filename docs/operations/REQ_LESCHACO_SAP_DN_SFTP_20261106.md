# 需求记录：SAP → DN 对照、纸箱条码、SFTP 收发（Leschaco）— 2026-11-06

来源：2026-11-06 的 Leschaco 现场检查，以及旧版 Smart Track（AntBridge ClientA.FactoryApp）的配置、数据库和页面。**2026-11-10 Owner 决定要做**，包括自动导出到 `outgoing`。现场的 SFTP 售后已经结束，以后只做 V2 的功能开发。

不含任何密码。旧版的数据拷贝含明文 SFTP 密码和用户 PIN，**不进仓库**。

## 1. 现场环境

| 项目 | 值 |
|---|---|
| 工控机 | `172.30.235.94` 和 `192.168.3.10`（同一网卡） |
| SFTP | 本机 OpenSSH，端口 22，账户 `sftp_leschaco`，限制在 `C:\SFTP\sftp_leschaco` |
| SFTP 文件夹 | `incoming`、`processed`、`failed`、`test`，以及 2026-11-06 新建的 `outgoing` |
| 相机 | `192.168.3.100:8500` |
| PLC | MX Component，逻辑站 1，剔除位 **`M1000`**，100 ms 脉冲（不是 M420，须向 PLC 工程师确认） |
| 旧版 OCR 分数门槛 | 30% |

Leschaco 的 EDI 系统（Seeburger）从外网经端口转发，把 CSV 上传到工控机的 SFTP。

## 2. 拣货单 CSV（Leschaco → Smart Track）

- 文件名：`Picklist_<拣货单号>.csv`，例如 `Picklist_259269112.csv`。
- 内容：

  ```
  SAP,DN NUMBER,CUSTOMER
  113301,S26082000008,HIGH N LUBRICANT SDN BHD
  ```

- 每行一个 SAP 编码，对应一个 DN 号和一个客户。**没有批次号列**，只按 SAP 编码对应。
- 旧版每 60 秒读一次 `/test`，读完移到 `/processed`。Leschaco 预计会上传到 `incoming`，所以这两边需要统一。

## 3. 纸箱条码

- **标签下方的长条码是 20 位数字：** SAP 6 位、批次 7 位、未知 7 位。

  | 纸箱 | 条码 | SAP | 批次 | 后 7 位 |
  |---|---|---|---|---|
  | 1 | `11332211139066892629` | 113322 | 1113906 | 6892629 |
  | 2 | `11281111160327289956` | 112811 | 1116032 | 7289956 |

  纸箱 1 的标签上印着 SAP 113322、批次 1113906、箱号 0954/1000、日期 31.07.2026。
- **右上角是 13 位 EAN 商品条码**，例如 `3374650421858`。Motul 的厂商代码是 `3374650`，所以这类条码都以它开头。这不是我们要的条码。
- 后 7 位的含义还不知道。要比较同一批次的两个纸箱才能判断，先原样保存。
- **旧版的错误数据都来自没有检查条码长度：**
  - 有人扫了 EAN，被拆成 SAP 337465 / 批次 0462004，共 17 条；
  - 有一次截了 20 位条码的后 13 位，得到 SAP 112788 / 批次 6678558。

## 4. 旧版的做法

1. CSV 读入 DeliveryMappings 表（SapCode、DnNumber、CustomerName）。同一个 SAP 编码再来一次时覆盖旧值。页面上也能手动新增或修改。
2. 在 Console 选产品（Active Product Template），扫纸箱条码，得到 SAP 编码和批次号，然后锁定批次。
3. 每条扫描记录都存：SAP、批次、SIRIM 序列号、DN、客户、品牌、型号、类型、规格、包装、时间。**DN 和客户是扫描那一刻抄进去的**，以后改对照表，旧记录不变。
4. 查不到对照时，DN 记成 `UNMAPPED`，客户记成 `UNKNOWN`，不提示。
5. 不会把扫描数据传到 SFTP。只能在 History Logs 手动导出 CSV。

旧版数据库的情况（截至 11-05，共 1062 条记录）：

- 56% 没有 SAP 和批次；
- 331 条是 UNMAPPED；
- 只有 451 个不同的序列号，重复的没有标记；
- 143 条是长度不足 10 位的乱码序列号。正常格式是 `THA` 加 7 位数字。

## 5. V2 若要做，范围草案

1. **CSV 导入：**
   - 定时读取配置好的 SFTP 文件夹，存进 SAP → DN/客户 对照表；
   - 读完把文件移到 `processed`，格式不对的移到 `failed`；
   - 记一条操作记录；
   - 防止读到还没传完的文件，例如等文件大小不再变化再读。
2. **对照表页面：** 可以查看、搜索、手动修改，修改要记操作记录。
3. **纸箱条码：**
   - 只接受 20 位数字，按 6 + 7 + 7 拆开；
   - 扫到 13 位 EAN 时，明确提示扫错了条码；
   - SAP 编码在对照表里查不到时，也要明确提示。
4. **扫描记录：**
   - 扫描时把 SAP、批次、DN、客户抄进记录；
   - History 页面和导出模板都要加上这几列。
5. **自动导出到 SFTP `outgoing`（如果 Leschaco 需要）：** 发送频率、包含哪些列、文件命名、对方取走后文件怎么处理，都还要向 Leschaco 确认。
6. **Windows 权限：** Smart Track 的运行账户只授权到这几个子文件夹，不改 SFTP 根目录的权限。

## 6. 2026-11-06 讨论的设计建议（还没定，下周继续）

结论：用现场的说明书（*Sftp_setup.docx*）和拿到的资料，**可以在 V2 里复刻并升级这个功能**。V2 和 SFTP 装在同一台工控机上，**直接读写本机文件夹**，不做 SFTP 客户端，也不存 SFTP 密码。

| # | 问题 | 建议 |
|---|---|---|
| 1 | 谁读 CSV | 后端，每 60 秒一次；软件关着时传来的文件，下次启动时补读 |
| 2 | 文件夹在哪里设置 | 用管理命令，例如 `sap-import --factory-code F01 --folder <路径>`，界面上不能设路径 |
| 3 | CSV 有问题 | 整个文件不收，移到 `failed` 并写明原因；同一个 SAP 再来就覆盖；同一文件里同一个 SAP 对应不同 DN 时，整个文件不收 |
| 4 | 产品和 SAP | **已定（Owner 2026-11-06）**：不加新字段，**Product code 直接填 SAP 编码**（例如 `113322`）。<br>扫到 20 位数字时：前 6 位按 Product code 选中产品，第 7–13 位作为批次号，后 7 位原样保存。<br>现有的 Product barcode / Product code 完全匹配规则保留，其他工厂照常使用。<br>前 6 位找不到时拒绝，提示 *Unknown SAP code* |
| 5 | 扫纸箱后的批次 | **已定（Owner 2026-11-06）：自动创建。**<br>批次不存在 → 新建（code = 批次号，关联该产品）并锁定；<br>已存在且关联同一产品 → 直接使用并锁定；<br>已存在但关联别的产品 → 拒绝，提示批次与产品不符。<br>操作员**只能通过扫纸箱**创建批次，Batches 页面仍只限管理员；每次自动创建都记操作记录 |
| 6 | 查不到 DN | 允许生产，Console 上明显提示；每扫一个产品都查一次，写进当条记录 |
| 7 | 自动导出到 `outgoing` | **已定（Owner 2026-11-10）：要做。** Leschaco 的具体要求未知，全部做成可设置，见第 8 节 |
| 8 | 旧版数据 | 不迁移；对照表重新导入一次 |

要交付的内容：
1. **功能本身**：分期实现，见第 5 节。
2. **安装工程师说明**：
   - 检查 SFTP 服务器，按 *Sftp_setup.docx* 做，另外补上防火墙和密码过期两项检查；
   - 设置导入文件夹和文件夹权限；
   - 测试方法。
   - 参考 `Setup-CameraFtp.cmd`，做一个双击运行的设置脚本。
3. **客户使用说明**：在 `CUSTOMER_MANUAL_20261105.html` 里加一节，内容包括：
   - 扫哪个纸箱条码，扫错时会提示什么；
   - Console 上的 SAP、批次、DN、客户；
   - 对照表页面；
   - History 和导出文件新增的列。

## 7. 待确认

- ~~Seeburger 上传到 `/test` 还是 `/incoming`？~~ 已定（Owner 2026-11-10）：**`incoming`**。`test` 是 Owner 当时测试自己建的。
- ~~纸箱条码后 7 位是什么意思？~~ Owner 2026-11-10：先不管，原样保存（Carton extra）。
- ~~剔除位是 `M1000` 还是别的地址？~~ Owner 2026-11-10：按 PLC 工程师的设定。以前是 `M420`，现在改为 **`M1000`**。这是现场设置（SETTINGS › PLC 的剔除信号地址），不改代码。
- ~~自动导出：Leschaco 要哪些列、多久一次、文件名有没有规定？~~ 已定（Owner 2026-11-10）：先用第 8 节的默认做法。
  - 每次 Unlock Batch 导出这个批次，一个批次一个文件。
  - 文件名固定为 `SmartTrack_<工厂>_<批次>_<yyyyMMdd-HHmmss>.csv`。
  - 列用 CSV 导出模板设置（按工厂，每个客户可以不同），参照旧版导出的列来建。
  - Leschaco 拿到文件后有意见再调整；以后有客户规定文件名格式时，再把文件名做成可设置。
- ~~产品和 SAP 编码是什么关系？~~ 已定：Product code = SAP 编码（第 6 节第 4 条）。

## 8. 自动导出到 `outgoing`（2026-11-10 定的默认做法）

| 项目 | 做法 |
|---|---|
| 谁写文件 | 后端直接写本机文件夹，不做 SFTP 客户端。Seeburger 用 SFTP 从 `outgoing` 取走 |
| 文件夹 | 用管理命令设置，例如 `sap-export --factory-code F01 --folder <路径>`；界面上不能设路径 |
| 有哪些列 | 默认使用 History 格式的 CSV，另加 SAP、DN、Customer、Carton extra（后 7 位）；可用 `--template <模板名>` 选择 CSV **Export Template**。History 格式用本地时间，`--utc-offset-minutes` 默认 480（UTC+8），手动 History .xlsx 仍用 UTC |
| 什么时候导出 | 默认：**每次 Unlock Batch**，导出这个批次一个文件。<br>也可以改成**每 N 分钟**导出一次，只导出上次之后的新记录 |
| 文件名 | `SmartTrack_<工厂>_<批次>_<yyyyMMdd-HHmmss>.csv`，同名就加序号，不覆盖 |
| 防止读到半个文件 | 先写到 `C:\ProgramData\SmartTrackV2` 下的暂存文件夹，写完再整个移进 `outgoing`（同一个磁盘，移动是一步完成的） |
| 不重复、不漏 | 记住每条记录是否已导出。失败的下次重试，不会重复导出。**2026-11-10 Owner 定方案 A：** 文件移进 `outgoing` 后、记为已送达前中断，恢复时只要暂存文件夹里已经没有这个文件，就当作已送达，不重新导出（Seeburger 可能已经取走）。代价：有人手动删了暂存文件时，那一批会漏导出 |
| 出错 | Console 顶部提示，Diagnostics 显示最后一次导出的时间和错误，写操作记录。**导出失败不影响生产** |
| 取走后的文件 | Smart Track 不删 `outgoing` 里的文件，由 Seeburger 取走或删掉 |

## 9. 拆成 Codex 任务（按顺序，每个任务只做一件事）

1. **后端：SAP → DN 对照表和 CSV 导入**：数据表、每 60 秒读文件夹、移到 `processed`/`failed`、管理命令 `sap-import`、操作记录。
2. **客户端：对照表页面**：查看、搜索、手动修改（只限管理员）。
3. **纸箱条码**：Console 扫 20 位条码后选产品、自动建批次并锁定；扫到 EAN 或位数不对时明确提示；查不到 SAP 时拒绝。
4. **扫描记录加 SAP、DN、Customer、Carton extra**：写进每条记录，History 显示，Export Template 可选。
5. **自动导出到 `outgoing`**：第 8 节。
6. **文档**：安装工程师说明、双击运行的设置脚本、客户说明书加一节。
7. **扫到别的产品时询问是否更换**：见第 10 节第 1 条。可以和任务 3 一起做。
8. **SUPER 清空生产数据**：见第 10 节第 2 条。分成后端（8a）和客户端页面（8b）两个任务。

**任务书**（2026-11-10 写好）：一次只发一个。8a 和 1 都要改 `main.py` 和 `cli.py`，同时做会互相冲突。
- 任务 1 → `CODEX_TASK_SAP_IMPORT_BACKEND_20261110.md`
- 任务 7 → `CODEX_TASK_SCAN_SWITCH_PROMPT_20261110.md`
- 任务 8a → `CODEX_TASK_CLEAR_DATA_BACKEND_20261110.md`

其余任务要用到这三个任务的结果，等它们做完再写。

**2026-11-10 更新：** Owner 决定不再逐个发任务书，任务 1–8 一起直接开发，做完后统一验收。实现要点：

| 任务 | 实现 |
|---|---|
| 1 | 迁移 `0015`（`sap_mappings`、`sap_import_settings`），`app/domain/sap_mapping.py`、`app/application/sap_import.py`，管理命令 `sap-import`、`sap-import-status`；后台线程只在 `serve` 下运行 |
| 2 | Settings › **SAP MAPPINGS**：查看、搜索、手动修改和删除（管理员），导入和导出状态 |
| 3 | 20 位纸箱条码：`CartonBarcode`（客户端），`POST /products/{id}/carton-batch` 自动建批次（操作员可用，记 `batch_created_by_carton`）；EAN 和位数不对时提示 |
| 4 | 迁移 `0016`：`scan_history` 加 `sap_code`、`dn_number`、`customer`、`carton_extra`，扫描时由后端抄入；History 加四列；导出模板可选 |
| 5 | 迁移 `0017`：`sap_export_settings`、`sap_export_requests`、`sap_export_files`、`sap_exported_scans`；`app/application/sap_export.py`，管理命令 `sap-export`、`sap-export-status` |
| 6 | `GUIDE_SAP_SFTP_INSTALL_20261110.md`、`deploy/sftp/Setup-SapFolders.cmd`、客户说明书第 11 节 |
| 7 | Codex 已完成（`product_switched`）；纸箱条码走同样的询问 |
| 8 | 后端 `POST /factories/{id}/production-data/clear`（SUPER，先备份），Settings › **PRODUCTION DATA**（只有 SUPER 看得到）；可选同时清空批次和 SAP 对照表 |

## 10. 旧版软件的用户反馈（2026-11-10），V2 要解决

### 1. 扫码不能正确跳到对应产品；扫到别的产品要提示是否更换

V2 现在的做法（`ProductionConsoleView.SelectResolvedProductAsync`）：
- 扫到的码和 Product code 或 Product barcode 完全相同：批次没锁定就直接切换，不询问；批次已锁定就拒绝，提示 *Product is locked*。
- 码不认识：提示 *Unknown product code*；管理员会多一个"是否去建产品"的询问。
- 20 位纸箱条码现在会被当成不认识的码，要等任务 3 做完才能识别。

要改成：

| 当前状态 | 扫到别的产品时 |
|---|---|
| 还没选产品 | 直接选中，不询问（和现在一样） |
| 已选产品，批次没锁定 | 询问 *Current product A. Switch to B?*，默认按钮是 No |
| 已选产品，批次已锁定，已停止 | 询问 *Unlock batch X and switch to B?*，默认 No。选 Yes 后解锁、切换；如果是纸箱条码，再建好或选中新批次并锁定 |
| 正在生产 | 不询问，直接拒绝，提示先按 STOP。**生产中途绝不切换** |
| 扫到同一个产品 | 不做任何事（和现在一样） |

每次因为扫码切换产品，都写一条操作记录。

### 2. 数据库不能手动清空：SUPER 账号要能清空

V2 现在没有任何清空功能，只有管理命令 `backup` 和 `restore`。

要加：**Settings 里只有 SUPER 能看到的 *Clear production data…***

- **清空的内容：**
  - 选中工厂的**全部**扫描数据：记录、判定、剔除请求、条码查重。
  - 可以勾选同时清空批次。
  - **2026-11-10 改动：** 不做"只清空某一天之前的"。批次字段表引用了第一条扫描，按日期部分删除会留下断开的引用；上线前清空调试数据，用全部清空就够了。
  - 照片在相机的 FTP 文件夹里，V2 不保存照片，所以不删。
  - SAP 对照表等对照表任务做完后再加进来。
- **不清空的内容：** 产品、设置、账号、授权、**操作记录**。
- **安全措施：**
  - 只能在停止生产时操作；
  - 清空前自动备份一次，备份失败就不清空；
  - 要手动输入工厂编码才能确认；
  - 清空后写一条操作记录，写明谁、什么时候、删了多少条。
- **对话框里要写明副作用：** 清空后，以前扫过的条码不再算重复（DUPLICATE），会被当作新条码。

## 11. 对照旧版：做了什么、没做什么（2026-11-11）

原则（Owner 2026-11-11）：**跟着旧版的功能走，能升级的地方升级。** 这里只对照 SFTP、SAP 对照表和纸箱条码这部分；旧版 Settings 的 *Hardware Setup*、*Local Storage Paths*、*System Setup* 还没有逐项对照。

依据：旧版的 *Settings › SFTP Setup* 截图（Host `192.168.3.10`、端口 22、账号 `sftp_leschaco`、`/test`、60 秒，当时显示 `Permission denied (password)`），以及客户的 *Sftp_setup.docx*。`192.168.3.10` 就是工控机自己：**旧版是用 SFTP 客户端登录本机的 SFTP**，SFTP 服务器是 Windows 自带的 OpenSSH。

### 11.1 旧版有的，V2 怎么做

| 旧版 | V2 | 状态 |
|---|---|---|
| 登录本机 SFTP，每 60 秒下载 `/test` 里的拣货单 | 直接读本机 `incoming`，每 60 秒一次；读完移到 `processed`，有错移到 `failed` 并写 `.error.txt`；等文件传完才读；软件关着时传来的下次补读 | ✅ 已做，升级 |
| *SFTP Setup* 页面：Host、端口、账号、**明文密码**、文件夹、间隔 | 不登录 SFTP，不存密码。文件夹用管理命令 `sap-import` 设置 | ✅ 有意不同 |
| *Test SFTP Sync* 按钮 | SAP MAPPINGS 右侧显示导入状态、最后检查时间、最后的文件和错误，有 *Refresh status* | ✅ 代替 |
| 同一个 SAP 再来时覆盖 | 一样覆盖；同一个文件里一个 SAP 对两个 DN 时整个文件不收 | ✅ 升级 |
| SAP Mappings 页面，手动新增、修改 | 一样，加了删除和搜索，每次修改记操作记录 | ✅ 升级 |
| 扫纸箱得到 SAP 和批次，锁定批次 | 只认 20 位，按 6+7+7 拆；扫到 EAN 或位数不对时明确提示；批次自动新建；扫到别的产品时询问是否切换，生产中绝不切换 | ✅ 升级 |
| DN、客户在扫描那一刻抄进记录 | 一样 | ✅ |
| 查不到时记成 `UNMAPPED`/`UNKNOWN`，不提示 | 记成空，Console 显示黄色 `NO DN — recorded without DN` | ✅ 升级 |
| History 手动导出 CSV | 一样，导出模板可选 SAP、DN、Customer、Carton extra | ✅ |
| 不上传扫描数据 | 新增自动导出到 `outgoing`（第 8 节） | ✅ 新增 |
| 数据库不能清空（用户反馈） | SUPER 清空生产数据，先备份 | ✅ 新增 |
| 重复的序列号没有标记 | V2 本来就判 DUPLICATE | ✅ |
| *Sftp_setup.docx*：手动检查 OpenSSH、服务、端口、账号、文件夹、`sshd_config` | `GUIDE_SAP_SFTP_INSTALL_20261110.md` 第 2 节照它逐步检查，加了防火墙和密码过期；`Setup-SapFolders.cmd` 自动做检查、建文件夹和授权 | ✅ 已做，升级 |

### 11.2 没做的

| 项目 | 说明 |
|---|---|
| SFTP 客户端（SFTP 服务器在另一台电脑上时） | Leschaco 用不到。旧版有 Host 栏，理论上可以连别的电脑；V2 只能读本机文件夹。有客户需要时再做 |
| `Setup-SapFolders.cmd` 不会安装 OpenSSH、新建 SFTP 账号、写 `sshd_config` | 和旧版的说明书一样，按安装说明第 2 节手动做 |
| `Setup-SapFolders.cmd` 不给 **SFTP 账号**授权 `incoming`、`outgoing` | Seeburger 要能上传到 `incoming`、下载并删除 `outgoing` 里的文件。现在按安装说明第 4 节手动检查和授权。可以写成 Codex 任务，加进脚本 |
| 导出的列和文件名 | 用默认格式，等 Leschaco 回复 |
| 在现场实际验证 | V2 还没装到现场。SFTP 账号的权限、Seeburger 上传和取走，都要装好后实测 |
| Console 的 SAP 行在 1920×1080、1366×768 下的检查 | 只在 1280×720 下检查过 |

### 11.3 要提醒客户的

见 `GUIDE_SAP_SFTP_INSTALL_20261110.md` 第 9 节：上传到 `/incoming`；`/outgoing` 由 Seeburger 取走并删除；导出格式待确认；拣货单格式更严格；拣货单要在生产前到；SFTP 密码（旧版现在登录失败）；外网由客户的网络团队负责；新 SAP 先建产品；扫 20 位条码；旧数据不迁移。
