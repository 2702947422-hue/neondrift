-- 《霓虹漂移》自建后端 MySQL 8.x 建表脚本
-- 用法：mysql -h <RDS内网地址> -u <管理员> -p < schema.sql

CREATE DATABASE IF NOT EXISTS `neondrift`
  DEFAULT CHARACTER SET utf8mb4
  DEFAULT COLLATE utf8mb4_unicode_ci;
USE `neondrift`;

-- 单机排行榜：同一玩家同一成绩重复上报靠唯一键幂等
CREATE TABLE IF NOT EXISTS `lb_scores` (
  `id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `track` VARCHAR(32) NOT NULL DEFAULT '',
  `name` VARCHAR(32) NOT NULL DEFAULT '',
  `total` INT NOT NULL DEFAULT 0,
  `best` INT NOT NULL DEFAULT 0,
  `drift` INT NOT NULL DEFAULT 0,
  `model` VARCHAR(32) NOT NULL DEFAULT '',
  `color` VARCHAR(32) NOT NULL DEFAULT '',
  `ts` BIGINT NOT NULL DEFAULT 0,
  `season` BIGINT NOT NULL DEFAULT 0,
  `created_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_score_dup` (`track`, `name`, `ts`),
  KEY `idx_track_season_total` (`track`, `season`, `total`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 对战房间
CREATE TABLE IF NOT EXISTS `lb_rooms` (
  `id` VARCHAR(8) NOT NULL,
  `track` VARCHAR(32) NOT NULL DEFAULT 'neon',
  `laps` INT NOT NULL DEFAULT 3,
  `state` VARCHAR(16) NOT NULL DEFAULT 'lobby',
  `host` VARCHAR(64) NOT NULL DEFAULT '',
  `start_at` BIGINT NOT NULL DEFAULT 0,
  `created_at` BIGINT NOT NULL DEFAULT 0,
  `updated_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  KEY `idx_state_updated` (`state`, `updated_at`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 房间内玩家进度
CREATE TABLE IF NOT EXISTS `lb_room_players` (
  `id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `room` VARCHAR(8) NOT NULL,
  `pid` VARCHAR(64) NOT NULL,
  `name` VARCHAR(32) NOT NULL DEFAULT '车手',
  `model` VARCHAR(32) NOT NULL DEFAULT '',
  `color` VARCHAR(32) NOT NULL DEFAULT '',
  `lap` INT NOT NULL DEFAULT 1,
  `prog` DOUBLE NOT NULL DEFAULT 0,
  `t_ms` BIGINT NOT NULL DEFAULT 0,
  `fin` TINYINT(1) NOT NULL DEFAULT 0,
  `seen_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_room_pid` (`room`, `pid`),
  KEY `idx_room_seen` (`room`, `seen_at`),
  CONSTRAINT `fk_room_players_room`
    FOREIGN KEY (`room`) REFERENCES `lb_rooms` (`id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 社交在线玩家 / 好友码
CREATE TABLE IF NOT EXISTS `lb_players` (
  `pid` VARCHAR(64) NOT NULL,
  `name` VARCHAR(32) NOT NULL DEFAULT '车手',
  `code` VARCHAR(16) NOT NULL,
  `room` VARCHAR(16) NOT NULL DEFAULT '',
  `seen_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`),
  UNIQUE KEY `uq_player_code` (`code`),
  KEY `idx_seen` (`seen_at`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 双向好友关系
CREATE TABLE IF NOT EXISTS `lb_friends` (
  `owner` VARCHAR(64) NOT NULL,
  `friend` VARCHAR(64) NOT NULL,
  `friend_name` VARCHAR(32) NOT NULL DEFAULT '车手',
  `ts` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`owner`, `friend`),
  KEY `idx_friend` (`friend`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 房间邀请
CREATE TABLE IF NOT EXISTS `lb_invites` (
  `id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `to_pid` VARCHAR(64) NOT NULL,
  `from_pid` VARCHAR(64) NOT NULL,
  `from_name` VARCHAR(32) NOT NULL DEFAULT '好友',
  `code` VARCHAR(16) NOT NULL DEFAULT '',
  `track` VARCHAR(32) NOT NULL DEFAULT '',
  `ts` BIGINT NOT NULL DEFAULT 0,
  `seen` TINYINT(1) NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  KEY `idx_to_seen_ts` (`to_pid`, `seen`, `ts`),
  KEY `idx_from_code` (`from_pid`, `code`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 好友私信（与 dm.sql 相同，改动时两处一起改）
CREATE TABLE IF NOT EXISTS `lb_dms` (
  `id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT COMMENT '客户端按它增量拉取',
  `from_pid` VARCHAR(64) NOT NULL,
  `to_pid` VARCHAR(64) NOT NULL,
  `from_name` VARCHAR(32) NOT NULL DEFAULT '' COMMENT '发送时的昵称',
  `text` VARCHAR(400) NOT NULL COMMENT '接口限 200 字',
  `cid` VARCHAR(48) DEFAULT NULL COMMENT '客户端生成，重发时去重',
  `ts` BIGINT NOT NULL COMMENT '毫秒时间戳',
  `read` TINYINT(1) NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_dm_cid` (`cid`),
  KEY `idx_dm_inbox` (`to_pid`, `from_pid`, `read`),
  KEY `idx_dm_pair_ts` (`from_pid`, `to_pid`, `ts`),
  KEY `idx_dm_ts` (`ts`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
  COMMENT='好友私信';

-- 云端账号（密码/密保均为 scrypt 哈希）
CREATE TABLE IF NOT EXISTS `lb_users` (
  `id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `username` VARCHAR(32) NOT NULL,
  `pass_hash` VARCHAR(255) NOT NULL DEFAULT '',
  `sec_q` VARCHAR(120) NOT NULL DEFAULT '',
  `sec_a_hash` VARCHAR(255) NOT NULL DEFAULT '',
  `save_data` MEDIUMTEXT NULL,
  `save_ts` BIGINT NOT NULL DEFAULT 0,
  `created_at` BIGINT NOT NULL DEFAULT 0,
  `updated_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_username` (`username`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 多端登录令牌；数据库只存令牌 SHA-256
CREATE TABLE IF NOT EXISTS `lb_user_tokens` (
  `token_hash` CHAR(64) NOT NULL,
  `user_id` BIGINT UNSIGNED NOT NULL,
  `created_at` BIGINT NOT NULL DEFAULT 0,
  `last_at` BIGINT NOT NULL DEFAULT 0,
  `expires_at` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`token_hash`),
  KEY `idx_user` (`user_id`),
  KEY `idx_expires` (`expires_at`),
  CONSTRAINT `fk_tokens_user`
    FOREIGN KEY (`user_id`) REFERENCES `lb_users` (`id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 车手编号的凭证（与 player_keys.sql 相同，改动时两处一起改）
CREATE TABLE IF NOT EXISTS `lb_player_keys` (
  `pid` VARCHAR(64) NOT NULL,
  `key_hash` CHAR(64) DEFAULT NULL COMMENT '游客密钥的 SHA-256；归了账号后为 NULL，只认登录令牌',
  `user_id` BIGINT UNSIGNED DEFAULT NULL COMMENT '对应 lb_users.id，一个账号只有一个 pid',
  `created_at` BIGINT NOT NULL DEFAULT 0 COMMENT '毫秒时间戳',
  PRIMARY KEY (`pid`),
  UNIQUE KEY `uq_key_user` (`user_id`),
  CONSTRAINT `fk_keys_user`
    FOREIGN KEY (`user_id`) REFERENCES `lb_users` (`id`) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
  COMMENT='车手编号的凭证';

-- 点券充值（与 recharge.sql 相同，改动时两处一起改）
-- 钱包：每个账号一行
CREATE TABLE IF NOT EXISTS `nd_wallet` (
  `user_id`        BIGINT UNSIGNED NOT NULL COMMENT '对应 lb_users.id',
  `cp_balance`     INT UNSIGNED NOT NULL DEFAULT 0 COMMENT '点券余额（1元=100点券）',
  `total_cny_fen`  INT UNSIGNED NOT NULL DEFAULT 0 COMMENT '累计充值金额（分）',
  `updated_at`     BIGINT NOT NULL DEFAULT 0 COMMENT '毫秒时间戳',
  PRIMARY KEY (`user_id`),
  CONSTRAINT `fk_wallet_user`
    FOREIGN KEY (`user_id`) REFERENCES `lb_users` (`id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
  COMMENT='玩家点券钱包';

-- 充值订单
CREATE TABLE IF NOT EXISTS `nd_orders` (
  `id`           BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `order_no`     VARCHAR(40) NOT NULL COMMENT '商户订单号 ND+时间+随机',
  `user_id`      BIGINT UNSIGNED NOT NULL,
  `amount_fen`   INT UNSIGNED NOT NULL COMMENT '支付金额（分）',
  `cp`           INT UNSIGNED NOT NULL COMMENT '到账点券（= 元 * 100）',
  `channel`      VARCHAR(16) NOT NULL DEFAULT 'mock' COMMENT 'mock|wechat|alipay',
  `status`       VARCHAR(16) NOT NULL DEFAULT 'pending' COMMENT 'pending|paid|closed|refunded',
  `trade_no`     VARCHAR(64) NOT NULL DEFAULT '' COMMENT '第三方支付流水号',
  `created_at`   BIGINT NOT NULL DEFAULT 0,
  `paid_at`      BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_order_no` (`order_no`),
  KEY `idx_user_created` (`user_id`, `created_at`),
  KEY `idx_status_created` (`status`, `created_at`),
  CONSTRAINT `fk_orders_user`
    FOREIGN KEY (`user_id`) REFERENCES `lb_users` (`id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
  COMMENT='充值订单';

-- 点券流水（充值到账 / 消费 / 后台调整）
CREATE TABLE IF NOT EXISTS `nd_wallet_log` (
  `id`            BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `user_id`       BIGINT UNSIGNED NOT NULL,
  `change_cp`     INT NOT NULL COMMENT '变动点券，正为入账，负为消费/扣减',
  `balance_after` INT UNSIGNED NOT NULL COMMENT '变动后余额',
  `reason`        VARCHAR(32) NOT NULL DEFAULT 'recharge' COMMENT 'recharge|consume|adjust',
  `order_no`      VARCHAR(40) NOT NULL DEFAULT '' COMMENT '关联订单号（充值时）',
  `remark`        VARCHAR(120) NOT NULL DEFAULT '',
  `created_at`    BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  KEY `idx_user_time` (`user_id`, `created_at`),
  KEY `idx_order` (`order_no`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
  COMMENT='点券变动流水';
