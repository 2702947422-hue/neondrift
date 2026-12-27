-- 《霓虹漂移》点券充值：给已经在运行的数据库补 3 张表（全新部署直接用 schema.sql，不需要本文件）
-- 用法：mysql -h <RDS内网地址> -u <管理员> -p < recharge.sql
-- 只新增表，不改动已有数据，可以重复执行。金额以“分”存储，1 元 = 100 点券。

USE `neondrift`;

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
