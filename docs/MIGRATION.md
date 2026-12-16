# Переезд из AtentisConnector

## Что куда переехало

| Было (`AtentisConnector`) | Стало (`AtentisServer`) |
|---|---|
| Окно ввода логина/пароля, `settings.json` | «Панель управления» (Avalonia): логин, адрес, порт и пароль Atentis по каждому рынку, параметры БД. Всё, кроме паролей Atentis, хранится в `%ProgramData%\AtentisServer\appsettings.local.json`; пароли Atentis — только в памяти службы |
| Слоты `MICEXSlot`, `FORTSSlot` | `Collector:Slots` — `MICEX`/`SPOT`, `FORTS`/`FUT` (имя слота пишется в `slot_id`, рынок — в `market`) |
| SQLite `C:\AtentisData\database\Database.db`, CSV | PostgreSQL, схема `atentis` |
| `atentis_trades` / `trades(TradeNo, OrderNo, TimeDeal, Symbol, SecSymbol, Price, Quantity, …)` | **база `analytics`**: `atentis_trade_micex` (фондовый рынок) и `atentis_trade_forts` (срочный) с теми же колонками и порядком (`tradeno, orderno, timedeal, symbol, secsymbol, price, quantity, commission, clearingcom, exchangecom, side, type`) + `value`, `accountno`, `trade_time_utc` |
| `securities(DateTime, Symbol, Bid, …)` | **база `atentis`**: `atentis.quotes` (включено по умолчанию) |
| CSV ORDERS/POSITIONS/FIRM_HOLDING_TOTAL | **база `analytics`**: `atentis_table_rows` (jsonb, история изменений) и вид `v_atentis_table_rows_latest` |
| `tickers.txt`, `counts.txt` (пары акция-фьючерс для финреза) | **база `analytics`**: `atentis_instrument_pairs` (исходные значения перенесены; фьючерс — базовый тикер без срока) |
| «Финрез», пары спот/фьючерс, `tickers.txt`, `counts.txt` | **удалено** — считать отдельно по данным PostgreSQL |

**Важно:** в старых SQLite/SQL Server/ClickHouse в колонку `Price` попадал объём (`VALUE`), в PostgreSQL — цена (`PRICE`);
в новой схеме обе величины хранятся раздельно: `price` и `value`.

## Перенос накопленных данных (по желанию)

Исторические данные старой версии в новую БД автоматически не переносятся: в SQLite они хранились с другой семантикой
цены (см. выше) и без `account`. Если нужно — загрузить сделки можно скриптом по номерам сделок (`TradeNo` старой базы =
`real_trade_no`); при необходимости договоримся, как трактовать `Price`. Сами сделки всё равно заново соберутся
с сервера Atentis при первом запуске (таблица `TRADES` содержит сделки текущей торговой сессии).

## Как отозвать доступ Claude к старому репозиторию и сохранить его «для истории»

Старый репозиторий не изменялся: доступ к нему был только на чтение.

1. **Отозвать доступ приложения** — GitHub → *Settings* → *Applications* → вкладка **Installed GitHub Apps** → **Claude**
   → **Configure** → в блоке *Repository access* убрать `AtentisConnector` из списка выбранных репозиториев (оставить
   `AtentisServer`) → **Save**. Или, если приложение больше не нужно, удалить его целиком (*Uninstall*).
   Прямая ссылка для личного аккаунта: https://github.com/settings/installations
2. Для организации — то же через *Organization settings → Installed GitHub Apps → Claude → Configure*.
3. Если вы также авторизовали Claude как OAuth-приложение: *Settings → Applications → Authorized OAuth Apps → Claude → Revoke*.
4. В интерфейсе Claude: *Settings → Connectors* (GitHub) — можно временно отключить интеграцию.
5. **Сохранить репозиторий для истории**: `AtentisConnector` → *Settings* → *General* → *Danger Zone* →
   **Archive this repository**. Репозиторий станет доступным только для чтения всем (включая вас) — никто, включая будущие
   сессии, не сможет случайно изменить его; архивацию можно снять обратно.
6. В README старого репозитория (до архивации) удобно добавить строку «Проект перенесён в grigorievfinance/AtentisServer».
   Я этого **не делал** — вы просили не менять старый репозиторий.
7. Проверить, что доступа нет: *Settings → Applications → Claude → Configure* — в списке только нужные репозитории.

**История репозитория содержит пароли** (см. [SECURITY.md](SECURITY.md)): архивация их не скрывает. Смените пароли; если
репозиторий публичный — рассмотрите перевод в приватный (*Change visibility → Private*) или чистку истории (`git filter-repo`).
