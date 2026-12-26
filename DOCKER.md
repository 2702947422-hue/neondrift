# Docker 统一部署（ECS 上与其它项目共存）

前端容器占宿主机 **10015**，后端容器占宿主机 **10010**，两个容器在独立 bridge 网络 `neondrift` 内，互不占用其它项目的端口。

## 1. 目录约定

ECS 上把两个仓库放成同级：

```
/opt/neondrift/
├── neondrift/          # 后端仓库（本仓库）
│   ├── api/            # Node 服务 + Dockerfile
│   ├── docker/api.env  # 运行时配置（放真实密码，不进 Git）
│   └── docker-compose.yml
└── neondriftweb/       # 前端仓库
    ├── index.html
    ├── nd-config.js
    └── deploy/         # Dockerfile.web / nginx.conf / 40-nd-config.sh
```

`docker-compose.yml` 里 web 服务的 build context 是 `../neondriftweb`，所以两者必须同级。

## 2. 准备环境

```bash
# Docker 与 Compose 插件（Ubuntu）
curl -fsSL https://get.docker.com | sudo sh
sudo systemctl enable --now docker
docker compose version
```

## 3. 配置后端环境变量

```bash
cd /opt/neondrift/neondrift
mkdir -p docker
cp docker/api.env.example docker/api.env
chmod 600 docker/api.env
vi docker/api.env
```

必填项（RDS 用**内网**地址，ECS 与 RDS 同 VPC）：

```ini
DB_HOST=rm-xxxxxxxx.mysql.rds.aliyuncs.com
DB_PORT=3306
DB_USER=neondrift
DB_PASSWORD=<强密码>
DB_NAME=neondrift
```

已有 `/etc/neondrift/api.env` 的话可以直接软链，避免两份配置：

```bash
ln -sf /etc/neondrift/api.env docker/api.env
```

## 4. 建库

`schema.sql` 会自动 `CREATE DATABASE`，用有权限的账号执行一次即可：

```bash
mysql -h <RDS内网地址> -P3306 -u <管理员账号> -p < api/schema.sql
```

确认表已建好：

```bash
mysql -h <RDS内网地址> -u neondrift -p -e "use neondrift; show tables;"
```

## 5. 构建并启动

```bash
cd /opt/neondrift/neondrift
sudo docker compose build
sudo docker compose up -d
sudo docker compose ps
```

自检：

```bash
curl -sS http://127.0.0.1:10010/healthz        # {"ok":true,"db":true,...}
curl -sSI http://127.0.0.1:10015/ | head -1    # HTTP/1.1 200 OK
curl -sS http://127.0.0.1:10015/lbapi/healthz  # 经 nginx 反代也应是 ok:true
curl -sS http://127.0.0.1:10015/nd-config.js   # window.ND_API_BASE = '/lbapi';
```

## 6. 对外暴露

- 安全组只放行 80/443（以及你的 SSH 端口），**10010 / 10015 只在本机或内网访问更好**；若已有统一网关，把域名反代到 `127.0.0.1:10015` 即可。
- 直接对外时给宿主 Nginx 加一段：

```nginx
server {
    listen 80;
    server_name your-domain.example;
    client_max_body_size 30m;

    location / {
        proxy_pass http://127.0.0.1:10015;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

HTTPS 用 `certbot --nginx -d your-domain.example` 补即可。

## 7. 更新发布

```bash
cd /opt/neondrift/neondrift
git -C ../neondriftweb pull        # 前端
git pull                           # 后端
sudo docker compose build
sudo docker compose up -d
```

只改前端时也可以只重建 web：`sudo docker compose up -d --build web`。

## 8. 数据迁移（旧 CloudBase → MySQL）

```bash
CB_ENV_ID=realistic-quelea-d5ex4dk9ff7c89e \
CB_PUBLISHABLE_KEY='<旧密钥>' \
node scripts/export-pg-json.js > pg-export.json

DB_HOST=<RDS内网地址> DB_USER=neondrift DB_PASSWORD='<密码>' DB_NAME=neondrift \
node scripts/import-pg-json.js pg-export.json
```

导入用 `INSERT IGNORE`，可重复执行。空库直接上线也能跑，只是旧排行/好友/房间没有历史数据。
账号密码哈希无法从旧 REST 密钥导出，老玩家需要用密保重置或重新注册（详见 README 5.2）。

## 9. 排错

| 现象 | 排查 |
| --- | --- |
| `api` 容器反复重启 | `docker compose logs -f api`，多为 DB 地址/账号错、RDS 白名单没放行 ECS 内网 IP |
| `healthz` 返回 503 `db:false` | RDS 连通性或账号权限问题，先在容器内 `node -e` 连一次 |
| 页面能开但排行榜空 | `curl http://127.0.0.1:10015/nd-config.js` 看是否为 `/lbapi`；容器日志里看请求是否 502 |
| 502 /lbapi | api 容器未就绪或不在同一网络，`docker compose ps` 确认两者都 Up |
| 模型加载慢 | 模型走 OSS（`dirtrally.wuxianhuanjing.com`），与容器无关；检查 OSS CORS 与带宽 |
