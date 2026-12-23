# LLMGateway

个人设备使用的 .NET 10 网关，提供 HTTP 管理 API，无 GUI。每台设备有独立的网关 Key，Codex CLI 仍使用本人 ChatGPT 登录。订阅请求只发往固定的 ChatGPT Codex 上游，失败时不会自动切换到付费 API。请遵守套餐和工作区授权，禁止共用账号、代登录或为其他用户转发。

## 快速启动

Linux amd64 安装 Docker 后，在仓库根目录执行以下命令。示例使用源码本地构建，创建新的管理文件和持久卷。已有部署请先看[备份与升级](docs/deploy.md#数据与升级)。

```sh
docker build -t gateway:local .
export GATEWAY_IMAGE=gateway:local
export GATEWAY_ADMIN_FILE=/etc/llmgateway/admin.key
sudo install -d -m 0700 /etc/llmgateway
sudo sh -ec 'set -C; umask 077; openssl rand -hex 32 > "$1"; chown 1654:1654 "$1"; chmod 0400 "$1"' sh "$GATEWAY_ADMIN_FILE"
docker compose up -d --wait
curl -fsS http://127.0.0.1:8080/health
```

使用已发布镜像时，跳过构建并把 `GATEWAY_IMAGE` 改为 `ghcr.io/fengb3/llmgateway:0.1.0` 或实际发布的版本或摘要。默认只绑定回环地址。管理文件必须能由容器 UID 1654 读取。其他用户映射、Rootless Podman、systemd 和 HTTPS 入口见[部署指南](docs/deploy.md)。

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
- **兼容模式** 默认 `Gateway__SubscriptionOnly=true` 拒绝 `/v1` 和 provider 管理。显式设为 false 并配置可信 HTTPS 地址才可使用原 OpenAI、Anthropic 兼容路由，可能产生费用。Codex 转发始终独立。

## 开发验证

安装 .NET 10 SDK，执行 `dotnet restore && dotnet test -c Release --no-restore`。使用假凭据和本地替身测试，不需要真实登录。容器冒烟执行 `python3 deploy/smoke.py gateway:local`。发布标签规则和匿名拉取检查见[交付说明](docs/deploy.md#验证和发布)。
