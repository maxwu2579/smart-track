# Codex 任务：产品资料改为自定义标题 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核。前面三个任务已完成：`CODEX_TASK_PRODUCT_DETAILS_20261102.md`、`CODEX_TASK_CONSOLE_PRODUCT_DETAILS_20261102.md`、`CODEX_TASK_PRODUCT_BARCODE_20261102.md`。

Owner 反馈：PROFILES 页 Product details 的 5 个标题（Brand、Model、Type、Rating、Pack size）是写死的，每个客户要的栏位不同，不方便。改为**标题由用户自己定、同一工厂的所有产品共用同一套标题**，填写时仍是一格一格的表单。`Product barcode` 固定保留，因为扫码要靠它找产品。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 不改后端、数据库、判定逻辑；`ScannerInputReader`、`ScannerProductSelector`、`MainForm` 不动。
- 只改：`ProductDetails.cs`、`ProductProfilesView.cs`、`ProductionConsoleView.cs`、`ProductDetailsTests.cs`。
- 界面英文；代码风格与周围代码一致：多行、有大括号、必要的注释，不要把多条语句压成一行。
- 直接在 `C:\Dev\SmartTrackV2` 里改和测，不要另建副本。**不跑全量测试**，只跑第 5 节。

## 1. 标题从哪里来（`ProductDetails.cs`，纯函数）

不另存标题列表。

- **标题列表：** 这个工厂所有产品的、**已启用**的 PRODUCT scope Fixed Field 的名字，不含 `ProductBarcode`。
  - 名字按 ASCII 忽略大小写去重。
  - 按每个名字最早出现的 `CreatedAt` 排序，保证顺序稳定；显示时用最早那条的写法。
  - 只算属于当前工厂产品的字段（`TargetId` 在产品列表里）。
- **写死的 Definitions 改掉：** 删掉 `Brand`/`Model`/`Type`/`Rating`/`PackSize` 的写死定义，只保留 `ProductBarcode` 常量（标签 `Product barcode`）。
- **`Read`、`Plan` 改为接收标题列表**，`ProductBarcode` 固定放在最后。规则不变：空值等于禁用，已禁用再填值等于重新启用，名字忽略大小写，取最新的那条。
- **标题名校验函数：** 与后端 `backend/app/domain/custom_fields.py` 一致：
  - 第一个字符是字母或中文；后面只能是字母、数字、中文、`_`、`.`、`-`；总长 1–32。
  - 不能用后端保留名（`timestamp`、`captured`、`factory`、`product`、`batch`、`barcode`、`ocr`、`score`、`count`、`result`、`reasons`，忽略大小写）。
  - 不能用 `ProductBarcode`，不能与已有标题重名（忽略大小写）。
  - 错误信息不重复用户输入的内容。
- **`FormatEffective`（Console 那一行）：** 显示所有生效字段，除了 `ProductBarcode`，格式 `Name: value`，用 ` · ` 连接，顺序按后端返回的顺序。

## 2. PROFILES 页（`ProductProfilesView.cs`）

- **`Product details` 区块：** 每个标题一个输入框，`Product barcode` 永远在最后（保留上个任务的全选、去重复读取、唯一性检查）。标题列表变化时重建输入框；已输入但未保存的值按标题名保留。
- **区块标题旁加三个按钮**，只在可编辑时（没运行生产、Fixed Fields 已读取）可用：
  - **`Add title`：** 弹一个小输入框（可以是一个简单的 Form，不要用 VB 的 InputBox）输入名字，用第 1 节的校验。通过后在表单里多一格空框。
    - 区块里加一行说明：`A new title is kept once a Product has a value for it.`
    - 新标题只存在当前页面内存，直到某个产品填值并保存。
  - **`Rename title`：** 选一个标题，输入新名字，校验同上。
    - 确认框：`Rename <old> to <new> for all <n> Products?`，默认按钮为 No。
    - 对这个工厂里所有带这个名字的 PRODUCT 字段逐个调用 `ChangeAsync(field, newName, field.Value, field.Enabled)`，按顺序发送。
    - 失败或结果未知时停下，报告已改、失败、未发送的产品，然后重新读取。
  - **`Remove title`：** 选一个标题，确认框：`Stop using <title> for all <n> Products? Scans recorded earlier keep their values.`，默认按钮为 No。
    - 对所有启用的同名字段逐个禁用（值不变，`enabled=false`），失败处理同上。
- **产品列表的列：** `Code`、`Name`、每个标题一列、`Barcode`、`Minimum Score`、`Expected Count`、`Profile version`。标题变化时重建列。
- **有未保存修改时：** 改名、删除、切换产品之前都要沿用现有的 `ConfirmDiscard`。

## 3. Console（`ProductionConsoleView.cs`）

- **资料行：** 用新的 `FormatEffective`，格式 `Name: value · Name: value`。过长时省略号加 tooltip，保持现有做法。
- **扫码成功切换产品后：** 在现有提示栏显示一条普通提示（不是错误，**不弹窗**）：`Product <code> selected by scanner.` 资料行照常更新。

## 4. 不做的

- 不加标题排序、拖拽，也不加“设为必填”。
- 不改测试入口和种子数据。

## 5. 验证（只做这些）

- 更新 `ProductDetailsTests`，以适应标题列表参数；新增最多 6 个测试：
  - 标题列表的去重和排序，并排除 `ProductBarcode`。
  - 只算当前工厂的产品。
  - 禁用的字段不产生标题。
  - 标题名校验：合法、空格、保留名、重名。
  - `FormatEffective` 的 `Name: value` 格式，并排除条码。
  - `Plan` 在自定义标题下仍然正确。
- 只跑 `ProductDetailsTests` 和 `SmartTrack.Client` 构建（0 警告 0 错误）。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。

## 6. 报告

简短回复即可，不用写报告文件：改了什么、测试结果、没验证的部分（界面没有实际打开过）。
