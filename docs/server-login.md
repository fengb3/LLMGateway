# 个人主机登录与 Responses 接口

此选项只面向同一人自有、受信任的设备。主机上的官方 Codex 登录一次，设备各持一个可吊销的网关 Key。模型请求在网关汇合，工作目录、命令和工具仍在调用端。不要作为托管服务、商业接口、共享账号或额度分发服务。请先确认工作区、所在地和订阅使用规则允许。此实现依赖 Codex 的登录缓存格式和上游协议，兼容性可能随版本改变。它不是 OpenAI Platform API 授权或官方支持的通用订阅接口。

## 客户端

在独立进程里使用下列配置，环境变量 CODEX_GATEWAY_KEY 由当前设备的安全存储注入。不要将设备 Key 或 ChatGPT 登录信息放进 URL、配置、日志或聊天。禁止把客户端的 ChatGPT 令牌传给这个模式。

```toml
model = "gpt-6.2-sol"
model_provider = "personal-gateway"

[model_providers.personal-gateway]
name = "Personal gateway"
base_url = "https://gateway.example/v1"
wire_api = "responses"
requires_openai_auth = false
env_key = "CODEX_GATEWAY_KEY"
supports_websockets = false

[features]
enable_request_compression = false

[shell_environment_policy]
exclude = ["CODEX_GATEWAY_KEY"]
```

模型用已授权账号实际返回的 ID。设备 Key 只放在一个 Bearer 头或一个 X-Gateway-Key 中。下例通过标准输入传递头部，终端不要开调试回显。

```sh
base=https://gateway.example/v1
printf 'Authorization: Bearer %s\n' "$CODEX_GATEWAY_KEY" | curl -q -fsS -H @- "$base/models"
printf 'Authorization: Bearer %s\n' "$CODEX_GATEWAY_KEY" | curl -q -fsS -H @- -H 'Content-Type: application/json' "$base/responses" \
  -d '{"model":"gpt-6.2-sol","input":"Reply OK."}'
```

- GET /v1/models 返回可见模型的 data 列表。GET /codex/models 保留原始目录，允许 client_version 查询。
- POST /v1/responses 支持字符串或数组 input。默认从上游 SSE 终态重组一份 JSON。stream=true 时透传事件流。未指定时补充 instructions，上游固定 stream=true、store=false，拒绝 store=true。不会保存对话历史供 previous_response_id 使用。只覆盖上游接受的 Responses 参数，不含 Chat Completions、WebSocket 或 /compact。
- 兼容转换的请求和非流式上游事件总量各限 8 MiB。大图优先用原生 POST /codex/responses，200 MiB 上限，未压缩 JSON，全程流式。/v1/responses 的已知长度大包若显式接受 text/event-stream，同样直接透传，需提供完整的原生 Codex 请求（包括 instructions、数组 input、stream=true、store=false）。上游可另有限制。
- 401 表示本机设备身份无效，503 server_login_unavailable 表示服务器需要检查登录或本机套接字。401 上游失效时仅通知主机刷新，绝不自动重放本次请求。429 可能是设备并发或上游额度限制。其他上游错误不回显原始正文。

## Linux 主机

在运行 rootless Podman 的专用用户下操作，使用 Python 3.11+、systemd 用户服务及本机的官方 Codex。先按[官方远程登录指南](https://learn.chatgpt.com/docs/auth#login-on-headless-devices)登录此用户的 Codex，并确认 `~/.local/bin/codex login status` 是 ChatGPT 登录。不要上传其他设备的登录文件。以下使用官方 CLI 默认文件存储及镜像 UID 1654，依赖 Linux SO_PEERCRED 和标准 rootless UID 映射。更改用户命名空间或镜像 UID 时重新核实映射。

```sh
umask 077
mkdir -p ~/.local/lib/llmgateway ~/.config/llmgateway ~/.config/systemd/user
install -m 700 deploy/codex_session.py ~/.local/lib/llmgateway/
install -m 644 deploy/health.sh ~/.local/lib/llmgateway/
install -m 600 deploy/llmgateway-session.service ~/.config/systemd/user/
peer=$(podman unshare cat /proc/self/uid_map | awk '$1<=1654 && $1+$3>1654 {print $2+1654-$1}')
test "$peer" -gt 0 && printf 'GATEWAY_UID=%s\n' "$peer" > ~/.config/llmgateway/session.env
systemctl --user daemon-reload
systemctl --user enable --now llmgateway-session.service
```

在已有[部署参数](deploy.md)上追加以下参数，保留管理 secret、持久卷、只读根文件系统、回环端口和非 root 用户。

```sh
-e Gateway__SubscriptionOnly=true \
-e Gateway__CodexSessionSocket=/run/llmgateway-session/session.sock \
-v "$XDG_RUNTIME_DIR/llmgateway-session:/run/llmgateway-session:ro" \
-v "$HOME/.local/lib/llmgateway/health.sh:/run/health.sh:ro" \
--health-cmd='/bin/bash /run/health.sh'
```

Quadlet 对应的 Unit 需将 llmgateway-session.service 加入 Wants 和 After。Nginx HTTPS 站点加入 [session-nginx.conf](../deploy/session-nginx.conf) 的两个精确路径，include 路径指向已安装的 [gateway-proxy.conf](../deploy/gateway-proxy.conf)。关闭网关访问日志、请求和响应缓冲，限制未认证流量，禁止公网访问管理端口。换版前停写并备份完整数据卷、Quadlet 和 Nginx 配置。恢复原配置和镜像即可切回双头模式。

## 信任边界与检查

- 主机辅助进程在权限 0700 的运行时目录内创建 Unix 套接字，并校验对端 UID。不要将套接字或映射至同一 UID 的其他容器交给不可信用户。仅网关进程在内存中得到当次访问令牌及账户标识并发往固定的第一方 HTTPS 地址。容器不挂载 Codex 目录，不接收刷新令牌。主机及网关管理员处于信任边界内。
- 仅从当前用户权限 0600 的标准登录缓存读取。每次查文件元数据，替换或注销会在下次请求生效。过期前 15 分钟内有请求或收到相同会话的上游 401 时，助手通过本地 CLI 的 [account/read](https://learn.chatgpt.com/docs/app-server#auth-endpoints) 刷新，单进程两分钟内最多一次，未开 app-server 网络监听。无有效登录时停止转发，需要时在主机重新登录。
- 用独立空的 CODEX_HOME 和设备 Key 做实测，确认登录状态始终为未登录。验证无 Key、重复凭据、伪造账户、已撤销设备都拒绝，工具读取发生在客户端。使用 GET /admin/usage?groupBy=device,model 对账。离线检查用 `dotnet test -c Release` 和 `python3 -B deploy/test_codex_session.py`。
