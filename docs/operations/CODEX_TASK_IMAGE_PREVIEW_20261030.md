# Codex 任务：Console 显示相机最新图片（只显示，不保存）— 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。Owner 已确认：**先做"只显示、不保存"**；图片从相机怎么传过来（FTP 或其他）**待定**，本任务只做"从一个本地文件夹取最新图片并显示"，以及测试用的模拟图片。

## 0. 硬性限制

- 不要 commit / push / 打包 / 改版本号；保留所有已有的未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`（Owner 的 demo），不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机（192.168.3.100）、不操作真实 PLC、不启动 `Plc__Mode=MxComponent` 的客户端、不运行 `SmartTrackV2-PlcBench*`。
- 不改后端、不改数据库、不改判定逻辑。
- 界面文字用英文；只跑相关测试。

## 1. 要做的功能

Console 的 Camera 卡片里，现在的 `PreviewPlaceholder`（"PREVIEW UNAVAILABLE / Awaiting camera integration"）在**启用图片预览时**换成真实图片：

- 一个**专用文件夹**里出现新图片 → 显示**最新的一张**（等比缩放，不变形）；
- 图片上方或下方一行状态：`Latest image 14:23:05 · not linked to a scan result`（本地时间）；
- **只显示，不保存**：Smart Track 内存里只保留当前这一张；显示后把文件夹里**已处理的图片文件删除**（规则见第 4 节）；不写数据库、不进 History、不进 Excel、不写日志正文（日志只记事件，不记图片内容）。
- 未启用时，保持现在的占位框，行为完全不变。

**图片与判定结果不关联**：本版本不保证图片和某一条扫描结果是同一个产品，界面必须写明 `not linked to a scan result`。图片预览**绝不影响**扫描、判定、剔除、计数、FAULT/NO_READ；预览出错只显示在预览状态行，不进 LAST FAULT。

## 2. 配置

- 新增设置：`Camera:ImagePreview:Folder`（字符串，空 = 关闭，默认关闭）。
- 沿用现有 Camera 设置的模式（`client/SmartTrack.ClientCore/Configuration/CameraOptions.cs`、`CameraConnectionSettings.cs`、`Production/CameraSettingsStore.cs`、`client/SmartTrack.Client/CameraSettingsView.cs`）：
  - 启动配置（appsettings / 环境变量 `Camera__ImagePreview__Folder`）可设置；
  - Settings → Camera 页面增加一个字段 `Image preview folder (blank = off)`，生产停止时可编辑、保存到本机设置文件；**显式启动配置优先**，与 Host/Port 的现有规则一致；
  - 若沿用现有保存机制改动过大，先只做启动配置 + Camera 页只读显示，并在报告中说明。
- **文件夹安全检查**（不通过则不启用，并在预览状态行和 Camera 页说明原因）：
  - 必须是已存在的本地绝对路径；
  - 不能是驱动器根目录、Windows 目录、Program Files、用户主目录本身、桌面/文档本身、Smart Track 的程序目录或状态目录（`SmartTrack:StateDirectory`）及其父目录；
  - 只处理该文件夹**本层**（不递归子文件夹）。

## 3. 读取最新图片（放在 ClientCore，平台无关）

建议在 `client/SmartTrack.ClientCore/Scanning/`（或新目录 `ImagePreview/`）新增一个文件夹图片源，例如 `FolderImageSource`：

- 只认扩展名 `.jpg` `.jpeg` `.png` `.bmp`（不区分大小写）；其他文件一律不碰。
- 监视方式：`FileSystemWatcher`（Created / Renamed / Changed）**加** 1 秒一次的轮询兜底（watcher 可能丢事件或溢出）。
- 选择：按 `LastWriteTimeUtc` 再按文件名取最新一张；一批同时到达时**只处理最新那张**（合并，不逐张显示）。
- **防半张图**：文件大小在两次检查（间隔约 200 ms）之间不变、且能以只读共享方式打开，才读取；最多等 5 秒，超时则跳过本次并在状态行说明。
- 读取：一次性读入内存（`byte[]`），**立即关闭文件**，不长时间占用、不锁文件。
- 限制：单个文件 ≤ 20 MB，超过则跳过并说明。
- 输出：最新图片的字节 + 文件名 + 接收时间，通过事件交给界面；所有文件操作在后台线程，不阻塞 UI。
- 停止/释放时取消轮询和 watcher，不留后台线程。

## 4. 删除规则（"不保存"）

- 只在第 2 节安全检查通过的专用文件夹里，只删第 3 节认可扩展名的文件；
- 某张图片成功读入内存后，删除该文件以及所有**更旧**的认可图片文件；
- 删除失败（被占用等）不报错打断，下一轮再试；
- 读不了或超时的文件：超过 60 秒仍无法读取的，也删除，并在状态行计数（`1 unreadable image skipped`）；
- 启动时文件夹里已有的旧图片：只显示最新一张，然后按上面规则清理。

## 5. 显示（SmartTrack.Client，WinForms）

- 在 UI 线程外解码（`Image.FromStream(new MemoryStream(bytes))`，并复制成独立 `Bitmap`，不依赖流）；解码失败 → 状态行说明，保留上一张；
- 尺寸限制：宽或高 > 8000 像素视为无效，跳过；
- 切到新图后**释放旧的 Image**（防 GDI/内存泄漏）；窗口关闭时释放；
- 用 `PictureBox`（SizeMode = Zoom）或在现有 `PreviewPlaceholder` 里绘制，保持深色主题，适配 150%/200% 缩放；
- 状态行：`Waiting for images in <folder>…` / `Latest image HH:mm:ss · not linked to a scan result` / 错误原因；
- Camera 卡片现有的 OCR link 状态、`Camera: …` 文字、`LAST OCR RESULT` 保持不变。

## 6. 模拟测试（只在 Test Bench）

- Test Bench 页加按钮 `Write test image`：在配置的预览文件夹里生成一张测试图（例如 640×480，深色背景上画大号时间戳和序号），**先写临时文件名再重命名**为 `.png`，模拟相机写完整文件；
- 加一个开关 `Auto: one image per second`，用于看连续刷新；
- 只在 `--test-bench` 测试入口可见，生产入口不出现。

## 7. 测试（只跑相关的）

ClientCore 单元测试（用临时目录，测试结束删除）：
- 取最新一张；一批多张只处理最新；
- 半写入文件（大小在变）不读取，稳定后读取；
- 非认可扩展名的文件不读、不删；
- 删除规则：读入后删除该文件和更旧的认可图片，不删更新的；
- 文件夹安全检查：根目录、用户主目录、状态目录等被拒绝；
- 超过 20 MB 跳过；
- 释放后不再触发事件。

客户端：`SmartTrack.Client` 构建 0 警告 0 错误；Camera 设置相关现有测试通过。手动：用 Test Bench 的 `Write test image` 和 Auto 开关确认 Console 显示刷新、内存不持续增长（自动模式跑 2 分钟观察任务管理器即可）。

## 8. 文档

README 的 Camera 段落补一句：可选的图片预览（只显示最新一张、不保存、与扫描结果不关联），配置项和文件夹要求。

## 9. 报告

1. 改动文件清单和目的；
2. 配置方式（启动配置 / Camera 页面）及优先级；
3. 测试结果（通过 / 失败 / 跳过数，失败附输出）；
4. 手动检查结果（是否看到图片刷新、内存是否稳定）；
5. 未完成或未验证的项。
