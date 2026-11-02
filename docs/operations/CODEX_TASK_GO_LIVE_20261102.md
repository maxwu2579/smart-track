# Codex 任务：上线部署（免授权启动、开机自启、相机 FTP 独立工具）— 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核。Owner 决定：

- 正式版打开就能用，不再需要启动授权步骤（相机和 PLC 都一样）。
- 要开机自启，但只打开软件，不自动开始生产。
- 相机 FTP 是单独的工具，不放进安装流程自动运行。
- 软件授权（License）这次不做。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不运行 `build.py`、`build_installer.py`、Inno Setup、安装程序、`Setup-CameraFtp`；不在这台电脑上创建开机自启项或快捷方式。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest` 和 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机 192.168.3.100、不操作真实 PLC、不改后端和数据库、不改判定逻辑。
- **保留代码里的授权开关和 `WriteBlockReason` 的所有其他条件**（`FieldInterfaceConfirmed`、`RejectTimeWindowMilliseconds`、联锁等），只改启动脚本给不给开关。不删 `CameraOptions.RealDeviceConnectionApproved`、`PlcOptions.RealDeviceWriteApproved`。
- 代码风格与仓库一致；软件界面英文，安装程序和中文说明保持中文。
- `SmartTrack.Wizard.ps1` 是带 BOM 的 UTF-8，含中文，修改后保持编码。中文文字只放这个文件，不放进 `Start-SmartTrack.ps1`。
- **不跑全量测试**，只跑第 7 节写明的内容。

## 1. 正式版免授权（`deploy/same-machine/Start-SmartTrack.ps1`）

- `-Kind production` 时始终给客户端设置 `Camera__RealDeviceConnectionApproved=true` 和 `Plc__RealDeviceWriteApproved=true`。
- `-Kind acceptance` 行为不变：只有传了开关才给。两个 `-ApproveReal*` 开关保留。
- `launcher.log` 里记录实际生效的值，不是开关本身的值。
- 更新文件头注释，写清楚：production 始终批准，是否真的连接和写入由保存的设置决定，PLC 写入的其他条件不变。

已确认：相机和 PLC 在 Fake 模式下，这两个值为 true 不会让启动失败，所以没配置真实设备的电脑仍然是模拟模式。

## 2. 图片配对配置（同一个脚本）

`-Kind production` 且 `C:\SmartTrackImages` 存在时，给客户端设置：

- `Camera__ImagePreview__Folder=C:\SmartTrackImages`
- `Camera__ImagePreview__Match=ImageNumber`
- `Camera__ImagePreview__MatchTimeoutMilliseconds=8000`（默认 3000 不够，PNG 上传超过 3 秒）

文件夹不存在时什么都不设。不要新建这个文件夹，它由 FTP 工具创建。

同时修正 `client/SmartTrack.Client/CameraSettingsView.cs` 里两处过时文字：

- 第 73 行附近 `"Ready; not linked to a scan result"` 改为 `"Ready"`。
- 第 332 行附近删掉 `Images are not linked to scan results.`，改成说明图片会按编号和扫描结果配对；同一句里 `startup setting Camera__ImagePreview__Folder` 改成说明安装相机图片接收工具后自动启用。

## 3. 开机自启

`Start-SmartTrack.ps1` 增加 `[switch]$AutoStart`，只和 `-Gui` 一起用。行为：

1. **等数据库服务：** 开机登录时 `SmartTrackV2-PostgreSQL` 可能还没起来，现在会直接弹错误框。`-AutoStart` 时最多等 120 秒，每 2 秒检查一次；超时后再走现有的 `ServiceDown` 错误框。手动双击的行为不变。
2. **首次使用：** 这个 Windows 账户还没有 `instance.json` 时，`-AutoStart` 直接退出，写入 `launcher.log`，不弹向导。第一次必须由人双击桌面图标完成设置，否则管理员账户登录时也会弹向导。
3. **已在运行：** `Enter-LifecycleMutex` 失败时，`-AutoStart` 静默退出。

另外改善手动双击：开机自启后用户很可能再点一次桌面图标。`-Gui` 且已在运行时，不要显示现在的英文错误 `Another Smart Track ... launcher is running`，改为中文提示框“Smart Track V2 已经在运行”（用信息图标，不是错误图标），文字加进 `SmartTrack.Wizard.ps1` 的 `$WizardText`。注意当前 `Enter-LifecycleMutex` 用 `throw` 字符串，且这段 `try/catch` 在 `$root`、`$mutex` 赋值之前的位置，要让这种情况能被单独识别，并确保退出路径不执行 `finally` 里的 `ReleaseMutex`（这段 `try/catch` 本身在主 `try/finally` 之外，保持这样）。

`packaging/installer/SmartTrackV2.iss` 的 `[Icons]` 增加一项：

```
Name: "{commonstartup}\Smart Track V2"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-SmartTrack.ps1"" -Kind production -Gui -AutoStart"; \
  WorkingDir: "{app}"; IconFilename: "{app}\client\SmartTrack.Client.exe"
```

绝不能自动开始生产，这里只打开软件。

## 4. 相机 FTP 独立工具

- `packaging/same_machine/build.py`：把 `deploy/camera-ftp/` 的三个文件复制到包内 `camera-ftp\`。`build_installer.py` 第 80 行整包复制到 `app`，所以安装程序会自动带上，不用另加。
- `SmartTrackV2.iss` 的 `[Icons]` 增加开始菜单项 `{autoprograms}\Smart Track V2\相机图片接收设置`，指向 `{app}\camera-ftp\Setup-CameraFtp.cmd`，不进开机自启，不在 `[Run]` 里运行。
- 修正 `deploy/camera-ftp/README_ZH.txt`：
  - `File type = JPG` 改为 `PNG`（相机没有 JPG 选项）。
  - 第 4 步改为：Smart Track 检测到 `C:\SmartTrackImages` 后自动启用，设置完重新打开 Smart Track 即可，不用手动配置。
  - 写明自定义 `-Root` 时不会被自动启用。

## 5. 文档和包信息

把“每次启动授权”的说法改掉，保留“真实设备待现场验收”：

- `packaging/same_machine/build.py` 第 147、156、158 行附近的说明字段。
- `packaging/same_machine/README_ZH.md`：“真实写入”条件第 2、4 条和“真实设备授权”小节。第 2 条的 `M420（OnOnly 固定）` 改成支持 OnOnly 和 Pulse，由现场测试决定。
- `packaging/installer/使用说明.txt` 第三节、`packaging/installer/安装前说明.txt` 第 5 行。写清楚：
  - 打开即可用，开机自动打开，但要按 START 才开始生产。
  - 第一次要双击桌面图标完成设置。
  - 相机地址在 SETTINGS › Camera 保存一次，按 START 时才连接相机。
  - PLC 真实写入仍需工程师确认和 Reject 时间窗。
  - 相机图片接收在开始菜单单独设置。
  - 不想开机自启时，删除公共启动文件夹里的快捷方式。
- `README.md` 里 `ApproveRealPlcWrite` 相关内容。
- `docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md` 第 17 行和 `docs/operations/MAINTENANCE_AND_FIELD_TEST.md` 第 7 行的 “ON only, engineer confirmed”：改成现状（OnOnly 或 Pulse，由现场测试决定）。

## 6. 导出模板：切换时提示未保存修改

`client/SmartTrack.Client/ExportTemplatesView.cs`：在列表里点另一个模板时，如果有未保存修改，要先确认。

- 提示放在 `_templates.SelectedIndexChanged` 的处理里，**不要放进 `SelectTemplate()`**：`LoadAsync` 第 188 行会在重新加载后调用 `SelectTemplate()`，放进去会在保存成功后也弹提示。
- 判断用现有的 `HasUnsavedChanges()`，此时 `_selected` 还是旧模板，比较是对的。`_loading` 或 `_busy` 时不提示。
- 文字沿用现有确认框风格，默认按钮是取消。
- 选择取消时恢复原来的选中项，不改动编辑框内容，也不能再次触发提示。原来是新建的未保存草稿（`_selected` 为 null 且不是 Standard）时，列表没有对应项，恢复到无选中，并保持这个状态不再提示。

## 7. 验证（只做这些）

- 用 PowerShell 语言解析器检查 `Start-SmartTrack.ps1`、`SmartTrack.Common.ps1`、`SmartTrack.Wizard.ps1` 没有语法错误（`[System.Management.Automation.Language.Parser]::ParseFile`），不要运行它们。
- `python -m py_compile packaging/same_machine/build.py`。
- `SmartTrack.Client` 构建 0 警告 0 错误。
- 不新增测试。

## 8. 报告

简短回复即可，不用写报告文件：改了什么、验证结果、未验证项（脚本和安装程序都没有实际运行过）。
