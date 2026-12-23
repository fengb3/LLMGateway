# LLMGateway

为本人多台设备提供独立网关 Key、HTTP 管理 API 和分设备统计，基于 .NET 10，无 GUI。订阅转发固定发往 ChatGPT Codex 上游，不会回退到付费 provider。禁止共用账号、代登录或替他人转发。

从 0.2.0-rc.1 源码构建时，可选[个人主机登录模式](docs/server-login.md)。本人在自己控制的主机登录 Codex，各设备使用各自的 Bearer Key 调用 `GET /v1/models` 与 `POST /v1/responses`，本地 Codex 仍操作本地文件。默认保持原有双头认证。两种方式互斥。

**启用前先核对** [官方支持地区](https://help.openai.com/en/articles/7947663-chatgpt-supported-countries)、套餐和工作区资格，以及[本人登录穿过网关的要求](https://learn.chatgpt.com/docs/enterprise/connect-to-a-gateway#sign-in-with-chatgpt-through-a-gateway)。CI 使用模拟身份做协议验证，实际可用模型和额度取决于本人登录的账号。地区不支持或资格未明确时保持关闭。

## 拉取并启动

Linux amd64，使用普通 Docker 用户映射。以下以正式版 0.1.1 为例。该版本修复了部分订阅事件流中模型名称和 Token 用量漏记的问题。仅绑定本机，管理密钥通过只读文件挂载。已有部署请先看[备份与升级](docs/deploy.md#数据与升级)。

```sh
image=ghcr.io/fengb3/llmgateway:0.1.1
docker pull "$image"
export GATEWAY_ADMIN_FILE=/etc/llmgateway/admin.key
sudo install -d -m 0700 /etc/llmgateway
sudo sh -ec 'set -C; umask 077; openssl rand -hex 32 > "$1"; chown 1654:1654 "$1"; chmod 0400 "$1"' sh "$GATEWAY_ADMIN_FILE"
docker run -d --name llmgateway -p 127.0.0.1:8080:8080 -v gateway-data:/data \
  --read-only --cap-drop ALL --security-opt no-new-privileges --tmpfs /tmp:rw,noexec,nosuid,size=32m \
  --mount type=bind,src="$GATEWAY_ADMIN_FILE",dst=/run/secrets/admin,readonly \
  -e Gateway__AdminKeyFile=/run/secrets/admin "$image"
curl --noproxy '*' -fsS --retry 10 --retry-connrefused --retry-delay 1 http://127.0.0.1:8080/health
```

管理文件只创建一次，容器 UID 1654 必须可读。管理端口不要直接暴露到公网。Compose、Rootless Podman、systemd 和 HTTPS 入口见[部署指南](docs/deploy.md)。

## 为每台设备发放和撤销 Key

在网关宿主机的私有终端中操作。下方函数从文件读取管理密钥，通过标准输入给 curl，不把密钥写入命令参数。创建响应中的 `key` **仅显示一次**，立即保存到对应设备的密钥库。请关闭终端录制和命令跟踪。

```sh
admin() {
  endpoint=$1
  shift
  sudo awk '{print "Authorization: Bearer " $0}' "$GATEWAY_ADMIN_FILE" |
    curl -fsS --noproxy '*' -H @- "http://127.0.0.1:8080/admin/$endpoint" "$@"
}
admin apikeys -H 'Content-Type: application/json' -d '{"name":"laptop"}'
admin apikeys
admin usage
admin usage/reported
```

用返回的实际 ID 替换下方数字。先停用，确认后再永久撤销。已放行的流可继续，新请求立即受限。

```sh
admin apikeys/7 -X PUT -H 'Content-Type: application/json' -d '{"isActive":false}'
admin apikeys/7 -X DELETE
```

- **管理** 通过回环或受保护的隧道访问 `/admin/*`，仍需管理 Key。可另设 `Gateway__AdminApiKeys__0__Key` 和 `Gateway__AdminApiKeys__0__ReadOnly=true` 供只读查询。管理文件缺失或不可读时拒绝全部管理请求。[设备与权限](docs/access.md)
- **推理** 仅向本人信任的 HTTPS 网关发送凭据。基址为 `https://gateway.example/codex`，设备 Key 通过 `X-Gateway-Key` 发送，客户端本人登录使用 `Authorization`。网关在转发期间可见凭证和正文。不要上传登录文件，不要把管理 Key 配到客户端。[Codex CLI 配置](docs/codex-gateway.md)
- **统计** `GET /admin/usage` 展示按设备、模型和日期聚合的转发用量。可选的 `POST /device/usage` 只用设备 Key，自报汇总单独查询 `GET /admin/usage/reported`。两者不能用于推算订阅剩余额度。[统计口径与限制](docs/usage.md)
- **兼容模式** 默认 `Gateway__SubscriptionOnly=true` 拒绝付费 provider 管理及路由。个人主机登录模式仅额外开放上述两个 `/v1` 路径。关闭 SubscriptionOnly 后才可使用原 OpenAI、Anthropic 兼容路由，可能产生费用，此时禁止启用个人主机登录。

## 客户端和验证

**启动 Codex 前**，让可信启动器核对实际生效的目标地址与本人预先确认的 HTTPS 域名、端口和 `/codex` 路径完全一致，并确认 `CODEX_GATEWAY_KEY` 非空且不含空白。任一检查失败就停止启动。**设备头缺失时，CLI 仍可能把本人令牌和账户头发到配置的地址**，网关返回 401 不能防止凭据发错目的地。

| 入口 | 用途 |
| --- | --- |
| [Codex 配置](docs/codex-gateway.md) · [CLI 离线协议验证](docs/client-verification.md) | 双头认证、流式响应、缺失凭证和 401 排查 |
| [ManInBlack 本地示例](docs/maninblack.md) | 独立的 IChatClient 示例。真实接入须另获应用授权，客户端直连官方接口，可选向网关自报统计，不能复用 Codex 登录 |
| [性能方法与实测数据](docs/performance.md) | Windows 与 4 核 4 GiB Linux 容器对照，含原始 CSV 和独立压测 Dockerfile |

安装 .NET 10 SDK 后运行 `dotnet restore && dotnet test -c Release --no-restore`。容器冒烟用 `docker build -t gateway:local . && python3 deploy/smoke.py gateway:local`。只读 CI 运行 ManInBlack 离线与回环用例，压测工具只构建。发布规则和匿名拉取检查见[交付说明](docs/deploy.md#验证和发布)。
