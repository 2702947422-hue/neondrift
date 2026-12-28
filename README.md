# 霓虹漂移 · 后端与部署（.NET 9 + MySQL）

游戏后端 `lbapi` 和阿里云 ECS + RDS MySQL 的部署配置。

| 路径 | 内容 |
| --- | --- |
| `src/NeonDrift.Api/` | 接口服务：ASP.NET Core + MySqlConnector + Dapper |
| `src/NeonDrift.Tools/` | 运维工具：旧库导出、导入 MySQL、上线冒烟 |
| `tests/NeonDrift.Api.Tests/` | 单元测试 |
| `database/schema.sql` | 12 张表（排行榜、房间、玩家、好友、邀请、私信、账号、登录令牌、点券钱包、充值订单、点券流水） |
| `database/recharge.sql` | 已有数据库升级用：只补充值相关的 3 张表，可重复执行 |
| `database/dm.sql` | 已有数据库升级用：只补好友私信 1 张表，可重复执行 |
| `api.env.example` | systemd 部署用的环境变量模板 |
| `neondrift-api.service` | systemd 常驻配置 |
| `nginx/neondrift.conf` | 静态前端 + `/lbapi` 反向代理 |
| `docker-compose.yml`、`docker/`、[DOCKER.md](DOCKER.md) | Docker 统一部署（前端 10015、后端 10010） |

## 0. 开发

需要 .NET SDK 9.0 及以上。

```bash
dotnet test                          # 单元测试
DB_HOST=127.0.0.1 DB_PASSWORD=<密码> \
dotnet run --project src/NeonDrift.Api   # 默认监听 127.0.0.1:8787
dotnet run --project src/NeonDrift.Tools -- smoke http://127.0.0.1:8787   # 会写入测试数据
```

服务的结构：

- `Http/`：单一入口 `/lbapi`（按 `op` 分发）、统一的请求解析和返回格式。
  `JsCoercion` 复刻了原 Node 版对数字、字符串的宽松转换，保证旧客户端发来的各种写法结果一致。
- `Features/`：排行榜、房间、社交、账号、点券充值五块业务，各自独立。
  - 房间的准备、切后台、换车中、人物与称号、放弃、实时位置、踢人名单、比赛模式（普通 / 竞速赛 / 道具赛）和本局的道具事件只放在内存里（`Rooms/LiveRooms.cs`、`Rooms/ItemEvents.cs`），不加表也不写库；
    服务重启后由客户端的下一次心跳补齐。所以**后端只能跑一个实例**，多开会互相看不到这些状态。
- `Data/`：数据库访问；过期房间和邀请由后台任务每分钟清理一次，不占用请求时间。

### 从 Node 版升级

表结构、环境变量、接口、密码哈希格式都没变，**直接替换服务即可，不需要迁移数据，也可以随时换回**。
仅有的行为差异：

- 房间、社交操作遇到数据库故障时返回 502，不再误报成“房间不存在”之类的 404。
- 设置了 `CORS_ORIGIN` 时对所有响应生效（原来 POST 响应固定是 `*`）。
- 总成绩相同的玩家按入库先后排序，名次不再随机跳动。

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
mysql -h <RDS内网地址> -u <管理员> -p < database/schema.sql
```

数据库已经在用时，先执行缺的补表脚本再更新程序（只新增表，不动已有数据，重复执行也没事）：

```bash
mysql -h <RDS内网地址> -u <管理员> -p < database/recharge.sql   # 点券充值，3 张表
mysql -h <RDS内网地址> -u <管理员> -p < database/dm.sql         # 好友私信，1 张表
```

**演示支付**：目前没有接入微信 / 支付宝，充值走“演示支付”，不花钱直接到账，默认开启。
点券能买到东西之前，务必在 `api.env` 里设 `PAY_MOCK_ENABLED=0` 关掉它；关掉后前端会显示“充值暂未开放”。

## 2. ECS 环境

Ubuntu 22.04/24.04：

```bash
sudo add-apt-repository -y ppa:dotnet/backports
sudo apt-get update
sudo apt-get install -y nginx aspnetcore-runtime-9.0
sudo mkdir -p /var/www/neondrift
sudo chown -R "$USER:$USER" /var/www/neondrift
```

在开发机上打包并同步（本仓库与前端仓库 `neondriftweb` 同级；也可以用 scp/面板上传）：

```bash
dotnet publish src/NeonDrift.Api -c Release -o publish/api
(cd ../neondriftweb && npm ci && npm run build)

rsync -az --delete ../neondriftweb/dist/ user@<ECS_IP>:/var/www/neondrift/pub/
rsync -az --delete publish/api/ user@<ECS_IP>:/var/www/neondrift/api/
scp neondrift-api.service api.env.example nginx/neondrift.conf user@<ECS_IP>:/tmp/
```

ECS 上配置环境变量：

```bash
sudo mkdir -p /etc/neondrift
sudo cp /tmp/api.env.example /etc/neondrift/api.env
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

前端默认仍指向旧腾讯云地址，避免未切换前影响现有版本。ECS 同域部署时，把站点根目录的 `nd-config.js` 改成：

```js
window.ND_API_BASE = '/lbapi';
```

也可以在浏览器控制台临时设置：

```js
localStorage.setItem('nd_api_base', 'https://<你的域名>/lbapi');
```

注意 `rsync --delete` 会用仓库里的空配置覆盖它，每次同步后要重新写入，或给 rsync 加上 `--exclude nd-config.js`。

## 5. 旧数据迁移

### 5.1 排行榜/房间/好友等业务数据

需要旧 CloudBase 的 `CB_PUBLISHABLE_KEY`：

```bash
CB_ENV_ID=realistic-quelea-d5ex4dk9ff7c89e \
CB_PUBLISHABLE_KEY='<旧密钥>' \
dotnet run --project src/NeonDrift.Tools -- export-pg pg-export.json

DB_HOST=<RDS内网地址> DB_USER=neondrift DB_PASSWORD='<密码>' DB_NAME=neondrift \
dotnet run --project src/NeonDrift.Tools -- import-pg pg-export.json
```

导入使用 `INSERT IGNORE`，重复执行不会产生重复数据。

### 5.2 账号和云存档的限制

原账号注册/登录/云存档位于 PostgreSQL 的 `SECURITY DEFINER` RPC 和账号表中，发布密钥通常无法直接读取密码哈希。因此：

- 若能从腾讯云控制台导出账号表（含密码哈希、密保哈希、存档 JSON），可再写一个一次性转换脚本；
- 若不能导出密码哈希，MySQL 版使用自己的 `scrypt` 密码体系，**老玩家需要通过密保重置密码**；密保答案若也无法导出，则需要重新注册或人工恢复存档。

这是目前唯一不能仅凭业务 REST 密钥自动迁移的部分。

## 6. 上线后验证

```bash
dotnet run --project src/NeonDrift.Tools -- smoke https://<你的域名>
```

浏览器验证：游客进游戏、排行榜、注册/登录、云存档刷新重登、开房/加入、好友邀请，
以及两个人开一局：准备 → 发车 → 能看到对方的车 → 冲线 → 自动回到房间。

## 7. 回滚

- 前端保留旧腾讯云地址时，清空 `nd-config.js` 里的 `window.ND_API_BASE` 即可回到旧后端。
- API 服务：`sudo systemctl stop neondrift-api`，Nginx 切回旧网关或维护页。
- RDS 数据迁移前建议先在阿里云控制台做一次快照/备份。
