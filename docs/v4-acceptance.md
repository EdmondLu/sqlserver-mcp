# v4 开发验收与切换

本地开发版提供平级连接、按库授权、配置管理、受控数据操作和两类可选扩展。服务默认只加载通用工具。管理面独立启动，配置及凭据都放在用户指定的私有目录。旧版在验收完成前继续服务。

## 从哪里开始评审

| 任务 | 入口和边界 |
| --- | --- |
| 配置与策略 | `Configuration/V4Config.cs` 做严格校验并为每个目标创建独立选项。`Configuration/DatabasePolicy.cs` 定义 16 个操作。模板名称只做引用。 |
| 调用 | `Tools/V4Tools.cs` 注册工具并声明必填目标。`Infrastructure/McpToolCallFilter.cs` 在调用前预检参数，`Infrastructure/ConnectionRegistry.cs` 检查权限并绑定当前快照。 |
| 跨库与批处理 | `Sql/ReadonlySqlGuard.cs` 检查三段式目标。`Sql/SqlMetadataService.BatchPreflight.cs` 校验整批，参数或库名冲突时不发起查询。 |
| 变更与测试 | `Sql/DdlDeploymentSqlGuard.cs` 逐项核查部署动作。`Sql/GuardedData*.cs` 及 `Sql/SqlMetadataService.DataOperations.cs` 分别处理数据脚本、命名参数、事务和影响行数。 |
| 低代码 | `Extensions/LowCode/` 将可用列、页面、菜单、审批事件及引用证据合并。关注缺表、同名菜单、部分结果和字面命中误判。 |
| 本机管理 | `Management/ManagementService.cs`、`ConfigStore.cs` 和 `Credentials/` 不依赖页面。命令行与本地 Web 共用管理接口，MCP 工具不能修改管理配置或提取密码。 |

路径均相对 `src/SqlServerMcp/`。详细启动方式和预设见[中文说明](../README.zh-CN.md)，安全边界见[安全说明](../SECURITY.md)。

## 不依赖数据库的验证

使用 .NET 10 SDK 和 Node.js 24 或更新版本。运行命令前将临时目录设到本机可写的私有测试路径。

```sh
dotnet test SqlServerMcp.sln -c Release --nologo
node --test tests/SqlServerMcp.Tests/ManagementWeb.test.mjs
dotnet list SqlServerMcp.sln package --vulnerable --include-transitive
```

- `V4ProcessTests` 在真实标准输入输出子进程上执行协议握手、工具发现、只读拒绝、权限热更新和合成报表检查。验证三种响应格式、无目标时不附连接信息、待重启时只报告版本和原因并隐藏旧授权。
- `StdioChecksEveryPermissionBeforeCredentialsAndHonorsRevocation` 使用无凭据的临时配置。16 项操作分别授权一次，再撤销同一项并重新调用。授权时应在读取凭据处停止，撤销时应在读取前拒绝。此检查只覆盖 MCP 策略，无法证明 SQL Server 角色和实际执行结果。
- `V4IntegrationTests`、`SqlServerRouterTests` 覆盖同名库、共享凭据、预检、保存冲突、配置版本和跨库目标。检查未授权请求在读取凭据前失败。
- `ReadonlyBoundaryV4Tests` 覆盖只读查询、临时批处理、特殊表来源、跨库限定名及链接查询。`DeploymentPermissionTests` 和 `GuardedData*Tests` 覆盖部署权限、语句解析、参数绑定与模拟事务。模拟测试不能证明 SQL Server 已提交或回滚。
- `ToolContractFixTests` 和 `QueryStoreTests` 核对批量预检、分页与计划请求、日志及事务响应。参数冲突时整批不启动，运行中对象查找失败时保留其他结果。
- `LowCode*Tests` 使用合成表结构、配置和事件。专用扩展不承诺识别动态构造的 SQL 或完整的跨库调用链。
- `CredentialVaultTests` 使用替代密钥存储。`ConfigStoreTests` 验证锁竞争和损坏文件保留。`LocalManagement*Tests` 覆盖命令行、一次性会话和管理接口。不能据此宣称已通过两端系统密钥验收。

## 切换前的独立验收

仅在获得授权的专用环境执行。不要将环境配置、连接字符串、业务结果或密钥加入仓库。测试时保留旧版入口和恢复方法。

1. 在 macOS 和 Windows 分别使用专用系统凭据与临时加密库。检查多连接共用、等长换密、锁定后读取失败、损坏拒绝覆盖以及重启恢复。Mac 用新构建的程序验证后台读取能否正常结束，Windows 验证并发读写和替换。管理端保存后，对照 `list_connections` 的 `savedRevision` 和 `effectiveRevision`。工具组、连接名或日志设置变化后重启并刷新目录。
2. 在隔离 SQL Server 使用相互独立的样本连接和同名库，验证 16 项权限允许和拒绝。逐项检查批内冲突、跨库拒绝、只读禁止部署预演、混合部署整单回滚、影响行数上限、过程的事务状态和外部依赖。试跑只使用无外部副作用的测试对象。
3. 验证表单审批事件、动态页面 JSON 与脚本、同字段跨框架反查。用返回的 `pageRef` 重新定位，检查一页多菜单和缺失来源。把长字段检索、对象概览、依赖方向与深度、计划摘要、整套发布核验列入回归。
4. 使用相同模型、隔离数据、任务提示和可比的非 SQL 工具集，对照旧版、经网关的新版、直连新版。优先判定正确性、覆盖与误授权，再比较工具选择、失败重试、轮次、耗时、可获得的上下文开销与并发内存。模拟调用数不能替代实测。
5. 对照原有授权清单检查每个目标，核对所有非只读项。更新调用说明、保存回退包，经批准后一次性切换。回退程序不会撤销已经提交的数据库操作。

## 隔离库重点复测

- 对照独立参数表，用菜单编码和页面编号双向核对 DEP 查询、表单以及动态 UI 页面。检查不同页面、不同菜单上的同名参数不会串用。对缺少单据类型列的表单，核实同一菜单下两种参数、事件和静态调用。另用一个不存在的表单验证不会替换成相近页面。
- 让合成审批事件读取两列，以不同顺序向两个表变量写入，再将其传给不同过程。对照 `approval.mappings` 的列名、变量、原始位置和行号，检查常量与计算表达式不会让后面的映射错位。用重复声明的游标、截断文本和星号投影验证不会猜测缺失的关系。
- 大页面分别不传和传 `fields`，对照整页与控件配置的目标绑定、状态和截断标记。确保停用或重名方法没有被当作唯一生效的方法。

- 让只有架构级元数据读取权限的账号查询表和过程概览。无权读取存储统计或依赖时，确认仍返回可见结构，缺失部分列入 `unavailableSections`。主动关闭依赖查询时不应误报权限不足。
- 让专用测试过程提交原事务、另开事务并写第二行。MCP 返回后保持进程运行，通过另一个会话确认第一行已提交、第二行未保留、没有阻塞读操作的遗留锁。发生 `TRANSACTION_OUTCOME_UNKNOWN` 时不得自动重试。对应写池会清理，其他正在使用该池的连接归还后会重新建立。
- 在大小写敏感和不敏感的库验证别名与目录排序规则。连接、实际写入库和链接服务器均按配置中的准确名称核对。使用专用只读远端登录验证链接查询的可见范围。
- 用合成 XML 列验证有别名的 `value`、`query`、`exist` 调用以及 `nodes` 结果列。核对诊断提示中的括号写法在目标引擎能否执行且保留原来的列绑定。区分 SQL Server 对类型名的解析与 MCP 对 `SYSNAME` 大小写的兼容处理。
- 在受控测试对象上分别检查事务被过程提前结束、连接中断、回滚失败、提交成功后检查失败。结果不确定时应收到 `TRANSACTION_OUTCOME_UNKNOWN`。提交成功后核查失败应返回 `transactionCommitted: true` 和警告。两种情况均不自动重试。
- 在专用还原库使用无外部副作用的测试过程。分别让过程正常报错、提交原事务再开启新事务后报错、切换事务后返回超限结果。用另一个会话核实标记行是否已落库。原事务提前结束后不能将清理新事务视为原事务成功回滚。记录驱动版本、请求模式、错误码及是否建议重试。
- 检查 SqlClient 8 对单节点、可用性组、连接池排队、登录超时的实际影响。用真实布局的合成页面复核编码菜单、短编号、重载脚本、缺失辅助表及间接依赖。菜单反查每组最多检查 8,192 个候选，截断时核对覆盖标记和耗时。
