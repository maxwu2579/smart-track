# Codex 任务：Leschaco 功能验收和修正（上线测试前）— 2026-11-10

工作目录：`C:\Dev\SmartTrackV2`。

## 背景

`REQ_LESCHACO_SAP_DN_SFTP_20261106.md` 第 9 节的任务 1–8 已经全部开发完，代码还没有提交，第 9 节末尾的表格列出了每个任务的实现。这次**不加新功能**，只做三件事：

1. 验收；
2. 修正发现的问题；
3. 报告。

做完后 Owner 会打包，到现场上线测试。

已定的事实（第 7 节）：

- 拣货单文件夹是 `incoming`；
- 纸箱条码的后 7 位原样保存，不做判断；
- 剔除位由 PLC 工程师在现场设置（现在是 `M1000`），不改代码；
- 导出用默认做法：每次 Unlock Batch 导出一个批次一个文件，文件名固定，列由 CSV 导出模板决定。

## 0. 硬性限制

- 不要 commit、push 或打包，保留所有未提交的修改。
- 不碰 `C:\Dev\SmartTrackV2-RealPlcTest`、`%LOCALAPPDATA%\SmartTrackV2-Acceptance` 和已有的测试实例。不要运行 `setup`。
- 不连真实的 PLC 或相机，只用 Fake。
- 不改已定的行为：
  - 生产中途绝不切换产品；
  - 清空数据前必须先备份成功；
  - 导出失败不影响生产；
  - 文件夹路径只能用管理命令设置。

  要改这些时先在报告里提出，不要直接改。
- 测试数据库里如果已经有表，**不要手动删**，停下来报告。
- 修正时尽量小改，风格和周围的代码一致。

## 1. 环境

- .NET SDK：`C:\Dev\SmartTrackV2\.dotnet\dotnet.exe`。系统里的 `dotnet` 没有 SDK。用 PowerShell 运行，不要用 Git Bash。
- 后端测试要设两个环境变量，都只在当前会话里设：
  - `STV2_TEST_DATABASE_URL=postgresql+psycopg://smarttrack_test_user@127.0.0.1:5432/smarttrack_integration_test`（密码在 pgpass 里）；
  - `SMARTTRACK_ENVIRONMENT=test`。

  用 `backend\.venv\Scripts\python.exe` 运行。

## 2. 自动化测试（这一轮是最后的合并回归，要跑全量）

- 后端：`python -m pytest -q`，全量跑一次。上一轮修正测试后没有再跑全量，全量大约要 23 分钟。
- 客户端：`dotnet test tests\SmartTrack.ClientCore.Tests\SmartTrack.ClientCore.Tests.csproj`。
- 客户端编译：`dotnet build client\SmartTrack.Client\SmartTrack.Client.csproj`，要求 0 警告。

有失败就修正，然后只重跑失败的文件。

## 3. 代码检查（读代码，不用写新工具）

重点看下面这些地方，发现问题就修正，并在报告里写明：

1. `backend/app/application/production_data.py`：
   - 删除顺序、外键是否齐全，有没有漏掉引用扫描表或批次的表，包括 0017 的导出表；
   - 别的工厂的数据会不会被删到。
2. `backend/app/application/sap_export.py`：
   - STAGED 到 DELIVERED 的处理；
   - 后端在写文件和移动文件之间停掉，重启后会不会重复导出或漏掉记录；
   - 文件名冲突时怎么处理。
3. `backend/app/application/sap_import.py`：
   - 文件还没传完时会不会被读；
   - 文件移动失败后会不会重复导入；
   - 日志里会不会出现 CSV 的内容。
4. `client/SmartTrack.Client/ProductionConsoleView.cs` 里的 `SelectCartonAsync`：
   - 询问框开着的时候，如果有人按 START 或换了工厂，会不会照样切换；
   - 解锁以后、锁定之前出错时，Console 停在什么状态。
5. `ProductionConsole.SetCarton` 和 `CartonExtra`：换批次或换工厂后，旧的后 7 位会不会被带进新批次的扫描记录。

## 4. 界面走一遍（Fake 设备，只看受影响的页面）

用测试后端，也就是 `backend/tests/fake_backend_server.py` 和测试数据库，再开 Fake 相机和 Fake PLC，逐项操作：

1. **SETTINGS › SAP MAPPINGS**：
   - 新增、修改、删除一条对照，再搜索；
   - 页面右侧显示导入和导出的状态。
2. **Console**，产品的 Product code 填 `113322`：
   - 扫 `11332211139066892629`：自动建批次 `1113906`，选中并锁定，PRODUCT 下方显示 SAP、DN、客户；
   - 扫 `3374650421858`：提示扫到的是 EAN 商品条码；
   - 扫一个 19 位的数字：提示位数不对；
   - 扫一个不存在的 SAP 编码：提示 Unknown SAP code；
   - 已锁定时扫另一个产品的纸箱：先询问，默认按钮是 No；
   - 生产中扫纸箱：拒绝。
3. **HISTORY**：新加的四列 SAP、DN、Customer、Carton extra 有值。
4. **EXPORT TEMPLATES**：能选这四列，存成 CSV 模板。
5. **自动导出**：
   - 用 `sap-export` 指向一个临时文件夹（测试后端没有实例时，直接调用 `sap_export.configure` 和 `run_once` 也可以）；
   - Unlock Batch 之后出现文件，内容和模板的列一致。
6. **SETTINGS › PRODUCTION DATA**：
   - 用 SUPER 登录能看到这一页，用管理员登录看不到；
   - 测试环境没有备份功能，清空时应该提示无法备份，什么都不删。

只保留关键截图和出问题的截图，不用逐张报告。界面文字是英文，有错别字或意思不清的直接改。

## 5. 报告

简短回复：

- 改了哪些文件，每处改动一句话说明；
- 后端全量测试、客户端测试、编译的结果，失败要贴出输出；
- 第 4 节每一项的结果：通过，或者是什么问题；
- 还没解决的问题，以及需要 Owner 决定的事。
