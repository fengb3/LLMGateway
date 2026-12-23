# 按设备查询转发用量

启用[个人主机登录](server-login.md)后，`POST /v1/responses` 也纳入相同统计。非流式记录最终 JSON，流式记录 SSE 终态。一次工具调用可能带来下一轮推理请求。

每台设备使用独立的网关 Key。认证中间件成功后在 `HttpContext.Items["LLMGateway.ApiKeyId"]` 写入正整数，随后运行 `UsageMiddleware`。转发层仍须独立检查设备 ID。管理认证由统一的 `/admin/*` 策略提供，反向代理另限制管理入口仅回环可达。

只统计通过认证的 POST 推理请求，按请求开始时的 UTC 日期、设备 ID 和上游返回的模型分桶。支持 `/codex/responses`，兼容模式另有 `/v1/chat/completions` 和 `/v1/messages`。列表、健康检查、管理路径以及 `/device/usage` 自报均排除。没有读取请求体、请求头或 URL 参数来推断模型，响应中没有可识别模型时归入 `unknown`。可识别名称最长 80 个 ASCII 字母、数字、点、短横线或下划线，以 gpt-、claude-、codex- 或 o 加非零数字开头。仅接入可信的上游模型名称，勿在模型别名中包含敏感信息。

## 管理查询

通过管理认证后请求

```http
GET /admin/usage?from=2026-01-01&to=2026-01-31&deviceId=7&groupBy=device,model&limit=100&offset=0
```

| 参数 | 范围和默认值 |
| --- | --- |
| from、to | UTC 日期 YYYY-MM-DD，包含两端，最多 366 天。to 默认今天，from 默认 to 前 29 天 |
| deviceId、model | 可选。正整数设备 ID 和精确模型名，可按 unknown 筛选 |
| groupBy | 默认 day,device,model。还可用 device,model 或单独 device、model |
| limit、offset | 默认 100 和 0。分别允许 1–500 和 0–1000000 |

返回 `from`、`to`、`groupBy`、`limit`、`offset`、`rows`、`health`。按分组字段升序排列，设备字段名为 `deviceId`，无数据时 rows 为空数组。参数无效返回 400，SQLite 查询失败返回 503 和 health。每页单独读取已提交的数据，翻页时新写入的数据可能改变位置。查询不会强制刷盘。

- `requests` 等于 `success + failed + incomplete + cancelled`。HTTP 非 2xx、异常或失败终止事件记失败，请求取消优先记取消，已观察到的 SSE 流没有终止事件记 incomplete。按每个 HTTP 请求计一次，保留第一个终止事件。非流式缺少状态时按 HTTP 结果统计。`durationMs` 为累计毫秒数。
- `inputTokens`、`outputTokens` 只汇总同时有有效输入和输出的请求。`cachedTokens` 属于输入，`reasoningTokens` 属于输出，不再相加。Anthropic 输入合并普通、缓存读取和创建量，缓存子集仅指读取。兼容模式只能看到网关实际返回的字段。
- `unknown`、`unknownCached`、`unknownReasoning` 分别表示缺失完整用量、缓存量、推理量的请求数。全未知时对应量为 null，部分未知时为已知小计。缺失用量不按零估算，也不能据此推算订阅百分比。
- 对于 `POST /codex/responses`，若上游缺少可识别的响应类型，转发层最多检查开头 9 字节，识别分片的 SSE 字段或注释，兼容 UTF-8 BOM。识别成功后向客户端和计量模块标明 `text/event-stream`，保持原始字节和流式发送。已明确标注的 JSON 和模型列表不做前缀识别。
- 旁路仅暂存单个 SSE 事件的数据或单次非流式 JSON，解析缓冲上限 128 KiB。超过限制或 JSON 解析失败时 `partial` 请求数增加，转发字节原样保留，下一个 SSE 事件可继续解析。压缩或其他无法解析的内容可能丢失用量。正文、提示词、身份和密钥不写入统计库。

## 一致性与恢复

同一 `Gateway:DatabasePath` 目录独占一份 `usage.sqlite`，使用本地文件系统、WAL 和 `usage.sqlite.lock` 排他锁。不要把主库也命名为 usage.sqlite。同目录第二实例或无法初始化时启动失败。请持久化整个目录，避免单独复制运行中的主文件。设备 ID 需与网关库保持一致，重建网关库并复用 ID 会混入历史数据。日汇总持续保留。

后台每次等待最多 10 秒，累计 128 个请求提前唤醒。在内存中按桶合并，每批一次事务，单写者将最近批次标记与增量同时提交，防止同批重试重复累加。正常停机等待后台结束并刷写余量。强制退出可能丢失上次提交后的记录，包括正在写入的一批。阻塞或重试时窗口会延长。正在写入和待写各最多 4096 个请求，超限丢弃新计量。写入失败最多尝试 3 次，间隔 200 和 400 毫秒，最终未确认则放弃该批。

`health` 为进程内快照，重启清零。pending 含正在提交及待写请求，batches 为成功批次数，writeErrors 为失败尝试次数，dropped 含超限和最终未确认的请求。状态和查询结果的采样时刻可能略有差异。若 dropped 增长，检查目录空间、权限及写锁。统计仅供观察，无法恢复丢失的用量。

## 复验

```sh
dotnet test tests/LLMGateway.Tests -p:FluentAssertionsSkill=false --filter FullyQualifiedName~UsageTests
```

使用临时目录、内存测试服务器和合成响应。并发测试在 2048 个请求下检查 1–16 个写入批次，重启后追加 1 个请求并验证累计值。独立积压测试在消费者启动前送入 4100 个请求，验证无同步文件写入、4096 个请求合并为一批、4 个超限。批次是提交事务数，实际磁盘写次数取决于 SQLite 和文件系统。
