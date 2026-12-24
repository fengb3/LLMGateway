# ManInBlack 本人订阅接入示例

[客户端类库](../integrations/ManInBlack/Client/) 提供 .NET 10 的 `Microsoft.Extensions.AI.IChatClient` 实现，依赖 Microsoft.Extensions.AI.Abstractions 10.5.2。[控制台测试](../integrations/ManInBlack/) 默认离线，使用进程内替身和临时合成凭据。它不读取宿主配置、启动登录、保存凭据或发出外部请求。

## 离线验收

需要 Git、.NET 10 SDK 和 PowerShell 7.4+。只运行可信提交，不传入真实凭据。仓库根目录下的 Linux Docker 干净检出可直接执行 `bash deploy/check-integrations.sh`，与 CI 一致。预备容器从官方 NuGet 源匿名还原并保留漏洞审计，编译压测工具但不运行。测试容器关闭外网，检出目录和包缓存只读，构建、临时库及合成身份均位于临时目录。

也可在本机分两步运行。先联网预还原示例和网关依赖，使用临时构建目录，保留同一用户的包缓存。第二步可以断网，只需要系统回环接口。

```powershell
$config = 'integrations/ManInBlack/NuGet.Config'
$temp = [IO.Directory]::CreateTempSubdirectory('mib-restore-')
try {
    dotnet restore integrations/ManInBlack --configfile $config --artifacts-path $temp.FullName
    if ($LASTEXITCODE) { throw 'Sample restore failed' }
    dotnet restore src/LLMGateway --configfile $config --artifacts-path $temp.FullName
    if ($LASTEXITCODE) { throw 'Gateway restore failed' }
} finally {
    $temp.Delete($true)
}
```

```powershell
pwsh -NoProfile -File integrations/ManInBlack/Loopback.ps1 -Revision HEAD
```

脚本从指定提交提取网关和示例的源码及项目文件，在临时目录使用无远程源的 Offline.Config，缺包即失败。成功输出两条 PASS，断言失败返回非零。先测试 PKCE、回调拒绝、模型和权限、文本流与聚合、图片占位字节封装、底层工具续轮、取消和提前停止枚举、异常流、限额暂停、统计重试及满队列退出。

脚本编译并运行真实网关，只绑定 127.0.0.1 随机端口，临时库、合成管理身份和两个新设备隔离于真实环境。推理始终由本地替身处理。仅测试 handler 将计量请求改投回环，不修改生产 HTTPS 或证书验证。验证无设备 Key 被拒、请求头隔离、首次接收后模拟丢失响应并重试、另一设备复用 UUID、自报两行各一次及转发统计与待写队列均为空。结束后停止子进程并删除独立目录。

## 启用条件

2026-12-23 核对了 [开放源码及本地应用接入文档](https://developers.openai.com/siwc/token-sharing-open-source)、[SIWC 条款](https://openai.com/policies/sign-in-with-chatgpt-terms/) 和 [支持地区](https://help.openai.com/en/articles/7947663-chatgpt-supported-countries)。上线前重新核对。

- 仅考虑本人控制的本地 ManInBlack 应用，真实名称注册，免费提供这项能力。公开示例本身不能证明宿主获准。付费或远程托管应用应按官方入口申请并确认适用接入方式。不得把这份实现挂在共享服务、群聊、通用 Agent API、兼容代理或其他工具后面。禁止出借额度、轮换账号、拆分用量、共享会话、冒用 Codex 或读取其他程序凭据。
- 先核实使用地区和服务区域。核对时中国大陆未列在官方支持清单中。如在不支持地区，或资格、工作区策略、本人身份、应用许可任一未确认，保持关闭。登录成功不能证明计划可用。不得通过换区或代理规避限制。
- 在收集数据前提供隐私说明，明确哪些文字、图片、工具结果会送到 OpenAI，单独说明可选的设备统计。按 [官方界面指南](https://developers.openai.com/siwc/ui-ux-guidelines) 提供授权、首次启用提示、用量管理、停止及撤销操作。仅接受已认证本人的前台动作。本示例禁用后台任务和他人触发。订阅可能消耗计划额度或已有 credits，启用前检查账户用量和消费控制。客户端没有 API Key 备用路径。

## 本地宿主需要实现的部分

1. 在本人专用的本地 provider 分支实现 `IOwnerSession`。由可信 UI 将每次动作与当前已验证的用户、工作区、注册和请求内容绑定，检查取消及撤销状态。不能信任来自请求体的 caller、布尔标志或模型自报的授权。拒绝非本人、后台或过期动作。MockOwner 只供测试，禁止用于实际应用。
2. 参照 [注册与登录](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)。每台设备首次使用前生成并持久化独立 UUIDv4，作为稳定的 `urn:uuid:` 主机标识。先监听 127.0.0.1 随机端口，再用系统浏览器打开 `SignIn.BrowserUri()`。首次动态注册使用 ManInBlack 名称，后续复用该本人和工作区的 issued client ID。宿主限制回调时效、Host、路径 /auth/callback、方法和查询参数唯一性。解码一次交给 `Exchange`，校验 state、拒绝错误及注册错配。用禁止重定向、无 Cookie 的专用客户端发送返回的表单。不要记录 URL、表单、头部或响应体。
3. 宿主使用维护中的 OIDC 库和 OpenAI 官方发现文档、JWKS 验证 ID token 签名、issuer、audience（issued client ID）、有效期和本次 nonce。核对已验证 sub 与选中账户的绑定，用 issued client ID 区分工作区。以 token 响应的实际授权 scope 为准，缺少 `chatgpt.tokens.use.direct` 时停在身份登录。用同一 access token 请求 [GET /v1/models](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)，保留 visibility=list 的 slug 并按原顺序展示 display_name。只把用户所选目录和短期访问授权交给 Grant。不要传 ID token 或刷新凭据给推理层。
4. 按 [会话管理](https://developers.openai.com/siwc/token-sharing-open-source/profiles-and-sessions) 将凭据仅保存在本人本机系统安全存储，按注册和已验证身份隔离。单独保护设备 Key。串行刷新并原子替换轮换的凭据、到期时间和 scope。退出立即停止使用，按发现文档撤销刷新凭据并清理本地记录。临时网络错误保留凭据，确认撤销后重新登录。禁止向统计服务、远端配置、追踪或日志发送授权材料。
5. 每个本人注册共用一个长生命周期 PlanChatClient。按账户集中保留暂停状态，跨进程重启也须复核再启用。示例只在实例内串行和暂停。宿主负责取消进行中的请求、设置覆盖读取流的截止时间、限制图片和响应大小，并关闭敏感 HTTP 日志。测试注入的 handler 仅供模拟，实际调用使用默认隔离传输。

## 在本地宿主调用

宿主引用 `Client/ManInBlack.Plan.csproj`，在本人专用的 provider 中注入已验证的会话。每次 `AuthorizeAsync` 都需对照 Turn 的 Model、Text、Image 和当前用户动作，确认本人授权后返回 Grant，拒绝时抛出 UnauthorizedAccessException。示意工厂如下。

```csharp
using ManInBlack.Sample;
using Microsoft.Extensions.AI;

static IChatClient CreateLocalClient(IOwnerSession session, string selectedModel, DeviceMeter? meter = null)
    => new PlanChatClient(session, selectedModel, meter);
```

支持单条 User 消息，内容为非空 TextContent，可随后附一张内嵌 image/png DataContent。ChatOptions 只允许默认值和与构造参数相同的 ModelId。多轮、系统消息、外部图片、通用工具、后台、采样和原始请求定制等在授权前抛出 NotSupportedException。请勿接入通用聊天代理或自动重试链。取消或提前退出枚举会停止生产者。先结束所有请求再释放客户端，宿主单独负责释放可选计量器。

## 请求和返回值

底层 PlanClient 直连 `POST https://api.openai.com/v1/responses`，使用 Bearer、store=false、stream=true。按 [预览限制](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations) 传数组 input 和完整必要历史。仅选支持对应能力的模型。图片为本人选定的 PNG 数据。底层离线测试另演示工具调用，未在 IChatClient 开放。工具采用 [namespace 函数](https://developers.openai.com/api/docs/guides/function-calling)，只示范无参数 UTC 时钟。完成后检查最终 output，由本人确认，再用 WithClockResult 构造下一次独立请求。禁止直接执行模型输出。多工具、复杂历史与推理项的续传须另作适配和验证。

GetStreamingResponseAsync 逐条返回 ChatResponseUpdate，仅在 response.completed 后发送一次 UsageContent。GetResponseAsync 聚合文本与 UsageDetails，缓存和推理分别属于输入和输出，未知保留 null。失败时不要提交部分文本为成功结果。取消向上传播 OperationCanceledException，适配器对非取消的异常终态抛出 InvalidOperationException。计量中显式未完成、无终态结束或提前 [DONE] 为 incomplete，传输错误、坏 JSON 和失败事件为 failed。

按 [官方错误指南](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery) 处理 HTTP 和流内错误。示例保守暂停 401、403、429 以及流内用量耗尽、不可核实或授权失效等情况，无自动推理重试。用量受限时引导本人检查 ChatGPT 设置中的 Usage，不推测恢复时间。临时不可用时保留凭据，稍后复核。宿主上线前需补充分级提示和本地脱敏诊断，示例仅返回状态和暂停标记。

## 多设备统计

每台设备独立授权，独立领取和吊销设备 Key。主机 ID、OAuth 注册及设备 Key 各有用途。多个设备共享本人实际计划限制。默认不传 DeviceMeter。本人选择启用后，只配置可信 HTTPS 网关的固定 `POST /device/usage`，无查询参数、重定向或 Cookie。唯一认证头是 X-Gateway-Key，禁止 Authorization、x-api-key 和客户端设备 ID。使用 UTF-8 application/json，最多 4096 字节。

|字段|约束|
|---|---|
|eventId|每次推理独立 UUIDv4，D 格式。统计重试复用相同字节|
|model|所选公开 slug，最长 48，匹配 DeviceMeter.PublicModel 服务端同款白名单，否则跳过统计|
|status|completed、failed、cancelled 或 incomplete|
|durationMs|本地单调时钟测量，范围 0 至 2147483647|
|inputTokens、outputTokens、cachedInputTokens、reasoningTokens|四字段全部发送，非负 Int32 或 null。子集不得超过总数|

推理结束后只排队一次。授权被拒、模型目录查询和登录不计入。工具续轮产生新的推理事件。禁止传原始对话、图片、工具名、账户、错误、上游请求 ID 或时间戳。独立内存队列容量 64，网络错误、超时、429 或 503 等待 200 ms 后最多重试一次。202 只代表接收入队，其他响应停止。关闭时调用 DisposeAsync，所有排队项共用两秒排空期限。到期取消发送和退避，未获确认的条目计入 Dropped，不能据此推断服务端一定没收到。崩溃或队列满可能丢统计。

参照服务端 [访问契约](access.md)。设备由服务端认证确定，按设备和 eventId 在保留窗口内去重，按服务端接收 UTC 日期汇总。管理端 GET /admin/usage/reported 的 reported 数据仅供参考，不计费、不授权。原生 Codex 转发由 /admin/usage 单独计量，绝不再调用 DeviceMeter。禁止把两路按时间或模型猜测合并。

示例独立于主解决方案，由 CI 单独验证，未接入实际宿主。真实资格、浏览器与本机密钥库、模型目录、图片和工具兼容性、用量限制、实际多设备和部署环境仍待验证。
