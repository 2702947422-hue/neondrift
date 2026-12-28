-- 《霓虹漂移》车手编号的凭证：给已经在运行的数据库补 1 张表（全新部署直接用 schema.sql，不需要本文件）
-- 用法：mysql -h <RDS内网地址> -u <管理员> -p < player_keys.sql
-- 只新增表，不改动已有数据，可以重复执行。

USE `neondrift`;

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
