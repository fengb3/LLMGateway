# Codex CLI 个人订阅网关

这页介绍默认的客户端登录模式。若登录已放在本人自有主机上，请使用[个人主机登录模式](server-login.md)的单 Key 设置。不要混用两套配置。

同一个人每台设备单独创建一把网关 Key，逐台撤销。只在本人控制、信任的 HTTPS 网关上使用。网关在转发时能看到登录令牌和请求明文。不得共享账号、代登录或作为第三方代理。

按 [ChatGPT 登录穿过网关](https://learn.chatgpt.com/docs/enterprise/connect-to-a-gateway#sign-in-with-chatgpt-through-a-gateway) 和 [网关兼容性要求](https://learn.chatgpt.com/codex/enterprise/gateway-compatibility)，订阅推理只到 `https://chatgpt.com/backend-api/codex`。网关不保存会话，不替换模型，不接入 provider 路由或付费回退。工作区、套餐、模型权限和额度仍由第一方判定。网关只验证设备和凭证格式，无法证明两台设备属于同一个人。

## CLI 配置

启动前核对最终生效的 HTTPS 地址与本人信任的完整基址一致，设备密钥不能缺失、为空或包含空白。检查不通过时不要启动 CLI。[断网回环实测](client-verification.md)显示，设备头缺失时 CLI 仍可能向目标地址发送本人令牌及账户头。

将以下设置合并到当前用户的 `~/.codex/config.toml`，替换示例域名。使用当前 CLI 和工作区都支持的模型。让受信启动器从本机密钥库注入环境变量 `CODEX_GATEWAY_KEY`（仅值，无 Bearer 前缀），不要把密钥写入 TOML 或命令历史。

```toml
model_provider = "personal-gateway"

[features]
enable_request_compression = false

[model_providers.personal-gateway]
name = "Personal ChatGPT gateway"
base_url = "https://gateway.example.com/codex"
wire_api = "responses"
requires_openai_auth = true
supports_websockets = false
env_http_headers = { "X-Gateway-Key" = "CODEX_GATEWAY_KEY" }
```

沿用本人 ChatGPT 登录。移除该 provider 的 `env_key`、`experimental_bearer_token` 和 `auth` 表，不要手填 Authorization，也不要设置网关 OAuth。已有 `[features]` 时合并字段，避免重复定义。该开关影响同一配置下的其他 provider。工作区登录与刷新、工具、MCP、插件、语音可能独立联网。不要把此配置的地址改成兼容模式的 /v1。

示例按官方源码快照 `254fb6369c0e` 的 [配置 schema](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/core/config.schema.json) 验证。[压缩功能默认开启](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/features/src/lib.rs)，但 [HTTP 客户端](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/core/src/client.rs) 还检查认证类型和 [provider 名称是否为 OpenAI](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/model-provider-info/src/lib.rs)。示例显式禁用以避免 Zstd 请求被拒绝。回环测试模拟 [会话头](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/codex-api/src/requests/headers.rs) session-id、thread-id 和 [Responses 请求](https://github.com/openai/codex/blob/254fb6369c0ee81c68cdcf0c996116e7156410a4/codex-rs/codex-api/src/endpoint/responses.rs) 的 x-client-request-id、Accept。本机 CLI 版本或受管配置可能不同。

## 接口边界

- 认证中间件先验证 X-Gateway-Key、排除与上游凭证混用、移除设备头，写入 `HttpContext.Items["LLMGateway.ApiKeyId"]` 正整数，随后计量旁路观察响应。路由拒绝缺少有效 ID 或仍携带设备头的请求，丢弃 Cookie，仅将本人 Bearer Authorization、可选 ChatGPT-Account-ID 和白名单协议头发往固定上游。
- 连接超时 30 秒。上传、等待响应头和读取响应共用 5 分钟空闲计时器，每次成功传输或收到响应头后重新计时。持续传输无总时长限制。空闲超时时若尚未向客户端发头则返回 504，已发头则断流。外层代理的超时和客户端自身的超时独立生效。
- GET /codex/models 仅接受可选的 [client_version](https://github.com/openai/codex/blob/main/codex-rs/codex-api/src/endpoint/models.rs)（如 1.2.3）。POST /codex/responses 仅接受无查询参数的未压缩 JSON。支持 HTTP SSE，透传工具调用、上下文和结束事件的原始字节。未实现 WebSocket、其他路径、远程压缩上下文或自定义模型目录。
- 请求体上限 200 MiB（209715200 字节），100 MiB 原图编码约 133.34 MiB，另计 JSON 开销。已知超限直接 413，未知长度超限时中止上传并返回 413，此时上游可能已收到部分内容。第一方另有限制。代理须允许相同大小、关闭请求及响应缓冲和落盘、允许长连接，禁止记录查询串、头和正文，只公开这两个精确路径，管理入口另行保护。
- 本地认证失败 401，格式不支持 415。上游 HTTP 错误保留状态和 Retry-After，错误正文统一替换以免回显敏感内容。重定向拒绝为 502。成功的 SSE 包括流内失败事件均原样交付给调用者，不记录。中途断流不补成功事件。客户端取消会终止转发。

## 验收

运行 `dotnet test tests/LLMGateway.Tests --filter FullyQualifiedName~CodexRelayTests`。测试仅启动临时回环服务，替身认证只存在于测试程序集。覆盖身份隔离、目录查询、限流、跳转、流首包、完成与失败、断流、取消及大包。部署前需结合实际认证和反向代理检查无 Key、撤销 Key 均被拒绝，独立设备分开计量，订阅模式下 /v1 不可用，且日志无敏感信息。回环测试不使用真实登录或模型，无法验证线上额度、CLI 端到端、多轮工具行为或图片接受程度。
