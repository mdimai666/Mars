# Database-first Mars — БД как сервис на PostgreSQL

> Статус: **обсуждение, работа не начата** (2026-12-19). Живой план: правится по ходу.
> Направление и куски — без пошаговых инструкций (см. `ai/PlanLifecycleGuide.md`).

## Исходный запрос (суть)

Пользователь хочет пересмотреть слой данных Mars: БД — **отдельный полноценный сервис**, а не
просто хранилище; закрепиться на **PostgreSQL**, остальные провайдеры убрать. Вопросы, с которых
началось обсуждение:

1. БД главнее классов — схема диктует код, а не наоборот: даст ли выигрыш?
2. Заменить тяжёлый EF Core на что-то лёгкое (сейчас подъём EF — несколько секунд).
3. Ручной маппинг без stateful-сущностей, по handler’у на операцию — будет ли буст?
4. Часть вычислений отдать БД: возвращать готовый ответ, не гонять данные туда-сюда.
5. Расширения PostgreSQL, которые дают пользу без изощрений.
6. Что можно вынести в БД, чтобы приложение стало легче.
7. Мета-типы (Post.*), компилируемые в рантайме в огромный маппинг: перейти на **таблицу на
   PostType** и materialized view вместо EAV и `MetaModelGenerator`.
8. Какие ещё рекомендации следуют из этого вектора.

Уточнения по ходу:
- для простых выборок **оставить LINQ-подобный синтаксис**, запись — только handler’ы;
- человек меняет/добавляет метаполя **на ходу, без рестарта**;
- нужны ли миграции при этом;
- пример хендлера обновления статуса поста (уточнение про jsonb);
- объём работ по переводу всего;
- доступ плагинов к БД (ставка на ИИ-агентов, а не на ручных разработчиков плагинов);
- прикидки по памяти и скорости запросов.

## Вектор (предварительно согласованное направление)

- **PostgreSQL-only.** Сейчас провайдеров и так два: `Mars.Data.PostgreSQL` и `Mars.Data.InMemory`;
  MsSQL/MySQL удалены ранее. InMemory убрать, тесты — на Testcontainers PG.
- **Схема — источник правды.** SQL-миграции ядра в репо (файлы + раннер), без EF-миграций.
- **EF Core убрать** (поэтапно, модулями). Запись и сложное чтение — **Dapper + Npgsql**,
  handler на операцию, DTO, никаких `Repository<T>` и change tracker.
- **Простые чтения — LINQ.** `linq2db` поверх того же `NpgsqlConnection` (без tracking, только
  `Select` в DTO по таблицам/вью). Сложное чтение (агрегаты, мета-джойны, FTS, UNION) — SQL во
  вью + Dapper. Правило: как только появляется join на мета-таблицы или агрегат — это view + SQL.
- **Считать в БД.** Фильтры, сортировка, пагинация, COUNT/агрегаты, EXISTS — в SQL/вью.
  Бизнес-правила и сценарии в триггеры/процедуры не тащить: БД держит целостность и чтение.
- **Расширения с малой ценой входа:** `pg_trgm` (ILIKE/нечёткий поиск + GIN), встроенный FTS
  (`tsvector` + GIN), `jsonb` + GIN, `pg_stat_statements`, `pgvector` (если будет AI-поиск),
  `unaccent`. PostGIS/Timescale/Citus — только по реальной нужде.
- **Мета-поля.** Сейчас EAV: `post_meta_values` / `post_category_meta_values` / `user_meta_values`
  с типизированными nullable-колонками (`Bool/Int/Long/Float/Decimal/DateTime/StringShort/StringText/
  VariantId/VariantsIds/ModelId`), выборка — через `EXISTS` и `MetaValuesTools`. Runtime-компиляция
  типов — `Mars.Modules/Mars.MetaModelGenerator` (`MetaEntityTypeProvider`, `RuntimeTypeCompiler`),
  используется в `Mars.QueryLang.Host`.
  Цель: **своя таблица на PostType** (нативные колонки, индексы), runtime-компиляция POCO исчезает
  (чтение — SQL/DTO/Dictionary); тяжёлые списки/поиск — materialized view (не для живых форм),
  компоновка — обычные view. Список поперёк типов — UNION/view. jsonb — только для реально гибких
  мест (альтернатива-гибрид, не основной путь).
- **Правка полей на ходу.** `ALTER TABLE ... ADD COLUMN` в PG — метаданные, миллисекунды, без
  рестарта (с `lock_timeout`). App-сторона: инвалидация кеша метаданных (`LISTEN/NOTIFY` или
  версия схемы). Удаление — soft-drop, `ALTER TYPE` на больших таблицах — add + backfill.
- **Миграции.** Ядро Mars — версионированные SQL-файлы (нужны). Пользовательские метаполя — не
  файлы миграций, а **декларативная синхронизация**: diff `meta_fields` vs колонки таблицы типа →
  ALTER; источник правды — таблица метаполей. Плюс аудит DDL и бэкапы/PITR.
- **Плагины.** `PluginDbContextBase` (EF + IdentityDbContext, своя схема) убрать. Плагину — своя
  схема, `NpgsqlDataSource`, SQL-миграции из файлов плагина, доступ к Mars — через **стабильные
  public-вью** (контракт), права — отдельная роль с grant’ами. Описание схемы для ИИ-агентов —
  comments в PG + `information_schema`. Язык/ORM плагина не диктует ядро.
- **Статус поста — не метаполе.** Это `posts.status_id` → `post_statuses` (FK). Обновление —
  простой `UPDATE`; принадлежность статуса типу поста проверяется `EXISTS` или составным FK
  `(post_type_id, status_id) → post_statuses(post_type_id, id)`.

## Факты по коду (на 2026-12-19)

- Провайдеры данных: `src/Server/Mars.Data.PostgreSQL`, `src/Server/Mars.Data.InMemory`
  (миграции только под PostgreSQL).
- Контекст: `src/Server/Mars.Data/Contexts/MarsDbContext.cs`, фабрики
  `MarsDbContextPostgreSQLFactory` / `MarsDbContextPostgreSQLForPluginFactory`,
  `MarsDbContextOptionExtension`, `PluginDbContextBase`.
- Репозитории: `src/Server/Mars.Data.Repositories` — 44 файла, ~4650 строк, крупные:
  `UserRepository` (~390), `PostRepository` (~380), `PostCategoryRepository` (~310),
  `FileRepository` (~240), `PostTypeRepository` (~230). Интерфейсов `I*Repository` нет —
  конкретные классы.
- `MarsDbContext` / `IMarsDbContextFactory` упоминаются в 100 `.cs`-файлах: `Mars.Server` 64,
  `Mars.Modules` 33 (`Mars.Cms.Host` 24, `Mars.Identity.Host` 3, `Mars.Media.Host` 2,
  `Mars.MetaModelGenerator` 2, `Mars.QueryLang.Host` 1, `Mars.CommandLine.Scripting` 1),
  `Mars.WebApp` 2, `Plugin` 1.
- Мета-подсистема: `PostMetaValueEntity` / `MetaValuesTools` / `MetaFieldsTools` /
  `PostGridMetaFilterExpressions` (expression-деревья для фильтров грида), `Mars.MetaModelGenerator`.
- Плагины: `PluginDbContextBase` + `MarsDbContextPostgreSQLForPluginFactory` (схема = имя плагина,
  таблицы `public` исключены из миграций); пример — `src/Plugin/PluginExample`.
- EF в конфиге PG: `QuerySplittingBehavior.SplitQuery` (доп. round-trip на коллекциях),
  snake_case, `GlobalTypeMapper.UseJsonNet/EnableDynamicJson`, `EnableLegacyTimestampBehavior`.

## Прикидки (оценки, НЕ замеры — замерить на вертикальном срезе)

- **Старт:** EF даёт ~1.3 с холодного старта (замер 2026-12-16) → убрать почти целиком;
  останется первый коннект/JIT Npgsql (~0.1–0.2 с). Ожидаемо **−1…−1.2 с** из ~2.5 с.
- **Память:** EF держит модель метаданных и трекинг на запрос: ожидаемо **−10…40 МБ RSS**
  и меньше аллокаций/GC (ChangeTracker, снапшоты). Точная цифра — только замер до/после.
- **Запросы:** ручной SQL + вью сводят грид к 1 запросу вместо SplitQuery-цепочек (меньше в
  3–10 раз по round-trip’ам); фильтры по метаполям сейчас — коррелированные `EXISTS` по EAV без
  индексов; таблица типа с индексом даёт **на порядок** на больших выборках; FTS/trgm — мс.
- **Объём работ:** не «немного», но ограниченно: ядро — 44 файла репозиториев (~4.6k строк) при
  сохранении сигнатур, плюс ~33 файла модулей (главно `Mars.Cms.Host`) и мета-подсистема.
  Отдельные риски: **Identity** завязан на EF-сторы (`UserManager`/`RoleManager` через
  `MarsDbContext`, `IdentityDbContext`) — либо временно оставить EF только для Identity, либо
  писать свои стора; **MetaModelGenerator + QueryLang** — переделка контракта; **тесты** на
  InMemory сломаются → Testcontainers.

## Куски работ (направление, не шаги)

1. **Фундамент:** базовый SQL-срез текущей схемы, раннер SQL-миграций, `NpgsqlDataSource` + Dapper-
   хелперы, тесты на Testcontainers PG.
2. **Обычные данные:** репозитории → handler’ы/Dapper с сохранением имён и сигнатур (по доменам:
   Option/NavMenu/File → Post/Category/PostType → User). Здесь же `linq2db` для простых чтений.
3. **Мета-подсистема:** таблица на PostType + вью, синхронизация DDL из `meta_fields`,
   убрать `MetaModelGenerator`, QueryLang/гриды на SQL. Читающая сторона первой, запись EAV
   временно → затем перенос данных и удаление EAV.
4. **Identity:** решить — временный EF только для Identity или кастомные стора; затем убрать EF.
5. **Плагины:** `PluginDbContextBase` → Npgsql + схема/роль/гранты + public-вью; обновить
   `PluginExample` и гайд `ai/PluginSystemGuide.md`.
6. **Выпил EF:** удалить `MarsDbContext`, `Mars.Data.InMemory`, EF-миграции и пакеты; зачистить
   адаптеры.

## Открытые вопросы (решить перед стартом)

- Гибрид jsonb для отдельных типов или строго таблица на тип?
- `linq2db` вводить сразу или начать с Dapper и оценить потребность в LINQ?
- Identity: временный EF или кастомные стора сразу?
- Судьба `QueryLang` и `Mars.MetaModelGenerator` (SQL-трансляция вместо POCO?).
- Кто применяет DDL пользовательских полей: фоновый reconciler или синхронно в хендлере
  сохранения PostType?
- Политика soft-drop удалённых колонок и переименования ключей.

## Проверки (когда начнётся работа)

- До/после: холодный и тёплый старт, RSS процесса, горячие страницы (список постов, грид с
  фильтром по метаполю), `EXPLAIN ANALYZE` ключевых запросов.
- Тесты: `dotnet build Mars.slnx` + затронутые тест-проекты; InMemory-зависимые — на PG.
