-- =====================================================================================================================
-- Atentis Server: проверка, что базы и таблицы на месте и в них пишутся данные.
--   psql -h <сервер> -p <порт> -U postgres -f 02-verify.sql
-- Каждый блок выводит таблицу; строки со словами ОТСУТСТВУЕТ / НЕТ КОЛОНКИ означают проблему.
-- =====================================================================================================================

\echo '=== 1. Базы данных ==='
SELECT b.name AS "база",
       CASE WHEN d.datname IS NULL THEN 'ОТСУТСТВУЕТ' ELSE 'есть' END AS "состояние"
FROM (VALUES ('atentis'), ('analytics')) AS b(name)
LEFT JOIN pg_database d ON d.datname = b.name;

-- ------------------------------------------------------------------------------------------------ база analytics
\connect analytics

\echo ''
\echo '=== 2. analytics: таблицы ==='
SELECT t AS "таблица",
       CASE WHEN to_regclass('public.' || t) IS NULL THEN 'ОТСУТСТВУЕТ' ELSE 'есть' END AS "состояние"
FROM unnest(ARRAY['atentis_trade_micex', 'atentis_trade_forts', 'atentis_table_rows', 'atentis_instrument_pairs']) AS t;

\echo ''
\echo '=== 3. analytics: обязательные колонки таблиц сделок (пусто = всё в порядке) ==='
SELECT t AS "таблица", c AS "колонка", 'НЕТ КОЛОНКИ' AS "состояние"
FROM unnest(ARRAY['atentis_trade_micex', 'atentis_trade_forts']) AS t
CROSS JOIN unnest(ARRAY['tradeno', 'orderno', 'timedeal', 'symbol', 'secsymbol', 'price', 'quantity',
                        'commission', 'clearingcom', 'exchangecom', 'side', 'type']) AS c
WHERE to_regclass('public.' || t) IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM information_schema.columns k
                  WHERE k.table_schema = 'public' AND k.table_name = t AND k.column_name = c);

\echo ''
\echo '=== 4. analytics: колонки и их порядок в atentis_trade_micex / atentis_trade_forts ==='
SELECT table_name AS "таблица", ordinal_position AS "№", column_name AS "колонка", data_type AS "тип"
FROM information_schema.columns
WHERE table_schema = 'public' AND table_name IN ('atentis_trade_micex', 'atentis_trade_forts')
ORDER BY table_name, ordinal_position;

\echo ''
\echo '=== 5. analytics: сколько сделок и когда последняя (0 - данные ещё не поступали) ==='
SELECT 'atentis_trade_micex' AS "таблица", count(*) AS "строк", max(timedeal) AS "последняя сделка (МСК)", max(collected_at) AS "записана"
FROM public.atentis_trade_micex
UNION ALL
SELECT 'atentis_trade_forts', count(*), max(timedeal), max(collected_at) FROM public.atentis_trade_forts;

\echo ''
\echo '=== 6. analytics: последние 10 сделок по каждому рынку ==='
(SELECT 'MICEX' AS "рынок", timedeal, symbol, side, quantity, price
 FROM public.atentis_trade_micex ORDER BY timedeal DESC, id DESC LIMIT 10)
UNION ALL
(SELECT 'FORTS', timedeal, symbol, side, quantity, price
 FROM public.atentis_trade_forts ORDER BY timedeal DESC, id DESC LIMIT 10);

\echo ''
\echo '=== 7. analytics: история заявок/позиций и справочник пар ==='
SELECT 'atentis_table_rows' AS "таблица", table_name AS "данные", count(*) AS "строк"
FROM public.atentis_table_rows GROUP BY table_name
UNION ALL
SELECT 'atentis_instrument_pairs', 'пар акция-фьючерс', count(*) FROM public.atentis_instrument_pairs;

-- ------------------------------------------------------------------------------------------------ база atentis
\connect atentis

\echo ''
\echo '=== 8. atentis: таблицы ==='
SELECT t AS "таблица",
       CASE WHEN to_regclass('atentis.' || t) IS NULL THEN 'ОТСУТСТВУЕТ' ELSE 'есть' END AS "состояние"
FROM unnest(ARRAY['quotes', 'collector_status', 'schema_migrations']) AS t;

\echo ''
\echo '=== 9. atentis: котировки (SECURITIES) ==='
SELECT slot_id AS "рынок", count(*) AS "строк", count(DISTINCT sec_code) AS "инструментов", max(quote_time) AS "последняя котировка"
FROM atentis.quotes GROUP BY slot_id;

\echo ''
\echo '=== 10. atentis: состояние сборщика ==='
SELECT slot_id AS "рынок", state AS "состояние", connected AS "подключён", reconnects AS "переподключений",
       seconds_since_heartbeat AS "секунд с последнего отчёта", last_error AS "последняя ошибка"
FROM atentis.v_collector_health ORDER BY slot_id;
