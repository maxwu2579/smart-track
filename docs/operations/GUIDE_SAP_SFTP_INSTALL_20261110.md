# 安装说明：SFTP 服务器、SAP 拣货单导入和自动导出（Leschaco）— 2026-11-10，2026-11-12 更新

需求见 `REQ_LESCHACO_SAP_DN_SFTP_20261106.md`。第 2 节照旧版的 *Sftp_setup.docx* 逐步检查 SFTP 服务器，其余几节是 V2 的设置。

本说明不含任何密码。文中 Smart Track 的截图来自测试环境（文件夹和数据是演示用的），所以顶部有黄色的 *SIMULATION · CAM + PLC*，正式安装没有。

## 0. 和旧版的区别

客户的 EDI 系统（Seeburger）从外网用 SFTP 把拣货单 CSV 上传到工控机，再从工控机取走导出文件。**SFTP 服务器是工控机上 Windows 自带的 OpenSSH**，不属于 Smart Track。旧版和 V2 都和它装在同一台工控机上。

![SFTP、文件夹和 Smart Track 的关系](images/manual_20261112/sftp-flow.png)

| | 旧版 | V2 |
|---|---|---|
| 怎么读拣货单 | 自带 SFTP 客户端，用账号密码登录**本机**的 SFTP（Host 填 `192.168.3.10`，就是工控机自己），每 60 秒下载 `/test` | **直接读本机文件夹** `C:\SFTP\sftp_leschaco\incoming`，每 60 秒一次。不登录 SFTP，不保存 SFTP 密码 |
| 设置在哪里 | 界面 *Settings › SFTP Setup*，密码明文显示 | 管理命令 `sap-import`、`sap-export`。状态在 **SETTINGS › SAP MAPPINGS** 右侧 |
| 密码失效时 | 读不到拣货单（现场旧版显示 `Permission denied (password)`） | 不受影响。只有 Seeburger 需要这个密码 |
| 导出 | 只能在 History Logs 手动导出 | 另外可以自动导出到 `outgoing`，由 Seeburger 取走 |

限制：V2 只能读**同一台电脑**上的文件夹。如果以后某个客户的 SFTP 服务器在另一台电脑上，要另外开发。

## 1. 准备

- 能操作工控机，有一个**管理员** Windows 账号。
- 经批准的 SFTP 账号和密码。只在新建账号、重设密码或测试登录时才需要；V2 本身不需要。
- 如果要测试外网连接，需要客户网络的资料。
- 已安装包含本功能的 Smart Track V2，并完成首次设置；数据库迁移到 `0017` 或以上（含功能开关的版本是 `0019`），升级后运行一次 `migrate`。
- **功能开关：** 客户的 Factory admin 要看 **SETTINGS › SAP MAPPINGS**（对照表、导入和导出状态），SUPER 要在 **SETTINGS › PERMISSIONS** 给这个工厂的 ADMIN 打开 *SAP mappings*；要让操作员也能看，再给 OP 打开。新装的工厂默认全关。
- 每个产品的 **Product code 填 SAP 编码**（6 位数字，例如 `113322`）。

以管理员身份打开 PowerShell：开始菜单输入 PowerShell，右键 *以管理员身份运行*。

## 2. 检查 SFTP 服务器（照 *Sftp_setup.docx*）

Leschaco 现场已经装好，这一节只用来**检查**。下面写着"经批准后"的操作，先问 Owner 或客户的 IT。

### 2.1 OpenSSH Server 装了没有

```powershell
Get-WindowsCapability -Online | Where-Object Name -like 'OpenSSH.Server*'
```

- `State : Installed`：已安装，继续。
- `State : NotPresent`：没装。经批准后安装，装完再查一次，要显示 `Installed`：

  ```powershell
  Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
  ```

  安装要用 Windows Update。工控机不能上网时，请客户的 IT 提供离线安装方法。

### 2.2 服务在运行、开机自动启动

```powershell
Get-Service sshd
Start-Service sshd                                # 显示 Stopped 时
Set-Service -Name sshd -StartupType Automatic
```

启动不了时，不要反复改设置。先做 2.6 的配置检查，有报错就交给 Owner 或客户的 IT。

### 2.3 端口 22 和防火墙

```powershell
Test-NetConnection localhost -Port 22             # TcpTestSucceeded 要是 True
Get-NetFirewallRule -Direction Inbound -Enabled True -Action Allow | Get-NetFirewallPortFilter | Where-Object LocalPort -eq 22
```

第二条没有输出，说明没有放行 22 的入站规则，外面连不进来。经批准后添加：

```powershell
New-NetFirewallRule -Name OpenSSH-Server-In-TCP -DisplayName 'OpenSSH Server (sshd)' -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22
```

*Sftp_setup.docx* 没有检查防火墙，这一步是新加的。

### 2.4 SFTP 账号 `sftp_leschaco`

```powershell
Get-LocalUser -Name sftp_leschaco | Format-List Name,Enabled,PasswordRequired,PasswordExpires
```

| 项目 | 要求 |
|---|---|
| `Enabled` | `True`。是 `False` 时，经批准后 `Enable-LocalUser -Name sftp_leschaco` |
| `PasswordRequired` | `True`（用密码登录） |
| `PasswordExpires` | **空（永不过期）**。有日期时，到期后 Seeburger 就连不上了。经批准后 `Set-LocalUser -Name sftp_leschaco -PasswordNeverExpires $true`。*Sftp_setup.docx* 没有这一项，是新加的 |

- 账号不存在：只有 Owner 确认需要时才新建，密码不会显示在屏幕上：

  ```powershell
  $Password = Read-Host "Enter the approved SFTP password" -AsSecureString
  New-LocalUser -Name sftp_leschaco -Password $Password -Description "SFTP user for Leschaco CSV upload" -AccountNeverExpires -PasswordNeverExpires
  ```

- 忘了密码：**不要新建第二个账号**。经批准后重设，然后**一定要把新密码告诉客户**，否则 Seeburger 会连不上：

  ```powershell
  $Password = Read-Host "Enter the approved new SFTP password" -AsSecureString
  Set-LocalUser -Name sftp_leschaco -Password $Password
  ```

### 2.5 SFTP 限制目录（`sshd_config`）

```powershell
Select-String -Path C:\ProgramData\ssh\sshd_config -Pattern 'Match User|ChrootDirectory|ForceCommand'
```

文件**末尾**要有这一段，作用是把 SFTP 账号限制在自己的文件夹里：

```
Match User sftp_leschaco
    ChrootDirectory C:\SFTP\sftp_leschaco
    ForceCommand internal-sftp
    PasswordAuthentication yes
    AllowTcpForwarding no
    X11Forwarding no
```

只有经批准后才能修改（`notepad C:\ProgramData\ssh\sshd_config`）。改完先检查语法，没有输出才算通过，然后重启服务：

```powershell
C:\Windows\System32\OpenSSH\sshd.exe -t
Restart-Service sshd
```

### 2.6 本机登录测试

用工控机自带的 `sftp` 命令登录（输入密码时不显示）：

```powershell
sftp sftp_leschaco@localhost
```

登录后输入 `ls`，应该**只看到** `incoming`、`processed`、`failed`、`outgoing` 等文件夹。如果看到 `AppData`、`Documents`，说明 2.5 的限制没有生效，**停下来**，交给 Owner 或客户的 IT。输入 `exit` 退出。

**注意：** 本机测通只说明 SFTP 服务正常，**不说明外网能连上**。外网连接（公网地址、端口转发、防火墙）由客户的网络团队确认。

## 3. 建文件夹、给 Smart Track 授权

用**运行 Smart Track 的 Windows 账号**登录，双击安装目录里的 `sap-sftp\Setup-SapFolders.cmd`（默认 `C:\Program Files\SmartTrackV2\sap-sftp\`，会请求管理员权限）。脚本会：

| 步骤 | 内容 |
|---|---|
| 1 | 检查 `sshd` 已安装、正在运行、开机自动启动；`sshd_config` 有 `ChrootDirectory` |
| 2 | 检查防火墙有启用的入站规则放行 TCP 22 |
| 3 | 检查 `sftp_leschaco` 的密码会不会过期。会过期时加 `-FixPasswordExpiry` 再运行一次 |
| 4 | 在 SFTP 根目录下建好缺少的 `incoming`、`processed`、`failed`、`outgoing`（已有的不动） |
| 5 | **只给 Smart Track 的运行账号这 4 个子文件夹的修改权限**，不改根目录的权限 |
| 6 | 在每个文件夹写一个测试文件再删掉 |
| 7 | 打印接下来要运行的管理命令 |

参数（需要时在 PowerShell 里直接运行 `Setup-SapFolders.ps1`）：`-SftpRoot`、`-SftpUser`、`-SmartTrackUser`、`-FactoryCode`、`-FixPasswordExpiry`。

脚本最后列出没通过的项目。全部通过后再进行下一步。

脚本**不会**安装 OpenSSH、新建账号或修改 `sshd_config`，这些按第 2 节手动做。

**SFTP 根目录的权限不能动。** 不要给 `sftp_leschaco` 或 Smart Track 账号 `C:\SFTP` 或 `C:\SFTP\sftp_leschaco` 的修改权限，否则 SFTP 可能登录不了。

## 4. SFTP 账号对 `incoming` 和 `outgoing` 的权限

Seeburger 用 `sftp_leschaco` 登录后，要能往 `incoming` **上传**，并从 `outgoing` **下载和删除**。第 3 节的脚本只给 Smart Track 的运行账号授权，**不管** SFTP 账号。脚本新建的文件夹权限从根目录继承，而根目录的权限是收紧的，所以要检查：

```powershell
icacls C:\SFTP\sftp_leschaco\incoming
icacls C:\SFTP\sftp_leschaco\outgoing
```

两个文件夹都要有 `sftp_leschaco:(OI)(CI)(M)`，或者包含它的更大权限。没有时，经批准后添加：

```powershell
icacls C:\SFTP\sftp_leschaco\incoming /grant "sftp_leschaco:(OI)(CI)M"
icacls C:\SFTP\sftp_leschaco\outgoing /grant "sftp_leschaco:(OI)(CI)M"
```

`processed` 和 `failed` 是否开放给 Seeburger，按客户的要求决定。

Seeburger 登录 SFTP 后看到的路径是 `/incoming` 和 `/outgoing`。

## 5. 打开导入

用 Smart Track 的运行账号，在**普通 PowerShell**（不要以管理员身份）里进入安装目录运行：

```powershell
.\Manage-SmartTrack.ps1 -Kind production sap-import --factory-code F01 --folder C:\SFTP\sftp_leschaco\incoming
.\Manage-SmartTrack.ps1 -Kind production sap-import-status
```

- `processed` 和 `failed` 默认是 `incoming` 旁边的同名文件夹，也可以用 `--processed`、`--failed` 指定。三个文件夹都必须已经存在。
- 正在运行的后台每 60 秒检查一次。一个文件要在连续两次检查里大小和时间都没变才读取，所以新文件最多约 2 分钟后导入。软件关着时传来的文件，下次启动后补读。
- 关闭：`sap-import --factory-code F01 --off`（文件夹设置保留）。

Seeburger 上传到 `incoming`（已确认）。`test` 文件夹是以前测试时建的，Smart Track 不读它。

导入以后，在 **SETTINGS › SAP MAPPINGS** 能看到对照表；右边 *PICKLIST IMPORT* 显示状态、最后导入的文件和最后的问题，*AUTOMATIC EXPORT* 显示导出的状态和最后写出的文件。*Last problem* 是 `none` 就是正常。

![SETTINGS › SAP MAPPINGS](images/manual_20261112/sap-mappings.png)

## 6. 打开自动导出

用 Smart Track 的运行账号运行，默认使用 History 格式的 CSV，另外加 SAP、DN、Customer、Carton extra 四列：

```powershell
.\Manage-SmartTrack.ps1 -Kind production sap-export --factory-code F01 --folder C:\SFTP\sftp_leschaco\outgoing
.\Manage-SmartTrack.ps1 -Kind production sap-export-status
```

要自定义列，在 **SETTINGS › EXPORT TEMPLATES** 建一个 **CSV** 模板，再在命令中加 `--template "<模板名>"`。已使用模板的工厂重新运行不带 `--template` 的命令，会切回 History 格式。模板被删除或改成 Excel 时导出报错，须重新配置。

- History 格式的记录时间和文件名时间用本地时间，`--utc-offset-minutes N` 默认 `480`（UTC+8），范围 -720 到 840，须为 15 的倍数。表头标明时差，记录时间精确到毫秒。History 手动导出（.xlsx）仍使用 UTC。
- 使用模板时按模板设置的时差，`--utc-offset-minutes` 只用于 History 格式。

- 默认：每次 **Unlock Batch** 后，把这个批次还没导出过的记录写成一个文件。要改成每 N 分钟导出一次，加 `--every-minutes N`（1–1440）。
- 文件名：`SmartTrack_<工厂>_<批次>_<yyyyMMdd-HHmmss>.csv`（History 格式用上述本地时差，模板格式用模板的时差），同名时加序号，不覆盖。
- 文件先写到暂存文件夹（默认在实例文件夹下的 `sap-export-staging\<工厂>`；可用 `--staging` 指定），写完再整个移进 `outgoing`。暂存文件夹必须和 `outgoing` **在同一个磁盘**。
- 不会重复导出。只有在有人手动删掉暂存文件夹里的文件时，那一批记录才会漏导出，所以不要动暂存文件夹。
- Smart Track **不删除** `outgoing` 里的文件，由 Seeburger 取走或删除。
- 关闭：`sap-export --factory-code F01 --off`。

默认格式的导出文件，表头是这样的（一行，测试环境导出的样本）：

```
"Recorded (UTC+08:00)","Captured (UTC+08:00)","Factory","Product","Product Name","Batch","Barcode","Camera Score","Camera Count","Score Threshold","Expected Count","Profile Version","Result","Reasons","Reject Request Status","SAP","DN","Customer","Carton extra","Other fields (CAMERA / FIXED)","Event ID"
```

其中 *Profile Version*、*Reasons*、*Reject Request Status*、*Event ID* 是内部用的列。客户不要这些列时，按上面的方法建一个 CSV 模板。

## 7. 测试

1. 准备一个测试文件 `Picklist_TEST.csv`（UTF-8）：

   ```
   SAP,DN NUMBER,CUSTOMER
   113322,TEST-DN-001,TEST CUSTOMER
   ```

2. 用 SFTP 客户端（例如 WinSCP，或第 2.6 节的 `sftp` 命令里的 `put`）以 `sftp_leschaco` 登录，上传到 `/incoming`。这样同时测了 SFTP 账号的上传权限。直接复制到 `C:\SFTP\sftp_leschaco\incoming` 也可以，但测不到 SFTP。
3. 约 2 分钟后：
   - 文件在 `processed` 里；
   - `sap-import-status` 显示 `mappings 1` 以上，`error -`；
   - **SETTINGS › SAP MAPPINGS** 能搜到 `113322`。
4. 上传一个故意出错的文件（例如表头写成 `SAP,DN,CUSTOMER`），它应该出现在 `failed`，旁边的 `.error.txt` 写着 `error: bad_header`。
5. 在 Console 扫纸箱条码（20 位），确认产品、批次自动选中并锁定，PRODUCT 下方一行显示 `DN TEST-DN-001 · TEST CUSTOMER`，鼠标停在上面能看到完整的 SAP、DN、客户和 Carton extra。

   ![PRODUCT 下方的 DN 和客户](images/manual_20261112/console-dn.png)

6. 扫几件产品，按 STOP，再 **Unlock Batch**。约 1 分钟内 `outgoing` 里出现 `SmartTrack_F01_<批次>_….csv`。以 `sftp_leschaco` 登录 SFTP，能下载，也能删除。
7. 测试完：在 SAP MAPPINGS 删除测试的对照行；上线前由 SUPER 在 **SETTINGS › PRODUCTION DATA** 清空调试扫描（会先自动备份）。

## 8. 出问题时

**SFTP（照 *Sftp_setup.docx* 第 8 节）**

| 现象 | 可能的原因 | 处理 |
|---|---|---|
| Connection refused | 服务停了或没有监听 22 | 第 2.2、2.3 节 |
| Connection timed out | 网络或防火墙挡住了 | 第 2.3 节；外网的问题请客户的网络团队查路由和防火墙 |
| Permission denied | 密码错、账号停用或密码过期 | 第 2.4 节。重设密码前先问 Owner |
| 登录后看到 AppData 或 Documents | 限制目录没有生效 | 停下来，第 2.5 节，交给 Owner 或客户的 IT |
| 不能上传或删除文件 | SFTP 账号对文件夹没有权限，或磁盘满了 | 第 4 节 |
| 本机能连，外网不能 | 外网访问没设置好 | 请客户的网络团队查公网地址、端口转发和防火墙 |

**Smart Track 导入和导出**

| 现象 | 检查 |
|---|---|
| `sap-import-status` 显示 `error incoming_unavailable` | 文件夹路径、Smart Track 运行账号对 `incoming` 的权限（重新运行 `Setup-SapFolders.cmd`） |
| `error move_failed` | 文件被别的程序占着（例如 SFTP 还在写，或有人用 Excel 打开了）。关闭后下一轮自动移动，不会重复导入 |
| `error rejected:<原因>` | 看 `failed` 里同名的 `.error.txt`；改好后重新上传 |
| 导出 `error folder_unavailable` | `outgoing` 或暂存文件夹不存在或没有权限 |
| 导出 `error template_missing` / `template_not_csv` | 模板被删了或改成了 Excel，重新运行 `sap-export --template …` |

日志里只有文件名、行数和错误代码，不含 CSV 内容。

## 9. 要和客户确认、提醒客户的

上线前把下面几条告诉 Leschaco，由他们的 IT 或 Seeburger 负责人确认：

1. **上传文件夹是 `/incoming`。** 旧版读的是 `/test`。请确认 Seeburger 的上传任务指向 `/incoming`。
2. **新增 `/outgoing`，需要 Seeburger 来取。** Smart Track 每次 Unlock Batch 后放一个 CSV 进去。Seeburger 要新建一个下载任务，取走后**删除或移走**文件；Smart Track 不会删除，不处理的话文件会越积越多，也可能被重复取走。
3. **导出文件的列和文件名先用默认格式**（第 6 节）。请 Leschaco 拿到样本后回复有没有要改的。
4. **拣货单格式不能变：** 表头 `SAP,DN NUMBER,CUSTOMER`，UTF-8。同一个文件里一个 SAP 编码只能对应一个 DN。格式不对时**整个文件不收**，移到 `failed`，旁边的 `.error.txt` 写明原因。旧版不检查，V2 更严格，所以要有人留意 `failed` 文件夹。
5. **拣货单要在生产前到。** 扫描时查不到 DN，这条记录就没有 DN 和客户，以后补发拣货单也**不会补上**旧记录。Console 上会显示黄色的 `NO DN — recorded without DN`。
6. **SFTP 密码。** 旧版现在登录失败（`Permission denied (password)`），说明密码改过或过期了。请确认 Seeburger 自己还能登录。V2 不需要这个密码。以后改密码要通知 Seeburger 一方。
7. **外网连接由客户的网络团队负责**：公网地址、端口转发、防火墙。
8. **新的 SAP 编码要先建产品。** Product code 填 SAP 编码，否则扫纸箱时提示 `Unknown SAP code`，不能生产。
9. **扫纸箱下方的 20 位长条码**，不要扫右上角的 13 位 EAN。
10. **旧版的数据不迁移。** 对照表由 Seeburger 重新上传拣货单建立；上线前由 SUPER 清空调试数据。
