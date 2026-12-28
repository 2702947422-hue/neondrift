-- ============================================================
-- 霓虹漂移 · 好友私信表 lb_dms
-- 2026-12-28 新增；MySQL 5.7+/8.0、utf8mb4。
-- 部署：mysql -u<user> -p <db> < api/dm.sql
-- 幂等：可重复执行（CREATE TABLE IF NOT EXISTS）。
-- ============================================================

CREATE TABLE IF NOT EXISTS `lb_dms` (
  `id`        BIGINT UNSIGNED NOT NULL AUTO_INCREMENT COMMENT '消息自增 id（增量轮询游标）',
  `from_pid`  VARCHAR(64)  NOT NULL COMMENT '发送者 pid',
  `to_pid`    VARCHAR(64)  NOT NULL COMMENT '接收者 pid',
  `from_name` VARCHAR(32)  NOT NULL DEFAULT '' COMMENT '发送时昵称快照',
  `text`      VARCHAR(400) NOT NULL COMMENT '消息正文（接口侧限 200 字）',
  `cid`       VARCHAR(48)  DEFAULT NULL COMMENT '客户端生成的幂等 id（重试/回声去重）',
  `ts`        BIGINT       NOT NULL COMMENT '发送时间戳 ms',
  `read`      TINYINT(1)   NOT NULL DEFAULT 0 COMMENT '接收方是否已读',
  PRIMARY KEY (`id`),
  UNIQUE KEY `uq_dm_cid` (`cid`),
  KEY `idx_dm_inbox` (`to_pid`, `from_pid`, `read`),
  KEY `idx_dm_pair_ts` (`from_pid`, `to_pid`, `ts`),
  KEY `idx_dm_ts` (`ts`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci COMMENT='好友私信';

-- 旧库若已建过无 cid 版本，可按需补列（列已存在时本条会报错，忽略即可）：
-- ALTER TABLE `lb_dms` ADD COLUMN `cid` VARCHAR(48) DEFAULT NULL AFTER `text`;
-- ALTER TABLE `lb_dms` ADD UNIQUE KEY `uq_dm_cid` (`cid`);
