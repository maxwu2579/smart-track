# Codex 任务：扫到别的产品时询问是否更换（客户端 + 后端一个白名单）— 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。背景见 `docs/operations/REQ_LESCHACO_SAP_DN_SFTP_20261106.md` 第 10 节第 1 条。

问题：旧软件扫码不能正确切换产品。V2 现在的做法：
- `ScannerProductSelector.Decide` 在批次没锁定时直接切换，不询问；
- 批次锁定或正在生产时返回 `Locked`，`ProductionConsoleView.SelectResolvedProductAsync` 只提示 *Product is locked*。

要改成：扫到别的产品时先询问；**生产中途绝不切换**。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有未提交修改（工作区里有很多未提交的改动，不要动它们）。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`，也不连真实的 PLC 或相机。
- 不改 `ProductDetails.MatchScannedCode` 的匹配规则（完全匹配 Product barcode / Product code）。20 位纸箱条码是以后的任务，这次不做。
- 界面文字用英文，风格与现有的 `MessageBox.Show(...)` 调用一致。
- **不跑全量测试**，只跑第 4 节列出的测试。

## 1. `ScannerProductSelector`（`client/SmartTrack.ClientCore/Production/ScannerProductSelector.cs`）

把 `Locked` 换成更细的结果。扫到的产品存在、但不是当前产品时：

| 当前状态 | 结果 |
|---|---|
| 还没选产品 | `Select`（和现在一样） |
| 已选产品，批次没锁定，没在生产 | `ConfirmSwitch` |
| 批次已锁定，已停止（`CanUnlockBatch` 的条件） | `ConfirmUnlockAndSwitch` |
| 正在生产或正在启动 | `Running` |

`UnknownProduct` 和 `AlreadySelected` 不变。保持纯函数，参数可以按需要调整。

## 2. Console 的处理（`ProductionConsoleView.SelectResolvedProductAsync`）

- **`ConfirmSwitch`：** 询问，标题 `Switch product`，默认按钮 No：
  `Scanned product {B.Code}. Current product is {A.Code}. Switch to {B.Code}?`
  选 Yes 后调用现有的 `_console.SelectProductAsync`。
- **`ConfirmUnlockAndSwitch`：** 询问，标题 `Switch product`，默认 No：
  `Batch {批次 code} is locked to product {A.Code}. Scanned product {B.Code}. Unlock the batch and switch to {B.Code}?`
  选 Yes 后先 `_console.UnlockBatch(confirmed: true)`，成功后再 `SelectProductAsync`。解锁失败就提示失败原因，停在那里。
- **对话框关掉以后要重新判断一次。** 对话框开着时可能有人按了 START，或者换了工厂。重新调用 `Decide`，结果和对话框之前的不一样就什么都不做，提示 `The console changed while the question was open. Scan again.`
- **`Running`：** 不询问，`Say(ConsoleResult.Refused(...))`：
  `Scanned product {B.Code} does not match the running product {A.Code}. Stop production before changing the product.`
- **批次：** 切换产品后，批次怎样沿用现在 `SelectProductAsync` 的做法，不要另加规则。在报告里写明切换后批次是保留还是清空。
- 用户选 No 时什么都不改，提示 `Product not changed.`
- 日志沿用现在的写法（`Scanner Product selection outcome: ...`），不写入扫到的码以外的内容。

## 3. 操作记录 `product_switched`

只有经过上面任一询问、并且真的切换成功时才写。

- **后端 `backend/app/application/audit.py`：** 在 `_SCHEMAS` 加一项：
  `"product_switched": {"from_product_code": _code, "to_product_code": _code, "batch_code": _code, "unlocked": <只接受 bool>}`。
  `_REQUIRED` 加上 `from_product_code` 和 `to_product_code`。
- **客户端：**
  - `AuditReporter` 加 `ReportProductSwitched(...)`，参照 `Production(...)` 的写法；
  - `AuditPresentation` 加显示文字 `Product switched`；
  - `AuditLogView` 的动作列表加上这一项。
- 发送失败不影响切换（和 `production_started` 一样，只写日志）。

## 4. 验证（只做这些）

- `tests/SmartTrack.ClientCore.Tests/ScannerInputAndProductSelectionTests.cs`：
  - 改掉原来的 `Locked` 断言；
  - 新增覆盖第 1 节表格每一行的测试；
  - 保留 `UnknownProduct` 和 `AlreadySelected` 的测试。
- 后端：在 `tests/test_audit_integration.py` 加最多 2 个测试：`product_switched` 合法时返回 204；缺 `to_product_code`，或 `unlocked` 不是 bool 时返回 422。
- 只跑这两个测试文件，以及客户端能编译（`dotnet build`）。后端测试需要 `STV2_TEST_DATABASE_URL` 和 `SMARTTRACK_ENVIRONMENT=test`，用后端 `.venv` 的 Python，和之前相同。

## 5. 报告

简短回复：改了哪些文件、测试结果、切换后批次怎么处理、有没有发现别的地方也会绕过询问直接切换产品。
