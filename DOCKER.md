# Docker 统一部署（ECS 上与其它项目共存）

前端容器占宿主机 **10015**，后端容器占宿主机 **10010**（编译都在镜像里完成，宿主机不需要装 .NET 或 Node），两个容器在独立 bridge 网络 `neondrift` 内，互不占用其它项目的端口。

## 1. 目录约定

ECS 上把两个仓库放成同级：

```
/opt/neondrift/
├── neondrift/          # 后端仓库（本仓库）
│   ├── src/            # .NET 9 服务与运维工具源码
│   ├── docker/         # Dockerfile.api
│   ├── docker/api.env  # 运行时配置（放真实密码，不进 Git）
│   └── docker-compose.yml
└── neondriftweb/       # 前端仓库
    ├── src/ public/    # 源码与资源，镜像构建时自动打包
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

已有 `/etc/neondrift/api.env` 的话可以直接软链，避免两份配置（监听地址和端口由 Compose 固定，不受文件内容影响）：

```bash
ln -sf /etc/neondrift/api.env docker/api.env
```

## 4. 建库

`schema.sql` 会自动 `CREATE DATABASE`，用有权限的账号执行一次即可：

```bash
mysql -h <RDS内网地址> -P3306 -u <管理员账号> -p < database/schema.sql
```

从旧版本升级时，改为执行缺的补表脚本（只新增表，可重复执行），再重新构建：

```bash
mysql -h <RDS内网地址> -P3306 -u <管理员账号> -p < database/recharge.sql   # 点券充值，3 张表
mysql -h <RDS内网地址> -P3306 -u <管理员账号> -p < database/dm.sql         # 好友私信，1 张表
mysql -h <RDS内网地址> -P3306 -u <管理员账号> -p < database/player_keys.sql   # 车手编号凭证，1 张表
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

完整的接口冒烟（会写入测试数据，建议上线前执行）：

```bash
sudo docker compose run --rm tools smoke http://api:10010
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

房间对战改版不需要改表，但前后端要一起更新：只更新一边时，准备状态和对手实时位置不会生效。
竞速赛和道具赛同样不改表，**先更新后端再更新前端**：后端没更新时，房间里选不了这两种模式，一律按普通模式跑；单人不受影响。

车手身份校验：按 **`player_keys.sql` → 后端 → 前端** 的顺序更新。漏了第一步，私信、好友和房间都会报 502。
后端更新后，还开着旧页面的玩家收发不了私信，刷新页面即可；好友和房间默认先放行，等大家都更新后在 `api.env` 里设 `IDENTITY_ALLOW_UNBOUND=0` 关掉（见 README「车手身份」）。

只改前端时也可以只重建 web：`sudo docker compose up -d --build web`。

## 8. 数据迁移（旧 CloudBase → MySQL）

```bash
# 导出文件落在宿主机的 ./data/，数据库连接沿用 docker/api.env
sudo docker compose run --rm \
  -e CB_ENV_ID=realistic-quelea-d5ex4dk9ff7c89e -e CB_PUBLISHABLE_KEY='<旧密钥>' \
  tools export-pg pg-export.json

sudo docker compose run --rm tools import-pg pg-export.json
```

导入用 `INSERT IGNORE`，可重复执行。空库直接上线也能跑，只是旧排行/好友/房间没有历史数据。
账号密码哈希无法从旧 REST 密钥导出，老玩家需要用密保重置或重新注册（详见 README 5.2）。

## 9. 排错

| 现象 | 排查 |
| --- | --- |
| `api` 容器反复重启 | `docker compose logs -f api`，多为 DB 地址/账号错、RDS 白名单没放行 ECS 内网 IP |
| `healthz` 返回 503 `db:false` | RDS 连通性或账号权限问题，具体原因在 `docker compose logs api` 里 |
| 页面能开但排行榜空 | `curl http://127.0.0.1:10015/nd-config.js` 看是否为 `/lbapi`；容器日志里看请求是否 502 |
| 502 /lbapi | api 容器未就绪或不在同一网络，`docker compose ps` 确认两者都 Up |
| 模型加载慢 | 模型走 OSS（`dirtrally.wuxianhuanjing.com`），与容器无关；检查 OSS CORS 与带宽 |
