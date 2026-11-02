# Smart Track V2 同机无源码打包候选版

这是部署结构验证包，不是客户生产交付版。生产扫描、配置及派发 API 尚未实现；这些界面可能返回不可用。
禁止用于真实产品追踪或 Reject。PLC/Camera 均固定为 Fake，未附带 MX Component。

## 内容

- client：x86、自包含 C# 客户端，不需要安装 .NET。
- backend：x64、自包含 Backend，不需要安装 Python，不附项目 Python 源文件。
- schema-new-empty-database.sql：仅供工程师在新建空 PostgreSQL 库上人工初始化，不是升级脚本。
- manifest.json、SHA256SUMS.txt：版本信息与逐文件哈希。

不包含项目源码、PDB、Git、开发配置、密码、已有数据库或真实产品数据。
封装不承诺防反编译。客户要求为不交付源码，而非不可逆向。

## 使用

Windows 10/11 x64。解压到普通本地目录，保留目录结构。
PowerShell 运行 `& .\backend\SmartTrack.Backend\SmartTrack.Backend.exe --self-check` 可离线检查依赖及路由，不接触数据库或设备。
运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Start-Local.ps1` 启动本机 Backend 和客户端。
端口固定 127.0.0.1:18081；关闭客户端后仅停止本次启动的 Backend。
Backend 使用 production 路由；客户端仅为打包验证使用 Test 环境（FakeScanEnabled=false），以连接本机 HTTP；不修改正式客户端 HTTPS 验证规则。
无数据库时仅健康检查可用，数据库 readiness 为 503，这是预期结果。

PostgreSQL 是外部前提，本包不安装服务、不创建账号和数据库、不迁移、不清空任何数据。
需要数据库测试时，由工程师安装并建立专用空库、普通角色，再人工审查 SQL。
连接 URL 通过当前进程的 SMARTTRACK_DATABASE_URL 提供，只支持 127.0.0.1 上的专用 smarttrack_local_candidate 库，禁止填开发或生产数据库。
本次没有提供客户用数据库初始化向导；生产 API 完成后再制作正式安装包及升级/备份流程。

## 尚未通过

真实 MX SDK、PLC 通信、M420 现场契约和时效验收；生产 API 与认证；干净目标电脑安装验收。
不要向客户描述为已上线版本。现有业务源码和旧安装包均保留，未做替换。
