-- База «atentis» теперь содержит СЫРЫЕ РЫНОЧНЫЕ данные (котировки SECURITIES) и состояние сборщика.
-- Сделки и история заявок/позиций со счёта пишутся в базу «analytics» (см. Analytics/001_*.sql).

-- Представление здоровья сборщика больше не ссылается на таблицу сделок (она в другой базе).
DROP VIEW IF EXISTS atentis.v_collector_health;
CREATE VIEW atentis.v_collector_health AS
SELECT s.slot_id,
       s.market,
       s.state,
       s.connected,
       s.reconnects,
       s.last_error,
       s.app_version,
       s.host,
       s.updated_at,
       EXTRACT(EPOCH FROM (now() - s.updated_at))::bigint           AS seconds_since_heartbeat,
       EXTRACT(EPOCH FROM (now() - s.last_table_update_at))::bigint AS seconds_since_table_update
FROM   atentis.collector_status s;

-- Устаревшие таблицы версий до 4.3: если они ПУСТЫ - удаляются; если в них уже есть данные - остаются нетронутыми.
DO $$
BEGIN
    IF to_regclass('atentis.trades') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM atentis.trades) THEN
        DROP TABLE atentis.trades;
    END IF;
    IF to_regclass('atentis.table_rows') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM atentis.table_rows) THEN
        DROP VIEW IF EXISTS atentis.v_table_rows_latest;
        DROP TABLE atentis.table_rows;
    END IF;
END $$;
