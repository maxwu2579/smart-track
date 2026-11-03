# Codex 任务：Console 显示产品资料 + 扫到未知条码时去建产品 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核，接着 `CODEX_TASK_PRODUCT_DETAILS_20261102.md`（已完成，PROFILES 页已有 Product details 表单，资料存为 PRODUCT scope 的 Fixed Fields：Brand、Model、Type、Rating、PackSize，定义在 `client/SmartTrack.ClientCore/Production/ProductDetails.cs`）。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 不改后端、数据库、判定逻辑、扫码枪读取逻辑（`ScannerInputReader`、`ScannerProductSelector` 不动）。
- 只改：`ProductDetails.cs`、`ProductionConsoleView.cs`、`MainForm.cs`、`ProductProfilesView.cs`、`ProductDetailsTests.cs`。
- 界面英文；代码风格与周围代码一致：多行、有大括号、有必要的注释，不要把多条语句压成一行。
- **不跑全量测试**，只跑第 3 节写明的内容。

## 1. Console 显示一行产品资料

目的：扫码或选中产品后，操作员一眼确认选对了产品。只加一行小字，不加区块。

- **生成文字（ClientCore）：** `ProductDetails` 增加一个纯函数，输入 `EffectiveFieldResponse` 列表，按 `Definitions` 的顺序（Brand、Model、Type、Rating、PackSize，名字忽略 ASCII 大小写）取值，跳过空值，用 ` · ` 连接。都没有时返回空字符串。
- **用生效值：** 用 `FixedFieldEditor.EffectiveAsync(productId, batchId)` 读取，也就是这次扫描实际会记录的值，Batch 或 Factory 上的同名字段会覆盖产品的值。`FixedFieldEditor` 是单例，注入到 `ProductionConsoleView`。
- **显示位置：** 在 `ProductionConsoleView` 的 `Group("PRODUCT", _productBox, _productText)` 里，下拉框和文字下面加一个 Label：字号约 9.5，颜色 `Theme.Ink2`，单行，过长时用省略号，完整内容放进 tooltip。空字符串时不占位置。
- **什么时候读：**
  - 选中的产品或批次变化时读一次。
  - `FixedFieldEditor.Changed` 触发时读一次（PROFILES 页保存后，Console 也会更新）。
  - 用代号丢弃过时的结果。
  - **不要在 `Render()` 里每次都发请求。**
- **读取失败时：** 显示空，写一条不含值的日志。不弹提示，不影响 START。

## 2. 扫到未知条码时去建产品

现在 `SelectProductFromScannerAsync` 遇到 `UnknownProduct` 只显示 `Unknown product code: <code>`。改为：

- **生产没在运行、没在启动、Product 可以更换时（`_console.CanChangeProduct`）：** 在现有提示之外弹一个确认框：`Product code <code> is not set up. Open Product Profiles to create it?`，默认按钮为 No。选 Yes 时，`ProductionConsoleView` 发一个事件（例如 `CreateProductRequested`，带条码）。
- **生产运行中、启动中或已锁定时：** 行为不变，只显示提示，**绝不弹窗**，以免挡住产线操作。
- **`MainForm` 处理事件：**
  1. 切到 profiles 页（`ShowPage("profiles")`）。
  2. 调用 `ProductProfilesView` 新增的公开方法，例如 `PrepareCreateProduct(string code)`：把条码填进 Product code 输入框，焦点放到 Product name，反馈栏显示：`Product code <code> filled in from the scanner. Enter a name and create it, then fill in its details and limits, and add it to a Batch on the Batches page.`
  3. 这个方法不改选中的产品，不碰 Product details 的未保存修改。
- `MainForm` 构造时已经拿到 `profilesView`（约 91 行），保存成字段即可。

## 3. 验证（只做这些）

- `ProductDetailsTests` 增加最多 2 个测试：生成文字的顺序和跳过空值，以及名字大小写。
- 只跑 `ProductDetailsTests` 和 `SmartTrack.Client` 构建（0 警告 0 错误）。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 直接在 `C:\Dev\SmartTrackV2` 里改和测，不要另建副本。

## 4. 报告

简短回复即可，不用写报告文件：改了什么、测试结果、没验证的部分（界面没有实际打开过）。
