# SQL Server MCP v4

[English](README.md) · [配置示例](docs/examples/v4.sample.json) · [评审与切换验收](docs/v4-acceptance.md) · [安全说明](SECURITY.md) · [开发与验证](CONTRIBUTING.md) · [更新记录](CHANGELOG.md) · [MIT 许可证](LICENSE)

通过模型上下文协议（MCP）客户端查看 SQL Server 对象、比较已部署的模块、运行受控查询和诊断。在隔离的开发库中，还可按需分别开放数据修改、存储过程调用和结构部署。

**4.0.0 正在开发中**，目标平台为 Windows 和 macOS，使用 .NET 10（`net10.0`）。所有访问数据库的调用都要指定逻辑连接和实际库名。没有默认目标，连接失败也不会自动切换。客户端能看到工具，不代表当前库允许调用。

## 先离线查看连接清单

1. 在仓库根目录使用 .NET 10 SDK（开发工具包）生成依赖本机运行时的程序。运行机器需要 .NET 10 和 ASP.NET Core 10 两个共享框架。

   ```sh
   dotnet publish src/SqlServerMcp/SqlServerMcp.csproj -c Release --no-self-contained -o artifacts/v4
   ```

2. 在仓库外新建仅本人可读写的目录，将 `artifacts/v4` 下的**全部内容**和 [v4.sample.json](docs/examples/v4.sample.json) 复制进去。以下命令都在新目录运行。日志会写到配置文件旁，请保留 `docs` 下的示例原件。
3. 让客户端用标准输入输出（stdio）启动以下命令。手动启动时，程序会静默等待 JSON-RPC（远程过程调用协议）输入。改用客户端启动前先结束手动进程。

   ```sh
   dotnet sqlserver_mcp.dll --config v4.sample.json
   ```

4. 用空参数 `{}` 调用 `list_connections`。应看到 `lab / SampleDb` 使用 `readonly`（只读），`mirror / SampleDb` 使用 `metadata-only`（仅查看定义），`nonReadOnly`（非只读目标清单）为空。示例采用保留的 `.invalid` 域名，这一步无需凭据或网络。配置实际目标后再测试连接和运行 SQL。

## 配置自己的数据库

在独立进程中启动本机管理界面，使用新的配置文件。

```sh
dotnet sqlserver_mcp.dll manage --config local.json
```

管理界面只监听本机回环地址。请在 5 分钟内用本机浏览器打开终端显示的一次性链接，不要转发。登录后会话有效期为 30 分钟，按 Ctrl+C 停止服务。

1. 在**凭据管理**中用 `lab-reader` 这样的 ID 保存最小权限 SQL 登录账号。凭据单独写入，放弃配置草稿不会撤销改密。共用该 ID 的连接都会使用新凭据。
2. 在**连接与数据库**中新增连接，填写服务器地址、选择凭据 ID、逐个添加物理库名。先使用 `readonly`，检查加密和证书验证设置。
3. 在**权限模板**中可复制内置模板后单独编辑。在**基础设置**中检查工具组、超时、结果上限、返回格式和日志。
4. 点击**预览并保存**，逐库核对新增权限和生效范围。启用存储过程调用时，要检查是否允许整个架构。保存后再用**测试连接**。这一步会实际访问指定库，结果只代表该库。

补齐缺失的凭据或更新共享凭据前，请核对将使用该账号的连接。配置和凭据库各自有版本号。其他窗口改过配置时，旧页面不会直接覆盖配置或连接到更改后的地址。凭据库里任一条记录发生变化，也会阻止旧窗口继续写入凭据。页面会重新读取状态，保留尚未保存的配置草稿。如果仍有版本冲突，先用**核对草稿**记下改动，再放弃草稿并在最新配置上重新编辑。

终端可用 `dotnet sqlserver_mcp.dll cred set lab-reader --config local.json` 隐藏输入账号和密码。`cred list` 只列出 ID，`cred remove lab-reader` 可移除不再被配置引用的凭据。每次操作都指定同一个 `--config`。加密凭据库文件为 `local.json.vault`，解锁密钥由 Windows 凭据管理器或 macOS 钥匙串保管。密码不写进 JSON 或命令参数。

在 MCP 客户端注册 **stdio** 启动命令。以下示例假设客户端工作目录就是上面的私有目录，否则请把两个文件名都换成本机绝对路径。

```json
{
  "mcpServers": {
    "sqlserver": {
      "command": "dotnet",
      "args": ["sqlserver_mcp.dll", "--config", "local.json"]
    }
  }
}
```

通过 `--config` 指定一份 UTF-8 编码的 JSON 配置。出现未知字段或重复的键时会拒绝加载。省略该参数时读取程序目录下的 `sqlserver_mcp.json`。MCP 工具不提供管理界面或凭据操作。保存后运行 `list_connections`，对照 `savedRevision`（已保存版本）和 `effectiveRevision`（当前进程生效版本，也由 `revision` 返回）。两个版本只标识配置文件，不随单独换密变化。

| 变更 | 生效方式 |
| --- | --- |
| 模板、库清单、扩展、服务器、驱动、凭据、限额、返回格式 | 下次调用时按配置和加密凭据库的内容摘要检查变化。运行中的调用沿用原快照。 |
| 新增、移除或重命名连接 ID，改动 `toolGroups` 或 `logging` | `list_connections` 返回 `restartRequired: true` 和原因，暂时隐藏授权清单。其余工具返回 `CONFIG_INVALID`。重启 MCP 并刷新客户端工具列表后再核对。 |
| 对已有 `connection` 调用 `reload_connection` | 刷新当前连接与复用同一凭据的其他连接，清理凭据缓存、连接池和元数据。仍需重启才能应用上一行的变更。 |

连接失败时先停止重试。打开连接失败仍返回 `SQL_CONNECTION_FAILED`，可查看 `sqlErrorNumber` 和 `errorDetails.reason`。例如 `18456` 表示服务器拒绝登录，不能仅凭此判断密码错误。若同时返回 `4060`，优先核对目标库名称、状态和访问权限。仅当有网络故障证据且目标依赖内网时才建议检查 VPN。建立连接超时与执行 SQL 超时分开处理。

### 重查询的等待时间

V4 所有连接共用一套 `limits`。新配置默认每条 SQL 命令等待 60 秒。预期查询较慢时，可在首次调用 `run_readonly_query`、`run_readonly_batch` 或 `explain_query_plan` 时显式传 `timeoutSeconds`，例如 `180`。允许范围从 1 秒到 `maxCommandTimeoutSeconds`，默认上限 300 秒。单次设置不改变后续请求，也不触发自动重试。

通过 `list_connections` 返回的 `limits` 核对生效值。已有配置的显式值继续有效。若只指定低于 60 秒的上限，默认命令超时也随之降低。连接超时默认 10 秒，锁等待默认 5,000 毫秒，二者独立于命令超时。网关和客户端另有单次调用时限，需要给连接、执行和返回结果留出时间。配置示例见 `sqlserver_mcp.example.json`。

## 按用途选工具

从 `list_connections` 复制名称，保留大小写。目标参数放在调用顶层，即使只有一个库也要填写。查看数据库响应中的 `connectionContext`（连接信息），比较模块时同时核对 `left` 和 `right` 两侧。

| 工具 | 目标参数与用途 |
| --- | --- |
| `list_connections` 和四个可选的 FastReport 报表工具 | 不传目标，可离线使用。 |
| `reload_connection` | 只传 `connection`。 |
| `compare_modules` | 左侧传 `connection`、`database`、`name`，右侧传 `otherConnection`、`otherDatabase`、`otherName`，同库比较也要写全。两侧都需要 `VIEW DEFINITION`，按顺序读取。只有同一目标上解析后的架构名和对象名都完全相同时才复用读取结果，大小写不同会分别读取。 |
| 其他数据库工具 | 都传 `connection` 和 `database`，包括 `test_connection`、`health_check`、校验和部署预演。 |

实际目标配置好后，可用以下**参数**调用 `run_readonly_query`，只返回一行常量。

```json
{"connection":"lab","database":"SampleDb","sql":"SELECT @n AS sample_value","parameters":{"n":1}}
```

用 `compare_modules` 比较两条连接上的同名模块时，可参考以下参数。对象名为示例。

```json
{
  "connection": "lab", "database": "SampleDb", "name": "SampleView",
  "otherConnection": "mirror", "otherDatabase": "SampleDb", "otherName": "SampleView"
}
```

- **查结构和依赖。** 已知对象时，查列用 `describe_table`，读源码用 `get_module_definition`，追依赖用 `get_dependencies`，综合交接用 `get_object_overview`。名称不确定时再用 `find_objects`，`objectTypes` 使用 `procedure` 等完整类型名。`batch_metadata` 每次最多 20 项，按连接和库分批，子项不传 `requests[i].database`。目标冲突会在预检阶段拒绝整批，运行期的单项错误可与其他结果一并返回。
- **做诊断。** 单条只读查询或带公用表表达式（CTE）的查询用 `run_readonly_query`。需要本地临时表时用 `run_readonly_batch`，结束时回滚。估算执行计划用 `explain_query_plan`。较长或反复执行的查询可用 `sqlFile` 传本机绝对路径，与 `sql` 二选一。先查看结果是否截断，再下结论。
- **核对变更。** 用 `validate_tsql` 校验 `script` 或 `filePath`。用 `compare_local_to_db` 核对单个对象，用 `verify_deployment_set` 核对一组文件。静态校验通过仍可能部署失败。
- **追踪低代码页面。** 保留 `core` 核心工具组，在 `toolGroups` 中加入 `lowcode`，并在目标库的 `extensions` 中选择 `dep`、`dyncui` 或两者。已知菜单时可向 `inspect_lowcode_page` 传入 `menu:<编码、路由或名称>`。也可把 `trace_lowcode_references` 反查得到的 `pageRef` 传给 `inspect_lowcode_page` 查看页面。这两项和配置检索 `search_config_text`、补丁核验 `verify_config_patch_file` 都需要 `SELECT` 和 `VIEW DEFINITION` 权限。
- **处理 FastReport 报表。** 在 `toolGroups` 中加入 `fastreport` 可离线检查报表、比较内容、替换片段和生成补丁。生成补丁不会执行写入，也无法证明打印效果。

需要按列顺序返回数组时，用 `rowFormat=compact`，也接受 `array`。需要详细静态校验时，用 `detailLevel=full`，也接受 `detailed`。默认值仍为 `objects` 和 `summary`。

### 比较本地文件或查找候选

`compare_local_to_db` 需要 `connection`、`database`、`name` 和目标库的 `VIEW DEFINITION`（查看定义）权限。路径使用 MCP 运行机器上的绝对路径。已知文件时，直接使用第二个示例。

```json
{"connection":"lab","database":"SampleDb","name":"SampleView","root":"/work/sql","excludePatterns":["**/archive/**"]}
```

目录搜索只列出候选并返回 `compared=false`，不读文件正文，不连接数据库。即使只有一个候选，也要核对项目路径和来源后再比较。看到 `search_incomplete` 表示达到上限或跳过了无法访问的路径或链接。`maxCandidates` 只控制展示条数，扫描上限按过滤前的 20,000 个 SQL 文件计算。

```json
{"connection":"lab","database":"SampleDb","name":"SampleView","filePath":"/work/sql/views/SampleView.sql"}
```

比较表结构时传 `kind="table"` 和精确文件路径。能确定文件声明与目标冲突时，在读库前返回带 `target_conflict` 的 `CONFIG_INVALID`。仅在传 `root` 时使用 `patterns`、`excludePatterns` 和 `maxCandidates`，各项目自行提供排除规则。两种路径都不传或同时传入都会报错。

### 一次核对多个对象

整批响应序列化后须符合 `limits.maxResultMb`。若单项能返回，合并后却出现 `RESULT_TOO_LARGE`，请拆成较小的批次，或缩小字段和行号范围。文件比较会先核对声明目标，冲突记在对应子项中。

同一连接、同一库的独立查询可放进 `batch_metadata`。批量概览和依赖查询只查系统目录，支持双向 `both` 或向外 `outgoing` 的直接依赖。需要查找文本引用时单独调用 `get_dependencies`，传入 `direction="both"` 和 `includeTextMatches=true`。追踪调用点或多层依赖图也用单独调用。

```json
{
  "connection": "lab", "database": "SampleDb",
  "requests": [
    {"operation":"get_object_overview","name":"dbo.Orders","includeDependencies":false},
    {"operation":"get_dependencies","name":"dbo.SaveOrder","direction":"outgoing"},
    {"operation":"get_module_definition","name":"dbo.SaveOrder","outline":true},
    {"operation":"get_module_definition","name":"dbo.SaveOrder","keywords":["OrderId","Total"],"includeLineNumbers":true}
  ]
}
```

同批内，对同一模块的概要和切片只读取一次原文。下一次请求会重新读取。查多处逻辑时可用 `keywords` 合并重叠片段，注意 `selection.keywordsTruncated` 和 `selection.matchesTruncated`。概要标出静态引用首次出现的行号。先看 `analysisStatus` 和 `truncatedSections`，再用 `startLine` 和 `endLine` 核实代码。仅凭引用无法判断实际执行路径。

### 如何核实低代码配置

已知页面可直接调用 `inspect_lowcode_page`，例如 `dep:form:123`、`dep:query:456`、`menu:CODE` 或 `dyncui:Page`。从表、列或过程查影响面时，先用 `trace_lowcode_references` 按字面值反查，核对每项是否启用。缺少证据时再按需补查。

DEP 表单在布局允许时会返回字段联动、自动填充列表、按钮名称及修改时间。提出改动前核实启用状态、版本和原文。单条证据中无值的可选属性（例如 `bindings` 或 `approval`）可能省略，覆盖范围与截断状态请另行核对。

从菜单找到页面后，用返回的 `pageRef` 回查，核对同一应用、页面和菜单。DEP 支持内嵌参数与独立菜单参数表。若表单缺少直接单据类型键，可通过同一菜单上的 `FormNo` 和 `BillTypeNo` 查找审批完成事件。留意证据的 `path`、菜单标识和启用状态。静态过程清单只反映可解析的调用，不表明某个分支一定执行。

在审批完成事件的 `approval.mappings` 中，按 `fetches` 核对取值列和变量，按 `inserts` 核对变量和表变量的目标列，再按 `arguments` 核对过程实参。序号和行号从 1 开始。只记录位置明确的直接变量，跳过计算表达式和有歧义的投影。每类最多返回 64 条，超限会标出 `truncated`。跨语句的同名变量可能被重新赋值，需结合对应语句判断。

查动态 UI 的指定列时，给 `inspect_lowcode_page` 传 `"fields": ["amount", "quantity"]`。默认的 `detailLevel="auto"` 会返回这些字段的绑定、相关脚本和覆盖状态，省略布局 JSON 正文和无关证据。可显式选用 `focused`，此时需要动态 UI 页面和字段名。需要保留页面其他证据时使用 `full`。保留 `fields` 会继续筛选绑定，去掉 `fields` 可查看全部可用绑定。DEP 页面和引用反查不自动精简。

使用 1 至 32 个区分大小写的准确字段名。每份 JSON 先筛选再取最多 100 条绑定。出现 `bindings_clipped` 时缩小字段列表。分别核对整页和控件的 `coverage[].bindingStatus`，并检查脚本是否截断或存在同名候选。工具按唯一的 `control_name` 查找列的独立编辑控件。精简返回不改变数据库读取权限或原文上限。工具不执行页面脚本，静态绑定无法证明运行时一定可编辑。

## 权限与事务

v4 配置的格式版本为 **`configVersion: 1`**。未列出的库不可访问。已列出但仅填 `{}` 的库使用 `readonly`。内置模板名保留，自定义模板放入 `profiles`，其中的 `permissions` 数组按下表的大写字符串填写。标签、说明和驱动路由意图 `applicationIntent` 不参与授权。SQL Server 独立检查实际登录账号的权限。

| 内置模板 | 允许直接发起的操作 |
| --- | --- |
| `metadata-only` | `VIEW DEFINITION`（查看定义） |
| `readonly` | `SELECT`（查询）、`VIEW DEFINITION`、`SHOWPLAN`（查看执行计划） |
| `module-deploy` | 只读权限加 `PROCEDURE`（过程）、`FUNCTION`（函数）、`VIEW`（视图）、`TYPE`（表类型）部署 |
| `guarded-deploy` | 模块部署权限加 `TRIGGER`（触发器）、`CREATE TABLE`（建表）、`ALTER TABLE`（受控改表）、`MANAGE INDEX`（建改索引）、`DROP INDEX`（删除索引） |
| `data-test` | 只读权限加 `INSERT`（插入）、`UPDATE`（更新）、`DELETE`（删除） |

所有内置模板都没有 `EXECUTE`（调用过程）。如需调用过程，请在自定义模板中启用 `EXECUTE`，并在 `allowedProcedures` 中列出具体过程，如 `dbo.SampleProcedure`。也可用 `procedureSchemas` 开放整个架构，建议优先逐个授权。部署范围由 `allowedSchemas` 限制，默认 `dbo`。数据库账号也应按对象和操作最小化授权。

**跨库读取默认关闭。** 受控查询优先写 `schema.object`。使用三段式名称需要起始模板打开 `allowCrossDatabase`，且引用的库在同一连接下列出并允许 `SELECT`。四段式名称会被拒绝。`OPENQUERY` 另受 `linkedReadServers` 清单限制。SQL 文本不能切换 MCP 连接。直接写入、过程调用和部署都限于明确选定的库。

链接服务器名称和库名区分大小写。每个已授权的 `OPENQUERY` 远端查询限单条只读查询，远端库范围由链接登录映射决定。对于有歧义的 XML 列方法，建议使用 `(t.doc).value(...)` 或显式转换到 XML。

**显式填写执行模式。** 以下工具仅用于获准的目标，预演或试跑也要验权。事务校验使用 SQL Server 2016 及以上版本的 `CURRENT_TRANSACTION_ID()`。

| 工具 | 默认行为 | 操作范围 |
| --- | --- | --- |
| `execute_dml`（修改数据） | `dryRun: true` 会实际执行再回滚。设为 `false` 才提交。 | 一个不含 `GO` 的批次，逐项检查权限。`requireWhere` 默认要求更新和删除的 `WHERE` 包含列过滤条件。整批直接影响行数上限 `maxAffectedRows` 默认为 1,000 行。 |
| `execute_procedure`（调用过程） | `rollbackOnly: true` 会实际调用并请求回滚。设为 `false` 才由服务提交。 | 传本库 `schema.procedure` 和具名参数。过程内部写入不受直接数据修改的行数上限约束。 |
| `deploy_tsql_script`（部署结构） | **默认预演，显式传 `dryRun: false` 才执行部署。** 预演时只检查目标，不执行 DDL（数据定义语句）或写备份。 | `script` 和 `filePath` 二选一。正式部署会保存可用的变更前快照，再将所有由 `GO` 分隔的批次放在同一事务中执行。 |

部署会拒绝单独删除模块或表类型、删表、清表、删列、顶层数据修改和任意 `EXEC`。配对重建对象或变更列、约束、触发器与索引仍可能影响现有数据和行为。过程、触发器和所有权链可能造成间接写入。事务回滚无法撤回外部消息、复原已分配的自增值或撤销过程内部已经提交的工作。开放写入前请阅读[安全说明](SECURITY.md)。

**写操作不要自动重试。** 收到 `TRANSACTION_OUTCOME_UNKNOWN` 表示未确认事务最终结果，请先核对库内状态和外部影响。部署返回 `transactionCommitted: true` 并提示提交后检查失败时，变更已提交，只需另行核查目标。

使用 `execute_dml` 的 `sql` 或 `sqlFile` 参数提供脚本，文件使用本机 .sql 绝对路径。写入目标限当前数据库的本地用户表。通过 `execute_procedure` 调用过程时传架构限定名与命名参数。仅在隔离环境验证试跑的间接影响后，再考虑提交。

部署脚本中的对象目标使用显式的 `schema.object`。通过改表语法启停触发器同时需要改表和触发器权限。索引替换或禁用同时需要建改和删除索引权限。查看双向依赖时，默认先查系统登记的关系，按需加 `includeTextMatches: true` 扫描源码。

## 从 v3 迁移

1. 保留原程序、配置、凭据引用和客户端启动参数，以便回退。为 v4 单独建目录，从示例或 `manage` 开始。v4 不接受旧版配置格式或 `--read-only-config` 参数。
2. 为每台服务器或角色分配平级连接 ID。将 `replica:SampleDb` 这样的前缀路由改为连接 ID 和实际库名 `SampleDb`。逐个重建 `databases` 清单，从只读开始，核对原有权限后再开放变更。
3. 重新录入凭据，或在交互式终端运行 `dotnet sqlserver_mcp.dll cred set lab-reader --import SampleLegacyTarget --config local.json`。该命令只复制一次本机系统凭据，保留原项。
4. 刷新工具列表，更新调用参数，按目标拆分元数据批次。在隔离环境同时验证应放行和应拒绝的操作。切换前分别验证两端系统凭据、SQL Server 和实际客户端或网关。回退客户端时恢复旧启动参数，已提交的数据库变更需另行恢复。

更新 v3 客户端时，请按 `tools/list` 返回的最新参数定义调整调用。以下为常见的顶层工具变更。

| v3 工具 | v4 调用方式 |
| --- | --- |
| `find_column`、`resolve_object` | 用 `find_objects`，分别传 `column` 或 `resolve`。 |
| `get_indexes`、`get_constraints`、`get_foreign_keys` | 用 `describe_table`，按需开启 `includeIndexes`、`includeConstraints` 或 `includeForeignKeys`。 |
| `get_callers`、`get_callees`、`get_dependency_graph` | 用 `get_dependencies`，将 `direction` 设为 `callers`（调用方）、`callees`（被调用方）或 `both`（双向）。需要依赖图时传 `maxDepth`。 |
| `analyze_module_temp_tables` | 用 `get_module_definition`，传 `analyzeTempTables: true`。 |
| `validate_tsql_script`、`validate_tsql_file`、`validate_deployment` | 用 `validate_tsql`，传 `script` 或 `filePath`。核对部署目标时传 `filePath` 和 `targetCheck: true`。 |
| `explain_query_plan_summary` | `explain_query_plan` 默认返回摘要。需要 XML 时传 `includeXml: true`。 |
