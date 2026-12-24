# 个人设备与远程管理

以下双头约定适用于默认模式。[个人主机登录模式](server-login.md)下，`/codex/*`、`GET /v1/models` 和 `POST /v1/responses` 仅接受一个设备凭据，拒绝额外的用户身份或账户头。管理与自报规则不变。

网关仅供本人设备使用。每台设备单独发放 Key，客户端保留本人 ChatGPT 登录。不要上传登录文件、共用订阅、在 URL 中放凭据或记录请求体、响应体及鉴权头。

| 路径 | 认证与默认行为 |
| --- | --- |
| GET `/health` | 唯一匿名入口 |
| POST `/device/usage` | 仅一个 `X-Gateway-Key` 设备头，禁止客户端登录令牌 |
| GET `/admin/usage/reported` | 管理 Key，允许只读身份，只返回设备自报汇总 |
| `/codex/*` | `X-Gateway-Key` 放设备 Key，同时用 `Authorization: Bearer <本人登录令牌>`。仅转发层实际映射的固定方法与路径可用 |
| `/admin/apikeys`、GET `/admin/usage` | 管理 Key，使用 Bearer 或 `x-api-key`，二选一 |
| `/admin/providers` | 默认 403，兼容模式使用管理 Key |
| `/v1/*` | 默认 403，兼容模式使用设备 Key，Bearer 或 `x-api-key` 二选一 |

使用 HTTPS。反向代理只发布明确的推理路径和按需开放的 POST `/device/usage`，对管理路径另设访问控制，例如私有管理网络或双向 TLS。代理应删除客户端伪造的转发头、拒绝重复鉴权头并限制未认证流量。应用不根据来源头授权。不要把健康检查前缀或任意其他路径映射为匿名服务。

## 管理身份

- 挂载只读文件，设置 `Gateway__AdminKeyFile=/run/secrets/gateway_admin_key`。文件为单个写管理 Key，最多 4096 字节，允许一个结尾换行。配置文件不可读或格式错误时整个管理面拒绝访问。
- 仍支持 `Gateway__AdminApiKeys__0__Key`。设置同索引的 `ReadOnly=true` 仅允许 GET，`IsActive=false` 禁用。原配置默认可写、启用。可用独立只读 Key 配合文件中的写 Key。重复配置同一值将拒绝该身份。没有有效 Key 时管理请求无法通过。
- 使用独立的高熵随机值，建议至少 32 个随机字节再编码为十六进制。为兼容旧配置，应用不检查熵。不得使用设备前缀 `sk-gw-`、空白、逗号或非 ASCII 字符。配置和文件在启动时读取，修改后重启进程。

## 发放、停用和吊销

1. 写管理身份 POST `/admin/apikeys`，请求体如 `{"name":"个人笔记本"}`，可加将来的 ISO 8601 时间字段 `expiresAt`。建议使用带 Z 的 UTC 时间，无时区按 UTC 处理。
2. 201 响应中的 `key` 仅展示一次，直接保存到该设备的安全存储。管理响应设置 `Cache-Control: no-store`。数据库沿用原表，仅持有设备 Key 的 SHA-256 摘要、显示前缀及设备元数据。
3. GET `/admin/apikeys` 或 `/admin/apikeys/{id}` 可查状态。PUT 同一 ID，提交 `{"isActive":false}` 停用，改为 true 可恢复，也可更新名称和到期时间。省略或传 null 保留原到期时间。
4. DELETE `/admin/apikeys/{id}` 永久吊销。轮换时先为同一设备另发新 Key，更新客户端后删除旧 ID。新 Key 有独立 ID，历史计量按 ID 区分。疑似泄漏时先停用旧 Key。

每个请求按摘要单次无跟踪查询，禁用、删除、过期影响后续认证，已放行的流仍可结束。每个进程每台设备默认最多 4 个并发请求，可用 `Gateway__MaxConcurrentRequestsPerDevice` 调整，非正数阻止全部设备请求。仅在途设备占用计数，最多 1024 个设备，超过上限返回 429。多副本间不共享并发计数。

## 显式兼容模式

`Gateway__SubscriptionOnly` 默认 true。仅在明确需要独立付费 API 时设置 false，旧路由可能产生费用。Codex 请求不回退到这些 provider。订阅模式跳过 provider 初始化数据写入。

部署者通过 `Gateway__AllowedProviderBaseUrls__0` 等索引或原 `Gateway__Providers__0__BaseUrl` 列出可信 HTTPS 基地址。按完整字符串精确匹配，包括路径和尾斜杠。仅允许非本机 DNS 主机名，不允许用户信息、查询串和片段。仅信任受控域名及 DNS，并在网络侧限制出站。旧库未获允许的地址不能路由，管理查询隐藏该地址。变更目标需新建 provider，不能将旧凭据改发到另一地址。禁止自动重定向和共享 Cookie，非成功上游响应统一返回脱敏错误。

兼容 provider 的密钥沿用旧表的可读取存储，管理响应统一显示 `***`。保护 SQLite 文件及备份，避免把设备、管理或 ChatGPT 登录令牌作为 provider 凭据。

## 集成约定

在计量及转发前注册 `ApiKeyMiddleware`。通过设备认证后，`HttpContext.Items["LLMGateway.ApiKeyId"]` 为正整数，设备头已移除。仅 Codex 路径保留本人登录的 Authorization。转发层仍须检查 ID 和允许的路径，单独验证上游登录，不得透传任意客户端头。管理查询也要经过该中间件。

## ManInBlack 设备自报

推理完全在本人已获准的客户端应用内完成。网关接收客户端提供的统计值，无法验证其真实性。自报数据与实际转发的 `/admin/usage` 分开，不参与计费、授权或上游调用。转发计量中间件排除 `/device/usage`，包括路径大小写变体。

### 请求

每次请求结束后向 `POST /device/usage` 发送一次 UTF-8 JSON。使用 `Content-Type: application/json` 和唯一的 `X-Gateway-Key` 设备头。不要带 Authorization、x-api-key、设备 ID、查询参数、客户端时间、对话、错误正文或任何其他凭据。设备 ID 仅取自认证中间件。请求体最多 4096 字节，不支持压缩。

```json
{
  "eventId": "cf2f35b2-6d10-4da4-8d23-68112b73b81c",
  "model": "gpt-5.4",
  "status": "completed",
  "durationMs": 321,
  "inputTokens": 11,
  "outputTokens": 7,
  "cachedInputTokens": 2,
  "reasoningTokens": null
}
```

八个字段都必须出现且区分大小写。缺失、重复、未知字段均拒绝。

- 每次请求生成新的随机 UUID v4，使用带连字符的 D 格式。同一请求重试必须沿用原 ID 和内容。
- `model` 只填公开模型短名。服务端按有限格式校验，不联网确认模型可用性。允许 `gpt-4o` 或 `gpt-4`、`gpt-5`、`gpt-6` 加可选的一位小版本号，可再接 `-codex` 和一个可选后缀（mini、nano、max、pro、spark、astra、sol，前加连字符）。另允许 o1、o3、o4 及其 -mini、-pro 形式和 codex-mini-latest。禁止自由文本、路径和内部部署名。
- `status` 仅允许 `completed`、`failed`、`cancelled`、`incomplete`。耗时和 token 数为 0 至 2147483647 的整数。四个 token 字段未知时传 null。缓存输入和推理分别是输入与输出的子集，已知时不得超过相应总数，不能再加到总数上。
- 202 仅表示进入内存队列，重复事件也可返回 202。400 表示数据不合规，401 表示认证失败，413 表示超过字节上限，415 表示媒体类型或编码不支持。429 表示设备并发超限，503 表示队列满、停止接收或存储暂时不可用。遇到网络错误、429 或 503 可有限退避重试，不要阻塞客户端推理。

### 查询与保留

只读管理身份 GET `/admin/usage/reported` 返回 `source="reported"`、`truncated` 和 `rows`。每行按服务器接收时间的 UTC 日期 `dateUtc`、`deviceId`、`model`、`status` 分组，含 `requests` 次数、`durationMs` 合计及四个同名 token 合计。各字段只累加已知值，全部未知时为 null。按日期倒序、设备 ID、模型和状态升序返回前 500 组，超过时 `truncated=true`。不返回原始事件 ID。

- SQLite 路径为主库完整文件名追加 `.reported.db`。查询与去重只覆盖滚动 7 天内、全库最近最多 100000 条记录。设备 ID 与事件 ID 共同去重，窗口内先写入的内容生效，重启保留。不同设备可复用相同事件 ID。窗口外或被容量淘汰后可能再次计入。过期行在后续写入时每批清理最多 128 条，空闲时可能仍在文件中。
- 每进程队列容量 1024，单个后台消费者，每批最多 128 条，低负载时通常等待约 250 毫秒合并写入。SQLite 出错后暂停接收并约每秒重试该批。正常停机会尝试排空。崩溃、停机超时或停机时存储持续失败可丢失队列及在写批次，最多 1152 条，无法保证固定的落盘时限。
- 本地假凭据测试覆盖四种状态、重复和未知字段、混用身份、4096/4097 字节、设备间隔离、队列满载、故障恢复、过期、停机刷写和重启去重。实际程序回环测试覆盖设备发放、上报、只读查询和跨进程重启去重，未执行真实推理。
