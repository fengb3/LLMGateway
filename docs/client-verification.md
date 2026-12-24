# Codex CLI 离线 HTTP 验收

2026-12-23，使用与公开基线 [`5f21569`](https://github.com/fengb3/LLMGateway/commit/5f215695e88531c4db80374844dd0b51ac869bb4) 等价的网关业务代码，[官方 CLI 0.180.0](https://github.com/openai/codex/releases/tag/rust-v0.180.0) 使用[文档配置](codex-gateway.md)完成了一轮模拟推理，输出 `OFFLINE_OK` 并以 0 退出。仅将示例地址换为容器内的 `http://127.0.0.1:8181/codex`。未指定模型，也未启用 WebSocket。

## 观察结果

| 条件 | 实测 |
| --- | --- |
| 新目录、有合成身份和设备记录 | 两次 GET `/codex/models?client_version=0.180.0` 均为 200，随后 POST `/codex/responses` 为 200。模型查询次数不能当作推理次数。 |
| 请求和转发 | GET、POST 同时携带设备头、Bearer 和 ChatGPT-Account-ID。转发层交给模拟处理器的 URI 为固定源下的同名路径，查询串保留，两项第一方头值一致，设备头已移除。 |
| POST | JSON 的 `stream=true`，Accept 为 `text/event-stream`，有 session-id、thread-id、x-client-request-id，无 Content-Encoding。移除压缩开关后同样未压缩且成功。建议保留显式关闭，避免其他版本或 provider 设置触发 415。 |
| 正常结束 | 依次发送 response.created、response.output_item.done、response.completed，使用空行分隔 data 记录，无需额外的 `[DONE]`。 |
| 缺少完成事件 | 将 provider 的 stream_max_retries 设为 0，第二条事件后结束 HTTP。即使已显示文本且 HTTP 200，CLI 仍报 `stream closed before response.completed` 并以 1 退出。 |
| 未注入 CODEX_GATEWAY_KEY | env_http_headers 直接省略设备头，仍向配置地址发送 Bearer 和账户头。GET 和 POST 均遭本地 401，未进入模拟上游。CLI 多次重试，最后因断网无法访问第一方 OAuth 刷新地址而退出 1，最终错误可能掩盖设备认证失败。 |
| 仅有设备头 | requires_openai_auth 为 true 仍出现无 Authorization 的 POST，遭本地 401 并重试，最终退出 1。 |

启动器应在启动前检查网关地址及非空设备密钥。缺少设备密钥时，CLI 仍可能向该地址发送第一方凭证。排查 401 时同时检查设备密钥和登录状态，避免把重试当作新的模型调用。

实测 CLI 另带 `x-codex-exclude-stream-fields`、`x-codex-exclude` 和 `x-openai-internal-codex-responses-lite`。当前转发白名单会过滤这三项。模拟上游无法判断它们对真实响应的影响，暂无证据要求放宽白名单。

## 复验条件

1. 从 [npm Linux x64 包元数据](https://registry.npmjs.org/@openai%2fcodex/0.180.0-linux-x64) 取官方发行包，按 dist.integrity 校验 SHA-512。此次 npm latest 为 0.180.0。只在 Linux Docker `--network none --cap-drop ALL --security-opt no-new-privileges` 内执行，检查唯一网卡为 lo，使用 env -i 和每例独立的新 HOME、CODEX_HOME。只读挂载公开二进制和专用测试材料，禁止挂载宿主配置、登录目录和 Docker socket。
2. 用 .NET 10 临时 Web 工程原样编入 ApiKeyMiddleware、GatewayOptions、CodexEndpoints、CodexRelay 及依赖类型。IApiKeyRepository 仅匹配虚构设备密钥的 SHA-256，返回有效的正整数设备 ID。Kestrel 只监听回环，按认证中间件、Codex 路由的顺序处理。为 CodexRelay 注入内存 HttpMessageHandler，核对出站请求并直接返回模拟结果，不建立出站连接。
3. 仅在断网容器内，按同版[合成身份夹具](https://github.com/openai/codex/blob/rust-v0.180.0/codex-rs/app-server/tests/common/auth_fixtures.rs)和[网关测试](https://github.com/openai/codex/blob/rust-v0.180.0/codex-rs/core/tests/suite/gateway_auth.rs)构造测试数据。GET 返回[内置目录](https://github.com/openai/codex/blob/rust-v0.180.0/codex-rs/models-manager/models.json)，POST 返回[测试事件](https://github.com/openai/codex/blob/rust-v0.180.0/codex-rs/core/tests/common/responses.rs)组成的 text/event-stream。运行 `codex exec --skip-git-repo-check --ephemeral 'offline test'`。断网时可出现 codex_apps 启动警告，20 秒限时曾误中断，基线改为 110 秒。对照组另加 `--disable apps`。

目录与内置数据相同，未证明远端模型覆盖优先级。模拟 SSE 一次返回，未测分片延迟。未覆盖真实登录、订阅权限、令牌刷新、外网、TLS、反向代理、工具调用、数据库或统计落库。未提交临时工程或身份文件。
