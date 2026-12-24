# 个人网关部署

目标平台为 Linux amd64。每个设备单独创建网关 Key，仅供本人使用。网关仅提供 API。应用、Nginx 和持久目录应由本人控制。

## Docker 快速启动

正式版发布后，在空 Docker 配置下也应能拉取。只有 RC 时将 latest 换成具体版本，例如 1.0.0-rc.1。生产建议固定发布摘要。

```sh
image=ghcr.io/fengb3/llmgateway:latest
docker pull "$image"
docker run -d --name llmgateway -p 127.0.0.1:8080:8080 -v gateway-data:/data \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,size=32m "$image"
docker inspect -f '{{.State.Health.Status}}' llmgateway
curl -fsS http://127.0.0.1:8080/health
```

等待 healthy 后再请求。这个最小实例没有管理密钥，管理请求应返回 401。需要管理时在启动参数末尾的镜像名前加入以下两行，或直接采用 Compose。不要同时启动多套实例占用同一端口或写同一个库。

```sh
  --mount type=bind,src="$GATEWAY_ADMIN_FILE",dst=/run/secrets/gateway_admin_key,readonly \
  -e Gateway__AdminKeyFile=/run/secrets/gateway_admin_key \
```

[Compose 模板](../compose.yaml) 从宿主机绝对路径挂载只读文件。示例适用于未启用用户命名空间重映射的 Linux Docker，在仓库外创建一个全新密钥。已有文件请直接引用，切勿覆盖。

```sh
export GATEWAY_ADMIN_FILE=/etc/llmgateway/admin.key
sudo install -d -m 0700 /etc/llmgateway
sudo sh -ec 'set -C; umask 077; openssl rand -hex 32 > "$1"; chown 1654:1654 "$1"; chmod 0400 "$1"' sh "$GATEWAY_ADMIN_FILE"
docker compose up -d --wait
```

容器进程为 app（UID 1654）。若启用了用户映射，请按映射后的 UID 设置宿主文件权限。容器仅需读取密钥、写入 /data 和临时目录。轮换文件后重建容器。Compose 卷名带项目名前缀，切换运行方式前须核对实际卷名。可用 GATEWAY_IMAGE 指定完整的镜像引用。

## Rootless Podman

在配置好 subuid/subgid 的普通用户下运行。管理文件由该用户私有保管。使用 Podman secret 避免宿主文件 UID 映射问题。只创建一次，轮换时重新创建 secret 和容器。

```sh
podman pull "$image"
podman secret create gateway_admin_key "$GATEWAY_ADMIN_FILE"
podman run -d --name llmgateway -p 127.0.0.1:8080:8080 \
  --cap-drop ALL --security-opt no-new-privileges --read-only \
  --health-cmd='["bash","-ec","exec 3<>/dev/tcp/127.0.0.1/8080; printf \"GET /health HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n\" >&3; read -r proto status rest <&3; test \"$status\" = 200"]' \
  --secret gateway_admin_key,uid=1654,mode=0400 \
  -e Gateway__AdminKeyFile=/run/secrets/gateway_admin_key \
  -v gateway-data:/data "$image"
podman healthcheck run llmgateway
```

Podman 4.9.3 导入 Docker 归档时实测未保留镜像健康检查，因此显式指定同一探针。没有用户级 systemd 定时器时可以加 `--health-interval=0`，由外部监控定期执行上面的检查。优先使用新命名卷。已有绑定目录需要先备份，在专用空目录上用 `podman unshare chown 1654:1654` 设置所有权，启用 SELinux 时为专用目录加 `:Z`。参考 [Podman run](https://docs.podman.io/en/latest/markdown/podman-run.1.html)。

## 宿主 systemd 与 Nginx

也可直接使用 .NET 10 ASP.NET Core Runtime 和支持 LoadCredential、%d 的 systemd。执行 `dotnet publish src/LLMGateway -c Release -o artifacts/publish`，将干净的发布目录安装到 /opt/llmgateway，由 root 持有，服务只读。核对 dotnet 路径。创建仅 root 可读的 /etc/llmgateway/admin.key，将[服务单元](../deploy/llmgateway.service)放入 /etc/systemd/system。执行 `systemd-analyze verify /etc/systemd/system/llmgateway.service`，然后 `systemctl daemon-reload && systemctl enable --now llmgateway`。数据位于 /var/lib/llmgateway。

保留现有 80 端口、ACME 验证、HTTPS 监听与证书续期配置。把 [gateway-proxy.conf](../deploy/gateway-proxy.conf) 和 [gateway.conf](../deploy/gateway.conf) 放入 /etc/nginx/snippets/，仅在已有的网关专用 HTTPS server 中加入 `include /etc/nginx/snippets/gateway.conf;`。先检查是否有冲突的 location，尤其是兜底路径和其他正则。不可直接并入承载其他应用的公共 server。执行 `nginx -t && systemctl reload nginx`。

- 管理仅允许回环来源，应用仍需验证管理 Key。远程操作使用已认证的 SSH 隧道连接宿主回环端口。不可把公网代理转发到回环管理入口。不要信任客户端提供的来源头，禁用请求头、正文、查询串和调试日志，密钥不进 URL。
- 仅放行 GET /health、GET /codex/models、POST /codex/responses、POST /device/usage 和受限 /admin/。Nginx 对 GET 同时允许 HEAD，最终由应用检查方法。推理请求上限 200 MiB（含 JSON 和图片编码），设备自报 4 KiB，管理请求 64 KiB。上下行关闭代理缓冲和临时文件存储，禁用缓存、压缩和重试，读取空闲超时 15 分钟。不要用单值变量重写鉴权头，应保留原始多值供中间件拒绝重复凭据。参见 [Nginx 代理参数](https://nginx.org/en/docs/http/ngx_http_proxy_module.html)。
- 订阅模式默认开启。管理入口使用独立管理密钥，可通过 Gateway__AdminKeyFile 指定，兼容 Gateway__AdminApiKeys__0__Key，可为独立的查询 Key 额外配置 Gateway__AdminApiKeys__0__ReadOnly=true，禁止重复密钥。通过 /admin/apikeys 为各设备创建独立 Key，/admin/usage 查询用量。Codex 基址为 `https://gateway.example/codex`，X-Gateway-Key 是设备密钥，Authorization 始终来自本人客户端登录。切勿把 ChatGPT 凭证写入网关配置。订阅模式拒绝 /v1 与 provider 管理。显式 Gateway__SubscriptionOnly=false 会启用可能产生费用的兼容行为，模板仍不公开 /v1。

## 数据与升级

停止写入后备份完整数据目录，包括 SQLite WAL、SHM 和权限。旧版 EF 9 主库以 gateway.db 放入持久目录，由启动迁移处理。保持设备 ID 和文件所有权，连同 usage.sqlite、gateway.db.reported.db 及其附属文件一起迁移。缺少统计库时会新建空库。旧 provider 的凭据仍可能保留在主库中。每个目录只运行一个实例，使用本地文件系统。先用副本验证，不能并行启动旧版和新版。失败时停止新版，恢复完整备份并切回原镜像摘要。保留旧卷，避免使用 down -v。默认只输出生命周期日志，无请求文件日志。排障先检查健康状态、卷权限和密钥可读性。

## 验证和发布

本地执行 `dotnet restore && dotnet test -c Release --no-restore`，再执行 `docker build -t gateway:check . && python3 deploy/smoke.py gateway:check`。冒烟使用随机假管理密钥和临时卷，验证健康、非 root、管理密钥挂载与缺失、只读权限、重建后的设备记录、自报去重和转发统计隔离，不调用上游。

[工作流](../.github/workflows/image.yml) 在 PR 和分支推送时只读验证。只有主仓所有者本人新建并推送 vX.Y.Z 或 vX.Y.Z-rc.N 标签时才可能发布，重跑者也必须是所有者。版本分段禁止多余前导零，N 从 1 起。标签必须仍在远端且解析至当前提交。允许 main 历史上的提交，或精确匹配远端 release/X.Y.Z 分支当前尖端的提交。比如 v0.1.0 和 v0.1.0-rc.1 都可来自 release/0.1.0 的尖端，无需合入 main。验证结束和登录前分别检查，过期分支尖端、其他分支独有提交、仅本地标签、PR 和标签更新均不能独立触发发布。通过仓库规则保护 v*、release/* 和工作流写权限，禁止无权人员重写发布流程。只有发布任务使用内置 GITHUB_TOKEN 的 packages:write 权限。

先推送 sha-完整提交号，再移除本地标签，用空 Docker 配置按 digest 匿名拉取、核对镜像 ID 并重跑冒烟。成功后才推送去掉 v 的版本号。RC 不动 latest，正式发布会更新 latest，按版本顺序串行发版，避免重跑旧正式版。SHA 标签重跑可变，请以 Actions 摘要中的 digest 为准。

首次发布时包可能仍是 private，公开仓库不保证包公开。若匿名拉取失败，检查 [GHCR 包设置与仓库授权](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)，将目标包可见性设为 Public 后重跑发布任务。在另一台机器用 `docker --config "$(mktemp -d)" pull ghcr.io/fengb3/llmgateway@sha256:<摘要>` 复核。
