-- 《霓虹漂移》好友私信：给已经在运行的数据库补 1 张表（全新部署直接用 schema.sql，不需要本文件）
-- 用法：mysql -h <RDS内网地址> -u <管理员> -p < dm.sql
-- 只新增表，不改动已有数据，可以重复执行。

USE `neondrift`;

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
