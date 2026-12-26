# 霓虹漂移 · 阿里云 ECS + RDS MySQL 部署包

本目录是从腾讯云 CloudBase/PostgreSQL 迁出的自建后端与部署配置。

- `api/`：零额外框架的 Node.js 服务（Express 都不需要），MySQL 驱动为 `mysql2`
- `api/schema.sql`：8 张表（排行榜、房间、玩家、好友、邀请、账号、登录令牌）
- `scripts/export-pg-json.js`：从旧 PostgREST 导出业务表 JSON
- `scripts/import-pg-json.js`：把 JSON 导入 RDS MySQL，可重复执行
- `scripts/smoke-test.js`：上线前后端核心链路冒烟测试
- `nginx/neondrift.conf`：静态前端 + `/lbapi` 反向代理
- `neondrift-api.service`：systemd 常驻配置
- `DOCKER.md` + `docker-compose.yml` + `api/Dockerfile`：Docker 统一部署（前端 10015、后端 10010），与 ECS 上其它项目共存

## 0. 已验证

已在云主机用 MariaDB 10.6（兼容 MySQL 8 语法）完成建表和 24 项接口冒烟：

注册/登录/密保/云存档、好友码/双向好友、开房/加入/心跳/房间列表、邀请/已读、成绩上报/重复成绩幂等、离房关房均通过。

## 1. RDS MySQL 准备

1. 创建 MySQL 8.x 实例，和 ECS 放在同一 VPC。
2. 创建数据库账号，例如 `neondrift`；数据库可先不建，`schema.sql` 会自动创建。
3. RDS 白名单加入 ECS 内网 IP（或 ECS 所在交换机网段）。
4. 在 ECS 上验证连通：

```bash
mysql -h <RDS内网地址> -P3306 -u neondrift -p
```

导入表结构（可用高权限账号；业务账号只需对 `neondrift.*` 的 DML 权限）：

```bash
mysql -h <RDS内网地址> -u <管理员> -p < api/schema.sql
```

## 2. ECS 环境

Ubuntu 22.04/24.04：

```bash
curl -fsSL https://deb.nodesource.com/setup_20.x | sudo -E bash -
sudo apt-get install -y nginx nodejs
sudo mkdir -p /var/www/neondrift
sudo chown -R "$USER:$USER" /var/www/neondrift
```

同步文件（在开发机工程根目录执行；也可以用 scp/rsync/面板上传）：

```bash
rsync -az --delete pub/ user@<ECS_IP>:/var/www/neondrift/pub/
rsync -az --delete deploy/ecs/api/ user@<ECS_IP>:/var/www/neondrift/api/
scp deploy/ecs/neondrift-api.service user@<ECS_IP>:/tmp/
scp deploy/ecs/nginx/neondrift.conf user@<ECS_IP>:/tmp/
```

ECS 上安装依赖并配置环境变量：

```bash
cd /var/www/neondrift/api
npm ci --omit=dev || npm install --omit=dev
sudo mkdir -p /etc/neondrift
sudo cp .env.example /etc/neondrift/api.env
sudo chmod 600 /etc/neondrift/api.env
sudo vi /etc/neondrift/api.env   # 填 RDS 地址、账号、强密码
```

启动服务：

```bash
sudo mv /tmp/neondrift-api.service /etc/systemd/system/neondrift-api.service
sudo systemctl daemon-reload
sudo systemctl enable --now neondrift-api
sudo systemctl status neondrift-api
curl -sS http://127.0.0.1:8787/healthz
```

`healthz` 返回 `{"ok":true,"db":true}` 即数据库连接正常。

## 3. Nginx + HTTPS

```bash
sudo mv /tmp/neondrift.conf /etc/nginx/conf.d/neondrift.conf
# 把 your-domain.example 改成已备案域名
sudo vi /etc/nginx/conf.d/neondrift.conf
sudo nginx -t && sudo systemctl reload nginx

sudo apt-get install -y certbot python3-certbot-nginx
sudo certbot --nginx -d <你的域名>
```

安全组放行 22、80、443；**不要**对公网开放 8787 和 MySQL 3306。

## 4. 前端切换 API

前端默认仍指向旧腾讯云地址，避免未切换前影响现有版本。ECS 同域部署时，在 `pub/index.html` 的 `</head>` 前或主脚本前加入：

```html
<script>window.ND_API_BASE = '/lbapi';</script>
```

也可以在浏览器控制台临时设置：

```js
localStorage.setItem('nd_api_base', 'https://<你的域名>/lbapi');
```

正式发布到 ECS 时建议直接注入 `window.ND_API_BASE`，然后同步 `pub/`。

## 5. 旧数据迁移

### 5.1 排行榜/房间/好友等业务数据

需要旧 CloudBase 的 `CB_PUBLISHABLE_KEY`：

```bash
cd deploy/ecs
CB_ENV_ID=realistic-quelea-d5ex4dk9ff7c89e \
CB_PUBLISHABLE_KEY='<旧密钥>' \
node scripts/export-pg-json.js > pg-export.json

DB_HOST=<RDS内网地址> DB_USER=neondrift DB_PASSWORD='<密码>' DB_NAME=neondrift \
node scripts/import-pg-json.js pg-export.json
```

导入使用 `INSERT IGNORE`，重复执行不会产生重复数据。

### 5.2 账号和云存档的限制

原账号注册/登录/云存档位于 PostgreSQL 的 `SECURITY DEFINER` RPC 和账号表中，发布密钥通常无法直接读取密码哈希。因此：

- 若能从腾讯云控制台导出账号表（含密码哈希、密保哈希、存档 JSON），可再写一个一次性转换脚本；
- 若不能导出密码哈希，MySQL 版会使用新的 `scrypt` 密码体系，**老玩家需要通过密保重置密码**；密保答案若也无法导出，则需要重新注册或人工恢复存档。

这是目前唯一不能仅凭业务 REST 密钥自动迁移的部分。

## 6. 上线后验证

```bash
BASE_URL=https://<你的域名> node scripts/smoke-test.js
```

浏览器验证：游客进游戏、排行榜、注册/登录、云存档刷新重登、开房/加入、好友邀请。

## 7. 回滚

- 前端保留旧腾讯云地址时，移除 `window.ND_API_BASE` 注入即可回到旧后端。
- API 服务：`sudo systemctl stop neondrift-api`，Nginx 切回旧网关或维护页。
- RDS 数据迁移前建议先在阿里云控制台做一次快照/备份。
