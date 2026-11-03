# Codex 任务：PROFILES 页增加产品资料表单 — 2026-11-02

工作目录：`C:\Dev\SmartTrackV2`。本文件由 Claude 按 2026-11-02 的代码复核。

Owner 决定：扫码枪扫产品条码后要能调出“产品资料”（Brand、Model、Type、Rating、Pack size），资料在专门的页面填写，不挤在 Console 上。参考布局：左边产品列表，右边 Product Details 表单。

这是三步中的第一步，只做 PROFILES 页。Console 显示资料、扫到未知条码时跳转到本页，是后面两个单独的任务，**这次不要做**。

## 0. 硬性限制

- 不要 commit / push / 打包；保留所有已有未提交修改和未跟踪文件。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`。
- 不改后端、不改数据库、不加迁移、不改判定逻辑。
- 只改下面列出的文件，以及第 1 节新增的 ClientCore 文件和测试文件。
- 界面英文；代码风格与仓库一致。
- **不跑全量测试**，只跑第 4 节写明的内容。

## 1. 资料怎么存（ClientCore）

不加新表，用现有的 Fixed Fields（scope `PRODUCT`，target 为产品 ID）。这样每条扫描已经会带上这些值，导出模板也能直接选用。

新增 `client/SmartTrack.ClientCore/Production/ProductDetails.cs`：

- **固定 5 个字段：** 字段名（存进后端）和标签（界面显示）分别是 `Brand`/`Brand`、`Model`/`Model`、`Type`/`Type`、`Rating`/`Rating`、`PackSize`/`Pack size`。后端字段名不允许空格（`backend/app/domain/custom_fields.py` 的 `_FIXED_NAME`），所以 Pack size 存为 `PackSize`。
- **纯函数，算出要做哪些操作：** 输入是这个产品已有的 PRODUCT scope 字段（`CustomFieldResponse`，按 `Scope == "PRODUCT"` 且 `TargetId == productId` 过滤）和界面上 5 个输入值（先 Trim）。每个字段输出一个操作：
  - 没有已有字段、输入为空：不操作。
  - 没有已有字段、输入非空：创建。
  - 有已有字段：
    - 输入为空且字段是启用的：禁用。后端不允许空值，保持原值，`enabled=false`。
    - 输入为空且字段已禁用：不操作。
    - 值相同且已启用：不操作。
    - 其他情况：用新值修改，并设为启用。
  - 已有字段按名字匹配时忽略 ASCII 大小写。同名多条时用最新创建的那条（看现有 DTO 有什么可用字段，选一个确定的规则写进注释）。
- **读取当前值：** 已启用的字段显示原值，已禁用或没有的显示为空。

## 2. 保存

`ProductProfilesView` 通过现有的 `FixedFieldEditor`（已注册为单例，构造函数注入进来）来读写：

- 读：`LoadAsync`，再读 `Fields`。
- 创建：`CreateAsync("PRODUCT", productId, name, value, token)`。
- 修改：`ChangeAsync(field, name, value, enabled, token)`。

不要调用 `SelectField` 或 draft 相关方法，那是 Fixed Fields 页的状态。

- **逐个字段发送：** 一次保存最多 5 个请求，按顺序发。某个失败或结果未知时**停下**，不发后面的，显示哪些已保存、哪个失败、哪些没发，然后重新读取。每个请求只发一次。
- **生产中只读：** `console.CanEditProfiles` 为 false 时表单只读（`FixedFieldEditor` 本身也会拒绝）。
- **成功后：** 重新读取，表单和列表都显示后端的值。

## 3. 界面（`client/SmartTrack.Client/ProductProfilesView.cs`）

- **左边产品列表：** 列改为 `Code`、`Name`、`Brand`、`Model`、`Type`、`Pack size`、`Minimum Score`、`Expected Count`、`Profile version`，资料列从 `FixedFieldEditor.Fields` 填。下面的版本历史列表保留。
- **右边，最上面新增 `Product details` 区块：** 对列表中选中的产品，显示 `Brand`、`Model`、`Type`、`Rating`、`Pack size` 五个输入框，加一个 `Save details` 按钮（Primary）。没选产品时禁用。
  - 选另一个产品前有未保存修改，要先确认，做法和 `ExportTemplatesView` 的 `TemplateSelectionChanged` 一样。
  - 说明一行：`Recorded with every scan of this Product and available in export templates. Leave a box empty to stop using it.`
- **现有的 `Limits` 区块保留，放在 `Product details` 下面。**
- **`Create Product` 区块：** Product code 输入框说明改成 `Product code (scan the product barcode here)`。扫码枪是键盘输入，扫进输入框本来就能用，不要加特殊处理。创建成功后自动在列表里选中新产品，方便马上填资料。
- **页面标题** 保持 `Product Profiles`，导航名不变。

## 4. 验证（只做这些）

- 新增 ClientCore 单元测试，最多 6 个，覆盖第 1 节的计划函数：创建、无变化、改值、清空即禁用、已禁用再填值即重新启用、名字大小写匹配。
- 只跑这些新测试和 `SmartTrack.Client` 构建（0 警告 0 错误）。
- 本机 SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`，并设置 `DOTNET_ROOT=C:\Dev\SmartTrackV2\.dotnet`。

## 5. 报告

简短回复即可，不用写报告文件：改了哪些文件、测试结果、没验证的部分（界面没有实际打开过）。
