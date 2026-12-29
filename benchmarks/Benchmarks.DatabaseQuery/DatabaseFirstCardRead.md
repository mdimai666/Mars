# Оптимизация чтения карточки, этап 11.3

На 100 000 товаров HTTP p95 карточки снизился с 42,80 до 13,21 мс.
На двух меньших объёмах существенного изменения нет. Ответы совпали
до и после изменения и с контрольным EF/EAV.

| Товары | До, HTTP p95, мс | После, HTTP p95, мс | До, среднее `cms.read_post`, мс | После, среднее `cms.read_post`, мс |
|---:|---:|---:|---:|---:|
| 1 000 | 12,25 | 12,50 | 5,967 | 6,435 |
| 10 000 | 13,38 | 13,44 | 7,118 | 6,358 |
| 100 000 | 42,80 | 13,21 | 30,512 | 6,355 |

В каждой серии на запрос пришлось 5 SQL-команд, включая 2 `DISCARD ALL`.
Среднее SQL-время взято из `pg_stat_statements` и входит во время HTTP.
Полные счётчики, SQL-команды и отпечатки ответов сохранены в
[JSON результатов](./DatabaseFirstCardRead.results.json).

## Причина лишних чтений

Профиль снят после оптимизации грида, с миграцией `002_GridSelection`.
`EXPLAIN (ANALYZE, BUFFERS)` и `auto_explain.log_nested_statements=on`
показали три прохода, зависевших от размера каталога.

1. В `cms.read_post` общий план для необязательных ID, типа и slug
   читал таблицу постов, затем отбрасывал несовпавшие ID. На 100 000
   товаров внутренний `Seq Scan on posts` выполнился три раза — по числу
   типов, каждый раз отбросив 100 010 строк.
2. В `cms.read_post_single_values` условие
   `target_posts IS NULL OR post.id = ANY(target_posts)` тоже осталось
   фильтром последовательного прохода. Выбор типа для одного поста
   отбрасывал 100 010 строк. Сами физические колонки скаляров уже читались
   по индексу `post_id`, по одному значению на поле.
3. В `cms.read_post_collections` аналогичное условие по массиву ID
   применялось внутри сканирования хранилища связей. Запрос возвращал
   одну связь, но читал все 100 000. В параллельном плане два исполнителя
   отбросили в среднем по 50 000 строк.

Фрагмент плана до изменения:

~~~text
Seq Scan on posts post (actual rows=1 loops=3)
  Filter: ((($2 IS NULL) OR (id = $2)) AND ...)
  Rows Removed by Filter: 100010
  Buffers: shared hit=5691
Seq Scan on posts post_1 (actual rows=1 loops=1)
  Filter: (($1 IS NULL) OR (id = ANY ($1)))
  Rows Removed by Filter: 100010
  Buffers: shared hit=1897
Parallel Seq Scan on post_reference_values stored_2 (actual rows=0 loops=2)
  Filter: ((($1 IS NULL) OR (post_id = ANY ($1))) AND ...)
  Rows Removed by Filter: 50000
  Buffers: shared hit=1539
~~~

В `cms.read_post_rows` CTE `requested` уже ограничивал основные строки
перед соединением с полями. Однако непрозрачные SQL-функции чтения значений
использовали собственные общие планы: переданный массив ID ограничивал
результат, но не чтение таблиц.

Агрегация JSONB `details` для трёх метазначений выполнялась один раз:
`GroupAggregate (actual rows=1 loops=1)`. Агрегация `cells` не выполнялась,
`grid` и `categories` возвращали ноль строк при одном проходе. Повторная
сборка JSONB в профиле карточки не подтвердилась.

## Изменение и повторный профиль

[003_CardRead.sql](../../src/Server/Mars.Data.PostgreSQL/CmsMigrations/003_CardRead.sql)
формирует только необходимые предикаты поиска карточки и чтения коллекций.
Значения передаются через параметры `USING`. Каждое такое чтение планируется
для переданных параметров. Правила видимости и порядок выбора карточки
`created_at, id` сохранены.

Для выбора типов одиночных скаляров разделены ветви полного и адресного
чтения. Ветка полного чтения отсекается одноразовым условием, когда передан
массив ID. NULL по-прежнему означает отсутствие ограничения, пустой массив
возвращает пустой результат. Сигнатуры функций, их владельцы и выданные права
сохраняются. `cms.read_post_rows` не изменена.

На 100 000 товаров повторный план показывает индексное чтение выбранного
поста и одной связи до соединения с каталогом полей:

~~~text
Index Scan using uq_posts_id_post_type_id on posts post (actual rows=1 loops=1)
  Index Cond: (id = '<requested ID>'::uuid)
Index Scan using ix_post_reference_values_post on post_reference_values stored_2
  (actual rows=1 loops=1)
  Index Cond: (post_id = ANY ('{<requested ID>}'::uuid[]))
  Buffers: shared hit=4
Result (actual rows=0 loops=1)
  One-Time Filter: ($1 IS NULL)
  Index Only Scan using ix_posts_post_type_id on posts post_1 (never executed)
~~~

Ветка адресного выбора типа использует `Index Cond: (id = ANY ($1))`.
JSONB `details` по-прежнему агрегируется один раз из трёх значений.
Профили на 1 000 и 10 000 товаров также сняты; метазначения ограничены
переданным ID. Настройки планировщика не менялись.

## Условия и сверка

- До: `9e5d5968c44e3cb4cc7f1394e4746dde84c13c6e`.
  После: `2c008ca54ffbb58c41be65eb3d920896bd5d78e9`.
- Windows, SDK 11.0.101, сборки Debug/net10.0, .NET 10.0.16.
  Использован прежний изолированный стенд этапа 11: PostgreSQL 15.19
  (`postgres:15-alpine`), 4 CPU и 4 ГиБ, отдельные базы на каждый объём,
  loopback-подключения приложения и БД. Приложение подключалось как `postgres`,
  как и при исходных сравнительных замерах. Права рабочего логина проверены
  отдельно интеграционными тестами.
- Сохранены `jit=on`, `enable_nestloop=on`, `synchronous_commit=on`,
  `pg_stat_statements.track=top`. Перед сериями выполнен `ANALYZE`.
  Тесты закончены до запуска итоговых серий.
- Измерен `GET /api/Post/{id}` товара `item-000000` с ценой 100,
  артикулом и производителем `maker-0`: пять прогревочных и 100
  последовательных запросов на одном HTTP-соединении. p95 — ранг
  `ceil(0,95 × n)`. Контрольная цена восстановлена через API до замеров.
- Все 600 измеренных ответов проверены по содержимому карточки и порядку
  значений. Нормализованный отпечаток совпал с карточками контрольного
  EF/EAV `0b5c6f55` из повторного прогона этапа 11. Нормализация та же,
  что в `stage11_http.py`: исключает служебные версии, отметки времени
  и внутренние ID значений, сохраняет ID товара, автора, поля и их значения.
- Mars применил `003_CardRead` при запуске на базах с `002_GridSelection`.
  На базе 100 000 товаров предварительно проверен сам SQL-скрипт,
  затем штатный установщик зарегистрировал миграцию. Во всех трёх базах
  подтверждена сохранность количества товаров.

На 100 000 товаров результат всё ещё выше исторического p95 EF/EAV
7,14 мс. Текущее среднее SQL-время `cms.read_post` — 6,355 мс;
дополнительный сброс соединения и оформление ответа также остаются.
Стоимость планирования динамических запросов входит в замеры.
На малом объёме улучшения нет; конкретный вклад планирования отдельно
не измерен. Финальное сравнение обеих реализаций остаётся в 11.5.

## Проверки и воспроизведение

Сборка `dotnet build src/Mars.WebApp/Mars.WebApp.csproj --no-restore --nologo`
прошла. Есть существующие предупреждения NuGet `NU1902`/`NU1903`.

На одноразовых PostgreSQL 15 прошли 48 интеграционных тестов, без пропусков:

~~~powershell
dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-restore -- --filter-class '*CmsPostReadTests' --filter-class '*CmsSqlBoundaryTests' --filter-class '*ListPostGridFilterTests' --filter-class '*PostgreSqlContainerTests'
dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build -- --filter-class '*CmsPostCollectionTests' --filter-class '*QueryLangLinqDatabaseQueryHandlerTests'
dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build -- --filter-class '*CmsSingleScalarTests'
~~~

Проверены состав и версия карточки и формы, порядок списков и видимость
ссылок, поиск с комбинациями ID/типа/slug на подготовленном соединении,
режим без деталей, отсутствующие записи, параметры с кавычками, NULL и
пустые массивы при чтении значений, запреты SQL, грид, QueryLang и установка
полной истории миграций.

Для повторения используйте данные и конфигурацию
[этапа 11](./DatabaseFirstStage11.md#воспроизведение). Подайте
[stage11_card_profile.sql](./stage11_card_profile.sql) на вход `psql`
от администратора тестовой БД: он включает вложенный `auto_explain`
на время соединения и выполняет `EXPLAIN (ANALYZE, BUFFERS)` карточки.

Запустите нужную сборку Mars с соответствующей тестовой БД и исходной
ценой 100 у контрольного товара. Затем:

~~~powershell
python benchmarks/Benchmarks.DatabaseQuery/stage11_card_http.py http://127.0.0.1:48764 mars-stage11 mars_current_1000 --login $admin --reference baseline-1000.json
~~~

Повторите для 10 000 и 100 000 товаров, меняя имя БД и контрольный JSON.
Скрипт запросит пароль, сбросит статистику выделенного контейнера и проверит
все ответы. Он не сохраняет товар; `--reference` принимает JSON полного
замера этапа 11 или этого сценария с объектом `verification.card`.

Подэтап 11.3 выполнен. Следующий — 11.4, оптимизация сохранения.
