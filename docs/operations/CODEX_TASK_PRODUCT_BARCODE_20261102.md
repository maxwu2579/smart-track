# Codex 任务：产品资料加 Product barcode（点框扫码填入）— 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核，接着已完成的 `CODEX_TASK_PRODUCT_DETAILS_20261102.md` 和 `CODEX_TASK_CONSOLE_PRODUCT_DETAILS_20261102.md`。

Owner 决定：PROFILES 页的 Product details 表单最后加一个 `Product barcode` 框。操作员点一下这个框，用扫码枪扫箱子或产品上的条码，数字自动填入，按 `Save details` 一起保存。之后在 Console 扫同一个条码就选中这个产品。条码格式不限（箱子条码、瓶身条码都可以），只是一段文字。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 不改后端、数据库、判定逻辑；`ScannerInputReader`、`ScannerProductSelector`、`MainForm` 的扫码捕获不动。
- 只改：`ProductDetails.cs`、`ProductProfilesView.cs`、`ProductionConsoleView.cs`、`ProductDetailsTests.cs`。
- 界面英文；代码风格与周围代码一致：多行、有大括号、必要的注释，不要把多条语句压成一行。
- 直接在 `C:\Dev\SmartTrackV2` 里改和测，不要另建副本。**不跑全量测试**，只跑第 5 节。

## 1. 存储（`ProductDetails.cs`）

- `Definitions` 末尾加 `("ProductBarcode", "Product barcode")`。后端把 `barcode` 保留给相机列（`RESERVED_FIXED_KEYS`），所以字段名用 `ProductBarcode`。存法和其他资料一样：PRODUCT scope 的 Fixed Field。
- `Plan`、`Read` 自动包含它。`Plan` 要求的值个数随 `Definitions` 变化，不要写死 5。
- `FormatEffective`（Console 那一行）**不显示** ProductBarcode，只显示 Brand、Model、Type、Rating、Pack size。
- 新增纯函数 `NormalizeScannedCode(string text)`：
  - 先 Trim。
  - 如果文字正好是同一段内容连续重复两次（长度为偶数，前半等于后半，且半段至少 4 个字符），只保留一半。这是为了处理扫码枪重复读取、把同一条码填进去两次的情况。
- 新增纯函数，按条码找产品。输入：扫到的文字、产品列表（`ProductResponse`）、Fixed Fields 列表（`CustomFieldResponse`）。规则：
  1. 先找**启用的** PRODUCT scope `ProductBarcode` 字段，值与扫到的文字**完全相等**（区分大小写）。只有一个产品匹配时返回这个产品；多个产品匹配时返回“冲突”。
  2. 没有匹配时，退回现有规则：Product code 完全相等。
  3. 都没有时返回“找不到”。

## 2. PROFILES 页（`ProductProfilesView.cs`）

- Product details 表单最后加 `Product barcode` 框，下面一行说明：`Click here and scan the barcode the operator will scan on the line (carton or product).`
- **框获得焦点时（点击或 Tab 进入）全选已有文字**，这样再扫一次是替换，不是接在后面。注意鼠标点击时 WinForms 会在 MouseUp 取消全选，要处理第一次点击。
- 输入停顿约 150 ms 后，或离开这个框时，用 `NormalizeScannedCode` 整理框里的文字（去掉重复读取）。
- 保存前检查：
  - 条码是 4–64 个可见字符、不含空格（与扫码枪读取规则一致）。
  - **没有被别的产品使用**：别的产品启用的 ProductBarcode，或者别的产品的 Product code，与它相同时拒绝，提示是哪个产品在用，什么都不发送。
- 产品列表加一列 `Barcode`，显示 ProductBarcode。

## 3. Console 扫码（`ProductionConsoleView.cs` 的 `SelectProductFromScannerAsync`）

- 每次扫码先调用 `_fixedFields.LoadAsync(token)`，读取最新的 Fixed Fields。扫码只在换产品时发生，多一次请求可以接受。
  - 读取失败时只按 Product code 匹配，并写一条不含条码内容的日志。
- 用第 1 节的查找函数决定扫到的是哪个产品：
  - **找到：** 用该产品的 Code 继续调用现有的 `ScannerProductSelector.Decide`，锁定、运行中、已选中的规则都不变。
  - **冲突：** 显示 `Barcode <code> is set on more than one product. Fix it in Product Profiles.`，不切换，不弹窗。
  - **找不到：** 保持上一个任务的行为（停机时询问是否去 PROFILES 页建产品）。
- 日志依然不写条码内容。

## 4. 不做的

- 不加新的条码格式校验（EAN、ITF 校验位等）。
- 不改测试入口和种子数据。

## 5. 验证（只做这些）

- `ProductDetailsTests` 增加最多 6 个测试：
  - 按 ProductBarcode 找到产品。
  - 两个产品同条码时返回冲突。
  - 禁用的 ProductBarcode 不参与匹配。
  - 没有 ProductBarcode 时退回 Product code。
  - `NormalizeScannedCode` 去掉重复读取，正常条码不变。
  - Console 那一行不含条码。
- 只跑 `ProductDetailsTests` 和 `SmartTrack.Client` 构建（0 警告 0 错误）。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。

## 6. 报告

简短回复即可，不用写报告文件：改了什么、测试结果、没验证的部分（界面和真实扫码枪没有实际试过）。
