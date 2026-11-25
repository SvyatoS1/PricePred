# Факти про інтеграцію PricePred з Odoo Community

Зібрано 2026-11-25 за станом робочого дерева гілки `feature/dynamics-sync-and-admin`; **оновлено того ж дня** після трьох змін: значення за замовчуванням для пароля БД Odoo в compose, налаштування контейнера `app` для Odoo і гардрейли на цінах, імпортованих з ERP (розділи 1.2, 2.3, 4, 5.3, 7.2, 8.1, 10, «Невідповідності»).

**Головне, що треба знати перед редагуванням записки**

1. **Перехід на Odoo ще не закомічений.** Останній коміт — `1d8bac1` (2026-11-11). Уся робота з Odoo лежить у робочому дереві (`git status`: перейменовані файли, нові `src/Infrastructure/Erp/Odoo/`, `docker/odoo/`, `tests/.../OdooClientTests.cs`). Відповідь на п. 15.2 — «коміту ще немає».
2. **Інтерфейс у коді ніколи не називався `IDynamics365Client`.** Було `IDynamicsClient` (з коміту `369f8ef`, 2026-10-03), тепер `IErpClient`. Dynamics-реалізація (`DynamicsRetailClient`) лишилася в коді як третій режим.
3. **З Odoo реалізовано лише ціни:** читання `list_price` і запис `list_price`. Номенклатура, собівартість, історія продажів, залишки з Odoo **не імпортуються** (див. розділ 4).
4. **Інтеграцію перевірено наживо один раз (2026-11-22) вручну**, а не автоматизованим тестом. Автоматизовані тести клієнта Odoo працюють із підробленим `HttpMessageHandler`.
5. **Гардрейли тепер діють і на ціни з ERP** (2026-11-25): ціна з Odoo поза правилами товару обрізається до дозволеного інтервалу, записується з джерелом `GuardrailSystem` і відправляється назад в Odoo (розділ 5.3). Перевірено наживо в контейнері.

Позначки: **НЕ РЕАЛІЗОВАНО**, **ЧАСТКОВО**, **НЕ ВИМІРЮВАЛОСЯ** — як у завданні.

---

## 1. Версія та розгортання Odoo

**1.1. Версія.** Odoo **19.0**.
- Образ: `docker-compose.yml:75` → `image: odoo:19.0`.
- Запущений сервер: `docker compose --profile erp exec odoo odoo --version` → `Odoo Server 19.0-20261112`; `/web/webclient/version_info` → `server_serie: "19.0"`.
- Вимога версії записана в README (`README.md:163`: «External JSON-2 API (Odoo 19+)») і в `OdooOptions.cs:5-7`. Код не перевіряє версію сервера під час роботи.

**1.2. Розгортання.**
- Окремий контейнер `odoo` (`docker-compose.yml:73-86`) і **власна БД Odoo** — окремий контейнер `odoo-db` з `postgres:16` (`docker-compose.yml:58-71`). БД Odoo не спільна з БД PricePred (`timescale/timescaledb:2.30.2-pg16`, сервіс `db`).
- Обидва сервіси під профілем `erp` (`profiles: ["erp"]`): запуск `docker compose --profile erp up -d`.
- Порти: Odoo публікується лише на localhost: `127.0.0.1:${ODOO_HOST_PORT:-8069}:8069` (`docker-compose.yml:84`). `odoo-db` назовні **не публікується**. PricePred-db — `127.0.0.1:5433`.
- Мережа: власної мережі немає, усі сервіси в мережі compose за замовчуванням (`docker compose config` показує лише `networks: default`). Контейнер `odoo` бачить БД за іменем `odoo-db` (змінна `HOST: odoo-db`, `docker-compose.yml:80`).
- Томи: `odoo-db` (дані Postgres), `odoo-data` (`/var/lib/odoo`, `docker-compose.yml:86,91-92`).
- Пароль БД Odoo: `ODOO_DB_PASSWORD` з `.env` (шаблон — `.env.example`).
- База даних Odoo `pricepred_erp` **не створюється compose-файлом**: її ініціалізують вручну (команда в `README.md:177`: `odoo -d pricepred_erp -i sale_management --without-demo=all --stop-after-init --no-http`, близько 2 хв).
- **Контейнер `app` налаштовується на Odoo змінними `.env`** (`docker-compose.yml`, сервіс `app`, блок `Erp__*`): `Erp__Mode: ${ERP_MODE:-Mock}`, `Erp__Odoo__BaseUrl: ${ODOO_APP_URL:-http://odoo:8069}` (за іменем сервісу в мережі compose), `Erp__Odoo__Database: ${ODOO_DB:-pricepred_erp}`, `Erp__Odoo__ApiKey: ${ODOO_API_KEY:-}`. Без `ERP_MODE` контейнер працює з імітацією, як раніше; з `ERP_MODE=Odoo` і без ключа застосунок не стартує й називає відсутній параметр (`OdooOptions.Validate`). Перевірено 2026-11-25: контейнер у режимі Odoo прочитав 1916 цін і записав виправлену ціну в Odoo (розділ 5.3).
- **Пароль БД Odoo має значення за замовчуванням:** `${ODOO_DB_PASSWORD:-odoo-local-only}`. Раніше було `${ODOO_DB_PASSWORD:?…}`, і через те, що compose підставляє змінні для всіх сервісів, навіть вимкнених профілем, звичайний `docker compose up` без цієї змінної падав. Перевірка після виправлення: `docker compose --env-file <файл без змінних Odoo> config -q` → код виходу 0. Значення за замовчуванням безпечне лише тому, що `odoo-db` не публікує порт назовні; задавати `ODOO_DB_PASSWORD` у `.env` однаково радять коментар у compose і README.

**1.3. Як дані потрапляють в Odoo.**
- Скрипт `docker/odoo/seed_odoo.py` (стандартна бібліотека Python). Він читає каталог PricePred із БД через `docker compose exec db psql … COPY (SELECT "ExternalId","Name","Category","Cost","CurrentPrice" FROM "Products" WHERE "ExternalId" IS NOT NULL AND "IsActive")` (`seed_odoo.py:42-53`) і створює в Odoo `product.template` пачками по 200 (`BATCH = 200`, `seed_odoo.py:22`).
- Поля, що записуються (`seed_odoo.py:65-86`): `default_code` = `ExternalId`, `name`, `list_price` = `CurrentPrice`, `standard_price` = `Cost`, `type = "consu"`, `description = "Category: …"`. Існуючі `default_code` пропускаються, тож скрипт можна запускати повторно.
- Прогін 2026-11-22: «Created 1916 products». Перевірка сьогодні: `product.template/search_count` → **1916**.
- Скрипт **не завантажує** ні продажі, ні залишки, ні конкурентів. Імпорту набору Olist безпосередньо в Odoo **НЕ РЕАЛІЗОВАНО**.
- Набір Olist потрапляє в **PricePred**, а не в Odoo: `src/Infrastructure/Seeding/OlistSeeder.cs` читає `ml/data/processed/products.csv`, `sales_monthly.csv`, `competitor_prices.csv`. Стан БД PricePred зараз: 1916 товарів, 19 120 записів `SalesRecords`, 62 957 `CompetitorPrices` (з них у CSV 57 285; решту додала імітація збору конкурентів).
- Напрям потоку каталогу: **PricePred → Odoo** (скрипт `seed_odoo.py`), а не навпаки.

**1.4. Модулі Odoo.**
- Код вимагає тільки модель `product.template` (модуль `product`) і саму JSON-2 кінцеву точку (модуль `rpc`; у трасуванні помилки — `odoo/addons/rpc/controllers/json2.py`).
- Фактично встановлено 56 модулів (запит `ir.module.module`, `state = installed`). Застосунки: `sale_management`, `account`, `mail`. Присутні `product`, `sale`, `rpc`.
- **Не встановлено:** `stock`, `point_of_sale`. Тому в базі Odoo немає ні залишків, ні POS-замовлень.
- `sale_management` я вибрав під час розгортання, щоб Odoo виглядав як магазин; код від нього не залежить.

---

## 2. Протокол і автентифікація

**2.1. API.** **JSON-2 API** (`/json/2/...`), не XML-RPC і не `/jsonrpc`. Власного REST-модуля немає.
- Шаблон: `POST {BaseUrl}/json/2/product.template/{method}` (`OdooClient.cs:97-124`, рядок URL ~100).
- Використовуються два методи моделі `product.template`: `search_read` (`OdooClient.cs:72`) і `write` (`OdooClient.cs:60`).
- Тіло — JSON, передається рядком із `Content-Length` (`OdooClient.cs:104-107`). Причина: потоковий (`chunked`) JSON-запит .NET `JsonContent` призводив до зависання викликів до тайм-ауту на реальному Odoo (знайдено 2026-11-22; регресійний тест `Requests_DeclareTheirLength_SoOdooIsNotSentAChunkedBody`).
- Старі XML-RPC / JSON-RPC (`/xmlrpc/2`, `/jsonrpc`) **не використовуються**. Документація Odoo 19 (за результатами пошуку, не з репозиторію) вважає їх застарілими на користь JSON-2.

**2.2. Автентифікація.**
- **API-ключ як Bearer-токен:** `Authorization: Bearer <ключ>` (`OdooClient.cs:108`) і заголовок бази `X-Odoo-Database: <база>` (`OdooClient.cs:109`). Ні `authenticate`/`uid`, ні сесійних cookie, ні логіна з паролем немає.
- Користувач Odoo: ключ створює `docker/odoo/create_api_key.sh` для користувача `base.user_admin` (адміністратор Odoo, усі групи доступу), виклик `res.users.apikeys._generate(None, 'pricepred-sync', <термін 90 днів за замовчуванням>)`. Ключ діє від імені цього користувача.
- Окремого інтеграційного користувача з мінімальними правами **НЕ СТВОРЕНО**; README (`README.md:189-191`) лише рекомендує його створити.

**2.3. Облікові дані.**
- Ключі конфігурації (`OdooOptions.cs:14-22`): `Erp:Odoo:BaseUrl`, `Erp:Odoo:Database`, `Erp:Odoo:ApiKey`, `Erp:Odoo:Timeout` (за замовчуванням 30 с). Режим: `Erp:Mode` = `Mock | Odoo | DynamicsRetail`.
- `src/Web/appsettings.json:23-41` містить блок `Erp` з порожніми `BaseUrl` і `Database` для Odoo; **ключа `ApiKey` у файлі немає**, його задають змінною середовища `Erp__Odoo__ApiKey` (`OdooOptions.cs:19`, `README.md:166`).
- User-secrets **не налаштовано** (у `PricePred.Web.csproj` немає `UserSecretsId`).
- Для скриптів `docker/odoo/*`: змінні `ODOO_URL`, `ODOO_DB`, `ODOO_API_KEY`; для compose: `ODOO_DB_PASSWORD`, `ODOO_HOST_PORT`, а для контейнера `app` — `ERP_MODE`, `ODOO_API_KEY`, `ODOO_DB`, `ODOO_APP_URL` (шаблон — `.env.example`).
- Валідація під час старту: `OdooOptions.Validate()` (`OdooOptions.cs:25-37`) називає всі відсутні параметри; викликається з `DependencyInjection.cs:178`.

**2.4. Клієнт у C#.** Власний клас `OdooClient` (`src/Infrastructure/Erp/Odoo/OdooClient.cs`) поверх `HttpClient` через `IHttpClientFactory` (іменований клієнт `"odoo"`). **NuGet-пакета для Odoo RPC немає.** Із `Directory.Packages.props` задіяно лише `Microsoft.Extensions.Http` 8.0.1 (для `IHttpClientFactory`). Polly та `Microsoft.Extensions.Http.Resilience` у проєкті **не використовуються** (пошук по `src`, `tests`, `Directory.Packages.props` нічого не дав).

**2.5. Транспорт.** У поточному розгортанні — **HTTP без TLS**: `http://localhost:8069`. Контейнер Odoo не має зворотного проксі. `OdooOptions.Validate` дозволяє і `http`, і `https` (`OdooOptions.cs:29-31`), тобто HTTPS не вимагається. Для Dynamics-клієнта, навпаки, вимагається `https` (`DynamicsRetailOptions.cs`).

---

## 3. Архітектура клієнта (шари Clean Architecture)

**3.1. Інтерфейс.** `IErpClient`, шар **Application**, файл `src/Application/Common/Interfaces/IErpClient.cs:10-16`:

```csharp
public interface IErpClient
{
    Task<IEnumerable<ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds);
    Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice);
}
```

DTO: `ErpPriceDto(string ExternalProductId, decimal Price)` (`src/Application/Common/Models/ErpPriceDto.cs`). Виняток: `ErpSyncException(string message, bool isTransient, Exception? inner)` з властивістю `IsTransient` (`src/Application/Common/Exceptions/ErpSyncException.cs`).

**3.2. Реалізації та реєстрація (Infrastructure).** Вибір за `Erp:Mode` у `DependencyInjection.cs:143-191` (метод `AddErp`):

| Режим | Клас | Файл | Реєстрація |
|---|---|---|---|
| `Mock` | `MockErpClient` | `src/Infrastructure/Erp/MockErpClient.cs` | `DependencyInjection.cs:162-174` |
| `Odoo` | `OdooClient` (internal sealed) | `src/Infrastructure/Erp/Odoo/OdooClient.cs` | `DependencyInjection.cs:176-182`: `AddHttpClient("odoo", Timeout)` + `AddSingleton<IErpClient, OdooClient>` |
| `DynamicsRetail` | `DynamicsRetailClient` + `DynamicsTokenProvider` | `src/Infrastructure/Dynamics/` | `DependencyInjection.cs:183-190` |

Невідомий режим → `NotSupportedException` (`DependencyInjection.cs:192-195`). Налаштування: `ErpOptions` (`src/Infrastructure/Erp/ErpOptions.cs`), `OdooOptions`, `ErpSyncOptions` (`src/Application/Dynamics/ErpSyncOptions.cs`). Спільна обробка HTTP-помилок: `ErpHttp` (`src/Infrastructure/Erp/ErpHttp.cs`).

**3.3. Завдання Hangfire** (реєстрація — `DependencyInjection.cs:216-235`, метод `ScheduleRecurringJobs`):

| Завдання (клас, id) | Розклад | Звідки розклад |
|---|---|---|
| `DynamicsPriceImportJob`, `dynamics-price-import` | за замовчуванням `30 * * * *` (щогодини о :30 UTC) | `Erp:ImportCron` (`ErpOptions.cs:20`; `appsettings.json:25`) |
| `DynamicsPushJob`, `dynamics-price-push` | щохвилини (`Cron.Minutely()`) | жорстко в коді (`DependencyInjection.cs:225`); додатково ставиться в чергу одразу після рішення менеджера (`PricePushTriggers.cs`) |
| `PriceRecalculationJob`, `daily-price-recalculation` | `Cron.Daily(hour)`, за замовчуванням 03:00 UTC | `Pricing:RecalculationHourUtc` |
| `CompetitorPriceScraperJob`, `competitor-price-scraper` | за замовчуванням `0 */12 * * *` | `CompetitorPrices:Cron` |

- `PriceRecalculationJob` **спершу виконує імпорт цін з ERP** (`PriceRecalculationJob.cs:23-25`), потім перерахунок. Збій імпорту не зупиняє перерахунок: система працює на останніх відомих цінах (`PriceRecalculationJob.cs:62-70`).
- Атрибути: імпорт і доставка — `[DisableConcurrentExecution]` (30 і 10 хв) та `[AutomaticRetry(Attempts = 0)]` (`DynamicsPriceImportJob.cs:9-10`, `DynamicsPushJob.cs:11-12`). Тобто Hangfire сам нічого не повторює; повтор — це наступний запуск за розкладом.
- Імена класів і id завдань (`dynamics-…`) залишилися старими; перейменування id залишило б у сховищі Hangfire осиротілі записи.

**3.4. Коли відбувається синхронізація.** В обох випадках:
- за розкладом (таблиця вище);
- на запит адміністратора: `POST /api/admin/jobs/dynamics-import`, `POST /api/admin/jobs/dynamics-push` (`AdminJobsController.cs:24-28`, лише роль `Administrator`) і кнопка «Trigger» у панелі `/hangfire` (`Program.cs:232-240`; вбудована можливість Hangfire Dashboard, окремого коду немає);
- **у дашборді (Blazor) кнопки «Синхронізувати зараз» немає.** Єдина кнопка — «Повторити передачу» для цін зі статусом `Failed` (`SyncStatusBar.razor:44`, викликає `POST /api/dynamics/pushes/retry-failed`, `DynamicsController.cs:21`).

---

## 4. Імпорт даних з Odoo

Фактично імпортується **один потік — ціни**. Реалізація: `ImportDynamicsPricesUseCase` (`src/Application/Dynamics/ImportDynamicsPricesUseCase.cs:19-89`) і `OdooClient.GetActivePricesAsync` (`OdooClient.cs:30-45`).

Запит до Odoo (`OdooClient.cs:70-95`, виклик у рядках 72-76):
- модель `product.template`, метод **`search_read`**;
- домен `[["default_code","in",[<ExternalId…>]]]` (у запиті на запис — `"="`);
- поля `["default_code","list_price"]`;
- пагінації Odoo (`limit/offset`) **немає**; партії формує use case: `linked.Chunk(ErpSyncOptions.ImportBatchSize)`, за замовчуванням **100** товарів на запит (`ImportDynamicsPricesUseCase.cs:26`, `ErpSyncOptions.cs:10`);
- `active_test` за замовчуванням: архівні товари Odoo не повертаються, тож для PricePred вони «без ціни» (`Missing`).

**4.1. Номенклатура.** **НЕ РЕАЛІЗОВАНО.** Каталог PricePred не читається з Odoo (`product.product`/`product.template` ні `name`, ні `categ_id`, ні `active`). Каталог береться з CSV (`OlistSeeder`) і *пишеться в Odoo* скриптом `seed_odoo.py`.

**4.2. Собівартість (`standard_price`).** **НЕ РЕАЛІЗОВАНО** як імпорт. `Products.Cost` береться з CSV (`OlistSeeder.cs`, поле `cost`). `standard_price` Odoo лише *заповнюється* скриптом `seed_odoo.py` з `Products.Cost`; назад у PricePred не читається. Це важливо: відомо, що реальні собівартості ще не підставлено (залишок у плані проєкту).

**4.3. Історія продажів.** **НЕ РЕАЛІЗОВАНО.** Ні `sale.order.line`, ні `pos.order.line`, ні `stock.move`, ні `account.move.line` код не читає. `SalesRecords` (19 120 рядків) завантажено з Olist CSV. У Odoo продажів немає взагалі (замовлень там ніхто не створював).

**4.4. Залишки (`stock_level`).** **НЕ РЕАЛІЗОВАНО.** Модуль `stock` в Odoo не встановлено, `stock.quant`/`qty_available` не читаються. Ознака `stock_level` у виробничому контурі — **оцінка**: `StockProxy.Estimate(trailingMonthlyDemand)` = ceil(середньомісячний попит × 2) + 2 (`src/Application/Pricing/StockProxy.cs:14-24`), яку рахує `ProductSignalsProvider` із продажів за три повні місяці (`ProductSignalsProvider.cs:12,84-88`). Коментар у `StockProxy.cs:4` досі каже «until inventory is read from Dynamics 365».

**4.5. Інкрементальність.** Імпорт **повний, не інкрементальний**: щоразу читаються ціни всіх товарів з непорожнім `ExternalId` (`ProductRepository.cs:17-22`, `GetLinkedPricesAsync`; сюди входять і неактивні товари). Фільтра за `write_date` немає. Зміну ціни фіксує порівняння з поточною (`ImportDynamicsPricesUseCase.cs:65-66`), ціни округлюються до 4 знаків.

**4.6. Зіставлення.** `Products.ExternalId` = **внутрішня референція Odoo `default_code`** (`OdooClient.cs:9-13` у коментарі; `IErpClient.cs:6-7`).
- Колонка `varchar(100)`, унікальний частковий індекс `WHERE "ExternalId" IS NOT NULL` (`EntityConfigurations.cs:22,35`).
- Збіг точний, з урахуванням регістру (`StringComparer.Ordinal`, `OdooClient.cs:33`).
- Якщо один `default_code` мають кілька товарів Odoo, **читання пропускає його** (`OdooClient.cs:40-42`), а запис завершується постійною помилкою (`OdooClient.cs:55-58`). Нуль збігів при записі — теж постійна помилка (`OdooClient.cs:53-54`).
- Коментар у `Product.cs:7` досі каже «Product identifier in Dynamics 365 Commerce».
- Для режиму Dynamics ExternalId = числовий id запису товару Commerce; хеші Olist там не працюють.
- **Категорії не зіставляються**: категорія лише копіюється в `description` товару Odoo при початковому завантаженні.

---

## 5. Експорт затверджених цін в Odoo

**5.1. Куди пишеться.** `write` у `list_price` моделі **`product.template`** (`OdooClient.cs:60-65`):

```json
POST /json/2/product.template/write
{"ids":[<id>],"vals":{"list_price":37.00}}
```

Перед записом виконується `search_read` за `default_code`, щоб знайти `id` (`OdooClient.cs:52`). Прайс-листи (`product.pricelist.item`) **не використовуються**. Ціна округлюється до 2 знаків (`PriceDecimals = 2`, `OdooClient.cs:28,63`); у PricePred ціна має 4 знаки (`numeric(18,4)`), але рішення проходять через крок гардрейлів до копійок. Валюта — валюта компанії Odoo; код її не перевіряє.

**5.2. Коли.** Не синхронно в запиті менеджера, а через чергу вихідних повідомлень (outbox):
1. `ConfirmRecommendationUseCase` (`ConfirmRecommendationUseCase.cs:68-78`) або `OverrideRecommendationUseCase` після перевірки гардрейлів передає в репозиторій `PushToExternalId` (лише якщо в товару є `ExternalId` і ціна справді змінилась, `ConfirmRecommendationUseCase.cs:98`).
2. В **одній транзакції** з рішенням (оновлення `Products.CurrentPrice`, рядок `AuditLog`) створюється `PricePushes` зі статусом `Pending` (`PriceRecommendationRepository.cs:127-150`). Попередній недоставлений запис того ж товару стає `Superseded`.
3. `IPricePushTrigger.RequestDelivery()` ставить `DynamicsPushJob` у чергу Hangfire негайно (`PricePushTriggers.cs`), резервно — щохвилини.
4. Пакет до 200 записів за запуск (`PushBatchSize`), по одному, послідовно, не довше 5 хв (`MaxRunDuration`); кожен запис «захоплюється» (claim) на 3 хв перед відправленням (`PushPendingPricesUseCase.cs:46-53`).

**5.3. Ідемпотентність і конфлікти.**
- Запис абсолютний (`list_price = значення`), тож повтор безпечний. Дубль-запис у черзі унеможливлює унікальний індекс `UX_PricePushes_Unsettled` (не більше одного `Pending`/`Failed` на товар, `EntityConfigurations.cs:163`). Два одночасні запуски не відправляють один запис двічі завдяки `TryClaimAsync`.
- **Перевірки поточної ціни Odoo перед записом немає** (немає optimistic lock): `OdooClient.PushRecommendedPriceAsync` лише знаходить `id` і пише. Якщо менеджер вручну змінив ціну в Odoo між імпортами, наступна доставка її **перезапише**.
- У зворотний бік: ручну зміну ціни в Odoo наступний імпорт приймає як нову ціну в PricePred (рядок `AuditLog` із `Source = Dynamics`), **окрім** випадків, коли для товару є недоставлена ціна або ціну доставлено менш ніж 2 год тому (`PushSettleWindow`, `ErpSyncOptions.cs:26`; `ProductRepository.cs:24-52`). Вікно придумане для Dynamics (канали Commerce бачать зміну із запізненням) і для Odoo необов'язкове, але діє.
- **Гардрейли на імпорті (з 2026-11-25).** Кожна змінена ціна з ERP проходить `IPriceGuardrailService.Validate(product, ціна ERP, поточна ціна)` (`ImportDynamicsPricesUseCase.cs`). У межах правил — застосовується як є, джерело аудиту `Dynamics`. Поза правилами (маржа, макс. зміна, коридор цін; при суперечливих правилах перемагає мінімальна маржа) — у **тій самій транзакції** записується обрізана ціна з джерелом `GuardrailSystem` і створюється `PricePushes` (`Pending`) з цією ціною, щоб повернути ERP у межі правил (`ProductRepository.TryApplyExternalPriceAsync`). Якщо обрізана ціна дорівнює поточній, ставиться лише відправлення (без рядка аудиту, бо ціна не змінилась). Оновлення відбувається лише за тієї версії правил, з якою перевіряли (`RulesVersion`), інакше товар пропускається до наступного імпорту. Після запуску з виправленнями доставка запускається негайно (`IPricePushTrigger`).
- Що бачить користувач: лічильник `DynamicsSyncRuns.Adjusted` і приклади `AdjustmentDetails` (до 10 штук, «референція: ERP стара → застосована (причина)»), банер на смузі синхронізації «Ціни з Odoo, що порушували правила товару, скориговано: N», попередження в журналі завдання, поля `LastImportAdjusted`/`LastImportAdjustmentDetails` у `GET /api/dynamics/status`.
- Жива перевірка 2026-11-25 (контейнер `app` у режимі Odoo): в Odoo для товару `001b72df…` (поточна 36,20, ліміт зміни 10 %, MaxPrice 43,74) поставлено 45,00 → імпорт записав 39,82 з джерелом `GuardrailSystem`, ціна 39,82 доставлена в Odoo за ≈ 1 с (`PricePushes` `Succeeded`, Odoo `list_price = 39.82`), наступні імпорти виправлень не знайшли. Повідомлення в журналі: `001b72dfd63e9833e8c02742adf472e3: ERP 45.00 -> 39.82 (Max price change exceeded; Price outside allowed range)`.

**5.4. Зворотний потік.** Вебхуків, автоматизованих дій (`base.automation`) і `ir.cron` в Odoo **немає** (власного модуля немає, розділ 6). Інтеграція двостороння лише в тому сенсі, що PricePred **сам опитує Odoo** (імпорт за розкладом, щогодини за замовчуванням) і **сам пише** ціни. Odoo ніколи не повідомляє PricePred; затримка зміни ціни в Odoo до моменту, коли її побачить PricePred, — до години (або до ручного запуску імпорту).

---

## 6. Власний модуль Odoo (addon)

**6.1.** **НЕ РЕАЛІЗОВАНО.** У репозиторії немає модуля Odoo (`__manifest__.py` відсутній; усі файли про Odoo: `docker/odoo/create_api_key.sh`, `docker/odoo/seed_odoo.py`, код у `src/Infrastructure/Erp/Odoo/`, тест, `docker-compose.yml`, README).

**6.2.** **НЕ РЕАЛІЗОВАНО:** жодних нових полів (рекомендована ціна, статус, SHAP), представлень, кнопок, cron чи контролерів в Odoo. Рекомендації, SHAP і рішення живуть лише в PricePred; в Odoo потрапляє тільки підсумкова `list_price`.

---

## 7. Надійність і помилки (вимога REQ-5)

**7.1. Повтори і тайм-аути** (власний код, **не** Polly і не Hangfire retry):
- **Доставка цін** (`PushPendingPricesUseCase.cs:94-99`): після n-ї невдалої спроби наступна через 2^(n−1) хв: 1, 2, 4, 8 … **не довше `MaxRetryDelay` = 1 год** (`ErpSyncOptions.cs:19`; `appsettings.json:27`). Кількість тимчасових повторів **не обмежена**. Постійна помилка (`IsTransient = false`) → статус `Failed`, чекає на людину.
- **Автоматичний вимикач:** після `MaxConsecutiveFailures` = **3** тимчасових помилок поспіль запуск зупиняється (`PushPendingPricesUseCase.cs:40-44`); те саме в імпорті (`ImportDynamicsPricesUseCase.cs:32-36`).
- **Тайм-аут HTTP:** `Erp:Odoo:Timeout` = **30 с** (`OdooOptions.cs:22`, застосовується в `DependencyInjection.cs:180`). Тайм-аут → тимчасова помилка (`ErpHttp.cs:25-28`).
- **Класифікація HTTP-помилок** (`ErpHttp.cs:35-51`): 408, 429 і 5xx → тимчасова; решта (400, 401, 403, 404…) → постійна. Мережеві помилки (`HttpRequestException`) → тимчасова (`ErpHttp.cs:21-24`). Для Odoo 401 (недійсний ключ) і 404 (хибна база) — постійні, на відміну від Dynamics-клієнта, де 401 вважається тимчасовою (токен міг бути відкликаний).
- **Hangfire:** `AutomaticRetry(Attempts = 0)` для імпорту й доставки; для нічного перерахунку `Attempts = 1` (`PriceRecalculationJob.cs:15`).
- Інші параметри: `PushClaimDuration` 3 хв, `MaxRunDuration` 5 хв, `PushBatchSize` 200, `ImportBatchSize` 100 (`ErpSyncOptions.cs:7-35`).

**7.2. Odoo недоступний або повертає помилку.**
- `Fault` у розумінні XML-RPC тут не існує: JSON-2 повертає HTTP 4xx/5xx з JSON `{name, message, arguments, context, debug}`. Клієнт включає в повідомлення помилки код статусу та перші 300 символів тіла (`ErpHttp.cs:49-50`). Приклад із живої перевірки: `Odoo product.template.search_read request timed out.`
- **Куди пишеться:**
  - імпорт → таблиця `DynamicsSyncRuns` (`Succeeded = false`, поле `Error` до 2000 символів, `Requested/Received/Updated/Skipped/Missing`; `ImportDynamicsPricesUseCase.cs:78-87`);
  - доставка → `PricePushes.LastError` (до 1000 символів), `Attempts`, `NextAttemptAt`;
  - журнал застосунку (`DynamicsPriceImportJob.Log`, `DynamicsPushJob.cs`).
- **У `AuditLog` помилки синхронізації не пишуться**; туди потрапляють лише зміни цін.
- Користувач бачить стан у смузі синхронізації дашборда (`SyncStatusBar.razor`: «Не вдалося отримати ціни з Odoo…», «Не вдалося передати в Odoo цін: N…»). API: `GET /api/dynamics/status`.

**7.3. Робота на останніх даних.** Так.
- Імпорт ніколи не кидає виняток вгору (`ImportDynamicsPricesUseCase.cs:44-50`, перехоплення `catch`, збій партії → товари партії лишаються з останніми цінами).
- Нічний перерахунок після збою імпорту все одно виконується (`PriceRecalculationJob.cs:62-70`).
- Рішення менеджера зберігаються незалежно від Odoo; ціна доставляється, коли Odoo знову доступний (outbox).
- Підтверджено тестами: `DynamicsUnreachable_NothingIsThrown_ProductsKeepTheirPrices_AndTheFailureIsRecorded` (Application) і `DynamicsDown_TheDecisionStands_ThePushWaits_TheImportFailsQuietly_AndThePricesAreTheLastKnownOnes` (Infrastructure, на `MockErpClient` із імітацією збою; не на реальному Odoo).

---

## 8. Модель даних

**8.1.** Перехід на Odoo схему не змінив. Гардрейли на імпорті додали одну міграцію: **`20261125090113_ImportGuardrails`** — у `DynamicsSyncRuns` нові стовпці `Adjusted` (int, за замовчуванням 0) і `AdjustmentDetails` (varchar(2000), nullable), обмеження `CK_DynamicsSyncRuns_Counts` доповнене `"Adjusted" >= 0`. Структури, якими користується синхронізація (усі з'явились раніше, у міграціях `20261025145033_AddDynamicsSync`, `20261025164950_AddPricePushClaim`):
- `Products.ExternalId` (varchar(100), унікальний частковий індекс);
- `PricePushes` (outbox, `Status`: `Pending | Succeeded | Failed | Superseded`);
- `DynamicsSyncRuns` (історія імпортів);
- `AuditLog.Source` з обмеженням `CK_AuditLog_Source IN ('Model','GuardrailSystem','Manager','Dynamics')` (`EntityConfigurations.cs:122`), значення `Dynamics` — це «ціна з ERP» (тепер у UI: «ERP», `Uk.cs`).
- Назви таблиць і значення enum **не перейменовано**, бо це вимагало б міграції й зміни обмеження.
- БД самого Odoo (`pricepred_erp`) окрема, схема керується Odoo.

**8.2. Діаграми рис. 3.7 (ER) і рис. 3.3 (класи).** Джерел діаграм у репозиторії немає (розділ 13.1), тож перевірити нічого. За змістом: ER **не змінюється**; на діаграмі класів `IDynamicsClient`/`DynamicsPriceDto`/`MockDynamicsClient`/`DynamicsSyncException` стали `IErpClient`/`ErpPriceDto`/`MockErpClient`/`ErpSyncException`, з'явився `OdooClient`, `DynamicsRetailClient` лишився.

---

## 9. Інтерфейс адміністратора

Налаштувань інтеграції з Odoo в адмін-панелі **НЕ РЕАЛІЗОВАНО**: ні URL, ні бази, ні ключа, ні розкладу, ні кнопки «Синхронізувати зараз». Усе задається **лише конфігурацією** (`appsettings.json` / змінні середовища `Erp__*`).
- Сторінки адміна: `/admin/products` (правила цін, ідентифікатор в ERP показується лише для читання, `ProductRulesEditor.razor:31`), `/admin/users`, зміна пароля.
- Запуск завдань вручну — лише через API `POST /api/admin/jobs/{recalculate|dynamics-import|dynamics-push}` або панель `/hangfire`.
- Смуга синхронізації (всім ролям) показує назву системи (`ErpOptions.SystemName`: «Odoo» / «Dynamics 365» / «ERP» для імітації), час останнього імпорту і кількість недоставлених цін.

---

## 10. Тести

**10.1. Загальна кількість.** Станом на 2026-11-25:

| Набір | Кількість | Команда |
|---|---|---|
| Domain.UnitTests | 3 | `dotnet test tests/Domain.UnitTests` |
| Application.UnitTests | 297 | `dotnet test tests/Application.UnitTests` |
| Web.UnitTests (bUnit і логіка) | 235 | `dotnet test tests/Web.UnitTests` |
| Infrastructure.IntegrationTests | 316 | `dotnet test tests/Infrastructure.IntegrationTests` (потрібен Docker) |
| **.NET разом** | **851** | усі пройшли (2026-11-25, після гардрейлів на імпорті) |
| Python (pytest, `ml/training/tests`) | **51** зібрано | `ml/.venv/Scripts/python.exe -m pytest ml/training/tests --collect-only -q` — **лише зібрано, не запускалось** |
| **Разом** | **902** | |

Підрахунок xUnit: `dotnet test … --list-tests` дає ті самі числа, що й запуск (теорії рахуються за рядками `InlineData`). Записка стверджує 868; зараз **902**. До цього дня було 887 (868 + 19 тестів `OdooClientTests`, можливе пояснення, яке за репозиторієм не підтвердити); гардрейли на імпорті додали ще 15 (8 Application, 1 Web, 6 Infrastructure).

**10.2. Розподіл за шарами.**

| Шар | Тестів |
|---|---|
| Domain | 3 |
| Application | 297 |
| Infrastructure & Integration | 316 |
| Presentation (Web.UnitTests) | 235: з них **134** у класах bUnit (успадковують `BunitContext`) і 101 — звичайні модульні тести логіки |
| Python | 51 |

«Infrastructure & Integration = 66» у записці **суперечить коду**: зараз 316. Серед цих 316 — інтеграція з Dynamics 365 (OAuth 2.0): `DynamicsRetailClientTests` — 18 тестів. Найбільші класи Infrastructure.IntegrationTests: `RepositoryTests` 24, `DynamicsSyncRepositoryTests` 26, `OdooClientTests` 19, `ManagerApiTests` 19, `DynamicsRetailClientTests` 18, `DashboardPageTests` 18, `ProductSignalsProviderTests` 17, `ConfirmEndpointTests` 14, `AdministrationApiTests` 13, `MockDynamicsClientTests` 11. bUnit-класи (`: BunitContext`) у `Web.UnitTests`, разом **134**: `RecommendationDetailTests` 20, `RecommendationsPageTests` 16, `ShapChartTests` 14, `PriceEditorTests` 14, `AdminUsersPageTests` 13, `ProductRulesEditorTests` 13, `SyncStatusBarTests` 14, `ProductHistoryPageTests` 7, `ConstraintBannerTests` 6, `AdminProductsPageTests` 6, `StatusBadgeTests` 5, `SyncInPagesTests` 4, `RuleHistoryInPageTests` 2. Решта (**101**, без bUnit): `PriceInputTests` 21, `ProductRulesFormTests` 17, `AuthPrincipalTests` 16, `ExplanationViewTests` 13, `UkTests` 6, `ReverseProxySettingsTests` 6, `RevalidatingAuthenticationStateProviderTests` 6, `RecalculationEventsTests` 4, `AdminTextTests` 4, `SignalRRecalculationNotifierTests` 3, `SyncTextTests` 3, `StaleMessageTests` 2. Цифри підраховано за TRX-звітом запуску 2026-11-25 (до гардрейлів на імпорті) плюс нові тести і за наявністю базового класу `BunitContext` у файлах.

**10.3. Тести інтеграції з Odoo.** Клас `OdooClientTests` (`tests/Infrastructure.IntegrationTests/OdooClientTests.cs`), **19 перевірок**, ізоляція — **підроблений `HttpMessageHandler`** (`FakeHandler` + `FakeFactory`); WireMock і Testcontainers із реальним Odoo **не використовуються**. Методи:

- `GetActivePrices_SendsOneAuthenticatedSearchRead_ByInternalReference`
- `Requests_DeclareTheirLength_SoOdooIsNotSentAChunkedBody`
- `GetActivePrices_ReturnsKnownProducts_AndLeavesOutUnknownAndAmbiguousOnes`
- `GetActivePrices_WithNoIds_DoesNotCallOdoo`
- `Push_FindsTheProduct_ThenWritesItsSalesPrice_RoundedToCents`
- `Push_OfAnUnknownProduct_FailsPermanently_WithoutWriting`
- `Push_OfAnAmbiguousReference_FailsPermanently_WithoutWriting`
- `HttpErrors_AreClassified_AsTransientOrPermanent` (теорія, 5 рядків: 401, 403, 404, 429, 503)
- `AnUnreachableServer_IsATransientError`
- `AReplyThatIsNotAList_IsAPermanentError`
- `Options_NameEveryMissingSetting`
- `Options_RejectANonHttpUrl_AndAcceptAValidConfiguration`
- `ErpOptions_NameTheConnectedSystem` (теорія, 3 рядки)

Ще **автоматизованого тесту проти живого Odoo немає** (перевірка 2026-11-22 — ручна, див. 11.1). Логіка синхронізації (імпорт, outbox, backoff, claim, supersede) протестована на `MockErpClient`: `ImportDynamicsPricesUseCaseTests` (18), `PushPendingPricesUseCaseTests` (23), `DynamicsSyncRepositoryTests` (26), `DynamicsSyncFlowTests` (8), `MockDynamicsClientTests` (11; клас так названо, але тестує `MockErpClient`).

**10.4. Сценарії для таблиці тестових випадків** (усі реально покриті):

| № | Дія | Очікуваний результат | Тест |
|---|---|---|---|
| 1 | Автентифікація: клієнт читає ціни двох товарів | Один POST на `/json/2/product.template/search_read` із `Authorization: Bearer <ключ>` і `X-Odoo-Database`; домен `default_code in [...]`, дублі й порожні відкинуто | `GetActivePrices_SendsOneAuthenticatedSearchRead_ByInternalReference` |
| 2 | Імпорт цін: Odoo повертає відомий, дубльований і відсутній `default_code` | У результаті лише однозначний товар зі своєю ціною; невідомі й неоднозначні пропущено (при імпорті — «без ціни») | `GetActivePrices_ReturnsKnownProducts_AndLeavesOutUnknownAndAmbiguousOnes` |
| 3 | Експорт ціни 12,345 | `search_read` за референцією, потім `write` із `list_price` = 12,35 для знайденого `id` | `Push_FindsTheProduct_ThenWritesItsSalesPrice_RoundedToCents` |
| 4 | Експорт ціни для невідомого товару | Постійна помилка, повторів немає, `write` не викликається | `Push_OfAnUnknownProduct_FailsPermanently_WithoutWriting` |
| 5 | Odoo недоступний (мережева помилка) і коди 429/503 / 401/403/404 | Тимчасова помилка (429, 503, мережа) або постійна (401, 403, 404) | `AnUnreachableServer_IsATransientError`, `HttpErrors_AreClassified_AsTransientOrPermanent` |
| 6 | Імпорт при недоступному ERP | Виняток не виходить назовні, товари зберігають останні ціни, збій записано в запуск | `DynamicsUnreachable_NothingIsThrown_ProductsKeepTheirPrices_AndTheFailureIsRecorded` |

| 7 | Імпорт: в ERP ціну підняли на 50 % при ліміті 10 % | Тут застосовано 110 (аудит `GuardrailSystem`), виправлення доставлено в ERP, наступний імпорт нічого не змінює | `AnErpPriceThatBreaksTheRules_IsCorrectedHere_AndTheCorrectionIsWrittenBackToTheErp` (на `MockErpClient` і реальній БД) |

Сценарій «тимчасова помилка доставки → `Pending` з відтермінуванням»: `ATemporaryFailure_StaysPending_WithTheErrorAndABackoff`. Гардрейли на імпорті на рівні use case: `AnErpPriceWithinTheRules_IsAppliedAsItWas_FromTheErp_AgainstTheRulesItWasCheckedWith`, `AnErpPriceAboveTheMaxChange_IsCorrected_RecordedAsTheGuardrails_AndSentBackToTheErp`, `AnErpPriceBelowTheMarginFloor_IsRaisedToWhatTheRulesAllow`, `WhenTheCorrectionIsTheCurrentPrice_OnlyThePushBackIsQueued`, `ContradictoryRules_LetTheMarginFloorWin_LikeEveryOtherPrice`, `ACorrectionTheRepositoryRefuses_IsSkipped_AndNothingIsSent`, `ManyCorrections_AreCountedInFull_ButOnlyAFewAreDescribed`, `AProductWithUnusableRules_IsLeftAlone_AndTheOthersAreStillImported`; на рівні БД: `ApplyExternalPrice_ACorrection_IsAuditedAsTheGuardrails_AndQueuedBackToTheErp_InOneGo`, `…ACorrectionThatKeepsThePrice_QueuesOnlyThePush_WithoutAnAuditRow`, `…RefusesWhenTheRulesChangedAfterTheGuardrailsCheckedThePrice`, `…ACorrectionIsNotQueuedNextToAnUndeliveredDecision`, `…ALaterDecision_SupersedesTheCorrection`.

---

## 11. Вимірювання

**11.1. Час синхронізації з Odoo — НЕ ВИМІРЮВАЛОСЯ систематично.** Скрипта вимірювань немає. Є лише **випадкове спостереження** з ручної перевірки 2026-11-22; це не експеримент і не підходить як результат без повторів:
- Один успішний імпорт 1916 товарів у 20 партіях по ≤ 100: рядок `DynamicsSyncRuns` — початок `2026-11-22 16:36:43.8`, кінець `16:37:26.0` UTC, тобто **≈ 42 с** (`Requested 1916, Received 1916, Updated 0`; запит до БД PricePred: `select … from "DynamicsSyncRuns" order by "StartedAt" desc`).
- Журнал HttpClient у цьому прогоні показав відповіді за **2,07–2,18 с на запит** (перші 25 викликів). Ті самі запити через `curl` із хоста: 1 код — 0,42 с, 10 — 0,48 с, 100 — 0,59 с. Різниця ≈ 1,6 с на запит клієнта .NET не з'ясована (не досліджувалась).
- Умови: Windows 10, Docker Desktop, Odoo 19.0 і PostgreSQL 16 у контейнерах, localhost, 1916 товарів, одна спроба. Запис однієї ціни окремо **не вимірювався**.
- Перші дві спроби того ж дня закінчилися тайм-аутами (партії зависали до 30 с) через `chunked`-тіло запиту; після виправлення (розділ 2.1) проходять. Це видно в `DynamicsSyncRuns` (два рядки з `Succeeded = false`).

**11.2. Е1–Е3.** Підтверджую незалежність від Odoo:
- Пошук `Dynamics|Odoo|ERP|IErpClient` у `ml/training` (без venv) і `benchmarks/` знаходить лише `ml/training/experiments/e2e_dashboard.py` (інтерфейсний скрипт, не експеримент точності моделі). У `benchmarks/timescale_vs_postgres.py` і в конвеєрі навчання (`ml/training/pricepred_ml`) згадок немає. Артефакти моделі в `ml/models` (ONNX, `model_meta.json`, `shap_precomputed.json`) не залежать від ERP.
- Тести продуктивності й точності не звертаються до ERP: `OnnxDemandForecastServiceTests`, `RecalculationEndToEndTests`/`RecalculationPerformanceTests` не містять згадок `Erp`/`Dynamics`; `RecalculateAllPricesUseCase` не викликає `IErpClient`.
- **Застереження:** нічний `PriceRecalculationJob` викликає імпорт цін з ERP перед перерахунком (`PriceRecalculationJob.cs:23-25`). Якщо в записці час «повного перерахунку» вимірювали через це завдання, а не через `RecalculateAllPricesUseCase`, час імпорту до нього входить. Експеримент швидкодії в тестах цього не робить.
- Запуск `RecalculationPerformanceTests` у цій сесії окремо не повторювався; підтверджую лише відсутність залежності за кодом.
- Те, що «E1–E3» означають саме ці три набори, я взяв із вашого опису; нумерації експериментів у репозиторії немає.

---

## 12. Обґрунтування стеку

**12.1. Чому .NET, а не модуль Odoo на Python.** У репозиторії такого пояснення **немає**: каталогу `docs/` до цього звіту не було, ADR немає. Є лише побічне:
- `CLAUDE.md` §2: «Tech stack (exact — do not substitute without asking)», C# / .NET 8, Blazor Server, PostgreSQL+TimescaleDB, Hangfire, ONNX Runtime; заборонено підміняти на Node.js, React, BI/low-code.
- `CLAUDE.md` §9 (оновлення від 2026-11-22): «Dynamics 365 integration remains the thesis's reference design; Odoo is what can actually be run and verified» — це обґрунтування вибору Odoo, а не відмови від модуля.
- README: Odoo описано лише як ERP, до якого звертається окремий застосунок через API.
Аргументи для розділу записки треба формулювати окремо.

**12.2. Чому Community, а не Enterprise.** **ЧАСТКОВО:** у README одне слово «free, self-hosted» (`README.md:163`) і в `CLAUDE.md` §9: «Odoo Community, free and self-hosted». Порівняння з Enterprise в репозиторії немає. Зовнішній факт (з документації Odoo 19, знайдено пошуком, у репозиторії його немає): на хмарному Odoo Online доступ до зовнішнього API обмежено планом «Custom»; для самостійно розгорнутої Community такого обмеження я не виявив.

---

## 13. Діаграми

**13.1. Джерела у репозиторії.** **НЕ РЕАЛІЗОВАНО.** У відстежуваних файлах немає жодного `.puml`, `.mmd`, `.drawio`, Python-скрипта діаграм (пошук: `git ls-files | grep -iE "\.(puml|plantuml|mmd|drawio|dio|svg)$|diagram|mermaid"` знаходить лише `favicon.svg`). ER-діаграми й діаграми класів у вигляді коду немає; вони, ймовірно, зроблені поза репозиторієм.

**13.2. Підготовлені PlantUML** (створені мною за кодом, не за запискою), `docs/thesis/diagrams/`:

| Файл | Діаграма |
|---|---|
| `01_activity_system.puml` | (а) активності: збір цін конкурентів, імпорт з ERP, доставка, нічний перерахунок, перевірка менеджером, експорт |
| `02_usecase.puml` | (б) варіанти використання (ролі `PricingManager`, `Administrator`, планувальник, Odoo) |
| `03_component.puml` | (в) компоненти за шарами Clean Architecture |
| `04_sequence_confirm_to_odoo.puml` | (г) підтвердження → outbox → `search_read` → `write`, помилка постійна й тимчасова, повтор |
| `05_deployment.puml` | (д) розгортання: `app`, `db`, `migrate`, `odoo`, `odoo-db`, протоколи й порти |

**Ці файли не перевірялись у PlantUML:** у системі немає Java і `plantuml`, тож я не бачив рендеру й не виявив можливих синтаксичних помилок. Перед вставкою в записку їх треба відрендерити (наприклад, у VS Code з розширенням PlantUML) і поправити. Окремі місця, на які варто глянути: багаторядкові назви інтерфейсів у `03_component.puml`, умовні вузли `repeat while` у `01_activity_system.puml`. Діаграми `01` (гілка імпорту з гардрейлами) і `05` (змінні `Erp__*` контейнера) оновлено 2026-11-25.

---

## 14. Фрагмент коду

`src/Infrastructure/Erp/Odoo/OdooClient.cs`, рядки 47-67 (запис) і 70-77, 97-124 (пошук і HTTP-виклик, скорочено). Автентифікації як окремого кроку немає: ключ надсилається в кожному запиті (рядки 108-109).

```csharp
public async Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(externalProductId);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newPrice, 0m);

    var matches = await FindAsync("=", [externalProductId], "id");
    if (matches.Count == 0)
        throw new ErpSyncException($"Odoo has no active product with internal reference '{externalProductId}'.", isTransient: false);
    if (matches.Count > 1)
        throw new ErpSyncException(
            $"Odoo has {matches.Count} products with internal reference '{externalProductId}'; the price was not written because the product is ambiguous.",
            isTransient: false);

    using var _ = await CallAsync("write", new Dictionary<string, object?>
    {
        ["ids"] = new[] { matches[0].Id },
        ["vals"] = new Dictionary<string, object?> { ["list_price"] = Math.Round(newPrice, PriceDecimals, MidpointRounding.AwayFromZero) },
    });
}

// FindAsync (рядки 70-77): search_read за внутрішньою референцією
using var response = await CallAsync("search_read", new Dictionary<string, object?>
{
    ["domain"] = new object[] { new object[] { "default_code", op, op == "=" ? codes.Single() : codes } },
    ["fields"] = new[] { "default_code", extraField },
});

// CallAsync (рядки 97-124): транспорт і автентифікація
using var request = new HttpRequestMessage(HttpMethod.Post, url)
{
    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
};
request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
request.Headers.Add("X-Odoo-Database", options.Database);
```

Точні номери рядків можуть зсунутись при правках; перед вставкою в додаток А варто звірити. Фрагмент перевірено сьогодні на працюючому Odoo (запис ціни 37,00 для товару `001b72df…`, зчитано назад `list_price = 37.0`).

---

## 15. Залишки Dynamics 365

**15.1.** `git grep --untracked -n -i -E "dynamics|d365|retail ?server|azure|oauth"` (без `CLAUDE.md`, міграцій, `*.csproj`, `experiments/` і `.venv`) → **422 входження**; окремо: `CLAUDE.md` — 23, міграції EF — 36 (у 7 файлах), `*.csproj` — 0. Пояснення за групами (повні списки: повторіть команду; файли й кількість нижче перевірені):

**А. Робочий адаптер Dynamics (залишено навмисно, режим `DynamicsRetail`):**
`src/Infrastructure/Dynamics/DynamicsRetailOptions.cs` (18), `DynamicsRetailClient.cs` (11), `DynamicsTokenProvider.cs` (7; OAuth 2.0 client credentials, Microsoft Entra ID), `src/Infrastructure/Erp/ErpOptions.cs` (6, режим і `SystemName`), `src/Infrastructure/DependencyInjection.cs` (18; з них гілка `DynamicsRetail` і імена завдань), `src/Web/appsettings.json` (2, блок `Erp:DynamicsRetail`), тести `DynamicsRetailClientTests.cs` (14). Запису цін у Dynamics **НЕ РЕАЛІЗОВАНО** (`DynamicsRetailClient.cs:76-77`, постійна помилка), читання є, але на живому tenant не перевірялось.

**Б. Внутрішні імена, що ще кажуть «Dynamics» (залишок перейменування, працюють з будь-яким ERP):**
- Use case / запити: `ImportDynamicsPricesUseCase.cs` (11), `PushPendingPricesUseCase.cs` (8), `DynamicsSyncStatusQuery.cs` (6), `RetryFailedPushesUseCase.cs` (2); простір імен `PricePred.Application.Dynamics`.
- Завдання: `DynamicsPriceImportJob.cs` (5), `DynamicsPushJob.cs` (5); id Hangfire `dynamics-price-import`, `dynamics-price-push`.
- Домен і БД: `DynamicsSyncRun.cs` (6), `PricePushStatus.cs` (4), `AuditSource.cs` (2; значення `Dynamics = 3`), `PricePush.cs` (2), таблиця `DynamicsSyncRuns`, обмеження `CK_AuditLog_Source` (`EntityConfigurations.cs:122,167-171`), `AppDbContext.cs` (1), `IDynamicsSyncRunRepository` + `DynamicsSyncRunRepository` (5+7).
- Web: `DynamicsController.cs` (6; маршрут `/api/dynamics/*`), `AdminJobsController.cs` (5; `dynamics-import`, `dynamics-push`), `Contracts.cs` (5), `Program.cs` (5; dev-маршрути `/dev/dynamics/*`), `DashboardService.cs`/`IDashboardService.cs` (поля `DynamicsPushQueued`).
- Тести: `DynamicsSyncTests.cs` (50), `ImportDynamicsPricesUseCaseTests.cs` (34), `PushPendingPricesUseCaseTests.cs` (26), `SyncStatusTests.cs` (16), `DynamicsApiTests.cs` (13), `PriceRecalculationJobTests.cs` (12) тощо — назви класів/методів зі словом Dynamics, перевіряють загальну синхронізацію.

**В. Застарілі коментарі й документація (код не впливає):**
`Product.cs:7` («Product identifier in Dynamics 365 Commerce»), `StockProxy.cs:4`, `IProductRepository.cs` (14, 20-22, 44), `IPricePushRepository.cs:7`, `IPricePushTrigger.cs:4`, `IPriceRecommendationRepository.cs` (32, 35, 60), `PricePush.cs`, `DynamicsSyncRun.cs`, `PricePushStatus.cs`, `AuditSource.cs:9`, `EntityConfigurations.cs:137`, `IDynamicsSyncRunRepository.cs:5`, `DynamicsPriceImportJob.cs:8` (каже `Dynamics:ImportCron`, а ключ тепер `Erp:ImportCron`), `src/Web/wwwroot/app.css:193`, `Program.cs:232`. `README.md` (15) — розділ про синхронізацію вже переписано; решта — загальні згадки.

**Г. Специфікація:** `CLAUDE.md` (23) — §1, §4 (`ExternalId (Dynamics 365 id)`), §5 і §9 (еталонні фрагменти `IDynamicsClient`, `MockDynamicsClient`, OAuth), §11-13. Додано примітку від 2026-11-22 у §9, решту не змінено; еталонні фрагменти залишилися зі старими іменами.

**Д. Міграції EF:** 36 входжень у `20261025145033_AddDynamicsSync` (.cs і Designer), `…AddPricePushClaim`, `…AddLoginLockout`, `…AddAdministration`, `…EmergencyDeficit` (Designer) і `AppDbContextModelSnapshot` — створення таблиць `DynamicsSyncRuns`, обмеження; історичні, змінювати не можна.

**Е. Не стосується Dynamics (хибні спрацювання):** `.gitignore` (6 рядків про Azure — типовий шаблон Visual Studio), `ml/models/shap_precomputed.json:1` (підрядок `d365` усередині хеша ідентифікатора).

**Ж. Скрипт поза продуктом:** `ml/training/experiments/e2e_dashboard.py:82,143` перевіряє, що смуга синхронізації містить `"Dynamics 365"`; після переходу в режимі `Mock` вона показує «ERP (імітація)», тож ці дві перевірки **зараз провалились би**. Скрипт цього сеансу не запускався.

**15.2. Коміти переходу.** **Коміту немає.** Робота лежить у робочому дереві (`git status`: ≈ 90 файлів змінено, переважно через перейменування типів і зміну кінців рядків, нові `src/Infrastructure/Erp/Odoo/`, `docker/odoo/`, `OdooClientTests.cs`, `DynamicsRetailOptions.cs`). Історія Dynamics:
- `369f8ef` 2026-10-03 «Model training and Blasor dashboard» — перша поява `IDynamicsClient` (пошук `git log -S"IDynamicsClient"`);
- `76336c3` 2026-11-03 «Add Dynamics 365 sync, security hardening, admin screens and CI» — синхронізація, outbox, імпорт;
- `1d8bac1` 2026-11-11 «Added a new features» — останній коміт.

---

## Невідповідності записці (не про Odoo)

Усі твердження про записку — зі слів завдання; саму записку я не бачив, тож порівнюю лише те, що в завданні названо.

1. **Назва інтерфейсу.** Завдання називає `IDynamics365Client`; у коді його ніколи не було, інтерфейс — `IDynamicsClient` (до 2026-11-22), нині `IErpClient`.
2. **Кількість тестів.** Записка: 868 (xUnit, bUnit, pytest). Код: 851 .NET + 51 Python (зібрано) = **902**. «Infrastructure & Integration = 66» не відповідає 316.
3. **Тест-клас названо не за предметом:** `MockDynamicsClientTests` перевіряє `MockErpClient` (`DynamicsAndShapTests.cs:9`).
4. ~~Імпорт цін обходить гардрейли~~ — **виправлено 2026-11-25** (розділ 5.3): тепер твердження «кожна ціна, незалежно від походження, проходить гардрейли» відповідає коду, разом із цінами з ERP.
5. **Продажі й залишки не беруться з ERP.** CLAUDE.md §11 п. 4 описує синхронізацію як «read product/price/sales data in»; фактично з ERP читаються лише ціни, а продажі лишаються з Olist (`OlistSeeder`), залишки — оцінкою (`StockProxy`).
6. **Запис цін у Dynamics.** CLAUDE.md §9 називає `CalculateSalesDocument` способом запису цін; він лише розраховує ціни кошика, запису цін у Retail Server немає (перевірено за документацією Microsoft 2026-10-25, збережено в нотатках проєкту). У коді запис у Dynamics не реалізовано.
7. **Еталонні фрагменти в CLAUDE.md зі старими іменами.** §5 (`IDynamicsClient`, `DynamicsPriceDto`), §9 (`IDynamicsClient`, `MockDynamicsClient`), §12-13 (`IDynamicsClient`, `MockDynamicsClient`); пошук цін сіткою (§6) і послідовні гардрейли позначено «Superseded», але змінені імена типів у §5, §9, §12, §13 — ні (додано лише примітку в §9).
8. **Розклад.** Імпорт цін: щогодини о :30 UTC (не раз на добу), доставка — щохвилини; нічний перерахунок о 03:00 UTC імпортує ціни ще раз. Якщо записка каже «один щоденний імпорт», це неточно.
9. **Повтори.** Параметри повторів (1, 2, 4 … хв до 1 год, 3 помилки поспіль, claim 3 хв, ліміт запуску 5 хв, пакети 200/100) наведено в п. 7.1; Hangfire-повторів для синхронізації немає (`Attempts = 0`). Якщо записка згадує «повтори Hangfire» або «Polly», це неточно.
10. ~~Стан compose~~ — **виправлено 2026-11-25** (п. 1.2): `ODOO_DB_PASSWORD` більше не обов'язкова для звичайного запуску, контейнер `app` налаштовується на Odoo через `ERP_MODE`/`ODOO_API_KEY`.
11. **Ключ API та обліковий запис.** Ключ видається адміністратору Odoo з повним доступом (п. 2.2); у записці не слід називати це «обмеженим інтеграційним користувачем».
12. **Лишилося стале дев-налаштування:** Odoo досі має логін `admin` / пароль `admin` (дефолт після ініціалізації БД).
