# Codex 任务：相机图片按 ImageNumber 与扫描结果一一配对（只显示，不保存）— 2026-10-30

工作目录：`C:\Dev\SmartTrackV2`。在已完成的"文件夹图片预览"（`client/SmartTrack.ClientCore/Scanning/FolderImageSource.cs`、`client/SmartTrack.Client/FolderPreviewPanel.cs`）基础上，增加**按图片编号配对**模式。

## 背景（已在真机上确认）

- 相机 SICK InspectorP611（Nova）。Result String 现为 `OCR=…;Score=…;Count=…\n`，下拉选项里有全局结果 **`ImageNumber (int)`**。
- Nova 的 **Image Collection** 工具可经 **FTP** 把每张图片发到电脑；默认文件名 `nova_im_{{ImageNumber}}`，文件类型可选（将设为 JPG/PNG/BMP）。
- 现场计划：Result String 末尾加 `;Img=<ImageNumber>`，Image Collection 用同一个编号命名文件。电脑上用现成 FTP 服务把图片收进 Smart Track 的预览文件夹（FTP 服务不在本任务内）。
- 相机重启后 ImageNumber **可能从头计数**；图片可能早于或晚于文字到达，也可能丢失。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不要修改、重建或删除 `C:\Dev\SmartTrackV2-RealPlcTest`；不要动 `C:\Dev\SmartTrackV2-CameraUiTest\seed_camera_test.py`。
- 不连接真实相机 192.168.3.100、不操作真实 PLC、不改后端和数据库、不改判定逻辑。
- 图片仍然**只显示、不保存**：不写数据库、不进 History/Excel、不写日志正文。
- **代码风格与仓库一致**：一行一条语句、花括号换行、有意义的注释密度，不要把多条语句挤在一行（上次 `FolderImageSource.cs` 的写法过于紧凑，本次新增和修改的代码按仓库其他文件的风格写）。
- 界面英文；只跑相关测试。

## 1. 配置

在 `Camera:ImagePreview` 下新增（启动配置，和现有 `Folder` 一样）：

| 键 | 默认 | 含义 |
|---|---|---|
| `Match` | `Latest` | `Latest` = 现有行为（显示最新一张，标 not linked）；`ImageNumber` = 按编号配对 |
| `NumberField` | `Img` | Camera 行里携带图片编号的字段名（区分大小写，与 Camera 字段规则一致） |
| `MatchTimeoutMilliseconds` | `3000` | 结果到达后等待对应图片的最长时间（500–10000） |

无效值 → 启动配置校验失败并给出明确信息（沿用现有 Options 校验方式）。

## 2. 编号

- **结果的编号**：扫描结果的 Camera 字段里名为 `NumberField` 的值，必须是 0–2147483647 的十进制整数；没有该字段或格式不对 → 该结果显示 `No image number in this result`。
- **图片的编号**：文件名（不含扩展名）末尾连续的十进制数字，例如 `nova_im_1053.jpg` → 1053；没有末尾数字的图片在配对模式下忽略并删除（状态行计数）。

## 3. 配对规则（放在 ClientCore，纯逻辑、可用假时钟测试）

- 图片源在配对模式下**不再只取最新一张**：按到达顺序读取每张稳定的认可图片（沿用现有的稳定检测、20 MB 限制、读完立即释放文件、删除规则），放进内存中的**有界缓冲**：最多 30 张且总计不超过 60 MB，超出时淘汰最早的；每张最多保留 30 秒。
- 结果到达（只考虑本窗口本次会话的新结果）：
  - 缓冲里有同编号图片 → 配对成功，取出（从缓冲删除）；
  - 没有 → 等待最多 `MatchTimeoutMilliseconds`，期间到达的同编号图片立即配对；超时 → `Image #N not received`；
  - 同一编号在缓冲中出现多张（例如相机重启后编号重复）→ 取**最新到达**的一张，其余丢弃；
  - 图片到达时没有等待它的结果 → 留在缓冲，直到被配对或过期。
- 配对只服务于显示：不改变扫描结果、判定、剔除、计数、FAULT/NO_READ，也不阻塞扫描处理。

## 4. 显示（Console 的 Camera 卡片）

- 配对模式下，图片区显示**最新一条扫描结果**对应的图片；状态行：
  - `Image #1053 · scan 14:23:05 · SYN-0001`（本地时间、条码文字，过长省略）；
  - `Waiting for image #1053…`（等待中）；
  - `Image #1053 not received`（超时；保留空白或占位，**绝不显示别的图片**）；
  - `No image number in this result`。
- 新结果到达时，旧结果的等待取消，只关心最新一条。
- `Latest` 模式下保持现在的显示和文字（`not linked to a scan result`）不变。
- 沿用 `FolderPreviewPanel` 的解码与释放方式（后台解码、复制为独立 Bitmap、替换后释放旧图、窗口关闭时释放）。

## 5. 模拟测试（Test Bench）

- 现有 `Write test image` 在配对模式下写 `nova_im_<n>.png`，`<n>` 为一个递增计数器，并在按钮旁显示下一个编号；
- 新增 `Emit scan with image`：先写图片 `nova_im_<n>.png`，再发一行 Camera line（以现有 Camera line 文本为基础，替换或追加 `;Img=<n>`），用于一键模拟；
- 新增两个辅助按钮，便于测边界：`Emit scan, image later (1 s)`（先发结果，1 秒后写图）、`Emit scan without image`；
- 仅在 `--test-bench` 测试入口可见。

## 6. 测试（只跑相关的）

ClientCore 单元测试（假时钟）：
- 图片先到 / 结果先到 / 超时未到；
- 编号重复取最新、过期淘汰、30 张与 60 MB 上限；
- 文件名编号解析（`nova_im_1053.jpg`、`a_007.png` → 7、无数字、超大数字）；
- 结果字段缺失或非法编号；
- 新结果取消旧等待；释放后不再触发事件。

客户端：`SmartTrack.Client` 构建 0 警告 0 错误；`FolderImageSourceTests` 等相关现有测试通过。
手动：用 Test Bench 三个按钮在 `ImageNumber` 模式下确认显示和状态文字；连续 `Emit scan with image` 2 分钟观察内存稳定（任务管理器或类似方式）。

## 7. 文档

README 的 Camera 段落补充：配对模式的配置、相机端需要的设置（Result String 加 `;Img=` + ImageNumber；Image Collection 用 FTP、JPG/PNG/BMP、文件名以 ImageNumber 结尾），以及"FTP 服务不由 Smart Track 提供"。

## 8. 报告

1. 改动文件和目的；
2. 配置项与默认值；
3. 测试结果（通过 / 失败 / 跳过，失败附输出）和手动检查结果（含内存观察）；
4. 未完成或未验证的项（例如：真实相机 FTP 联调）。
