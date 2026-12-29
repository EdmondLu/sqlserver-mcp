export const groups = [
  ["查询与诊断", [["SELECT", "查询数据"], ["VIEW DEFINITION", "查看对象定义"], ["SHOWPLAN", "查看执行计划"]]],
  ["数据修改", [["INSERT", "插入数据"], ["UPDATE", "更新数据"], ["DELETE", "删除数据"]]],
  ["业务过程", [["EXECUTE", "调用存储过程"]]],
  ["受控部署", [
    ["PROCEDURE", "存储过程"], ["FUNCTION", "函数"], ["VIEW", "视图"],
    ["TRIGGER", "触发器"], ["TYPE", "表类型"], ["CREATE TABLE", "创建表"],
    ["ALTER TABLE", "修改表结构"], ["MANAGE INDEX", "创建或修改索引"], ["DROP INDEX", "删除索引"]
  ]]
];
export const permissions = groups.flatMap(([, items]) => items.map(([key]) => key));
export const hasDeployment = items => groups[3][1].some(([key]) => items.includes(key));
export const hasWrite = items => groups[1][1].some(([key]) => items.includes(key));
export const switches = {
  requireWhere: "更新和删除必须带 WHERE",
  allowCrossDatabase: "跨库读取",
  allowDmvQueries: "查询动态管理视图（DMV）",
  allowServerLevelDmv: "服务器级 DMV",
  allowTempBatch: "临时表批处理"
};
export const limits = {
  defaultLimit: ["默认返回行数", "行", 1, 500],
  maxRows: ["最多返回行数", "行", 1, 5000],
  maxResultMb: ["结果大小上限", "MB", 1, 100],
  maxTextLength: ["文本长度上限", "字符", 100, 100000],
  maxLobMb: ["大对象上限", "MB", 1, 512],
  maxLobChunkSize: ["大对象分块大小", "字节", 1024, 1048576],
  lockTimeoutMs: ["锁等待超时", "毫秒", 1, 60000],
  connectTimeoutSeconds: ["连接超时", "秒", 1, 60],
  commandTimeoutSeconds: ["命令超时", "秒", 1, 300],
  maxCommandTimeoutSeconds: ["最长命令超时", "秒", 1, 300]
};
export const logging = {
  maxFileSizeMb: ["单个文件上限", "MB", 1, 100],
  maxRetainedFiles: ["保留文件数", "份", 1, 100]
};
export const affected = ["单次影响行数上限", "行", 1, 1000000];
export const tools = [
  ["core", "通用核心", "查询、诊断、比较与受控部署"],
  ["lowcode", "低代码", "按库启用易构云和动态 UI 解析"],
  ["fastreport", "FastReport 报表", "离线检查、替换、对比与补丁"]
];
export const formats = [["content_json", "内容中的 JSON"], ["structured_only", "仅结构化结果"], ["dual", "同时返回两种格式"]];
export const intents = [["ReadWrite", "读写"], ["ReadOnly", "只读"]];
export const extensions = [["dep", "DEP 易构云"], ["dyncui", "DyncUI 动态 UI"]];
export const pages = {
  connections: ["连接与数据库", "server"], profiles: ["权限模板", "shield"],
  credentials: ["凭据管理", "key"], settings: ["基础设置", "sliders"]
};

export const idHint = "以字母或数字开头，可含英文句点、下划线或短横线，最多 64 位。";
export const restartMessage = "连接 ID、工具组或日志设置与运行中的 MCP 不一致时，只有 list_connections 可用。请重启 MCP 并刷新工具列表，再核对生效版本。";
