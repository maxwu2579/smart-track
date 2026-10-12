# Smart Track V2 Architecture Addendum

> 日期：2026-10-08（Asia/Shanghai） · 版本：1.1 · 修订：2026-10-09、2026-10-12<br>
> **2026-10-09 修订（MVP）**：交付顺序已改为 MVP 优先，见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 11–13 节。本文的 License、权限与身份设计保留为 Phase 2 的参考设计；凡写“M1”之处按新路线读作 Phase 2 的认证与授权工作，“M2”读作 Phase 1 的 Barcode 核心。下文“原架构文档保持不变”等表述描述的是 2026-10-08 当时的状态。凡未单独标注的段落，如写到“Phase 1 依赖 Operator Session”或“CSV 导出”，均为 1.0 的历史表述：Phase 1 是仅使用 Fake 设备和合成数据的内部 MVP，不含登录、角色、权限与 License；这些在 Phase 2 实现，且仍是任何客户生产部署前的强制条件。Phase 1 的历史导出为 Excel `.xlsx`。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。<br>
> **2026-10-12 修订（MVP 1.1）**：[MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 已更新为 1.1：Barcode Profile 按 Product 配置并版本化，一个 Batch 可包含多个 Product，非空 Barcode 在同一客户的权威数据库内全局唯一（key 占用的适用条件及 P-29 例外见该文第 5.1 节）。本文的 License、权限与身份设计不受影响；第 5 章的部署拓扑现在同时决定“哪些 Barcode 彼此唯一”，见该章提示。<br>
> 范围：Customer License、Operator/Device Identity、Multi-customer Server Topology 三项补充评审。  
> 基线：已完整阅读 `SMART_TRACK_V2_ARCHITECTURE.md`，共 35 章、921 行。  
> 本文为架构建议和阶段边界，不是已实现功能、商业授权条款或现场验证结论。原架构文档保持不变。

## 1. Architecture Decisions

### 1.1 三项核心补充

> **2026-10-09 修订（MVP）**：第 1 项的“纳入 M1”改为纳入新路线的 Phase 2，且仍是客户生产部署前的强制条件。第 2 项中“Phase 1 的 Fake 扫描依赖有效 Operator Session”不适用于内部 MVP：MVP 没有登录，记录归属于安装实例；Operator / Device Identity 在 Phase 2 引入。

1. **客户授权成为独立的访问条件，最小模型纳入 M1。** `users.expires_at` 只能表达个人账号期限，不能代替客户购买期限和功能清单。M1 应包含本地 `customer_licenses`、`customer_entitlements`、公司专属管理权限、逐请求检查和审计；不需要 Billing、Payment 或 Remote License Server。
2. **人和设备使用不同的身份语义。** Phase 1 的 Fake 扫描依赖有效 Operator Session；会话失效后暂停 Fake 并要求重新认证。未来无人值守若获业务批准，应使用独立、可撤销、限定来源的 Device Identity，不能靠无限延长用户会话实现。真实无人值守行为与设备认证协议仍 TBC。
3. **数据模型多客户能力与生产部署拓扑分开决定。** Phase 1 先做一个隔离开发实例，运行一个 Backend 和一个 PostgreSQL，使用合成 Customer；额外合成客户仅测试隔离。它不等于批准方案 A 的集中生产存储。第一批生产部署可优先评审方案 B 的单客户本地实例，最终由客户数据位置、网络与运维要求决定。

上述补充不更换 C# / WinForms → FastAPI → PostgreSQL 的技术路线，不移动 Duplicate/Validation 到 Client，不改变永久 ScanEvent 留存或 Print 可选原则。

### 1.2 与原文的关系

| 原文位置 | 本次补充 / 局部修正 |
|---|---|
| 第 13 章，行 329–345 | 原文把 License 留作未来策略；明确：**独立授权平台可延后，客户授权最小模型与执行检查不延后，归 M1** |
| 第 14 章，行 369–393 | Effective Permission 增加 Customer Status、Customer License、Feature Entitlement；Role/Override 不能越过这些限制 |
| 第 16 章，行 425–471 | 增加两个最小客户授权表；“不需要 License 平台表”不能再被理解为完全没有客户级授权数据 |
| 第 18–20 章，行 499–590；第 28 章，行 738 | SourceId 是来源标识，不能代表设备已经认证；暂停 Fake 的会话规则不直接等同现场持续扫描策略 |
| 第 9 章，行 250–252；第 29 章，行 749–758 | 一台 On-Premise Server 的位置和数据托管主体不能默认为公司；网络访问与应用授权分离 |
| 第 31–34 章 | 按本轮指定名称分析 M0/M1/M2 影响，不把原文 Step 1–13 机械等同 Milestone 编号 |

本文只在上述三项主题内补充原文。现有技术选择、V1 证据分级、Scanner 协议 TBC、ScanEvent/BarcodeRecord、SQL 事务、CSV、长期历史等设计继续适用。本轮未重新审查 V1 运行行为，也未检验 M0 是否已有其他目录中的实现。

## 2. Customer License Model

### 2.1 五个概念不能混用

| 概念 | 回答的问题 | 变更主体 | 不代表什么 |
|---|---|---|---|
| Customer License | 这个客户目前是否处于有效授权期？ | 公司内部 Super Admin | 不表示某个用户可以操作全部功能 |
| Customer Entitlements | 这个客户被授予了哪些产品功能？ | 公司内部 Super Admin | 不表示功能已经部署或用户已经获权 |
| User Account Expiry | 这个人的账号是否仍可使用？ | 公司内部 Super Admin，沿用原文 | 不延长客户 License；不决定设备身份寿命 |
| Role / Individual Permission | 人的默认能力与额外 Allow/Deny 是什么？ | 沿用公司管理边界 | 不能通过 Allow 授予客户未购买的功能 |
| Feature Enablement | 当前部署/客户设置是否启用某个已具备功能？ | 部署配置；获授权人员可在限定范围内设置 | 打开 Flag 不会新增 Entitlement，也不越过到期或权限拒绝 |

客户的 `customers.status` 另表示客户主体的启用/停用状态。客户可因安全或运营原因停用，即使 License 尚未到期也应阻止普通客户业务操作。License 的暂停/撤销与客户主体停用分别记录原因；两者都不能删除历史。

**购买授权上限、用户权限上限、运行开关必须共同成立。** 例如客户已获 Print Entitlement，但 Phase 1 Print 模块未实现且 enablement=false，仍不可打印。Customer Admin 可以在明确授予的设置权限内关闭功能；若未来允许再次打开，也只能在有效 License、已有 Entitlement、模块已部署和功能开关上限内操作。不得通过 Settings API 绕过购买授权。

### 2.2 M1 最小数据模型

> **2026-10-09 修订（MVP）**：标题中的“M1”读作 Phase 2。内部 MVP（Phase 1）不创建 License 或 Entitlement 数据；它们仍是客户生产部署前的强制条件。Feature code `csv_export` 是 1.0 的示例，导出能力在 Phase 1 为 Excel `.xlsx`，Phase 2 定义授权映射时再定名。

推荐每个 Customer 在一个实例中有一份当前 License，续期更新当前记录并保存完整审计。暂不建套餐、发票、支付流水、订阅调度、历史 License 合同库或多安装点配额系统。

| Table | 目的 | 最小字段 | 键 / 约束 / 索引 |
|---|---|---|---|
| `customer_licenses` | 客户当前授权状态及期限 | `customer_id`, `status`, `term_type`, `valid_from`, `valid_until?`, `revision`, `created_by`, `created_at`, `updated_by`, `updated_at`, `change_reason` | `customer_id` 同时为 PK/FK → customers；`created_by/updated_by` → users；revision 乐观并发控制；日期/状态约束；按需 `(status,valid_until)` 到期列表索引 |
| `customer_entitlements` | 客户当前功能授权清单 | `customer_id`, `feature_code`, `grant_state`, `created_by`, `created_at`, `updated_by`, `updated_at` | PK `(customer_id,feature_code)`；customer_id → customer_licenses；操作者 → users；feature_code 服务端白名单；按 PK 读取授权，无条码关联 |

最小语义建议：

- License `status = active / suspended / revoked`。`expired`、`not_yet_valid` 由有效期计算，不依赖定时任务及时改状态。普通续期不得意外取消一次安全暂停/撤销。
- `term_type = fixed / perpetual`。fixed 必须有 `valid_until > valid_from`；perpetual 明确设置、valid_until 为空。**空日期或缺少 License 行不能默认为永久有效。** 是否商业上允许永久授权，M1 前 TBC；若不允许，初版只支持 fixed，不必实现 perpetual 分支。
- 有效区间为服务器 UTC 的 `[valid_from,valid_until)`；UI 显示客户时区。商务“到某日有效”的确切截止时刻需确认，不能隐式使用 Client 时钟。
- `grant_state = granted / denied`；无行等同未授权。最小版每项 Entitlement 继承 License 的有效期，暂不增加功能各自到期日、使用次数或设备席位数。若业务确实按功能单独计费到期，应在 M1 schema 定稿前提出。
- License 与 Entitlement 变更共用 License 的 aggregate revision；一次管理事务更新授权、增加 revision、写审计。否则只改 entitlement 而不更新 revision 会使旧权限缓存失效机制漏掉变更。
- customers、users、roles、permissions、role_permissions、user_permissions、auth_sessions 保留原分工。Feature 目录初期可为版本化常量及明确映射，不新增通用规则语言或 EAV 表。

Feature code 建议以能力分组，如 `scan_core`、`history`、`csv_export`、`print`、`report`。某功能是否包含在基础产品包内是商业决定 TBC；基础功能也应有明确授权映射，不能用“未配置所以默认允许”表示包含。Print/Report 的 code 可以被识别，但 Phase 1 不实现相应业务模块。

### 2.3 公司管理边界和授权状态变更

只有满足 **internal account + Super Admin Role + 当前有效个人会话/账号 + 明确管理权限** 的人员可以创建、续期、暂停、撤销 License，或变更 Entitlement。建议 company-only 权限 `licenses.manage`、`entitlements.manage`；Customer Admin 的 Individual Allow 也不能获得它们。Customer 通用 PATCH、Settings、User 管理、导入路径均不得写入这些受保护字段。

客户可在已授权范围查看自己的功能/期限摘要；不返回内部合同备注、其他客户状态或管理凭据。管理变更需要目标 Customer、修改原因、预期 revision 与审计，防止两个管理员互相覆盖。授权恢复不能自动恢复已被单独禁用的 User、Device 或 Feature Flag。

必须区分两种动作，否则会出现“到期后无人能续期”的死锁：

- **公司授权管理动作**：内部管理员可管理已到期/停用客户的 License，检查的是管理员自身有效性、公司专属权限及目标范围，不要求目标客户 License 先有效。
- **客户业务动作**：即使操作者是 Super Admin，代客户执行 Scan/History/Export 也按所选客户 License/Entitlement 检查；管理授权不附带任意绕过业务到期限制的能力。未来合规提取/恢复历史需要专门定义，不能伪装成普通客户业务入口。

Customer 停用、License 到期/暂停/撤销、User 到期都不执行 ScanEvent/BarcodeRecord 删除，不改变永久历史和备份保留策略。**账户到期后是否允许只读查询保持 TBC**；客户 License 到期后的 History/Export 权利、宽限期和数据取回流程也单独 TBC。商业权利未确认前，原型按原文的普通业务拒绝基线演示，不默认赠送只读权限，更不把该原型行为当最终合同条款。

### 2.4 未来集中授权的扩展边界

M1 先由本地后端的 License 用例和同一 SQL 数据库管理；在进程内保持单一读取/修改入口即可，不需要建立微服务或插件式多 Provider 框架。

未来如采用中央 License 管理，需要识别 Customer、Installation、授权发布方及 revision，考虑签名、过期、回滚检测、同步和撤销。中央服务只处理明确批准的账户/授权元数据，默认不接收 Barcode、raw payload、生产历史或数据库备份。公司能集中授权不等于公司获准集中托管条码。

若中央授权需要离线可用，就必须选择有限时效的本地授权副本/租约或其他明确机制。**中央即时撤销与完全离线无限可用不能同时保证。** 宽限时长、断网后停用时点、时钟回拨、恢复后的授权顺序均须后续评审；Phase 1 不实现签名 License 文件、远程同步或防篡改 License 引擎。

## 3. Effective Permission Calculation

> **2026-10-09 修订（MVP）**：本章是 Phase 2 的参考设计，内部 MVP 不做权限或 License 计算。文中的“CSV 导出”示例在 Phase 2 对应 Excel 导出。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

### 3.1 对客户业务操作的计算

以下为逻辑规格，不是本轮代码：

```text
HumanGrants = (RoleDefaults ∪ IndividualAllow) − IndividualDeny

BusinessAllowed(user, action, resource, customer) =
    ValidAuthenticatedSession(user)
    AND UserAccountActive(user)
    AND UserAccountUnexpired(user)
    AND action ∈ HumanGrants
    AND AccountKindAllows(action)
    AND CustomerActive(customer)
    AND ResourceWithinAuthorizedCustomerAndDeployment(resource, customer)
    AND CustomerLicenseValid(customer, server_now)
    AND EveryRequiredFeatureEntitled(action, customer)
    AND EveryRequiredFeatureEnabledAndImplemented(action, deployment, customer)
```

Individual Deny 胜过 Role 或 Individual Allow；Entitlement 是授权上限，不能增加人的权限；Feature Enablement 只能进一步收紧。所有依赖的 Feature 必须满足，例如 CSV 导出若映射到 history + csv_export，不能只验证一个。内部公司管理动作使用第 2.3 节明确的管理检查，不走目标客户有效期循环，也不能成为通用 bypass 参数。

每次 API 请求重新计算必要条件，后端为最终执行位置。UI `/auth/me` 中的功能列表只是当时快照；之前显示按钮可用不等于下一次请求仍允许。M1 初期直接读取本地权威 SQL，无跨进程长期权限缓存；未知客户授权、未知 feature mapping、读取失败都不能变为允许。读取故障返回可识别服务错误，与“确已到期”区分。

逐请求授权、默认拒绝和最小权限符合 [OWASP Authorization 指南](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html)。上述 License/Entitlement 组合公式是本项目设计建议，不是该指南替业务方定义的商业规则。

### 3.2 边界案例与后续验收

| 输入情况 | 预期结果 |
|---|---|
| User Active 且未过期，Role 允许 Scan，但 Customer License 到期 | 普通 Scan 拒绝，历史不删除 |
| License 有效且购买 Print，Operator 无 print.execute | 拒绝，不因购买而自动授权用户 |
| User Allow(print.execute)，客户没有 Print Entitlement | 拒绝，Override 不能买功能 |
| 所有授权都满足，但 Print 未部署或关闭 | 拒绝；Phase 1 无 Printer 行为 |
| Customer Admin 修改到期日/Entitlement 或伪造内部字段 | 后端拒绝；审计越权尝试，不只隐藏按钮 |
| 已登录后 License 被暂停、功能被取消或 User 被停用 | 后续业务请求重新检查并拒绝，不等 Session 自然过期 |
| 内部有效 Super Admin 为到期客户续期 | 可走公司授权管理动作；之后的业务访问仍需完整授权 |
| License/Entitlement 恢复，但 User 仍 Suspended | 继续拒绝 |
| User 到期后请求 History | 最终只读政策 TBC；未获批准前不新增到期只读例外 |

### 3.3 状态变化、在途请求和历史

M1 应明确“变更何时生效”：变更事务提交后，新业务授权检查必须读取新状态，不能按登录时快照继续放行。对 Scan 等业务写入，M2 在短事务中校验授权版本/有效状态，并与授权更新建立一致的事务顺序；推荐使用现有行锁/版本检查的局部方案，不用分布式锁。

不能把“撤销后不再接受新提交”说成“能撤回所有已经获准或已提交的请求”。已在撤销前完成授权并进入事务的请求，其串行顺序和审计需可解释；长耗时任务不能只在排队时检查。需要撤销后绝不再有在途提交的更强现场语义时，应定义准确切点和重新检查规则，列为 TBC，不作无法证明的即时承诺。

授权拒绝发生在 Barcode Business Pipeline 之前：可记录安全审计，但不伪装成合法 ScanEvent 或一次业务 Duplicate。客户端 pending 的恢复不得用旧 License/Session 快照绕过当前检查。已提交事件保持幂等和原归属；新操作者重新登录不能改写已提交事件的 actor。

## 4. Operator vs Device Identity

> **2026-10-09 修订（MVP）**：身份分离的结论保留为 Phase 2 的参考设计。“Phase 1 只实现人类会话路径”不适用于内部 MVP：Phase 1 没有登录会话，只用 FakeCamera 与 FakePLC，记录归属于安装实例。Operator 与 Device 身份都在 Phase 2 引入，且是客户生产部署前的强制条件。

### 4.1 身份分离结论

**需要在架构语义上分开；Phase 1 只实现人类会话路径，Production Device Authentication 留在后续现场集成阶段。**

| 项目 | Operator / Human Identity | Machine / Device Identity（未来） |
|---|---|---|
| 身份所代表的主体 | 某个人 | 经登记的采集设备或边缘采集 Agent |
| 生命周期 | 登录、闲置/绝对会话期限、离岗、换班 | 登记、凭据轮换、停用、撤销、设备更换 |
| 能力 | Role + Override + 客户授权限制 | 专用最小 scope，通常仅提交获准 Scanner 的事件 |
| 客户/设备范围 | 当前获授权 Customer，必要时进一步限制来源 | 固定 Customer + Scanner 绑定及后端确认的 Machine/Line |
| 人员归因 | 已认证 actor_user_id | actor_device_id；可选 operator_context 是独立受验证上下文 |
| 可否管理用户/License | 只有符合条件的内部管理员 | 不允许，不能借设备 Token 使用管理/History/Export API |

Scanner 不一定本身有能力认证到 FastAPI。未来身份可能属于运行 Adapter 的 Edge Agent/Windows 服务，负责代表一个登记 Scanner 提交；真实 TCP Sender 也可能是 Controller 或 Scan PC。**`IScanSource.SourceId`、IP 地址、Machine 名称、Tailscale 节点身份都不能单独替代应用 Device Credential。** 设备身份验证也不自动证明物理 Barcode 数据真实，仍需现场链路验证。

### 4.2 Session 到期时的选择

| 模式 | Session 到期行为 | 适用范围 / 状态 |
|---|---|---|
| Operator-bound | 暂停扫描源/提交，提示重新认证，成功后经当前授权恢复 | **Phase 1 Fake 原型推荐基线**；暂停 Fake 不等于控制物理产线 |
| Operator renewal | 在明确班次策略下重新认证或续会话，仍受账号/客户期限限制 | 续期机制、提示与班次 TBC；不能无限自动续期掩盖离岗 |
| Unattended device | 已事先获准且已登记的受限 Device Identity 可独立提交；UI 人员会话可过期 | 真实工业场景候选，**TBC / 现场验证后另行实现** |

禁止在 Operator Session 到期后静默切换到设备身份。无人值守必须是事先配置、受审计的工作模式，并明确哪些业务动作需要人在场。如果业务要求“操作员在岗才扫描”，设备凭据有效也不能继续；如果业务批准“自主采集”，人的登出不必自动撤销独立设备身份。两种语义都不能由开发者替业务负责人定案。

客户 License 到期/Entitlement 撤销是独立条件，无人值守 Device Identity 也不能绕过。是否有工业连续运行宽限期、到期只告警还是暂停软件提交、如何处置到期前已采集未提交的数据，均 TBC。此处没有授权实现自动停机或 PLC 控制。

Phase 1 Fake 源会话失效时停止产生新观察，已在内存中的 pending 项显示未确认并等待重新认证；不后台保存用户密码重登、不以管理员 Token 代发。重新认证后依当前权限恢复，同一传输重试保留 source_event_id。若换成另一个用户，pending 的原始操作者归因与代提交策略必须显式处理；不能悄悄把原观察归给新用户。M2 可先限制同一用户恢复；跨用户接管规则 TBC。

### 4.3 凭据、来源约束和撤销

未来设备**不得直接使用 User Password、Operator Session Token 或 Super Admin Token**。采用独立凭据生命周期（证书/设备密钥/受限 Token 等具体机制 TBC），按设备或 Agent 独立登记、轮换、保护和撤销，不把人类账号设成永不过期来冒充设备账号。

来源约束应由服务器执行：

1. 凭据解析为已登记 device identity，而不是接受请求 body 的 principal_type/actor_id 声明。
2. 查后端绑定：Device → 指定 Customer/Scanner；Phase 2 初期建议一身份一来源，真实多 Scanner Agent 是否需要一对多授权另评审。
3. 由目录解析 Scanner → Machine → Line，验证它们同客户且有效；请求若带不一致的 customer/machine/line/scanner，拒绝或仅接受明确契约允许的字段，不允许 body 改归属。
4. 来源换机/换线需管理操作、版本更新和审计；绑定失效或配置版本不匹配不能自动接受新归属。历史保留采集时快照，Customer 不能原地迁移。
5. 每次提交检查设备状态、凭据版本/撤销、绑定、客户 License、Entitlements、Feature Enablement 和 scope。设备只能写自己的来源，不具有查询任意历史或修改归属的能力。

撤销后，**已经收到撤销状态的本地 Backend** 拒绝后续授权检查，终止设备会话/失效其凭据版本，并对排队但尚未授权的请求重查；仅缩短 Token TTL 不能替代撤销检查。多个服务进程不能各自无限缓存设备状态。

中央发出撤销而客户服务器离线时，本地不可能立即知道；撤销传播时限、离线租约和恢复规则必须显式约定。网络断开也不能证明设备已停止采集。受限身份继续提交的能力不得在 Phase 1 以“预留功能”名义实现。

### 4.4 对事件数据的影响

原文 `scan_events.actor_user_id` 当前适合 Operator-only 原型；不能把未来设备事件伪造成某个用户的操作。M2 应在事件契约说明中区分“认证提交者”“可选现场操作者”“Scanner 来源”。建议 Phase 1 仍强制认证提交者为 User，actor_user_id 必填；可以使用由后端设定的 `principal_kind=user` 标识，拒绝 client 自报 device。

设备接入时再增加带 FK 的 device principal 关联、actor_user_id 条件可空与相应约束，并记录独立 operator context。不要现在为了未来新增通用 polymorphic principal 表、虚构 device users 或大量空接口。正常化、校验、判重、ScanEvent/BarcodeRecord 事务无需因身份来源变更重写，只在其入口接受后端已验证的授权上下文。

## 5. Multi-customer Deployment Options

> **2026-10-12 修订（MVP 1.1）**：判重范围现为“同一客户的权威数据库”。因此 A/B/C 的选择不仅是数据隔离问题，也决定全局唯一性的边界：共享数据库边界内的多个 Factory 互相判重；各自独立的数据库之间互不可见。一个客户存在多台 PC、多条线或多个站点时哪个数据库为权威、以及日后若选用云数据库如何保持唯一性而不让实时判重依赖云端，均未决定，列为 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 的 P-30。本章分析本身不变。

### 5.1 比较范围

- **A：公司共享 On-Premise Server**，多个客户的生产 Barcode 存在同一个公司运行的服务/数据库边界内。
- **B：每客户独立 On-Premise Server**，生产数据位于对应客户的独立实例，User/Auth/License 初期也由该本地实例处理。
- **C：客户 Production Server 本地独立，公司有中央 Auth/License**，需要区分本地数据处理、中央身份/授权及其离线机制。

这里的“On-Premise”必须明确是公司场所还是客户场所。物理服务器位置、数据控制责任、备份位置和跨组织访问批准都要单独确认，不能仅用这个词判断方案已获批准。

| 维度 | A 公司共享实例 | B 客户独立实例 | C 客户本地 + 中央 Auth/License |
|---|---|---|---|
| Customer Data Isolation | 主要依赖应用租户过滤、对象鉴权、DB 约束；一个错误可能影响多客户 | 实例/数据库边界减少跨客户影响，仍保留 customer_id 与鉴权 | 条码数据本地隔离；中央元数据需额外租户隔离 |
| Security | 公司承担集中敏感数据保护；服务失陷可能波及多客户 | 攻击影响通常局限实例；端点增多，各站点补丁/权限都要管理 | 增加中央信任、凭据签发、同步/重放/撤销传播风险；中央失陷影响范围大 |
| Remote License Management | 本地统一管理容易，授权变更在同一服务内可见 | 公司通过获准维护访问逐站操作，或以后另评审离线授权包；没有天然中央统一控制 | 可集中管理，但需实现信任、发布、同步、版本与离线授权机制 |
| Offline Availability | 客户到公司服务网络中断就无法在线提交；本地 Scanner 仍可能继续发 | 外部网络断开时，本地 LAN/API/SQL 可继续服务；本地服务故障仍阻断原型 | 本地条码处理可用与否取决于中央 Auth/License 的租约/缓存策略；中央不可达可能阻止新登录或续期 |
| Maintenance | 一个主要部署和升级点，但公共故障/发布窗口波及多个客户 | 每客户都要维护升级、备份、恢复；配置漂移成本较高 | 既维护多个本地实例又维护中央服务与兼容版本，复杂度最高 |
| Backup | 集中备份/恢复；单客户恢复、导出及避免串客户需特别验证 | 每实例独立备份，恢复影响较局部；不能漏管任一客户 | 本地生产库与中央授权库分别备份；恢复后需防授权版本回滚、撤销复活 |
| Tailscale Connectivity | 每客户须有获准路径到公司 API；不开放 DB，不默认客户之间可互访 | 现场业务走本地 LAN；公司维护路径需各客户批准，不是部署后自动可达 | 需要获准的中央通信和可能的维护路径；可评审出站拉取，不默认公网入站 |
| Small Team Complexity | 获准集中数据时运维较省，但数据托管/隔离责任集中 | 单个试点最直观；客户数量增多后操作成本上升 | 当前收益不足以抵消额外身份/授权分布式复杂度，不作为 Phase 1 |

Tailscale 的网络策略限制可达性，但不能替代 Smart Track 的用户权限或客户授权。[Tailscale policy 参考](https://tailscale.com/docs/reference/syntax/policy-file)。官方说明协调服务故障时部分既有连接可能继续，但这不等于跨站点链路、首次连接、权限更新或应用服务永远可用；不能将其作为离线扫描保证。[Tailscale 协调服务故障说明](https://tailscale.com/docs/reference/coordination-server-down)

本轮没有检查现有 tailnet、网络策略、路由、客户服务器或公网可达性，也没有修改它们。A/B/C 的网络能力均是条件分析，不是现场验证结果。

### 5.2 C 方案必须额外区分的依赖

“中央 Auth”与“中央 License”不是同一服务职责，也不必同时中央化。未来可以先集中管理 License 元数据而保留本地用户认证；若后来集中认证，再单独决定 issuer/audience、跨实例用户标识、会话撤销和断网新登录行为。

即使中央只发布 License，也不应每次 Scan 都同步请求中央服务；否则把工业采集可用性绑在跨站网络。若选择本地有时效授权副本，必须接受明确的撤销传播延迟；离线缓存密码或超级管理员 Token 不是替代方案。以上是将来评审边界，不在 Phase 1 实现中心服务、同步任务、PKI 或 Federation。

## 6. Recommended Initial Design

### 6.1 当前 Phase 1

> **2026-10-09 修订（MVP）**：内部 MVP 仍是单实例、本地 PostgreSQL、合成数据，但不含 Operator Session 与 License 检查；来源为 FakeCamera，并增加 FakePLC。见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 11 节。

采用 **单实例、模块化单体、本地权威 SQL、合成数据的在线原型**：

```text
开发/测试 PC（可以是已有 RTX 3090 PC，具体环境另行核验）
  WinForms + FakeScanSource + Operator Session
       → 一个 FastAPI Backend（本地认证/客户授权/业务服务）
       → 一个隔离 PostgreSQL 测试数据库

常规演示：Synthetic Customer A
隔离测试：另建 Synthetic Customer B，验证不可串读/串写
真实客户 Barcode：不因本提案获准进入该开发实例
```

这保留 A/B 都需要的客户隔离能力，但**不批准 A 的多客户生产数据集中托管**。也不部署多个客户服务器。M1 的授权记录是明确标识的测试数据；演示时不以全局 disable_license_check 绕开真实授权检查路径。

### 6.2 第一批生产部署的评审起点

若没有集中托管批准，建议从 **B：一个客户一个本地实例** 的小范围试点评审开始，因数据位置直观、对跨站网络依赖较少。此建议有条件：客户需具备维护和备份资源，公司需确认现场服务器责任与许可管理方式；不是现在购买服务器或安装系统的指令。

若公司与客户明确批准集中数据，且跨站连通性、隔离与恢复要求验证通过，可重新选择 A，不需要更换 Barcode Domain。若客户数增加使逐站授权成本明显过高，再评估 C；不提前实施微服务、分布式数据库、跨站同步或多服务器自动部署。

无论哪种方案，数据库都不是 Customer Client 的直接入口。Server 实例必须有自己稳定的 installation_id；它是标识，不是设备凭据、License 秘密或默认的商业席位约束。未来多实例下使用 `(installation_id, customer_id)` 进行明确映射，避免把本地 UUID 误当中央账号映射已经成立。

## 7. M0/M1/M2 Impact

> **2026-10-09 修订（MVP）**：M0 已完成并建立基线。M1（认证/权限/License）与 M2（Barcode 核心）的先后已对调并改用 Phase 命名，对照表见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 12 节（D1、D2、D9）。7.1 的 M0 预留项已在 M0 落实，不受影响。

本轮按用户指定名称定义：M0 = Project Foundation；M1 = Authentication / Permission；M2 = Barcode Core。本文不读取或执行被中断的 M0 实施附件，也不宣称任何 Milestone 已完成。

### 7.1 M0：有有限影响，不需要重建骨架

M0 只需在**以后被授权实施时**保留以下配置位置、命名与依赖边界；本轮没有实际写配置或代码：

| 配置 / 边界 | M0 应预留 | M0 不应实现 |
|---|---|---|
| Environment / API Base URL | Client/Backend 配置分离；仅示例/本地开发值 | 生产公网地址、自动发现所有客户服务器 |
| installation_id | 后端安装实例稳定标识位置；不作为客户端授权凭据 | 中央实例注册、硬件绑定、商业席位计算 |
| deployment model | 文档标记 `single_instance_prototype`；保持 customer scope 可传递 | 假定 single instance=全客户集中生产托管；自动部署 A/B/C |
| license authority | 预留本地配置声明，如 `license_authority_mode=local_admin`；实际检查归 M1 | License 功能、远程 URL、同步器、绕过校验开关 |
| scan authentication | 明确 Phase 1 `operator_session`，scanner_mode=fake | Device Credential、无限后台登录、到期自动切换设备身份 |
| feature enablement | 与权限/Entitlement 分开命名；Print/AI/Report=false | 从 Flag 自动生成购买授权，或创建未实现业务模块 |
| composition/configuration | API 授权可在入口集中接入；错误与 audit 可扩展 | 通用授权微服务框架、大量空 interfaces、device principal schema |

配置表是设计规格，不要求 M0 提前实现可切换的 license/device provider；不支持的模式应该明确拒绝而非静默回退。不能把客户到期日或购买功能写入客户端可编辑配置作为权威来源。单实例也不能去掉已有 customer_id 边界。

结论：**M0 骨架方向不变，存在少量配置和边界预留影响；Customer License 的实际数据模型/管理/检查明确进入 M1。** 当前业务 TBC 不阻塞不含业务行为的骨架，但不能在 M0 用默认值提前决定无人值守或集中托管。

### 7.2 M1：必须包含的范围增量

> **2026-10-09 修订（MVP）**：本节范围整体移到 Phase 2，内容不变，仍是客户生产部署前的强制条件。

1. 确认 License 时间语义、Feature code/permission 映射、公司管理流程，明确原型到期基线与未决定的只读/宽限政策。
2. 在未来批准的 M1 schema 工作中加入 `customer_licenses`、`customer_entitlements` 及键、约束、revision；本轮不生成 migration。
3. 统一授权计算，包括个人状态/到期、Role/Override、客户状态/License、Entitlement、部署范围、Feature Enablement。
4. 建立只限内部 Super Admin 的客户授权管理用例及审计；避免 Customer CRUD/Settings 越权和过期续期死锁。
5. 登录/当前用户摘要能解释可用功能与受限原因，但不让历史 Token 快照绕过后续变更。账号过期只读政策仍 TBC；若未定案，明确原型拒绝，不擅自发布例外。
6. 测试 License 缺失、尚未生效、边界到期、暂停、撤销、Entitlement 缺失、Flag 关闭、Deny 优先及在会话期间修改后的拒绝。

最小管理 API 的概念方向：公司专属 `/api/v1/admin/customers/{id}/license` 与 `/entitlements`（路径可在 M1 契约时调整），GET/更新要有显式授权和 revision；客户只读摘要可合并 `/auth/me`，无需独立 License Server。普通 `/customers/{id}` 更新不接受受保护 License 字段。

### 7.3 M2：核心数据处理不重写，入口与归因加固

> **2026-10-09 修订（MVP）**：Barcode 核心已提前为 Phase 1，且先于认证实现。下列“执行 M1 完整检查”“操作员会话到期时暂停”等条目在 Phase 2 接入认证时才生效，不是 Phase 1 的实现契约。P-25 记录了内部测试模式的配置门槛。与 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 冲突处以该文为准。

- `POST /scan-events` 在进入 Normalize/Validate/Duplicate/事务前执行 M1 完整检查；Test Policy 不能绕过授权。
- Fake Source 的操作员会话到期/停用/客户授权失效时暂停，新提交拒绝，pending 可见；恢复和换人归因按第 4 章处理。
- 幂等检查仍在授权之后；相同 Event ID 重试不是另一次物理扫描，但也不能绕过当前已撤销的授权获取历史结果。
- 保留原 schema 的 Barcode/ScanEvent 关系及无 barcode 业务唯一约束；不为 License 查询把客户条码送到中央。
- 后端生成 actor 上下文；原型仅接受 User，真实 Device actor schema 与认证待 Phase 2。新增测试验证伪造 principal_kind/device_id 无效。
- Audit 可记录授权 revision/拒绝原因等最小元数据；不把本轮增量变成全量 authorization snapshot 表或新的 Event Sourcing 系统。

### 7.4 Database Schema 与 API Boundary 汇总

| 对象 | 当前影响 | 时点 |
|---|---|---|
| customer_licenses / customer_entitlements | 新增最小本地授权概念模型，明确列入范围 | M1 |
| users.expires_at / roles / overrides | 字段职责保留；不能代替或提升客户授权 | M1 |
| permissions / audit_logs | 加公司专属授权管理 permission 与变更动作，可沿用现有表结构 | M1 |
| auth_sessions | 仍是 User 会话；不存成永久授权快照，不混入设备 credentials | M1 |
| customers.status / tenant FK | 继续强制客户主体与对象隔离；即使 B 单客户实例也保留 | M1/M2 |
| scan_events.actor_user_id | Phase 1 仍适用；明确未来独立设备 actor 的增量方向，不提前造假用户 | M2 文档化；设备接入后另改 schema |
| barcode_records / duplicate policy | 不因 License 或部署拓扑而重设唯一业务规则 | 无实质变更 |
| API | Client→Backend→SQL 不变；后端统一检查并增加公司专属授权管理用例 | M1/M2 |
| 中央服务边界 | 仅未来授权/身份元数据，不能默认接收生产 Barcode | 后续单独评审 |

### 7.5 后续实施验收重点（本轮未运行）

| 测试 | 成功标准 |
|---|---|
| Customer Admin 通过 Role/Allow、通用 PATCH 或 Settings 延长 License | 全部拒绝且没有副作用；必要审计可核对 |
| Operator 权限完整但 License 无效/未购买 feature/feature 关闭 | 每种情况均被后端拦截，错误原因不混淆 |
| License 变更后旧 Session 发起新请求 | 读取新状态；不等会话自然到期 |
| 失效客户授权由公司续期 | 管理可完成并审计；客户业务仍经完整检查 |
| License/User 到期或停用 | ScanEvent/BarcodeRecord 数量与内容不被删除或改写 |
| Fake 会话到期与 pending 重试 | 源暂停，未确认状态可见；不会使用管理员 Token 代发 |
| 合成 Customer B 访问 A 来源/历史 | 拒绝，不受单实例或单客户演示模式影响 |
| client 自报 Device Identity | Phase 1 拒绝，不开启无人值守路径 |

## 8. TBC Decisions

> **2026-10-09 修订（MVP）**：下表“最迟决策点”中的“M1 前”按新路线读作“Phase 2 认证与授权工作开始前”；I03 的“M2”读作相应功能实施前。事项本身均未关闭。MVP 新增的待定事项见 [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) 第 15 节。

区分“必须在 M1 相关契约实现前决定”与“可在 M1 标明限制、等设备/部署阶段再确认”。不要为尚未获批场景做假设性实现。

| 编号 | 事项 | 负责人 / 所需证据 | 最迟决策点 |
|---|---|---|---|
| L01 | License 生效/到期的日期、时区、边界；是否允许 perpetual | 业务/公司授权负责人，具体案例 | M1 schema 与授权契约定稿前 |
| L02 | 基础功能与选购功能清单，Feature→Permission 映射；是否需要功能独立到期/配额 | 产品/业务负责人，授权矩阵 | M1 schema 与授权契约定稿前 |
| L03 | 客户到期/停用与用户到期后 History/Export/只读政策，是否宽限 | 业务/客户数据负责人；**账户到期后只读保持 TBC** | M1 前确认原型基线或明确暂不实现例外；正式使用前必须定案 |
| L04 | 公司谁能建号/续期/撤销，是否需审批原因、双人复核 | 公司管理负责人，职责清单 | M1 管理工作流实施前；双人复核不默认为已要求 |
| L05 | License 管理是本地权威还是已要求中央发布 | 项目负责人 | M1 前确认本地最小方案是否接受；未批准不实现中央化 |
| I01 | 扫描必须有人在岗还是允许无人值守？人工退出/到期的现场动作 | 业务/现场负责人，真实班次流程 | 真实设备接入前；Phase 1 仅 Operator-bound Fake |
| I02 | Device Identity 代表 Scanner、Controller 还是 Edge Agent；设备能力/凭据存储 | 设备工程师，现场拓扑与协议 | Phase 2 前 |
| I03 | 换人后 pending 由谁负责，归因是否允许代提交 | 业务负责人，交接流程 | M2 若提供换人接管则先确认；否则不实现 |
| I04 | 撤销传播时限、在途请求切点、离线提交/到期前积压数据规则 | 业务/安全/设备负责人，故障案例 | 真实无人值守/离线方案前 |
| D01 | 生产条码允许存公司还是必须客户本地；备份位置及访问主体 | 公司与客户，明确批准 | 任何真实客户数据导入/生产部署前 |
| D02 | 客户网络出入站、Tailscale 所属/管理/可达性、是否允许维护通道 | 双方 IT，实际网络验证 | 远程接入前；不假定公网开放 |
| D03 | 各实例主机/磁盘/备份/补丁/恢复责任，RPO/RTO | 运维/客户负责人，恢复方案 | 生产试点前 |
| D04 | 中央断线下新登录、已有会话、授权续期、撤销与时钟回拨策略 | 公司安全与业务负责人 | 选择 C 之前，不阻塞当前单实例 Fake |

M1 启动前的重点不是先解决全部现场协议，而是认可：**客户授权确实列入 M1、最小功能映射与期限语义、公司管理范围、到期例外未决时的明确限制、本地授权原型方案。** 真实 Operator/Device 运行政策、A/B/C 生产选择和远程连接不能从 M0 配置或演示结果推定已批准。

## 9. Risks

| 风险 | 触发或失败信号 | 应对 |
|---|---|---|
| 只用 User Expiry 表达购买授权 | 用户有效就能继续使用已到期客户功能 | M1 加独立 License/Entitlement，后端每请求检查 |
| Customer Admin 自行“购买”功能 | 通用 Settings/Customer PATCH 能改期限或 grants | company-only 管理能力、白名单输入、所有写入口审计 |
| 到期后无法续期 | 公司管理 API 也要求目标客户 License 有效 | 公司授权管理和客户业务动作明确区分，不能使用无条件超级管理员 bypass |
| Feature Flag 混同 Entitlement | 配置 true 即使用未购买功能 | 三层上限相交；未实现模块依然拒绝 |
| 用户 Session 承担设备长期认证 | 后台缓存密码、无限续期或共用 Super Admin Token | Phase 1 暂停 Fake；未来经批准的独立 Device Identity |
| 到期动作误伤现场连续生产 | 将暂停 Fake 的原型行为直接用于真实 Scanner/产线 | 现场运行政策与安全动作 TBC，实际接入前验证 |
| 撤销被宣称“全球即时” | 离线客户仍接受旧授权，或在途请求无法解释 | 定义本地切点、版本和中央传播/租约限制，不承诺不可能的即时性 |
| 集中存储未经批准 | 开发服务器开始接收不同客户真实 Barcode | 单实例只用合成数据；生产数据位置必须单独批准 |
| B/C 维护与备份漂移 | 某客户未更新、备份遗漏、恢复导致 revoked 恢复为 active | 每实例责任人、恢复后授权复核；中央同步只有需要时再设计 |
| 本地管理员能改数据库/时钟 | 篡改 License 表绕过期限 | 应用 RBAC 不等于防本地 OS/DB 管理员篡改；生产威胁模型 TBC，不能声称本地许可不可破解 |
| 永久历史与访问许可混淆 | 到期清库，或以永久保留宣称永远免费访问 | 数据留存独立；只读/取回权利单独确认 |

可测试的关键假设：

- **本地最小授权足以支撑 Phase 1**：若 M1 能完成变更、即时后续请求检查、审计和隔离测试，即满足原型；若必须实时跨站授权，需重新评审范围，不临时加远程服务。
- **Operator-bound Fake 能验证核心流程**：会话失效暂停与恢复可对账即通过；若要求在无人值守模式下验收真实连续扫描，该要求属于后续接入，不以 Fake 成功替代。
- **单实例能保留多客户隔离设计**：合成 A/B 互访负测应通过；若为了演示删除 tenant filter，说明边界不合格，不应推进。

## 10. Implementation Boundaries

本轮仅创建本文档。没有修改 V1 源码或原 `SMART_TRACK_V2_ARCHITECTURE.md`；没有建立项目、数据库、migration；没有实现 Login、License、Scanner、Device Authentication；没有部署任何服务器、配置 Tailscale、公网访问、中央服务或 commit/push。

当前 Phase 1 明确不包含：Billing、Payment、Remote License Server、真实无人值守认证、多服务器部署、跨站授权同步、License 签名/反篡改平台，以及为了上述未来能力新增的微服务、消息总线或分布式系统。

对后续阶段的授权边界：本 Addendum 是规划交付，**不自动授权进入 M0/M1/M2 coding**。M0 的预留不等于 M1 已实现；M1 本地授权不等于公司已批准集中 Barcode；Fake 的会话保护不等于现场停线方案。

审查基线：原架构 SHA-256 为 `BC24FDAE95C8E71EE47F2E9576D6C6CFAB24424148553D653556B58520057E0F`。开始本轮时目录有 136 个既有文件；交付核验结果为全部既有文件 SHA-256 一致，0 修改、0 删除，仅新增此 Addendum，总数 137。10 个必需章节与 Markdown 代码块完整性已检查；没有运行应用或功能测试。

输出路径：`C:\Users\25795\OneDrive\Desktop\v1.0.0.2 - test\SMART_TRACK_V2_ARCHITECTURE_ADDENDUM.md`

Architecture addendum review complete.  
No production implementation started.
