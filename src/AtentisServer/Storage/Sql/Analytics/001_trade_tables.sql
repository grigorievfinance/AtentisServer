-- База «analytics»: данные торговли со счёта для расчёта финреза и других показателей.
-- Таблицы создаются с теми же именами и порядком колонок, что в прежнем приложении AtentisConnector
-- (Id, TradeNo, OrderNo, TimeDeal, Symbol, SecSymbol, Price, Quantity, Commission, ClearingCom, ExchangeCom, Side, Type),
-- плюс несколько колонок в конце. Если таблица уже существует (с другим набором колонок) - она НЕ меняется:
-- приложение при записи использует только те колонки, которые в ней есть.

-- Сделки на фондовом рынке (MICEX, type = SPOT)
CREATE TABLE IF NOT EXISTS public.atentis_trade_micex (
    id           bigserial        PRIMARY KEY,
    tradeno      bigint           NOT NULL,   -- RealTradeNo: номер сделки на бирже
    orderno      bigint           NOT NULL,   -- номер заявки
    timedeal     timestamp        NOT NULL,   -- время сделки по Москве (без часового пояса - как в прежнем приложении)
    symbol       text             NOT NULL,   -- тикер (SecCode)
    secsymbol    text             NOT NULL,   -- режим торгов (SecBoard)
    price        double precision NOT NULL,   -- цена
    quantity     bigint           NOT NULL,   -- количество (лоты)
    commission   double precision NOT NULL,   -- комиссия брокера
    clearingcom  double precision NOT NULL,   -- клиринговая комиссия
    exchangecom  double precision NOT NULL,   -- биржевая комиссия
    side         text             NOT NULL,   -- B - покупка, S - продажа
    type         text             NOT NULL,   -- SPOT
    -- Колонки ниже добавлены в конец, чтобы не сдвигать позиции колонок прежнего приложения:
    value        double precision,            -- объём сделки в рублях
    accountno    text             NOT NULL DEFAULT '',   -- торговый счёт
    trade_time_utc timestamptz,              -- то же время сделки в UTC
    collected_at timestamptz      NOT NULL DEFAULT now()
);

-- Сделки на срочном рынке (FORTS, type = FUT)
CREATE TABLE IF NOT EXISTS public.atentis_trade_forts (
    id           bigserial        PRIMARY KEY,
    tradeno      bigint           NOT NULL,   -- RealTradeNo: номер сделки на бирже
    orderno      bigint           NOT NULL,   -- номер заявки
    timedeal     timestamp        NOT NULL,   -- время сделки по Москве (без часового пояса - как в прежнем приложении)
    symbol       text             NOT NULL,   -- тикер (SecCode)
    secsymbol    text             NOT NULL,   -- режим торгов (SecBoard)
    price        double precision NOT NULL,   -- цена
    quantity     bigint           NOT NULL,   -- количество (лоты)
    commission   double precision NOT NULL,   -- комиссия брокера
    clearingcom  double precision NOT NULL,   -- клиринговая комиссия
    exchangecom  double precision NOT NULL,   -- биржевая комиссия
    side         text             NOT NULL,   -- B - покупка, S - продажа
    type         text             NOT NULL,   -- FUT
    -- Колонки ниже добавлены в конец, чтобы не сдвигать позиции колонок прежнего приложения:
    value        double precision,            -- объём сделки в рублях
    accountno    text             NOT NULL DEFAULT '',   -- торговый счёт
    trade_time_utc timestamptz,              -- то же время сделки в UTC
    collected_at timestamptz      NOT NULL DEFAULT now()
);

-- Индексы. Создаются, только если у таблицы есть нужные колонки и нет дублей; иначе - предупреждение, а не ошибка.
DO $$
DECLARE
    t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['atentis_trade_micex', 'atentis_trade_forts'] LOOP
        BEGIN
            EXECUTE format('CREATE UNIQUE INDEX IF NOT EXISTS %I ON public.%I (tradeno, side, accountno)', t || '_uk', t);
        EXCEPTION WHEN others THEN
            RAISE NOTICE 'Уникальный индекс для % не создан: %', t, SQLERRM;
        END;
        BEGIN
            EXECUTE format('CREATE INDEX IF NOT EXISTS %I ON public.%I (timedeal)', t || '_timedeal_idx', t);
        EXCEPTION WHEN others THEN
            RAISE NOTICE 'Индекс по времени для % не создан: %', t, SQLERRM;
        END;
        BEGIN
            EXECUTE format('CREATE INDEX IF NOT EXISTS %I ON public.%I (symbol, timedeal)', t || '_symbol_idx', t);
        EXCEPTION WHEN others THEN
            RAISE NOTICE 'Индекс по тикеру для % не создан: %', t, SQLERRM;
        END;
        BEGIN
            EXECUTE format('CREATE INDEX IF NOT EXISTS %I ON public.%I (orderno)', t || '_orderno_idx', t);
        EXCEPTION WHEN others THEN
            RAISE NOTICE 'Индекс по заявке для % не создан: %', t, SQLERRM;
        END;
    END LOOP;
END $$;

-- История изменений заявок (ORDERS), денежных позиций (POSITIONS) и позиций по инструментам (FIRM_HOLDING_TOTAL):
-- новая строка пишется только если содержимое изменилось.
CREATE TABLE IF NOT EXISTS public.atentis_table_rows (
    id            bigserial   PRIMARY KEY,
    slot_id       text        NOT NULL,   -- MICEX / FORTS
    table_name    text        NOT NULL,   -- ORDERS / POSITIONS / FIRM_HOLDING_TOTAL
    row_key       text        NOT NULL,
    row_hash      text        NOT NULL,
    data          jsonb       NOT NULL,
    collected_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT atentis_table_rows_uk UNIQUE (slot_id, table_name, row_key, row_hash)
);
CREATE INDEX IF NOT EXISTS atentis_table_rows_key_idx
    ON public.atentis_table_rows (slot_id, table_name, row_key, collected_at DESC);

CREATE OR REPLACE VIEW public.v_atentis_table_rows_latest AS
SELECT DISTINCT ON (slot_id, table_name, row_key)
       slot_id, table_name, row_key, data, collected_at
FROM   public.atentis_table_rows
ORDER  BY slot_id, table_name, row_key, collected_at DESC, id DESC;

-- Справочник для расчёта финреза пар «акция - фьючерс» (в прежнем приложении это были файлы tickers.txt и counts.txt).
-- Приложением НЕ заполняется и не изменяется: это ваши данные, значения ниже - исходные из прежнего приложения.
-- fut_ticker - базовый тикер фьючерса БЕЗ срока (в прежнем приложении к нему добавлялся срок, например SBER -> SBER-12.25).
CREATE TABLE IF NOT EXISTS public.atentis_instrument_pairs (
    spot_symbol           text        PRIMARY KEY,   -- тикер акции на MICEX (SecCode)
    fut_ticker            text        NOT NULL,      -- базовый тикер фьючерса на FORTS
    spot_qty_per_contract integer     NOT NULL,      -- сколько лотов акции приходится на 1 контракт (counts)
    note                  text,
    updated_at            timestamptz NOT NULL DEFAULT now()
);

INSERT INTO public.atentis_instrument_pairs (spot_symbol, fut_ticker, spot_qty_per_contract) VALUES
    ('ABIO', 'ISKJ', 1),
    ('AFKS', 'AFKS', 10),
    ('AFLT', 'AFLT', 10),
    ('ALRS', 'ALRS', 10),
    ('ASTR', 'ASTR', 1),
    ('BANE', 'BANE', 1),
    ('BELU', 'BELUGA', 1),
    ('BSPB', 'BSPB', 1),
    ('CBOM', 'CBOM', 10),
    ('CHMF', 'CHMF', 100),
    ('FEES', 'FEES', 10),
    ('FESH', 'FESH', 10),
    ('FLOT', 'FLOT', 10),
    ('GAZP', 'GAZR', 10),
    ('GMKN', 'GMKN', 1),
    ('HYDR', 'HYDR', 10),
    ('IRAO', 'IRAO', 100),
    ('KMAZ', 'KMAZ', 1),
    ('LEAS', 'LEAS', 1),
    ('LKOH', 'LKOH', 10),
    ('MAGN', 'MAGN', 100),
    ('MGNT', 'MGNT', 1),
    ('MOEX', 'MOEX', 10),
    ('MTLR', 'MTLR', 100),
    ('MTSS', 'MTSI', 10),
    ('MVID', 'MVID', 10),
    ('NLMK', 'NLMK', 10),
    ('NVTK', 'NOTK', 100),
    ('PHOR', 'PHOR', 1),
    ('PIKK', 'PIKK', 10),
    ('PLZL', 'PLZL', 10),
    ('POSI', 'POSI', 1),
    ('RASP', 'RASP', 1),
    ('RNFT', 'RNFT', 10),
    ('ROSN', 'ROSN', 100),
    ('RTKM', 'RTKM', 10),
    ('RUAL', 'RUAL', 10),
    ('SBERP', 'SBPR', 100),
    ('SBER', 'SBRF', 100),
    ('SFIN', 'SFIN', 10),
    ('SGZH', 'SGZH', 10),
    ('SIBN', 'SIBN', 10),
    ('SMLT', 'SMLT', 1),
    ('SNGSP', 'SNGP', 100),
    ('SNGS', 'SNGR', 10),
    ('SOFL', 'SOFL', 1),
    ('SPBE', 'SPBE', 1),
    ('SVCB', 'SVCB', 1),
    ('TATNP', 'TATP', 10),
    ('TATN', 'TATN', 100),
    ('TRNFP', 'TRNF', 1),
    ('T', 'T', 1),
    ('VKCO', 'VKCO', 10),
    ('VTBR', 'VTBR', 100),
    ('WUSH', 'WUSH', 10),
    ('X5', 'X5', 10),
    ('YDEX', 'YDEX', 1)
ON CONFLICT (spot_symbol) DO NOTHING;
