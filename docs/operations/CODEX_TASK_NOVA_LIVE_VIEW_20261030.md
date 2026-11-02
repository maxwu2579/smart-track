# Codex 任务：Settings → Camera 嵌入相机 Nova 网页（Live view，只看）— 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。Owner 已确认：在 **Settings → Camera** 页面加一个小框，嵌入相机自己的 SICK Nova 网页，用于**实时监看**。它与扫描结果**不关联**，不是证据，不保存任何图片。

## 0. 硬性限制

- 不要 commit / push / 打包 / 改版本号；保留所有已有的未提交修改和未跟踪文件（包括刚完成的图片预览 `FolderImageSource` / `FolderPreviewPanel` 及其修改）。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- **不要连接真实相机 192.168.3.100**，不要访问任何外网页面做测试；测试只用本机 `127.0.0.1` 上自己起的临时网页。
- 不操作真实 PLC，不改后端、数据库、判定逻辑。
- 界面文字英文；只跑相关测试。

## 1. 功能

Settings → Camera 页面新增一个区块 `LIVE VIEW (SICK NOVA)`：

- 默认**不加载**。按钮 `Show live view` → 在区块内的嵌入浏览器打开相机网页；按钮 `Hide live view` → 停止并释放（导航到 `about:blank` 或销毁控件），不再占用相机。
- 离开 Camera 页面（切到别的页或别的 Settings 子页）时**自动隐藏**，回来需要再按 `Show live view`。
- 嵌入框高度固定（约 360 逻辑像素，按 DPI 缩放），宽度随页面；在 150% / 200% 缩放下不溢出、不出现页面横向滚动。
- 区块里一行固定提醒：`View only. Do not change camera settings here: changes made in this page apply to the camera directly.`
- 一行状态：`Not loaded` / `Loading http://…` / `Showing http://…` / 错误原因（相机不可达、WebView2 不可用等）。
- 打不开或出错只显示在这一行，**不进 LAST FAULT，不影响扫描、判定、剔除、计数**。

## 2. 地址

- 新增配置 `Camera:LiveView:Url`（可选）。为空时用 `http://{当前生效的 Camera Host}/`（Host 来自现有 Camera 设置：启动配置优先，其次本机保存值）。没有 Host 时按钮禁用，状态行说明原因。
- 只允许 `http` 或 `https`，必须是单个主机；Camera 页面上以只读文字显示将要打开的地址。

## 3. 嵌入浏览器（WebView2）

- 使用 `Microsoft.Web.WebView2`（WinForms 的 `WebView2` 控件），加入 `SmartTrack.Client` 项目；确认 `win-x86` 自包含发布能带上 x86 的 `WebView2Loader.dll`（`dotnet publish -r win-x86 --self-contained true` 后检查输出目录）。如果包无法还原（无网络等），停止并报告，不要改用其他方案。
- **用户数据目录**必须显式设置到可写位置：`<SmartTrack 状态目录>\webview2`（不要用程序目录，安装在 Program Files 时不可写）。
- WebView2 Runtime 不存在或初始化失败：状态行显示 `WebView2 Runtime is not available on this PC`，不崩溃。
- 安全限制：
  - `NavigationStarting`：只允许导航到第 2 节地址的**同一主机和端口**；其他一律取消，状态行说明；
  - `NewWindowRequested`：一律取消（不弹新窗口），不在嵌入框外打开；
  - `DownloadStarting`：一律取消（与"不保存图片"一致，Nova 的 "Download current image" 在这里不生效），状态行说明 `Downloads are disabled in the live view`；
  - 关闭开发者工具、默认右键菜单中的"检查"等（`AreDevToolsEnabled = false`，`AreDefaultContextMenusEnabled = false`）；
  - 不保存密码（`IsPasswordAutosaveEnabled = false`、`IsGeneralAutofillEnabled = false`）。
- 初始化与导航全部异步，不阻塞界面；页面关闭、Hide、窗口关闭时正确释放。

## 4. 测试

- 手动/集成测试用本机临时网页：例如在临时目录放一个 `index.html`，用 `python -m http.server 8765 --bind 127.0.0.1` 起服务，启动客户端时设置 `Camera__LiveView__Url=http://127.0.0.1:8765/`。验证：
  - 不按按钮不加载（服务端日志无请求）；
  - `Show` 后显示页面；`Hide` 后停止；离开 Camera 页面自动隐藏；
  - 页面内放一个指向 `https://example.com` 的链接和一个 `target=_blank` 链接、一个下载链接：都被拦截并在状态行说明（**不要真正访问外网**，拦截发生在导航开始时）；
  - 停掉 http.server 后 `Show`：状态行显示不可达，程序不崩溃。
- 单元测试（ClientCore，如把地址解析/允许判断放在可测试的类里）：地址生成（有/无 `LiveView:Url`、无 Host）、只允许同主机同端口的判断。
- `SmartTrack.Client` 构建 0 警告 0 错误；`win-x86` 发布到**临时目录**（不是 demo 目录）确认 `WebView2Loader.dll` 存在，然后删除该临时发布目录。
- 测试结束后停止 http.server、删除临时文件。

## 5. 文档

README 的 Camera 段落补一句：可选的 Nova Live view（只看、默认不加载、离开页面自动停止、不保存、与扫描结果不关联、在此页面改相机设置会直接生效）。

## 6. 报告

1. 改动文件清单和目的；
2. 新增的 NuGet 包和版本，`win-x86` 发布是否带上 `WebView2Loader.dll`；
3. 用户数据目录的位置；
4. 测试结果（通过 / 失败 / 跳过，失败附输出）与手动检查结果；
5. 未完成或未验证的项（例如：真实相机 Nova 页面的登录与显示，需要现场验证）。
