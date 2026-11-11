# Codex 任务：Console 上 SAP / DN 信息的显示调整 — 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。只改客户端显示，不改功能、不改后端。

## 问题（Owner 2026-11-10 在 Fake 界面上看到的）

选中 Leschaco 产品后，Console 顶部 PRODUCT 下面多了一块 SAP 信息（`ProductionConsoleView._sapLine`，一个 `NoteLabel`）：

```
SAP 113322 · DN DN-TEST-002 · Acceptance Customer
Carton extra 6892629
```

有三个问题：

1. **太长。** 没在生产时 PRODUCT 这一列很窄，这块文字几乎一个词一行，占了 6–7 行。
2. **把顶部那一栏撑高了，还被裁掉。** 停止生产后弹出 *Switch product* 时，PRODUCT 这块下半截被切掉，`6892629` 只露出半行；右边的 `LOCKED · …`、START、STOP 按钮也被压成了细条，几乎看不见。
3. **顺序不对。** SAP 信息显示在产品编码 `113322` 的上面，而产品编码应该在最上面。

Owner 的意见：**只写关键的信息，不用写这么长。**

## 要改成

PRODUCT 这一列：

| 行 | 内容 | 说明 |
|---|---|---|
| 1 | 产品编码，例如 `113322` | 不变，仍然是最上面的粗体 |
| 2 | 产品详情（`_productDetails`） | 不变 |
| 3 | `DN S26082000008 · HIGH N LUBRICANT SDN BHD` | **只占一行**，太长就在末尾显示省略号。鼠标停在上面时，提示框显示完整的 SAP、DN、Customer、Carton extra |

- **不再显示 `SAP 113322`**：SAP 编码就是产品编码，第 1 行已经有了。
- **不再显示 Carton extra**：Owner 说后 7 位先不管。Console 上不显示，只放在提示框里，History 照常记录。
- **查不到 DN 时**，第 3 行显示 `NO DN — recorded without DN`，用 Warn 颜色，同样只占一行。
- **DN 读取失败时**，第 3 行显示 `DN not read`，用 Warn 颜色。
- **自动导出失败**的提示从 PRODUCT 里拿出来，放到顶部那一栏的第二行，也就是现在显示 *Wrong barcode …* 那种提示的地方，用 Warn 颜色：
  `Automatic export failed: <原因>. Production is not affected.`
  这一行只在导出失败时显示，不能盖掉操作员刚做的操作的提示。如果两条都要显示，在 MainForm 的通知区显示也可以，你选一个不会互相覆盖的位置，在报告里写明。

做法要求：

- 第 3 行用普通的 `Label`，照 `_productDetails` 的写法：`AutoSize = false`、`AutoEllipsis = true`、固定一行的高度、`Anchor` 左右拉伸，再加一个 `ToolTip`。不要再用会自动换行、带 padding 的 `NoteLabel`。
- 不管产品名、DN、客户名有多长，**顶部那一栏的高度都不能比没选 Leschaco 产品时更高**。START、STOP、LOCKED 按钮必须完整显示。
- 用一个很长的客户名测试（例如 `HIGH N LUBRICANT SDN BHD AND VERY LONG SUBSIDIARY NAME SDN BHD`），在 1920×1080 和 1366×768 两种分辨率下检查，生产中和没生产时都要看。
- 界面文字用英文。

## 0. 硬性限制

- 不要 commit、push 或打包；保留所有未提交的修改。
- 只改 `client/SmartTrack.Client/ProductionConsoleView.cs`；文字或判断逻辑如果放进 ClientCore 更方便单元测试，也可以放到 `client/SmartTrack.ClientCore/Presentation/SapPresentation.cs`。
- 不改扫码、切换、锁定、导出的任何逻辑。
- 不碰真实设备、验收实例和 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 测试数据库里如果已经有表，不要手动删，停下来报告。

## 1. 验证

- `dotnet build client\SmartTrack.Client\SmartTrack.Client.csproj`：0 警告。用 `C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，在 PowerShell 里运行。
- 如果把文字生成放进了 ClientCore，给它加单元测试，覆盖这几种情况：有 DN、查不到 DN、DN 读取失败、文字过长。然后跑 `tests\SmartTrack.ClientCore.Tests`。
- 界面只看 Console 这一页。用测试后端（`backend/tests/fake_backend_server.py`）和 Fake 设备，造一个产品 `113322`，加上对应的 SAP 对照，扫纸箱 `11332211139066892629`，截三张图：
  1. 没在生产、已锁定；
  2. 生产中；
  3. 停止后弹出 *Switch product* 时（扫 `11281111139076892629`）。

  另外截一张查不到 DN 的情况。模拟扫码可以用 `SendKeys`：先激活窗口，再快速打入条码并回车。
- 测完用测试后端自己的 `stop` 命令正常停掉，确认测试库没有剩下的表。

## 2. 报告

简短回复：

- 改了哪些文件；
- 编译和测试结果；
- 截图（只要上面列出的几张）；
- 导出失败的提示最后放在了哪里。
