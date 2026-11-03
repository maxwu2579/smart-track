# Codex 任务：产品资料标题的界面修正 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。Owner 实际打开 `app-20261102c`（`CODEX_TASK_PRODUCT_DETAIL_TITLES_20261102.md` 的成果）测试后，截图发现以下界面问题。功能逻辑基本对，这次**只修界面**。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 不改后端、数据库、`ProductDetails.cs` 的规则。
- 只改 `client/SmartTrack.Client/ProductProfilesView.cs`，可以在 `client/SmartTrack.Client/Ui/` 新增一个对话框类。
- 界面英文；代码风格与周围代码一致：多行、有大括号，不要把多条语句压成一行。
- 直接在 `C:\Dev\SmartTrackV2` 里改。**不跑测试**，只做第 2 节的构建。

## 1. 要修的问题（截图所见）

1. **Add / Rename / Remove title 对话框几乎不能用。**
   - **现象：** 窗口很小，OK / Cancel 按钮上看不到文字，输入框是白色的。
   - **原因：** 现在是临时 `new Form`，用了固定像素，没有设置 `AutoScaleMode`，用的是系统按钮。
   - **改法：** 参照 `Ui/DetailDialog.cs`，新增一个主题化的小对话框类：
     - 设置 `AutoScaleDimensions` 和 `AutoScaleMode.Font`，背景用 `Theme.Panel`。
     - 输入框和下拉框用 `Theme.Well` 底色、`Theme.Ink` 文字；下拉框用仓库里的 `DarkCombo`。
     - 按钮用 `DarkButton`：OK 用 Primary，Cancel 用 Neutral，文字清楚可见。
     - Enter 等于 OK，Esc 等于 Cancel。
     - 校验错误直接显示在对话框里的一行红字（`Theme.BadText`），不要再弹 MessageBox。
     - 宽度足够显示一行说明，例如 Add title 时显示：`No spaces. Letters, digits, Chinese characters, _ . - (max 32).`
2. **新增标题后，产品列表的列变得很窄，表头右边出现一大块白色。**
   - **原因：** `RebuildProductColumns` 后来添加的列宽没有按界面缩放比例放大（`OperatorView.ScaleControl` 只缩放构造时已有的列），也没有重新调用 `PageKit.FillLastColumn`。
   - **改法：**
     - 重建列时按当前缩放比例设置列宽，与构造时的列一样大：Code 120、Name 180、每个标题 110、Barcode 130、Minimum Score 110、Expected Count 110、Profile version 110（设计尺寸）。
     - 重建后调用 `PageKit.FillLastColumn(_productsList)`。
     - 表头不能出现白色区域。
3. **新增标题并保存后，列表里的选中丢失，右边表单变成空的。**
   - **现象：** 列表里已经显示了刚存的值（例如 brand 列是 `max`），但没有任何行被选中，右边的 BRAND 和 PRODUCT BARCODE 框都是空的。
   - **改法：** 标题变化、列重建、保存之后都要保持原来选中的产品，表单重新填入这个产品从后端读到的值。只有用户自己切换产品，或者产品已不存在时，才改变选中。
4. **条码框下面的说明文字被挤成很窄的一列，一行只有两三个词。**
   - **改法：** 重建表单时，说明文字和其他 `PageKit.Note` 一样随区块宽度换行。新建的 Label 要走与原来相同的换行处理，例如重建后调用 `PageKit.WrapLabels`，或用 `PageKit.Note` 创建。
5. **三个标题按钮挤在区块标题旁边，`Remove title` 被挤到下一行。**
   - **改法：** 区块标题单独一行；三个按钮放在说明文字下面，用一个 `PageKit.Buttons(...)` 排成一行，用 Neutral 样式，比 `Save details` 低一级。

## 2. 验证（只做这些）

- `SmartTrack.Client` 构建 0 警告 0 错误。
- SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。
- 不跑测试，不打开界面。

## 3. 报告

简短回复即可：改了什么、构建结果。
